#!/usr/bin/env bash
# #2. Model-only check for the period before there is a .NET implementation.
set -euo pipefail
cd "$(dirname "$0")/.."
export PATH="$HOME/.elan/bin:$PATH"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
lake build
lake exe vectors "$work/first"
lake exe vectors "$work/second"
diff -rq "$work/first" "$work/second"
lake env lean AxiomAudit.lean > "$work/axioms"
python3 gate/formal_gate.py check --formal-root "$PWD" --whitelist gate/axiom-whitelist.txt \
  --audit-output "$work/axioms" --vectors-dir "$work/first"
# Export the small, public-schema-only fixture when bootstrapping a new model.
if [[ "${1:-}" == --emit-host ]]; then
  python3 - "$work/first/host-vectors.json" <<'PY'
from pathlib import Path
from hashlib import sha256
import base64, gzip, json, sys
raw = Path(sys.argv[1]).read_bytes()
assert len(raw) < 128000 and len(json.loads(raw)["vectors"]) == 429
print("model-sha256", sha256(raw).hexdigest())
print("host-vectors-gzip", base64.b64encode(gzip.compress(raw, mtime=0)).decode())
PY
fi
