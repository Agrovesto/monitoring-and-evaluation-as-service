# Operations — Monitoring & Evaluation API

Single source of truth for operating the service: runtime contract, blue/green
deployments, alert thresholds and routing, runbooks, database maintenance,
and the parity matrix against the reference (Nomaos) deployment contract.

> Conventions: `$ME_STATE_DIR` defaults to `/opt/agrovesto/monitoring-evaluation`.
> Scripts live in `deploy/scripts/` and are wrapped by `make -C deploy <target>`.
> Exit-code contract below is normative and must not change without an ops review.

---

## Table of contents

1. [Runtime topology](#runtime-topology)
2. [Routing contract](#routing-contract)
3. [Deployment runbook](#runbook-deploy)
4. [Rollback runbook](#runbook-rollback)
5. [Incident runbooks](#incident-runbooks)
6. [Alerting — thresholds, ownership, routing](#alerting)
7. [Database: migrations, backup, restore](#database)
8. [Security operations](#security-operations)
9. [Local development & observability profile](#local-development)
10. [CI/CD integration](#cicd)
11. [Parity matrix — reference contract](#parity-matrix)
12. [Ownership](#ownership)

---

## Runtime topology

```
                    ┌──────────────────────────────────────────── Docker host
 Internet/LB ──► me-edge (nginx, :80) ──► me-api-blue (:8080, loopback diag 127.0.0.1:8081)
 (default 503    │  └ rendered vhost:                             │
  when no        │    upstream me-api-${ACTIVE_SLOT}               ├─ me-data-net (internal) ──► SQL Server (external or local overlay)
  app routed)    │                                                │
                 └─────────────────────────────────► me-api-green (:8080, loopback diag 127.0.0.1:8082)
```

- **Slots**: exactly two app containers (`me-api-blue`, `me-api-green`). One is
  *active* (edge upstream points at it); the other is stopped or the deploy
  candidate. The active slot is recorded in `$ME_STATE_DIR/state/active_slot`.
- **Networks**: `me-edge-net` (`172.30.0.0/24`, trusted for
  `X-Forwarded-*` → `ForwardedHeaders__KnownNetworks__0`) and `me-data-net`
  (`172.31.0.0/24`, `internal: true` in the base file).
- **State directory layout** (contract — scripts and CI depend on it):

```
$ME_STATE_DIR/
  env/me-api.env            0600 — live app environment (secrets; never committed)
  nginx/conf.d/             rendered vhost(s) mounted into me-edge
  state/{active_slot, current_image, deploy.lock, migrations/}
  snapshots/<UTCts>/{monitoring-evaluation.conf, active_slot, previous_image}
  snapshots/latest -> <UTCts>
  logs/{blue,green}/        app file sink per slot (json-file docker logs also available)
  backups/                  sqlcmd .bak output (retention: BACKUP_KEEP=14)
  data/mssql/               LOCAL overlay only
```

- **Health endpoints** (app): `/health/live` (minimal liveness body),
  `/health/ready` (dependency-checked; body contains
  `"status":"Healthy"`, `"service":"monitoring-evaluation-api"`,
  `"slot":"<slot>"`, and the deploy commit when `GIT_SHA` is set).
  Edge self-check: `/__edge_health_default` and (per-vhost) `/__edge_health`.

## Routing contract

1. The edge **always** runs. With an empty `conf.d/`, the default vhost
   answers `503` JSON (`deploy/nginx/nginx.conf`) — a closed-by-default posture.
2. The vhost is **rendered**, never hand-edited on the host:
   `deploy/nginx/conf.d/monitoring-evaluation.conf.template` with exactly the
   variables `${ACTIVE_SLOT}` and `${SERVER_NAME}` (envsubst list is exact;
   any leftover placeholder aborts the deploy).
3. Upstream selection: `server me-api-<ACTIVE_SLOT>:8080` — traffic switches
   by re-render + `nginx -t` + `nginx -s reload`, **never** by editing files
   inside the running edge container.
4. Trust boundary: the app only honors `X-Forwarded-*` from `me-edge-net`.
5. Pre-switch, the candidate is validated on its **container name** and its
   loopback diagnostic port; the definitive post-switch proof goes **through
   the edge** and asserts the body fragment `"slot":"<target>"` (plus
   expected commit when supplied).

## Runbook: deploy

**Preconditions** (all enforced by `deploy.sh` prechecks, listed for operators):

- `$ME_STATE_DIR/env/me-api.env` exists, mode `600`, and passes
  `deploy/scripts/config-validate.sh`.
- `docker compose config -q` renders cleanly with the target `ME_API_IMAGE`.
- Host has ≥300 MB free RAM and ≥1 GB free disk.

**Procedure**:

```bash
# 0. Optional rehearsal (stops after validation + snapshot + pull):
IMAGE_REF=<registry>/nomaos-monitoring-evaluation-api:<tag> \
  deploy/scripts/deploy.sh --dry-run

# 1. Deploy:
IMAGE_REF=<registry>/nomaos-monitoring-evaluation-api:<tag> \
  EXPECTED_COMMIT=<git sha> deploy/scripts/deploy.sh
#    Make: make -C deploy deploy IMAGE_REF=... EXPECTED_COMMIT=...
```

**What the script does** (fails safe at each numbered step):

1. Prechecks (env, perms, compose config, memory, disk).
2. Snapshot of the current vhost + active slot + current image into
   `state/snapshots/<UTCts>` (and `snapshots/latest`).
3. Pull image; verify architecture (`amd64` unless `EXPECTED_ARCH` overrides);
   warn on `:latest`; record `RepoDigests[0]`.
4. Start the **idle** slot from the new image (`--force-recreate`), wait for
   `/health/live` then `/health/ready` with required body fragments
   (`"status":"Healthy"`, `"service":"monitoring-evaluation-api"`, commit
   when `EXPECTED_COMMIT` is set), and confirm the edge can reach the slot.
5. Render vhost for the new slot → `nginx -t` → reload. Failure: restore the
   snapshot conf byte-for-byte and exit 1.
6. **Post-switch proof through the edge**: probe the public path and require
   `"slot":"<target>"`. Failure: restore snapshot conf → `nginx -t` → reload →
   verify the old slot serves again; if the restore itself fails, exit **2**
   (CRITICAL — page on-call), else exit **1**.
7. On success: update `state/active_slot` + `state/current_image`, drain
   (`DRAIN_SECONDS`, default 30s), stop the old slot (kept stopped; it is the
   next deploy target).

**Exit codes** (normative): `0` success · `1` fatal-but-safe (traffic never
moved, or byte-identical restore verified) · `2` CRITICAL restore failure —
page on-call immediately · `70` another deploy holds the lock
(`flock` on `state/deploy.lock`) · `130` operator cancel at a confirm prompt.

**Image immutability**: `IMAGE_REF` is mandatory; `:latest` triggers a warning;
the pulled digest is recorded. Deploy by digest in production:
`IMAGE_REF=<repo>@sha256:<digest>`.

**Deploy lock**: a concurrent `deploy.sh`/`rollback.sh` on the same host
exits `70` — wait for the in-flight run to finish or investigate
(`state/deploy.lock` is an `flock`; never delete it manually).

## Runbook: rollback

Use when the **new** slot is unhealthy in production or a regression is
found post-switch, *and the previous image still exists locally*.

```bash
deploy/scripts/rollback.sh            # interactive confirm
deploy/scripts/rollback.sh --yes      # unattended (CI): YES=1 via make -C deploy rollback
```

Sequence: read `snapshots/latest/previous_image` (must be non-empty) → confirm
→ start the idle slot on the previous image → ready-wait with slot-fragment →
restore/copy snapshot vhost (or re-render) → `nginx -t` + reload → post-switch
slot-fragment verification through the edge → update state → drain + stop the
failed slot. Exit codes mirror `deploy.sh`; exit **2** means the restore
verification failed — **page on-call**.

If the previous image is gone (e.g. over-aggressive pruning — see
`prune-images.sh`, which protects both live slots), pull it from the registry
first: `docker pull <previous-ref>`.

## Runbook: service-down (alert: `MonitoringEvaluationProbeDown`)

1. **Blast radius**: `deploy/scripts/status.sh` — edge up? which slot active?
   containers healthy?
2. **Edge alive, 503s?** The routed vhost may be missing (empty `conf.d`) —
   check `$ME_STATE_DIR/state/active_slot` and re-render:
   `deploy/scripts/bootstrap.sh` (it re-renders routing if a slot is recorded).
3. **App crash-looping?** `deploy/scripts/logs.sh` / `docker logs me-api-<slot>`;
   look for startup-time configuration validation failures (env file changed?).
   Roll back (`--yes` if scripted).
4. **Edge itself down?** `docker ps -a --filter name=me-edge`,
   `docker logs me-edge`; restart `dc up -d edge`.
5. **Database unreachable?** App `/health/ready` would return unhealthy while
   live stays 200 — check `me-data-net`, SQL Server availability, credentials.
6. Escalate per [Ownership](#ownership) if not resolved within the threshold
   window in the alerting table.

## Runbook: observability pipeline failure (alert: `MonitoringEvaluationOtelExporterSendFailed`)

Means Alloy cannot deliver at least one signal — **observability is degrading
while the app may look fine.** Check in order: Alloy container health/logs
(`docker logs me-alloy`), Tempo/Loki/Prometheus reachability from the
`me-data-net` (`docker exec me-alloy wget -qO- http://tempo:3200/ready`),
disk pressure on backend volumes. If the failure started with a config change,
re-render/restart Alloy with the last-known-good `config.alloy`.

## Runbook: certificate expiry (alerts: `...CertExpiringSoon/Critical`)

1. Confirm with the probe: `openssl s_client -connect <host>:443 -servername <host> </dev/null 2>/dev/null | openssl x509 -noout -dates`.
2. Renew through the certificate owner (see Ownership); replace the cert pair
   on the host; `dc exec -T edge nginx -s reload` (or full `dc up -d edge`).
3. Verify `probe_ssl_earliest_cert_expiry` advanced; silence expiry.

## Alerting

Prometheus rules: `deploy/monitoring/prometheus/rules/monitoring-evaluation.yml`.
**Every alert must have an owner and a runbook section here.**

| Alert | Severity | Threshold (default) | Owner | First action |
|---|---|---|---|---|
| `MonitoringEvaluationProbeDown` | critical | `probe_success == 0` > 2m | on-call SRE | [service-down runbook](#runbook-service-down-alert-monitoringevaluationprobedown) |
| `MonitoringEvaluationUpstream5xxHigh` | warning | 5xx/total > 5% for 10m | service owner | logs + recent deploy; consider rollback |
| `MonitoringEvaluationLatencyP95High` | warning | p95 > 2s for 15m | service owner | traces in Tempo; DB slow queries |
| `MonitoringEvaluationOtelExporterSendFailed` | critical | any send-failure rate > 0 for 2m | on-call SRE | [pipeline runbook](#runbook-observability-pipeline-failure-alert-monitoringevaluationotelexportersendfailed) |
| `MonitoringEvaluationOtelReceiverRefused` | warning | refused rate > 0 for 5m | on-call SRE | collector backpressure; scale/pause |
| `MonitoringEvaluationCertExpiringSoon` | warning | < 14 days | cert owner (Security) | [cert runbook](#runbook-certificate-expiry-alerts-certexpiringsooncritical) |
| `MonitoringEvaluationCertExpiringCritical` | critical | < 3 days | cert owner (Security) | [cert runbook](#runbook-certificate-expiry-alerts-certexpiringsooncritical) |

**Routing**: `team: monitoring-evaluation` label → platform alerting route.
Tune thresholds per environment by editing the rules file (local profile) —
thresholds are configuration, not code; log the change in the ops channel
and, when material, here.

**Log/metric/trace linkage** (Grafana datasources are pre-wired):
`trace_id`/`span_id` are carried as **Loki structured metadata** (never
labels — cardinality) and as Tempo exemplars on request metrics; log rows in
the overview dashboard deep-link into the trace view.

## Database

**Migrations — strict review-first model.** The application **never** applies
schema migrations at startup.

```bash
# 1. Generate idempotent SQL for review (needs the .NET SDK; CI or dev box):
deploy/scripts/migrate.sh generate            # → artifacts/migrations/<UTCts>.sql
# 2. Human review. Expand/contract discipline is REQUIRED:
#    destructive changes ship as: expand (add nullable/new) → deploy →
#    contract (drop) in a later release once old code is gone.
# 3. Apply from the app host (dry-run prints the sqlcmd plan; add --yes to run):
deploy/scripts/migrate.sh apply [-y] [--file <script.sql>]
```

`apply` parses the connection string from `$ME_STATE_DIR/env/me-api.env`
(never printed), runs `sqlcmd` via the `mcr.microsoft.com/mssql-tools` image
with `--network host` (the data network is intentionally `internal`), and
archives the applied script under `$ME_STATE_DIR/state/migrations/`.

**Backup** (app host; `sqlcmd` container against the live server):

```bash
deploy/scripts/backup.sh backup      # CHECKSUM + COMPRESSION → $ME_STATE_DIR/backups/<UTCts>-db.bak
deploy/scripts/backup.sh verify      # RESTORE VERIFYONLY on the newest .bak
deploy/scripts/backup.sh rowcount    # quick sys.partitions sanity check
```

Retention: newest `BACKUP_KEEP=14` backups kept. `verify` is part of the
backup flow — a backup that fails `VERIFYONLY` is **not** a backup.

**Restore** (destructive; needs `--confirm`):

```bash
deploy/scripts/backup.sh restore --file $ME_STATE_DIR/backups/<ts>.bak --confirm
# SINGLE_USER → RESTORE ... WITH REPLACE, CHECKSUM → MULTI_USER
deploy/scripts/backup.sh restore-fixup   # sp_change_users_login Report — orphaned users
```

After restore: run `restore-fixup`, then `status.sh` + the edge probe, and if
slots were mid-deploy, reconcile `state/active_slot` before the next deploy.

## Security operations

- **Secrets** live only in `$ME_STATE_DIR/env/me-api.env` (mode `600`) or the
  Vault (all-or-none `VAULT_*` set; path template
  `nomaos/monitoring-evaluation/<ENV>/appsettings`). The repo contains
  **placeholders only**; CI runs a secrets scan (Gitleaks).
- **Rotation**: update the env file → `config-validate.sh` → `deploy.sh` with
  the **current** image ref (env-only change still flows through blue/green so
  rollback stays a one-command operation). Rotate `Jwt__Key`,
  `InternalAccess__ApiKey`, DB password, and Vault token on the security
  calendar owned by the platform team.
- **Rate limiting**: enabled in staging/production (`RateLimiting__Enabled`);
  the local overlay disables it. Health probes are exempt from limiter
  partitions so monitoring never 429s.
- **Internal access**: API-key gated (`InternalAccess__ApiKey`) with CIDR
  allow-list (`InternalAccess__Cidr`, default the edge subnet).

## Local development

```bash
cp deploy/compose/.env.example deploy/compose/.env   # set MSSQL_SA_PASSWORD (local only)
make -C deploy up-local         # edge + blue api + disposable SQL Server (Developer edition)
make -C deploy up-monitoring    # + Alloy, Tempo, Loki, Prometheus, Blackbox, Grafana
make -C deploy down-local       # tear down
```

Grafana: `http://127.0.0.1:3000` (anonymous viewer; admin
`GRAFANA_ADMIN_USER/PASSWORD` in `.env`). Prometheus: `http://127.0.0.1:9091`.
Direct app: `http://127.0.0.1:8081` (blue). All UI ports bind to loopback.

**Log route invariants** (local profile): canonical ingestion is **stdout →
Loki** with JSON parsing of the app's single-line format. If a container is
switched to OTLP log export (`Observability__OtlpLogsEnabled=true`), label it
`me.logs.route=otlp` so the Docker scrape **drops** it — otherwise the same
event lands twice.

## CI/CD

| Workflow | Trigger | Gate |
|---|---|---|
| `.github/workflows/ci.yml` | PR/push to `devops`,`main` | restore (locked) → build `-warnaserror` → tests + coverage gate ≥95% line & branch on observability/health/config scopes (`tools/coverage_gate.py`) |
| `.github/workflows/secrets-scan.yml` | PR/push | Gitleaks |
| `.github/workflows/deploy.yml` | push `devops` (package) / dispatch (deploy) | build → Trivy (HIGH/CRITICAL fixable fails) → push GHCR immutable tag/digest → dispatch-only SSH preflight + blue/green deploy + status evidence |

Deploy credentials (host env `secrets.`): `DEPLOY_SSH_KEY`, `DEPLOY_HOST`,
`DEPLOY_USER` — environment-scoped (`staging`/`production`) with protection
rules; the repo copy at `/opt/agrovesto/monitoring-evaluation/repo` on the
host is the deploy anchor.

## Parity matrix

Contract vs. implementation. "Ref" = the deployment contract as captured in
the inspected-revision report of the Nomaos platform (reference repo access
was unavailable during implementation — the report is authoritative).

| # | Contract item | Implementation | Status |
|---|---|---|---|
| 1 | Immutable image, non-root, port 8080, healthcheck | `Dockerfile` multi-stage (sdk 8.0.423 per `global.json`), `app` user, `HEALTHCHECK /health/live` | ✅ |
| 2 | Version/commit traceability in image & payloads | `APP_VERSION`/`GIT_SHA` args → Assembly informational version + `Observability__ServiceVersion`; app health payload carries commit; OCI labels | ✅ |
| 3 | Blue/green with edge switchover, drain, rollback | `deploy.sh`, `rollback.sh`, nginx template; drain 30s; exit-code contract incl. CRITICAL=2 | ✅ |
| 4 | Closed-by-default edge; per-route vhost | default 503 vhost; rendered `monitoring-evaluation.conf` | ✅ |
| 5 | Snapshot + byte-identical restore on failure | `state/snapshots/<ts>` + restore-verify path (exit 2 if restore fails) | ✅ |
| 6 | Migration review-first (no startup migrations) | `migrate.sh generate/apply` (idempotent SQL, sqlcmd, dry-run default); expand/contract doc requirement | ✅ |
| 7 | Backup + verify + restore + fixup | `backup.sh` (CHECKSUM/COMPRESSION/VERIFYONLY, retention 14, restore SINGLE_USER, orphan fixup) | ✅ |
| 8 | Observability stack (traces/metrics/logs) | Local profile: Alloy → Tempo/Prometheus/Loki + Grafana wiring; **addition**: collector/backend config now in-repo (was external to ref) | ✅ (+) |
| 9 | Alerts incl. exporter failure & cert expiry | `rules/monitoring-evaluation.yml` (probe, 5xx, p95, exporter send-failed, receiver refused, cert) | ✅ |
| 10 | Secrets: env file 0600 / Vault all-or-none | `config-validate.sh` enforces; CI secrets scan | ✅ |
| 11 | Rate limiting + internal-access gating | `PlatformRateLimitingExtensions`, `PlatformSecurityExtensions`; env flags; probe-exempt partitions | ✅ |
| 12 | Coverage gate on quality-critical scopes | `run-tests-with-coverage.sh` + `tools/coverage_gate.py` ≥95% line/branch; zero-scope = hard fail | ✅ |
| 13 | CI/CD workflows | build/test/scan + package/Trivy/publish + gated deploy | ✅ |
| 14 | One-off ECS task-runner parity check | `deploy/ecs/task-definition.template.json` (reference only; compose host is primary) | ✅ (reference) |

**Known intentional deltas**: (a) monitoring backend configs live in this
repo under `deploy/monitoring/` (the reference kept them outside); (b) the
EC surface is a **template** for parity/one-off runs, not the primary runtime;
(c) `MSSQL_PID: Developer` local SQL Server is local-only by policy.

## Ownership

| Area | Owner | Escalation |
|---|---|---|
| App code, health/observability surface | Monitoring & Evaluation service team | #monitoring-evaluation |
| Deploy scripts, compose, nginx edge | Platform owners + SRE | #platform-ops |
| Monitoring stack & alerts | SRE | on-call (pager route `team: monitoring-evaluation`) |
| Certificates | Security | #security |
| Database (migrations, backups) | Service team + DBA | #platform-ops |
| CI/CD workflows | Platform owners | #platform-ops |

CODEOWNERS mirrors this table; changes under `deploy/`, workflows, `Dockerfile`,
`docs/operations.md`, and `tools/` require the owning reviewers.
