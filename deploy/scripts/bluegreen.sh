#!/bin/bash
# ---------------------------------------------------------------------------
# Staging blue/green deploy on EC2, driven over SSM Run Command.
#
# Both slots live on the same instance and differ only by host port:
#   blue  -> 5015
#   green -> 5016
# An nginx upstream in front of them is the only thing that decides which slot
# receives traffic. Deploy order is always: start idle slot -> verify health ->
# flip nginx -> reload nginx -> stop the old container (state kept on disk for
# one-cycle instant rollback).
#
# Executed ON the instance by .github/workflows/staging.yml. Runs through `sh`
# so it must stay POSIX-compatible.
#
# Usage:
#   deploy.sh <mode> [args]
#     deploy            <image> <slot> <sha>   start the idle slot and verify it
#     switch            <slot>                 point nginx at the slot and reload
#     finalize          <slot> <sha>           record the good deploy, stop old container
#     rollback          [<slot>]               switch back to the previous good slot
#     status                                   report slots, active colour, health
#     verify            <slot>                 wait until the slot answers /health/ready
#
# Exit codes: 0 ok, 1 usage/env error, 2 health verification failed.
# ---------------------------------------------------------------------------
set -eu

APP_NAME="${APP_NAME:-moneval}"
STAGING_DIR="${STAGING_DIR:-/opt/moneval}"
STATE_FILE="${STAGING_DIR}/deploy-state.env"
PORT_BLUE="${PORT_BLUE:-5015}"
PORT_GREEN="${PORT_GREEN:-5016}"
NGINX_CONF_DIR="${NGINX_CONF_DIR:-/etc/nginx/conf.d}"
NGINX_UPSTREAM_FILE="${NGINX_UPSTREAM_FILE:-${NGINX_CONF_DIR}/moneval-upstream.conf}"
NGINX_SERVER_NAME="${NGINX_SERVER_NAME:-_}"
HEALTH_PATH="${HEALTH_PATH:-/api/v2/m-and-e/health/ready}"
VERIFY_TIMEOUT_SECONDS="${VERIFY_TIMEOUT_SECONDS:-180}"
VERIFY_INTERVAL_SECONDS="${VERIFY_INTERVAL_SECONDS:-5}"
STOP_GRACE_SECONDS="${STOP_GRACE_SECONDS:-15}"

log()  { printf '[%s] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"; }
fail() { log "ERROR: $*" >&2; exit 1; }

# ---------------------------------------------------------------- state -----
load_state() {
  ACTIVE_COLOR="none"
  PREVIOUS_COLOR="none"
  LAST_IMAGE="none"
  LAST_SHA="none"
  ACTIVE_SINCE="never"
  if [ -f "$STATE_FILE" ]; then
    # shellcheck disable=SC1090
    . "$STATE_FILE"
  fi
}

save_state() {
  mkdir -p "$STAGING_DIR"
  cat > "${STATE_FILE}.tmp" <<EOF
ACTIVE_COLOR='${ACTIVE_COLOR}'
PREVIOUS_COLOR='${PREVIOUS_COLOR}'
LAST_IMAGE='${LAST_IMAGE}'
LAST_SHA='${LAST_SHA}'
ACTIVE_SINCE='${ACTIVE_SINCE}'
EOF
  mv "${STATE_FILE}.tmp" "$STATE_FILE"
  chmod 600 "$STATE_FILE"
}

port_for() {
  case "$1" in
    blue)  echo "$PORT_BLUE" ;;
    green) echo "$PORT_GREEN" ;;
    *) fail "unknown colour '$1' (expected blue|green)" ;;
  esac
}

opposite() {
  case "$1" in
    blue)  echo green ;;
    green) echo blue ;;
    *) fail "cannot invert colour '$1'" ;;
  esac
}

container_for() { echo "${APP_NAME}-$1"; }

# ------------------------------------------------------------- registry -----
ecr_login() {
  [ -n "${AWS_REGION:-}" ] && [ -n "${ECR_REGISTRY:-}" ] || fail "AWS_REGION and ECR_REGISTRY are required"
  aws ecr get-login-password --region "$AWS_REGION" \
    | docker login --username AWS --password-stdin "$ECR_REGISTRY" >/dev/null
}

# --------------------------------------------------------------- health -----
probe() {
  # Returns 0 only for a 2xx from the readiness endpoint on the given host port.
  wget -q -O /dev/null -T 3 "http://127.0.0.1:$1${HEALTH_PATH}" >/dev/null 2>&1
}

verify_slot() {
  colour="$1"
  port="$(port_for "$colour")"
  deadline=$(( $(date +%s) + VERIFY_TIMEOUT_SECONDS ))
  log "verifying $colour on :$port (timeout ${VERIFY_TIMEOUT_SECONDS}s)"
  while [ "$(date +%s)" -lt "$deadline" ]; do
    if probe "$port"; then
      log "$colour is healthy on :$port"
      return 0
    fi
    if ! docker ps --filter "name=$(container_for "$colour")" --filter "status=running" -q | grep -q .; then
      log "container $(container_for "$colour") is not running; last logs:"
      docker logs --tail 60 "$(container_for "$colour")" >&2 2>/dev/null || true
      return 2
    fi
    sleep "$VERIFY_INTERVAL_SECONDS"
  done
  log "verification timed out for $colour; last logs:"
  docker logs --tail 60 "$(container_for "$colour")" >&2 2>/dev/null || true
  return 2
}

# --------------------------------------------------------------- deploy -----
cmd_deploy() {
  [ "$#" -eq 3 ] || fail "usage: deploy <image> <slot> <sha>"
  image="$1"; slot="$2"; sha="$3"
  port="$(port_for "$slot")"
  container="$(container_for "$slot")"

  mkdir -p "${STAGING_DIR}/logs/${slot}"
  chmod 777 "${STAGING_DIR}/logs/${slot}" 2>/dev/null || true

  ecr_login
  log "pulling $image"
  docker pull "$image" >/dev/null

  log "starting $container on :$port"
  docker rm -f "$container" >/dev/null 2>&1 || true

  # Secrets are injected from the instance's own environment/SSM parameters by the
  # caller (staging.yml) through --env-file written by SSM; we only mount what is
  # needed here so the container stays stateless.
  # Per-slot env file holds the secrets from SSM. It must go through --env-file
  # (KEY=value lines become process environment); mounting it at /app/.env did
  # nothing, because the app never reads that path and ASP.NET Core only binds
  # double-underscore variables that are really in the environment.
  env_file_args=""
  if [ -f "${STAGING_DIR}/${slot}.env" ]; then
    env_file_args="--env-file ${STAGING_DIR}/${slot}.env"
  else
    log "warning: ${STAGING_DIR}/${slot}.env is missing; container starts without secrets"
  fi

  # --env-file is placed first so the explicit -e values below win on conflict.
  # shellcheck disable=SC2086
  docker run -d \
    --name "$container" \
    --restart unless-stopped \
    $env_file_args \
    -p "127.0.0.1:${port}:${port}" \
    -e ASPNETCORE_ENVIRONMENT=Staging \
    -e ASPNETCORE_HTTP_PORTS="$port" \
    -e APP_PORT="$port" \
    -e APP_VERSION="$sha" \
    -e GIT_SHA="$sha" \
    --log-driver json-file --log-opt max-size=20m --log-opt max-file=5 \
    "$image" >/dev/null

  # Remember the exact tag and commit for rollback/state reporting.
  printf '%s' "$image" > "${STAGING_DIR}/${slot}.image"
  printf '%s' "$sha"   > "${STAGING_DIR}/${slot}.sha"

  log "waiting for startup"
  # Give the process a moment before the first probe so SSM does not see a
  # connection-refused race in the logs.
  sleep 3
  if ! verify_slot "$slot"; then
    log "slot $slot failed verification; removing the failed container"
    docker rm -f "$container" >/dev/null 2>&1 || true
    fail "slot $slot failed health verification"
  fi
}

cmd_switch() {
  [ "$#" -eq 1 ] || fail "usage: switch <slot>"
  slot="$1"
  port="$(port_for "$slot")"
  container="$(container_for "$slot")"

  docker ps --filter "name=$container" --filter "status=running" -q | grep -q . \
    || fail "refusing to switch traffic to $slot: container $container is not running"
  probe "$port" || fail "refusing to switch traffic to $slot: :$port is not healthy"

  mkdir -p "$NGINX_CONF_DIR"
  log "pointing nginx at $slot (:$port)"
  cat > "${NGINX_UPSTREAM_FILE}.tmp" <<EOF
# Managed by moneval deploy.sh — do not edit by hand.
upstream moneval_backend {
    server 127.0.0.1:${port} max_fails=3 fail_timeout=10s;
    keepalive 16;
}

server {
    listen 80;
    server_name ${NGINX_SERVER_NAME};

    location / {
        proxy_pass http://moneval_backend;
        proxy_http_version 1.1;
        proxy_set_header Connection "";
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
        proxy_read_timeout 120s;
        proxy_connect_timeout 5s;
    }

    location = /nginx-health {
        access_log off;
        return 200 "ok\n";
    }
}
EOF
  # nginx requires the file name to end in .conf; .tmp avoids it loading a
  # half-written config if the heredoc fails.
  mv "${NGINX_UPSTREAM_FILE}.tmp" "${NGINX_UPSTREAM_FILE}"

  nginx -t || { log "nginx config invalid, reverting"; rm -f "$NGINX_UPSTREAM_FILE"; exit 1; }
  nginx -s reload
  log "nginx now serving $slot"
}

cmd_finalize() {
  [ "$#" -eq 2 ] || fail "usage: finalize <slot> <sha>"
  slot="$1"; sha="$2"
  load_state
  previous_container="$(container_for "$ACTIVE_COLOR")"

  PREVIOUS_COLOR="$ACTIVE_COLOR"
  ACTIVE_COLOR="$slot"
  LAST_SHA="$sha"
  LAST_IMAGE="$(cat "${STAGING_DIR}/${slot}.image" 2>/dev/null || echo none)"
  ACTIVE_SINCE="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  save_state

  # Keep the previous container stopped rather than removed: rollback re-starts
  # it without needing a pull, and its image is still cached locally.
  if [ "$previous_container" != "$(container_for "$slot")" ]; then
    log "stopping previous container $previous_container (kept for rollback)"
    docker stop -t "$STOP_GRACE_SECONDS" "$previous_container" >/dev/null 2>&1 || true
  fi

  log "active slot is now $slot ($sha)"
}

cmd_rollback() {
  load_state
  target="${1:-$PREVIOUS_COLOR}"
  [ "$target" != "none" ] || fail "no previous slot recorded; nothing to roll back to"

  port="$(port_for "$target")"
  log "rolling back to $target (:$port)"

  if ! docker ps --filter "name=$(container_for "$target")" --filter "status=running" -q | grep -q .; then
    log "restarting stopped container $(container_for "$target")"
    docker start "$(container_for "$target")" >/dev/null || fail "container $(container_for "$target") no longer exists"
  fi

  verify_slot "$target" || fail "rollback target $target is not healthy"
  cmd_switch "$target"

  # Swap the recorded image/sha pair so state describes what is actually serving.
  rolled_back_image="$(cat "${STAGING_DIR}/${target}.image" 2>/dev/null || echo none)"
  previous_image="$LAST_IMAGE"
  previous_sha="$LAST_SHA"
  ACTIVE_COLOR="$target"
  PREVIOUS_COLOR="$(opposite "$target")"
  LAST_IMAGE="$rolled_back_image"
  LAST_SHA="$(cat "${STAGING_DIR}/${ACTIVE_COLOR}.sha" 2>/dev/null || echo none)"
  ACTIVE_SINCE="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  save_state
  log "rolled back: active slot $target (${LAST_IMAGE})"
  log "previous release was $previous_image ($previous_sha)"
}

cmd_status() {
  load_state
  printf 'active=%s previous=%s sha=%s since=%s\n' \
    "$ACTIVE_COLOR" "$PREVIOUS_COLOR" "$LAST_SHA" "$ACTIVE_SINCE"
  for colour in blue green; do
    container="$(container_for "$colour")"
    port="$(port_for "$colour")"
    if docker ps --filter "name=$container" --filter "status=running" -q | grep -q .; then
      state="running"
    elif docker ps -a --filter "name=$container" -q | grep -q .; then
      state="stopped"
    else
      state="absent"
    fi
    if probe "$port"; then health="healthy"; else health="unhealthy"; fi
    printf 'slot %-5s port=%s container=%s health=%s\n' "$colour" "$port" "$state" "$health"
  done
}

# ----------------------------------------------------------------- main -----
action="${1:-}"; shift || true
case "$action" in
  deploy)   cmd_deploy "$@" ;;
  switch)   cmd_switch "$@" ;;
  finalize) cmd_finalize "$@" ;;
  rollback) cmd_rollback "$@" ;;
  status)   cmd_status ;;
  verify)   [ "$#" -eq 1 ] || fail "usage: verify <slot>"; verify_slot "$1" ;;
  *) fail "usage: $(basename "$0") {deploy|switch|finalize|rollback|status|verify} ..." ;;
esac
