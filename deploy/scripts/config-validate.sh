#!/usr/bin/env bash
# =============================================================================
# Configuration validation for the deploy kit — names and shapes only,
# never values. Exits non-zero on any finding so it can gate pipelines.
# =============================================================================
set -Eeuo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "${SCRIPT_DIR}/lib.sh"

problems=0
ok()   { info "ok: $1"; }
fail() { warn "FAIL: $1"; problems=$((problems + 1)); }

ENV_FILE="${1:-${ME_STATE_DIR}/env/me-api.env}"

# --- required variable NAMES (values are never read out loud) -----------------
REQUIRED_KEYS=(
  "ConnectionStrings__DefaultConnection"
  "Jwt__Key"
  "Jwt__Issuer"
  "Jwt__Audience"
  "InternalAccess__ApiKey"
)
PLACEHOLDER_MARKERS=("__")

if [[ ! -f "${ENV_FILE}" ]]; then
  fail "env file missing: ${ENV_FILE}"
else
  for key in "${REQUIRED_KEYS[@]}"; do
    if ! grep -q "^${key}=" "${ENV_FILE}"; then
      fail "env file is missing required key: ${key}"
      continue
    fi
    value="$(grep "^${key}=" "${ENV_FILE}" | tail -1 | cut -d= -f2-)"
    for marker in "${PLACEHOLDER_MARKERS[@]}"; do
      if [[ "${value}" == *"${marker}"* ]]; then
        fail "key ${key} still contains a placeholder value"
      fi
    done
    if [[ -z "${value}" ]]; then
      fail "key ${key} is empty"
    fi
  done

  # Vault coherence: either all four present or none of them unless disabled.
  vault_count=0
  for key in VAULT_ADDR VAULT_ROLE_ID VAULT_SECRET_ID VAULT_SECRET_PATH; do
    if grep -q "^${key}=." "${ENV_FILE}"; then
      vault_count=$((vault_count + 1))
    fi
  done
  if (( vault_count > 0 && vault_count < 4 )); then
    fail "Vault is partially configured (${vault_count}/4 VAULT_* variables) — set all of VAULT_ADDR, VAULT_ROLE_ID, VAULT_SECRET_ID, VAULT_SECRET_PATH"
  elif (( vault_count == 4 )); then
    ok "Vault fully configured (${vault_count}/4)"
  else
    ok "Vault not configured (optional — will be disabled)"
  fi
fi

# --- permission hygiene --------------------------------------------------------
if [[ -f "${ENV_FILE}" ]]; then
  perms="$(stat -c '%a' "${ENV_FILE}")"
  [[ "${perms}" == "600" ]] || fail "env file mode ${perms} (expected 600)"
fi
for dir in "${ME_STATE_DIR}" "${ME_STATE_DIR}/env" "${ME_STATE_DIR}/nginx/conf.d"; do
  [[ -d "${dir}" ]] || fail "missing state directory: ${dir}"
done

# --- compose + nginx contract --------------------------------------------------
export ME_API_IMAGE="${ME_API_IMAGE:-docker.io/library/placeholder:latest}"
if ME_STATE_DIR="${ME_STATE_DIR}" dc config -q >/dev/null 2>&1; then
  ok "compose configuration is valid"
else
  fail "compose configuration invalid (docker compose config -q) — run with ME_API_IMAGE set"
fi

# Render the nginx contract with dummy values and confirm no placeholder text survives.
tmp="$(mktemp)"
trap 'rm -f "${tmp}"' EXIT
ACTIVE_SLOT=blue SERVER_NAME=example.invalid \
  envsubst '${ACTIVE_SLOT} ${SERVER_NAME}' < "${ME_NGINX_TEMPLATE}" > "${tmp}"
if grep -qE '\$\{(ACTIVE_SLOT|SERVER_NAME)\}' "${tmp}"; then
  fail "nginx template left unresolved placeholders"
else
  ok "nginx template renders completely"
fi
if ! grep -q "server me-api-blue:8080" "${tmp}"; then
  fail "nginx template did not render the expected static upstream"
else
  ok "nginx static upstream contract renders (me-api-blue:8080)"
fi

if (( problems > 0 )); then
  die "configuration validation failed with ${problems} problem(s)"
fi
info "configuration validation passed"
exit 0
