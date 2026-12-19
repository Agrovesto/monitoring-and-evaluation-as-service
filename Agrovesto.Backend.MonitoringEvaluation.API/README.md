# Agrovesto.Backend.MonitoringEvaluation.API

Monitoring & Evaluation microservice. Exposes dataset/field/record/chart management under
`/api/v2/m-and-e` plus the probe surface described below.

- **Runtime**: .NET 8 (`global.json` pins SDK `8.0.423`, `rollForward: disable`)
- **Owner**: Nomaos platform
- **Depends on**: SQL Server (`monitoring_evaluation` schema), HashiCorp Vault, AWS SNS (outbox)

---

## Running locally

```bash
# 1. SDK must match global.json exactly
dotnet --version   # 8.0.423

# 2. Local config (no secrets)
cp Agrovesto.Backend.MonitoringEvaluation.API/appsettings.Local.json \
   Agrovesto.Backend.MonitoringEvaluation.API/appsettings.Local.json

# 3. Required values — Vault is off in Development, so supply these locally
export NOMAOS_ConnectionStrings__DefaultConnection='Server=localhost;Database=nomaos;User Id=sa;Password=...;TrustServerCertificate=True'
export NOMAOS_Jwt__Key='<32+ char dev key>'
export NOMAOS_Jwt__Issuer='nomaos-dev'
export NOMAOS_Jwt__Audience='nomaos-dev-clients'

# 4. Run
dotnet run --project Agrovesto.Backend.MonitoringEvaluation.API
```

Swagger: <http://localhost:53811/swagger> (from `launchSettings.json`).

## Tests

```bash
dotnet test tests/Agrovesto.Backend.MonitoringEvaluation.API.Tests -c Release \
  --collect "XPlat Code Coverage" \
  --results-directory ./TestResults

# HTML report
dotnet tool install -g dotnet-reportgenerator-globaltool
reportgenerator -reports:"TestResults/**/coverage.cobertura.xml" -targetdir:TestResults/html
```

Coverage floor is enforced in CI (`.github/workflows/moneval-ci.yml`, currently **45%** line
coverage on `Agrovesto.Backend.MonitoringEvaluation.API`). Raise the floor as the suite grows.

What is covered today:

| Area | Tests |
|---|---|
| `MandEFormulaEngine` — arithmetic, culture, chained/diamond formulas, self-reference, unknown keys, circular detection | `Formula/MandEFormulaEngineTests` |
| Dataset lifecycle — owner-type mapping, duplicate names, tenant stamping, overview counts | `Managers/MandEDatasetManagerTests` |
| Field rules — types, duplicates, computed formulas, select/reference validation, ordering | `Managers/MandEFieldManagerTests` |
| Records — typed coercion, required fields, computed fields, partial update, tenant checks | `Managers/MandERecordManagerTests` |
| Charts — definition persistence and aggregation | `Managers/MandEChartManagerTests` |
| Legacy catalog — activity types, sub-activities, field options | `Management/MandEActivityCatalogTests` |
| Vault — flattening, precedence, required keys, provider reload | `Configuration/VaultConfigurationTests` |
| Probes — SQL, Vault, startup, disk, outbox, response shaping | `HealthChecks/*` |
| Telemetry — option binding, sampler, instruments, lifecycle | `Observability/TelemetryTests` |

---

## Secrets: Vault

Configuration is layered, **highest priority first**:

1. Environment variables / command line (`NOMAOS_` prefix stripped)
2. **Vault** (`kv/<path from appsettings>`)
3. `appsettings.{Environment}.json`
4. `appsettings.json`

The path is defined **per environment in appsettings**, never hardcoded:

| Environment | File | `Vault:SecretPath` | `Vault:FailOnError` |
|---|---|---|---|
| Development | `appsettings.Development.json` | `moneval/dev/appsettings` | `false` |
| Staging | `appsettings.Staging.json` | **`moneval/staging/appsettings`** | `true` |
| Production | `appsettings.Production.json` | `moneval/prod/appsettings` | `true` |
| Any | override | `NOMAOS_Vault__SecretPath=...` | |

Credentials are read from the standard environment variables — **never** from config files:

```
VAULT_ADDR=https://dev-vault.agrovesto.com
VAULT_ROLE_ID=<base64 AppRole role id>
VAULT_SECRET_ID=<base64 AppRole secret id>
# or, for local debugging only:
VAULT_TOKEN=...
```

`VAULT_ROLE_ID` and `VAULT_SECRET_ID` are Base64-encoded UTF-8 values. The application
strictly decodes them before constructing the VaultSharp AppRole authentication method.
Do not provide the raw AppRole IDs in these variables. Invalid Base64 or non-UTF-8
credentials fail startup with a configuration error that does not disclose the value.

For staging, `appsettings.Staging.json` leaves `Vault:Uri` empty so the host-side
`VAULT_ADDR` is the effective endpoint. The staging deployment validates the AppRole
login and read access to the configured KV v2 secret before starting a candidate container.

Expected secret shape (KV v2, mount `kv`):

```jsonc
{
  "ConnectionStrings": {
    "DefaultConnection": "Server=...;Database=...;"
  },
  "Jwt": { "Key": "...", "Issuer": "...", "Audience": "..." },
  "Outbox": { "TopicArn": "arn:aws:sns:eu-west-1:123456789012:moneval" },
  "AWS": { "Region": "eu-west-1", "BucketName": "...", },   // no static keys — use the instance role
  "OpenTelemetry": { "Endpoint": "http://otel-collector:4317" },
  "CorsOrigins": "https://app.agrovesto.com,https://admin.agrovesto.com"
}
```

Connection strings are flattened to `ConnectionStrings:DefaultConnection`; JWT keys to
`Jwt:Key`; nested objects are supported to arbitrary depth.

`Vault:RequiredKeys` (default `Jwt:Key;Jwt:Issuer;Jwt:Audience;ConnectionStrings:DefaultConnection;Outbox:TopicArn`) is asserted after
the load — if a key is missing the service fails fast in staging/prod instead of booting broken.

A single read happens during startup; the last outcome is reported by the `vault-secrets` probe
and cached for `Vault:HealthCacheSeconds` so probes never hammer Vault.

---

## Probes and status endpoints

All endpoints are anonymous, `no-store`, and safe for load balancers.

| Endpoint | Purpose | Unhealthy when |
|---|---|---|
| `GET /api/v2/m-and-e/health/live` | **Liveness** | never (process answering = alive) |
| `GET /api/v2/m-and-e/health/ready` | **Readiness** | startup incomplete, SQL unreachable, secrets missing |
| `GET /api/v2/m-and-e/health/startup` | **Startup** | boot failed / still booting (503) |
| `GET /api/v2/m-and-e/health` | Aggregate, includes per-check detail | any `Unhealthy` check |
| `GET /api/v2/m-and-e/status` | Version, uptime, startup state, process stats | never |
| `GET /api/v2/m-and-e/uptime` | Same as `/status` | never |
| `GET /api/v2/m-and-e/metrics` | Prometheus scrape endpoint | 501 until a Prometheus exporter is configured; use OTLP metrics today |
| `GET /health`, `/health/live`, `/health/ready`, `/health/startup` | Root aliases used by the platform | same semantics |

`200` = Healthy **or** Degraded; `503` = Unhealthy. Degraded dependencies (outbox backlog, low
disk) never remove an instance from rotation.

Example:

```json
{
  "status": "Healthy",
  "service": "monitoring-evaluation",
  "version": "1.0.0",
  "timestamp": "2026-12-08T09:15:22.10Z",
  "duration_ms": 4.7,
  "uptime_seconds": 1834.22,
  "checks": {
    "sql-server":        { "status": "Healthy", "duration_ms": 1.9 },
    "vault-secrets":     { "status": "Healthy", "duration_ms": 0.1 },
    "outbox-queue":      { "status": "Healthy", "duration_ms": 2.4 },
    "startup":           { "status": "Healthy", "duration_ms": 0.1 }
  }
}
```

Registered checks: `sql-server` (critical), `vault-secrets` (critical), `outbox-queue`,
`disk-space`, `startup`. Tune under the `HealthChecks` config section.

---

## OpenTelemetry

Traces and metrics are exported over **OTLP/gRPC** to a collector (Tempo, Jaeger, Honeycomb,
Datadog agent — anything OTLP).

```jsonc
"OpenTelemetry": {
  "Enabled": true,
  "Endpoint": "http://otel-collector:4317",   // or set OTEL_EXPORTER_OTLP_ENDPOINT
  "Protocol": "Grpc",                          // or "HttpProtobuf"
  "Headers": "x-api-key=abc",                  // optional, for hosted backends
  "ConsoleExporter": false,                    // true for local debugging
  "Traces":  { "Enabled": true },
  "Metrics": { "Enabled": true },
  "Sampler": { "Type": "ParentBasedTraceIdRatio", "Ratio": 0.1 }
}
```

Details:

- **Resource attributes**: `service.name=monitoring-evaluation`, `service.version`,
  `deployment.environment`, `service.namespace=agrovesto.nomaos`, `host.name`.
- **Auto-instrumentation**: ASP.NET Core (incoming, `RecordException`), `HttpClient`
  (outgoing), runtime metrics (GC, thread pool, exceptions), Kestrel + hosting meters.
- **Custom instruments** (`Agrovesto.MonitoringEvaluation` meter/source): `moneval.datasets.created`,
  `moneval.fields.created`, `moneval.records.created|updated|rejected`,
  `moneval.formula.evaluations|failures|duration`, `moneval.charts.created`,
  `moneval.operation.duration`, `moneval.vault.secrets.loaded`, `moneval.startup.state`,
  `moneval.uptime`.
- **Sampling**: `ParentBasedTraceIdRatio` by default. `Ratio` is overridden by
  `OTEL_TRACES_SAMPLER_ARG` if set. `Type: "Latency"` samples slowly-executing traces
  regardless of ratio. Probe paths are excluded from tracing so they never pollute
  a sampled backend.
- **Logs**: Serilog also ships log records over OTLP to the same collector, carrying
  `trace_id` / `span_id` so logs, traces and metrics correlate in Grafana/Jaeger.

## Structured logging (Serilog)

Two-stage setup: a bootstrap logger (console) exists before configuration is read, so Vault
failures are visible; the full logger replaces it once config is loaded.

Every line carries `Service`, `ServiceVersion`, `Environment`, `MachineName`, `ProcessId`,
`ThreadId`, `TraceId`, `SpanId`. Request logs include method, path, status, elapsed, user id,
org code and client IP; `4xx` logs at Warning, `5xx` at Error, >2s at Warning.

Console is on by default. Optional sinks: rolling file (`Serilog:FileEnabled`, 14-day
retention) and OTLP (`Serilog:OpenTelemetryEnabled`). Secrets are never logged: authorization
headers, API keys, JWTs, connection strings, BVN/NIN/PIN markers are filtered.

Serilog's own diagnostics are piped to stderr through `SelfLog`.

---

## Configuration reference

```jsonc
{
  "Vault": {
    "Enabled": true, "Uri": "", "MountPoint": "kv", "SecretPath": "moneval/staging/appsettings",
    "KvVersion": 2, "FailOnError": true, "HealthCacheSeconds": 30,
    "RequiredKeys": "Jwt:Key;Jwt:Issuer;Jwt:Audience;ConnectionStrings:DefaultConnection"
  },
  "HealthChecks": {
    "DatabaseTimeoutSeconds": 5, "DatabaseFailureIsDegraded": false,
    "Disk":  { "Enabled": true, "DegradedBelowMegabytes": 2048, "UnhealthyBelowMegabytes": 256 },
    "Outbox":{ "Enabled": true, "PendingThreshold": 500, "FailedThreshold": 25 }
  },
  "Serilog": {
    "MinimumLevel": "Information", "ConsoleEnabled": true, "ConsoleMode": "Detailed",
    "FileEnabled": false, "OpenTelemetryEnabled": true, "RequestLogging": true
  },
  "CorsOrigins": "", "CorsAllowCredentials": false
}
```

---

## Container and ports

The image decides its listen port at **runtime**, so a single build serves both
blue/green slots. Nothing about the port is baked in:

| Slot  | Port | Where it comes from |
|-------|------|---------------------|
| blue  | 5015 | image default (`ASPNETCORE_HTTP_PORTS=5015`) |
| green | 5016 | orchestrator sets `ASPNETCORE_HTTP_PORTS=5016` |

```bash
docker build -f Agrovesto.Backend.MonitoringEvaluation.API/Dockerfile \
  --build-arg APP_VERSION=1.2.3 --build-arg GIT_SHA=$(git rev-parse --short HEAD) \
  -t moneval .

# blue slot
docker run -d -p 127.0.0.1:5015:5015 -e ASPNETCORE_HTTP_PORTS=5015 moneval

# green slot, same image
docker run -d -p 127.0.0.1:5016:5016 -e ASPNETCORE_HTTP_PORTS=5016 moneval
```

Configuration and secrets come from environment variables, so use `--env-file`
for the per-slot file:

```bash
docker run -d --env-file /opt/moneval/green.env -e ASPNETCORE_HTTP_PORTS=5016 moneval
```

`ASPNETCORE_URLS` also works if you prefer it (`http://0.0.0.0:5016`). Setting
`$APP_PORT` inside a `ENV ASPNETCORE_URLS=...` line does **not** work — .NET does
not expand expressions in that variable at runtime, which is why the image
carries no port in `ASPNETCORE_URLS`.

Runs as non-root (uid 1654), matching the ASP.NET runtime image's `APP_UID`. `HEALTHCHECK` probes
`/api/v2/m-and-e/health/live` on whichever port the container was told to use.
Publishing, promotion and rollback are covered in [`../deploy/README.md`](../deploy/README.md).

`APP_VERSION` and `GIT_SHA` are baked into the image and surface in `/api/v2/m-and-e/status`,
the `X-Service-Version` response header and the OpenTelemetry `service.version` resource
attribute. Locally they fall back to the assembly version and `unknown`.

## Known constraints

- The `Shared` projects are referenced as-is (this service is a carve-out). Tests and this
  host target only the M&E surface; the shared project still contains ~45 controllers that
  are filtered out at runtime by the controller allow-list.
- Does **not** apply EF migrations automatically at startup. The migrations assembly is shared
  with other services and contains schema changes outside Moneval's ownership. Verify
  `__EFMigrationsHistory` and apply only the approved pending migrations through the platform
  database release process; never run an unreviewed `dotnet ef database update` at startup.
- Set the OTLP collector endpoint with `OTEL_EXPORTER_OTLP_ENDPOINT` or `OpenTelemetry:Endpoint`; the standard environment variable takes precedence
  silently (logged once at startup).
- Staging runs blue (:5015) and green (:5016) on the same EC2 instance behind nginx; prod runs
  them as two ECS target groups behind one ALB listener. See `deploy/README.md`.
