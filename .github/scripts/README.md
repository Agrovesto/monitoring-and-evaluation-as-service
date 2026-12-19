# Moneval API staging release

The staging release workflow is `.github/workflows/staging.yml`. It uses the
runner-side SSM helper `.github/scripts/staging-ssm-command.sh` to validate
AWS/EC2/SSM readiness and execute the EC2-side blue/green release script
`.github/scripts/staging-deploy.sh`. The old root `deploy/` tree is not used
by this workflow. Production ECS configuration remains under `.github/ecs/`.

## Service identity and ports

| Setting | Value |
|---|---|
| Application | `moneval-api` |
| AWS region | `eu-west-1` |
| ECR repository | `agrovesto-dev-moneval` |
| EC2 instance selector | `Name=agrovesto-dev-os-apps` |
| Blue slot | `5015` |
| Green slot | `5016` |
| Nginx upstream map | `moneval_api_backend` |
| Nginx upstream file | `/opt/nomaos/nginx/upstreams/moneval_api.conf` |
| Edge health host | `dev-moneval-api.nomaos.com` |

The workflow resolves the selected ECR tag (by default `dev-latest`) to a
SHA-256 image digest and deploys the immutable digest, not the moving tag.

## GitHub configuration

Create or use the GitHub Environment named `dev` and configure the
`AWS_DEPLOY_ROLE_ARN` secret for GitHub Actions OIDC. The role must allow:

- `sts:GetCallerIdentity`;
- `ec2:DescribeInstances`;
- `ssm:DescribeInstanceInformation`, `ssm:SendCommand`, and
  `ssm:GetCommandInvocation`;
- ECR authentication and image description (`ecr:GetAuthorizationToken`,
  `ecr:DescribeImages`).

The EC2 instance profile must allow SSM Agent connectivity and ECR image pulls.
Do not use the GitHub Actions OIDC deploy role as the application's runtime
role. The application gets AWS credentials from the EC2 instance profile.

Set the optional GitHub Environment variables `STAGING_MONEVAL_API_ACTION`
(blank or `deploy` by default, or `rollback` for the other slot) and
`STAGING_MONEVAL_API_IMAGE_TAG` (defaults to `dev-latest`) to select the
manual workflow-dispatch operation and image tag. The workflow intentionally
uses environment variables rather than dispatch inputs to keep the GitHub
workflow parameter surface closed. The optional GitHub Environment variable
`HEALTH_URL` enables an external post-cutover health check. When it is configured and fails after a successful
SSM deployment, the workflow automatically sends a rollback command and still
reports the release as failed. Without `HEALTH_URL`, the in-host health checks
remain the release gate. Do not put Vault credentials or other secrets in
workflow inputs or variables.

## EC2 host prerequisites

The target EC2 instance must be running and registered as an online SSM managed
node. It must have:

- Docker, AWS CLI, `curl`, `wget`, `python3`, and access to the configured ECR
  repository;
- Docker networks `nomaos_edge` and `nomaos_data`;
- a running `agrovesto-nginx` container attached to `nomaos_edge`;
- Nginx configuration that includes
  `/opt/nomaos/nginx/upstreams/*.conf` and routes the Moneval vhost through
  `$moneval_api_backend`;
- the runtime environment file
  `/opt/nomaos/env/moneval-api.env`, or the supported flat-scalar JSON file
  `/opt/nomaos/env/moneval-api.json`.

Keep the runtime environment file root-owned with mode `0600`. It must contain
non-empty `VAULT_ADDR`, `VAULT_ROLE_ID`, and `VAULT_SECRET_ID`. The SQL
connection string and JWT key/issuer/audience may be supplied by the KV secret
or runtime configuration; the preflight validates all required application keys before image pull. `VAULT_ROLE_ID` and
`VAULT_SECRET_ID` must be Base64-encoded UTF-8 values; the application decodes
them before calling VaultSharp. `VAULT_ADDR` is the actual HTTP(S) endpoint and
is not Base64-encoded. Staging leaves `Vault:Uri` blank in
`appsettings.Staging.json`, making this host-side value the effective endpoint
for both the application and the preflight.

The deploy script normalizes legacy keys including `DB_CONNECTION_STRING`,
`VAULT_SECRET_PATH`, `VAULT_MOUNT_POINT`, `VAULT_ENVIRONMENT`,
`VAULT_SERVICE_NAME`, `VAULT_ENABLED`, and `REDIS_CONNECTION_STRING`
into the corresponding .NET configuration keys. Values must be scalar;
multiline and duplicate normalized keys are rejected.

The Moneval application supplies its staging Vault path in
`appsettings.Staging.json` (`moneval/staging/appsettings`). Before ECR image
pull or candidate-container creation, the deployment helper decodes the
Base64 AppRole values, performs an AppRole login, and verifies read access to
the KV v2 secret. Credentials and the Vault token are never printed. Invalid
credentials or missing KV policy access stop deployment before the inactive
slot is touched. The host-side runtime file supplies AppRole credentials. The connection string
can remain in Vault and is not required to be duplicated in the host file.
The deployment container receives `ASPNETCORE_ENVIRONMENT=Staging`,
`COMMIT_SHA`, and `GIT_SHA`. Its container liveness check uses
`/health/live`; the deploy script separately checks `/health/ready` from the
EC2 host and from Nginx before switching traffic.

## Deploy and rollback

- Pushes to `staging` deploy `dev-latest`, resolved to an immutable ECR digest.
- `workflow_dispatch` supports `action=deploy` or `action=rollback`; a manual
  deploy can select an ECR `image_tag`.
- Before sending a command, the helper validates the AWS caller identity, the
  EC2 instance state, and that SSM reports the node as online.
- A deployment creates and validates the inactive slot while the active slot
  continues serving. It checks Docker health, application readiness, Nginx
  reachability, and the edge health endpoint before committing the upstream
  and active-slot state.
- The previous slot remains running after a successful cutover so a manual or
  workflow-triggered rollback can switch traffic back to it.
- If candidate validation fails, Nginx remains on the active slot. If the
  cutover or edge check fails, the deploy script restores the previous Nginx
  upstream and active-slot state and removes the failed candidate.
- Runtime settings stay on the EC2 host; no credentials are passed as workflow
  inputs. The workflow transfers only the deployment script and non-secret
  release metadata through SSM.

The production ECS task-definition template and deployment notes are in
`.github/ecs/`.
