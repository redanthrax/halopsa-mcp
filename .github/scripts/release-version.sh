#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
changelog="$root/CHANGELOG.md"
chart="$root/helm/halopsa-mcp/Chart.yaml"

changelog_version() {
  grep -m1 -E '^## \[[0-9]+\.[0-9]+\.[0-9]+\]' "$changelog" | sed -E 's/^## \[([^]]+)\].*/\1/'
}

chart_field() {
  grep -m1 -E "^$1:" "$chart" | sed -E "s/^$1:[[:space:]]*\"?([^\"]+)\"?[[:space:]]*$/\1/"
}

case "${1:-}" in
  check)
    cl="$(changelog_version)"
    cv="$(chart_field version)"
    av="$(chart_field appVersion)"
    echo "CHANGELOG=$cl Chart.version=$cv Chart.appVersion=$av${2:+ tag=$2}"
    fail=0
    [[ "$cv" == "$cl" ]] || { echo "::error file=helm/halopsa-mcp/Chart.yaml::version $cv does not match CHANGELOG $cl"; fail=1; }
    [[ "$av" == "$cl" ]] || { echo "::error file=helm/halopsa-mcp/Chart.yaml::appVersion $av does not match CHANGELOG $cl"; fail=1; }
    if [[ -n "${2:-}" && "${2#v}" != "$cl" ]]; then
      echo "::error::tag $2 does not match CHANGELOG $cl"; fail=1
    fi
    exit "$fail"
    ;;
  notes)
    ver="${2:?version required}"
    out="$(awk -v v="$ver" '
      $0 ~ "^## \\[" v "\\]" { on = 1; next }
      on && /^## \[/ { exit }
      on { print }
    ' "$changelog" | sed -e '/./,$!d' | sed -e ':a' -e '/^\n*$/{$d;N;ba' -e '}')"
    [[ -n "$out" ]] || { echo "::error::no CHANGELOG section for $ver" >&2; exit 1; }
    printf '%s\n' "$out"
    ;;
  *)
    echo "usage: $0 check [tag] | notes <version>" >&2
    exit 2
    ;;
esac
