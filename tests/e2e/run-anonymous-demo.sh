#!/usr/bin/env bash
# Run only against fresh disposable local infrastructure. No external endpoints.
set -euo pipefail
umask 077
tmp="$(mktemp -d)"
container="cg-browser-$(openssl rand -hex 8)"
pid=""
cleanup() {
  if [[ -n "$pid" ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
  docker rm -f "$container" >/dev/null 2>&1 || true
  rm -rf "$tmp"
}
trap cleanup EXIT
export CG_E2E_PASSWORD="$(openssl rand -hex 24)"
export POSTGRES_PASSWORD="$CG_E2E_PASSWORD"
docker run -d --rm --name "$container" -p 127.0.0.1:55432:5432 \
  -e POSTGRES_PASSWORD -e POSTGRES_USER=cg_browser_test -e POSTGRES_DB=cg_browser_test postgres:17-alpine >/dev/null
ready=false
for attempt in {1..30}; do
  if docker exec "$container" pg_isready -h 127.0.0.1 -U cg_browser_test -d cg_browser_test >/dev/null 2>&1; then ready=true; break; fi
  sleep 1
done
[[ "$ready" == true ]] || { echo "Disposable PostgreSQL did not start."; exit 1; }
dotnet run --project tests/e2e/DatabaseBootstrap/DatabaseBootstrap.csproj -c Release
cert_password="$(openssl rand -hex 24)"
dotnet dev-certs https -ep "$tmp/localhost.pfx" -p "$cert_password" >"$tmp/cert.log" 2>&1
# Direct TLS, never trust arbitrary forwarded headers. Test-only cert is deleted on exit.
export ASPNETCORE_Kestrel__Certificates__Default__Path="$tmp/localhost.pfx"
export ASPNETCORE_Kestrel__Certificates__Default__Password="$cert_password"
export ChronicleGate__Profile=consolidated
export ChronicleGate__Demo__EnableAnonymousSessions=true
export ChronicleGate__Demo__AnonymousPostgres="Host=127.0.0.1;Port=55432;Database=cg_browser_test;Username=cg_browser_test;Password=$CG_E2E_PASSWORD"
export ChronicleGate__Web__DistPath="$(pwd)/apps/web/dist"
export CG_E2E_ORIGIN=https://127.0.0.1:5443
dotnet apps/api-gateway/bin/Release/net10.0/ChronicleGate.Gateway.dll --urls "$CG_E2E_ORIGIN" >"$tmp/gateway.log" 2>&1 &
pid=$!
unset CG_E2E_PASSWORD POSTGRES_PASSWORD cert_password ASPNETCORE_Kestrel__Certificates__Default__Password ChronicleGate__Demo__AnonymousPostgres
ready=false
for attempt in {1..30}; do
  # The isolated test uses a self-signed localhost certificate; no production TLS bypass.
  if curl --insecure --silent --fail --max-time 2 "$CG_E2E_ORIGIN/health/live" >/dev/null; then ready=true; break; fi
  if ! kill -0 "$pid" 2>/dev/null; then break; fi
  sleep 1
done
[[ "$ready" == true ]] || { echo "Disposable HTTPS gateway did not start."; exit 1; }
# Only index and built assets are served, never the repo or arbitrary fallback routes.
curl --insecure --silent --fail --max-time 3 "$CG_E2E_ORIGIN/" | grep -q '<div id="root"></div>'
status="$(curl --insecure --silent --max-time 3 -o /dev/null -w '%{http_code}' "$CG_E2E_ORIGIN/AGENTS.md")"
[[ "$status" == 404 ]]
node tests/e2e/anonymous-demo.mjs
