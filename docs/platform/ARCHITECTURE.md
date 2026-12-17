# Nomaos .NET Service Platform Standard

## Objective
M&E, Wallet, Onboarding and Input retain their domain logic but share one enforceable platform contract for runtime, telemetry, health, secrets, delivery, security and tests.

Baseline: .NET 10 LTS, SDK 10.0.405 and runtime 10.0.16 (December 2026 servicing baseline). Every service, Shared Core, Infrastructure, API and test project must target net10.0. Pin SDK in global.json and use the same SDK in GitHub Actions and Docker build stages.

## Target architecture
HTTP/background work -> ASP.NET Core host -> structured logs, traces, metrics, health and Vault configuration -> OTLP HTTP/protobuf (4318; gRPC 4317 only by explicit config) -> Grafana Alloy/OpenTelemetry Collector -> Loki (logs), Prometheus (metrics), Tempo or Jaeger (traces) -> Grafana dashboards and alerts.

Applications export OTLP; they do not write directly to Loki, Prometheus or Tempo. Alloy/Collector owns routing, batching, retries, tenant headers and backend credentials. Container stdout remains the operational log stream and is collected by the platform agent. Do not create per-service Loki credentials.

## OpenTelemetry contract
Every service registers traces, metrics and logs using OpenTelemetry and one resource identity:
- service.name: moneval-api, wallet-api, onboarding-api or input-api.
- service.version: assembly/informational version.
- deployment.environment.name: normalized environment.
- service.namespace: agrovesto.
- service.instance.id: runtime-generated identity, never a user/account identifier.

Required instrumentation: ASP.NET Core, HttpClient, SQL client, runtime/process metrics and Redis where used. Add domain ActivitySource/Meter instruments. Export traces and metrics through OTLP using standard OTEL_EXPORTER_OTLP_* variables. Default protocol is HTTP/protobuf; endpoint and auth headers are injected per environment, never hardcoded. Use parent-based ratio sampling, configurable per environment. Logs must retain trace_id/span_id so Loki entries can be correlated with Tempo/Jaeger traces.

Logs are structured JSON to stdout with timestamp, level, message template, exception, service identity, environment, trace_id and span_id. Apply a shared allowlist/redaction policy. Never log passwords, Vault tokens, AppRole SecretIDs, connection strings, OTPs, JWTs, authorization headers, request/response bodies, bank/account identifiers or raw PII. Never use high-cardinality metric labels such as user IDs, transaction references, phone numbers or account numbers.

Loki is a collector destination, not an application package. Validate logs, traces and metrics ingestion independently; a healthy collector socket does not prove backend ingestion.

## Health contract
- GET /health/live: process liveness only. No SQL, Redis, Vault, SNS, S3 or downstream checks. Docker healthcheck and restart policy use this endpoint.
- GET /health/ready: startup complete and all mandatory dependencies available. 200 when ready; 503 when not ready. ALB and ECS deployment acceptance use this endpoint.
- GET /health: aggregate diagnostic view, protected from public exposure; no secret values or connection strings.
- GET /health/uptime: uptime seconds and service identity.

Readiness includes SQL Server, Vault configuration/secret availability and service-critical dependencies actually used (Redis, SNS/SQS, S3, outbox). Optional dependencies must be explicitly tagged optional and return Degraded. Startup-in-progress is Unhealthy/503. Probes use short timeouts, cancellation tokens and bounded queries. Liveness stays green during downstream outages to prevent restart storms.

Stable JSON schema: status, service, environment, checkedAtUtc, totalDurationMs and checks[] containing name/status/durationMs/description. Do not return exception stack traces or secret-bearing messages to unauthenticated callers.

## Vault/configuration contract
Use Vault KV v2 and AppRole or an approved workload identity. Inject credentials securely through EC2/SSM or ECS Secrets Manager references; never commit them or pass them as Docker build args. Configuration precedence is defaults < appsettings < Vault < environment/secret injection, with non-empty environment overrides authoritative. Fail fast on missing required JWT, SQL, queue/topic and storage configuration. Do not duplicate Vault-sourced DB credentials in host files. Never print tokens, SecretIDs or secret payloads.

AWS SDK credential resolution must use the default credential chain so EC2 instance profiles and ECS task roles both work. Do not hardcode EC2-only credential providers.

## Container and deployment contract
Multi-stage Docker images use SDK 10.0.405 and ASP.NET runtime 10.0.16, run non-root, expose 8080 internally, include OCI source/revision/version labels, avoid secrets in layers and use /health/live for Docker HEALTHCHECK. Deploy immutable ECR digests.

EC2 dev/staging: GitHub Actions OIDC assumes a narrowly scoped role; resolve the tagged EC2 instance; SSM RunCommand executes an idempotent script; pull immutable ECR digest; start inactive blue/green candidate; test /health/ready; switch Nginx upstream atomically; verify externally; automatically roll back on failure.

Production ECS: protected production environment and OIDC; push immutable ECR image; render/register task definition; inject Vault and OTEL configuration through Secrets Manager; use ECS task role for AWS APIs; update ECS service; wait for stability; ALB target health uses /health/ready; roll back on failed deployment. Production deployment must not run from dev.

## CI/CD quality gates
PRs to dev must block on: SDK selection, restore/build of complete solution, unit/integration tests, TRX and Cobertura/OpenCover coverage, SonarQube analysis and blocking Quality Gate, NuGet audit including transitive dependencies, Trivy filesystem/dependency/image/IaC scans, TruffleHog, Checkov, Docker build and platform contract tests.

Coverage must enforce a measured baseline and ratchet toward 95% line and branch coverage; never fake coverage or exclude production code to pass. NuGet High/Critical findings block unless a documented, approved, time-bounded exception exists. Security scans and Sonar Quality Gate must not use continue-on-error. Upload reports with if: always(), but the gate itself must fail on scanner failure, missing reports or failed quality gate. Pin third-party Actions to reviewed full commit SHAs.

Dev branch push may publish to dev ECR. Staging is a separate approved SSM workflow. Production ECS is a separately protected workflow.

## Dependency governance
Centralize versions in Directory.Packages.props where practical. Keep Microsoft.AspNetCore, EF Core, Microsoft.Extensions and test-host families on the .NET 10.0.16 servicing line. Keep OpenTelemetry core/exporter packages on one stable release family and instrumentation packages on compatible stable releases. Do not add beta exporters without an ADR. Align EF provider, Design, Tools and test provider versions. Use packages.lock.json and locked restore once package compatibility is established.

Report outdated packages separately from vulnerabilities. Do not blindly upgrade every third-party dependency to a new major: review API changes, license, runtime support and transitive conflicts, then restore/build/test. Exceptions require an owner, expiry and compensating control.

## Business telemetry
Wallet: deposit/withdrawal/transfer counts and durations, authorization failures, webhook retries and reconciliation outcomes.
Onboarding: registration, KYC/verification, OTP and bulk-onboarding outcomes and latency.
Input: application submission/approval/disbursement outcomes, SNS/outbox backlog and delivery failures.
M&E: evaluation submission/processing, report generation latency and outbox backlog.
Use bounded labels only.

## Acceptance criteria
Every project targets net10.0; SDK/runtime pins match; traces/metrics/logs are verified at the collector/backends; logs are redacted and trace-correlated; health endpoints meet contract; Vault readiness checks required configuration without leaking secrets; EC2/SSM and ECS use immutable images, health gates and rollback; CI gates build/tests/coverage/Sonar/NuGet/Trivy/TruffleHog/Checkov; contract tests pass; runbooks are current.

This is a target specification. A source change does not prove successful build, runtime Vault login, telemetry ingestion or live EC2/ECS deployment; those must be verified by PR checks and controlled deployment tests.
