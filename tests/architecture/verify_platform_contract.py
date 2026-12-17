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
for project in projects:
    content = project.read_text(encoding="utf-8-sig", errors="replace")
    frameworks = re.findall(r"<TargetFrameworks?>(.*?)</TargetFrameworks?>", content, re.S)
    require(bool(frameworks), f"{project.relative_to(ROOT)} has no TargetFramework")
    require(all("net10.0" in value and "net8.0" not in value for value in frameworks),
            f"{project.relative_to(ROOT)} must target net10.0 only")

dockerfile = ROOT / "Dockerfile"
require(dockerfile.is_file(), "Dockerfile is missing")
if dockerfile.is_file():
    docker = dockerfile.read_text(encoding="utf-8", errors="replace")
    require("dotnet/sdk:10.0.405" in docker, "Docker build stage must use SDK 10.0.405")
    require("dotnet/aspnet:10.0.16" in docker, "Docker runtime stage must use ASP.NET 10.0.16")
    require("/health/live" in docker, "Docker HEALTHCHECK must use /health/live")
    require(re.search(r"^USER\s+\$?APP_UID|^USER\s+\d+", docker, re.M) is not None,
            "Container must run as non-root")

sources = list(ROOT.rglob("*.cs"))
source_text = "\n".join(p.read_text(encoding="utf-8", errors="replace") for p in sources)
for endpoint in ("/health/live", "/health/ready", "/health"):
    require(endpoint in source_text, f"Application source must register {endpoint}")
require("AddOpenTelemetry" in source_text, "OpenTelemetry registration is missing")
require("Vault" in source_text, "Vault integration/health contract is missing")
require("Serilog" in source_text or "AddOpenTelemetry" in source_text,
        "Structured logging integration is missing")

if errors:
    print("PLATFORM CONTRACT: FAILED")
    for error in errors:
        print(f" - {error}")
    sys.exit(1)
print(f"PLATFORM CONTRACT: PASSED ({len(projects)} projects inspected)")
