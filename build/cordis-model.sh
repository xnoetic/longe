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
cd runtime/cordis/formal/lean
echo "Legacy pin $legacy / using $toolchain"
lean --version
lake build
python3 -B - "$report" "$toolchain" "$legacy" <<'PY'
import json, re, sys
from pathlib import Path
out, actual, pin = sys.argv[1:]
sources = list(Path("LongeFormal/Cordis").glob("*.lean"))
if len(sources) != 17:
    raise SystemExit("Missing legacy models.")
declarations = 0
for source in sources:
    artifact = Path(".lake/build/lib/lean") / source.with_suffix(".olean")
    if not artifact.is_file() or artifact.stat().st_size == 0:
        raise SystemExit(f"Missing {artifact}")
    declarations += len(re.findall(r"^theorem ", source.read_text(), flags=re.M))
result = dict(compiler=actual, upstream=pin, exact=pin == actual, modules=len(sources),
              theoremDeclarations=declarations, compiled=True)
print(result)
(Path(out) / "cordis-lean.json").write_text(json.dumps(result,indent=2)+"\n")
PY
