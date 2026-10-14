#!/usr/bin/env bash
# Runs the destination test suite with coverage and enforces the scoped
# coverage gate (>=95% line + branch on the newly owned health/observability
# modules). Fails when tests fail, when reports are missing, or when the
# gate is not met — matching the reference's enforcement semantics.
set -Eeuo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
CONFIGURATION="${CONFIGURATION:-Release}"
RESULTS_DIR="${REPO_ROOT}/artifacts/test-results"

cd "${REPO_ROOT}"
mkdir -p "${RESULTS_DIR}"

echo "==> dotnet test (${CONFIGURATION}) with XPlat coverage"
dotnet test "${SCRIPT_DIR}/Agrovesto.Backend.MonitoringEvaluation.Test.csproj" \
  --configuration "${CONFIGURATION}" \
  --settings "${REPO_ROOT}/coverlet.runsettings" \
  --collect:"XPlat Code Coverage" \
  --results-directory "${RESULTS_DIR}" \
  --logger "trx;LogFileName=test-results.trx"

COBERTURA_REPORT="$(find "${RESULTS_DIR}" -name 'coverage.cobertura.xml' -print -quit)"
if [[ -z "${COBERTURA_REPORT}" ]]; then
  echo "::error::coverage.cobertura.xml was not produced — failing the gate rather than passing vacuously." >&2
  exit 2
fi
echo "==> cobertura report: ${COBERTURA_REPORT}"

MIN_LINE="${MIN_LINE_COVERAGE:-0.95}"
MIN_BRANCH="${MIN_BRANCH_COVERAGE:-0.95}"
echo "==> enforcing scoped coverage gate (line >= ${MIN_LINE}, branch >= ${MIN_BRANCH})"
python3 "${REPO_ROOT}/tools/coverage_gate.py" \
  --cobertura "${COBERTURA_REPORT}" \
  --min-line "${MIN_LINE}" \
  --min-branch "${MIN_BRANCH}"
