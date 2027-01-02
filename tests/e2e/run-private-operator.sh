#!/usr/bin/env bash
# Run only against fresh disposable local infrastructure. No external endpoints.
set -euo pipefail
umask 077
tmp="$(mktemp -d)"
container="cg-private-browser-$(openssl rand -hex 8)"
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
CG_E2E_PRIVATE=true dotnet run --project tests/e2e/DatabaseBootstrap/DatabaseBootstrap.csproj -c Release
cert_password="$(openssl rand -hex 24)"
dotnet dev-certs https -ep "$tmp/localhost.pfx" -p "$cert_password" >"$tmp/cert.log" 2>&1
# Direct TLS, never trust arbitrary forwarded headers. Test-only cert is deleted on exit.
export ASPNETCORE_Kestrel__Certificates__Default__Path="$tmp/localhost.pfx"
export ASPNETCORE_Kestrel__Certificates__Default__Password="$cert_password"
export ChronicleGate__Profile=consolidated
export ChronicleGate__Hosted__Enabled=false
export ChronicleGate__Demo__EnableAnonymousSessions=false
export ChronicleGate__Demo__EnableSyntheticCustomer=true
export ChronicleGate__Demo__EnableCustomerLineage=true
export ChronicleGate__Demo__EnableLineageRead=true
export ChronicleGate__Demo__EnableHumanSessions=true
export ChronicleGate__Demo__EnableOrderReplay=true
export ChronicleGate__Demo__EnablePolicyManagement=true
export ChronicleGate__Demo__WorkspaceId=11111111-1111-4111-8111-111111111111
export ChronicleGate__Demo__SessionActorId=22222222-2222-4222-8222-222222222222
export ChronicleGate__Demo__CustomerOwnerId="$ChronicleGate__Demo__SessionActorId"
export ChronicleGate__Demo__CustomerPolicyId=77777777-7777-4777-8777-777777777777
export ChronicleGate__Demo__CustomerResourceId=88888888-8888-4888-8888-888888888888
export ChronicleGate__Auth__JwtIssuer=cg-private-browser-test
export ChronicleGate__Auth__JwtAudience=cg-private-browser-gateway
export ChronicleGate__Auth__JwtKeyBase64="$(openssl rand -base64 32)"
export CG_E2E_BOOTSTRAP="$(openssl rand -hex 32)"
# Hash the random disposable proof via environment, not command-line arguments.
export ChronicleGate__Demo__BootstrapSha256Hex="$(node -e 'const c=require("node:crypto"); process.stdout.write(c.createHash("sha256").update(Buffer.from(process.env.CG_E2E_BOOTSTRAP,"hex")).digest("hex"))')"
export ChronicleGate__Auth__Postgres="Host=127.0.0.1;Port=55432;Database=cg_browser_test;Username=cg_browser_test;Password=$CG_E2E_PASSWORD"
export ChronicleGate__Web__DistPath="$(pwd)/apps/web/dist"
export CG_E2E_ORIGIN=https://127.0.0.1:5443
env -u CG_E2E_BOOTSTRAP dotnet apps/api-gateway/bin/Release/net10.0/ChronicleGate.Gateway.dll --urls "$CG_E2E_ORIGIN" >"$tmp/gateway.log" 2>&1 &
pid=$!
unset CG_E2E_PASSWORD POSTGRES_PASSWORD cert_password ASPNETCORE_Kestrel__Certificates__Default__Password ChronicleGate__Auth__Postgres ChronicleGate__Auth__JwtKeyBase64 ChronicleGate__Demo__BootstrapSha256Hex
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
# Compare the exact disposable domain rows before/after the actual browser
# simulation. Session rows may legitimately change; commerce/outbox must not.
domain_digest() {
  docker exec -i "$container" psql -X -U cg_browser_test -d cg_browser_test -Atq -v ON_ERROR_STOP=1 <<'SQL' | sha256sum
SELECT row_to_json(t)::text FROM chronicle_gate.demo_inventory t ORDER BY workspace_id,product_id;
SELECT row_to_json(t)::text FROM chronicle_gate.demo_orders t ORDER BY workspace_id,order_id;
SELECT row_to_json(t)::text FROM chronicle_gate.demo_payment_attempts t ORDER BY workspace_id,order_id,attempt;
SELECT row_to_json(t)::text FROM chronicle_gate.outbox t ORDER BY workspace_id,event_id;
SQL
}
# Verify full foreign policy contents, not only row counts.
foreign_policy_digest() {
  docker exec -i "$container" psql -X -U cg_browser_test -d cg_browser_test -Atq -v ON_ERROR_STOP=1 <<'SQL' | sha256sum
SELECT row_to_json(t)::text FROM chronicle_gate.policies t WHERE workspace_id='55555555-5555-4555-8555-555555555555' ORDER BY policy_id;
SELECT row_to_json(t)::text FROM chronicle_gate.policy_versions t WHERE workspace_id='55555555-5555-4555-8555-555555555555' ORDER BY policy_id,version_id;
SELECT row_to_json(t)::text FROM chronicle_gate.policy_reviews t WHERE workspace_id='55555555-5555-4555-8555-555555555555' ORDER BY policy_id,review_id;
SELECT row_to_json(t)::text FROM chronicle_gate.policy_activations t WHERE workspace_id='55555555-5555-4555-8555-555555555555' ORDER BY policy_id,generation;
SQL
}
local_policy_state() {
  docker exec -i "$container" psql -X -U cg_browser_test -d cg_browser_test -Atq -v ON_ERROR_STOP=1 <<'SQL'
SELECT p.generation::text || ':' ||
       (p.active_version_id='dddddddd-dddd-4ddd-8ddd-ddddddddddd1')::text || ':' ||
       (SELECT count(*) FROM chronicle_gate.policy_activations a WHERE a.workspace_id=p.workspace_id AND a.policy_id=p.policy_id)::text || ':' ||
       (SELECT count(*) FROM chronicle_gate.policy_versions v WHERE v.workspace_id=p.workspace_id AND v.policy_id=p.policy_id)::text || ':' ||
       (SELECT count(*) FROM chronicle_gate.policy_reviews r WHERE r.workspace_id=p.workspace_id AND r.policy_id=p.policy_id)::text || ':' ||
       (SELECT count(*) FROM chronicle_gate.policy_activations a JOIN chronicle_gate.policy_reviews r
         ON r.workspace_id=a.workspace_id AND r.policy_id=a.policy_id AND r.review_id=a.review_id
         WHERE a.workspace_id=p.workspace_id AND a.policy_id=p.policy_id AND a.generation=p.generation
           AND r.version_id=p.active_version_id AND r.reviewed_generation=p.generation-1)::text
FROM chronicle_gate.policies p
WHERE p.workspace_id='11111111-1111-4111-8111-111111111111' AND p.policy_id='77777777-7777-4777-8777-777777777777';
SQL
}
# The fixture includes a single foreign-only node. Hash the exact foreign metadata
# and audit rows; never print identifiers or values from the database.
foreign_lineage_digest() {
  docker exec -i "$container" psql -X -U cg_browser_test -d cg_browser_test -Atq -v ON_ERROR_STOP=1 <<'SQL' | sha256sum
SELECT row_to_json(t)::text FROM chronicle_gate.lineage_nodes t WHERE workspace_id='55555555-5555-4555-8555-555555555555' ORDER BY node_id;
SELECT row_to_json(t)::text FROM chronicle_gate.lineage_edges t WHERE workspace_id='55555555-5555-4555-8555-555555555555' ORDER BY edge_id;
SELECT row_to_json(t)::text FROM chronicle_gate.audit_records t WHERE workspace_id='55555555-5555-4555-8555-555555555555' ORDER BY sequence;
SELECT row_to_json(t)::text FROM chronicle_gate.audit_heads t WHERE workspace_id='55555555-5555-4555-8555-555555555555';
SQL
}
local_lineage_state() {
  docker exec -i "$container" psql -X -U cg_browser_test -d cg_browser_test -Atq -v ON_ERROR_STOP=1 <<'SQL'
WITH nodes AS (
  SELECT * FROM chronicle_gate.lineage_nodes WHERE workspace_id='11111111-1111-4111-8111-111111111111'
), edges AS (
  SELECT * FROM chronicle_gate.lineage_edges WHERE workspace_id='11111111-1111-4111-8111-111111111111'
), audited AS (
  SELECT * FROM chronicle_gate.audit_records
  WHERE workspace_id='11111111-1111-4111-8111-111111111111' AND kind=1
    AND resource_id='88888888-8888-4888-8888-888888888888'
)
SELECT concat_ws(':',
  (SELECT count(*) FROM nodes),
  (SELECT count(*) FROM edges),
  (SELECT count(*) FROM audited WHERE outcome=2 AND policy_version_id='dddddddd-dddd-4ddd-8ddd-ddddddddddd1'),
  (SELECT count(*) FROM audited a JOIN chronicle_gate.policies p
    ON p.workspace_id=a.workspace_id AND p.active_version_id=a.policy_version_id
    WHERE a.outcome=1 AND a.trace_id IS NOT NULL AND a.span_id IS NOT NULL),
  (SELECT count(*) FROM edges e JOIN audited a ON a.event_id=e.evidence_event_id
    JOIN nodes s ON s.node_id=e.source_id JOIN nodes t ON t.node_id=e.target_id
    WHERE e.confidence=1 AND a.outcome=1 AND e.relation=2 AND s.kind=4 AND t.kind=5),
  (SELECT count(*) FROM edges e JOIN audited a ON a.event_id=e.evidence_event_id
    JOIN nodes s ON s.node_id=e.source_id JOIN nodes t ON t.node_id=e.target_id
    WHERE e.confidence=1 AND a.outcome=1 AND e.relation=5 AND s.kind=5 AND t.kind=7),
  (SELECT count(DISTINCT evidence_event_id) FROM edges),
  (SELECT count(*) FROM audited));
SQL
}
before="$(domain_digest)"
foreign_before="$(foreign_policy_digest)"
foreign_lineage_before="$(foreign_lineage_digest)"
[[ "$(local_lineage_state)" == "0:0:0:0:0:0:0:0" ]] || { echo "Private lineage fixture was not empty."; exit 1; }
[[ "$(local_policy_state)" == "1:true:1:1:1:1" ]] || { echo "Private policy baseline was not seeded."; exit 1; }
node tests/e2e/private-operator.mjs
unset CG_E2E_BOOTSTRAP
after="$(domain_digest)"
[[ "$before" == "$after" ]] || { echo "Private replay altered committed domain rows."; exit 1; }
echo "Private browser simulation preserved all disposable commerce and outbox rows."
[[ "$(foreign_policy_digest)" == "$foreign_before" ]] || { echo "Private policy journey altered foreign policy rows."; exit 1; }
[[ "$(local_policy_state)" == "2:false:2:3:3:1" ]] || { echo "Private policy journey did not commit exactly one reviewed activation."; exit 1; }
echo "Private policy browser journey preserved foreign policy rows and committed exactly one local reviewed activation."
[[ "$(foreign_lineage_digest)" == "$foreign_lineage_before" ]] || { echo "Private lineage journey altered foreign metadata."; exit 1; }
[[ "$(local_lineage_state)" == "5:4:1:1:2:2:1:2" ]] || { echo "Projection lineage did not match the two audited customer decisions and observed edges."; exit 1; }
echo "Private browser lineage journey preserved foreign metadata and committed exact observed projection evidence."
