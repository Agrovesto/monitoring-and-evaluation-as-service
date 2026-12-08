# syntax=docker/dockerfile:1.7
# Build context is the repository root (the service references Shared/*).
#   docker build -f Agrovesto.Backend.MonitoringEvaluation.API/Dockerfile -t moneval .
#
# Two slots are deployed from this one image (blue/green):
#   blue  5015, green 5016 — on staging (EC2 + nginx) and prod (ECS + ALB).
#
# The listen port is resolved at RUNTIME, not baked in, so the same image can
# serve either slot. The orchestrator supplies ASPNETCORE_URLS (or APP_PORT,
# which the entrypoint expands). Baking it into ENV would make `$APP_PORT` a
# literal at runtime — .NET does not expand expressions inside ASPNETCORE_URLS.

ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:8.0.423-bookworm-slim
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:8.0-bookworm-slim

# --------------------------------------------------------------------------- #
# build
# --------------------------------------------------------------------------- #
FROM ${DOTNET_SDK_IMAGE} AS build
ARG APP_VERSION=0.0.0-local
ARG ASSEMBLY_VERSION=
ARG GIT_SHA=unknown

WORKDIR /src

# Restore is layered separately so a source-only change reuses the NuGet cache.
# Every project in the graph must be present for restore to resolve, including
# the test project, which the solution file references.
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

# AssemblyVersion/FileVersion accept major[.minor[.build[.revision]]] where each
# component must be 0-65534. A SemVer pre-release (CS7034) and an out-of-range
# component both fail, so build the value from a validated numeric prefix and
# fall back to 0.0.0 if any component is out of range.
RUN --mount=type=cache,target=/root/.nuget/packages \
    set -eu; \
    assembly_version="${ASSEMBLY_VERSION:-$(printf '%s' "$APP_VERSION" | sed -E 's/^([0-9]+(\.[0-9]+){0,3}).*/\1/')}"; \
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
FROM ${DOTNET_RUNTIME_IMAGE} AS final

ARG APP_VERSION=0.0.0-local
ARG GIT_SHA=unknown
ARG BUILT_AT=unknown

WORKDIR /app

# Non-root runtime. The uid matches the one used on the staging EC2 host so
# bind-mounted log directories keep working without a chown dance.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --gid 64198 appuser \
    && useradd --uid 64198 --gid 64198 --create-home --shell /usr/sbin/nologin appuser \
    && mkdir -p /app/logs \
    && chown -R appuser:appuser /app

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

# Default slot. Compose / ECS / docker run override this per slot:
#   -e ASPNETCORE_HTTP_PORTS=5016      (preferred — no URL parsing)
#   -e ASPNETCORE_URLS=http://0.0.0.0:5016
EXPOSE 5015 5016

# Liveness only. Readiness and startup are gated by the deploy pipeline, which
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
