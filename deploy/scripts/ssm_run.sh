#!/bin/bash
# ---------------------------------------------------------------------------
# Run a script ON an EC2 instance through SSM Run Command and fail the CI job
# if the invocation does not return 0.
#
# All arguments go through SSM parameters, so the target instance only needs the
# managed policy AmazonSSMManagedInstanceCore — no SSH, no open inbound ports,
# no keys in GitHub.
#
# Usage:
#   ssm_run.sh <instance-id> <working-directory> <script-path> [script-args...]
#
# Environment:
#   AWS_REGION            required
#   SSM_COMMENT           optional description shown in the SSM console
#   SSM_POLL_SECONDS      poll interval (default 5)
#   SSM_TIMEOUT_SECONDS   overall budget (default 900)
# ---------------------------------------------------------------------------
set -eu

instance_id="${1:-}"; workdir="${2:-}"; script="${3:-}"
shift 3 2>/dev/null || true
[ -n "$instance_id" ] && [ -n "$workdir" ] && [ -n "$script" ] || {
  echo "usage: $0 <instance-id> <working-directory> <script-path> [args...]" >&2
  exit 1
}
: "${AWS_REGION:?AWS_REGION is required}"

poll_seconds="${SSM_POLL_SECONDS:-5}"
timeout_seconds="${SSM_TIMEOUT_SECONDS:-900}"

# SSM command ids are only unique per account+region, and parameters must be a
# JSON string array. Escape with jq if present, otherwise fall back to python.
json_args=$(
  if command -v jq >/dev/null 2>&1; then
    printf '%s\n' "$@" | jq -R . | jq -s -c .
  else
    python3 -c 'import json,sys; print(json.dumps(sys.argv[1:]))' "$@" 2>/dev/null \
      || python3 -c 'import json,sys; print(json.dumps(list(sys.argv[1:])))' "$@"
  fi
)

command_id=$(aws ssm send-command \
  --region "$AWS_REGION" \
  --instance-ids "$instance_id" \
  --document-name "AWS-RunShellScript" \
  --comment "${SSM_COMMENT:-moneval deploy $(date -u +%H:%M:%SZ)}" \
  --parameters "{\"workingDirectory\":[\"$workdir\"],\"executionTimeout\":[\"$timeout_seconds\"],\"commands\":[\"bash $script $json_args\"]}" \
  --query 'Command.CommandId' --output text)

echo "SSM command $command_id sent to $instance_id ($script $*)"

elapsed=0
while [ "$elapsed" -lt "$timeout_seconds" ]; do
  sleep "$poll_seconds"
  elapsed=$((elapsed + poll_seconds))

  status=$(aws ssm get-command-invocation \
    --region "$AWS_REGION" \
    --command-id "$command_id" \
    --instance-id "$instance_id" \
    --query 'Status' --output text 2>/dev/null || echo "Pending")

  case "$status" in
    Success)
      aws ssm get-command-invocation --region "$AWS_REGION" --command-id "$command_id" \
        --instance-id "$instance_id" --query 'StandardOutputContent' --output text
      echo "SSM command $command_id succeeded"
      exit 0
      ;;
    Cancelled|TimedOut|Failed|Cancelling|TimingOut)
      echo "SSM command $command_id finished with status $status" >&2
      aws ssm get-command-invocation --region "$AWS_REGION" --command-id "$command_id" \
        --instance-id "$instance_id" --query 'StandardErrorContent' --output text >&2 || true
      aws ssm get-command-invocation --region "$AWS_REGION" --command-id "$command_id" \
        --instance-id "$instance_id" --query 'StandardOutputContent' --output text >&2 || true
      exit 1
      ;;
    Pending|InProgress|Delayed)
      printf '.'
      ;;
    *)
      echo "unexpected SSM status '$status'" >&2
      exit 1
      ;;
  esac
done

echo "SSM command $command_id did not finish within ${timeout_seconds}s" >&2
exit 1
