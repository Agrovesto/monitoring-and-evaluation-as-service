#!/bin/bash
# ---------------------------------------------------------------------------
# One-shot bootstrap for the staging EC2 instance. Installs deploy.sh from the
# SSM parameter published by staging.yml and makes sure docker + nginx are in
# place. Idempotent: safe to run on every deploy.
#
# Runs ON the instance (via SSM Run Command). POSIX sh compatible.
# ---------------------------------------------------------------------------
set -eu

APP_NAME="${APP_NAME:-moneval}"
STAGING_DIR="${STAGING_DIR:-/opt/moneval}"
AWS_REGION="${AWS_REGION:?AWS_REGION is required}"
SSM_PARAM_PREFIX="${SSM_PARAM_PREFIX:-/moneval/staging}"

log() { printf '[install] %s\n' "$*"; }

# ---- runtime prerequisites -------------------------------------------------
if ! command -v docker >/dev/null 2>&1; then
  log "installing docker"
  if command -v dnf >/dev/null 2>&1; then
    dnf install -y docker
  elif command -v yum >/dev/null 2>&1; then
    yum install -y docker
  elif command -v apt-get >/dev/null 2>&1; then
    apt-get update -y && apt-get install -y docker.io
  else
    echo "no supported package manager found" >&2; exit 1
  fi
  systemctl enable --now docker
else
  systemctl is-active --quiet docker || systemctl start docker
fi

if ! command -v nginx >/dev/null 2>&1; then
  log "installing nginx"
  if command -v dnf >/dev/null 2>&1; then dnf install -y nginx
  elif command -v yum >/dev/null 2>&1; then yum install -y nginx
  else apt-get update -y && apt-get install -y nginx
  fi
  systemctl enable --now nginx
else
  systemctl is-active --quiet nginx || systemctl start nginx
fi

for tool in aws wget base64; do
  command -v "$tool" >/dev/null 2>&1 || { echo "missing required tool: $tool" >&2; exit 1; }
done

# ---- bootstrap this installer from SSM (idempotent) ------------------------
mkdir -p "$STAGING_DIR/logs/blue" "$STAGING_DIR/logs/green"
if [ -z "${INSTALLER_ALREADY_INSTALLED:-}" ]; then
  log "refreshing install.sh / deploy.sh from SSM"
  for pair in "install-script:install.sh:700" "deploy-script:deploy.sh:700"; do
    param=$(printf '%s' "$pair" | cut -d: -f1)
    dest=$(printf '%s' "$pair" | cut -d: -f2)
    mode=$(printf '%s' "$pair" | cut -d: -f3)
    if aws ssm get-parameter --region "$AWS_REGION" --name "${SSM_PARAM_PREFIX}/${param}" \
         --with-decryption --query 'Parameter.Value' --output text \
         | base64 -d > "${STAGING_DIR}/${dest}.tmp" 2>/dev/null; then
      mv "${STAGING_DIR}/${dest}.tmp" "${STAGING_DIR}/${dest}"
      chmod "$mode" "${STAGING_DIR}/${dest}"
    else
      rm -f "${STAGING_DIR}/${dest}.tmp"
      log "warning: ${SSM_PARAM_PREFIX}/${param} not available"
    fi
  done
fi

# Ensure a self-refresh entrypoint exists so `./install.sh` always resolves.
if [ ! -x "${STAGING_DIR}/install.sh" ]; then
  aws ssm get-parameter --region "$AWS_REGION" --name "${SSM_PARAM_PREFIX}/install-script" \
    --with-decryption --query 'Parameter.Value' --output text \
    | base64 -d > "${STAGING_DIR}/install.sh"
  chmod 700 "${STAGING_DIR}/install.sh"
fi
command -v "${STAGING_DIR}/deploy.sh" >/dev/null 2>&1 || chmod 700 "${STAGING_DIR}/deploy.sh" 2>/dev/null || true

# ---- container env files ---------------------------------------------------
# Secrets (JWT keys, connection string, vault role) come from SSM SecureString
# parameters, never from the image. One env file per slot so a bad deploy can be
# diffed against the previous one.
for colour in blue green; do
  env_file="${STAGING_DIR}/${colour}.env"
  if aws ssm get-parameter --region "$AWS_REGION" --name "${SSM_PARAM_PREFIX}/env" \
       --with-decryption --query 'Parameter.Value' --output text > "${env_file}.tmp" 2>/dev/null; then
    mv "${env_file}.tmp" "${env_file}"
    chmod 600 "${env_file}"
  else
    rm -f "${env_file}.tmp"
    [ -f "$env_file" ] || { log "warning: no ${SSM_PARAM_PREFIX}/env parameter and no ${env_file}"; }
  fi
done

# ---- nginx base config -----------------------------------------------------
# deploy.sh owns conf.d/moneval-upstream.conf completely; nginx.conf just needs
# to include it (the distro default already does).
nginx -t
log "ok"
