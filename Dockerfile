# syntax=docker/dockerfile:1.7
#
# Nomaos Monitoring & Evaluation API — root image definition.
#
# Build context is the repository root (the service references Shared/*):
#   docker build -t moneval .
#
# This mirrors Agrovesto.Backend.MonitoringEvaluation.API/Dockerfile, which is
# the file the pipelines build (dev.yml, prod.yml, moneval-ci.yml). Keep the two
# in step: the identity and runtime contract below has to match that one, or a
# `docker build .` locally produces an image the deploy tooling will not accept.
#
# Naming pattern:
#   project : Agrovesto.Backend.MonitoringEvaluation.API
#   dll     : Agrovesto.Backend.MonitoringEvaluation.API.dll
#   image   : moneval  (ECR repository, see vars.ECR_REPOSITORY)
#   ports   : 5015 blue / 5016 green, chosen at runtime by the orchestrator

# --------------------------------------------------------------------------- #
# build
# --------------------------------------------------------------------------- #
# 8.0.423 is pinned, not "8.0": global.json sets rollForward=disable, so a
# different patch SDK fails restore with "A compatible .NET SDK was not found".
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:8.0.423-bookworm-slim
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:8.0-bookworm-slim

FROM ${DOTNET_SDK_IMAGE} AS build

ARG APP_VERSION=0.0.0-local
ARG GIT_SHA=unknown

WORKDIR /src

########################################
# COPY ENTIRE SOURCE TREE
########################################
COPY . .

########################################
# VERIFY SDK
########################################
RUN set -eux; \
    echo "=== global.json ==="; \
    cat global.json; \
    echo "=== SELECTED SDK ==="; \
    dotnet --version; \
    echo "=== INSTALLED SDKS ==="; \
    dotnet --list-sdks

########################################
# RESTORE
########################################
RUN --mount=type=cache,target=/root/.nuget/packages,sharing=locked \
    set -eux; \
    echo "=== RESTORE ==="; \
    dotnet restore \
      Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj

########################################
# PUBLISH
########################################
RUN --mount=type=cache,target=/root/.nuget/packages,sharing=locked \
    set -eux; \
    echo "=== PUBLISH ==="; \
    if dotnet publish \
      Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj \
      -c Release \
      -o /app/publish \
      --no-restore \
      --output /app/publish \
      -p:Version="$assembly_version" \
      -p:InformationalVersion="${APP_VERSION}+${GIT_SHA}" \
      -p:SourceRevisionId=${GIT_SHA} \
      /p:UseAppHost=false

# --------------------------------------------------------------------------- #
# runtime
# --------------------------------------------------------------------------- #
# No APP_UID build arg here. The previous root Dockerfile referenced $APP_UID,
# which is only defined in images that SET it, so it expanded to an empty string
# and `chown -R :/app` / `USER ` failed the build. The uid is created explicitly.
FROM ${DOTNET_RUNTIME_IMAGE} AS final

ARG APP_VERSION=0.0.0-local
ARG GIT_SHA=unknown
ARG BUILT_AT=unknown

WORKDIR /app

# Non-root runtime. The uid matches the staging EC2 host so bind-mounted log
# directories keep working without a chown dance.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --gid 64198 appuser \
    && useradd --uid 64198 --gid 64198 --create-home --shell /usr/sbin/nologin appuser \
    && mkdir -p /app/logs \
    && chown -R appuser:appuser /app

# The listen port is resolved at runtime, never baked in, so one image serves
# either blue/green slot. ASPNETCORE_HTTP_PORTS is preferred; the orchestrator
# may override it per slot.
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=5015 \
    ASPNETCORE_FORWARDEDHEADERS_ENABLED=true \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_GCConserveMemory=5 \
    DOTNET_GCHeapHardLimitPercent=75 \
    DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=6 \
    ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_FORWARDEDHEADERS_ENABLED=true

########################################
# COPY PUBLISHED APPLICATION
########################################
COPY --from=build /app/publish/ .

########################################
# LOG DIRECTORY
########################################
RUN mkdir -p /app/logs \
 && chown -R $APP_UID:$APP_UID /app/logs

########################################
# PORT AND LIVENESS PROBE
########################################
EXPOSE 8080

HEALTHCHECK --interval=30s \
  --timeout=5s \
  --start-period=60s \
  --retries=3 \
  CMD port="$${ASPNETCORE_URLS:-}"; \
      if [ -n "$$port" ]; then \
        port="$${port%%;*}"; \
        port="$${port##*:}"; \
      else \
        port="$${ASPNETCORE_HTTP_PORTS:-8080}"; \
        port="$${port%%;*}"; \
      fi; \
      port="$${port%%/*}"; \
      case "$$port" in *[!0-9]*|'') port=8080 ;; esac; \
      port="$${HEALTHCHECK_PORT:-$$port}"; \
      curl --fail --silent --max-time 4 "http://127.0.0.1:$$port/health/live" || exit 1
########################################
# NON-ROOT
########################################
USER $APP_UID

########################################
# START APPLICATION
########################################
ENTRYPOINT ["dotnet", "Agrovesto.Backend.MonitoringEvaluation.API.dll"]
