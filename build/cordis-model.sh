#!/usr/bin/env bash
# Keep the legacy pin and support a compatibility build on the XP
# preinstalled compiler. Never ask elan to provision a new compiler during project validation.
set -euo pipefail
cd "$(dirname "$0")/.."
source build/toolchain.sh
legacy=$(cat runtime/cordis/formal/lean/lean-toolchain)
xp=$(cat formal/lean-toolchain)
if command -v elan >/dev/null; then
  installed=$(elan toolchain list)
  if grep -Fq "$legacy" <<<"$installed"; then
    toolchain=$legacy
  elif grep -Fq "$xp" <<<"$installed"; then
    toolchain=$xp
  else
    echo "Install the Lean version in formal/lean-toolchain first." >&2
    exit 2
  fi
  export ELAN_TOOLCHAIN="$toolchain"
else
  # An official standalone distribution also provides lean and lake.
  version=$(lean --version | sed -nE 's/^Lean [(]version ([0-9.]+),.*/\1/p')
  toolchain="leanprover/lean4:v$version"
  if [[ "$toolchain" != "$legacy" && "$toolchain" != "$xp" ]]; then
    echo "Unsupported local Lean version: $version" >&2
    exit 2
  fi
fi
echo "Legacy pin $legacy / using $toolchain"
lean --version
python3 -B build/check-cordis.py
python3 -B build/cordis-model.py "$report" "$toolchain" "$legacy"
