#!/usr/bin/env bash
# Log tail helper: logs.sh [edge|blue|green|all] [extra docker compose logs args]
set -Eeuo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "${SCRIPT_DIR}/lib.sh"

TARGET="${1:-all}"
if (( $# >= 1 )); then shift; fi

case "${TARGET}" in
  edge)  dc logs --tail="${TAIL:-200}" "$@" edge ;;
  blue)  dc logs --tail="${TAIL:-200}" "$@" me-api-blue ;;
  green) dc logs --tail="${TAIL:-200}" "$@" me-api-green ;;
  all)   dc logs --tail="${TAIL:-200}" "$@" ;;
  *) die "unknown target '${TARGET}' (expected edge|blue|green|all)" ;;
esac
