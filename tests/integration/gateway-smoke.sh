#!/usr/bin/env bash
set -euo pipefail
ulimit -c 0
binary=apps/api-gateway/bin/Release/net10.0/ChronicleGate.Gateway.dll
tmp="$(mktemp -d)"
pid=""
cleanup() {
  if [[ -n "$pid" ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
  rm -rf "$tmp"
}
trap cleanup EXIT

for profile in local consolidated; do
  ChronicleGate__Profile="$profile" dotnet "$binary" --urls http://127.0.0.1:5083 >"$tmp/gateway.log" 2>&1 &
  pid=$!
  ready=false
  for attempt in {1..30}; do
    if curl --fail --silent --max-time 2 http://127.0.0.1:5083/health/live >"$tmp/health.json"; then ready=true; break; fi
    if ! kill -0 "$pid" 2>/dev/null; then break; fi
    sleep 1
  done
  if [[ "$ready" != true ]]; then cat "$tmp/gateway.log"; exit 1; fi
  python3 - "$profile" "$tmp/health.json" <<'PY'
import json, sys
with open(sys.argv[2]) as f:
    assert json.load(f) == {"service": "chronicle-gate", "status": "ok", "profile": sys.argv[1]}
PY
  status="$(curl --silent --max-time 2 -o /dev/null -w '%{http_code}' http://127.0.0.1:5083/api/identities)"
  [[ "$status" == 404 ]]
  kill "$pid" 2>/dev/null || true
  wait "$pid" 2>/dev/null || true
  pid=""
  echo "Gateway liveness and unimplemented route verified: $profile"
done

set +e
ChronicleGate__Profile=unsupported timeout 15s dotnet "$binary" >"$tmp/invalid.log" 2>&1
code=$?
set -e
if [[ "$code" == 0 || "$code" == 124 ]] || ! grep -q "ChronicleGate profile must be local or consolidated" "$tmp/invalid.log"; then
  cat "$tmp/invalid.log"
  exit 1
fi
echo "Unknown profile rejected at startup"
