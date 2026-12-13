#!/usr/bin/env bash
# Keep the legacy pin. On the new Longe worker, also support a compatibility build on XP's
# preinstalled compiler. Never ask elan to provision a new compiler during project validation.
set -euo pipefail
cd "$(dirname "$0")/.."
source build/toolchain.sh
legacy=$(cat runtime/cordis/formal/lean/lean-toolchain)
xp=$(cat formal/lean-toolchain)
installed=$(elan toolchain list)
if grep -Fq "$legacy" <<<"$installed"; then
  toolchain=$legacy
elif grep -Fq "$xp" <<<"$installed"; then
  toolchain=$xp
else
  printf '%s\n' "Neither the legacy nor the XP compiler is preinstalled." >&2
  exit 2
fi
export ELAN_TOOLCHAIN="$toolchain"
echo "Legacy pin $legacy / using $toolchain"
lean --version
python3 -B build/check-cordis.py
python3 -B build/cordis-model.py "$report" "$toolchain" "$legacy"
