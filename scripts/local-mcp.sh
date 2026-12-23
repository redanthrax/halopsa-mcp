#!/usr/bin/env bash
# Runs the working tree as a stdio MCP server in Docker, for an MCP client such as Claude Code (see CONTRIBUTING).
# stdout carries MCP JSON-RPC only: everything else goes to stderr.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck source=scripts/user-secrets.sh
source "$root/scripts/user-secrets.sh"
: "${HALOPSA_URL:?set HALOPSA_URL in the environment or with dotnet user-secrets}"
: "${HALOPSA_CLIENT_ID:?set HALOPSA_CLIENT_ID in the environment or with dotnet user-secrets}"
port="${HTTP_PORT:-3000}"

docker build -q -t halopsa-mcp:local-dev "$root" >&2

# Clients may start several instances (Claude Desktop does); they share the token volume, and only the first can bind the sign-in port.
publish=()
if ! (exec 3<>"/dev/tcp/127.0.0.1/${port}") 2>/dev/null; then
  publish=(-p "127.0.0.1:${port}:${port}")
fi
cache_env=()
for name in $(compgen -e | grep '^HALOPSA_CACHE' || true); do
  cache_env+=(-e "$name")
done

exec docker run -i --rm --init \
  --name "halopsa-mcp-local-$$" \
  ${publish[@]+"${publish[@]}"} \
  -v halopsa-mcp-local-data:/app/data \
  -w /app/data \
  -e HALOPSA_URL -e HALOPSA_CLIENT_ID \
  -e HALOPSA_CLIENT_SECRET \
  -e HTTP_PORT="$port" \
  -e AUTH_BASE_URL="http://localhost:${port}" \
  -e HALOPSA_TOKEN_STORE=/app/data/tokens.json \
  -e HALOPSA_DPKEY_DIR=/app/data/dp-keys \
  -e HALOPSA_DPKEY_SECRET \
  -e HTTP_BIND_ALL=1 \
  -e HALOPSA_AUTO_OPEN_LOGIN=0 \
  -e HALOPSA_LOG_UPSTREAM_ERRORS="${HALOPSA_LOG_UPSTREAM_ERRORS:-0}" \
  -e LOG_FORMAT="${LOG_FORMAT:-text}" \
  ${cache_env[@]+"${cache_env[@]}"} \
  --entrypoint dotnet \
  halopsa-mcp:local-dev /app/HaloPsaMcp.dll
