"""Legacy Lean models reused with their code under runtime/reuse/formal/lean.

Build them on the legacy pin in a scratch tree and audit every named theorem with the XP gate, like the
Cordis models (build/cordis-model.py). The models describe the legacy code they were written against; a
pass shows they still compile and use only the standard axioms. It does not accept any M4, M7 or M8 scenario.

Usage: python3 -B build/reuse-model.py <report-dir> <toolchain>
"""
from __future__ import annotations

from collections import Counter
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

from local_run import local_context

ROOT = Path(__file__).resolve().parents[1]
REUSE = ROOT / "runtime/reuse"
SOURCE = REUSE / "formal/lean"
sys.path.insert(0, str(ROOT / "formal/gate"))
import formal_gate as gate  # noqa: E402


def anchor_summary(declared: set[str]) -> dict[str, int]:
    """Each model keeps its legacy anchor file. Every claim must name a reused theorem; anchored C# paths are
    counted by where they live now. Member hashes are legacy review evidence and are not recomputed."""
    counts = {"anchors": 0, "inReuse": 0, "inCordis": 0, "notMigrated": 0}
    for model in sorted((SOURCE / "LongeFormal").rglob("*.lean")):
        anchor = SOURCE / "anchors" / model.relative_to(SOURCE / "LongeFormal").with_suffix(".yaml")
        if not anchor.is_file():
            raise ValueError(f"Missing anchor file for {model.name}")
        key = None
        for line in anchor.read_text().splitlines():
            if line.startswith("- symbol: "):
                counts["anchors"] += 1
                key = None
                continue
            match = re.match(r"^  ([A-Za-z]+):\s*(.*)$", line)
            if match:
                key, value = match.group(1), match.group(2).strip()
                claims = [c.strip() for c in value.strip("[]").split(",") if c.strip()] if key == "claims" else []
                if key == "pathHint":
                    where = ("inReuse" if (REUSE / value).is_file()
                             else "inCordis" if (ROOT / "runtime/cordis" / value).is_file() else "notMigrated")
                    counts[where] += 1
            else:
                item = re.match(r"^  - (.+)$", line)
                claims = [item.group(1).strip()] if item and key == "claims" else []
            for claim in claims:
                if claim not in declared:
                    raise ValueError(f"{anchor.name}: claim {claim} names no reused theorem")
    return counts


def check(out: str, compiler: str, tree: Path) -> None:
    context = local_context()
    lean = json.loads((REUSE / "upstream.json").read_text())["lean"]
    if compiler != lean["toolchain"] or (SOURCE / "lean-toolchain").read_text().strip() != compiler:
        raise ValueError(f"The reused models are checked only on the legacy pin {lean['toolchain']}")
    expected = lean["modules"]
    batches = set(json.loads((REUSE / "upstream.json").read_text())["batches"]) | {"cordis"}
    for name, row in expected.items():
        if row["batch"] not in batches:
            raise ValueError(f"{name}: unknown batch {row['batch']}")

    for name in ("LongeFormal.lean", "lakefile.toml", "lean-toolchain"):
        shutil.copyfile(SOURCE / name, tree / name)
    files = sorted((SOURCE / "LongeFormal").rglob("*.lean"))
    found = {file.relative_to(SOURCE / "LongeFormal").with_suffix("").as_posix() for file in files}
    if found != set(expected):
        raise ValueError(f"Model files differ from the manifest: {sorted(found ^ set(expected))}")
    root_imports = set(re.findall(r"^import LongeFormal\.(\S+)$", (SOURCE / "LongeFormal.lean").read_text(), re.M))
    if root_imports != {name.replace("/", ".") for name in expected}:
        raise ValueError("LongeFormal.lean must import exactly the reused models")

    original: dict[Path, str] = {}
    for file in files:
        target = tree / file.relative_to(SOURCE)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(file, target)
        original[target] = gate.strip_lean_comments_and_strings(target.read_text())

    # Counts are pinned per module so a dropped or renamed theorem cannot pass silently.
    for target, raw in original.items():
        name = target.relative_to(tree / "LongeFormal").with_suffix("").as_posix()
        declared = gate.declared_theorems(raw)
        actual = {"theorems": len(declared), "private": sum(hidden for _, hidden in declared)}
        if actual != {key: expected[name][key] for key in ("theorems", "private")}:
            raise ValueError(f"{name}: declared {actual}, manifest {expected[name]}")

    # A separate audit file cannot name private declarations. Expose them only in the scratch tree,
    # never change their propositions, statements or proof bodies.
    cleaned: dict[Path, str] = {}
    for path in original:
        path.write_text(re.sub(r"^private theorem ", "theorem ", path.read_text(), flags=re.M))
        cleaned[path] = gate.strip_lean_comments_and_strings(path.read_text())
    names = [name for src in cleaned.values() for name, _ in gate.declared_theorems(src)]
    if len(set(names)) != len(names) or len(names) != sum(row["theorems"] for row in expected.values()):
        raise ValueError("Duplicate or unexpected theorem names")
    errors = gate.check_sources(tree, original, set()) + gate.check_sources(tree, cleaned, set())
    if errors:
        raise ValueError(errors)

    subprocess.run(["lake", "build"], cwd=tree, check=True, timeout=900)
    for target in original:
        relative = target.relative_to(tree).with_suffix(".olean")
        artifact = tree / ".lake/build/lib/lean" / relative
        if not artifact.is_file() or not artifact.stat().st_size:
            raise ValueError(f"Missing {artifact.name}")

    audit = tree / "AxiomAudit.lean"
    audit.write_text("import LongeFormal\n\n" + "".join(f"#print axioms {name}\n" for name in names))
    run = subprocess.run(["lake", "env", "lean", audit.name], cwd=tree, text=True,
                         stdout=subprocess.PIPE, timeout=600)
    if run.returncode:
        print("\n".join(line for line in run.stdout.splitlines() if "error" in line)[:1700])
        run.check_returncode()
    records, errors = gate.audit_records(run.stdout)
    actual = {name for name, _ in records}
    errors += gate.check_audit(records, set())
    errors += gate.check_audit_completeness(tree, cleaned, audit, actual, set())
    if errors or actual != set(names) or len(records) != len(names):
        raise ValueError(f"Incomplete audit: {errors[:5]}")
    anchors = anchor_summary({name.rsplit(".", 1)[-1] for name in names})

    per_batch: Counter[str] = Counter()
    modules_per_batch: Counter[str] = Counter()
    for name, row in expected.items():
        per_batch[row["batch"]] += row["theorems"]
        modules_per_batch[row["batch"]] += 1
    result = dict(compiler=compiler, modules=len(files), namedTheorems=len(records),
                  privateNamesExposed=sum(row["private"] for row in expected.values()),
                  batches={batch: {"modules": modules_per_batch[batch], "theorems": per_batch[batch]}
                           for batch in sorted(per_batch)},
                  anchors=anchors, **context, auditSHA256=hashlib.sha256(run.stdout.encode()).hexdigest(),
                  compiled=True, standardAxiomsOnly=True, wired=False)
    print(result)
    (Path(out) / "reuse-lean.json").write_text(json.dumps(result, indent=2) + "\n")


if __name__ == "__main__":
    with TemporaryDirectory(prefix="reuse-lean-") as scratch:
        check(*sys.argv[1:], Path(scratch))
