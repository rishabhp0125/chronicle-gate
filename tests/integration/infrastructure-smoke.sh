#!/usr/bin/env bash
# Run from repository root with Docker Compose v2, curl and Python 3.
# Creates disposable local containers/volumes only; no hosted resources.
set -euo pipefail
export CG_POSTGRES_PASSWORD="$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
export CG_RABBITMQ_PASSWORD="$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
export CG_REDIS_PASSWORD="$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
export CG_GATEWAY_PORT="${CG_GATEWAY_PORT:-5083}"

local_project="cg-local-smoke-$$"
consolidated_project="cg-consolidated-smoke-$$"
local_compose=(docker compose -p "$local_project" -f infrastructure/docker/compose.local.yaml)
consolidated_compose=(docker compose -p "$consolidated_project" -f infrastructure/docker/compose.consolidated.yaml)
cleanup() {
  "${local_compose[@]}" down --volumes --remove-orphans >/dev/null 2>&1 || true
  "${consolidated_compose[@]}" down --volumes --remove-orphans >/dev/null 2>&1 || true
}
trap cleanup EXIT

# Suppress rendered config: interpolated passwords must not reach CI logs.
"${local_compose[@]}" config --quiet
"${consolidated_compose[@]}" config --quiet
if env -u CG_POSTGRES_PASSWORD -u CG_RABBITMQ_PASSWORD -u CG_REDIS_PASSWORD \
  docker compose --env-file /dev/null -f infrastructure/docker/compose.local.yaml config --quiet >/dev/null 2>&1; then
  echo "Local profile unexpectedly allowed missing credentials" >&2
  exit 1
fi

check_gateway() {
  local profile="$1" response
  for _ in {1..30}; do
    if response="$(curl --silent --fail --max-time 2 "http://127.0.0.1:$CG_GATEWAY_PORT/health/live")"; then
      if printf '%s' "$response" | python3 -c 'import json,sys; assert json.load(sys.stdin) == {"service":"chronicle-gate","status":"ok","profile":sys.argv[1]}' "$profile"; then
        echo "Verified container gateway: $profile"
        return 0
      fi
      return 1
    fi
    sleep 2
  done
  echo "Gateway failed to become live: $profile" >&2
  return 1
}

assert_private_dependencies() {
  for service in postgres broker cache; do
    # Inspect only published bindings; never inspect full container config/env.
    container="$("${local_compose[@]}" ps -q "$service")"
    docker inspect --format '{{json .HostConfig.PortBindings}}' "$container" | python3 -c 'import json,sys; assert not json.load(sys.stdin)'
  done
}
"${local_compose[@]}" up -d --build --wait --wait-timeout 120
check_gateway local
assert_private_dependencies
"${local_compose[@]}" exec -T postgres sh -ec 'PGPASSWORD="$POSTGRES_PASSWORD" psql --host=127.0.0.1 --username="$POSTGRES_USER" --dbname="$POSTGRES_DB" --no-password --tuples-only --no-align --command="SELECT 1" | grep -qx 1'
"${local_compose[@]}" exec -T broker rabbitmq-diagnostics -q ping
"${local_compose[@]}" exec -T broker sh -ec 'rabbitmqctl -q authenticate_user "$RABBITMQ_DEFAULT_USER" "$RABBITMQ_DEFAULT_PASS" >/dev/null 2>&1'
"${local_compose[@]}" exec -T cache sh -ec 'REDISCLI_AUTH="$REDIS_PASSWORD" redis-cli --raw ping | grep -qx PONG'
"${local_compose[@]}" exec -T cache sh -ec 'redis-cli --raw ping | grep -q NOAUTH'
echo "Verified authenticated PostgreSQL, RabbitMQ and Redis checks; no dependency ports published"
"${local_compose[@]}" down --volumes --remove-orphans

"${consolidated_compose[@]}" up -d --build --wait --wait-timeout 60
check_gateway consolidated
