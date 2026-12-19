from __future__ import annotations

import unittest
from pathlib import Path

SCRIPT_PATH = Path(__file__).resolve().parents[1] / "staging-deploy.sh"


class StagingDeploymentContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.script = SCRIPT_PATH.read_text(encoding="utf-8")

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
