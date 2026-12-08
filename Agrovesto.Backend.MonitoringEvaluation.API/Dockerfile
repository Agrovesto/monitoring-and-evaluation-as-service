# syntax=docker/dockerfile:1.7
# Build context is the repository root (the service references Shared/*).
#   docker build -f Agrovesto.Backend.MonitoringEvaluation.API/Dockerfile -t moneval .

ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:8.0
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:8.0

FROM ${DOTNET_SDK_IMAGE} AS build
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
    /p:UseAppHost=false

FROM ${DOTNET_RUNTIME_IMAGE} AS final
WORKDIR /app

# Non-root runtime.
RUN adduser --disabled-password --gecos "" --uid 64198 appuser \
    && mkdir -p /app/logs \
    && chown -R appuser:appuser /app
USER appuser

ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true \
    LOG_FILE_PATH=/app/logs/moneval-.log

COPY --from=build --chown=appuser:appuser /app/publish .

EXPOSE 8080

# The image ships with the process only; probes are owned by the orchestrator:
#   liveness  GET /api/v2/m-and-e/health/live
#   readiness GET /api/v2/m-and-e/health/ready
#   startup   GET /api/v2/m-and-e/health/startup
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD ["/bin/sh", "-c", "wget -qO- http://127.0.0.1:8080/api/v2/m-and-e/health/live || exit 1"]

ENTRYPOINT ["dotnet", "Agrovesto.Backend.MonitoringEvaluation.API.dll"]
