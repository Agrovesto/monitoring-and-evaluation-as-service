#!/usr/bin/env python3
"""Static cross-service platform contract checks; runtime behaviour is covered by .NET tests."""
from pathlib import Path
import json, re, sys

ROOT = Path(__file__).resolve().parents[2]
errors = []

def require(condition, message):
    if not condition:
        errors.append(message)

global_json = ROOT / "global.json"
require(global_json.is_file(), "global.json is missing")
if global_json.is_file():
    sdk = json.loads(global_json.read_text(encoding="utf-8-sig")).get("sdk", {}).get("version")
    require(sdk == "10.0.405", f"global.json SDK must be 10.0.405, got {sdk!r}")

projects = list(ROOT.rglob("*.csproj"))
require(bool(projects), "No .csproj files found")
project_text = []
for project in projects:
    content = project.read_text(encoding="utf-8-sig", errors="replace")
    project_text.append(content)
    frameworks = re.findall(r"<TargetFrameworks?>(.*?)</TargetFrameworks?>", content, re.S)
    require(bool(frameworks), f"{project.relative_to(ROOT)} has no TargetFramework")
    require(all("net10.0" in value and "net8.0" not in value for value in frameworks),
            f"{project.relative_to(ROOT)} must target net10.0 only")

all_projects = "\n".join(project_text)
required_packages = (
    "OpenTelemetry.Extensions.Hosting",
    "OpenTelemetry.Exporter.OpenTelemetryProtocol",
    "OpenTelemetry.Instrumentation.AspNetCore",
    "OpenTelemetry.Instrumentation.Http",
    "OpenTelemetry.Instrumentation.SqlClient",
    "OpenTelemetry.Instrumentation.Runtime",
    "OpenTelemetry.Instrumentation.Runtime",
)
for package in required_packages:
    require(package in all_projects, f"Required telemetry package missing: {package}")
require("-beta" not in all_projects, "Beta NuGet dependencies are not permitted in the platform baseline")
require("OpenTelemetry.Exporter.Prometheus.AspNetCore" not in all_projects,
        "Direct Prometheus exporter is not part of the standard; export OTLP to the collector")

dockerfile = ROOT / "Dockerfile"
require(dockerfile.is_file(), "Dockerfile is missing")
if dockerfile.is_file():
    docker = dockerfile.read_text(encoding="utf-8", errors="replace")
    require("dotnet/sdk:10.0.405" in docker, "Docker build stage must use SDK 10.0.405")
    require("dotnet/aspnet:10.0.16" in docker, "Docker runtime stage must use ASP.NET 10.0.16")
    require("/health/live" in docker, "Docker HEALTHCHECK must use /health/live")
    require(re.search(r"^USER\s+\$?APP_UID|^USER\s+\d+", docker, re.M) is not None,
            "Container must run as a non-root user")

sources = list(ROOT.rglob("*.cs"))
source_text = "\n".join(p.read_text(encoding="utf-8", errors="replace") for p in sources)
for endpoint in ("/health/live", "/health/ready", "/health/uptime", "/health"):
    require(endpoint in source_text, f"Application source must register {endpoint}")
require("AddOpenTelemetry" in source_text, "OpenTelemetry registration is missing")
require("AddOtlpExporter" in source_text, "OTLP exporter registration is missing")
require("Vault" in source_text, "Vault integration/health contract is missing")
require("service.namespace" in source_text or "OTEL_SERVICE_NAMESPACE" in source_text or 'serviceNamespace: "agrovesto"' in source_text,
        "Common service.namespace resource identity is missing")
writer_files = [p for p in sources if p.name in ("HealthCheckEndpoints.cs", "HealthCheckResponseWriter.cs", "HealthCheckJsonResponseWriter.cs", "HealthResponseWriter.cs")]
require(bool(writer_files), "No health response writer found")
for writer in writer_files:
    content = writer.read_text(encoding="utf-8", errors="replace")
    for field in ("totalDurationMs", "uptimeSeconds", "durationMs", "ready", "timestamp"):
        require(field in content, f"{writer.relative_to(ROOT)} is missing common health field {field}")
    require("entry.Value.Data" not in content, f"{writer.relative_to(ROOT)} must not serialize health-check data")
    require("Exception.Message" not in content, f"{writer.relative_to(ROOT)} must not serialize exception messages")
require(any(token in source_text for token in ("JsonFormatter", "SafeJsonFormatter", "OpenTelemetryEnabled")),
        "Structured JSON/OTLP log pipeline is missing")

contract_workflow = ROOT / ".github/workflows/platform-contract.yml"
require(contract_workflow.is_file(), "Platform contract workflow is missing")
if contract_workflow.is_file():
    workflow = contract_workflow.read_text(encoding="utf-8", errors="replace")
    require("10.0.405" in workflow, "Platform workflow must install SDK 10.0.405")
    require("dotnet test" not in workflow, "Platform workflow must not duplicate the dedicated test/coverage suite")
    require("--vulnerable --include-transitive" in workflow, "Platform workflow must audit transitive NuGet vulnerabilities")

dev_workflow = ROOT / ".github/workflows/dev.yml"
require(dev_workflow.is_file(), "Dev workflow is missing")
if dev_workflow.is_file():
    dev = dev_workflow.read_text(encoding="utf-8", errors="replace")
    require("dotnet test" in dev, "Dev workflow must run the service test suite")
    require("coverage" in dev.lower(), "Dev workflow must collect and gate code coverage")
    step_blocks = re.findall(
        r"(?ms)^      - name: ([^\\n]+)\\n(.*?)(?=^      - name: |\\Z)",
        dev,
    )
    non_blocking_steps = [
        name.strip()
        for name, body in step_blocks
        if re.search(r"(?m)^        continue-on-error:\\s*true\\s*$", body)
    ]
    require(
        not non_blocking_steps,
        "Dev validation and notification steps must not use continue-on-error; optional Slack delivery must handle errors inline",
    )
    sonar_gate_steps = [
        body for name, body in step_blocks if "Sonar Quality Gate" in name
    ]
    require(bool(sonar_gate_steps), "Dev workflow must include the SonarQube quality gate")
    require(
        all("github.event_name != 'pull_request'" not in body for body in sonar_gate_steps),
        "SonarQube quality gate must run for pull-request validation",
    )

if errors:
    print("PLATFORM CONTRACT: FAILED")
    for error in errors:
        print(f" - {error}")
    sys.exit(1)
print(f"PLATFORM CONTRACT: PASSED ({len(projects)} projects inspected)")
