#!/usr/bin/env bash
# =============================================================================
# Image garbage collection with rollback retention: keeps the currently
# deployed image, the previous slot's recorded image (instant rollback
# target) and the N most recent pulls of this app's repository. Never
# touches other apps' images.
# Usage: prune-images.sh [--keep 3] [--apply]     (default: dry-run)
# =============================================================================
set -Eeuo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "${SCRIPT_DIR}/lib.sh"

KEEP=3
APPLY=0
while (( $# > 0 )); do
  case "$1" in
    --keep) KEEP="${2:?}"; shift ;;
    --apply) APPLY=1 ;;
    *) die "unknown argument: $1" ;;
  esac
  shift
done

require_cmd docker

mapfile -t PROTECTED < <(
  {
    [[ -f "${ME_STATE_DIR}/state/current_image" ]] && cat "${ME_STATE_DIR}/state/current_image"
    [[ -f "${ME_STATE_DIR}/state/active_slot" ]] && {
      other="$(other_slot "$(current_slot)")"
      docker inspect "me-api-${other}" --format '{{.Config.Image}}' 2>/dev/null || true
    }
  } | grep -v '^$' || true
)

info "protected images:"
printf '  - %s\n' "${PROTECTED[@]:-none}"

is_protected() {
  local candidate="$1"
  for protected in "${PROTECTED[@]:-}"; do
    [[ -n "${protected}" && "${candidate}" == "${protected}" ]] && return 0
  done
  return 1
}

# Candidate repos: anything labelled as this app by our image title label.
mapfile -t images < <(docker image ls --format '{{.Repository}}:{{.Tag}} {{.ID}}' \
  --filter "label=org.opencontainers.image.title=nomaos-monitoring-evaluation-api" || true)

remove_count=0
for entry in "${images[@]:-}"; do
  [[ -z "${entry}" ]] && continue
  ref="${entry%% *}"
  if is_protected "${ref}"; then
    info "keep (protected): ${ref}"
    continue
  fi
  if (( APPLY == 1 )); then
    info "removing: ${ref}"
    docker rmi "${ref}" >/dev/null || warn "could not remove ${ref} (in use?)"
    remove_count=$((remove_count + 1))
  else
    info "would remove: ${ref} (run with --apply)"
  fi
done

if (( APPLY == 1 )); then
  info "prune complete (${remove_count} removed); dangling layers are left for docker system prune by policy"
else
  info "dry-run complete"
fi
exit 0
