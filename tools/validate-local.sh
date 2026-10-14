#!/usr/bin/env bash
# =============================================================================
# Static validation pass for ops assets — no .NET SDK or Docker required.
# Run from anywhere: tools/validate-local.sh
#
# Checks:
#   1. bash -n on every deploy script + this file
#   2. JSON parse: dashboards, ECS task template
#   3. YAML parse: compose files, grafana provisioning, prometheus config/rules,
#      blackbox, loki, tempo, workflows
#   4. Placeholder/template sanity: nginx template renders with envsubst and
#      leaves no ${ACTIVE_SLOT|SERVER_NAME} residue
#   5. Exit-code/lock contract greps on deploy.sh & rollback.sh
#   6. Optional: shellcheck / yamllint when available (warning-only if absent)
# =============================================================================
set -u
cd "$(dirname "$0")/.."
FAIL=0
pass() { printf '  \033[32mPASS\033[0m %s\n' "$*"; }
fail() { printf '  \033[31mFAIL\033[0m %s\n' "$*"; FAIL=1; }
warn() { printf '  \033[33mWARN\033[0m %s\n' "$*"; }

echo "== bash -n =="
bash_list=(deploy/scripts/*.sh tools/coverage_gate.py tools/validate-local.sh Agrovesto.Backend.MonitoringEvaluation.Test/run-tests-with-coverage.sh)
for f in "${bash_list[@]}"; do
    case "$f" in *.py) continue;; esac
    if bash -n "$f" 2>/tmp/vl.err; then pass "$f"; else fail "$f: bash -n: $(cat /tmp/vl.err)"; fi
done

echo "== python syntax =="
python3 -m py_compile tools/coverage_gate.py && pass "tools/coverage_gate.py" || fail "coverage_gate.py compile"

echo "== JSON parse =="
for f in deploy/monitoring/grafana/provisioning/dashboards/json/*.json deploy/ecs/task-definition.template.json .github/dependabot.yml; do
    [ -f "$f" ] || continue
    case "$f" in *.json)
        if python3 -c "import json,sys; json.load(open(sys.argv[1]))" "$f" 2>/tmp/vl.err; then pass "$f"; else fail "$f: $(cat /tmp/vl.err)"; fi;;
    esac
done

echo "== YAML parse =="
if ! python3 -c "import yaml" 2>/dev/null; then
    warn "pyyaml not importable — trying to install (pip install pyyaml)"
    pip install -q pyyaml 2>/dev/null \
      || python3 -m pip install -q --user pyyaml 2>/dev/null \
      || python3 -m pip install -q --break-system-packages pyyaml 2>/dev/null || true
fi
if python3 -c "import yaml" 2>/dev/null; then
    yml_list=(
        deploy/compose/docker-compose.yml
        deploy/compose/docker-compose.local.yml
        deploy/compose/docker-compose.monitoring.yml
        deploy/monitoring/prometheus/prometheus.yml
        deploy/monitoring/prometheus/rules/monitoring-evaluation.yml
        deploy/monitoring/blackbox/blackbox.yml
        deploy/monitoring/loki/loki-config.yaml
        deploy/monitoring/tempo/tempo.yaml
        deploy/monitoring/grafana/provisioning/datasources/datasources.yml
        deploy/monitoring/grafana/provisioning/dashboards/dashboards.yml
        .github/workflows/ci.yml
        .github/workflows/deploy.yml
        .github/workflows/secrets-scan.yml
    )
    for f in "${yml_list[@]}"; do
        [ -f "$f" ] || { fail "missing: $f"; continue; }
        if python3 -c "
import sys, yaml
docs = list(yaml.safe_load_all(open(sys.argv[1])))
assert docs and docs[0] is not None, 'empty document'
" "$f" 2>/tmp/vl.err; then pass "$f"; else fail "$f: $(cat /tmp/vl.err)"; fi
    done
else
    fail "pyyaml unavailable — YAML checks skipped"
fi

echo "== nginx template render =="
if command -v envsubst >/dev/null 2>&1; then
    T=deploy/nginx/conf.d/monitoring-evaluation.conf.template
    OUT=$(ACTIVE_SLOT=blue SERVER_NAME=example.invalid envsubst '${ACTIVE_SLOT} ${SERVER_NAME}' < "$T")
    if printf '%s' "$OUT" | grep -q '\${ACTIVE_SLOT}\|\${SERVER_NAME}'; then
        fail "template leaves placeholder residue"
    else pass "template renders clean"; fi
    printf '%s' "$OUT" | grep -q 'server me-api-blue:8080' && pass "upstream -> me-api-blue" || fail "upstream missing"
else
    warn "envsubst not installed — template render check skipped"
fi

echo "== deploy contract greps =="
grep -q 'exit 2' deploy/scripts/deploy.sh    && pass "deploy.sh: exit 2 present"   || fail "deploy.sh missing exit 2"
grep -Eq 'die .*[^0-9]70([^0-9]|$)' deploy/scripts/lib.sh && pass "lib.sh: lock exit 70" || fail "lib.sh missing lock exit 70"
grep -Eq 'die .*[^0-9]130([^0-9]|$)' deploy/scripts/rollback.sh && pass "rollback.sh: cancel 130" || fail "rollback.sh missing exit 130"
grep -q 'slot' deploy/scripts/deploy.sh      && pass "deploy.sh: slot fragment verify" || fail "deploy.sh missing slot verify"
grep -q 'flock' deploy/scripts/lib.sh        && pass "lib.sh: flock lock"          || fail "lib.sh missing flock"

echo "== optional linters (warning-only) =="
if command -v shellcheck >/dev/null 2>&1; then
    for f in deploy/scripts/*.sh Agrovesto.Backend.MonitoringEvaluation.Test/run-tests-with-coverage.sh; do
        shellcheck -S warning "$f" >/tmp/vl.sc 2>&1 && pass "shellcheck $f" || warn "shellcheck $f (see below)" || true
    done
else
    warn "shellcheck not installed"
fi
if command -v yamllint >/dev/null 2>&1; then
    yamllint -d relaxed deploy .github >/tmp/vl.yl 2>&1 && pass "yamllint deploy .github" || warn "yamllint findings (non-blocking)"
else
    warn "yamllint not installed"
fi

echo
if [ "$FAIL" -eq 0 ]; then
    echo "ALL STATIC CHECKS PASSED"
else
    echo "STATIC CHECK FAILURES PRESENT — see FAIL lines above"
fi
exit "$FAIL"
