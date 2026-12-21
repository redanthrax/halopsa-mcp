#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
chart="$root/helm/halopsa-mcp/Chart.yaml"

chart_field() {
  grep -m1 -E "^$1:" "$chart" | sed -E "s/^$1:[[:space:]]*\"?([^\"]+)\"?[[:space:]]*$/\1/"
}

case "${1:-}" in
  check)
    cv="$(chart_field version)"
    av="$(chart_field appVersion)"
    echo "Chart.version=$cv Chart.appVersion=$av${2:+ tag=$2}"
    fail=0
    [[ "$av" == "$cv" ]] || { echo "::error file=helm/halopsa-mcp/Chart.yaml::appVersion $av does not match version $cv"; fail=1; }
    if [[ -n "${2:-}" && "${2#v}" != "$cv" ]]; then
      echo "::error::tag $2 does not match Chart.yaml version $cv"; fail=1
    fi
    exit "$fail"
    ;;
  *)
    echo "usage: $0 check [tag]" >&2
    exit 2
    ;;
esac
