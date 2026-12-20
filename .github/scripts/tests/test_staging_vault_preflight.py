from __future__ import annotations

import base64
import importlib.util
import json
import tempfile
import unittest
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parents[1]
MODULE_PATH = SCRIPT_DIR / "staging-vault-preflight.py"
SPEC = importlib.util.spec_from_file_location("staging_vault_preflight", MODULE_PATH)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("Unable to load the staging Vault preflight module")
vault = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(vault)


class FakeResponse:
    def __init__(self, payload: dict, status: int = 200):
        self.status = status
        self._body = json.dumps(payload).encode("utf-8")

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        return False

    def getcode(self):
        return self.status

    def read(self):
        return self._body


class VaultPreflightTests(unittest.TestCase):
    def test_decodes_base64_app_role_credentials(self):
        expected = "moneval-staging-role-id"
        encoded = base64.b64encode(expected.encode("utf-8")).decode("ascii")

        decoded = vault.decode_app_role_credential(
            {"VAULT_ROLE_ID": encoded}, "VAULT_ROLE_ID"
        )

        self.assertEqual(expected, decoded)

    def test_rejects_malformed_base64_without_exposing_value(self):
        invalid_value = "not-a-valid-base64-value!"
        with self.assertRaises(vault.VaultPreflightError) as caught:
            vault.decode_app_role_credential(
                {"VAULT_SECRET_ID": invalid_value}, "VAULT_SECRET_ID"
            )

        self.assertIn("VAULT_SECRET_ID", str(caught.exception))
        self.assertNotIn(invalid_value, str(caught.exception))

    def test_rejects_invalid_utf8_credential(self):
        encoded = base64.b64encode(b"\xc3(").decode("ascii")

        with self.assertRaises(vault.VaultPreflightError):
            vault.decode_app_role_credential(
                {"VAULT_ROLE_ID": encoded}, "VAULT_ROLE_ID"
            )

    def test_reads_normalized_runtime_environment_file(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "moneval.env"
            env_file.write_text(
                "VAULT_ADDR=https://vault.example\n"
                "VAULT_ROLE_ID=cm9sZQ==\n"
                "CONNECTION_STRING=Server=localhost;Database=moneval\n",
                encoding="utf-8",
            )

            values = vault.read_env_file(env_file)

        self.assertEqual("https://vault.example", values["VAULT_ADDR"])
        self.assertEqual("cm9sZQ==", values["VAULT_ROLE_ID"])
        self.assertEqual(
            "Server=localhost;Database=moneval",
            values["CONNECTION_STRING"],
        )

    def test_preflight_authenticates_and_checks_kv_v2_secret_access(self):
        role_id = "moneval-staging-role"
        secret_id = "moneval-staging-secret"
        values = {
            "VAULT_ADDR": "https://vault.example/",
            "VAULT_ROLE_ID": base64.b64encode(role_id.encode()).decode("ascii"),
            "VAULT_SECRET_ID": base64.b64encode(secret_id.encode()).decode("ascii"),
            "Vault__MountPoint": "kv",
            "Vault__SecretPath": "moneval/staging/appsettings",
        }
        responses = [
            FakeResponse({"auth": {"client_token": "test-token"}}),
            FakeResponse({"data": {"data": {"Jwt": {"Key": "unit-test-only-hs256-signing-key-with-more-than-32-bytes", "Issuer": "issuer", "Audience": "audience"}, "ConnectionStrings": {
                    "DefaultConnection": "Server=sql.example;Database=nomaosdb;",
                    "MonevalConnection": "Server=sql.example;Database=moneval;",
                }, "Outbox": {"TopicArn": "arn:aws:sns:eu-west-1:123456789012:moneval"}}}}),
        ]
        requests = []

        def fake_opener(request, timeout):
            self.assertEqual(10, timeout)
            requests.append(request)
            return responses.pop(0)

        vault.preflight_vault(values, opener=fake_opener)

        self.assertEqual(2, len(requests))
        self.assertEqual(
            "https://vault.example/v1/auth/approle/login",
            requests[0].full_url,
        )
        self.assertEqual("POST", requests[0].get_method())
        login_body = json.loads(requests[0].data.decode("utf-8"))
        self.assertEqual(role_id, login_body["role_id"])
        self.assertEqual(secret_id, login_body["secret_id"])
        self.assertEqual(
            "https://vault.example/v1/kv/data/moneval/staging/appsettings",
            requests[1].full_url,
        )
        self.assertEqual("GET", requests[1].get_method())
        self.assertEqual("test-token", requests[1].get_header("X-vault-token"))

    def test_preflight_exports_vault_connection_string_to_private_file(self):
        values = {
            "VAULT_ADDR": "https://vault.example",
            "VAULT_ROLE_ID": base64.b64encode(b"role").decode("ascii"),
            "VAULT_SECRET_ID": base64.b64encode(b"secret").decode("ascii"),
            "Vault__MountPoint": "kv",
            "Vault__SecretPath": "moneval/staging/appsettings",
        }
        shared_connection_string = "Server=sql.example;Database=nomaosdb;User Id=app;Password=shared-test;"
        moneval_connection_string = "Server=sql.example;Database=moneval;User Id=app;Password=moneval-test;"
        responses = [
            FakeResponse({"auth": {"client_token": "test-token"}}),
            FakeResponse({"data": {"data": {
                "Jwt": {
                    "Key": "unit-test-only-hs256-signing-key-with-more-than-32-bytes",
                    "Issuer": "issuer",
                    "Audience": "audience",
                },
                "ConnectionStrings": {
                    "DefaultConnection": shared_connection_string,
                    "MonevalConnection": moneval_connection_string,
                },
                "Outbox": {"TopicArn": "arn:aws:sns:eu-west-1:123456789012:moneval"},
            }}}),
        ]

        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory) / "migration.env"
            target.touch(mode=0o600)
            vault.preflight_vault(
                values,
                opener=lambda request, timeout: responses.pop(0),
                export_connection_env_file=target,
            )
            self.assertEqual(
                (
                    f"ConnectionStrings__DefaultConnection={shared_connection_string}\n"
                    f"ConnectionStrings__MonevalConnection={moneval_connection_string}\n"
                ),
                target.read_text(encoding="utf-8"),
            )
            self.assertEqual(0o600, target.stat().st_mode & 0o777)

    def test_runtime_connection_string_overrides_vault_during_export(self):
        values = {
            "VAULT_ADDR": "https://vault.example",
            "VAULT_ROLE_ID": base64.b64encode(b"role").decode("ascii"),
            "VAULT_SECRET_ID": base64.b64encode(b"secret").decode("ascii"),
            "Vault__MountPoint": "kv",
            "Vault__SecretPath": "moneval/staging/appsettings",
            "ConnectionStrings__DefaultConnection": "Server=runtime-shared;Database=nomaosdb;",
            "ConnectionStrings__MonevalConnection": "Server=runtime-moneval;Database=moneval;",
            "Jwt__Key": "unit-test-only-hs256-signing-key-with-more-than-32-bytes",
            "Jwt__Issuer": "issuer",
            "Jwt__Audience": "audience",
            "Outbox__TopicArn": "arn:aws:sns:eu-west-1:123456789012:moneval",
        }
        responses = [
            FakeResponse({"auth": {"client_token": "test-token"}}),
            FakeResponse({"data": {"data": {}}}),
        ]

        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory) / "migration.env"
            target.touch(mode=0o600)
            vault.preflight_vault(
                values,
                opener=lambda request, timeout: responses.pop(0),
                export_connection_env_file=target,
            )
            self.assertIn(
                "ConnectionStrings__DefaultConnection=Server=runtime-shared;Database=nomaosdb;",
                target.read_text(encoding="utf-8"),
            )
            self.assertIn(
                "ConnectionStrings__MonevalConnection=Server=runtime-moneval;Database=moneval;",
                target.read_text(encoding="utf-8"),
            )

    def test_preflight_rejects_kv_secret_without_jwt_key(self):
        role_id = "moneval-staging-role"
        secret_id = "moneval-staging-secret"
        values = {
            "VAULT_ADDR": "https://vault.example",
            "VAULT_ROLE_ID": base64.b64encode(role_id.encode()).decode("ascii"),
            "VAULT_SECRET_ID": base64.b64encode(secret_id.encode()).decode("ascii"),
            "Vault__MountPoint": "kv",
            "Vault__SecretPath": "moneval/staging/appsettings",
        }

        for secret_data in ({}, {"ConnectionStrings": {"DefaultConnection": "test"}}):
            with self.subTest(secret_data=secret_data):
                responses = [
                    FakeResponse({"auth": {"client_token": "test-token"}}),
                    FakeResponse({"data": {"data": secret_data}}),
                ]

                def fake_opener(request, timeout):
                    return responses.pop(0)

                with self.assertRaisesRegex(
                    vault.VaultPreflightError, "Jwt:Key"
                ):
                    vault.preflight_vault(values, opener=fake_opener)

    def test_preflight_uses_runtime_environment_when_config_is_not_in_vault(self):
        values = {
            "VAULT_ADDR": "https://vault.example",
            "VAULT_ROLE_ID": base64.b64encode(b"role").decode("ascii"),
            "VAULT_SECRET_ID": base64.b64encode(b"secret").decode("ascii"),
            "Vault__MountPoint": "kv",
            "Vault__SecretPath": "moneval/staging/appsettings",
            "ConnectionStrings__DefaultConnection": "Server=sql.example;Database=nomaosdb;",
            "ConnectionStrings__MonevalConnection": "Server=sql.example;Database=moneval;",
            "NOMAOS_Jwt__Issuer": "https://staging.nomaos.com",
            "NOMAOS_Jwt__Key": "unit-test-only-hs256-signing-key-with-more-than-32-bytes",
            "NOMAOS_Outbox__TopicArn": "arn:aws:sns:eu-west-1:123456789012:moneval",
        }
        responses = [
            FakeResponse({"auth": {"client_token": "test-token"}}),
            FakeResponse({"data": {"data": {
                "Jwt": {"Key": "", "Audience": "nomaos-staging"}
            }}}),
        ]

        vault.preflight_vault(values, opener=lambda request, timeout: responses.pop(0))

    def test_preflight_rejects_missing_jwt_database_or_outbox_configuration(self):
        values = {
            "VAULT_ADDR": "https://vault.example",
            "VAULT_ROLE_ID": base64.b64encode(b"role").decode("ascii"),
            "VAULT_SECRET_ID": base64.b64encode(b"secret").decode("ascii"),
            "Vault__MountPoint": "kv",
            "Vault__SecretPath": "moneval/staging/appsettings",
        }
        cases = (
            ("Jwt:Issuer", {
                "Jwt": {"Key": "unit-test-only-hs256-signing-key-with-more-than-32-bytes", "Audience": "audience"},
                "ConnectionStrings": {
                    "DefaultConnection": "Server=sql.example;Database=nomaosdb;",
                    "MonevalConnection": "Server=sql.example;Database=moneval;",
                },
                "Outbox": {"TopicArn": "arn:aws:sns:eu-west-1:123456789012:moneval"},
            }),
            ("Jwt:Audience", {
                "Jwt": {"Key": "unit-test-only-hs256-signing-key-with-more-than-32-bytes", "Issuer": "issuer"},
                "ConnectionStrings": {
                    "DefaultConnection": "Server=sql.example;Database=nomaosdb;",
                    "MonevalConnection": "Server=sql.example;Database=moneval;",
                },
                "Outbox": {"TopicArn": "arn:aws:sns:eu-west-1:123456789012:moneval"},
            }),
            ("ConnectionStrings:DefaultConnection", {
                "Jwt": {"Key": "unit-test-only-hs256-signing-key-with-more-than-32-bytes", "Issuer": "issuer", "Audience": "audience"},
                "ConnectionStrings": {"MonevalConnection": "Server=sql.example;Database=moneval;"},
                "Outbox": {"TopicArn": "arn:aws:sns:eu-west-1:123456789012:moneval"},
            }),
            ("ConnectionStrings:MonevalConnection", {
                "Jwt": {"Key": "unit-test-only-hs256-signing-key-with-more-than-32-bytes", "Issuer": "issuer", "Audience": "audience"},
                "ConnectionStrings": {"DefaultConnection": "Server=sql.example;Database=nomaosdb;"},
                "Outbox": {"TopicArn": "arn:aws:sns:eu-west-1:123456789012:moneval"},
            }),
            ("Outbox:TopicArn", {
                "Jwt": {"Key": "unit-test-only-hs256-signing-key-with-more-than-32-bytes", "Issuer": "issuer", "Audience": "audience"},
                "ConnectionStrings": {
                    "DefaultConnection": "Server=sql.example;Database=nomaosdb;",
                    "MonevalConnection": "Server=sql.example;Database=moneval;",
                },
            }),
        )

        for missing_key, payload in cases:
            with self.subTest(missing_key=missing_key):
                responses = [
                    FakeResponse({"auth": {"client_token": "test-token"}}),
                    FakeResponse({"data": {"data": payload}}),
                ]
                with self.assertRaises(vault.VaultPreflightError) as caught:
                    vault.preflight_vault(values, opener=lambda request, timeout: responses.pop(0))
                self.assertIn(missing_key, str(caught.exception))

    def test_preflight_rejects_missing_app_role_credential(self):
        with self.assertRaises(vault.VaultPreflightError):
            vault.preflight_vault(
                {
                    "VAULT_ADDR": "https://vault.example",
                    "VAULT_ROLE_ID": "",
                    "VAULT_SECRET_ID": "c2VjcmV0",
                }
            )


if __name__ == "__main__":
    unittest.main()
