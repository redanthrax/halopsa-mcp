#!/usr/bin/env bash
# Regenerates Wolverine handler code into Internal/Generated. Rerun after adding or changing handlers.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"

backup="$(mktemp -d)"
[[ -d Internal/Generated ]] && mv Internal/Generated "$backup/"
restore() { rm -rf Internal/Generated; [[ -d "$backup/Generated" ]] && mv "$backup/Generated" Internal/; }
trap restore ERR

HALOPSA_URL=https://example.invalid \
HALOPSA_CLIENT_ID=codegen \
HALOPSA_TOKEN_STORE="$(mktemp -d)/tokens.json" \
  dotnet run --project HaloPsaMcp.csproj -c Release -- codegen write

rm -rf "$backup"
