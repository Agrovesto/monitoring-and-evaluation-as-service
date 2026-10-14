# deploy/ — Deployment & Operations Toolkit

Blue/green deployment on a Docker host with an nginx edge, plus local
development (SQL Server) and local observability (Alloy/Tempo/Loki/Prometheus/
Grafana) overlays. **Everything destructive happens through the scripts.**
Long-form operations procedures live in [`../docs/operations.md`](../docs/operations.md).

## Layout

```
deploy/
  Makefile                     make -C deploy <target> — thin wrappers over scripts
  compose/
    docker-compose.yml               base: edge + blue/green app (prod-shaped)
    docker-compose.local.yml         + disposable local SQL Server, relaxed env
    docker-compose.monitoring.yml    + OTLP collector & Grafana backends
    .env.example                     compose-level variables
  env/me-api.env.example       application environment template (secrets!)
  nginx/
    nginx.conf                   base config; closed-by-default 503 vhost
    conf.d/monitoring-evaluation.conf.template   rendered at deploy time
  scripts/
    lib.sh                       shared helpers (state layout, compose, waiters)
    bootstrap.sh                 one-time host prep (state dirs, env seed, edge)
    config-validate.sh           pre-flight validation of env/template/compose
    deploy.sh                    blue/green deploy with automatic safe rollback
    rollback.sh                  operator-driven restore of the previous image
    status.sh / logs.sh          runtime snapshot / log tails
    migrate.sh                   ef migrations script → review → sqlcmd apply
    backup.sh                    sqlcmd-based backup / verify / restore
    prune-images.sh              prune old images except the two live slots
  monitoring/                  collector/backend configs for the local profile
  ecs/task-definition.template.json   one-off ECS task-runner parity check
```

## Quick start (app host)

```bash
# 1. One-time prep (creates /opt/agrovesto/monitoring-evaluation/{env,nginx,state,...})
sudo deploy/scripts/bootstrap.sh
# 2. Edit the seeded env file with real secrets (0600, never committed):
sudoedit /opt/agrovesto/monitoring-evaluation/env/me-api.env
# 3. Pre-flight validation:
deploy/scripts/config-validate.sh
# 4. Deploy (rehearsal first):
IMAGE_REF=<registry>/nomaos-monitoring-evaluation-api:<tag> deploy/scripts/deploy.sh --dry-run
IMAGE_REF=<registry>/nomaos-monitoring-evaluation-api:<tag> deploy/scripts/deploy.sh
```

`deploy.sh` exit codes: `0` success · `1` fatal-but-safe (traffic never moved,
or byte-identical restore verified) · `2` CRITICAL restore failure — page
on-call · `70` concurrent deploy lock · `130` operator cancel.
See `../docs/operations.md` for the full contract.

## Local development

```bash
cp deploy/compose/.env.example deploy/compose/.env   # set MSSQL_SA_PASSWORD
make -C deploy up-local                              # edge + api(blue) + SQL Server
make -C deploy up-monitoring                         # + Alloy/Tempo/Loki/Prom/Grafana
# Grafana (anonymous viewer): http://127.0.0.1:3000
# Prometheus: http://127.0.0.1:9091   App (direct): http://127.0.0.1:8081
```

## Invariants (do not break)

- State directory layout is a contract: `$ME_STATE_DIR/{env,nginx/conf.d,state,snapshots,logs,data,backups}`.
- The edge **always** starts: with an empty `conf.d` the default vhost returns `503`.
- Traffic switches **only** after the new slot passes `/health/live`, `/health/ready`
  (body fragments including `"slot":"<target>"`), and `nginx -t`.
- Migrations are **never** applied at app startup: `migrate.sh generate` → human review → `migrate.sh apply`.
- The true delivery post-switch verify happens through the **edge**, not the slot port.
- Images are immutable: `:latest` warns; the pulled digest is recorded to `state/current_image`.
