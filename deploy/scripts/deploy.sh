#!/usr/bin/env bash
# =============================================================================
# Blue/green deployment for the Monitoring & Evaluation API (EC2/Compose).
#
# FAIL-CLOSED CONTRACT (deliberate improvement over the reference, which
# continued after candidate health failures and treated post-switch edge
# failures as non-fatal):
#   - any required-health or edge failure aborts the deployment;
#   - pre-switch failures never touch live traffic;
#   - post-switch failures restore the previous routing byte-identically,
#     validate the old slot answers through the edge, and exit non-zero;
#   - exit 2 = routing restore FAILED (live traffic may be affected) —
#     page the on-call owner.
#
# Usage:
#   IMAGE_REF=<repo[:tag|@digest]> [EXPECTED_COMMIT=<sha>] [DRAIN_SECONDS=30]
#   [STARTUP_DEADLINE_SECONDS=180] deploy/scripts/deploy.sh
#
#   --dry-run  validates configuration and preconditions without switching.
# =============================================================================
set -Eeuo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "${SCRIPT_DIR}/lib.sh"

DRY_RUN=0
while (( $# > 0 )); do
  case "$1" in
    --dry-run) DRY_RUN=1 ;;
    *) die "unknown argument: $1" ;;
  esac
  shift
done

EXPECTED_COMMIT="${EXPECTED_COMMIT:-}"
STARTUP_DEADLINE_SECONDS="${STARTUP_DEADLINE_SECONDS:-180}"
DRAIN_SECONDS="${DRAIN_SECONDS:-30}"
EXPECTED_ARCH="${EXPECTED_ARCH:-amd64}"

on_error() {
  local exit_code=$?
  warn "deployment aborted (exit ${exit_code}) — see messages above"
  exit "${exit_code}"
}
trap on_error ERR

require_cmd docker
require_cmd curl
require_cmd envsubst
require_cmd flock
require_var IMAGE_REF
[[ "${DRY_RUN}" == "0" || "${DRY_RUN}" == "1" ]]

acquire_deploy_lock

# --- 1. Validate configuration, state and host capacity ----------------------
info "step 1/7: validating configuration and host preconditions"
[[ -f "${ME_STATE_DIR}/env/me-api.env" ]] || die "missing ${ME_STATE_DIR}/env/me-api.env (see deploy/env/me-api.env.example)"
PERMS="$(stat -c '%a' "${ME_STATE_DIR}/env/me-api.env")"
[[ "${PERMS}" == "600" ]] || warn "env file mode is ${PERMS}, expected 600 (owner-read only secrets)"
dc config -q >/dev/null 2>&1 || die "compose configuration is invalid for the provided environment"

FREE_MEM_MB="$(awk '/MemAvailable/ {printf "%d", $2/1024}' /proc/meminfo)"
(( FREE_MEM_MB >= 300 )) || die "insufficient free memory for a second slot (${FREE_MEM_MB}MB < 300MB)"
FREE_DISK_KB="$(df -k "${ME_STATE_DIR}" | awk 'NR==2 {print $4}')"
(( FREE_DISK_KB >= 1048576 )) || die "insufficient free disk on state volume (<1GB)"

ACTIVE_SLOT="$(current_slot)"
TARGET_SLOT="$(other_slot "${ACTIVE_SLOT}")"
TARGET_PORT="$(slot_host_port "${TARGET_SLOT}")"
ACTIVE_PORT="$(slot_host_port "${ACTIVE_SLOT}" 2>/dev/null || echo "")"
info "current slot: ${ACTIVE_SLOT} | target slot: ${TARGET_SLOT} (diag port ${TARGET_PORT})"

# --- 2. Snapshot current routing + image identity -----------------------------
info "step 2/7: snapshotting routing state"
SNAPSHOT_DIR="${ME_STATE_DIR}/snapshots/$(date -u +%Y%m%dT%H%M%SZ)"
mkdir -p "${ME_STATE_DIR}/snapshots" "${SNAPSHOT_DIR}"
if [[ -f "${ME_VHOST_CONF}" ]]; then
  cp -a "${ME_VHOST_CONF}" "${SNAPSHOT_DIR}/monitoring-evaluation.conf"
fi
echo "${ACTIVE_SLOT}" > "${SNAPSHOT_DIR}/active_slot"
PREVIOUS_IMAGE=""
if [[ "${ACTIVE_SLOT}" != "none" ]] && docker image inspect "me-api-${ACTIVE_SLOT}" >/dev/null 2>&1; then
  PREVIOUS_IMAGE="$(docker inspect "me-api-${ACTIVE_SLOT}" --format '{{.Config.Image}}' 2>/dev/null || true)"
fi
echo "${PREVIOUS_IMAGE}" > "${SNAPSHOT_DIR}/previous_image"
info "snapshot: ${SNAPSHOT_DIR} (previous image: ${PREVIOUS_IMAGE:-<none recorded>})"

# --- 3. Pull + verify the immutable candidate image ---------------------------
info "step 3/7: pulling candidate image ${IMAGE_REF}"
[[ "${IMAGE_REF}" != *":latest" ]] || warn "IMAGE_REF is ':latest' — prefer immutable sha tags or digests (dev-latest/staging-latest aliases are discovery-only)"
docker pull "${IMAGE_REF}" >/dev/null
ARCH="$(docker image inspect "${IMAGE_REF}" --format '{{.Architecture}}')"
[[ "${ARCH}" == "${EXPECTED_ARCH}" ]] || die "image architecture '${ARCH}' != expected '${EXPECTED_ARCH}'"
CANDIDATE_DIGEST="$(docker image inspect "${IMAGE_REF}" --format '{{index .RepoDigests 0}}' 2>/dev/null || echo "${IMAGE_REF}")"
info "candidate digest: ${CANDIDATE_DIGEST}"

if [[ "${DRY_RUN}" == "1" ]]; then
  info "--dry-run: configuration, capacity, snapshot and image checks passed. No changes made."
  exit 0
fi

# --- 4. Start ONLY the idle candidate slot ------------------------------------
info "step 4/7: starting candidate slot me-api-${TARGET_SLOT}"
ME_API_IMAGE="${IMAGE_REF}" dc up -d --no-deps --force-recreate "me-api-${TARGET_SLOT}" >/dev/null

# --- 5. Candidate health (liveness + readiness with identity assertions) ------
info "step 5/7: waiting for candidate health (deadline ${STARTUP_DEADLINE_SECONDS}s)"
EXPECTED_FRAGMENTS=('"status":"Healthy"' '"service":"monitoring-evaluation-api"')
if [[ -n "${EXPECTED_COMMIT}" ]]; then
  EXPECTED_FRAGMENTS+=("\"commit\":\"${EXPECTED_COMMIT}\"")
fi
if ! wait_for_200_body "http://127.0.0.1:${TARGET_PORT}/health/live" "${STARTUP_DEADLINE_SECONDS}" '"status":"Healthy"'; then
  dc logs --tail=80 "me-api-${TARGET_SLOT}" || true
  die "candidate slot failed LIVENESS — live traffic was never switched (safe). Deployment refused." 1
fi
if ! wait_for_200_body "http://127.0.0.1:${TARGET_PORT}/health/ready" 60 "${EXPECTED_FRAGMENTS[@]}"; then
  dc logs --tail=80 "me-api-${TARGET_SLOT}" || true
  die "candidate slot failed READINESS/identity verification — live traffic was never switched (safe). Deployment refused." 1
fi

# Edge-to-candidate reachability through the shared network (DNS + port).
if ! dc exec -T edge wget -q -O /dev/null "http://me-api-${TARGET_SLOT}:8080/health/ready" >/dev/null 2>&1; then
  die "edge cannot reach the candidate container — live traffic was never switched (safe). Deployment refused." 1
fi
info "✓ candidate healthy and reachable from the edge"

# --- 6. Atomic routing switch (render → nginx -t → graceful reload) -----------
info "step 6/7: switching edge routing to slot ${TARGET_SLOT}"
render_nginx_conf "${TARGET_SLOT}" "${ME_SERVER_NAME}"
if ! nginx_test; then
  warn "nginx -t failed on the NEW config — restoring previous routing"
  if [[ -f "${SNAPSHOT_DIR}/monitoring-evaluation.conf" ]]; then
    cp -a "${SNAPSHOT_DIR}/monitoring-evaluation.conf" "${ME_VHOST_CONF}"
  else
    rm -f "${ME_VHOST_CONF}"
  fi
  nginx_test || die "nginx config invalid even AFTER restore — manual intervention required" 2
  die "invalid nginx routing config — live traffic was never switched (safe). Deployment refused." 1
fi
nginx_reload || die "failed to reload nginx — routing state unchanged" 1

# Post-switch verification THROUGH the actual ingress: expect the new slot's
# identity, not merely a 200 from whatever happens to answer.
POST_SWITCH_OK=1
if ! wait_for_200_body "http://127.0.0.1:${EDGE_HTTP_PORT:-80}/health/ready" 30 "${EXPECTED_FRAGMENTS[@]}"; then
  POST_SWITCH_OK=0
fi
if (( POST_SWITCH_OK == 1 )); then
  EDGE_BODY="$(curl -fsS --max-time 5 "http://127.0.0.1:${EDGE_HTTP_PORT:-80}/health/ready" 2>/dev/null || true)"
  if [[ "${EDGE_BODY}" != *"\"slot\":\"${TARGET_SLOT}\""* ]]; then
    warn "edge answers 200 but not from slot ${TARGET_SLOT}: ${EDGE_BODY:0:200}"
    POST_SWITCH_OK=0
  fi
fi

if (( POST_SWITCH_OK == 0 )); then
  warn "post-switch verification FAILED — restoring previous routing"
  if [[ -f "${SNAPSHOT_DIR}/monitoring-evaluation.conf" ]]; then
    cp -a "${SNAPSHOT_DIR}/monitoring-evaluation.conf" "${ME_VHOST_CONF}"
  else
    rm -f "${ME_VHOST_CONF}"
  fi
  if ! nginx_test || ! nginx_reload; then
    die "CRITICAL: failed to restore previous routing — traffic may be impacted. Manual intervention required now." 2
  fi
  if [[ -n "${ACTIVE_PORT}" ]] && [[ "${ACTIVE_SLOT}" != "none" ]]; then
    wait_for_200_body "http://127.0.0.1:${EDGE_HTTP_PORT:-80}/health/ready" 30 "\"slot\":\"${ACTIVE_SLOT}\"" ||
      die "CRITICAL: previous slot did not resume serving after restore — manual intervention required" 2
  fi
  die "post-switch verification failed; previous routing restored and verified. Deployment aborted." 1
fi
info "✓ edge now serves the new build from slot ${TARGET_SLOT}"

# --- 7. Commit state, drain, retire old slot ----------------------------------
info "step 7/7: committing slot state and draining the old slot"
echo "${TARGET_SLOT}" > "${ME_STATE_DIR}/state/active_slot"
echo "${CANDIDATE_DIGEST}" > "${ME_STATE_DIR}/state/current_image"

if [[ "${ACTIVE_SLOT}" != "none" ]]; then
  # Nginx reloads are graceful; give in-flight requests + the outbox worker
  # their drain budget before stopping the previous slot gracefully.
  info "draining in-flight traffic for ${DRAIN_SECONDS}s before retiring me-api-${ACTIVE_SLOT}"
  sleep "${DRAIN_SECONDS}"
  dc stop --time 30 "me-api-${ACTIVE_SLOT}" || warn "old slot stop returned non-zero (container remains for forensics)"
  info "previous slot kept stopped (instant rollback target) — prune deliberately via prune-images.sh"
fi

info "deployment complete: slot ${TARGET_SLOT} serving ${CANDIDATE_DIGEST}"
exit 0
