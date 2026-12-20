#!/usr/bin/env bash
# GitHub-runner helper: send the EC2-side staging deploy/rollback script via SSM.
set -Eeuo pipefail

: "${INSTANCE_ID:?INSTANCE_ID is required}"
: "${APP_NAME:?APP_NAME is required}"
: "${AWS_REGION:?AWS_REGION is required}"
: "${DEPLOY_MODE:?DEPLOY_MODE is required}"

case "$DEPLOY_MODE" in
  deploy|rollback) ;;
  *)
    echo "::error::DEPLOY_MODE must be deploy or rollback." >&2
    exit 2
    ;;
esac

DEPLOY_IMAGE="${DEPLOY_IMAGE:-}"
MIGRATOR_IMAGE="${MIGRATOR_IMAGE:-}"
DEPLOY_TAG="${DEPLOY_TAG:-$DEPLOY_MODE}"
COMMIT_SHA="${COMMIT_SHA:-unknown}"
ASPNETCORE_ENVIRONMENT="${ASPNETCORE_ENVIRONMENT:-Staging}"
BLUE_PORT="${BLUE_PORT:-5015}"
GREEN_PORT="${GREEN_PORT:-5016}"
SSM_COMMENT="${SSM_COMMENT:-${DEPLOY_MODE} ${APP_NAME} ${DEPLOY_TAG}}"

if [[ "$DEPLOY_MODE" == deploy && "$DEPLOY_IMAGE" != *@sha256:* ]]; then
  echo "::error::DEPLOY_IMAGE must be an immutable sha256 digest for deploy mode." >&2
  exit 2
fi

if [[ "$DEPLOY_MODE" == deploy && "$MIGRATOR_IMAGE" != *@sha256:* ]]; then
  echo "::error::MIGRATOR_IMAGE must be an immutable sha256 digest for deploy mode." >&2
  exit 2
fi

command -v aws >/dev/null 2>&1 || {
  echo "::error::AWS CLI is required." >&2
  exit 127
}

command -v jq >/dev/null 2>&1 || {
  echo "::error::jq is required." >&2
  exit 127
}

test -f .github/scripts/staging-deploy.sh || {
  echo "::error::EC2 staging deployment script is missing." >&2
  exit 1
}

test -f .github/scripts/staging-vault-preflight.py || {
  echo "::error::EC2 Vault preflight script is missing." >&2
  exit 1
}

# ============================================================
# PRE-DEPLOYMENT AWS / EC2 / SSM VALIDATION
# ============================================================

echo ""
echo "============================================================"
echo "STAGING DEPLOYMENT PREFLIGHT"
echo "============================================================"

echo "AWS Region: $AWS_REGION"
echo "Target Instance: $INSTANCE_ID"
echo "Application: $APP_NAME"
echo "Deployment Mode: $DEPLOY_MODE"

# 1. Verify AWS credentials and account identity.
echo ""
echo "========== AWS ACCOUNT IDENTITY =========="

if ! AWS_IDENTITY="$(aws sts get-caller-identity \
  --region "$AWS_REGION" \
  --output json)"; then
  echo "::error::Unable to determine AWS caller identity."
  exit 1
fi

AWS_ACCOUNT="$(jq -r '.Account' <<< "$AWS_IDENTITY")"
AWS_ARN="$(jq -r '.Arn' <<< "$AWS_IDENTITY")"

echo "AWS Account: $AWS_ACCOUNT"
echo "AWS Caller ARN: $AWS_ARN"

# Optional account guard. Set EXPECTED_AWS_ACCOUNT_ID in GitHub
# only when you want to enforce a specific target account.
if [[ -n "${EXPECTED_AWS_ACCOUNT_ID:-}" &&
      "$AWS_ACCOUNT" != "$EXPECTED_AWS_ACCOUNT_ID" ]]; then
  echo "::error::AWS account mismatch. Expected $EXPECTED_AWS_ACCOUNT_ID but credentials belong to $AWS_ACCOUNT."
  exit 1
fi

# 2. Verify that the EC2 instance exists in this account and region.
echo ""
echo "========== EC2 INSTANCE STATUS =========="

if ! EC2_INFO="$(aws ec2 describe-instances \
  --instance-ids "$INSTANCE_ID" \
  --region "$AWS_REGION" \
  --output json 2>&1)"; then
  echo "::error::Unable to describe EC2 instance $INSTANCE_ID."
  echo "$EC2_INFO"
  echo "Check the AWS account, region, instance ID and ec2:DescribeInstances permission."
  exit 1
fi

INSTANCE_STATE="$(jq -r \
  '.Reservations[0].Instances[0].State.Name // "unknown"' \
  <<< "$EC2_INFO")"

INSTANCE_PROFILE="$(jq -r \
  '.Reservations[0].Instances[0].IamInstanceProfile.Arn // "none"' \
  <<< "$EC2_INFO")"

INSTANCE_PRIVATE_IP="$(jq -r \
  '.Reservations[0].Instances[0].PrivateIpAddress // "unknown"' \
  <<< "$EC2_INFO")"

echo "Instance ID: $INSTANCE_ID"
echo "Instance State: $INSTANCE_STATE"
echo "Private IP: $INSTANCE_PRIVATE_IP"
echo "Instance Profile: $INSTANCE_PROFILE"

if [[ "$INSTANCE_STATE" != "running" ]]; then
  echo "::error::EC2 instance is not running. Current state: $INSTANCE_STATE"
  exit 1
fi

if [[ "$INSTANCE_PROFILE" == "none" ]]; then
  echo "::warning::No IAM instance profile is attached to the EC2 instance."
fi

# 3. Verify SSM registration and agent connectivity.
echo ""
echo "========== SSM MANAGED NODE STATUS =========="

if ! SSM_INFO="$(aws ssm describe-instance-information \
  --filters "Key=InstanceIds,Values=$INSTANCE_ID" \
  --region "$AWS_REGION" \
  --output json 2>&1)"; then
  echo "::error::Unable to retrieve SSM managed-node information."
  echo "$SSM_INFO"
  echo "Check ssm:DescribeInstanceInformation permission."
  exit 1
fi

SSM_COUNT="$(jq '.InstanceInformationList | length' <<< "$SSM_INFO")"

if [[ "$SSM_COUNT" -eq 0 ]]; then
  echo "::error::EC2 instance $INSTANCE_ID is not registered with SSM in $AWS_REGION."
  echo "Check the SSM Agent, instance IAM role and network connectivity."
  exit 1
fi

PING_STATUS="$(jq -r \
  '.InstanceInformationList[0].PingStatus' \
  <<< "$SSM_INFO")"

AGENT_VERSION="$(jq -r \
  '.InstanceInformationList[0].AgentVersion' \
  <<< "$SSM_INFO")"

PLATFORM="$(jq -r \
  '.InstanceInformationList[0].PlatformName // "unknown"' \
  <<< "$SSM_INFO")"

LAST_PING="$(jq -r \
  '.InstanceInformationList[0].LastPingDateTime // "unknown"' \
  <<< "$SSM_INFO")"

echo "SSM Ping Status: $PING_STATUS"
echo "SSM Agent Version: $AGENT_VERSION"
echo "Platform: $PLATFORM"
echo "Last Ping: $LAST_PING"

if [[ "$PING_STATUS" != "Online" ]]; then
  echo "::error::SSM Agent is not online. Current status: $PING_STATUS"
  exit 1
fi

echo ""
echo "========== PREFLIGHT PASSED =========="
echo "AWS identity verified."
echo "EC2 instance is running."
echo "SSM agent is registered and online."
echo "Proceeding with deployment."
echo "============================================================"

# ============================================================
# PREPARE REMOTE DEPLOYMENT COMMAND
# ============================================================

script_b64="$(tar -czf - -C .github/scripts staging-deploy.sh staging-vault-preflight.py | base64 -w0)"

remote_command="$(jq -nr \
  --arg payload "$script_b64" \
  --arg image "$DEPLOY_IMAGE" \
  --arg migrator "$MIGRATOR_IMAGE" \
  --arg app "$APP_NAME" \
  --arg mode "$DEPLOY_MODE" \
  --arg region "$AWS_REGION" \
  --arg commit "$COMMIT_SHA" \
  --arg environment "$ASPNETCORE_ENVIRONMENT" \
  --arg blue "$BLUE_PORT" \
  --arg green "$GREEN_PORT" \
  '"workdir=$(mktemp -d) && printf %s " + ($payload|@sh) + " | base64 -d | tar -xz -C \"$workdir\" && APP_NAME=" + ($app|@sh) + " DEPLOY_MODE=" + ($mode|@sh) + " DEPLOY_IMAGE=" + ($image|@sh) + " MIGRATOR_IMAGE=" + ($migrator|@sh) + " AWS_REGION=" + ($region|@sh) + " COMMIT_SHA=" + ($commit|@sh) + " ASPNETCORE_ENVIRONMENT=" + ($environment|@sh) + " BLUE_PORT=" + ($blue|@sh) + " GREEN_PORT=" + ($green|@sh) + " bash \"$workdir/staging-deploy.sh\"; status=$?; rm -rf \"$workdir\"; exit \"$status\""')"

parameters="$(jq -n --arg command "$remote_command" '{commands: [$command]}')"

# ============================================================
# SEND SSM COMMAND
# ============================================================

echo ""
echo "========== SENDING SSM DEPLOYMENT COMMAND =========="

command_id="$(aws ssm send-command \
  --region "$AWS_REGION" \
  --instance-ids "$INSTANCE_ID" \
  --document-name AWS-RunShellScript \
  --comment "$SSM_COMMENT" \
  --timeout-seconds 900 \
  --parameters "$parameters" \
  --query Command.CommandId \
  --output text)"

echo "SSM Command ID: $command_id"
echo "Waiting for deployment execution..."

# ============================================================
# POLL SSM COMMAND STATUS
# ============================================================

status="Pending"
completed=false

for attempt in $(seq 1 180); do

  if invocation_json="$(aws ssm get-command-invocation \
    --region "$AWS_REGION" \
    --command-id "$command_id" \
    --instance-id "$INSTANCE_ID" \
    --output json 2>&1)"; then

    status="$(jq -r '.Status // "Unknown"' <<< "$invocation_json")"

  else
    if grep -q "InvocationDoesNotExist" <<< "$invocation_json"; then
      status="Pending"
    else
      echo "::error::Unable to retrieve SSM command status."
      echo "$invocation_json"
      exit 1
    fi
  fi

  echo "SSM execution status: $status (check $attempt/180)"

  case "$status" in
    Pending|InProgress|Delayed|Cancelling)
      sleep 5
      ;;
    *)
      completed=true
      break
      ;;
  esac
done

if [[ "$completed" != true ]]; then
  echo "::error::Timed out waiting for SSM command completion after 15 minutes."
  status="PollingTimedOut"
fi

# ============================================================
# RETRIEVE REMOTE COMMAND OUTPUT
# ============================================================

echo ""
echo "========== SSM COMMAND OUTPUT =========="

aws ssm get-command-invocation \
  --region "$AWS_REGION" \
  --command-id "$command_id" \
  --instance-id "$INSTANCE_ID" \
  --query '[StandardOutputContent, StandardErrorContent]' \
  --output text || true

# ============================================================
# FINAL DEPLOYMENT STATUS
# ============================================================

echo ""
echo "Final SSM Status: $status"

if [[ "$status" != "Success" ]]; then
  echo "::error::SSM ${DEPLOY_MODE} command ended with status ${status}."
  exit 1
fi

echo "SSM ${DEPLOY_MODE} command completed successfully."