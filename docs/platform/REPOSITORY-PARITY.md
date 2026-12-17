# Repository parity and correction plan

Repository: Agrovesto/monitoring-and-evaluation-as-service
Service identity: moneval
Target: dev

## File-by-file implementation map
M&E: Observability/TelemetryRegistration.cs and SerilogConfiguration.cs; API/HealthChecks/* for SQL, Vault, outbox, disk and startup readiness; Shared/Agrovesto.Backend.API/Hosting/NomaosMicroserviceHost.cs; .github/workflows/{dev,staging,prod}.yml and .github/ecs/*.

All repositories also contain:
- Shared/Agrovesto.Backend.API/Agrovesto.Backend.API.csproj: shared web/API dependencies and host.
- Shared/Agrovesto.Backend.Core/Agrovesto.Backend.Core.csproj: domain-neutral models and primitives.
- Shared/Agrovesto.Backend.Infrastructure/Agrovesto.Backend.Infrastructure.csproj: database, AWS, cache, Vault and external integrations.
- Service API project: service composition root and service-specific dependencies.
- Test project: unit/integration and health/telemetry tests.
- global.json, Dockerfile, .github/workflows, .github/ecs and .github/scripts: SDK/runtime and release contracts.

## Shared API file-level comparison

| Platform concern | M&E implementation | Wallet implementation | Onboarding implementation | Input implementation | Convergence action |
|---|---|---|---|---|---|
| Telemetry registration | API/Observability/TelemetryRegistration.cs | Shared API/Extensions/ObservabilityExtensions.cs | Shared API/Extensions/OpenTelemetryExtensions.cs | Shared API/Hosting/NomaosMicroserviceHost.cs (inline registration) | Keep one host-facing registration shape; standard resource attributes, ASP.NET/HTTP/SQL/Redis/runtime/process instrumentation, OTLP HTTP/protobuf and sampling config. |
| Logging | API/Observability/SerilogConfiguration.cs; redaction policy and OTLP sink | Shared API/Extensions/ObservabilityExtensions.cs; Serilog console/file/optional CloudWatch | Shared API/Extensions/RequestLoggingExtensions.cs and OperationalLogging.cs; SafeJsonFormatter and field allowlist | Shared host configures Serilog JsonFormatter and ActivityTraceEnricher | JSON stdout, trace/span correlation, allowlist/redaction; Alloy filelog to Loki. Do not send secrets or raw request payloads. |
| Business metrics | MonevalTelemetry | NomaosDiagnostics and ApiMetricsFilter | AppMetrics and operations meter | ApplicationUptime meter; business metrics still need extension | Keep service-specific counters/histograms but standardize Meter identity and bounded labels. |
| Health registration | API/HealthChecks/* plus StartupTracker/health endpoint mapping | Shared API/Extensions/HealthCheckExtensions.cs and HealthChecks/* | Shared API/Extensions/HealthCheckExtensions.cs and HealthChecks/* | Shared API/Hosting/NomaosMicroserviceHost.cs plus HealthChecks/* | Same endpoint names, readiness tags, status mapping and dependency timeouts. |
| Health response | HealthCheckResponseWriter / health endpoint writer | Shared API/HealthChecks/HealthCheckResponseWriter.cs | HealthCheckJsonResponseWriter | HealthResponseWriter | Normalize JSON field names, timestamp format, duration units and secret-safe descriptions; add contract tests. |
| Vault | Vault secret availability check and configuration provider | Shared API/Extensions/VaultConfigurationExtensions.cs plus new VaultEndpointHealthCheck | VaultHealthCheck and Vault configuration bootstrap | VaultEndpointHealthCheck and VaultConfigurationSettings | KV v2 + AppRole/workload identity; fail-fast required config; readiness checks actual Vault availability without exposing secrets. |
| Host/deployment | shared host plus EC2/SSM and ECS workflows | shared host plus EC2/SSM and ECS workflows | shared host plus EC2/SSM and ECS workflows | NomaosMicroserviceHost plus EC2/SSM and ECS workflows | Immutable ECR digest, OIDC, separate EC2/SSM and ECS paths, /health/ready cutover gate and rollback. |

The implementations are intentionally not copied wholesale. The convergence target is a shared contract and eventually a versioned internal platform package, not a single service-specific implementation transplanted into every repository.

## Cross-repository findings

| Concern | Divergence observed | Required common implementation |
|---|---|---|
| Target framework | M&E, Wallet and Input on net8.0; Onboarding API/test net10.0 but shared Core/Infrastructure net8.0 | net10.0 for every project |
| SDK/runtime | Different .NET 8 patch pins and image tags; Onboarding partial .NET 10 migration | SDK 10.0.405 and runtime 10.0.16 everywhere |
| OTel | Before migration: Wallet 1.9.0; M&E/Input 1.20.1; Onboarding 1.15.3 API plus older instrumentation | Core/exporter 1.22.0, stable ASP.NET/HTTP/SQL/runtime instrumentation 1.21.0, standard OTLP HTTP/protobuf; prerelease Process/Redis instrumentation deferred |
| Registration | M&E TelemetryRegistration; Wallet ObservabilityExtensions; Onboarding OpenTelemetryExtensions; Input host-inline setup | Common host extension contract |
| Logs | Serilog/CloudWatch/file/OTel sinks vary; Onboarding has strongest PII-safe logging | stdout JSON, common redaction/allowlist and trace correlation |
| Metrics | Input Prometheus exporter; M&E OTLP; Wallet custom metrics without same export contract | OTLP metrics to Alloy/Collector; collector exports to Prometheus |
| Health | Different registration names, response writers and dependency coverage | Same liveness/readiness/aggregate/uptime endpoints and JSON schema |
| Vault | Required-secret checks and readiness semantics differ | KV v2, secure identity, fail-fast config and no secret leakage |
| Deployment | EC2/SSM and ECS paths differ in health semantics/runtime config | EC2 staging through SSM; protected production ECS |
| CI | Some security/Sonar steps were allowed to fail without blocking; ImageSharp exception handling differed | Blocking build/test/coverage/Sonar/NuGet/Trivy/TruffleHog/Checkov gates, with only the documented ImageSharp exception |

## Missing, conflicting and duplicated implementations
1. Duplicated OTel setup/resource configuration across hosts.
2. Inconsistent OTLP transport and package versions.
3. Metrics export differs between direct Prometheus endpoint and OTLP collector.
4. Logging sinks/redaction differ and risk parallel divergent pipelines.
5. Health endpoint names, readiness tags, response writers and dependency probes differ.
6. Vault readiness and configuration precedence are not uniform.
7. Docker probes and ECS target-group probes do not consistently separate liveness from readiness.
8. CI scan steps sometimes use continue-on-error, making failed scans appear green.
9. SDK/runtime/project/test framework versions are not aligned.
10. Shared API/Core/Infrastructure project files repeat dependencies and can drift.

## Repository-specific correction plan
- Retarget all service, shared and test projects to net10.0; align global.json, workflow SDK and Docker images.
- Align Microsoft.AspNetCore, EF Core, Microsoft.Extensions and test-host packages to .NET 10 servicing; verify provider/tools/test-provider restore compatibility.
- Consolidate OTel registration for traces, metrics and logs; use standard OTLP configuration.
- Standardize redacted structured stdout logging and trace/span correlation; retain domain-specific metrics.
- Implement the common health response and dependency readiness contract; keep liveness dependency-free.
- Normalize Vault KV v2/AppRole and AWS default credential chain.
- Align EC2/SSM blue-green staging and protected ECS production deployment.
- Make security and Sonar quality gates blocking; publish coverage and audit reports.
- Review AWS SDK v3-to-v4 API/credential/serialization changes as a separate tested migration; do not force a blind major-version bump.
- Preserve the existing narrow SixLabors.ImageSharp 3.1.11 exception only while the licence constraint remains valid; track an owner and expiry, and do not waive other high/critical findings.
- Add parity tests and keep this document current.

## Validation status
This file records source review and the target architecture. It does not claim that build, tests, live Vault login, OTLP ingestion, EC2 deployment or ECS deployment has passed. Those checks must pass in the PR workflow and controlled deployment validation.
