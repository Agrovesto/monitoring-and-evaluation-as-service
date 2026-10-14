#!/usr/bin/env bash
# =============================================================================
# Idempotent host bootstrap for the Monitoring & Evaluation API.
#
# Prepares the destination-specific state directory tree OUTSIDE the
# checkout (root-owned, 0700 dirs / 0600 secrets), seeds an env template if
# none exists, starts the shared edge WITHOUT requiring any app config
# (absent slots can never prevent the edge from starting — the default
# vhost serves a closed 503 until the first deployment renders routing),
# and verifies the result. It never restarts live services and never
# overwrites existing state.
#
# Usage: bootstrap.sh [--check]
# =============================================================================
set -Eeuo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "${SCRIPT_DIR}/lib.sh"

CHECK_ONLY=0
while (( $# > 0 )); do
  case "$1" in
    --check) CHECK_ONLY=1 ;;
    *) die "unknown argument: $1" ;;
  esac
  shift
done

problems=0
note() { info "$1"; }
issue() { warn "$1"; problems=$((problems + 1)); }

require_cmd docker
require_cmd curl
require_cmd envsubst
require_cmd flock

if (( CHECK_ONLY == 1 )); then
  note "== bootstrap verification (--check) =="
fi

# --- state directories --------------------------------------------------------
for dir in \
  "${ME_STATE_DIR}" \
  "${ME_STATE_DIR}/env" \
  "${ME_STATE_DIR}/nginx/conf.d" \
  "${ME_STATE_DIR}/backups" \
  "${ME_STATE_DIR}/snapshots" \
  "${ME_STATE_DIR}/state" \
  "${ME_STATE_DIR}/logs/blue" \
  "${ME_STATE_DIR}/logs/green" \
  "${ME_STATE_DIR}/data/mssql" ; do
  if [[ -d "${dir}" ]]; then
    if (( CHECK_ONLY == 1 )); then note "ok: ${dir}"; fi
  else
    if (( CHECK_ONLY == 1 )); then
      issue "missing directory: ${dir}"
    else
      mkdir -p "${dir}"
      chmod 0700 "${dir}"
      info "created ${dir} (0700)"
    fi
  fi
done

# --- env file (secrets live outside the checkout, 0600) -----------------------
ENV_FILE="${ME_STATE_DIR}/env/me-api.env"
if [[ -f "${ENV_FILE}" ]]; then
  perms="$(stat -c '%a' "${ENV_FILE}")"
  if [[ "${perms}" != "600" ]]; then
    if (( CHECK_ONLY == 1 )); then
      issue "env file ${ENV_FILE} mode ${perms} (expected 600)"
    else
      chmod 0600 "${ENV_FILE}"
      info "hardened ${ENV_FILE} to 0600"
    fi
  elif (( CHECK_ONLY == 1 )); then
    note "ok: ${ENV_FILE} (0600)"
  fi
else
  if (( CHECK_ONLY == 1 )); then
    issue "env file missing: ${ENV_FILE} (seed it from deploy/env/me-api.env.example)"
  else
    install -m 0600 /dev/null "${ENV_FILE}"
    cat "${ME_REPO_ROOT}/deploy/env/me-api.env.example" > "${ENV_FILE}"
    info "seeded ${ENV_FILE} from the example template (0600) — fill in the placeholders before deploying"
  fi
fi

# --- routing state ------------------------------------------------------------
if [[ ! -f "${ME_STATE_DIR}/state/active_slot" ]]; then
  if (( CHECK_ONLY == 1 )); then
    note "ok: no active slot yet (first deployment will pick blue)"
  else
    echo "none" > "${ME_STATE_DIR}/state/active_slot"
    info "initialized slot state (none)"
  fi
fi

# --- shared edge --------------------------------------------------------------
# The edge starts with an EMPTY conf.d (or whatever valid configs exist) —
# a missing app config means the default vhost 503, never a failed edge.
if (( CHECK_ONLY == 0 )); then
  dc up -d edge >/dev/null
  sleep 2
  if hcurl "http://127.0.0.1:${EDGE_HTTP_PORT:-80}/__edge_health_default" >/dev/null; then
    note "ok: edge answering /__edge_health_default"
  else
    die "edge container is up but did not answer its self-check — inspect: dc logs edge"
  fi

  # If a slot is already recorded as active and its container exists, make
  # sure routing exists for it (idempotent recovery after host reboot).
  ACTIVE_SLOT="$(current_slot)"
  if [[ "${ACTIVE_SLOT}" != "none" && ! -f "${ME_VHOST_CONF}" ]]; then
    info "active slot ${ACTIVE_SLOT} has no rendered routing — rendering now"
    render_nginx_conf "${ACTIVE_SLOT}" "${ME_SERVER_NAME}"
    nginx_test || die "rendered routing failed nginx -t"
    nginx_reload || die "failed to reload edge"
    info "routing restored for slot ${ACTIVE_SLOT}"
  fi
else
  if docker ps --format '{{.Names}}' | grep -qx me-edge; then
    note "ok: edge container running"
  else
    issue "edge container is not running (run bootstrap.sh)"
  fi
fi

if (( CHECK_ONLY == 1 )); then
  if (( problems > 0 )); then
    die "bootstrap check found ${problems} problem(s)"
  fi
  note "bootstrap check passed"
else
  info "bootstrap complete. Next: deploy/scripts/config-validate.sh, then deploy.sh IMAGE_REF=..."
fi
exit 0
