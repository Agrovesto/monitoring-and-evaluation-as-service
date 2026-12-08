# EC2 staging release

The staging workflow is `.github/workflows/staging.yml`; it sends the small
EC2-side command in `staging-deploy.sh` through SSM. The old root `deploy/`
tree is no longer used. Production ECS configuration remains under
`.github/ecs/`.

## App and ports

Staging deploys the `moneval-api` image from the existing `agrovesto-dev-nomaos`
ECR repository. The blue container listens on **5015** and the green container
on **5016**, both inside the container and bound to the EC2 loopback interface.
The workflow resolves the ECR tag to a SHA-256 digest and deploys the digest,
not the moving `dev-latest` tag.

Configure the GitHub Environment named `dev` with the `AWS_DEPLOY_ROLE_ARN`
secret. Its OIDC role needs `ec2:DescribeInstances`, ECR image-description and
authentication permissions, plus `ssm:SendCommand` and
`ssm:GetCommandInvocation`. The EC2 instance profile needs SSM Agent access and
ECR pull permissions.

The EC2 host must be prepared with:

- Docker and AWS CLI, with an instance profile that can pull from the ECR
  repository;
- Docker networks `nomaos_edge` and `nomaos_data`;
- a running `agrovesto-nginx` container on `nomaos_edge`, configured to include
  `/opt/nomaos/nginx/upstreams/*.conf` and route the `moneval-api` vhost through
  `$input_api_backend`;
- `/opt/nomaos/env/moneval-api.env`, preferably, or the supported flat-scalar
  JSON file `/opt/nomaos/env/moneval-api.json`. Both contain the application
  runtime settings (Vault AppRole, database, and other required values). The
  staging command normalizes either format into a temporary Docker env file;
  keep the source file root-owned and mode `0600`. Do not put secrets in
  GitHub workflow inputs.

The app container joins both Docker networks, reads its runtime settings from
that EC2-side env file, and gets `ASPNETCORE_ENVIRONMENT=Staging` from the
workflow. It uses the image health check (`/health/live`) plus host and Nginx
readiness checks (`/health/ready`) before Nginx traffic is switched.

## Deploy and rollback

- Pushes to `staging` deploy the latest `dev-latest` image, resolved to an
  immutable ECR digest.
- `workflow_dispatch` offers `action=deploy` or `action=rollback`; a manual
  deploy can select an ECR tag with `image_tag`.
- A failed candidate health check leaves the active upstream unchanged. If the
  post-switch edge check fails, the workflow restores the previous upstream
  and active-slot state.
- After a successful cutover the previous slot is stopped and removed, and its
  now-unreferenced image is pruned. Only one slot runs at a time: the other one
  waits idle on its port for the next release, and the next deploy always goes
  into it. Logs for the retired slot stay on the host under
  `$NOMAOS_STATE_DIR/logs/$APP_NAME/<slot>` and are reused by the next deploy
  to that slot.
- This means a release cannot be rolled back to the immediately previous slot:
  it is gone. Downtime is still protected where it matters, because a candidate
  that fails its health check before cutover leaves the serving slot untouched.
- `action=rollback` converges rather than reverts. It starts the other slot from
  the image it was last created with and moves traffic to it; it does not fetch
  a new image. With the other slot already retired, it fails with "rollback
  target ... is not present"; use `action=deploy` with a known-good `image_tag`
  instead.

The production ECS task-definition template and its configuration notes are in
`.github/ecs/`.