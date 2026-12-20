from __future__ import annotations

import unittest
from pathlib import Path

SCRIPT_PATH = Path(__file__).resolve().parents[1] / "staging-deploy.sh"
DOCKERFILE_PATH = SCRIPT_PATH.parents[2] / "Dockerfile"


class StagingDeploymentContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.script = SCRIPT_PATH.read_text(encoding="utf-8")
        cls.dockerfile = DOCKERFILE_PATH.read_text(encoding="utf-8")
        cls.script_root = SCRIPT_PATH.parents[2]

    def test_candidate_readiness_uses_a_supported_container_network_path(self) -> None:
        start = self.script.index("wait_for_container_http() {")
        end = self.script.index("# CANDIDATE DIAGNOSTICS", start)
        probe = self.script[start:end]

        probes_loopback = (
            'docker exec "$container" curl' in probe
            and '"http://127.0.0.1:${port}${path}"' in probe
        )
        probes_from_nginx = (
            'docker exec "$NGINX_CONTAINER" wget' in probe
            and '"http://${container}:${port}${path}"' in probe
        )
        self.assertTrue(
            probes_loopback or probes_from_nginx,
            "Readiness must probe either container loopback or the real Nginx-to-container path.",
        )

        readiness_call = self.script.split("if ! wait_for_container_http", 1)[1][:200]
        self.assertIn('"$TARGET_CONTAINER"', readiness_call)
        self.assertIn('"$TARGET_PORT"', readiness_call)
        self.assertIn('"$READY_PATH"', readiness_call)
        self.assertNotIn('wait_for_http "$READY_URL"', self.script)
        self.assertNotIn("READY_URL=", self.script)

    def test_candidate_does_not_depend_on_host_port_publishing(self) -> None:
        create_start = self.script.index("  docker create \\")
        image_arg = self.script.index('    "$DEPLOY_IMAGE"', create_start)
        create_block = self.script[create_start:image_arg]

        self.assertIn("--network nomaos_edge", create_block)
        self.assertNotIn("--publish", create_block)
        self.assertNotIn('127.0.0.1:${TARGET_PORT}', create_block)

    def test_blue_green_ports_are_selected_and_applied_to_candidate(self) -> None:
        self.assertIn('BLUE_PORT="${BLUE_PORT:-5015}"', self.script)
        self.assertIn('GREEN_PORT="${GREEN_PORT:-5016}"', self.script)
        self.assertIn('--expose "$BLUE_PORT"', self.script)
        self.assertIn('--expose "$GREEN_PORT"', self.script)
        self.assertIn('--env "ASPNETCORE_URLS=http://+:${TARGET_PORT}"', self.script)
        self.assertIn('--env "ASPNETCORE_HTTP_PORTS=${TARGET_PORT}"', self.script)
        self.assertIn('--env "HEALTHCHECK_PORT=${TARGET_PORT}"', self.script)
        self.assertIn(
            'assert_candidate_port_environment "$TARGET_CONTAINER" "$TARGET_PORT"',
            self.script,
        )

    def test_runtime_environment_files_cannot_override_slot_ports(self) -> None:
        self.assertIn("ASPNETCORE_URLS|ASPNETCORE_HTTP_PORTS|HEALTHCHECK_PORT", self.script)
        self.assertIn('if output_key in {', self.script)

    def test_migration_runs_before_candidate_creation_on_data_network(self) -> None:
        migration = self.script.index(
            'log "running the dedicated Moneval database migration artifact'
        )
        candidate = self.script.index("  docker create", migration)
        migration_block = self.script[migration:candidate]

        self.assertLess(migration, candidate)
        self.assertIn("--network nomaos_data", migration_block)
        self.assertIn('--env-file "$MIGRATION_ENV_FILE"', migration_block)
        self.assertIn('"$MIGRATOR_IMAGE"', migration_block)
        self.assertIn("--read-only", migration_block)
        self.assertIn("--cap-drop ALL", migration_block)

    def test_deployment_requires_an_immutable_migration_image(self) -> None:
        self.assertIn(
            ': "${MIGRATOR_IMAGE:?MIGRATOR_IMAGE is required for deploy mode}"',
            self.script,
        )
        self.assertIn(
            '[[ "$MIGRATOR_IMAGE" =~ @sha256:[a-f0-9]{64}$ ]]',
            self.script,
        )
        self.assertIn('rm -f "$MIGRATION_ENV_FILE"', self.script)
        self.assertIn("--export-connection-env-file /migration-connection.env", self.script)

    def test_migrator_uses_a_moneval_owned_baseline_and_migrations(self) -> None:
        migrator = self.script_root / "deployment" / "Moneval.Migrator" / "Program.cs"
        source = migrator.read_text(encoding="utf-8")

        self.assertIn(
            'const string BaselineMigration =',
            source,
        )
        self.assertIn(
            '"20261220100000_moneval_existing_m_and_e_baseline"',
            source,
        )
        self.assertIn(
            '"20261220101000_move_moneval_m_and_e_and_create_outbox"',
            source,
        )
        self.assertIn("MonevalDataContext", source)
        self.assertIn("ConnectionStrings__DefaultConnection", source)
        self.assertIn("ConnectionStrings__MonevalConnection", source)
        self.assertIn("ValidateSharedDatabaseAsync", source)
        self.assertIn('ExpectedSharedDatabaseName = "nomaosdb"', source)
        self.assertIn('ExpectedMonevalDatabaseName = "moneval"', source)
        self.assertIn("await db.Database.MigrateAsync();", source)

        staging_workflow = (self.script_root / ".github" / "workflows" / "staging.yml").read_text(
            encoding="utf-8"
        )
        self.assertIn("Agrovesto.Backend.MonitoringEvaluation.API", staging_workflow)
        self.assertNotIn("await db.Database.MigrateAsync(AddOutboxMetadataMigration)", source)

    def test_legacy_database_connection_targets_the_dedicated_moneval_store(self) -> None:
        self.assertIn("printf 'ConnectionStrings__MonevalConnection\\n'", self.script)
        self.assertIn(
            '"DB_CONNECTION_STRING": "ConnectionStrings__MonevalConnection"',
            self.script,
        )

    def test_ecr_credentials_are_removed_on_success_and_failure(self) -> None:
        cleanup = self.script.index("cleanup_on_failure() {")
        success_branch = self.script.index("if (( rc == 0 )); then", cleanup)
        logout_guard = self.script.index('if [[ "$ECR_LOGIN_ACTIVE" == true', cleanup)

        self.assertLess(logout_guard, success_branch)
        self.assertIn('docker logout "$REGISTRY"', self.script[cleanup:success_branch])
        self.assertIn("ECR_LOGIN_ACTIVE=false", self.script)
        self.assertIn('ECR_LOGIN_ACTIVE=true', self.script)

    def test_docker_image_defaults_and_exposes_moneval_slot_ports(self) -> None:
        self.assertIn("ASPNETCORE_HTTP_PORTS=5015", self.dockerfile)
        self.assertIn("EXPOSE 5015 5016", self.dockerfile)
        self.assertIn("ASPNETCORE_HTTP_PORTS:-5015", self.dockerfile)
        self.assertIn("port=5015", self.dockerfile)
        self.assertNotIn("ASPNETCORE_HTTP_PORTS=8080", self.dockerfile)
        self.assertNotIn("EXPOSE 8080", self.dockerfile)

    def test_readiness_check_precedes_upstream_cutover(self) -> None:
        readiness = self.script.index("if ! wait_for_container_http")
        cutover = self.script.index("# NGINX UPSTREAM CUTOVER", readiness)

        self.assertLess(readiness, cutover)
        self.assertIn('write_upstream "${TARGET_CONTAINER}:${TARGET_PORT}"', self.script[cutover:])

    def test_candidate_diagnostics_probe_container_and_nginx_network_paths(self) -> None:
        start = self.script.index("# CANDIDATE DIAGNOSTICS")
        end = self.script.index("# ACTIVE SLOT AND TARGET SELECTION", start)
        diagnostics = self.script[start:end]

        self.assertTrue(
            'docker exec "$container" curl' in diagnostics
            or 'command -v curl' in diagnostics
        )
        self.assertIn('docker exec "$NGINX_CONTAINER" wget', diagnostics)
        self.assertNotIn('"$ready_url"', diagnostics)
        self.assertNotIn('"$live_url"', diagnostics)


if __name__ == "__main__":
    unittest.main()
