#!/usr/bin/env bash
# Legacy Lean models reused with their code (runtime/reuse/formal/lean). They are checked only on the
# legacy pin they were proven with. Never ask elan to provision a compiler during project validation.
set -euo pipefail
cd "$(dirname "$0")/.."
source build/toolchain.sh
pin=$(cat runtime/reuse/formal/lean/lean-toolchain)
if command -v elan >/dev/null; then
  if ! grep -Fq "$pin" <<<"$(elan toolchain list)"; then
    echo "Install the legacy Lean pin $pin to check the reused models." >&2
    exit 2
  fi
  export ELAN_TOOLCHAIN="$pin"
else
  version=$(lean --version | sed -nE 's/^Lean [(]version ([0-9.]+),.*/\1/p')
  if [[ "leanprover/lean4:v$version" != "$pin" ]]; then
    echo "Unsupported local Lean version: $version (reused models need $pin)" >&2
    exit 2
  fi
fi
lean --version
python3 -B build/reuse-model.py "$report" "$pin"
