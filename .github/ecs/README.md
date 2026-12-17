# Input Financing on ECS Fargate

The production workflow is `.github/workflows/prod.yml`. It runs tests, builds the Docker image on pushes to `master`, pushes the immutable commit tag to ECR, registers a Fargate task definition, updates the configured ECS service, and waits for the service to become stable. The ECS service must already have its VPC subnets, security groups, load balancer/target group (if used), and desired count configured.

## GitHub configuration

Create a protected GitHub Environment named `production`. The workflow uses AWS region `eu-west-1`; configure the following environment variables there:

| Variable | Purpose |
|---|---|
| `PROD_ECR_REPOSITORY` | Existing ECR repository for this service |
| `PROD_ECS_CLUSTER` | Target ECS cluster |
| `PROD_ECS_SERVICE` | Target ECS service |
| `PROD_ECS_TASK_FAMILY` | Task definition family; defaults to `moneval-prod` |
| `ECS_EXECUTION_ROLE_ARN` | Environment-scoped ECS execution role (image pull, CloudWatch logs, and task secret retrieval) |
| `ECS_TASK_ROLE_ARN` | Environment-scoped application task role (AWS API access at runtime) |
| `PROD_ECS_LOG_GROUP` | CloudWatch log group; defaults to `/ecs/moneval-prod` |
| `PROD_VAULT_ADDR_SECRET_ARN` | Secrets Manager ARN supplying `VAULT_ADDR` to the task |
| `PROD_VAULT_ROLE_ID_SECRET_ARN` | Secrets Manager ARN supplying the Vault AppRole role ID |
| `PROD_VAULT_SECRET_ID_SECRET_ARN` | Secrets Manager ARN supplying the Vault AppRole secret ID |
| `PROD_MONEVAL_DATA_PROTECTION_EFS_FILE_SYSTEM_ID` | Encrypted EFS file-system ID for the shared Identity Data Protection key ring |
| `PROD_MONEVAL_DATA_PROTECTION_EFS_ACCESS_POINT_ID` | EFS access-point ID enforcing the key-ring directory and POSIX ownership |
| `PROD_OTEL_EXPORTER_OTLP_ENDPOINT` | Optional override; defaults to `http://alloy.monitoring.internal:4318` |
| `PROD_OTEL_EXPORTER_OTLP_PROTOCOL` | Optional; defaults to `http/protobuf` (use `grpc` with the `:4317` endpoint) |
| `PROD_OTEL_TRACE_SAMPLING_RATIO` | Optional; defaults to `0.1` |
| `PROD_OTEL_EXPORTER_OTLP_HEADERS_SECRET_ARN` | Optional Secrets Manager ARN for OTLP exporter headers (secret value uses `key=value` pairs separated by commas) |

Set `ECS_EXECUTION_ROLE_ARN` and `ECS_TASK_ROLE_ARN` as variables in the GitHub Environment that deploys the service. The production workflow uses these generic names, with the existing `PROD_ECS_EXECUTION_ROLE_ARN` and `PROD_ECS_TASK_ROLE_ARN` names retained as production fallbacks. This keeps role selection environment-scoped; an ECS dev workflow can use the same variable names with dev ARNs. The current ECS workflow/template remains production-specific for its other settings.

The current dev/staging deployment runs on EC2 rather than ECS. There, the application gets its runtime AWS credentials from the EC2 instance profile; attach a separate dev application role to that instance. Do not use the GitHub Actions `AWS_DEPLOY_ROLE_ARN` as the application's runtime role: that OIDC role is only for deployment operations. The app's AWS SDK credential chain automatically uses the runtime role supplied by ECS or EC2.

Add the GitHub Environment secret `AWS_DEPLOY_ROLE_ARN` for the GitHub Actions OIDC role. Do not put role credentials, Vault AppRole values, or OTLP authorization tokens in the repository or in workflow variables. The GitHub deploy role needs ECR push permissions, ECS task-definition registration and service-update permissions, and `iam:PassRole` for the task and execution roles. The ECS execution role needs access to the configured Secrets Manager secrets (and `kms:Decrypt` if customer-managed KMS keys are used). The application task role must allow the runtime AWS calls for the resources used by the service, including `sns:Publish` to the configured `Outbox:TopicArn`.

The task definition template is `.github/ecs/task-definition.template.json`. It defaults to Fargate, 0.5 vCPU / 1 GiB, and container port 8080. Adjust these resource values to match production requirements.

 
### Persistent Data Protection keys

ASP.NET Core Identity's default token providers use the Data Protection key ring. Moneval must
share that key ring across blue/green slots and ECS tasks; a container-local or ephemeral key
ring makes password-reset, email-confirmation and other protected tokens fail after a slot
switch, task replacement or request routed to another replica.

Production requires an encrypted EFS file system and an access point:
- Configure the two EFS GitHub variables above in the protected `production` Environment.
- The access point root must be writable by UID/GID `1654:1654`, matching the non-root
  application user in the runtime image. Set the access-point POSIX identity accordingly.
- Create EFS mount targets in every Availability Zone used by the ECS service subnets.
- Allow TCP 2049 from the ECS task security group to the EFS mount-target security group.
- Grant the ECS task role `elasticfilesystem:ClientMount` and
  `elasticfilesystem:ClientWrite` for this file system/access point. IAM authorization is
  enabled in the task definition.
- Keep the EFS file system encrypted at rest and use transit encryption (enabled in the task
  definition). Do not share the same access point with unrelated services.

The task mounts the access point at `/mnt/moneval-data-protection` and sets
`DataProtection:KeyRingPath` to that directory. Application startup fails closed if the
persistent path is missing or cannot be created.

Staging uses one persistent EC2 host directory at
`/opt/nomaos/state/moneval-api/data-protection`, mounted into both blue and green slots at
`/app/data-protection-keys`. Ensure `/opt/nomaos` is on persistent storage and preserve this
directory when replacing containers or updating the application.

## Vault

The service authenticates with AppRole using `VAULT_ADDR`, `VAULT_ROLE_ID`, and `VAULT_SECRET_ID` injected into the task by ECS. The KV v2 mount is `kv`; production uses:

```text
kv/moneval/prod/appsettings
```

Development and staging use the staging secret:

```text
kv/moneval/staging/appsettings
```

`Vault:SecretPath` accepts the full mount-prefixed path. The host removes the mount prefix before calling VaultSharp. By default, `Development`/`dev` and `Staging` resolve to the `staging` path; `Production`/`prod` resolve to the `prod` path. Local `Development`/`dev` skips Vault unless `Vault:Enabled=true` is set. Store the normal application configuration keys there, including `ConnectionStrings:DefaultConnection`, `Redis:ConnectionString`, JWT settings, and `Outbox:TopicArn`. ECS injects the AppRole values and, if configured, OTLP authorization headers through Secrets Manager.

## Telemetry, logs, and availability

- OpenTelemetry traces include ASP.NET Core requests, outbound `HttpClient` calls, and SQL client calls. The resource service name is `moneval`. The endpoint and protocol are set through the standard `OTEL_EXPORTER_OTLP_ENDPOINT` and `OTEL_EXPORTER_OTLP_PROTOCOL` variables; production defaults to HTTP/protobuf through Alloy. The trace sampling ratio is configurable.
- OpenTelemetry metrics are exported to Alloy over OTLP, alongside traces. This service does not expose a Prometheus scrape endpoint; configure Prometheus to scrape the collector's Prometheus endpoint if pull-based scraping is required.
- Health endpoints are `GET /health/live` (process-only liveness), `GET /health/ready` (readiness, including SQL Server), and `GET /health` (all registered checks). Health responses include process uptime in seconds. Docker/ECS container health checks use `/health/live` so a dependency outage does not cause a task-restart loop; configure the ECS load-balancer target-group health path as `/health/ready` so unready tasks stop receiving traffic.
- Application logs are structured JSON on stdout and include `service_name`, `service_environment`, `trace_id`, and `span_id`. Legacy `ILogService` business logs use the same host logger rather than opening a separate Elasticsearch/file sink. ECS forwards stdout to the configured CloudWatch log group. The existing Promtail/Loki pipeline collects that task log stream and sends it to Alloy; this service does not push logs directly to Loki.
- Availability can be calculated from the collector's Prometheus `up` series for the OTLP receiver/export pipeline. The service exports a custom `moneval.uptime` gauge over OTLP; the collector/backend determines how it is represented in Prometheus.

### Alloy and Loki endpoints

| Use | Production / monitoring network | Development Compose network |
|---|---|---|
| OTLP gRPC | `http://alloy.monitoring.internal:4317` | `http://alloy:4317` |
| OTLP HTTP/protobuf | `http://alloy.monitoring.internal:4318` | `http://alloy:4318` |
| Loki push via Alloy (Promtail/log collector destination) | `http://alloy.monitoring.internal:3100/loki/api/v1/push` | `http://alloy:3101/loki/api/v1/push` |
| Loki query API (Grafana/operations) | `http://loki.monitoring.internal:3100` | `http://loki:3100` |

For an application container on the development Compose network, use the Compose endpoints, for example:

```yaml
environment:
  OTEL_EXPORTER_OTLP_ENDPOINT: http://alloy:4318
  OTEL_EXPORTER_OTLP_PROTOCOL: http/protobuf
```

To use gRPC instead, set the endpoint to `http://alloy:4317` and the protocol to `grpc`. The Loki push URL is for the Promtail/log collector, not the application process; the query URL is for Grafana/operations. When a process runs directly on the EC2 host rather than in Compose, use the corresponding published port on `127.0.0.1`; those host ports are loopback-only by default. Do not use `localhost` from a container to reach Alloy or Loki.

Configure the existing Promtail collector's `clients[].url` to the production Loki push endpoint `http://alloy.monitoring.internal:3100/loki/api/v1/push`; in the Dev Compose network use `http://alloy:3101/loki/api/v1/push`. A Promtail JSON stage can extract the structured properties when processing the ECS log stream:

```yaml
pipeline_stages:
  - json:
      expressions:
        level: Level
        service_name: Properties.service_name
        trace_id: Properties.trace_id
        span_id: Properties.span_id
  - labels:
      service_name:
      level:
```

The application task does not expose `/metrics` for Prometheus scraping. Allow task egress to the configured Alloy OTLP endpoint (4317 for gRPC or 4318 for HTTP/protobuf); scrape Prometheus metrics from the collector instead.