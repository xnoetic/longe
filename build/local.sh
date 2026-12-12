#!/usr/bin/env bash
# Explicit lifecycle commands for a local development profile, never for a remote service.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
case "${1:-}" in
  up|down) exec node "$root/tools/lg/cli.mjs" "$@" --write ;;
  status|doctor|reset) exec node "$root/tools/lg/cli.mjs" "$@" ;;
  *) echo 'Usage: bash build/local.sh {up [--open] [--apps]|status|doctor|down|reset [--write]}' >&2; exit 2 ;;
esac
