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

# Restore is layered on the project files alone so a source-only change reuses
# the NuGet cache. Every project in the graph must be present, including the
# test project, because the solution file references it.
COPY global.json ./
COPY Nomaos.MonitoringEvaluation.sln ./
COPY Shared/Agrovesto.Backend.Core/Agrovesto.Backend.Core.csproj Shared/Agrovesto.Backend.Core/
COPY Shared/Agrovesto.Backend.Infrastructure/Agrovesto.Backend.Infrastructure.csproj Shared/Agrovesto.Backend.Infrastructure/
COPY Shared/Agrovesto.Backend.API/Agrovesto.Backend.API.csproj Shared/Agrovesto.Backend.API/
COPY Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj Agrovesto.Backend.MonitoringEvaluation.API/
COPY tests/Agrovesto.Backend.MonitoringEvaluation.API.Tests/Agrovesto.Backend.MonitoringEvaluation.API.Tests.csproj tests/Agrovesto.Backend.MonitoringEvaluation.API.Tests/

RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj

COPY Shared/ Shared/
COPY Agrovesto.Backend.MonitoringEvaluation.API/ Agrovesto.Backend.MonitoringEvaluation.API/

# AssemblyVersion/FileVersion take major[.minor[.build[.revision]]] with each
# component in 0-65534. A SemVer pre-release (CS7034) or an out-of-range
# component both fail the build, so derive a validated numeric prefix and fall
# back to 0.0.0 rather than shipping a broken version.
RUN --mount=type=cache,target=/root/.nuget/packages \
    set -eu; \
    assembly_version="$(printf '%s' "$APP_VERSION" | sed -E 's/^([0-9]+(\.[0-9]+){0,3}).*/\1/')"; \
    case "$assembly_version" in *[!0-9.]*|'') assembly_version="0.0.0" ;; esac; \
    for part in $(printf '%s' "$assembly_version" | tr '.' ' '); do \
      if [ "$part" -gt 65534 ]; then assembly_version="0.0.0"; break; fi; \
    done; \
    echo "publishing with AssemblyVersion=$assembly_version InformationalVersion=${APP_VERSION}+${GIT_SHA}"; \
    dotnet publish Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj \
      --configuration Release \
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
    APP_VERSION=${APP_VERSION} \
    GIT_SHA=${GIT_SHA} \
    LOG_FILE_PATH=/app/logs/moneval-.log

LABEL org.opencontainers.image.title="monitoring-evaluation" \
      org.opencontainers.image.description="Agrovesto Nomaos monitoring & evaluation API" \
      org.opencontainers.image.version="${APP_VERSION}" \
      org.opencontainers.image.revision="${GIT_SHA}" \
      org.opencontainers.image.created="${BUILT_AT}" \
      org.opencontainers.image.vendor="Agrovesto" \
      org.opencontainers.image.source="https://github.com/Agrovesto/monitoring-and-evaluation-as-service"

COPY --from=build --chown=appuser:appuser /app/publish ./

EXPOSE 5015 5016

# Liveness only — readiness and startup are gated by the deploy pipeline, which
# must not race the process's own first probe. HEALTHCHECK_PORT wins; otherwise
# derive the port from whichever ASP.NET variable the orchestrator set.
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD port="${HEALTHCHECK_PORT:-${ASPNETCORE_HTTP_PORTS:-}}"; \
        if [ -z "$port" ] && [ -n "${ASPNETCORE_URLS:-}" ]; then \
            port="$(printf '%s' "$ASPNETCORE_URLS" | sed -n 's|.*:\([0-9][0-9]*\).*|\1|p')"; \
        fi; \
        [ -n "$port" ] || port=5015; \
        curl -fsS --max-time 4 "http://127.0.0.1:${port}/api/v2/m-and-e/health/live" >/dev/null

USER appuser

ENTRYPOINT ["dotnet", "Agrovesto.Backend.MonitoringEvaluation.API.dll"]
