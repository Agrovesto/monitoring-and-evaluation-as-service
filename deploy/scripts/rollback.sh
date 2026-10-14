#!/usr/bin/env bash
# =============================================================================
# Blue/green rollback for the Monitoring & Evaluation API.
#
# Restores the previous slot (kept stopped after deployments) with its
# previously recorded image identity, switches routing back atomically,
# verifies through the edge, then retires the current slot. Fails closed:
# a rollback that cannot validate its state exits 1 without touching
# traffic; failure to restore routing exits 2 (page on-call).
#
# Usage: rollback.sh [--yes]
# =============================================================================
set -Eeuo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "${SCRIPT_DIR}/lib.sh"

ASSUME_YES=0
while (( $# > 0 )); do
  case "$1" in
    --yes) ASSUME_YES=1 ;;
    *) die "unknown argument: $1" ;;
  esac
  shift
done

require_cmd docker
require_cmd curl
require_cmd envsubst
require_cmd flock

acquire_deploy_lock

ACTIVE_SLOT="$(current_slot)"
[[ "${ACTIVE_SLOT}" != "none" ]] || die "no active deployment recorded — nothing to roll back"
TARGET_SLOT="$(other_slot "${ACTIVE_SLOT}")"
TARGET_PORT="$(slot_host_port "${TARGET_SLOT}")"

LATEST_SNAPSHOT_DIR="$(find "${ME_STATE_DIR}/snapshots" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | sort | tail -1 || true)"
[[ -n "${LATEST_SNAPSHOT_DIR}" ]] || die "no deployment snapshot found under ${ME_STATE_DIR}/snapshots — cannot identify the previous build"
[[ -f "${LATEST_SNAPSHOT_DIR}/previous_image" ]] || die "snapshot is missing previous_image — cannot roll back safely"

PREVIOUS_IMAGE="$(tr -d '[:space:]' < "${LATEST_SNAPSHOT_DIR}/previous_image")"
[[ -n "${PREVIOUS_IMAGE}" ]] || die "previous image is empty in snapshot ${LATEST_SNAPSHOT_DIR} — refusing to guess"

info "rolling back: slot ${ACTIVE_SLOT} → ${TARGET_SLOT}"
info "previous image: ${PREVIOUS_IMAGE}"

if (( ASSUME_YES == 0 )); then
  read -r -p "Proceed with rollback to ${PREVIOUS_IMAGE} on slot ${TARGET_SLOT}? [y/N] " answer
  [[ "${answer}" =~ ^[Yy]$ ]] || die "rollback cancelled by operator" 130
fi

docker image inspect "${PREVIOUS_IMAGE}" >/dev/null 2>&1 || \
  die "previous image is not present locally: ${PREVIOUS_IMAGE} — run prune with rollback retention (preferred) or pull it deliberately first"

# Start the rollback candidate (idle slot) on the recorded previous image.
ME_API_IMAGE="${PREVIOUS_IMAGE}" dc up -d --no-deps --force-recreate "me-api-${TARGET_SLOT}" >/dev/null

if ! wait_for_200_body "http://127.0.0.1:${TARGET_PORT}/health/ready" "${STARTUP_DEADLINE_SECONDS:-180}" \
    '"status":"Healthy"' '"service":"monitoring-evaluation-api"' "\"slot\":\"${TARGET_SLOT}\""; then
  dc logs --tail=80 "me-api-${TARGET_SLOT}" || true
  die "rollback candidate never became ready — current live slot was not touched" 1
fi

# Switch routing back (atomic) using the LAST GOOD snapshot's rendered conf.
SNAPSHOT_CONF="${LATEST_SNAPSHOT_DIR}/monitoring-evaluation.conf"
if [[ -f "${SNAPSHOT_CONF}" ]]; then
  cp -a "${SNAPSHOT_CONF}" "${ME_VHOST_CONF}"
else
  render_nginx_conf "${TARGET_SLOT}" "${ME_SERVER_NAME}"
fi

if ! nginx_test; then
  die "CRITICAL: nginx -t failed while restoring rollback routing — traffic state unchanged; manual verification required" 2
fi
nginx_reload || die "CRITICAL: failed to reload nginx after rollback render — manual verification required" 2

if ! wait_for_200_body "http://127.0.0.1:${EDGE_HTTP_PORT:-80}/health/ready" 30 "\"slot\":\"${TARGET_SLOT}\"" '"status":"Healthy"'; then
  die "CRITICAL: edge does not serve the rollback slot after switch — manual verification required" 2
fi

echo "${TARGET_SLOT}" > "${ME_STATE_DIR}/state/active_slot"
echo "${PREVIOUS_IMAGE}" > "${ME_STATE_DIR}/state/current_image"

info "draining for ${DRAIN_SECONDS:-30}s before retiring slot ${ACTIVE_SLOT}"
sleep "${DRAIN_SECONDS:-30}"
dc stop --time 30 "me-api-${ACTIVE_SLOT}" || warn "failed slot stop returned non-zero (left for forensics)"

info "rollback complete: slot ${TARGET_SLOT} serving ${PREVIOUS_IMAGE}"
exit 0
