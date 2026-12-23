#!/usr/bin/env bash
# Source this to export the project's .NET user secrets. Variables that are already set win.
_project="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/HaloPsaMcp.csproj"
while IFS= read -r _line; do
  _name="${_line%% = *}"
  if [[ "$_line" == *" = "* && "$_name" =~ ^[A-Z][A-Z0-9_]*$ && -z "${!_name+x}" ]]; then
    export "$_name=${_line#* = }"
  fi
done < <(
  # Desktop apps start servers with a minimal PATH.
  export PATH="$PATH:/usr/local/share/dotnet:/opt/homebrew/bin:$HOME/.dotnet"
  dotnet user-secrets list --project "$_project" 2>/dev/null || true
)
unset _project _line _name
