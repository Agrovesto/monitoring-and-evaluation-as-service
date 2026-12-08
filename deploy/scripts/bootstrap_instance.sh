#!/bin/bash
# ---------------------------------------------------------------------------
# Bootstrap a fresh staging instance over SSM.
#
# SSM can only run scripts that already exist on the box, so the very first run
# uses an inline AWS-RunShellScript document to pull install.sh out of SSM
# Parameter Store and execute it. Subsequent runs are a plain "run install.sh".
#
# Usage: bootstrap_instance.sh <instance-id> <remote-path> <aws-region>
# ---------------------------------------------------------------------------
set -eu

instance_id="${1:?instance id required}"
remote_path="${2:?remote path required}"
region="${3:?region required}"
param_prefix="${SSM_PARAM_PREFIX:-/moneval/staging}"

echo "bootstrapping $instance_id at $remote_path (region $region)"

# Remote bootstrap: no assumptions beyond AWS CLI + base64 being present
# (Amazon Linux ships both; SSM agent implies the CLI role is available).
remote_command=$(cat <<EOF
set -eu
mkdir -p "$remote_path"
aws ssm get-parameter --region "$region" --name "${param_prefix}/install-script" --with-decryption \\
  --query 'Parameter.Value' --output text | base64 -d > "$remote_path/install.sh"
chmod 700 "$remote_path/install.sh"
cd "$remote_path"
AWS_REGION="$region" SSM_PARAM_PREFIX="$param_prefix" INSTALLER_ALREADY_INSTALLED= ./install.sh
EOF
)

command_id=$(aws ssm send-command \
  --region "$region" \
  --instance-ids "$instance_id" \
  --document-name "AWS-RunShellScript" \
  --comment "moneval bootstrap $(date -u +%Y-%m-%dT%H:%M:%SZ)" \
  --parameters "{\"workingDirectory\":[\"$remote_path\"],\"executionTimeout\":[\"600\"],\"commands\":[\"$remote_command\"]}" \
  --query 'Command.CommandId' --output text)

echo "bootstrap command $command_id sent"

for attempt in $(seq 1 120); do
  status=$(aws ssm get-command-invocation --region "$region" --command-id "$command_id" \
    --instance-id "$instance_id" --query 'Status' --output text 2>/dev/null || echo Pending)
  case "$status" in
    Success)
      aws ssm get-command-invocation --region "$region" --command-id "$command_id" \
        --instance-id "$instance_id" --query 'StandardOutputContent' --output text
      echo "bootstrap succeeded"
      exit 0
      ;;
    Cancelled|TimedOut|Failed|Cancelling|TimingOut)
      echo "bootstrap failed with $status" >&2
      aws ssm get-command-invocation --region "$region" --command-id "$command_id" \
        --instance-id "$instance_id" --query 'StandardErrorContent' --output text >&2 || true
      exit 1
      ;;
    *) sleep 5 ;;
  esac
done

echo "bootstrap timed out" >&2
exit 1
