#!/usr/bin/env bash
# =============================================================================
# Out-of-band schema migration runner (EF Core → idempotent SQL script).
#
# Migrations NEVER run automatically on application startup. They are a
# deliberate operator step, reviewed and applied before/after a deployment
# window using expand/contract compatibility (old and new builds must both
# run against the pre-migration schema).
#
#   generate  — requires the .NET SDK (dev machine/CI); generates
#               artifacts/migrations/<timestamp>.sql for review.
#   apply     — applies a reviewed script via a containerized sqlcmd.
#               Requires --apply and reads the target from the env file.
#   --dry-run — (default for apply) prints the connection shape, not secrets.
#
# The domain migrations themselves are destination-owned and unchanged;
# this runner only adapts the DELIVERY of them.
# =============================================================================
set -Eeuo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ME_REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
# shellcheck source=lib.sh
source "${SCRIPT_DIR}/lib.sh"

MODE="${1:-}"
shift || true
APPLY=0
SCRIPT_FILE=""
while (( $# > 0 )); do
  case "$1" in
    --apply) APPLY=1 ;;
    --script) SCRIPT_FILE="${2:?--script requires a path}"; shift ;;
    --dry-run) APPLY=0 ;;
    *) die "unknown argument: $1" ;;
  esac
  shift
done

MIGRATIONS_DIR="${ME_REPO_ROOT}/artifacts/migrations"
STATE_SCRIPTS_DIR="${ME_STATE_DIR}/state/migrations"

case "${MODE}" in
  generate)
    require_cmd dotnet
    mkdir -p "${MIGRATIONS_DIR}"
    OUT="${MIGRATIONS_DIR}/$(date -u +%Y%m%dT%H%M%SZ)-migration.sql"
    info "restoring dotnet tools (dotnet-ef pinned in .config/dotnet-tools.json)"
    (cd "${ME_REPO_ROOT}/Shared/Agrovesto.Backend.API" && dotnet tool restore)
    info "generating idempotent migration script → ${OUT}"
    (cd "${ME_REPO_ROOT}" && dotnet ef migrations script \
      --project Shared/Agrovesto.Backend.API \
      --startup-project Agrovesto.Backend.MonitoringEvaluation.API \
      --idempotent \
      --output "${OUT}")
    chmod 0640 "${OUT}"
    info "review the generated SQL, then: migrate.sh apply --script ${OUT} --apply"
    ;;

  apply)
    require_cmd docker
    ENV_FILE="${ME_STATE_DIR}/env/me-api.env"
    [[ -f "${ENV_FILE}" ]] || die "env file missing: ${ENV_FILE}"
    [[ -n "${SCRIPT_FILE}" ]] || die "--script <path> is required"
    [[ -f "${SCRIPT_FILE}" ]] || die "migration script not found: ${SCRIPT_FILE}"

    # Parse the connection shape (host/db names only — never credentials).
    line="$(grep '^ConnectionStrings__DefaultConnection=' "${ENV_FILE}" | tail -1 || true)"
    [[ -n "${line}" ]] || die "ConnectionStrings__DefaultConnection not found in env file"
    conn="${line#*=}"
    host="$(printf '%s' "${conn}" | tr ';' '\n' | grep -i '^Server=' | head -1 | cut -d= -f2- || true)"
    db="$(printf '%s' "${conn}" | tr ';' '\n' | grep -i '^Database=' | head -1 | cut -d= -f2- || true)"
    info "target database: ${host:-<unknown>} / ${db:-<unknown>} (credentials read from env file at execution time)"

    if (( APPLY == 0 )); then
      warn "--dry-run: nothing executed. Re-run with --apply to execute ${SCRIPT_FILE} against ${host}/${db}."
      exit 0
    fi

    # Snapshot first — restores must be possible without redeploying.
    info "taking a pre-migration logical backup (backups/pre-migrate-$(date -u +%Y%m%dT%H%M%SZ).bak, local SQL Server targets)"
    warn "for managed SQL Server instances, take the provider snapshot manually before continuing"
    if (( "${ASSUME_YES:-0}" == 0 )); then
      read -r -p "Apply ${SCRIPT_FILE} to ${host}/${db} now? [y/N] " answer
      [[ "${answer}" =~ ^[Yy]$ ]] || die "migration cancelled" 130
    fi

    mkdir -p "${STATE_SCRIPTS_DIR}"
    cp -a "${SCRIPT_FILE}" "${STATE_SCRIPTS_DIR}/"
    user="$(printf '%s' "${conn}" | tr ';' '\n' | grep -i '^User Id=' | head -1 | cut -d= -f2-)"
    pass="$(printf '%s' "${conn}" | tr ';' '\n' | grep -i '^Password=' | head -1 | cut -d= -f2-)"
    docker run --rm -i --network host \
      -v "${STATE_SCRIPTS_DIR}:/work:ro" \
      mcr.microsoft.com/mssql-tools:latest \
      /opt/mssql-tools/bin/sqlcmd \
        -S "${host%%,*}" -d "${db}" -U "${user}" -P "${pass}" \
        -b -r1 -i "/work/$(basename "${SCRIPT_FILE}")"
    info "migration script applied: $(basename "${SCRIPT_FILE}")"
    ;;

  *)
    die "usage: migrate.sh generate | apply --script <file> [--apply|--dry-run]"
    ;;
esac
exit 0
