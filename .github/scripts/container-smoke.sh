#!/usr/bin/env bash
set -euo pipefail

image="${1:?image required}"
port=3999
env_args=(-e HALOPSA_URL=https://example.invalid -e HALOPSA_CLIENT_ID=smoke -e HALOPSA_PUBLIC_URL="http://localhost:${port}")
fail() { echo "::error::$*"; exit 1; }

if refused=$(timeout 60 docker run --rm "${env_args[@]}" "$image" 2>&1); then
  fail "HTTP mode started with open client registration and no redirect allowlist"
fi
grep -q "Refusing to start in HTTP mode" <<<"$refused" || fail "HTTP mode exited without the DCR startup guard's message"
echo "DCR startup guard ok"

allowlist=(-e MCP_DCR_ALLOWED_REDIRECT_URIS=https://claude.ai/api/mcp/auth_callback)
if refused=$(timeout 60 docker run --rm "${env_args[@]}" "${allowlist[@]}" "$image" 2>&1); then
  fail "HTTP mode started with an unencrypted key ring"
fi
grep -q "DataProtection key ring unencrypted" <<<"$refused" || fail "HTTP mode exited without the key-ring startup guard's message"
echo "Key-ring startup guard ok"

cid=$(docker run -d -p "${port}:3000" "${env_args[@]}" "${allowlist[@]}" -e HALOPSA_DPKEY_SECRET="$(openssl rand -hex 32)" "$image")
trap 'docker logs "$cid" > container.log 2>&1 || true; docker rm -f "$cid" >/dev/null 2>&1 || true' EXIT

for _ in $(seq 1 30); do
  curl -sf "localhost:${port}/health" >/dev/null && break
  sleep 1
done

code() { curl -s -o /dev/null -w '%{http_code}' "$@"; }
[[ "$(code "localhost:${port}/health")" == 200 ]] || fail "/health did not return 200"
[[ "$(code "localhost:${port}/ready")" == 200 ]] || fail "/ready did not return 200"
[[ "$(code "localhost:${port}/.well-known/oauth-authorization-server")" == 200 ]] || fail "OAuth metadata did not return 200"
[[ "$(code -X POST "localhost:${port}/mcp" -d '{}')" == 401 ]] || fail "/mcp without a token did not return 401"
echo "HTTP mode ok"

out=$( { printf '%s\n' \
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"smoke","version":"0"}}}' \
    '{"jsonrpc":"2.0","method":"notifications/initialized"}' \
    '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'; sleep 8; } \
  | docker run -i --rm --entrypoint dotnet "${env_args[@]}" -e HALOPSA_TOKEN_STORE=/tmp/tokens.json -e HTTP_PORT=3998 -w /tmp "$image" /app/HaloPsaMcp.dll 2>/dev/null )

python3 - "$out" <<'PY' || fail "stdio mode check failed"
import json, sys
lines = [l for l in sys.argv[1].splitlines() if l.strip()]
msgs = [json.loads(l) for l in lines]  # any non-JSON stdout line fails here
tools = next(m for m in msgs if m.get("id") == 2)["result"]["tools"]
assert len(tools) > 0, "no tools listed"
print(f"stdio mode ok: {len(tools)} tools, {len(lines)} JSON-RPC lines on stdout")
PY
