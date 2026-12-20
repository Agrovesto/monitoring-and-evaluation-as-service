#!/usr/bin/env python3
"""Validate Moneval's staging Vault AppRole login and KV v2 read before deployment."""

from __future__ import annotations

import argparse
import base64
import binascii
import json
import os
import sys
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlsplit
from urllib.request import Request, urlopen


class VaultPreflightError(RuntimeError):
    """A safe-to-display staging Vault preflight failure."""


def read_env_file(path: Path) -> dict[str, str]:
    """Read the normalized KEY=value file produced by staging-deploy.sh."""
    values: dict[str, str] = {}

    try:
        lines = path.read_text(encoding="utf-8").splitlines()
    except OSError as exc:
        raise VaultPreflightError("Unable to read the normalized runtime environment file.") from exc

    for line in lines:
        stripped = line.strip()
        if not stripped or stripped.startswith("#"):
            continue

        key, separator, value = line.partition("=")
        if not separator:
            raise VaultPreflightError("The normalized runtime environment file contains a malformed line.")

        key = key.strip()
        if key in values:
            raise VaultPreflightError(f"The normalized runtime environment file contains duplicate key {key}.")

        values[key] = value

    return values


def decode_app_role_credential(values: dict[str, str], name: str) -> str:
    """Decode a documented Base64-encoded UTF-8 AppRole credential."""
    encoded = values.get(name, "").strip()
    if not encoded:
        raise VaultPreflightError(f"{name} is missing from the runtime environment file.")

    try:
        compact = "".join(encoded.split())
        raw = base64.b64decode(compact, validate=True)
        decoded = raw.decode("utf-8", errors="strict")
    except (binascii.Error, UnicodeDecodeError, ValueError) as exc:
        raise VaultPreflightError(
            f"{name} must be a valid Base64-encoded UTF-8 value."
        ) from exc

    if not decoded.strip():
        raise VaultPreflightError(f"{name} decodes to an empty value.")

    return decoded


def _read_json(request: Request, opener=urlopen) -> tuple[int, dict]:
    with opener(request, timeout=10) as response:
        status = getattr(response, "status", None)
        if status is None:
            status = response.getcode()
        payload = json.loads(response.read().decode("utf-8"))
    if not isinstance(payload, dict):
        raise VaultPreflightError("Vault returned a response that was not a JSON object.")
    return status, payload



def _lookup_case_insensitive(mapping: dict, key: str):
    wanted = key.casefold()
    return next((value for name, value in mapping.items()
                 if isinstance(name, str) and name.casefold() == wanted), None)


def _secret_value(secret_data: dict, key: str):
    # Support flattened IConfiguration keys and nested Vault KV JSON objects.
    flat = _lookup_case_insensitive(secret_data, key)
    if flat is not None:
        return flat

    current = secret_data
    for segment in key.split(":"):
        if not isinstance(current, dict):
            return None
        current = _lookup_case_insensitive(current, segment)
        if current is None:
            return None
    return current


def _runtime_value(values: dict[str, str], key: str):
    env_key = key.replace(":", "__")
    for candidate in (env_key, f"NOMAOS_{env_key}"):
        value = values.get(candidate)
        if isinstance(value, str) and value.strip():
            return value
    return None


def validate_required_configuration(secret_data: dict, values: dict[str, str]) -> None:
    """Fail before deployment when the host cannot construct its JWT or SQL services."""
    required_keys = (
        "Jwt:Key",
        "Jwt:Issuer",
        "Jwt:Audience",
        "ConnectionStrings:DefaultConnection",
        "ConnectionStrings:MonevalConnection",
        "Outbox:TopicArn",
    )
    missing = []
    for key in required_keys:
        from_vault = _secret_value(secret_data, key)
        from_environment = _runtime_value(values, key)
        # Runtime environment variables are registered after the Vault provider
        # and therefore have higher precedence in the application.
        available = (
            from_environment
            if isinstance(from_environment, str) and from_environment.strip()
            else from_vault
        )
        if not isinstance(available, str) or not available.strip():
            missing.append(key)

    if missing:
        raise VaultPreflightError(
            "Required application configuration is missing from the Vault KV secret "
            "and runtime environment: " + ", ".join(missing)
        )

    jwt_key = _runtime_value(values, "Jwt:Key") or _secret_value(secret_data, "Jwt:Key")
    if not isinstance(jwt_key, str) or len(jwt_key.encode("utf-8")) < 32:
        raise VaultPreflightError(
            "JWT configuration key Jwt:Key must contain at least 32 UTF-8 bytes for HS256."
        )

def write_migration_connection_env(
    path: Path,
    shared_connection_string: str,
    moneval_connection_string: str,
) -> None:
    """Write both database connections to a private, pre-created migration env file."""
    connections = (
        ("ConnectionStrings__DefaultConnection", shared_connection_string),
        ("ConnectionStrings__MonevalConnection", moneval_connection_string),
    )

    for name, connection_string in connections:
        if not connection_string.strip():
            raise VaultPreflightError(f"{name} is empty.")

        if any(character in connection_string for character in ("\x00", "\n", "\r")):
            raise VaultPreflightError(
                f"{name} contains an unsupported newline or NUL."
            )

    try:
        flags = os.O_WRONLY | os.O_TRUNC | getattr(os, "O_NOFOLLOW", 0)
        descriptor = os.open(path, flags)
        os.fchmod(descriptor, 0o600)
        with os.fdopen(descriptor, "w", encoding="utf-8", newline="\n") as target:
            for name, connection_string in connections:
                target.write(f"{name}={connection_string}\n")
    except OSError as exc:
        raise VaultPreflightError(
            "Unable to write the protected migration connection environment file."
        ) from exc


def preflight_vault(
    values: dict[str, str],
    opener=urlopen,
    export_connection_env_file: Path | None = None,
) -> None:
    """Authenticate to AppRole, verify KV access, and optionally export the SQL connection string."""
    vault_addr = values.get("VAULT_ADDR", "").strip().rstrip("/")
    parsed = urlsplit(vault_addr)

    if parsed.scheme not in ("https", "http") or not parsed.netloc:
        raise VaultPreflightError("VAULT_ADDR must be an absolute HTTP(S) Vault URL.")

    role_id = decode_app_role_credential(values, "VAULT_ROLE_ID")
    secret_id = decode_app_role_credential(values, "VAULT_SECRET_ID")

    namespace = values.get("Vault__Namespace", "").strip()
    common_headers = {"Content-Type": "application/json"}
    if namespace:
        common_headers["X-Vault-Namespace"] = namespace

    login_request = Request(
        f"{vault_addr}/v1/auth/approle/login",
        data=json.dumps({"role_id": role_id, "secret_id": secret_id}).encode("utf-8"),
        headers=common_headers,
        method="POST",
    )

    try:
        _, login_payload = _read_json(login_request, opener)
    except HTTPError as exc:
        raise VaultPreflightError(
            f"Vault rejected the AppRole login (HTTP {exc.code}). "
            "Check the Base64 credentials, AppRole and VAULT_ADDR."
        ) from exc
    except (URLError, TimeoutError, OSError, json.JSONDecodeError) as exc:
        raise VaultPreflightError("Unable to complete the Vault AppRole login request.") from exc

    token = login_payload.get("auth", {}).get("client_token")
    if not isinstance(token, str) or not token:
        raise VaultPreflightError("Vault AppRole login did not return a client token.")

    mount = values.get("Vault__MountPoint", "kv").strip().strip("/")
    secret_path = values.get("Vault__SecretPath", "moneval/staging/appsettings").strip().strip("/")
    if not mount or not secret_path:
        raise VaultPreflightError("Vault KV mount point and secret path must be configured.")

    if secret_path.lower().startswith(f"{mount.lower()}/"):
        secret_path = secret_path[len(mount) + 1 :]

    secret_url = (
        f"{vault_addr}/v1/{quote(mount, safe='')}/data/"
        f"{quote(secret_path, safe='/')}"
    )
    secret_headers = {"X-Vault-Token": token}
    if namespace:
        secret_headers["X-Vault-Namespace"] = namespace

    secret_request = Request(secret_url, headers=secret_headers, method="GET")

    try:
        _, secret_payload = _read_json(secret_request, opener)
    except HTTPError as exc:
        raise VaultPreflightError(
            f"Vault authenticated the AppRole but denied or could not read "
            f"kv/{mount}/{secret_path} (HTTP {exc.code}). Check the AppRole policy and KV path."
        ) from exc
    except (URLError, TimeoutError, OSError, json.JSONDecodeError) as exc:
        raise VaultPreflightError("Unable to verify the Moneval staging KV secret read.") from exc

    secret_data = secret_payload.get("data", {}).get("data")
    if not isinstance(secret_data, dict):
        raise VaultPreflightError(
            f"Vault returned no KV v2 data at kv/{mount}/{secret_path}."
        )

    validate_required_configuration(secret_data, values)

    if export_connection_env_file is not None:
        shared_connection_string = (
            _runtime_value(values, "ConnectionStrings:DefaultConnection")
            or _secret_value(secret_data, "ConnectionStrings:DefaultConnection")
        )
        moneval_connection_string = (
            _runtime_value(values, "ConnectionStrings:MonevalConnection")
            or _secret_value(secret_data, "ConnectionStrings:MonevalConnection")
        )

        if not isinstance(shared_connection_string, str) or not shared_connection_string.strip():
            raise VaultPreflightError(
                "ConnectionStrings:DefaultConnection is unavailable for shared identity and business access."
            )
        if not isinstance(moneval_connection_string, str) or not moneval_connection_string.strip():
            raise VaultPreflightError(
                "ConnectionStrings:MonevalConnection is unavailable for the dedicated Moneval database."
            )

        write_migration_connection_env(
            export_connection_env_file,
            shared_connection_string,
            moneval_connection_string,
        )


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--env-file", required=True, type=Path)
    parser.add_argument("--export-connection-env-file", type=Path)
    args = parser.parse_args()

    try:
        values = read_env_file(args.env_file)
        preflight_vault(
            values,
            export_connection_env_file=args.export_connection_env_file,
        )
    except VaultPreflightError as exc:
        print(f"Vault preflight failed: {exc}", file=sys.stderr)
        return 1

    print("Vault AppRole authentication and staging KV secret read passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
