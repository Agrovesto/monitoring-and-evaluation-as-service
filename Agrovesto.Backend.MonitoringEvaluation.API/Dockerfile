# syntax=docker/dockerfile:1.7
# Build context is the repository root (the service references Shared/*).
#   docker build -f Agrovesto.Backend.MonitoringEvaluation.API/Dockerfile -t moneval .
#
# APP_PORT is a build arg because the same source ships to two blue/green slots:
#   staging slot A -> 5015, slot B -> 5016   (blue/green on EC2)
#   prod    slot A -> 5015, slot B -> 5016   (blue/green on ECS, ALB target groups)
ARG APP_PORT=5015

ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:8.0
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:8.0

FROM ${DOTNET_SDK_IMAGE} AS build
ARG APP_VERSION=0.0.0-local
WORKDIR /src

COPY global.json ./
COPY Nomaos.MonitoringEvaluation.sln ./
COPY Shared/Agrovesto.Backend.Core/Agrovesto.Backend.Core.csproj Shared/Agrovesto.Backend.Core/
COPY Shared/Agrovesto.Backend.Infrastructure/Agrovesto.Backend.Infrastructure.csproj Shared/Agrovesto.Backend.Infrastructure/
COPY Shared/Agrovesto.Backend.API/Agrovesto.Backend.API.csproj Shared/Agrovesto.Backend.API/
COPY Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj Agrovesto.Backend.MonitoringEvaluation.API/

RUN dotnet restore Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj

COPY Shared/ Shared/
COPY Agrovesto.Backend.MonitoringEvaluation.API/ Agrovesto.Backend.MonitoringEvaluation.API/

RUN dotnet publish Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj \
    --configuration Release \
    --no-restore \
    --output /app/publish \
    -p:Version=${APP_VERSION} \
    /p:UseAppHost=false

FROM ${DOTNET_RUNTIME_IMAGE} AS final
ARG APP_PORT=5015
ARG APP_VERSION=0.0.0-local
ARG GIT_SHA=unknown

WORKDIR /app

# Non-root runtime.
RUN adduser --disabled-password --gecos "" --uid 64198 appuser \
    && mkdir -p /app/logs \
    && chown -R appuser:appuser /app
USER appuser

ENV ASPNETCORE_URLS=http://0.0.0.0:${APP_PORT} \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true \
    APP_VERSION=${APP_VERSION} \
    GIT_SHA=${GIT_SHA} \
    LOG_FILE_PATH=/app/logs/moneval-.log

# OCI metadata — surfaces in ECR as image annotations.
LABEL org.opencontainers.image.title="monitoring-evaluation" \
      org.opencontainers.image.description="Agrovesto Nomaos monitoring & evaluation API" \
      org.opencontainers.image.version="${APP_VERSION}" \
      org.opencontainers.image.revision="${GIT_SHA}" \
      org.opencontainers.image.vendor="Agrovesto" \
      org.opencontainers.image.source="https://github.com/Agrovesto/monitoring-and-evaluation-as-service"

COPY --from=build --chown=appuser:appuser /app/publish .

EXPOSE ${APP_PORT}

# Liveness only — readiness/startup belong to the orchestrator or the blue/green
# verification step, which must not race the process's own first probe.
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD ["/bin/sh", "-c", "wget -qO- http://127.0.0.1:${APP_PORT}/api/v2/m-and-e/health/live || exit 1"]

ENTRYPOINT ["dotnet", "Agrovesto.Backend.MonitoringEvaluation.API.dll"]
