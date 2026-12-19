# Platform Operations Runbook

This runbook applies to M&E, Wallet, Onboarding and Input. Keep environment-specific endpoints and credentials in the approved secret stores; never paste them into tickets, logs or chat.

## 1. Required runtime configuration

| Variable | Purpose | Rule |
|---|---|---|
| OTEL_SERVICE_NAME | Logical service identity | Set to moneval-api, wallet-api, onboarding-api or input-api |
| OTEL_EXPORTER_OTLP_ENDPOINT | Alloy/Collector OTLP endpoint | Inject per environment; do not hardcode |
| OTEL_EXPORTER_OTLP_PROTOCOL | Transport | http/protobuf by default; grpc only when explicitly configured |
| OTEL_EXPORTER_OTLP_HEADERS | Collector auth/tenant headers | Secret-store injection only |
| OTEL_TRACES_SAMPLER | Trace sampler | parentbased_traceidratio |
| OTEL_TRACES_SAMPLER_ARG | Production root trace ratio | Start at 0.1; tune from volume and incident needs |
| VAULT_ADDR | Vault address | Inject from environment/secret manager |
| VAULT_ROLE_ID | AppRole role id | Secret store only |
| VAULT_SECRET_ID | AppRole secret id | Secret store only; rotate on exposure |

Service version, deployment environment, service namespace and instance id are attached as resource attributes. Do not set user, account or transaction identifiers as resource attributes or metric labels.

## 2. Health probe triage

1. Call /health/live first. A failure means the process is not serving HTTP; inspect container state, process logs and restart reason.
2. If liveness is healthy but /health/ready returns 503, inspect the named dependency checks. Do not restart the service automatically for a downstream-only outage.
3. Call /health only from an approved internal diagnostic path. It must not be publicly exposed and must not return credentials, tokens, connection strings or stack traces.
4. Check /health/uptime to distinguish a recent restart from a sustained process.
5. Confirm ALB/ECS target health uses /health/ready, while Docker restart health uses /health/live.

A degraded optional dependency should not remove an otherwise ready service from rotation. A critical SQL, Vault or required messaging/cache dependency should.

## 3. Logs, metrics and traces

- Logs: query Loki by service, environment, level and bounded operation fields. Search by trace_id when correlating an individual request. Avoid queries by user/account identifiers.
- Metrics: inspect request rate, error ratio, latency percentiles, runtime saturation, dependency duration, outbox backlog and service-specific business counters.
- Traces: search Tempo/Jaeger by service, environment, operation, status and trace id. Confirm parent/child relationships and outbound dependency spans.
- Collector: check Alloy/Collector receiver/exporter health, queue saturation, retry/drop counters and backend connectivity. A service can be healthy while telemetry export is failing.
- Validate logs, metrics and traces independently; do not infer all three are healthy from a single green dashboard panel.

Never enable SQL statement capture, request-body capture or header capture in production to debug a trace. Use safe span attributes and correlation ids.

## 4. Vault and secret incidents

1. Verify the Vault endpoint and seal/standby state using the platform-approved health endpoint.
2. Verify AppRole role/secret identity is injected through the intended workload secret path; do not print or echo either value.
3. Confirm the configured KV v2 mount and secret path match the service environment.
4. Confirm the application loaded the required configuration and its readiness check is healthy.
5. Rotate credentials through the secret manager and restart/redeploy using the normal release workflow. Never edit a running container's environment or commit a replacement secret.

## Google Drive service-account credentials

Google Drive credentials must be supplied only at runtime:
- Preferred: mount the JSON credential from the approved secret manager and set GOOGLE_APPLICATION_CREDENTIALS to the mounted file path.
- Alternative: inject GOOGLE_DRIVE_CREDENTIALS_JSON from the secret manager. Never set it as a plain GitHub Actions variable or print it.
- GoogleDrive:CredentialsPath may point only to the mounted secret path; it must never point to a tracked repository file.
- If a service-account key is found in Git history, revoke/rotate it in Google Cloud immediately, update the secret manager, deploy the replacement and review repository history exposure. Deleting the file from a new commit does not revoke the key or erase previous commits.

## 6. EC2 / SSM staging release

1. Confirm the PR checks and dev ECR image scan passed.
2. Resolve the immutable image digest; do not deploy a mutable tag alone.
3. Run the staging deployment workflow using the approved GitHub environment and OIDC role.
4. Confirm the workflow resolves exactly one expected tagged EC2 instance and sends the deployment command through SSM.
5. Confirm the inactive blue/green slot starts, Docker liveness is healthy and /health/ready succeeds.
6. Confirm the Nginx upstream switches atomically and the external health check succeeds.
7. If post-cutover health fails, automatic rollback must restore the previous healthy slot. Capture the workflow run and deployment summary for investigation.

## 7. Production ECS release

1. Use the protected production branch/environment and required approval.
2. Build and scan the image, push an immutable digest and render the task definition.
3. Confirm ECS task role, execution role, Secrets Manager references, Vault config and OTLP config are correct.
4. Register the task definition, update the ECS service and wait for service stability.
5. Confirm ALB target health on /health/ready, service telemetry ingestion and application smoke tests.
6. If the service does not stabilize or health checks fail, roll back to the previous task definition/image digest.

EC2 SSM scripts and ECS task definitions are separate release mechanisms. Do not reuse EC2 instance credentials for ECS; use task roles and scoped OIDC roles.

## 8. CI failure triage

| Failed check | First investigation |
|---|---|
| SDK/restore/build | global.json, workflow SDK pin, package compatibility and NuGet audit output |
| Unit/integration tests | TRX artifact, failing test, test fixture/config and dependency mocks |
| Coverage | Cobertura/OpenCover artifact and changed production code; do not add broad exclusions |
| SonarQube | scanner logs, project key/host/token environment and quality gate details |
| NuGet audit | direct/transitive advisory, patched version, license and documented exception |
| Trivy | filesystem/image/IaC finding, fix availability and base image digest |
| TruffleHog | secret location, revoke/rotate first, then remove from git history as required |
| Checkov | Dockerfile, Terraform, ECS task definition and GitHub Actions permissions |
| Platform contract | SDK/project target, OTel package family, endpoint registration, Vault and health endpoint contract |

Do not set continue-on-error on a blocking scanner or quality gate to make the pipeline green. Upload artifacts on failure, but preserve the failing job status.

## 9. Operational acceptance checklist

- [ ] /health/live succeeds and contains no dependency probes.
- [ ] /health/ready checks all required dependencies and returns 503 when a critical dependency is unavailable.
- [ ] Vault secrets load without logging secret values.
- [ ] Structured logs arrive in Loki with trace_id/span_id.
- [ ] Traces arrive in Tempo/Jaeger and include HTTP, SQL and outbound HTTP spans.
- [ ] Metrics arrive in Prometheus with bounded labels.
- [ ] Docker runs non-root and uses the liveness healthcheck.
- [ ] EC2/SSM blue-green rollback and ECS rollback are tested in non-production.
- [ ] CI build, tests, coverage, Sonar, NuGet, Trivy, TruffleHog and Checkov gates pass.
