#!/usr/bin/env bash
# Operator status view: slot state, images, container health, routing and a
# live probe through the edge. Sanitized output only.
set -Eeuo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "${SCRIPT_DIR}/lib.sh"

ACTIVE_SLOT="$(current_slot)"
echo "== monitoring-evaluation status ($(date -u +%Y-%m-%dT%H:%M:%SZ)) =="
echo "state dir       : ${ME_STATE_DIR}"
echo "active slot     : ${ACTIVE_SLOT}"
if [[ -f "${ME_STATE_DIR}/state/current_image" ]]; then
  echo "current image   : $(tr -d '[:space:]' < "${ME_STATE_DIR}/state/current_image")"
fi

echo
echo "-- containers --"
docker ps -a --filter "name=me-" --format 'table {{.Names}}\t{{.Image}}\t{{.Status}}\t{{.Ports}}' || true

echo
echo "-- edge routing (effective upstream) --"
if [[ -f "${ME_VHOST_CONF}" ]]; then
  grep -E 'server me-api-|server_name' "${ME_VHOST_CONF}" || true
else
  echo "no app vhost rendered (default closed vhost is serving)"
fi

echo
echo "-- live probes --"
for url in \
  "http://127.0.0.1:${EDGE_HTTP_PORT:-80}/__edge_health_default" \
  "http://127.0.0.1:${EDGE_HTTP_PORT:-80}/health/ready" ; do
  code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 "${url}" 2>/dev/null || echo "ERR")"
  echo "${url} -> ${code}"
done
for slot in blue green; do
  port="$(slot_host_port "${slot}")"
  code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 "http://127.0.0.1:${port}/health/ready" 2>/dev/null || echo "ERR")"
  echo "slot ${slot} diag 127.0.0.1:${port}/health/ready -> ${code}"
done
exit 0
