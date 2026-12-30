#!/usr/bin/env bash
# Disposable Docker-only hosted preview stack. Run from the repository root.
set -euo pipefail
umask 077

repo="$(pwd -P)"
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
    -e PGSSLROOTCERT=/smoke-ca.crt -e CG_HOSTED_RUNTIME_PASSWORD "$db" \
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

admin_psql >"$tmp/role.log" 2>&1 <<'SQL' || fail 'Could not create the disposable runtime role.'
\getenv runtime_password CG_HOSTED_RUNTIME_PASSWORD
CREATE ROLE cg_hosted_runtime LOGIN PASSWORD :'runtime_password';
GRANT CONNECT ON DATABASE cg_hosted TO cg_hosted_runtime;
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

# Use the same two migrations as the regular browser bootstrap, over verified TLS.
mkdir "$tmp/bootstrap"
cat > "$tmp/bootstrap/Bootstrap.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$(ChronicleGateRepo)/packages/persistence/ChronicleGate.Persistence.csproj" />
    <ProjectReference Include="$(ChronicleGateRepo)/services/demo-sessions/ChronicleGate.DemoSessions.csproj" />
  </ItemGroup>
</Project>
PROJECT
cat > "$tmp/bootstrap/Program.cs" <<'CSHARP'
using ChronicleGate.DemoSessions;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;

var connection = Environment.GetEnvironmentVariable("CG_HOSTED_BOOTSTRAP_POSTGRES")
    ?? throw new InvalidOperationException("Missing disposable database configuration.");
await using var tenant = new TenantMigrationContext(
    new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(connection).Options);
await tenant.Database.MigrateAsync();
await using var demo = new DemoSessionMigrationContext(DemoSessionMigrationContext.CreateOptions(connection));
await demo.Database.MigrateAsync();
CSHARP
db_endpoint="$(docker port "$db" 5432/tcp)"
CG_HOSTED_BOOTSTRAP_POSTGRES="Host=127.0.0.1;Port=${db_endpoint##*:};Database=cg_hosted;Username=cg_hosted_admin;Password=$POSTGRES_PASSWORD;SSL Mode=VerifyFull;Root Certificate=$tmp/ca.crt" \
  ChronicleGateRepo="$repo" dotnet run --project "$tmp/bootstrap/Bootstrap.csproj" -c Release \
  >"$tmp/bootstrap.log" 2>&1 || fail 'Disposable hosted database migrations failed.'

admin_psql >"$tmp/grants.log" 2>&1 <<'SQL' || fail 'Could not grant disposable runtime access.'
GRANT USAGE ON SCHEMA chronicle_gate TO cg_hosted_runtime;
GRANT SELECT, INSERT, DELETE ON chronicle_gate.workspaces TO cg_hosted_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON chronicle_gate.anonymous_demo_sessions TO cg_hosted_runtime;
GRANT SELECT, INSERT, DELETE ON chronicle_gate.anonymous_scenario_runs TO cg_hosted_runtime;
SQL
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

CG_E2E_ORIGIN="$origin" node tests/e2e/anonymous-demo.mjs

docker stop --time 5 "$db" >/dev/null
wait_for_status 503 "$origin/health/ready"
if grep -Eiq 'cg_hosted|postgres|password|certificate' "$tmp/response"; then
  fail 'Unavailable readiness exposed database details.'
fi
wait_for_status 200 "$direct/health/live"
docker start "$db" >/dev/null
wait_for_postgres
wait_for_status 200 "$origin/health/ready"

ChronicleGate__Demo__AnonymousPostgres="$runtime_connection;SSL Mode=Require" run_gateway --name "$invalid"
exit_code="$(timeout 20s docker wait "$invalid")" || fail 'Hosted gateway did not reject non-verifying database TLS.'
[[ "$exit_code" =~ ^[1-9][0-9]*$ ]] || fail 'Invalid hosted configuration did not fail startup.'
# Inspect locally without printing raw gateway output or secrets.
docker logs "$gateway" >"$tmp/gateway.log" 2>&1
docker logs "$invalid" >"$tmp/invalid.log" 2>&1
for log in "$tmp/gateway.log" "$tmp/invalid.log"; do
  if grep -Fq -- "$CG_HOSTED_RUNTIME_PASSWORD" "$log" ||
     grep -Fq -- "$POSTGRES_PASSWORD" "$log" ||
     grep -Eiq 'ChronicleGateAnonymous[[:space:]]+[0-9a-f-]{36}\.[0-9a-f]{64}' "$log"; then
    fail 'Hosted gateway emitted a credential in logs.'
  fi
done
printf '%s\n' 'Hosted preview smoke passed with verified database TLS, restricted database role, HTTPS edge, and recovered readiness.'
