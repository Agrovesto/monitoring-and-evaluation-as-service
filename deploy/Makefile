# =============================================================================
# Deploy entry-points (thin wrappers over deploy/scripts). Run from repo root:
#   make -C deploy validate
# All operations against the shared state directory require ME_STATE_DIR.
# =============================================================================

SHELL := /bin/bash
SCRIPTS := scripts
COMPOSE := compose
STATE_DIR ?= $(or $(ME_STATE_DIR),/opt/agrovesto/monitoring-evaluation)

.PHONY: help bootstrap config-validate validate deploy rollback status logs \
        migrate-generate migrate-apply backup backup-verify backup-rowcount \
        prune-images compose-config up-local up-monitoring down-local test-cov

help:
	@echo "Targets (deploy/):"
	@echo "  bootstrap          Initialize \$$ME_STATE_DIR (dirs, env seed, edge)"
	@echo "  config-validate    Validate env file, template, compose wiring"
	@echo "  validate           bootstrap --check + config-validate"
	@echo "  deploy             Blue/green deploy (IMAGE_REF=<ref> [EXPECTED_COMMIT=<sha>])"
	@echo "  rollback           Restore previous image (--yes to skip prompt: YES=1)"
	@echo "  status / logs      Runtime snapshot / recent logs"
	@echo "  migrate-generate   Create idempotent EF Core SQL (artifacts/migrations/)"
	@echo "  migrate-apply      Apply reviewed SQL via sqlcmd container"
	@echo "  backup(-verify/-rowcount)  Database backup, verify, row counts"
	@echo "  prune-images       Prune untagged app images except the two live slots"
	@echo "  compose-config     Render the merged compose model"
	@echo "  up-local / up-monitoring  Local stack (with SQL Server) / + observability"
	@echo "  down-local         Tear down the local stack"
	@echo "  test-cov           Tests with coverage gate (delegates to test project)"

bootstrap:
	$(SCRIPTS)/bootstrap.sh

config-validate:
	$(SCRIPTS)/config-validate.sh

validate:
	$(SCRIPTS)/config-validate.sh
	$(SCRIPTS)/bootstrap.sh --check

deploy:
	$(SCRIPTS)/deploy.sh

rollback:
	$(SCRIPTS)/rollback.sh $(if $(YES),--yes,)

status:
	$(SCRIPTS)/status.sh

logs:
	$(SCRIPTS)/logs.sh $(LINES_ARGS)

migrate-generate:
	$(SCRIPTS)/migrate.sh generate

migrate-apply:
	$(SCRIPTS)/migrate.sh apply

backup:
	$(SCRIPTS)/backup.sh backup -y

backup-verify:
	$(SCRIPTS)/backup.sh verify

backup-rowcount:
	$(SCRIPTS)/backup.sh rowcount

prune-images:
	$(SCRIPTS)/prune-images.sh $(if $(APPLY),--apply,)

compose-config:
	ME_STATE_DIR=$(STATE_DIR) ME_API_IMAGE=$${ME_API_IMAGE:-me-api:local} \
		docker compose -f $(COMPOSE)/docker-compose.yml config

up-local:
	ME_STATE_DIR=$(STATE_DIR) ME_API_IMAGE=$${ME_API_IMAGE:-me-api:local} \
		docker compose -f $(COMPOSE)/docker-compose.yml -f $(COMPOSE)/docker-compose.local.yml up -d

up-monitoring:
	ME_STATE_DIR=$(STATE_DIR) ME_API_IMAGE=$${ME_API_IMAGE:-me-api:local} \
		docker compose -f $(COMPOSE)/docker-compose.yml -f $(COMPOSE)/docker-compose.local.yml \
		-f $(COMPOSE)/docker-compose.monitoring.yml --profile monitoring up -d

down-local:
	ME_STATE_DIR=$(STATE_DIR) ME_API_IMAGE=$${ME_API_IMAGE:-me-api:local} \
		docker compose -f $(COMPOSE)/docker-compose.yml -f $(COMPOSE)/docker-compose.local.yml \
		-f $(COMPOSE)/docker-compose.monitoring.yml --profile monitoring down

test-cov:
	../Agrovesto.Backend.MonitoringEvaluation.Test/run-tests-with-coverage.sh
