#!/bin/bash
# ---------------------------------------------------------------------------
# Blue/green deployment of a single-service ECS/Fargate application using two
# target groups on the shared ALB.
#
#   slot A ("blue")  -> target group ${ECS_TG_BLUE}  (port 5015)
#   slot B ("green") -> target group ${ECS_TG_GREEN} (port 5016)
#
# The green target group is the *staging* target group: we register the new
# task set there, wait for the ALB to report healthy, then move the ALB
# listener rules to it. Rolls back by shifting the rules back and deleting the
# new task set.
#
# Usage:
#   ecs_deploy.sh release <image> [slot]
#   ecs_deploy.sh rollback [slot]
#   ecs_deploy.sh status
#
# Environment (all required unless noted):
#   AWS_REGION, ECS_CLUSTER, ECS_SERVICE, ECS_TASK_FAMILY
#   ECS_CONTAINER_NAME            container name inside the task definition
#   ECS_LISTENER_ARN              ALB listener the service is attached to
#   ECS_TG_BLUE, ECS_TG_GREEN     target group ARNs
#   ECS_EXECUTION_ROLE_ARN        task execution role
#   ECS_TASK_ROLE_ARN             task role (optional)
#   ECS_CPU, ECS_MEMORY           optional, default 512 / 1024
#   ECS_DESIRED_COUNT             optional, default 2
#   ECS_SUBNETS, ECS_SECURITY_GROUPS   comma separated ids
#   APP_PORT                      container port (5015 or 5016 for the slot)
#   ECS_HEALTH_CHECK_PATH         default /api/v2/m-and-e/health/ready
# ---------------------------------------------------------------------------
set -eu

log()  { printf '[%s] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"; }
fail() { log "ERROR: $*" >&2; exit 1; }

require() {
  for name in "$@"; do
    eval "value=\${$name:-}"
    [ -n "$value" ] || fail "$name must be set"
  done
}

tg_for() {
  case "$1" in
    blue)  echo "$ECS_TG_BLUE" ;;
    green) echo "$ECS_TG_GREEN" ;;
    *) fail "unknown slot '$1'" ;;
  esac
}

port_for() {
  case "$1" in
    blue)  echo "${PORT_BLUE:-5015}" ;;
    green) echo "${PORT_GREEN:-5016}" ;;
    *) fail "unknown slot '$1'" ;;
  esac
}

active_slot() {
  # The active slot is whichever target group the listener's default action
  # currently forwards to.
  current=$(aws elbv2 describe-rules --region "$AWS_REGION" --listener-arn "$ECS_LISTENER_ARN" \
    --query 'Rules[?IsDefault==`true`].Actions[0].ForwardConfig.TargetGroups[0].TargetGroupArn | [0]' \
    --output text)
  if [ -z "$current" ] || [ "$current" = "None" ]; then
    current=$(aws elbv2 describe-rules --region "$AWS_REGION" --listener-arn "$ECS_LISTENER_ARN" \
      --query 'Rules[?IsDefault==`true`].Actions[0].TargetGroupArn | [0]' --output text)
  fi
  if [ "$current" = "$ECS_TG_BLUE" ]; then echo blue; else echo green; fi
}

shift_traffic() {
  slot="$1"
  tg=$(tg_for "$slot")
  log "shifting ALB listener default action to $slot ($tg)"
  aws elbv2 modify-listener --region "$AWS_REGION" --listener-arn "$ECS_LISTENER_ARN" \
    --default-actions "Type=forward,TargetGroupArn=$tg" >/dev/null
}

rollback_release() {
  load_release
  if [ "$IN_FLIGHT_TASK_SET" != "none" ]; then
    # The new task set never became healthy: traffic has not moved yet. Throw the
    # failed task set away and leave the serving slot exactly as it was.
    log "discarding failed task set $IN_FLIGHT_TASK_SET; traffic never moved off $ACTIVE_SLOT"
    delete_task_set "$IN_FLIGHT_TASK_SET"
    IN_FLIGHT_TASK_SET="none"
    save_release
    log "rollback complete: $ACTIVE_SLOT unchanged"
    return 0
  fi

  # No in-flight release: this is a rollback of an already-live deployment.
  if [ "$PREVIOUS_SLOT" = "none" ] || [ "$PREVIOUS_TASK_SET" = "none" ]; then
    fail "no previous slot recorded; refusing to guess (move the ALB listener manually)"
  fi
  log "rolling back $ACTIVE_SLOT -> $PREVIOUS_SLOT (task set $PREVIOUS_TASK_SET)"
  shift_traffic "$PREVIOUS_SLOT"

  bad_task_set="$ACTIVE_TASK_SET"
  bad_slot="$ACTIVE_SLOT"
  ACTIVE_SLOT="$PREVIOUS_SLOT"
  ACTIVE_TASK_SET="$PREVIOUS_TASK_SET"
  PREVIOUS_SLOT="$bad_slot"
  PREVIOUS_TASK_SET="none"   # the bad task set is being retired, not kept as a fallback
  IN_FLIGHT_TASK_SET="none"
  save_release
  delete_task_set "$bad_task_set"
  log "rollback complete: traffic on $ACTIVE_SLOT"
}

# Release state lives in SSM Parameter Store so a rollback works from another
# workflow run (and from a human at 3am).
#
#   active_slot        slot currently receiving traffic
#   active_task_set    task set serving that slot        (the rollback target later)
#   previous_slot      slot to fall back to
#   previous_task_set  task set on that slot (left running, so rollback is instant)
#   in_flight_task_set non-"none" only between create-task-set and cutover/rollback
#
# Two task sets stay alive at steady state (active + previous) so that rollback is
# a listener flip instead of a rebuild; the task set from two releases ago is
# deleted at cutover to keep the count bounded.
load_release() {
  param="/${ECS_SERVICE}/moneval/release"
  json=$(aws ssm get-parameter --region "$AWS_REGION" --name "$param" --query 'Parameter.Value' \
    --output text 2>/dev/null || echo '{}')
  field() {
    printf '%s' "$json" | python3 -c "import json,sys; print(json.load(sys.stdin).get('$1') or 'none')" 2>/dev/null || echo none
  }
  ACTIVE_SLOT=$(field active_slot)
  ACTIVE_TASK_SET=$(field active_task_set)
  PREVIOUS_SLOT=$(field previous_slot)
  PREVIOUS_TASK_SET=$(field previous_task_set)
  IN_FLIGHT_TASK_SET=$(field in_flight_task_set)
}

save_release() {
  param="/${ECS_SERVICE}/moneval/release"
  body=$(ACTIVE_SLOT="$ACTIVE_SLOT" ACTIVE_TASK_SET="$ACTIVE_TASK_SET" \
         PREVIOUS_SLOT="$PREVIOUS_SLOT" PREVIOUS_TASK_SET="$PREVIOUS_TASK_SET" \
         IN_FLIGHT_TASK_SET="$IN_FLIGHT_TASK_SET" python3 -c '
import json, os, datetime
print(json.dumps({
    "active_slot": os.environ["ACTIVE_SLOT"],
    "active_task_set": os.environ["ACTIVE_TASK_SET"],
    "previous_slot": os.environ["PREVIOUS_SLOT"],
    "previous_task_set": os.environ["PREVIOUS_TASK_SET"],
    "in_flight_task_set": os.environ["IN_FLIGHT_TASK_SET"],
    "updated_at": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
}))')
  aws ssm put-parameter --region "$AWS_REGION" --name "$param" --type String \
    --value "$body" --overwrite >/dev/null
}

delete_task_set() {
  [ "${1:-none}" != "none" ] || return 0
  aws ecs delete-task-set --region "$AWS_REGION" --cluster "$ECS_CLUSTER" \
    --service "$ECS_SERVICE" --task-set "$1" --force >/dev/null 2>&1 || true
}

cmd_release() {
  image="${1:-}"; [ -n "$image" ] || fail "usage: ecs_deploy.sh release <image> [slot]"
  slot="${2:-$TARGET_SLOT}"
  [ -n "${slot:-}" ] || slot="green"

  require AWS_REGION ECS_CLUSTER ECS_SERVICE ECS_TASK_FAMILY ECS_CONTAINER_NAME \
          ECS_LISTENER_ARN ECS_TG_BLUE ECS_TG_GREEN ECS_EXECUTION_ROLE_ARN \
          ECS_SUBNETS ECS_SECURITY_GROUPS
  [ -n "${ECS_TASK_ROLE_ARN:-}" ] || log "warning: ECS_TASK_ROLE_ARN not set; task definition will omit taskRoleArn"

  port=$(port_for "$slot")
  load_release
  active=$(active_slot)          # ask the ALB, it is the source of truth
  log "current active slot: $active; deploying $image to $slot (:$port)"

  # ---- 1. register a new task definition revision --------------------------
  td_json=$(aws ecs describe-task-definition --region "$AWS_REGION" \
    --task-definition "$ECS_TASK_FAMILY" --query 'taskDefinition' --output json)

  new_td=$(IMAGE="$image" PORT="$port" TD="$td_json" python3 - <<'PY'
import json, os

td = json.loads(os.environ["TD"])
container_name = os.environ["ECS_CONTAINER_NAME"]
image = os.environ["IMAGE"]
port = int(os.environ["PORT"])
execution_role = os.environ["ECS_EXECUTION_ROLE_ARN"]
task_role = os.environ.get("ECS_TASK_ROLE_ARN", "")

for c in td["containerDefinitions"]:
    if c["name"] == container_name:
        c["image"] = image
        c["portMappings"] = [{"containerPort": port, "protocol": "tcp"}]
        c.setdefault("environment", [])
        # The image resolves its listen port at runtime, so the slot port has to
        # be present in the task definition's environment.
        managed = ("APP_PORT", "APP_VERSION", "ASPNETCORE_HTTP_PORTS", "ASPNETCORE_URLS")
        c["environment"] = [e for e in c["environment"] if e["name"] not in managed]
        c["environment"].append({"name": "APP_PORT", "value": str(port)})
        c["environment"].append({"name": "ASPNETCORE_HTTP_PORTS", "value": str(port)})

new = {
    "family": td["family"],
    "taskRoleArn": task_role or None,
    "executionRoleArn": execution_role,
    "networkMode": td.get("networkMode", "awsvpc"),
    "requiresCompatibilities": td.get("requiresCompatibilities", ["FARGATE"]),
    "cpu": td.get("cpu", os.environ.get("ECS_CPU", "512")),
    "memory": td.get("memory", os.environ.get("ECS_MEMORY", "1024")),
    "containerDefinitions": td["containerDefinitions"],
    "runtimePlatform": td.get("runtimePlatform"),
}
new = {k: v for k, v in new.items() if v is not None}
print(json.dumps(new))
PY
  )

  new_td_arn=$(printf '%s' "$new_td" | aws ecs register-task-definition --region "$AWS_REGION" \
    --cli-input-json file:///dev/stdin --query 'taskDefinition.taskDefinitionArn' --output text)
  log "registered task definition $new_td_arn"

  # ---- 2. create the new task set on the green target group ---------------
  subnet_args=$(printf '%s' "$ECS_SUBNETS" | tr ',' ' ')
  sg_args=$(printf '%s' "$ECS_SECURITY_GROUPS" | tr ',' ' ')
  network_json=$(
    python3 -c 'import json,sys; subnets=sys.argv[1].split(","); sgs=sys.argv[2].split(","); print(json.dumps({"awsvpcConfiguration":{"subnets":subnets,"securityGroups":sgs,"assignPublicIp":"DISABLED"}}))' \
      "$ECS_SUBNETS" "$ECS_SECURITY_GROUPS"
  )

  new_task_set=$(aws ecs create-task-set --region "$AWS_REGION" \
    --cluster "$ECS_CLUSTER" --service "$ECS_SERVICE" \
    --task-definition "$new_td_arn" \
    --network-configuration "$network_json" \
    --launch-type FARGATE \
    --platform-version LATEST \
    --load-balancers "[{\"targetGroupArn\":\"$(tg_for "$slot")\",\"containerName\":\"$ECS_CONTAINER_NAME\",\"containerPort\":$port}]" \
    --query 'taskSet.taskSetArn' --output text)
  log "created task set $new_task_set"

  # Record the in-flight task set *before* waiting, so a timeout or a cancelled
  # job still knows which task set to throw away. Nothing else is touched: the
  # traffic topology only changes at cutover.
  IN_FLIGHT_TASK_SET="$new_task_set"
  save_release

  # ---- 3. wait for the ALB to see the tasks as healthy --------------------
  log "waiting for task set to stabilise (this is the health gate)"
  aws ecs wait task-set-stable --region "$AWS_REGION" \
    --cluster "$ECS_CLUSTER" --service "$ECS_SERVICE" --task-set "$new_task_set" || {
      log "task set did not stabilise"
      aws ecs describe-task-sets --region "$AWS_REGION" --cluster "$ECS_CLUSTER" --service "$ECS_SERVICE" \
        --task-sets "$new_task_set" --query 'taskSets[0].[status,stabilityStatus,stabilityStatusReason]' --output text >&2 || true
      log "ALB target health:"
      aws elbv2 describe-target-health --region "$AWS_REGION" \
        --target-group-arn "$(tg_for "$slot")" \
        --query 'TargetHealthDescriptions[].[Target.Id,TargetHealth.State,TargetHealth.Reason]' --output text >&2 || true
      rollback_release
      exit 1
    }

  # ---- 4. flip the listener ----------------------------------------------
  shift_traffic "$slot"

  # Promote the new task set and keep the one that was serving as the fallback.
  # Whatever was the fallback until now is two releases old: retire it.
  stale_task_set="$PREVIOUS_TASK_SET"
  PREVIOUS_SLOT="$ACTIVE_SLOT"
  PREVIOUS_TASK_SET="$ACTIVE_TASK_SET"
  ACTIVE_SLOT="$slot"
  ACTIVE_TASK_SET="$new_task_set"
  IN_FLIGHT_TASK_SET="none"
  save_release
  if [ "$stale_task_set" != "none" ] && [ "$stale_task_set" != "$ACTIVE_TASK_SET" ] \
     && [ "$stale_task_set" != "$PREVIOUS_TASK_SET" ]; then
    log "retiring task set from two releases ago: $stale_task_set"
    delete_task_set "$stale_task_set"
  fi

  log "release complete: $image serving on $slot"
}

cmd_rollback() {
  slot="${1:-}"
  load_release
  if [ -n "$slot" ]; then
    log "manual rollback requested to $slot"
    shift_traffic "$slot"
    ACTIVE_SLOT="$slot"; IN_FLIGHT_TASK_SET="none"; save_release
    return 0
  fi
  rollback_release
}

cmd_status() {
  load_release
  printf 'active_slot=%s (%s)  previous_slot=%s (%s)  in_flight=%s\n' \
    "$ACTIVE_SLOT" "$ACTIVE_TASK_SET" "$PREVIOUS_SLOT" "$PREVIOUS_TASK_SET" "$IN_FLIGHT_TASK_SET"
  aws ecs describe-services --region "$AWS_REGION" --cluster "$ECS_CLUSTER" --services "$ECS_SERVICE" \
    --query 'services[0].[serviceName,status,runningCount,desiredCount]' --output text
}

action="${1:-}"; shift || true
case "$action" in
  release)  cmd_release "$@" ;;
  rollback) cmd_rollback "$@" ;;
  status)   cmd_status ;;
  *) fail "usage: $(basename "$0") {release|rollback|status} ..." ;;
esac
