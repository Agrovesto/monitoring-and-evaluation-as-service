#!/usr/bin/env bash
# =============================================================================
# Database backup/restore helper (local + containerized SQL Server targets).
# Managed SQL Server (RDS/Azure SQL) is backed up by the provider — this
# script is for the disposable/local topology and for integrity drills.
#
#   backup.sh backup   [--database X] [--output FILE]
#   backup.sh verify   --backup FILE            (RESTORE VERIFYONLY)
#   backup.sh restore  --backup FILE --database X --confirm
#   backup.sh rowcount --database X             (pre/post validation helper)
#
# All destructive operations require --confirm and print only names/paths.
# =============================================================================
set -Eeuo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "${SCRIPT_DIR}/lib.sh"

MODE="${1:-}"
shift || true

DATABASE="NomaosMe"
BACKUP_FILE=""
CONFIRM=0
OUTPUT=""
while (( $# > 0 )); do
  case "$1" in
    --database) DATABASE="${2:?}"; shift ;;
    --backup) BACKUP_FILE="${2:?}"; shift ;;
    --output) OUTPUT="${2:?}"; shift ;;
    --confirm) CONFIRM=1 ;;
    *) die "unknown argument: $1" ;;
  esac
  shift
done

require_cmd docker

ENV_FILE="${ME_STATE_DIR}/env/me-api.env"
[[ -f "${ENV_FILE}" ]] || die "env file missing: ${ENV_FILE}"
line="$(grep '^ConnectionStrings__DefaultConnection=' "${ENV_FILE}" | tail -1 || true)"
[[ -n "${line}" ]] || die "ConnectionStrings__DefaultConnection not present in env file"
conn="${line#*=}"
field() { printf '%s' "${conn}" | tr ';' '\n' | grep -i "^$1=" | head -1 | cut -d= -f2-; }
SERVER_HOST="$(field Server)"
SQL_USER="$(field 'User Id')"
SQL_PASS="$(field Password)"
SERVER_HOST="${SERVER_HOST%%,*}"

BACKUPS_DIR="${ME_STATE_DIR}/backups"
mkdir -p "${BACKUPS_DIR}"

sqlcmd() {
  docker run --rm -i --network host \
    -v "${BACKUPS_DIR}:/backups" \
    mcr.microsoft.com/mssql-tools:latest \
    /opt/mssql-tools/bin/sqlcmd -S "${SERVER_HOST}" -U "${SQL_USER}" -P "${SQL_PASS}" -b -r1 "$@"
}

case "${MODE}" in
  backup)
    name="$(date -u +%Y%m%dT%H%M%SZ)-${DATABASE}.bak"
    [[ -z "${OUTPUT}" ]] || name="${OUTPUT}"
    info "backing up ${DATABASE} on ${SERVER_HOST} → ${BACKUPS_DIR}/${name}"
    sqlcmd -Q "BACKUP DATABASE [${DATABASE}] TO DISK = N'/backups/${name}' WITH CHECKSUM, COMPRESSION, STATS = 10;"
    sqlcmd -Q "RESTORE VERIFYONLY FROM DISK = N'/backups/${name}';" >/dev/null
    info "backup completed and verified: ${BACKUPS_DIR}/${name}"
    # Retention: keep the newest 14 backups, delete the rest (configurable).
    keep="${BACKUP_KEEP:-14}"
    find "${BACKUPS_DIR}" -maxdepth 1 -name "*-${DATABASE}.bak" -type f | sort -r | tail -n +$((keep + 1)) | xargs -r rm -f
    info "retention applied (keeping ${keep})"
    ;;

  verify)
    [[ -f "${BACKUPS_DIR}/${BACKUP_FILE}" || -f "${BACKUP_FILE}" ]] || die "backup not found: ${BACKUP_FILE}"
    target="/backups/${BACKUP_FILE}"
    [[ -f "${BACKUP_FILE}" ]] && target="/backups/$(basename "${BACKUP_FILE}")" || true
    info "RESTORE VERIFYONLY ${target}"
    sqlcmd -Q "RESTORE VERIFYONLY FROM DISK = N'${target}';"
    info "backup integrity OK"
    ;;

  rowcount)
    sqlcmd -d "${DATABASE}" -Q \
      "SELECT t.name AS [table], p.rows FROM sys.tables t JOIN sys.partitions p ON t.object_id = p.object_id AND p.index_id IN (0,1) ORDER BY t.name;" \
      -W -s ','
    ;;

  restore)
    [[ -n "${BACKUP_FILE}" ]] || die "--backup <file> is required"
    [[ "${CONFIRM}" == "1" ]] || die "restore is destructive — re-run with --confirm"
    src="/backups/${BACKUP_FILE}"
    info "restoring ${src} INTO ${DATABASE} on ${SERVER_HOST}"
    sqlcmd -Q "ALTER DATABASE [${DATABASE}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;"
    sqlcmd -Q "RESTORE DATABASE [${DATABASE}] FROM DISK = N'${src}' WITH REPLACE, CHECKSUM, STATS = 10;"
    sqlcmd -Q "ALTER DATABASE [${DATABASE}] SET MULTI_USER;"
    info "restore complete; verify application-level data (rowcounts: backup.sh rowcount --database ${DATABASE})"
    warn "after a restore, verify SQL users still map to logins (orphaned-user check):"
    warn "  backup.sh restore-fixup --database ${DATABASE}"
    ;;

  restore-fixup)
    sqlcmd -d "${DATABASE}" -Q \
      "EXEC sp_change_users_login 'Report'" -W || true
    info "review the orphaned-user report above; remap logins explicitly as needed"
    ;;

  *)
    die "usage: backup.sh backup|verify|restore|rowcount|restore-fixup [options]"
    ;;
esac
exit 0
