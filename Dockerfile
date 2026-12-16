# syntax=docker/dockerfile:1.7

########################################
# STAGE 1 — BUILD
#
# The SDK tag must match global.json exactly. global.json pins 8.0.423 with
# "rollForward": "disable", which means ANY other SDK present is an outright
# failure -- it is not a minimum, it is the only accepted value. This tag used
# to read 8.0.425-jammy, so the first thing the build did was die with:
#
#   Requested SDK version: 8.0.423
#   Installed SDKs: 8.0.425 [/usr/share/dotnet/sdk]
#
# .github/workflows/dev.yml (DOTNET_SDK_VERSION) and the API README already
# pin 8.0.423, so the image was the only thing out of step. Bump all four
# together, or not at all.
########################################
FROM mcr.microsoft.com/dotnet/sdk:8.0.423-jammy AS build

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
      --maxcpucount \
      /p:UseAppHost=false \
      /p:EnableSourceControlManagerQueries=false \
      /p:PublishTrimmed=false \
      /p:DebugType=None \
      /p:DebugSymbols=false \
      -v:normal \
      > /tmp/publish.log 2>&1; then \
      cat /tmp/publish.log; \
    else \
      rc=$?; \
      echo "=== PUBLISH ERRORS ==="; \
      grep -n -i -E -C 3 \
        'error CS|error NU|error MSB|error NETSDK|: error |Exception|license' \
        /tmp/publish.log || cat /tmp/publish.log; \
      exit "$rc"; \
    fi

########################################
# STAGE 2 — RUNTIME
########################################
FROM mcr.microsoft.com/dotnet/aspnet:8.0.34-jammy AS runtime

ARG COMMIT_SHA=unknown
ARG BUILD_VERSION=0.0.0
ARG BUILT_AT=unknown

ENV COMMIT_SHA=$COMMIT_SHA

LABEL org.opencontainers.image.title="moneval-api" \
      org.opencontainers.image.source="https://github.com/Agrovesto/monitoring-and-evaluation-as-a-service" \
      org.opencontainers.image.revision="$COMMIT_SHA" \
      org.opencontainers.image.version="$BUILD_VERSION" \
      org.opencontainers.image.created="$BUILT_AT"

########################################
# RUNTIME DEPENDENCIES
########################################
RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get upgrade -y --no-install-recommends \
 && apt-get install -y --no-install-recommends \
      curl \
      ca-certificates \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /app

########################################
# APPLICATION RUNTIME
#
# ECS and local containers use port 8080 by
# default. The health probe follows ASPNETCORE_URLS
# or ASPNETCORE_HTTP_PORTS for blue/green slots;
# HEALTHCHECK_PORT can explicitly override it.
########################################
ENV DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    DOTNET_PRINT_TELEMETRY_MESSAGE=true \
    DOTNET_GCConserveMemory=5 \
    DOTNET_GCHeapHardLimitPercent=75 \
    DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=6 \
    ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_FORWARDEDHEADERS_ENABLED=true

########################################
# NON-ROOT RUNTIME USER
#
# dotnet/aspnet:*-jammy already ships ENV APP_UID=1654 and creates the matching
# `app` user and group (groupadd --gid=$APP_UID app && useradd --uid=$APP_UID).
# So 1654 is not a number we invent here, and it is also the deploy contract:
# .github/scripts/staging-deploy.sh chowns the bind mounted log directory to
# 1654:1654 before starting the container,
#     chown 1654:1654 "$NOMAOS_STATE_DIR/logs/$APP_NAME/$TARGET"
# so the process must run as that uid or Serilog cannot write to /app/logs.
#
# We spell the id out numerically in USER rather than reusing $APP_UID so the
# effective user does not depend on the base image's environment surviving.
#
# Both lookups stay guarded: an unconditional `groupadd --gid 1654` fails the
# build outright, because the gid is already taken --
#     groupadd: GID '1654' already exists   (exit code 4)
# which is exactly what CI caught on the first attempt. Reuse what the base
# image provides, create only what is genuinely missing.
########################################
RUN set -eux; \
    if ! getent group 1654 >/dev/null; then groupadd --gid 1654 appuser; fi; \
    if ! getent passwd 1654 >/dev/null; then \
      useradd --uid 1654 --gid 1654 --no-create-home --shell /usr/sbin/nologin appuser; \
    fi; \
    mkdir -p /app/logs; \
    chown -R 1654:1654 /app /app/logs

########################################
# COPY PUBLISHED APPLICATION
#
# --chown because the build stage produced root-owned files and the runtime
# user is not root. The trailing slash on the source matters: a bare
# `COPY --from=build /app/publish ./` copies the *directory* into the working
# directory, leaving the entrypoint dll at /app/publish/... instead of /app.
########################################
COPY --from=build --chown=1654:1654 /app/publish/ ./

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
USER 1654:1654

########################################
# START APPLICATION
########################################
ENTRYPOINT ["dotnet", "Agrovesto.Backend.MonitoringEvaluation.API.dll"]