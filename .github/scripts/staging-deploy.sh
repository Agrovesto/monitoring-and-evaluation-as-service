#!/usr/bin/env bash
# EC2-side staging deploy/rollback.
# Invoked by .github/workflows/staging.yml through AWS SSM.
# Deliberately has no dependency on Docker Compose or deploy/.

set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

log() {
  printf '[%s] %s\n' "$(date -u +%H:%M:%S)" "$*"
}

die() {
  printf 'ERROR: %s\n' "$*" >&2
  exit 1
}

: "${APP_NAME:?APP_NAME is required}"
: "${DEPLOY_MODE:=deploy}"
: "${ASPNETCORE_ENVIRONMENT:=Staging}"
: "${COMMIT_SHA:=unknown}"

[[ "$APP_NAME" == "moneval-api" ]] ||
  die "this staging workflow only supports APP_NAME=moneval-api"

case "$DEPLOY_MODE" in
  deploy|rollback) ;;
  *) die "DEPLOY_MODE must be deploy or rollback" ;;
esac

BLUE_PORT="${BLUE_PORT:-5015}"
GREEN_PORT="${GREEN_PORT:-5016}"

[[ "$BLUE_PORT" == "5015" && "$GREEN_PORT" == "5016" ]] ||
  die "moneval-api must use blue port 5015 and green port 5016"

UPSTREAM_NAME="moneval_api"
NOMAOS_STATE_DIR="${NOMAOS_STATE_DIR:-/opt/nomaos}"

APP_ENV_FILE="$NOMAOS_STATE_DIR/env/$APP_NAME.env"
APP_ENV_JSON="$NOMAOS_STATE_DIR/env/$APP_NAME.json"
APP_ENV_SOURCE=""

# Rollback reuses an existing container. It does not require
# the current deployment environment file.
if [[ "$DEPLOY_MODE" == "deploy" ]]; then
  : "${AWS_REGION:?AWS_REGION is required for deploy mode}"
  : "${MIGRATOR_IMAGE:?MIGRATOR_IMAGE is required for deploy mode}"

  [[ "$MIGRATOR_IMAGE" =~ @sha256:[a-f0-9]{64}$ ]] ||
    die "MIGRATOR_IMAGE must use an immutable sha256 digest"

  if [[ -r "$APP_ENV_FILE" ]]; then
    APP_ENV_SOURCE="$APP_ENV_FILE"
  elif [[ -r "$APP_ENV_JSON" ]]; then
    APP_ENV_SOURCE="$APP_ENV_JSON"
  else
    die "missing runtime environment file: expected $APP_ENV_FILE or $APP_ENV_JSON"
  fi
fi

RUNTIME_ENV_FILE=""
MIGRATION_ENV_FILE=""
MIGRATOR_IMAGE="${MIGRATOR_IMAGE:-}"
REGISTRY=""
ECR_LOGIN_ACTIVE=false

ACTIVE_SLOT_FILE="$NOMAOS_STATE_DIR/state/$APP_NAME.active-slot"

UPSTREAM_DIR="$NOMAOS_STATE_DIR/nginx/upstreams"
UPSTREAM_FILE="$UPSTREAM_DIR/$UPSTREAM_NAME.conf"

NGINX_CONTAINER="${NGINX_CONTAINER:-agrovesto-nginx}"

# The preflight runs in Docker so it shares the application network DNS.
VAULT_PREFLIGHT_IMAGE="${VAULT_PREFLIGHT_IMAGE:-python:3.12-slim}"

EDGE_HEALTH_HOST="${EDGE_HEALTH_HOST:-dev-moneval-api.nomaos.com}"
EDGE_HEALTH_URL="http://127.0.0.1/health"

READY_PATH="/health/ready"
LIVE_PATH="/health/live"

# Readiness probe tuning.
READY_ATTEMPTS="${READY_ATTEMPTS:-30}"
READY_INTERVAL="${READY_INTERVAL:-2}"

[[ $EUID -eq 0 ]] || die "run the SSM command as root"

command -v docker >/dev/null 2>&1 ||
  die "Docker is not installed on the EC2 host"

command -v python3 >/dev/null 2>&1 ||
  die "python3 is required for the Vault AppRole preflight"

# ---------------------------------------------------------------------------
# SLOT HELPERS
# ---------------------------------------------------------------------------

slot_port() {
  case "$1" in
    blue) printf '%s\n' "$BLUE_PORT" ;;
    green) printf '%s\n' "$GREEN_PORT" ;;
    *) die "invalid active slot '$1'" ;;
  esac
}

other_slot() {
  case "$1" in
    blue) printf 'green\n' ;;
    green) printf 'blue\n' ;;
    *) die "invalid active slot '$1'" ;;
  esac
}

# ---------------------------------------------------------------------------
# LOG HELPERS
#
# SSM truncates StandardOutputContent, so noisy application logs can push the
# real failure reason out of the captured output. EF Core decimal-precision
# warnings are filtered, and only the tail is shown.
# ---------------------------------------------------------------------------

filtered_logs() {
  local container="$1"
  local scan="${2:-300}"
  local show="${3:-80}"

  docker logs --timestamps --tail "$scan" "$container" 2>&1 |
    grep -v 'DecimalTypeDefaultWarning' |
    tail -n "$show" || true
}

# ---------------------------------------------------------------------------
# RUNTIME ENVIRONMENT NORMALIZATION
#
# Legacy environment variables are translated into the canonical
# .NET configuration keys expected by the application.
#
# DB_CONNECTION_STRING
#   -> ConnectionStrings__MonevalConnection
#
# The shared ConnectionStrings__DefaultConnection comes from Vault and targets
# the shared Nomaos database used for identity and business authorization.
#
# REDIS_CONNECTION_STRING
#   -> Redis__ConnectionString
#
# VAULT_SECRET_PATH
#   -> Vault__SecretPath
#
# VAULT_MOUNT_POINT
#   -> Vault__MountPoint
#
# Moneval uses:
#   ConnectionStrings:DefaultConnection -> shared Nomaos database from Vault
#   ConnectionStrings:MonevalConnection -> dedicated Moneval database
#
# DB_CONNECTION_STRING is a legacy alias for the dedicated Moneval connection.
# ---------------------------------------------------------------------------

canonical_env_key() {
  case "$1" in
    REDIS_CONNECTION_STRING)
      printf 'Redis__ConnectionString\n'
      ;;

    DB_CONNECTION_STRING)
      printf 'ConnectionStrings__MonevalConnection\n'
      ;;

    VAULT_SECRET_PATH)
      printf 'Vault__SecretPath\n'
      ;;

    VAULT_MOUNT_POINT)
      printf 'Vault__MountPoint\n'
      ;;

    VAULT_ENVIRONMENT)
      printf 'Vault__Environment\n'
      ;;

    VAULT_SERVICE_NAME)
      printf 'Vault__ServiceName\n'
      ;;

    VAULT_ENABLED)
      printf 'Vault__Enabled\n'
      ;;

    *)
      printf '%s\n' "$1"
      ;;
  esac
}

declare -A EMITTED_ENV_KEYS=()

emit_env() {
  local key="$1"
  local value="$2"

  # Slot-specific listeners are deployment-owned, never app-env-file-owned.
  case "$key" in
    ASPNETCORE_URLS|ASPNETCORE_HTTP_PORTS|HEALTHCHECK_PORT)
      log "ignoring $key from the runtime environment file; blue/green deployment owns this setting"
      return 0
      ;;
  esac

  if [[ -n "${EMITTED_ENV_KEYS[$key]+present}" ]]; then
    die "duplicate runtime environment key after normalization: $key"
  fi

  EMITTED_ENV_KEYS["$key"]=1

  printf '%s=%s\n' "$key" "$value" >> "$RUNTIME_ENV_FILE"
}

# ---------------------------------------------------------------------------
# DOTENV NORMALIZATION
# ---------------------------------------------------------------------------

normalize_dotenv() {
  local line
  local trimmed
  local key
  local value
  local normalized_key

  while IFS= read -r line || [[ -n "$line" ]]; do

    # Support Windows CRLF files.
    line="${line%$'\r'}"

    trimmed="${line#"${line%%[![:space:]]*}"}"

    # Ignore blank lines and comments.
    [[ -z "${trimmed//[[:space:]]/}" ]] && continue
    [[ "$trimmed" == \#* ]] && continue

    line="$trimmed"

    # Support export KEY=value.
    if [[ "$line" == export\ * ]]; then
      line="${line#export }"
      line="${line#"${line%%[![:space:]]*}"}"
    fi

    [[ "$line" == *=* ]] ||
      die "malformed environment line in $APP_ENV_SOURCE"

    key="${line%%=*}"
    value="${line#*=}"

    # Trim whitespace around key.
    key="$(printf '%s' "$key" |
      sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"

    [[ "$key" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] ||
      die "invalid environment key in $APP_ENV_SOURCE"

    # Remove matching outer quotes.
    if [[ ${#value} -ge 2 &&
          "${value:0:1}" == '"' &&
          "${value: -1}" == '"' ]]; then

      value="${value:1:${#value}-2}"

    elif [[ ${#value} -ge 2 &&
            "${value:0:1}" == "'" &&
            "${value: -1}" == "'" ]]; then

      value="${value:1:${#value}-2}"
    fi

    [[ "$value" != *$'\r'* ]] ||
      die "unsupported carriage return in value for $key"

    [[ "$value" != *$'\n'* ]] ||
      die "multiline values are not supported for $key"

    normalized_key="$(canonical_env_key "$key")"

    emit_env "$normalized_key" "$value"

  done < "$APP_ENV_SOURCE"
}

# ---------------------------------------------------------------------------
# JSON ENVIRONMENT NORMALIZATION
# ---------------------------------------------------------------------------

normalize_json_env() {
  command -v python3 >/dev/null 2>&1 ||
    die "python3 is required to read $APP_ENV_SOURCE"

  python3 - "$APP_ENV_SOURCE" >> "$RUNTIME_ENV_FILE" <<'PYJSON'
import json
import re
import sys


def unique_object(pairs):
    result = {}

    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate JSON key: {key}")

        result[key] = value

    return result


aliases = {
    "REDIS_CONNECTION_STRING": "Redis__ConnectionString",
    "DB_CONNECTION_STRING": "ConnectionStrings__MonevalConnection",
    "VAULT_SECRET_PATH": "Vault__SecretPath",
    "VAULT_MOUNT_POINT": "Vault__MountPoint",
    "VAULT_ENVIRONMENT": "Vault__Environment",
    "VAULT_SERVICE_NAME": "Vault__ServiceName",
    "VAULT_ENABLED": "Vault__Enabled",
}

with open(sys.argv[1], encoding="utf-8") as source:
    values = json.load(source, object_pairs_hook=unique_object)

if not isinstance(values, dict):
    raise SystemExit("application JSON environment must be a flat object")

seen = set()

for key, value in values.items():
    if not isinstance(key, str):
        raise SystemExit("environment keys must be strings")

    if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", key):
        raise SystemExit(f"invalid environment key: {key!r}")

    output_key = aliases.get(key, key)

    # The blue/green deploy script sets these values for the selected slot.
    if output_key in {
        "ASPNETCORE_URLS",
        "ASPNETCORE_HTTP_PORTS",
        "HEALTHCHECK_PORT",
    }:
        continue

    if output_key in seen:
        raise SystemExit(
            f"duplicate runtime environment key after normalization: {output_key}"
        )

    seen.add(output_key)

    if value is None:
        text = ""
    elif isinstance(value, bool):
        text = "true" if value else "false"
    elif isinstance(value, (str, int, float)):
        text = str(value)
    else:
        raise SystemExit(
            f"environment value for {key} must be scalar"
        )

    if "\x00" in text or "\n" in text or "\r" in text:
        raise SystemExit(
            f"environment value for {key} contains an unsupported newline or NUL"
        )

    print(f"{output_key}={text}")

PYJSON
}

# ---------------------------------------------------------------------------
# ENVIRONMENT VALIDATION
# ---------------------------------------------------------------------------

env_has_nonempty_key() {
  local wanted="$1"

  awk -F= -v wanted="$wanted" '
    $1 == wanted {
      value = substr($0, index($0, "=") + 1)

      if (value ~ /[^[:space:]]/) {
        found = 1
      }
    }

    END {
      exit(found ? 0 : 1)
    }
  ' "$RUNTIME_ENV_FILE"
}

require_nonempty_env() {
  local name="$1"

  if ! env_has_nonempty_key "$name"; then
    die "$name is missing or empty in $APP_ENV_SOURCE"
  fi
}

# ---------------------------------------------------------------------------
# ATOMIC STATE AND NGINX CONFIGURATION HELPERS
# ---------------------------------------------------------------------------

write_active_slot() {
  local slot="$1"
  local tmp

  mkdir -p "$(dirname "$ACTIVE_SLOT_FILE")"

  tmp="$(mktemp "$(dirname "$ACTIVE_SLOT_FILE")/.${APP_NAME}.active-slot.XXXXXX")"

  printf '%s\n' "$slot" > "$tmp"
  chmod 644 "$tmp"

  mv -f "$tmp" "$ACTIVE_SLOT_FILE"
}

write_upstream() {
  local backend="$1"
  local tmp

  mkdir -p "$UPSTREAM_DIR"

  tmp="$(mktemp "$UPSTREAM_DIR/.${UPSTREAM_NAME}.XXXXXX")"

  cat > "$tmp" <<EOF
# Generated by the staging GitHub Actions workflow — $(date -u +%Y-%m-%dT%H:%M:%SZ)
# app=$APP_NAME
map '' \$${UPSTREAM_NAME}_backend {
    default ${backend};
}
EOF

  chmod 644 "$tmp"
  mv -f "$tmp" "$UPSTREAM_FILE"
}

backup_upstream() {
  local tmp

  tmp="$(mktemp "$UPSTREAM_DIR/.${UPSTREAM_NAME}.backup.XXXXXX")"

  if ! cp -p "$UPSTREAM_FILE" "$tmp"; then
    rm -f "$tmp"
    return 1
  fi

  UPSTREAM_BACKUP="$tmp"
}

restore_upstream() {
  if [[ -n "$UPSTREAM_BACKUP" && -r "$UPSTREAM_BACKUP" ]]; then
    mv -f "$UPSTREAM_BACKUP" "$UPSTREAM_FILE"
    UPSTREAM_BACKUP=""
  elif [[ "$HAD_UPSTREAM" != true ]]; then
    rm -f "$UPSTREAM_FILE"
  fi

  UPSTREAM_WRITTEN=false
}

# ---------------------------------------------------------------------------
# DOCKER NETWORK HELPERS
# ---------------------------------------------------------------------------

container_has_network() {
  local container="$1"
  local network="$2"
  local networks

  networks="$(
    docker inspect \
      -f '{{range $name, $cfg := .NetworkSettings.Networks}}{{println $name}}{{end}}' \
      "$container" 2>/dev/null
  )" || return 1

  grep -Fqx -- "$network" <<< "$networks"
}

ensure_network_attached() {
  local container="$1"
  local network="$2"

  if container_has_network "$container" "$network"; then
    return 0
  fi

  log "attaching $container to Docker network $network"

  docker network connect "$network" "$container"

  NETWORK_CHANGED=true
}

# ---------------------------------------------------------------------------
# SLOT PORT CONTRACT
# ---------------------------------------------------------------------------

assert_candidate_port_environment() {
  local container="$1"
  local port="$2"
  local configured
  local expected
  local key
  local actual

  configured="$(
    docker inspect "$container" \
      --format '{{range .Config.Env}}{{println .}}{{end}}'
  )" || die "cannot inspect runtime port configuration for $container"

  for expected in \
    "ASPNETCORE_URLS=http://+:${port}" \
    "ASPNETCORE_HTTP_PORTS=${port}" \
    "HEALTHCHECK_PORT=${port}"; do
    key="${expected%%=*}"
    actual="$(awk -F= -v key="$key" '$1 == key { print }' <<< "$configured")"

    [[ "$actual" == "$expected" ]] ||
      die "$container has an unexpected $key value; expected the selected blue/green port"
  done
}

# ---------------------------------------------------------------------------
# DOCKER HEALTH CHECK
# ---------------------------------------------------------------------------

wait_for_container_health() {
  local container="$1"
  local state
  local status
  local attempt

  for ((attempt = 1; attempt <= 60; attempt++)); do

    state="$(
      docker inspect -f '{{.State.Status}}' "$container" 2>/dev/null || true
    )"

    if [[ "$state" != running ]]; then
      log "$container is not running; current state: ${state:-unknown}"
      filtered_logs "$container" 300 100
      return 1
    fi

    status="$(
      docker inspect \
        -f '{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' \
        "$container" 2>/dev/null || true
    )"

    case "$status" in
      healthy)
        log "$container is Docker-healthy"
        return 0
        ;;

      unhealthy|none)
        log "$container Docker health status: $status"

        docker inspect "$container" \
          --format '{{if .State.Health}}{{range .State.Health.Log}}{{println "Exit:" .ExitCode "Output:" .Output}}{{end}}{{end}}' \
          2>&1 || true

        filtered_logs "$container" 300 100

        return 1
        ;;

      starting)
        ;;

      *)
        log "unexpected Docker health status for $container: $status"
        ;;
    esac

    sleep 5
  done

  log "timed out waiting for Docker health on $container"

  docker inspect "$container" \
    --format '{{if .State.Health}}{{range .State.Health.Log}}{{println "Exit:" .ExitCode "Output:" .Output}}{{end}}{{end}}' \
    2>&1 || true

  filtered_logs "$container" 300 100

  return 1
}

# ---------------------------------------------------------------------------
# APPLICATION READINESS CHECK
#
# The candidate image does not necessarily ship curl (hardened/chiseled .NET
# images do not), so probing with `docker exec <candidate> curl` can never
# succeed. Probe from the Nginx container instead: it uses the same Docker
# network path and Docker DNS name that real traffic will use after cutover,
# and it already has wget.
#
# The last wget output is logged on every failed attempt so the real reason
# (DNS failure, connection refused, HTTP 503, ...) is always visible.
# ---------------------------------------------------------------------------

wait_for_container_http() {
  local container="$1"
  local port="$2"
  local path="$3"
  local url="http://${container}:${port}${path}"
  local attempt
  local out=""

  for ((attempt = 1; attempt <= READY_ATTEMPTS; attempt++)); do
    if out="$(docker exec "$NGINX_CONTAINER" wget -S -O /dev/null -T 5 "$url" 2>&1)"; then
      log "readiness probe passed on attempt ${attempt}/${READY_ATTEMPTS}: ${url}"
      [[ -z "$out" ]] || printf '%s\n' "$out" | tail -n 15
      return 0
    fi

    log "readiness attempt ${attempt}/${READY_ATTEMPTS} failed: $(printf '%s' "${out:-no output}" | tail -n 3 | tr '\n' ' ')"
    sleep "$READY_INTERVAL"
  done

  log "readiness probe failed after ${READY_ATTEMPTS} attempts: ${url}"
  [[ -z "$out" ]] || printf '%s\n' "$out" | tail -n 40
  return 1
}

# ---------------------------------------------------------------------------
# CANDIDATE DIAGNOSTICS
#
# Ordered so the highest-value information comes first. Application logs go
# last and are filtered, so truncation of SSM output cannot hide the cause.
# ---------------------------------------------------------------------------

diagnose_candidate() {
  local container="$1"
  local port="$2"

  log "========== CANDIDATE CONTAINER STATE =========="
  docker inspect "$container" \
    --format 'Status={{.State.Status}} ExitCode={{.State.ExitCode}} Error={{.State.Error}} Health={{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' \
    2>&1 || true

  log "========== NGINX-TO-CANDIDATE LIVENESS RESPONSE =========="
  docker exec "$NGINX_CONTAINER" wget -S -O - -T 5 \
    "http://${container}:${port}${LIVE_PATH}" 2>&1 | tail -n 40 || true

  log "========== NGINX-TO-CANDIDATE READINESS RESPONSE =========="
  docker exec "$NGINX_CONTAINER" wget -S -O - -T 10 \
    "http://${container}:${port}${READY_PATH}" 2>&1 | tail -n 40 || true

  log "========== DOES THE CANDIDATE IMAGE SHIP CURL/WGET? =========="
  docker exec "$container" sh -c 'command -v curl || echo "curl: not found"; command -v wget || echo "wget: not found"' 2>&1 || true

  log "========== DOCKER HEALTH HISTORY =========="
  docker inspect "$container" \
    --format '{{if .State.Health}}{{range .State.Health.Log}}{{println "Exit:" .ExitCode "Output:" .Output}}{{end}}{{end}}' \
    2>&1 | tail -n 10 || true

  log "========== CANDIDATE NETWORKS =========="
  docker inspect "$container" \
    --format '{{range $name, $cfg := .NetworkSettings.Networks}}{{$name}}={{$cfg.IPAddress}} {{end}}' \
    2>&1 || true

  log "========== CANDIDATE PORT CONFIGURATION =========="
  docker inspect "$container" \
    --format 'Exposed={{json .Config.ExposedPorts}} Published={{json .NetworkSettings.Ports}}' \
    2>&1 || true

  log "========== EFFECTIVE SLOT PORT ENVIRONMENT =========="
  docker inspect "$container" \
    --format '{{range .Config.Env}}{{println .}}{{end}}' 2>&1 |
    grep -E '^(ASPNETCORE_URLS|ASPNETCORE_HTTP_PORTS|HEALTHCHECK_PORT)=' || true

  log "========== APPLICATION ERRORS (filtered) =========="
  docker logs --timestamps --tail 500 "$container" 2>&1 |
    grep -E '"Level":"(Error|Critical|Fatal)"|Unhandled|Exception' |
    tail -n 30 || true

  log "========== APPLICATION LOGS (filtered, last 60 lines) =========="
  filtered_logs "$container" 500 60
}

# ---------------------------------------------------------------------------
# ACTIVE SLOT AND TARGET SELECTION
# ---------------------------------------------------------------------------

ACTIVE=""
HAD_ACTIVE_STATE=false

if [[ -r "$ACTIVE_SLOT_FILE" ]]; then
  ACTIVE="$(tr -d '[:space:]' < "$ACTIVE_SLOT_FILE")"
  HAD_ACTIVE_STATE=true
else
  # Initial deployment: blue is the first candidate.
  ACTIVE="green"
fi

[[ "$ACTIVE" == "blue" || "$ACTIVE" == "green" ]] ||
  die "invalid active-slot state '$ACTIVE'"

if [[ "$DEPLOY_MODE" == "rollback" && "$HAD_ACTIVE_STATE" != true ]]; then
  die "no active-slot state exists; there is no known-good slot to roll back to"
fi

TARGET="$(other_slot "$ACTIVE")"
TARGET_PORT="$(slot_port "$TARGET")"

ACTIVE_CONTAINER="${APP_NAME}-${ACTIVE}"
TARGET_CONTAINER="${APP_NAME}-${TARGET}"

if [[ "$DEPLOY_MODE" == "deploy" ]]; then
  : "${DEPLOY_IMAGE:?DEPLOY_IMAGE must be provided for deploy mode}"

  [[ "$DEPLOY_IMAGE" =~ @sha256:[a-f0-9]{64}$ ]] ||
    die "DEPLOY_IMAGE must use an immutable sha256 digest"

else
  DEPLOY_IMAGE=""

  docker inspect "$TARGET_CONTAINER" >/dev/null 2>&1 ||
    die "rollback target $TARGET_CONTAINER is not present; deploy with a known-good image first"
fi

# ---------------------------------------------------------------------------
# PRE-DEPLOYMENT INFRASTRUCTURE VALIDATION
# ---------------------------------------------------------------------------

for network in nomaos_edge nomaos_data; do
  docker network inspect "$network" >/dev/null 2>&1 ||
    die "required Docker network is missing: $network"
done

docker inspect -f '{{.State.Status}}' "$NGINX_CONTAINER" 2>/dev/null |
  grep -qx running ||
  die "Nginx container '$NGINX_CONTAINER' is not running"

mkdir -p \
  "$NOMAOS_STATE_DIR/state" \
  "$NOMAOS_STATE_DIR/logs/$APP_NAME" \
  "$NOMAOS_STATE_DIR/env" \
  "$UPSTREAM_DIR"

# ---------------------------------------------------------------------------
# FAILURE RECOVERY STATE
# ---------------------------------------------------------------------------

UPSTREAM_WRITTEN=false
HAD_UPSTREAM=false
UPSTREAM_BACKUP=""

CANDIDATE_CREATED=false
NETWORK_CHANGED=false

cleanup_on_failure() {
  local rc=$?

  trap - EXIT

  if [[ "$ECR_LOGIN_ACTIVE" == true && -n "$REGISTRY" ]]; then
    docker logout "$REGISTRY" >/dev/null 2>&1 || true
    ECR_LOGIN_ACTIVE=false
  fi

  if (( rc == 0 )); then
    [[ -z "$RUNTIME_ENV_FILE" ]] || rm -f "$RUNTIME_ENV_FILE"
    [[ -z "$MIGRATION_ENV_FILE" ]] || rm -f "$MIGRATION_ENV_FILE"
    [[ -z "$UPSTREAM_BACKUP" ]] || rm -f "$UPSTREAM_BACKUP"
    return 0
  fi

  log "release failed (exit $rc); restoring the previous slot"

  if [[ "$UPSTREAM_WRITTEN" == true ]]; then
    if restore_upstream; then
      if docker exec "$NGINX_CONTAINER" nginx -t >/dev/null 2>&1; then
        docker exec "$NGINX_CONTAINER" nginx -s reload ||
          log "WARNING: Nginx reload failed during recovery"
      else
        log "WARNING: restored Nginx configuration failed validation; inspect the edge immediately"
      fi
    else
      log "WARNING: could not restore the previous Nginx upstream"
    fi

    if [[ "$HAD_ACTIVE_STATE" == true ]]; then
      write_active_slot "$ACTIVE" ||
        log "WARNING: could not restore active-slot state"
    else
      rm -f "$ACTIVE_SLOT_FILE"
    fi
  fi

  if [[ "$DEPLOY_MODE" == "deploy" && "$CANDIDATE_CREATED" == true ]]; then
    log "removing failed candidate container $TARGET_CONTAINER"
    docker rm -f "$TARGET_CONTAINER" >/dev/null 2>&1 || true
  fi

  [[ -z "$UPSTREAM_BACKUP" ]] || rm -f "$UPSTREAM_BACKUP"
  [[ -z "$RUNTIME_ENV_FILE" ]] || rm -f "$RUNTIME_ENV_FILE"
  [[ -z "$MIGRATION_ENV_FILE" ]] || rm -f "$MIGRATION_ENV_FILE"

  exit "$rc"
}

trap cleanup_on_failure EXIT

# ---------------------------------------------------------------------------
# ENSURE NGINX UPSTREAM INCLUDE EXISTS
# ---------------------------------------------------------------------------

if [[ -e "$UPSTREAM_FILE" ]]; then

  [[ -f "$UPSTREAM_FILE" && -r "$UPSTREAM_FILE" ]] ||
    die "Nginx upstream file exists but is not a readable regular file: $UPSTREAM_FILE"

  HAD_UPSTREAM=true

  backup_upstream ||
    die "could not back up existing Nginx upstream configuration"

else
  log "creating initial Nginx placeholder upstream"

  write_upstream "127.0.0.1:1"
  UPSTREAM_WRITTEN=true
  HAD_UPSTREAM=true

  backup_upstream ||
    die "could not back up the initial Nginx placeholder upstream"

  docker exec "$NGINX_CONTAINER" nginx -t ||
    die "Nginx config failed with the moneval-api placeholder upstream"

  docker exec "$NGINX_CONTAINER" nginx -s reload ||
    die "could not load the moneval-api placeholder upstream"

  UPSTREAM_WRITTEN=false
fi

# ---------------------------------------------------------------------------
# DEPLOY
# ---------------------------------------------------------------------------

if [[ "$DEPLOY_MODE" == "deploy" ]]; then

  log "preparing runtime environment from $APP_ENV_SOURCE"

  RUNTIME_ENV_FILE="$(
    mktemp "$NOMAOS_STATE_DIR/env/.${APP_NAME}.runtime.XXXXXX"
  )"

  chmod 600 "$RUNTIME_ENV_FILE"

  if [[ "$APP_ENV_SOURCE" == *.json ]]; then
    normalize_json_env
  else
    normalize_dotenv
  fi

  # Required Vault connection and authentication variables.
  require_nonempty_env "VAULT_ADDR"
  require_nonempty_env "VAULT_ROLE_ID"
  require_nonempty_env "VAULT_SECRET_ID"

  [[ -r "$SCRIPT_DIR/staging-vault-preflight.py" ]] ||
    die "Vault preflight script is missing: $SCRIPT_DIR/staging-vault-preflight.py"

  MIGRATION_ENV_FILE="$(
    mktemp "$NOMAOS_STATE_DIR/env/.${APP_NAME}.migration.XXXXXX"
  )"
  chmod 600 "$MIGRATION_ENV_FILE"

  log "checking Vault AppRole access and exporting the SQL connection for the isolated migrator"
  if ! docker run --rm \
    --network nomaos_data \
    --read-only \
    --tmpfs /tmp:rw,noexec,nosuid,size=16m \
    --cap-drop ALL \
    --security-opt no-new-privileges \
    --pids-limit 64 \
    --memory 128m \
    --mount "type=bind,src=$RUNTIME_ENV_FILE,dst=/runtime.env,readonly" \
    --mount "type=bind,src=$MIGRATION_ENV_FILE,dst=/migration-connection.env" \
    --mount "type=bind,src=$SCRIPT_DIR/staging-vault-preflight.py,dst=/staging-vault-preflight.py,readonly" \
    "$VAULT_PREFLIGHT_IMAGE" \
    python /staging-vault-preflight.py \
      --env-file /runtime.env \
      --export-connection-env-file /migration-connection.env; then
    die "Vault AppRole preflight or protected SQL connection export failed"
  fi

  if ! awk -F= '
    $1 == "ConnectionStrings__DefaultConnection" && substr($0, index($0, "=") + 1) ~ /[^[:space:]]/ { shared=1 }
    $1 == "ConnectionStrings__MonevalConnection" && substr($0, index($0, "=") + 1) ~ /[^[:space:]]/ { moneval=1 }
    END { exit(shared && moneval ? 0 : 1) }
  ' "$MIGRATION_ENV_FILE"; then
    die "Vault preflight did not produce both protected shared and Moneval SQL connection strings"
  fi

  # Redis may be sourced from Vault or runtime environment configuration.
  if ! env_has_nonempty_key "Redis__ConnectionString" &&
     ! env_has_nonempty_key "NOMAOS_Redis__ConnectionString"; then

    log "Redis connection string is not present in the runtime environment file."
    log "The application must receive Redis:ConnectionString from Vault or another configuration provider."
  fi

  REGISTRY="${DEPLOY_IMAGE%%/*}"

  [[ "${MIGRATOR_IMAGE%@sha256:*}" == "${DEPLOY_IMAGE%@sha256:*}" ]] ||
    die "DEPLOY_IMAGE and MIGRATOR_IMAGE must use the same ECR repository"

  log "logging Docker into ECR and pulling the API and migration artifacts"

  aws ecr get-login-password --region "$AWS_REGION" |
    docker login --username AWS --password-stdin "$REGISTRY" >/dev/null 2>&1
  ECR_LOGIN_ACTIVE=true

  docker pull "$DEPLOY_IMAGE"
  docker pull "$MIGRATOR_IMAGE"
  # Remove the stored registry credential so it is not left in
  # /root/.docker/config.json after the pull (also silences the warning).
  docker logout "$REGISTRY" >/dev/null 2>&1 || true
  ECR_LOGIN_ACTIVE=false

  log "running the dedicated Moneval database migration artifact before candidate startup"
  docker run --rm \
    --network nomaos_data \
    --read-only \
    --tmpfs /tmp:rw,noexec,nosuid,size=64m \
    --cap-drop ALL \
    --security-opt no-new-privileges \
    --pids-limit 128 \
    --memory 512m \
    --cpus 1 \
    --env-file "$MIGRATION_ENV_FILE" \
    "$MIGRATOR_IMAGE"

  log "database migration artifact completed; proceeding to candidate creation"

  # Replace only the inactive slot.
  # The active slot keeps serving throughout candidate startup.
  docker rm -f "$TARGET_CONTAINER" >/dev/null 2>&1 || true

  mkdir -p "$NOMAOS_STATE_DIR/logs/$APP_NAME/$TARGET"

  chown 1654:1654 "$NOMAOS_STATE_DIR/logs/$APP_NAME/$TARGET"

  # Mark candidate for cleanup before creation.
  CANDIDATE_CREATED=true

  log "creating candidate container $TARGET_CONTAINER"

  # Create without starting the application.
  docker create \
    --name "$TARGET_CONTAINER" \
    --restart unless-stopped \
    --network nomaos_edge \
    --expose "$BLUE_PORT" \
    --expose "$GREEN_PORT" \
    --env-file "$RUNTIME_ENV_FILE" \
    --env "ASPNETCORE_ENVIRONMENT=$ASPNETCORE_ENVIRONMENT" \
    --env "AWS_REGION=$AWS_REGION" \
    --env "DOTNET_ENVIRONMENT=$ASPNETCORE_ENVIRONMENT" \
    --env "ASPNETCORE_URLS=http://+:${TARGET_PORT}" \
    --env "ASPNETCORE_HTTP_PORTS=${TARGET_PORT}" \
    --env "HEALTHCHECK_PORT=${TARGET_PORT}" \
    --env "COMMIT_SHA=$COMMIT_SHA" \
    --env "GIT_SHA=$COMMIT_SHA" \
    --volume "$NOMAOS_STATE_DIR/logs/$APP_NAME/$TARGET:/app/logs" \
    "$DEPLOY_IMAGE" >/dev/null

  assert_candidate_port_environment "$TARGET_CONTAINER" "$TARGET_PORT"

  log "attaching candidate to the data network before startup"

  ensure_network_attached "$TARGET_CONTAINER" "nomaos_edge"
  ensure_network_attached "$TARGET_CONTAINER" "nomaos_data"

  # The application starts only after both networks are attached.
  log "starting candidate container $TARGET_CONTAINER"

  docker start "$TARGET_CONTAINER" >/dev/null

else
  log "preparing rollback: $ACTIVE -> $TARGET"
fi

# ---------------------------------------------------------------------------
# ENSURE TARGET NETWORK ATTACHMENT
# ---------------------------------------------------------------------------

NETWORK_CHANGED=false

ensure_network_attached "$TARGET_CONTAINER" "nomaos_edge"
ensure_network_attached "$TARGET_CONTAINER" "nomaos_data"

TARGET_STATE="$(
  docker inspect -f '{{.State.Status}}' "$TARGET_CONTAINER" 2>/dev/null || true
)"

case "$TARGET_STATE" in
  running)
    if [[ "$DEPLOY_MODE" == "rollback" && "$NETWORK_CHANGED" == true ]]; then
      log "restarting rollback target because its Docker networks were repaired"
      docker restart "$TARGET_CONTAINER" >/dev/null
    fi
    ;;

  restarting)
    log "$TARGET_CONTAINER is already restarting"
    ;;

  paused)
    log "unpausing $TARGET_CONTAINER"
    docker unpause "$TARGET_CONTAINER" >/dev/null
    ;;

  created|exited)
    log "starting $TARGET_CONTAINER"
    docker start "$TARGET_CONTAINER" >/dev/null
    ;;

  *)
    die "cannot start or validate $TARGET_CONTAINER; Docker state is '${TARGET_STATE:-unknown}'"
    ;;
esac

# ---------------------------------------------------------------------------
# WAIT FOR DOCKER HEALTH
# ---------------------------------------------------------------------------

log "waiting for Docker health on $TARGET_CONTAINER"

if ! wait_for_container_health "$TARGET_CONTAINER"; then
  die "$TARGET_CONTAINER did not become healthy"
fi

# ---------------------------------------------------------------------------
# APPLICATION READINESS (probed from Nginx, i.e. the real traffic path)
# ---------------------------------------------------------------------------

log "checking application readiness via Nginx: http://${TARGET_CONTAINER}:${TARGET_PORT}${READY_PATH}"

if ! wait_for_container_http \
  "$TARGET_CONTAINER" \
  "$TARGET_PORT" \
  "$READY_PATH"; then

  diagnose_candidate "$TARGET_CONTAINER" "$TARGET_PORT"
  die "readiness check failed for $TARGET_CONTAINER on port $TARGET_PORT; candidate was not cut over"
fi

log "application readiness check passed (Nginx-to-candidate path verified)"

# ---------------------------------------------------------------------------
# NGINX UPSTREAM CUTOVER
# ---------------------------------------------------------------------------

log "switching Nginx to $TARGET_CONTAINER:$TARGET_PORT"

write_upstream "${TARGET_CONTAINER}:${TARGET_PORT}"
UPSTREAM_WRITTEN=true

docker exec "$NGINX_CONTAINER" nginx -t ||
  die "Nginx config failed after upstream update"

docker exec "$NGINX_CONTAINER" nginx -s reload ||
  die "Nginx reload failed after upstream update"

# Update active-slot state only after Nginx accepts the new upstream.
write_active_slot "$TARGET"

# ---------------------------------------------------------------------------
# POST-CUTOVER EDGE HEALTH CHECK
# ---------------------------------------------------------------------------

log "checking the Nginx edge endpoint"

edge_ok=false
edge_out=""

for attempt in 1 2 3 4 5 6; do

  if edge_out="$(docker exec "$NGINX_CONTAINER" wget -S -q -O /dev/null -T 5 \
    --header="Host: $EDGE_HEALTH_HOST" \
    "$EDGE_HEALTH_URL" 2>&1)"; then

    edge_ok=true
    break
  fi

  log "edge health check attempt $attempt failed: $(printf '%s' "${edge_out:-no output}" | tail -n 2 | tr '\n' ' ')"
  sleep 2
done

[[ "$edge_ok" == true ]] ||
  die "post-cutover Nginx health check failed; previous slot will be restored"

# ---------------------------------------------------------------------------
# SUCCESS
# ---------------------------------------------------------------------------

UPSTREAM_WRITTEN=false

[[ -z "$UPSTREAM_BACKUP" ]] || rm -f "$UPSTREAM_BACKUP"
UPSTREAM_BACKUP=""

log "SUCCESS: $APP_NAME is serving on $TARGET_CONTAINER at port $TARGET_PORT"

if [[ "$DEPLOY_MODE" == "deploy" ]]; then
  log "previous slot $ACTIVE_CONTAINER remains running for rollback"
else
  log "rollback complete; previous slot $ACTIVE_CONTAINER remains running"
fi
