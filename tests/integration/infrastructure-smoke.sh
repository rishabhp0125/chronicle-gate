#!/usr/bin/env bash
# Run from repository root with Docker Compose v2, curl and Python 3.
# Creates disposable local containers/volumes only; no hosted resources.
set -euo pipefail
umask 077

# The normal local smoke remains usable without a scanner. CI requires --scan-images.
scan=false
if [[ $# -eq 1 && "$1" == --scan-images ]]; then
  scan=true
  command -v trivy >/dev/null || { echo "Trivy is required for image acceptance." >&2; exit 1; }
elif [[ $# -ne 0 ]]; then
  echo "Usage: $0 [--scan-images]" >&2; exit 2
fi
scan_dir=""
if $scan; then scan_dir="$(mktemp -d)"; fi
declare -a image_ids=() image_labels=()
export CG_POSTGRES_PASSWORD="$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
export CG_RABBITMQ_PASSWORD="$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
export CG_REDIS_PASSWORD="$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
export CG_GATEWAY_PORT="${CG_GATEWAY_PORT:-5083}"

local_project="cg-local-smoke-$$"
consolidated_project="cg-consolidated-smoke-$$"
local_compose=(docker compose -p "$local_project" -f infrastructure/docker/compose.local.yaml)
consolidated_compose=(docker compose -p "$consolidated_project" -f infrastructure/docker/compose.consolidated.yaml)
cleanup() {
  if [[ -n "$scan_dir" ]]; then rm -rf -- "$scan_dir"; fi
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
# Record the immutable ID of the actual exercised image, never full container
# config (which includes disposable credentials). The image remains local after down.
capture_image() {
  local label="$1" container="$2" id
  [[ -n "$container" ]] || { echo "Missing container: $label" >&2; return 1; }
  id="$(docker inspect --format '{{.Image}}' "$container")"
  [[ "$id" =~ ^sha256:[a-f0-9]{64}$ ]] || { echo "Invalid image ID: $label" >&2; return 1; }
  image_labels+=("$label")
  image_ids+=("$id")
}
scan_images() {
  local i failed=0
  [[ "${#image_ids[@]}" -eq 5 ]] || { echo "Incomplete image inventory" >&2; return 1; }
  # One fresh vulnerability database per run, never a persistent/uploaded cache.
  # Keep credentials and any user-supplied Trivy configuration out of the scanner.
  env -i PATH="$PATH" HOME="$scan_dir" trivy image --cache-dir "$scan_dir/cache" \
    --download-db-only --no-progress --timeout 3m
  for i in "${!image_ids[@]}"; do
    echo "Scanning exercised runtime image: ${image_labels[i]} ${image_ids[i]}"
    if ! env -i PATH="$PATH" HOME="$scan_dir" trivy image --cache-dir "$scan_dir/cache" \
      --skip-db-update --image-src docker --scanners vuln --severity HIGH,CRITICAL \
      --exit-code 1 --no-progress --timeout 3m "${image_ids[i]}"; then
      echo "Image scan failed or found HIGH/CRITICAL vulnerabilities: ${image_labels[i]}" >&2
      failed=1
    else
      echo "Image scan passed: ${image_labels[i]}"
    fi
  done
  return "$failed"
}

"${local_compose[@]}" up -d --build --wait --wait-timeout 120
check_gateway local
assert_private_dependencies
"${local_compose[@]}" exec -T postgres sh -ec 'PGPASSWORD="$POSTGRES_PASSWORD" psql --host=127.0.0.1 --username="$POSTGRES_USER" --dbname="$POSTGRES_DB" --no-password --tuples-only --no-align --command="SELECT 1" | grep -qx 1'
"${local_compose[@]}" exec -T broker rabbitmq-diagnostics -q ping
"${local_compose[@]}" exec -T broker sh -ec 'rabbitmqctl -q authenticate_user "$RABBITMQ_DEFAULT_USER" "$RABBITMQ_DEFAULT_PASS" >/dev/null 2>&1'
"${local_compose[@]}" exec -T cache sh -ec 'REDISCLI_AUTH="$REDIS_PASSWORD" redis-cli --raw ping | grep -qx PONG'
"${local_compose[@]}" exec -T cache sh -ec 'redis-cli --raw ping | grep -q NOAUTH'
# Verify effective server identity, not just an exec user's identity.
"${local_compose[@]}" exec -T postgres sh -ec '
  uid="$(id -u postgres)"; gid="$(id -g postgres)"
  test "$uid" != 0 && test "$gid" != 0
  awk -v uid="$uid" -v gid="$gid" '"'"'/^Uid:/ {u=($2==uid && $3==uid && $4==uid && $5==uid)} /^Gid:/ {g=($2==gid && $3==gid && $4==gid && $5==gid)} END {exit !(u && g)}'"'"' /proc/1/status
'
"${local_compose[@]}" exec -T cache sh -ec '
  awk '"'"'/^Uid:/ {u=($2==999 && $3==999 && $4==999 && $5==999)} /^Gid:/ {g=($2==1000 && $3==1000 && $4==1000 && $5==1000)} END {exit !(u && g)}'"'"' /proc/1/status
'
# Test actual PostgreSQL persisted data and reentry into the privilege-drop path.
pg_sql() {
  "${local_compose[@]}" exec -T postgres sh -ec 'PGPASSWORD="$POSTGRES_PASSWORD" psql --host=127.0.0.1 --username="$POSTGRES_USER" --dbname="$POSTGRES_DB" --no-password --tuples-only --no-align --set=ON_ERROR_STOP=1 --command="$1"' sh "$1"
}
pg_sql 'CREATE TABLE compose_restart_probe (id integer PRIMARY KEY); INSERT INTO compose_restart_probe VALUES (1);'
"${local_compose[@]}" restart postgres
"${local_compose[@]}" up -d --wait --wait-timeout 120 postgres
pg_sql 'SELECT id FROM compose_restart_probe' | grep -qx 1
pg_sql 'DROP TABLE compose_restart_probe'
echo "Verified non-root PostgreSQL and Redis runtime identity and PostgreSQL restart persistence"
echo "Verified authenticated PostgreSQL, RabbitMQ and Redis checks; no dependency ports published"
if $scan; then
  for service in gateway postgres broker cache; do
    capture_image "local/$service" "$("${local_compose[@]}" ps -q "$service")"
  done
fi
"${local_compose[@]}" down --volumes --remove-orphans

"${consolidated_compose[@]}" up -d --build --wait --wait-timeout 60
check_gateway consolidated

if $scan; then
  capture_image consolidated/gateway "$("${consolidated_compose[@]}" ps -q gateway)"
  scan_images
  echo "All five exercised Compose runtime image scans passed."
fi
