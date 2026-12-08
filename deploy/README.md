# CI/CD — monitoring-evaluation

Three workflows, two deployment models, one blue/green convention.

```
 feature branch
      │  PR ──► dev.yml        tests · coverage · SonarQube · Trivy (deps + image) · build
      ▼
     dev ──► dev.yml (push)    + push image to ECR  (immutable tag dev-<sha>)
      │
      ▼
 staging.yml (auto)           pull image → blue/green on EC2 (5015 / 5016) → verify → nginx switch
      │
      ▼
 releases/vX.Y  PR ──► prod.yml  build + scan + push ECR (release candidate)
                push ─► prod.yml  blue/green on ECS (two target groups) → ALB switch
```

## Workflow reference

| Workflow | Trigger | What it does |
|---|---|---|
| `dev.yml` | PR → `dev` | build, **unit tests**, coverage, **SonarQube** (quality gate), **Trivy** fs scan (deps + secrets) and image scan, git-metadata summary, builds the image but **never pushes** |
| `dev.yml` | push → `dev` | everything above, then **pushes the image to ECR** (`dev-<sha>`, `<sha>`, `dev-latest`) and records the tag in SSM |
| `staging.yml` | on completion of a successful `dev` push, or manual | pulls the image from ECR, deploys to the **idle slot**, waits for `/health/ready`, **switches nginx**, stops the old container; automatic rollback on any failure |
| `prod.yml` | PR → `releases/**` | builds the image from the Dockerfile, scans it, **pushes to ECR** with an immutable tag, comments on the PR |
| `prod.yml` | push → `releases/**` | deploys that image to **ECS/Fargate with blue/green** (two target groups on the ALB); automatic rollback to the previous task set on failure |

The workflows are independent of the older `moneval-ci.yml`, which remains as a lightweight
build/test check. You can delete it once `dev.yml` is the required check.

## Ports: 5015 / 5016 are the blue and green slots

The **same image** runs in either slot. The port is resolved at runtime, never baked in,
because .NET does not expand `$APP_PORT` inside an `ENV ASPNETCORE_URLS=...` line — a
build-arg there becomes a literal string at runtime.

| Slot | Port | Where it runs | How the port is set |
|---|---|---|---|
| blue | **5015** | EC2 `moneval-blue`, ECS target group `…-blue` | image default |
| green | **5016** | EC2 `moneval-green`, ECS target group `…-green` | `ASPNETCORE_HTTP_PORTS=5016` |

On **EC2** the containers bind `127.0.0.1:<port>` and nginx owns :80/:443 — that is what makes
an instant switch possible. `bluegreen.sh` passes `ASPNETCORE_HTTP_PORTS` and `APP_PORT` to
`docker run`. On **ECS** the ALB forwards to the target group of the active slot and
`ecs_deploy.sh` writes `ASPNETCORE_HTTP_PORTS` into the task definition.

Both slots read their secrets from a per-slot file mounted into the container. That file is
passed with `--env-file`, **not** mounted at a path: `KEY=value` lines only become process
environment through `--env-file`, and the parameters use .NET's `Section__Key` form
(`ConnectionStrings__DefaultConnection`, `Jwt__Key`, …).

> If you would rather have the containers listen on 8080 and treat 5015/5016 as pure
> nginx/ALB ports, set `PORT_BLUE`/`PORT_GREEN` to `8080` in both workflows — nothing else
> in the scripts assumes 5015/5016.

---

## Setup

### 1. Branch protection on `dev`

Required status check: **`dev gate`** (`dev.yml` → job `dev-gate`). It aggregates test,
SonarQube, Trivy and image jobs so a single check protects the branch.

### 2. GitHub OIDC (no long-lived AWS keys)

In each AWS account create an IAM OIDC provider for `token.actions.githubusercontent.com`, then
a role whose trust policy is scoped to this repository:

```json
{
  "Version": "2012-10-17",
  "Statement": [{
    "Effect": "Allow",
    "Principal": { "Federated": "arn:aws:iam::<account>:oidc-provider/token.actions.githubusercontent.com" },
    "Action": "sts:AssumeRoleWithWebIdentity",
    "Condition": {
      "StringEquals": { "token.actions.githubusercontent.com:aud": "sts.amazonaws.com" },
      "StringLike": {
        "token.actions.githubusercontent.com:sub": [
          "repo:Agrovesto/monitoring-and-evaluation-as-service:ref:refs/heads/dev",
          "repo:Agrovesto/monitoring-and-evaluation-as-service:ref:refs/heads/releases/*",
          "repo:Agrovesto/monitoring-and-evaluation-as-service:environment:production",
          "repo:Agrovesto/monitoring-and-evaluation-as-service:environment:staging"
        ]
      }
    }
  }]
}
```

Permissions the role needs:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    { "Effect": "Allow",
      "Action": ["ecr:GetAuthorizationToken", "ecr:BatchCheckLayerAvailability",
                 "ecr:GetDownloadUrlForLayer", "ecr:BatchGetImage", "ecr:PutImage",
                 "ecr:InitiateLayerUpload", "ecr:UploadLayerPart", "ecr:CompleteLayerUpload",
                 "ecr:DescribeImages", "ecr:DescribeRepositories"],
      "Resource": "*" },
    { "Effect": "Allow", "Action": ["ssm:SendCommand"], "Resource": "*" },
    { "Effect": "Allow", "Action": ["ssm:GetCommandInvocation"], "Resource": "*" },
    { "Effect": "Allow",
      "Action": ["ssm:GetParameter", "ssm:PutParameter"],
      "Resource": "arn:aws:ssm:<region>:<account>:parameter/moneval/*" },
    { "Effect": "Allow", "Action": ["ec2:DescribeInstances"], "Resource": "*" },
    { "Effect": "Allow", "Action": ["ssm:DescribeInstanceInformation"], "Resource": "*" },
    { "Effect": "Allow",
      "Action": ["ecs:DescribeServices","ecs:DescribeTaskDefinition","ecs:RegisterTaskDefinition",
                 "ecs:CreateTaskSet","ecs:UpdateServicePrimaryTaskSet","ecs:DeleteTaskSet",
                 "ecs:DescribeTaskSets","ecs:UpdateService","ecs:ListServices"],
      "Resource": "*" },
    { "Effect": "Allow",
      "Action": ["elasticloadbalancing:DescribeRules","elasticloadbalancing:DescribeListeners",
                 "elasticloadbalancing:ModifyListener","elasticloadbalancing:DescribeTargetHealth",
                 "elasticloadbalancing:DescribeTargetGroups"],
      "Resource": "*" },
    { "Effect": "Allow", "Action": ["iam:PassRole"],
      "Resource": ["<ecs-execution-role-arn>", "<ecs-task-role-arn>"] }
  ]
}
```

### 3. Secrets and variables

**Secrets** (Settings → Secrets and variables → Actions → Secrets):

| Secret | Used by | Notes |
|---|---|---|
| `AWS_ROLE_TO_ASSUME` | all | role ARN from step 2 |
| `SONAR_TOKEN` | `dev.yml` | SonarQube analysis token |

**Variables** (same screen → Variables):

| Variable | Used by | Example |
|---|---|---|
| `AWS_REGION` | all | `eu-west-1` |
| `ECR_REPOSITORY` | all | `agrovesto/monitoring-evaluation` |
| `SONAR_HOST_URL` | `dev.yml` | `https://sonar.agrovesto.com` |
| `SONAR_PROJECT_KEY` | `dev.yml` | `agrovesto_monitoring-evaluation` |
| `STAGING_INSTANCE_ID` | `staging.yml` | `i-0abc…` |
| `STAGING_EC2_PATH` | `staging.yml` | `/opt/moneval` |
| `STAGING_URL` | `staging.yml` | `https://staging-moneval.agrovesto.com` |
| `ECS_CLUSTER` | `prod.yml` | `agrovesto-prod` |
| `ECS_SERVICE` | `prod.yml` | `monitoring-evaluation` |
| `ECS_TASK_FAMILY` | `prod.yml` | `monitoring-evaluation` |
| `ECS_CONTAINER_NAME` | `prod.yml` | `moneval` |
| `ECS_LISTENER_ARN` | `prod.yml` | ALB listener ARN |
| `ECS_TG_BLUE` / `ECS_TG_GREEN` | `prod.yml` | target group ARNs (ports 5015 / 5016) |
| `ECS_EXECUTION_ROLE_ARN` | `prod.yml` | task execution role |
| `ECS_TASK_ROLE_ARN` | `prod.yml` | task role |
| `ECS_SUBNETS` | `prod.yml` | comma separated |
| `ECS_SECURITY_GROUPS` | `prod.yml` | comma separated |
| `ECS_TARGET_SLOT` | `prod.yml` | `green` (default) |
| `PROD_URL` | `prod.yml` | `https://moneval.agrovesto.com` |

Create two GitHub **Environments**: `staging` and `production`. Put required reviewers on
`production` — the `prod.yml` deploy job targets that environment, so approval is enforced
before any traffic moves.

### 4. Staging instance prerequisites

The instance needs, once:

- Amazon Linux 2023 (or any distro with `docker`, `nginx`, `awscli`, `wget`)
- SSM Agent running and the instance **Online** in Systems Manager
- the instance profile allowed to call `ssm:GetParameter*` and `ecr:*` (pull)
- a security group that allows :80/:443 from the ALB and **no** inbound SSH needed
- the readiness probe path reachable locally: `/api/v2/m-and-e/health/ready`

Everything else is automated: `staging.yml` publishes `install-staging.sh` and `bluegreen.sh` to
SSM Parameter Store, `bootstrap_instance.sh` runs the installer through SSM Run Command, which
installs docker + nginx and writes `deploy.sh` to `/opt/moneval`.

### 5. Runtime secrets on the instance

Application secrets are **not** in the image and **not** in GitHub. Store one SecureString
parameter per environment and the instance reads it:

```bash
aws ssm put-parameter \
  --name /moneval/staging/env \
  --type SecureString \
  --value "ConnectionStrings__DefaultConnection=Server=…;
Jwt__Key=…;
Jwt__Issuer=nomaos-staging;
Jwt__Audience=nomaos-staging;
VAULT_ROLE_ID=…;
VAULT_SECRET_ID=…;
OTEL_EXPORTER_OTLP_ENDPOINT=http://collector:4317"
```

`install_staging.sh` writes it to `/opt/moneval/{blue,green}.env` (mode 600) and both
containers mount it. Because the app reads Vault with its own AppRole credentials, the SSM
parameter only needs to carry Vault credentials plus the two non-Vault escape hatches.

---

## Before the first build: .NET 8 is out of support

.NET 8 reached end of support on 10 November 2026. Microsoft no longer rebuilds the
`dotnet/sdk:8.0` and `dotnet/aspnet:8.0` images — `src/sdk/` in `dotnet/dotnet-docker`
now contains only `10.0` and `11.0`. Existing tags stay pullable, so builds still work,
but there are no further base-OS or CVE rebuilds, so the Trivy image scan will
accumulate findings over time.

The Dockerfile pins `sdk:8.0.423-bookworm-slim` to match `global.json`
(`"version": "8.0.423"`, `"rollForward": "disable"`). Do **not** bump the base image
without bumping `global.json` and the CI `setup-dotnet` input together, or the SDK will
not match and `dotnet restore` fails.

Moving to .NET 10 means retargeting every `net8.0` project, not just swapping the `FROM`
lines: both stages move together, and these families pin to ASP.NET/EF Core 8 —
`Microsoft.AspNetCore.*`, `Microsoft.EntityFrameworkCore.*`, `AspNetCore.HealthChecks.*`,
`EFCore.BulkExtensions`, `Microsoft.AspNetCore.Mvc.Testing`. Treat it as its own change.

## Blue/green mechanics

### Staging (EC2)

`deploy/scripts/bluegreen.sh` is the whole state machine. State lives in
`/opt/moneval/deploy-state.env`; the image tag per slot in `/opt/moneval/<slot>.image`.

```
deploy <image> <slot> <sha>   pull image, remove stale container, run on the slot port,
                              wait for /health/ready (180s), record the tag
switch <slot>                 refuses unless the container is running AND healthy,
                              rewrites /etc/nginx/conf.d/moneval-upstream.conf, nginx -t, reload
finalize <slot> <sha>         record active/previous in state, docker stop the old container
rollback [<slot>]             docker start the previous container, verify, switch, record state
status                        active/previous colour, per-slot container + health
```

Invariants enforced in code:

- traffic only moves **after** the new slot answers `/health/ready` with 2xx
- `switch` re-checks the container is running *and* healthy — a green slot with no container
  can never be pointed at
- a failed deploy removes the broken container so it cannot be restarted accidentally
- rollback is a container **start**, not a rebuild: seconds, not minutes
- `nginx -t` gates every config write; a bad config is never loaded

Tested locally against docker/nginx stubs: first deploy, second deploy, nginx switch, rollback
of a live slot, rollback after the previous container was stopped, and a **broken image that
fails health** (traffic stays on the old slot, `switch` also refuses).

### Production (ECS)

`deploy/scripts/ecs_deploy.sh`:

```
release <image> <slot>   register new task-definition revision → create task set on the green
                         target group → wait for ECS task-set-stable (the ALB health gate) →
                         modify the listener default action → delete the previous task set
rollback [<slot>]        move the listener back; the new task set is left intact so a
                         re-promote is a single listener change
status                   active slot + service counts
```

Release state is stored in SSM at `/<service>/moneval/release`, so a rollback works from a
different workflow run — or from a terminal at 3am:

```bash
aws elbv2 modify-listener --listener-arn <arn> \
  --default-actions Type=forward,TargetGroupArn=<previous-tg>
```

Images carry `APP_PORT` (5015/5016 per slot) plus SBOM and provenance attestations.

## Why the workflow does not roll back on its own failure

Both deploy scripts restore the previous slot themselves when a release fails health
checks, and they exit non-zero. The workflows therefore only run their `rollback` step
when the *deploy step itself succeeded* but something afterwards failed (the post-switch
smoke test, or a cancellation). Without that guard the pipeline would roll back twice and
land the service two releases behind.

## ECS task-set bookkeeping (prod)

`/moneval/release` in SSM holds five keys:

| key | meaning |
|---|---|
| `active_slot` / `active_task_set` | slot and task set currently serving traffic |
| `previous_slot` / `previous_task_set` | kept-running fallback; this is what rollback flips to |
| `in_flight_task_set` | non-`none` only between `create-task-set` and cutover |

At steady state two task sets stay alive so rollback is an ALB listener flip rather than a
rebuild; the task set from two releases ago is deleted at cutover. A failed release only
ever deletes the task set it created — it never touches the live one.

## Rollback runbook

| Situation | Action | Time |
|---|---|---|
| Staging deploy fails health check | automatic — workflow rolls back and fails the job | ~30 s |
| Staging needs manual rollback | Actions → `staging` → Run workflow → `action: rollback` | ~20 s |
| Production deploy fails | automatic — listener moves back to the previous task set | ~1 min |
| Production needs manual rollback | Actions → `prod` → Run workflow → `action: rollback` | ~2 min |
| Rollback to a specific older build | `staging`: `action: deploy`, `image_tag: dev-<sha>` · `prod`: `action: deploy`, `image_tag: vX.Y-sha` | ~2 min |
| Full emergency stop | move the ALB listener to a static "maintenance" target group / return 503 from nginx | seconds |

## Local testing of the deploy logic

Neither script needs AWS to be exercised:

```bash
bash -n deploy/scripts/*.sh           # syntax
# bluegreen.sh reads every external command by name, so PATH stubs for docker/nginx/wget/aws
# are enough to rehearse a full blue → green → rollback cycle.
```
