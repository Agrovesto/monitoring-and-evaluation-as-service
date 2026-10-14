## Summary

<!-- What changed and why. Link issues/specs. -->

## Checklist

- [ ] `dotnet build -c Release` passes with zero new warnings
- [ ] `Agrovesto.Backend.MonitoringEvaluation.Test/run-tests-with-coverage.sh` passes (≥95% line & branch on gated scopes)
- [ ] No startup schema migrations introduced (`migrate.sh generate → review → apply` only)
- [ ] No secrets, tokens, connection strings, or vault paths committed
- [ ] Structured logging / health payloads unchanged, or ops docs updated in the same PR
- [ ] If deploy surface changed (`deploy/`, `Dockerfile`, workflows): `deploy/scripts/config-validate.sh` pass attached or why-not noted

## Observability impact

<!-- Logs / metrics / traces / health endpoint changes: name the fields or say "none". -->

## Rollback

<!-- One line: how this change is undone (blue/green rollback covers code; describe config/schema steps). -->
