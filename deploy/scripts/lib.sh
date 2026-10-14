#!/usr/bin/env bash
# Shared helpers for the deploy kit. Sourced by every script; nothing here
# prints secrets — only key names, state paths, image references and
# response status lines are ever written.
# shellcheck shell=bash

set -Eeuo pipefail

ME_SCRIPTS_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ME_REPO_ROOT="$(cd "${ME_SCRIPTS_DIR}/../.." && pwd)"
ME_COMPOSE_FILE="${ME_COMPOSE_FILE:-${ME_REPO_ROOT}/deploy/compose/docker-compose.yml}"
ME_STATE_DIR="${ME_STATE_DIR:-/opt/agrovesto/monitoring-evaluation}"
ME_NGINX_TEMPLATE="${ME_REPO_ROOT}/deploy/nginx/conf.d/monitoring-evaluation.conf.template"
ME_CONF_D="${ME_STATE_DIR}/nginx/conf.d"
ME_VHOST_CONF="${ME_CONF_D}/monitoring-evaluation.conf"
ME_SERVER_NAME="${SERVER_NAME:-localhost}"

log()  { printf '%s [%s] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "${2:-INFO}" "$1" >&2; }
info() { log "$1" "INFO"; }
warn() { log "$1" "WARN"; }
die()  { log "$1" "ERROR"; exit "${2:-1}"; }

require_cmd() {
  command -v "$1" >/dev/null 2>&1 || die "required command not found: $1"
}

require_var() {
  local name="$1"
  [[ -n "${!name:-}" ]] || die "required variable is not set: ${name}"
}

# Compose invocation with the state dir exported for env_file resolution.
dc() {
  ME_STATE_DIR="${ME_STATE_DIR}" docker compose -f "${ME_COMPOSE_FILE}" "$@"
}

# --- slot math ---------------------------------------------------------------
current_slot() {
  if [[ -f "${ME_STATE_DIR}/state/active_slot" ]]; then
    tr -d '[:space:]' < "${ME_STATE_DIR}/state/active_slot"
  else
    echo "none"
  fi
}

other_slot() {
  case "$1" in
    blue)  echo "green" ;;
    green) echo "blue" ;;
    none)  echo "blue"  ;; # first-ever deployment lands on blue
    *) die "invalid slot in state file: '$1'" ;;
  esac
}

slot_host_port() {
  case "$1" in
    blue)  echo "${BLUE_HOST_PORT:-8081}" ;;
    green) echo "${GREEN_HOST_PORT:-8082}" ;;
    *) die "invalid slot: '$1'" ;;
  esac
}

# --- HTTP verification -------------------------------------------------------
# curl wrapper: prints body on stdout, returns curl's exit code; callers
# assert on content. Timeouts are always explicit.
hcurl() {
  local url="$1"
  curl -fsS --max-time 5 "$2" "$url" 2>/dev/null
}

# Waits for an endpoint to return HTTP 200 with optional body substrings.
# Args: url, deadline_seconds, expected_substrings (space-separated)
wait_for_200_body() {
  local url="$1" deadline="$2"
  shift 2
  local -a expected=("$@")
  local deadline_at=$(( $(date +%s) + deadline ))
  local body attempt=0
  while (( $(date +%s) < deadline_at )); do
    attempt=$((attempt + 1))
    if body="$(curl -fsS --max-time 5 "${url}" 2>/dev/null)"; then
      local ok=1 fragment
      for fragment in "${expected[@]}"; do
        if [[ ! "${body}" == *"${fragment}"* ]]; then
          ok=0
          break
        fi
      done
      if (( ok == 1 )); then
        info "✓ ${url} healthy with expected content after ${attempt} attempt(s)"
        return 0
      fi
    fi
    sleep 3
  done
  warn "✗ ${url} did not become healthy within ${deadline}s (or body mismatch: expected fragments: ${expected[*]-none})"
  return 1
}

# --- nginx routing -----------------------------------------------------------
# Renders the single routing contract atomically (same-filesystem temp+mv).
# Args: ACTIVE_SLOT SERVER_NAME
render_nginx_conf() {
  local active_slot="$1" server_name="$2"
  [[ -f "${ME_NGINX_TEMPLATE}" ]] || die "nginx template missing: ${ME_NGINX_TEMPLATE}"
  mkdir -p "${ME_CONF_D}"
  local tmp
  tmp="${ME_CONF_D}/.monitoring-evaluation.conf.tmp"
  ACTIVE_SLOT="${active_slot}" SERVER_NAME="${server_name}" \
    envsubst '${ACTIVE_SLOT} ${SERVER_NAME}' < "${ME_NGINX_TEMPLATE}" > "${tmp}"
  # Rendering must never leave a placeholder behind.
  if grep -qE '\$\{(ACTIVE_SLOT|SERVER_NAME)\}' "${tmp}"; then
    rm -f "${tmp}"
    die "nginx render left an unresolved placeholder — aborting"
  fi
  mv "${tmp}" "${ME_VHOST_CONF}"
  info "rendered ${ME_VHOST_CONF} (active slot: ${active_slot})"
}

nginx_test() {
  dc exec -T edge nginx -t >/dev/null 2>&1
}

nginx_reload() {
  dc exec -T edge nginx -s reload >/dev/null 2>&1
}

# --- deployment lock ---------------------------------------------------------
# Serializes deployments per app/host; callers close FD 9 by exiting.
acquire_deploy_lock() {
  mkdir -p "${ME_STATE_DIR}"
  exec 9>"${ME_STATE_DIR}/deploy.lock"
  if ! flock -n 9; then
    die "another deployment holds ${ME_STATE_DIR}/deploy.lock — refusing to run concurrently" 70
  fi
  info "deployment lock acquired (${ME_STATE_DIR}/deploy.lock)"
}
