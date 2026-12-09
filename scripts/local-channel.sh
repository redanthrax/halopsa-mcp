#!/usr/bin/env bash
# Runs the Claude Code channel (--channel) in Docker, so no local .NET SDK is needed (see README, "Claude Code channel").
# stdout carries MCP JSON-RPC only: everything else goes to stderr.
# Set HALOPSA_MCP_IMAGE to run a published image instead of building the working tree.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
if [[ -f "$root/.env" ]]; then
  set -a
  # shellcheck disable=SC1091
  source "$root/.env"
  set +a
fi
: "${HALOPSA_CHANNEL_SERVER_URL:?set HALOPSA_CHANNEL_SERVER_URL to the MCP endpoint of your HTTP deployment}"
port="${HALOPSA_CHANNEL_CALLBACK_PORT:-3335}"

image="${HALOPSA_MCP_IMAGE:-}"
if [[ -z "$image" ]]; then
  image=halopsa-mcp:local-dev
  docker build -q -t "$image" "$root" >&2
fi

# Another session's channel may hold the sign-in port; only one needs it, and they share the sign-in.
publish=()
if ! (exec 3<>"/dev/tcp/127.0.0.1/${port}") 2>/dev/null; then
  publish=(-p "127.0.0.1:${port}:${port}")
fi
channel_env=()
for name in $(compgen -e | grep '^HALOPSA_CHANNEL_' | grep -vE '^HALOPSA_CHANNEL_(DATA_DIR|CALLBACK_PORT)$' || true); do
  channel_env+=(-e "$name")
done

# The sign-in redirect comes back to 127.0.0.1:<port> on this machine; the container can't open a browser,
# so the sign-in link arrives in the Claude Code session instead.
exec docker run -i --rm --init \
  --name "halopsa-mcp-channel-$$" \
  ${publish[@]+"${publish[@]}"} \
  -v halopsa-mcp-channel-data:/app/data \
  -e HALOPSA_CHANNEL_DATA_DIR=/app/data/channel \
  -e HALOPSA_CHANNEL_CALLBACK_PORT="$port" \
  -e HTTP_BIND_ALL=1 \
  -e HALOPSA_AUTO_OPEN_LOGIN=0 \
  ${channel_env[@]+"${channel_env[@]}"} \
  --entrypoint dotnet \
  "$image" /app/HaloPsaMcp.dll --channel
