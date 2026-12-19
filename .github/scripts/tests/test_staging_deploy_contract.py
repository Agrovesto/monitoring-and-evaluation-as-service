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

    def test_candidate_readiness_is_probed_inside_the_container(self) -> None:
        self.assertIn('docker exec "$container" curl', self.script)
        self.assertIn('"http://127.0.0.1:${port}${path}"', self.script)
        readiness_call = self.script.split("if ! wait_for_container_http", 1)[1][:160]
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

    def test_docker_image_defaults_and_exposes_moneval_slot_ports(self) -> None:
        self.assertIn("ASPNETCORE_HTTP_PORTS=5015", self.dockerfile)
        self.assertIn("EXPOSE 5015 5016", self.dockerfile)
        self.assertIn("ASPNETCORE_HTTP_PORTS:-5015", self.dockerfile)
        self.assertIn("port=5015", self.dockerfile)
        self.assertNotIn("ASPNETCORE_HTTP_PORTS=8080", self.dockerfile)
        self.assertNotIn("EXPOSE 8080", self.dockerfile)

    def test_readiness_and_nginx_checks_precede_upstream_cutover(self) -> None:
        readiness = self.script.index("if ! wait_for_container_http")
        nginx_check = self.script.index(
            'if ! docker exec "$NGINX_CONTAINER" wget', readiness
        )
        cutover = self.script.index("# NGINX UPSTREAM CUTOVER", nginx_check)

        self.assertLess(readiness, nginx_check)
        self.assertLess(nginx_check, cutover)

    def test_candidate_diagnostics_probe_container_and_nginx_network_paths(self) -> None:
        start = self.script.index("# CANDIDATE DIAGNOSTICS")
        end = self.script.index("# ACTIVE SLOT AND TARGET SELECTION", start)
        diagnostics = self.script[start:end]

        self.assertIn('docker exec "$container" curl', diagnostics)
        self.assertIn('docker exec "$NGINX_CONTAINER" wget', diagnostics)
        self.assertNotIn('"$ready_url"', diagnostics)
        self.assertNotIn('"$live_url"', diagnostics)


if __name__ == "__main__":
    unittest.main()
