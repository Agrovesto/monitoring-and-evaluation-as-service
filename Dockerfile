# syntax=docker/dockerfile:1

# =============================================================================
# Nomaos Monitoring & Evaluation API — production image
#
# Multi-stage build: pinned .NET 8 SDK (must match global.json: 8.0.423) for
# restore/build, minimal aspnet runtime for the final image. Runs as the
# built-in non-root "app" user. Source revision/version are real build-time
# values baked into OCI labels AND passed to the application (GIT_SHA /
# APP_VERSION + assembly metadata) so /status and health responses report
# the same identity the registry shows.
# =============================================================================

ARG SDK_VERSION=8.0.423
ARG SDK_OS=bookworm-slim
# Floating minor tag for the runtime; pin by digest in the ops runbook.
ARG RUNTIME_TAG=8.0-bookworm-slim

FROM mcr.microsoft.com/dotnet/sdk:${SDK_VERSION}-${SDK_OS} AS build
ARG APP_VERSION=0.0.0-dev
ARG GIT_SHA=unknown
WORKDIR /src

# Restore first for effective layer caching (project files only).
COPY global.json ./
COPY Nomaos.MonitoringEvaluation.sln ./
COPY Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj Agrovesto.Backend.MonitoringEvaluation.API/
COPY Shared/Agrovesto.Backend.API/Agrovesto.Backend.API.csproj Shared/Agrovesto.Backend.API/
COPY Shared/Agrovesto.Backend.Core/Agrovesto.Backend.Core.csproj Shared/Agrovesto.Backend.Core/
COPY Shared/Agrovesto.Backend.Infrastructure/Agrovesto.Backend.Infrastructure.csproj Shared/Agrovesto.Backend.Infrastructure/
RUN dotnet restore Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj

# Build + publish the service only (no tests, no tooling in the final image).
COPY Agrovesto.Backend.MonitoringEvaluation.API/ Agrovesto.Backend.MonitoringEvaluation.API/
COPY Shared/ Shared/
RUN dotnet publish Agrovesto.Backend.MonitoringEvaluation.API/Agrovesto.Backend.MonitoringEvaluation.API.csproj \
      --configuration Release \
      --no-restore \
      -p:Version=${APP_VERSION} \
      -p:InformationalVersion="${APP_VERSION}+${GIT_SHA}" \
      -p:SourceRevisionId=${GIT_SHA} \
      --output /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:${RUNTIME_TAG} AS runtime
ARG APP_VERSION=0.0.0-dev
ARG GIT_SHA=unknown
ARG BUILD_DATE=unknown

LABEL org.opencontainers.image.title="nomaos-monitoring-evaluation-api" \
      org.opencontainers.image.description="Monitoring & Evaluation API (Nomaos platform)" \
      org.opencontainers.image.vendor="Agrovesto" \
      org.opencontainers.image.version="${APP_VERSION}" \
      org.opencontainers.image.revision="${GIT_SHA}" \
      org.opencontainers.image.created="${BUILD_DATE}" \
      org.opencontainers.image.source="https://github.com/Agrovesto/monitoring-and-evaluation-as-service"

WORKDIR /app

# curl is required for the container healthcheck (probe tool); clean lists
# afterwards to keep the image minimal. No source or secrets are present.
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/logs \
    && chown -R app:app /app
USER app

COPY --from=build --chown=app:app /app/publish .

# Single internal listen port for either slot. Host-side slot ports
# (blue/green) are mapped by Compose; the container itself never varies.
ENV ASPNETCORE_URLS="http://0.0.0.0:8080" \
    APP_PORT=8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    APP_VERSION=${APP_VERSION} \
    GIT_SHA=${GIT_SHA} \
    Observability__ServiceVersion=${APP_VERSION}
EXPOSE 8080

# Works standalone and under Compose for either slot: always probes the
# container-internal port. Liveness (not readiness) is used here — readiness
# is enforced by the deploy pipeline. Compose may override timings only.
HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=5 \
  CMD curl -fsS "http://127.0.0.1:${APP_PORT}/health/live" || exit 1

ENTRYPOINT ["dotnet", "Agrovesto.Backend.MonitoringEvaluation.API.dll"]
