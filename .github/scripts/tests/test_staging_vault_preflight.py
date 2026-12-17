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
            FakeResponse({"data": {"data": {"Jwt": {
                "Key": "test-signing-key-0123456789abcdef",
                "Issuer": "nomaos-staging",
                "Audience": "nomaos-staging-clients",
            }, "Outbox": {"TopicArn": "arn:aws:sns:eu-west-1:353833416626:moneval-staging"}}}}),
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

        for secret_data in (
            {},
            {"ConnectionStrings": {"DefaultConnection": "test"}},
            {"Jwt": {"Key": "test-key", "Issuer": "nomaos-staging"}},
        ):
            with self.subTest(secret_data=secret_data):
                responses = [
                    FakeResponse({"auth": {"client_token": "test-token"}}),
                    FakeResponse({"data": {"data": secret_data}}),
                ]

                def fake_opener(request, timeout):
                    return responses.pop(0)

                with self.assertRaisesRegex(
                    vault.VaultPreflightError, "Jwt:"
                ):
                    vault.preflight_vault(values, opener=fake_opener)

    def test_preflight_rejects_missing_outbox_topic_arn(self):
        values = {
            "VAULT_ADDR": "https://vault.example",
            "VAULT_ROLE_ID": base64.b64encode(b"role").decode("ascii"),
            "VAULT_SECRET_ID": base64.b64encode(b"secret").decode("ascii"),
            "Vault__MountPoint": "kv",
            "Vault__SecretPath": "moneval/staging/appsettings",
        }
        responses = [
            FakeResponse({"auth": {"client_token": "test-token"}}),
            FakeResponse({"data": {"data": {"Jwt": {
                "Key": "test-key",
                "Issuer": "nomaos-staging",
                "Audience": "nomaos-staging-clients",
            }}}}),
        ]

        def fake_opener(request, timeout):
            return responses.pop(0)

        with self.assertRaisesRegex(vault.VaultPreflightError, "Outbox:TopicArn"):
            vault.preflight_vault(values, opener=fake_opener)

    def test_preflight_rejects_missing_jwt_audience(self):
        values = {
            "VAULT_ADDR": "https://vault.example",
            "VAULT_ROLE_ID": base64.b64encode(b"role").decode("ascii"),
            "VAULT_SECRET_ID": base64.b64encode(b"secret").decode("ascii"),
            "Vault__MountPoint": "kv",
            "Vault__SecretPath": "moneval/staging/appsettings",
        }
        responses = [
            FakeResponse({"auth": {"client_token": "test-token"}}),
            FakeResponse({"data": {"data": {"Jwt": {
                "Key": "test-key",
                "Issuer": "nomaos-staging",
            }}}}),
        ]

        def fake_opener(request, timeout):
            return responses.pop(0)

        with self.assertRaisesRegex(vault.VaultPreflightError, "Jwt:Audience"):
            vault.preflight_vault(values, opener=fake_opener)

    def test_preflight_rejects_weak_jwt_signing_key(self):
        values = {
            "VAULT_ADDR": "https://vault.example",
            "VAULT_ROLE_ID": base64.b64encode(b"role").decode("ascii"),
            "VAULT_SECRET_ID": base64.b64encode(b"secret").decode("ascii"),
            "Vault__MountPoint": "kv",
            "Vault__SecretPath": "moneval/staging/appsettings",
        }
        responses = [
            FakeResponse({"auth": {"client_token": "test-token"}}),
            FakeResponse({"data": {"data": {
                "Jwt": {
                    "Key": "short-key",
                    "Issuer": "nomaos-staging",
                    "Audience": "nomaos-staging-clients",
                },
                "Outbox": {"TopicArn": "arn:aws:sns:eu-west-1:353833416626:moneval-staging"},
            }}}),
        ]

        def fake_opener(request, timeout):
            return responses.pop(0)

        with self.assertRaisesRegex(vault.VaultPreflightError, "at least 32 UTF-8 bytes"):
            vault.preflight_vault(values, opener=fake_opener)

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
