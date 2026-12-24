#!/usr/bin/env bash
# Run from the repository root after npm ci and a Release gateway build.
set -euo pipefail
tmp="$(mktemp -d)"
gateway_pid=""
web_pid=""
cleanup() {
  for pid in "$web_pid" "$gateway_pid"; do
    if [[ -n "$pid" ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
  done
  rm -rf "$tmp"
}
trap cleanup EXIT

ChronicleGate__Profile=local dotnet apps/api-gateway/bin/Release/net10.0/ChronicleGate.Gateway.dll --urls http://127.0.0.1:5083 >"$tmp/gateway.log" 2>&1 &
gateway_pid=$!
(cd apps/web && exec node node_modules/vite/bin/vite.js --port 5173 --strictPort) >"$tmp/web.log" 2>&1 &
web_pid=$!
ready=false
for attempt in {1..30}; do
  if curl --silent --fail --max-time 2 http://127.0.0.1:5173/health/live >"$tmp/health.json"; then ready=true; break; fi
  if ! kill -0 "$gateway_pid" 2>/dev/null || ! kill -0 "$web_pid" 2>/dev/null; then break; fi
  sleep 1
done
if [[ "$ready" != true ]]; then cat "$tmp/gateway.log" "$tmp/web.log"; exit 1; fi
python3 - "$tmp/health.json" <<'PY'
import json, sys
with open(sys.argv[1]) as f:
    assert json.load(f) == {"service": "chronicle-gate", "status": "ok", "profile": "local"}
PY
curl --silent --fail --max-time 3 http://127.0.0.1:5173/ >"$tmp/index.html"
grep -q '<div id="root"></div>' "$tmp/index.html"
echo 'Web development proxy returned actual gateway liveness and served console entry.'
