#!/usr/bin/env bash
# Disposable Docker-only hosted preview stack. Run from the repository root.
set -euo pipefail
umask 077

# Fail before creating any containers when required quality tools are absent.
command -v k6 >/dev/null || { echo 'k6 is required; see hosted preview CI prerequisites.' >&2; exit 1; }
command -v trivy >/dev/null || { echo 'Trivy is required; see hosted preview CI prerequisites.' >&2; exit 1; }

tmp="$(mktemp -d)"
prefix="cg-preview-$(openssl rand -hex 6)"
network="$prefix-net"
db="$prefix-db"
gateway="$prefix-gateway"
proxy="$prefix-proxy"
invalid="$prefix-invalid"
image="$prefix:smoke"
proxy_ip=192.0.2.10
gateway_port=18080
origin=https://127.0.0.1:5443

cleanup() {
  docker rm -fv "$proxy" "$gateway" "$invalid" "$db" >/dev/null 2>&1 || true
  docker network rm "$network" >/dev/null 2>&1 || true
  docker image rm "$image" >/dev/null 2>&1 || true
  rm -rf "$tmp"
}
trap cleanup EXIT

fail() {
  printf '%s\n' "$1" >&2
  exit 1
}

make_certificate() {
  local name="$1" san="$2"
  openssl req -new -newkey rsa:2048 -nodes -subj "/CN=$name" \
    -keyout "$tmp/$name.key" -out "$tmp/$name.csr" >/dev/null 2>&1
  printf 'subjectAltName=%s\nextendedKeyUsage=serverAuth\n' "$san" > "$tmp/$name.ext"
  openssl x509 -req -in "$tmp/$name.csr" -CA "$tmp/ca.crt" -CAkey "$tmp/ca.key" \
    -CAcreateserial -out "$tmp/$name.crt" -days 1 -sha256 \
    -extfile "$tmp/$name.ext" >/dev/null 2>&1
}

openssl req -x509 -newkey rsa:2048 -nodes -days 1 -sha256 -subj '/CN=ChronicleGate smoke CA' \
  -addext 'basicConstraints=critical,CA:TRUE' -addext 'keyUsage=critical,keyCertSign' \
  -keyout "$tmp/ca.key" -out "$tmp/ca.crt" >/dev/null 2>&1
make_certificate "$db" "DNS:$db,IP:127.0.0.1"
make_certificate "$proxy" "IP:127.0.0.1"
# Only the public CA certificate needs to be readable by the nonroot gateway.
chmod 644 "$tmp/ca.crt"

cat > "$tmp/pg_hba.conf" <<'HBA'
local      all all     trust
hostnossl  all all all reject
hostssl    all all all scram-sha-256
HBA
chmod 644 "$tmp/pg_hba.conf"

docker build -f infrastructure/docker/HostedGateway.Dockerfile -t "$image" .
docker network create --subnet 192.0.2.0/24 "$network" >/dev/null

export POSTGRES_PASSWORD="$(openssl rand -hex 24)"
export CG_HOSTED_RUNTIME_PASSWORD="$(openssl rand -hex 24)"
export CG_HOSTED_MIGRATOR_PASSWORD="$(openssl rand -hex 24)"
# Stage the database key with PostgreSQL ownership and private permissions before dropping root.
docker run -d --name "$db" --network "$network" -p 127.0.0.1::5432 \
  -e POSTGRES_PASSWORD -e POSTGRES_USER=cg_hosted_admin -e POSTGRES_DB=cg_hosted \
  -v "$tmp/ca.crt:/smoke-ca.crt:ro" \
  -v "$tmp/$db.crt:/smoke-postgres.crt:ro" -v "$tmp/$db.key:/smoke-postgres.key:ro" \
  -v "$tmp/pg_hba.conf:/smoke-pg_hba.conf:ro" \
  --entrypoint sh postgres:17-alpine -ec '
    cp /smoke-postgres.crt /var/lib/postgresql/smoke-server.crt
    cp /smoke-postgres.key /var/lib/postgresql/smoke-server.key
    chown postgres:postgres /var/lib/postgresql/smoke-server.crt /var/lib/postgresql/smoke-server.key
    chmod 600 /var/lib/postgresql/smoke-server.key
    exec docker-entrypoint.sh postgres -c ssl=on \
      -c ssl_cert_file=/var/lib/postgresql/smoke-server.crt \
      -c ssl_key_file=/var/lib/postgresql/smoke-server.key -c hba_file=/smoke-pg_hba.conf
  ' >/dev/null

admin_psql() {
  PGPASSWORD="$POSTGRES_PASSWORD" docker exec -i -e PGPASSWORD -e PGSSLMODE=verify-full \
    -e PGSSLROOTCERT=/smoke-ca.crt -e CG_HOSTED_RUNTIME_PASSWORD -e CG_HOSTED_MIGRATOR_PASSWORD "$db" \
    psql --no-psqlrc --host 127.0.0.1 --username cg_hosted_admin --dbname cg_hosted \
    --set ON_ERROR_STOP=1 "$@"
}

wait_for_postgres() {
  for attempt in {1..45}; do
    if admin_psql --command 'SELECT 1' >/dev/null 2>&1; then return 0; fi
    sleep 1
  done
  fail 'Disposable PostgreSQL did not accept verified TLS.'
}
wait_for_postgres
if PGPASSWORD="$POSTGRES_PASSWORD" docker exec -e PGPASSWORD -e PGSSLMODE=disable "$db" \
  psql --no-psqlrc --host 127.0.0.1 --username cg_hosted_admin --dbname cg_hosted \
  --command 'SELECT 1' >/dev/null 2>&1; then
  fail 'Disposable PostgreSQL accepted a plaintext TCP connection.'
fi

admin_psql >"$tmp/role.log" 2>&1 <<'SQL' || fail 'Could not prepare disposable migration and runtime roles.'
\getenv runtime_password CG_HOSTED_RUNTIME_PASSWORD
\getenv migrator_password CG_HOSTED_MIGRATOR_PASSWORD
CREATE ROLE cg_hosted_migrator LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD :'migrator_password';
CREATE ROLE cg_hosted_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD :'runtime_password';
GRANT CONNECT ON DATABASE cg_hosted TO cg_hosted_migrator, cg_hosted_runtime;
GRANT CREATE ON DATABASE cg_hosted TO cg_hosted_migrator;
GRANT USAGE, CREATE ON SCHEMA public TO cg_hosted_migrator;
SQL

runtime_connection="Host=$db;Database=cg_hosted;Username=cg_hosted_runtime;Password=$CG_HOSTED_RUNTIME_PASSWORD"
export ChronicleGate__Demo__AnonymousPostgres="$runtime_connection;SSL Mode=VerifyFull;Root Certificate=/run/hosted-preview-ca.crt"
run_gateway() {
  docker run -d --network "$network" --memory 512m --memory-swap 512m \
    -e "PORT=$gateway_port" -e "ChronicleGate__Hosted__TrustedProxyIp=$proxy_ip" \
    -e ChronicleGate__Demo__AnonymousPostgres -v "$tmp/ca.crt:/run/hosted-preview-ca.crt:ro" \
    "$@" "$image" >/dev/null
}
run_gateway --name "$gateway" -p "127.0.0.1::$gateway_port"
direct="http://$(docker port "$gateway" "$gateway_port/tcp")"
[[ "$(docker exec "$gateway" id -u)" != 0 ]] || fail 'Hosted gateway is running as root.'

cat > "$tmp/nginx.conf" <<NGINX
events {}
http {
    access_log off;
    server {
        listen 5443 ssl;
        ssl_certificate /etc/nginx/preview.crt;
        ssl_certificate_key /etc/nginx/preview.key;
        location / {
            proxy_pass http://$gateway:$gateway_port;
            proxy_set_header Host \$http_host;
            proxy_set_header X-Forwarded-Proto \$scheme;
        }
    }
}
NGINX
docker run -d --name "$proxy" --network "$network" --ip "$proxy_ip" \
  -p 127.0.0.1:5443:5443 -v "$tmp/nginx.conf:/etc/nginx/nginx.conf:ro" \
  -v "$tmp/$proxy.crt:/etc/nginx/preview.crt:ro" -v "$tmp/$proxy.key:/etc/nginx/preview.key:ro" \
  nginx:alpine >/dev/null

request_status() {
  curl --silent --max-time 6 --cacert "$tmp/ca.crt" --output "$tmp/response" \
    --write-out '%{http_code}' "$@"
}

wait_for_status() {
  local expected="$1" url="$2" status
  for attempt in {1..30}; do
    status="$(request_status "$url")" || true
    if [[ "$status" == "$expected" ]]; then return 0; fi
    sleep 1
  done
  fail "Expected HTTP $expected from ${url##*/}. Last status: $status."
}

wait_for_status 200 "$direct/health/live"
wait_for_status 503 "$origin/health/ready"

# Execute the real separately owned migration tool; no admin credentials enter it or the gateway.
migration_project=infrastructure/hosted-migration/HostedMigration.csproj
env -u POSTGRES_PASSWORD -u CG_HOSTED_RUNTIME_PASSWORD -u CG_HOSTED_MIGRATOR_PASSWORD \
  -u ChronicleGate__Demo__AnonymousPostgres dotnet build "$migration_project" -c Release >"$tmp/migration-build.log" 2>&1 ||
  fail 'Hosted migration tool could not build.'
migration_tool() {
  env -u POSTGRES_PASSWORD -u CG_HOSTED_RUNTIME_PASSWORD -u CG_HOSTED_MIGRATOR_PASSWORD \
    -u ChronicleGate__Demo__AnonymousPostgres dotnet run --no-build --project "$migration_project" -c Release -- "$@"
}
# The reviewable plan must be available without credentials or access to PostgreSQL.
env -u CG_HOSTED_MIGRATION_POSTGRES -u CG_HOSTED_EXPECTED_HOST \
  -u CG_HOSTED_EXPECTED_DATABASE -u CG_HOSTED_MIGRATION_APPROVED \
  -u POSTGRES_PASSWORD -u CG_HOSTED_RUNTIME_PASSWORD -u CG_HOSTED_MIGRATOR_PASSWORD \
  -u ChronicleGate__Demo__AnonymousPostgres dotnet run --no-build --project "$migration_project" -c Release -- plan \
  >"$tmp/migration-plan.sql" 2>"$tmp/migration-plan.log" ||
  fail 'Offline migration plan failed.'
for item in '__EFMigrationsHistory' '__CGDemoSessionMigrations' 'anonymous_demo_sessions' 'anonymous_scenario_runs' 'cg_hosted_runtime'; do
  grep -Fq -- "$item" "$tmp/migration-plan.sql" || fail 'Offline migration plan omitted an expected migration or grant.'
done

db_endpoint="$(docker port "$db" 5432/tcp)"
export CG_HOSTED_EXPECTED_HOST=127.0.0.1
export CG_HOSTED_EXPECTED_DATABASE=cg_hosted
migrator_connection="Host=127.0.0.1;Port=${db_endpoint##*:};Database=cg_hosted;Username=cg_hosted_migrator;Password=$CG_HOSTED_MIGRATOR_PASSWORD"
export CG_HOSTED_MIGRATION_POSTGRES="$migrator_connection;SSL Mode=VerifyFull;Root Certificate=$tmp/ca.crt"

# Reject mistakes and unsafe modes before allowing the first application.
if CG_HOSTED_MIGRATION_APPROVED=NO migration_tool apply >"$tmp/no-approval.log" 2>&1; then
  fail 'Migration tool accepted apply without explicit approval.'
fi
if CG_HOSTED_EXPECTED_HOST=wrong.invalid CG_HOSTED_MIGRATION_APPROVED=YES \
    migration_tool apply >"$tmp/wrong-host.log" 2>&1; then
  fail 'Migration tool accepted a mismatched target host.'
fi
if CG_HOSTED_EXPECTED_DATABASE=wrong_database CG_HOSTED_MIGRATION_APPROVED=YES \
    migration_tool apply >"$tmp/wrong-db.log" 2>&1; then
  fail 'Migration tool accepted a mismatched target database.'
fi
if CG_HOSTED_MIGRATION_POSTGRES="$migrator_connection;SSL Mode=Require" \
    CG_HOSTED_MIGRATION_APPROVED=YES migration_tool apply >"$tmp/wrong-tls.log" 2>&1; then
  fail 'Migration tool accepted non-verifying TLS.'
fi
if CG_HOSTED_MIGRATION_POSTGRES="$migrator_connection;SSL Mode=VerifyFull;Root Certificate=$tmp/$proxy.crt" \
    CG_HOSTED_MIGRATION_APPROVED=YES migration_tool apply >"$tmp/wrong-ca.log" 2>&1; then
  fail 'Migration tool accepted the wrong database trust anchor.'
fi
# PostgreSQL role checks must use the authenticated role, not administrator credentials.
runtime_host_connection="Host=127.0.0.1;Port=${db_endpoint##*:};Database=cg_hosted;Username=cg_hosted_runtime;Password=$CG_HOSTED_RUNTIME_PASSWORD"
if CG_HOSTED_MIGRATION_POSTGRES="$runtime_host_connection;SSL Mode=VerifyFull;Root Certificate=$tmp/ca.crt" \
    CG_HOSTED_MIGRATION_APPROVED=YES migration_tool apply >"$tmp/wrong-role.log" 2>&1; then
  fail 'Migration tool accepted the runtime role for migration.'
fi

# A failed apply must not have created any tables.
premature_tables="$(admin_psql --tuples-only --no-align --command "
  SELECT count(*) FROM pg_tables WHERE schemaname = 'chronicle_gate'
    OR (schemaname = 'public' AND tablename IN ('__EFMigrationsHistory','__CGDemoSessionMigrations'))")"
[[ "$premature_tables" == 0 ]] || fail 'A rejected apply unexpectedly created migrated tables.'

CG_HOSTED_MIGRATION_APPROVED=YES migration_tool apply >"$tmp/migration-apply.log" 2>&1 ||
  { grep -E '^Hosted migration stopped at [a-zA-Z -]+[.]' "$tmp/migration-apply.log" >&2 || true; fail 'Separate migration role could not apply schema and grants.'; }
CG_HOSTED_MIGRATION_APPROVED=YES migration_tool apply >"$tmp/migration-repeat.log" 2>&1 ||
  { grep -E '^Hosted migration stopped at [a-zA-Z -]+[.]' "$tmp/migration-repeat.log" >&2 || true; fail 'Migration repeat was not idempotent.'; }
migration_tool verify >"$tmp/migration-verify.log" 2>&1 ||
  fail 'Post-migration verification failed.'

# Deliberately create an unwanted effective privilege via PUBLIC and demand fail-closed verification.
admin_psql --command 'GRANT UPDATE ON chronicle_gate.workspaces TO PUBLIC' >"$tmp/inject-grant.log" 2>&1 ||
  fail 'Could not inject disposable PUBLIC grant.'
if migration_tool verify >"$tmp/public-verify.log" 2>&1; then
  fail 'Migration verifier accepted an excessive effective PUBLIC grant.'
fi
admin_psql --command 'REVOKE UPDATE ON chronicle_gate.workspaces FROM PUBLIC' >"$tmp/restore-grant.log" 2>&1 ||
  fail 'Could not restore disposable table grants.'
# A future-table leak must also be detected, even if no current table has excess privileges.
admin_psql --command 'ALTER DEFAULT PRIVILEGES FOR ROLE cg_hosted_migrator IN SCHEMA chronicle_gate GRANT SELECT ON TABLES TO PUBLIC' \
  >"$tmp/inject-default.log" 2>&1 || fail 'Could not inject disposable default privilege.'
if migration_tool verify >"$tmp/default-verify.log" 2>&1; then
  fail 'Migration verifier accepted an excessive default PUBLIC grant.'
fi
admin_psql --command 'ALTER DEFAULT PRIVILEGES FOR ROLE cg_hosted_migrator IN SCHEMA chronicle_gate REVOKE SELECT ON TABLES FROM PUBLIC' \
  >"$tmp/restore-default.log" 2>&1 || fail 'Could not restore disposable default privileges.'
migration_tool verify >"$tmp/migration-restored.log" 2>&1 ||
  fail 'Migration verification failed after restoring grants.'
unset CG_HOSTED_MIGRATION_POSTGRES CG_HOSTED_EXPECTED_HOST CG_HOSTED_EXPECTED_DATABASE CG_HOSTED_MIGRATION_APPROVED
runtime_psql() {
  PGPASSWORD="$CG_HOSTED_RUNTIME_PASSWORD" docker exec -i -e PGPASSWORD -e PGSSLMODE=verify-full \
    -e PGSSLROOTCERT=/smoke-ca.crt "$db" \
    psql --no-psqlrc --host 127.0.0.1 --username cg_hosted_runtime --dbname cg_hosted \
    --set ON_ERROR_STOP=1 "$@"
}
runtime_psql --command 'SELECT count(*) FROM chronicle_gate.anonymous_demo_sessions' >/dev/null
if runtime_psql --command 'CREATE TABLE chronicle_gate.forbidden_probe(id integer)' >/dev/null 2>&1; then
  fail 'Runtime role unexpectedly has schema creation rights.'
fi
if runtime_psql --command 'SELECT count(*) FROM public."__EFMigrationsHistory"' >/dev/null 2>&1 ||
   runtime_psql --command 'SELECT count(*) FROM public."__CGDemoSessionMigrations"' >/dev/null 2>&1; then
  fail 'Runtime role unexpectedly has migration history access.'
fi
# Examine existing relations, not a guessed identity-table name. This also checks
# effective grants inherited through PUBLIC or role membership.
unrelated_count="$(admin_psql --tuples-only --no-align --command "
  SELECT count(*) FROM pg_tables WHERE schemaname = 'chronicle_gate'
    AND tablename NOT IN ('workspaces','anonymous_demo_sessions','anonymous_scenario_runs')")"
[[ "$unrelated_count" =~ ^[1-9][0-9]*$ ]] || fail 'Expected unrelated migrated tables were not present.'
unrelated_grants="$(admin_psql --tuples-only --no-align --command "
  SELECT count(*) FROM pg_tables WHERE schemaname = 'chronicle_gate'
    AND tablename NOT IN ('workspaces','anonymous_demo_sessions','anonymous_scenario_runs')
    AND has_table_privilege('cg_hosted_runtime', format('%I.%I', schemaname, tablename),
      'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')")"
[[ "$unrelated_grants" == 0 ]] || fail 'Runtime role unexpectedly has access to unrelated application tables.'
wait_for_status 200 "$origin/health/ready"
wait_for_status 200 "$origin/"

status="$(request_status --request POST --header 'X-Forwarded-Proto: https' \
  "$direct/api/demo/anonymous/session")"
[[ "$status" == 403 ]] || fail "Untrusted forwarded protocol returned HTTP $status (expected 403)."

CG_E2E_ORIGIN="$origin" env -u POSTGRES_PASSWORD -u CG_HOSTED_RUNTIME_PASSWORD \
  -u CG_HOSTED_MIGRATOR_PASSWORD -u ChronicleGate__Demo__AnonymousPostgres \
  node tests/e2e/anonymous-demo.mjs

# Exercise a no-cost logical recovery in the same disposable cluster. The owner
# must separately establish a live backup/restore destination and role bootstrap.
# Stop the gateway so no retention or application writes race the checkpoint.
docker stop --time 5 "$gateway" >/dev/null
PGPASSWORD="$POSTGRES_PASSWORD" docker exec -e PGPASSWORD -e PGSSLMODE=verify-full \
  -e PGSSLROOTCERT=/smoke-ca.crt "$db" pg_dump --no-password --format=custom \
  --host 127.0.0.1 --username cg_hosted_admin --dbname cg_hosted \
  >"$tmp/recovery.dump" 2>"$tmp/recovery-dump.log" || fail 'Disposable recovery checkpoint failed.'
admin_psql --command 'CREATE DATABASE cg_hosted_recovery' >"$tmp/recovery-create.log" 2>&1 ||
  fail 'Could not prepare disposable recovery database.'
PGPASSWORD="$POSTGRES_PASSWORD" docker exec -i -e PGPASSWORD -e PGSSLMODE=verify-full \
  -e PGSSLROOTCERT=/smoke-ca.crt "$db" pg_restore --no-password --exit-on-error \
  --host 127.0.0.1 --username cg_hosted_admin --dbname cg_hosted_recovery \
  <"$tmp/recovery.dump" >"$tmp/recovery-restore.log" 2>&1 || fail 'Disposable recovery restore failed.'
CG_HOSTED_MIGRATION_POSTGRES="${migrator_connection/Database=cg_hosted;/Database=cg_hosted_recovery;};SSL Mode=VerifyFull;Root Certificate=$tmp/ca.crt" \
  CG_HOSTED_EXPECTED_HOST=127.0.0.1 CG_HOSTED_EXPECTED_DATABASE=cg_hosted_recovery \
  migration_tool verify >"$tmp/recovery-verify.log" 2>&1 || { grep -E '^Hosted migration stopped at [a-zA-Z -]+[.]' "$tmp/recovery-verify.log" >&2 || true; fail 'Restored database failed migration/privilege verification.'; }
# Compare actual saved synthetic data, not just two potentially empty counts.
# The digest remains local to this disposable test and is never printed.
snapshot_query="SELECT count(*) || ':' || md5(string_agg(row_to_json(r)::text, ',' ORDER BY row_to_json(r)::text))
  FROM chronicle_gate.anonymous_scenario_runs r"
original_rows="$(runtime_psql --tuples-only --no-align --command "$snapshot_query")"
restored_rows="$(runtime_psql --dbname cg_hosted_recovery --tuples-only --no-align --command "$snapshot_query")"
[[ "$original_rows" =~ ^[1-9][0-9]*:[0-9a-f]{32}$ && "$restored_rows" == "$original_rows" ]] ||
  fail 'Disposable restore did not preserve nonempty synthetic scenario rows.'
printf '%s\n' 'Disposable logical restore preserved nonempty synthetic scenario data and verified migration history and grants.'
docker start "$gateway" >/dev/null
# Docker may allocate a different ephemeral host port after restart.
direct="http://$(docker port "$gateway" "$gateway_port/tcp")"
wait_for_status 200 "$direct/health/live"
wait_for_status 200 "$origin/health/ready"

docker stop --time 5 "$db" >/dev/null
wait_for_status 503 "$origin/health/ready"
if grep -Eiq 'cg_hosted|postgres|password|certificate' "$tmp/response"; then
  fail 'Unavailable readiness exposed database details.'
fi
wait_for_status 200 "$direct/health/live"
docker start "$db" >/dev/null
wait_for_postgres
wait_for_status 200 "$origin/health/ready"

# Allow the existing rolling anonymous creation and global HTTP windows to expire.
# Each run has a separate full window; never raise the application's limits for load testing.
for trial in 1 2; do
  sleep 61
  printf '%s\n' "Bounded hosted benchmark trial $trial (2 VUs, 1 journey per VU, 512 MiB gateway)."
  # Do not inherit any disposable database credentials or user-supplied k6 options.
  # Go uses the ephemeral CA via SSL_CERT_FILE; no TLS bypass, external target or cloud output.
  if ! env -i PATH="$PATH" HOME="$tmp" SSL_CERT_FILE="$tmp/ca.crt" CG_E2E_ORIGIN="$origin" K6_NO_USAGE_REPORT=true \
      k6 run --quiet --no-usage-report --new-machine-readable-summary=false --insecure-skip-tls-verify=false tests/e2e/k6-hosted.js >"$tmp/k6-$trial.log" 2>&1; then
    # The script emits a fixed numeric summary; raw request output stays private.
    grep -E '^CG_BENCHMARK ' "$tmp/k6-$trial.log" || true
    fail "Bounded hosted benchmark trial $trial failed (private output withheld)."
  fi
done

ChronicleGate__Demo__AnonymousPostgres="$runtime_connection;SSL Mode=Require" run_gateway --name "$invalid"
exit_code="$(timeout 20s docker wait "$invalid")" || fail 'Hosted gateway did not reject non-verifying database TLS.'
[[ "$exit_code" =~ ^[1-9][0-9]*$ ]] || fail 'Invalid hosted configuration did not fail startup.'
# Inspect locally without printing raw gateway output or secrets.
docker logs "$gateway" >"$tmp/gateway.log" 2>&1
docker logs "$invalid" >"$tmp/invalid.log" 2>&1
# Verify migration utility output and plans did not reveal any disposable credentials either.
for log in "$tmp"/*.log "$tmp/migration-plan.sql"; do
  if grep -Fq -- "$CG_HOSTED_RUNTIME_PASSWORD" "$log" ||
     grep -Fq -- "$POSTGRES_PASSWORD" "$log" ||
     grep -Fq -- "$CG_HOSTED_MIGRATOR_PASSWORD" "$log" ||
     grep -Eiq 'ChronicleGateAnonymous[[:space:]]+[0-9a-f-]{36}\.[0-9a-f]{64}' "$log"; then
    fail 'Hosted tooling emitted a credential in captured output.'
  fi
done
# Emit only the benchmark's explicitly sanitized aggregate output, never raw requests.
for trial in 1 2; do
  python3 - "$tmp/k6-$trial.log" <<'PYBENCH' || fail 'Missing or incomplete aggregate benchmark evidence.'
import json, math, sys
lines = [line[len("CG_BENCHMARK "):] for line in open(sys.argv[1]) if line.startswith("CG_BENCHMARK ")]
assert len(lines) == 1
data = json.loads(lines[0])
def numeric(value):
    return type(value) in (int, float) and math.isfinite(value) and value >= 0
assert all(numeric(data[key]) for key in (
    "duration_s", "requests", "requests_per_s", "iterations", "checks_total",
    "checks_passed", "checks_failed", "http_errors", "http_error_rate")), "Missing numeric aggregate fields: " + ", ".join(key for key in ("duration_s", "requests", "requests_per_s", "iterations", "checks_total", "checks_passed", "checks_failed", "http_errors", "http_error_rate") if not numeric(data[key]))
assert data["duration_s"] > 0 and data["requests"] == 12 and data["iterations"] == 2
assert data["checks_total"] == data["checks_passed"] > 0 and data["checks_failed"] == data["http_errors"] == data["http_error_rate"] == 0
for key, count in (("http", None), ("policy", 1), ("order", 1), ("saved_run", 2)):
    assert all(numeric(data[key][metric]) for metric in ("avg_ms", "p95_ms", "max_ms"))
    if count is not None:
        assert data[key]["samples"] == count
print("CG_BENCHMARK " + json.dumps(data, separators=(",", ":")))
PYBENCH
done
# Scan the exact image used by the disposable suite. A failed update/scan or any
# high/critical finding (including unfixed) blocks acceptance. Cache is ephemeral.
env -i PATH="$PATH" HOME="$tmp" trivy image --cache-dir "$tmp/trivy-cache" --image-src docker --scanners vuln \
  --severity HIGH,CRITICAL --exit-code 1 --no-progress --timeout 5m "$image"
printf '%s\n' 'Trivy runtime container HIGH/CRITICAL scan passed.'
printf '%s\n' 'Hosted preview smoke passed with offline reviewed migration SQL, separate migration and runtime roles, idempotent migration, verified database TLS, HTTPS edge, disposable logical restore, and recovered readiness.'

