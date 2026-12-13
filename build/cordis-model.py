"""S-5. Build the pinned models in a scratch tree and audit the named theorems with XP."""
from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "runtime/cordis/formal/lean"
sys.path.insert(0, str(ROOT / "formal/gate"))
import formal_gate as gate


def replace(path, before, after, expected=1):
    text = path.read_text()
    if text.count(before) != expected:
        raise ValueError(f"Review compiler adjustment for {path.name}")
    path.write_text(text.replace(before, after))


def adapt(directory):
    """Only for Lean 4.24. Keep all propositions, use the old library names and reduction."""
    # In 4.24 simp already finishes the goal.
    replace(directory / "LifecycleFlow.lean",
            "  simp only [classifyScopeCleanup, isInlineScopeCleanupWithin, h2]\n  rfl",
            "  simp only [classifyScopeCleanup, isInlineScopeCleanupWithin, h2]")
    locks = directory / "ScopeLifecycleLocks.lean"
    replace(locks, "ite_eq_left hp", "if_pos hp")
    replace(locks, "ite_eq_right hp", "if_neg hp")
    replace(locks, "ite_eq_right hq'", "if_neg hq'", 2)
    supervision = directory / "Supervision.lean"
    replace(supervision, "String.ofList (s.toList.map Char.toLower)", "String.mk (s.toList.map Char.toLower)")
    replace(supervision, "String.toList_append, List.length_append",
            "show (p ++ rest).toList = p.toList ++ rest.toList from rfl, List.length_append")


def check(out, compiler, upstream, tree):
    if sys.platform != "linux" or not os.environ.get("CALLTABLE_JOB_ID"):
        raise SystemExit("Use ct run cordis-model.")
    for name in ("LongeFormal.lean", "lakefile.toml", "lean-toolchain"):
        shutil.copyfile(SOURCE / name, tree / name)
    subdir = "LongeFormal/Cordis"
    files = sorted((SOURCE / subdir).glob("*.lean"))
    if len(files) != 17:
        raise ValueError("Missing legacy models.")
    (tree / subdir).mkdir(parents=True)
    original = {}
    for file in files:
        target = tree / subdir / file.name
        shutil.copyfile(file, target)
        original[target] = gate.strip_lean_comments_and_strings(target.read_text())
    changes = []
    if compiler != upstream:
        if (compiler, upstream) != ("leanprover/lean4:v4.24.0", "leanprover/lean4:v4.34.1"):
            raise ValueError("Unreviewed toolchain combination")
        adapt(tree / subdir)
        changes = sorted(p.name for p, raw in original.items()
                         if gate.strip_lean_comments_and_strings(p.read_text()) != raw)
        if len(changes) != 3:
            raise ValueError("Unexpected compatibility changes")
    # A separate audit file cannot name private declarations. Expose only these lemma names
    # in the scratch tree, never change their propositions, statements or proof bodies.
    private = 0
    cleaned = {}
    for path, raw in original.items():
        private += sum(hidden for _, hidden in gate.declared_theorems(raw))
        path.write_text(re.sub(r"^private theorem ", "theorem ", path.read_text(), flags=re.M))
        cleaned[path] = gate.strip_lean_comments_and_strings(path.read_text())
    names = [name for src in cleaned.values() for name, _ in gate.declared_theorems(src)]
    if len(names) != 473 or len(set(names)) != len(names) or private != 5:
        raise ValueError(f"Review declarations: {len(names)} named, {private} private")
    errors = gate.check_sources(tree,original,set()) + gate.check_sources(tree,cleaned,set())
    if errors:
        raise ValueError(errors)
    subprocess.run(["lake","build"],cwd=tree,check=True,timeout=420)
    for file in files:
        artifact = tree / ".lake/build/lib/lean" / subdir / file.with_suffix(".olean").name
        if not artifact.is_file() or not artifact.stat().st_size:
            raise ValueError(f"Missing {artifact.name}")
    audit = tree / "AxiomAudit.lean"
    audit.write_text("import LongeFormal\n\n" + "".join(f"#print axioms {name}\n" for name in names))
    run = subprocess.run(["lake","env","lean",audit.name],cwd=tree,text=True,stdout=subprocess.PIPE,timeout=180)
    if run.returncode:
        print("\n".join(line for line in run.stdout.splitlines() if "error" in line)[:1700])
        run.check_returncode()
    records, errors = gate.audit_records(run.stdout)
    actual = {name for name, _ in records}
    errors += gate.check_audit(records, set())
    errors += gate.check_audit_completeness(tree, cleaned, audit, actual, set())
    if errors or actual != set(names) or len(records) != len(names):
        raise ValueError(f"Incomplete audit: {errors[:5]}")
    result = dict(compiler=compiler, upstream=upstream, exactCompiler=compiler == upstream, modules=len(files),
                  job=os.environ["CALLTABLE_JOB_ID"], compatibilityFiles=changes, privateNamesExposed=private,
                  namedTheorems=len(records), auditSHA256=hashlib.sha256(run.stdout.encode()).hexdigest(),
                  compiled=True, standardAxiomsOnly=True)
    print(result)
    (Path(out) / "cordis-lean.json").write_text(json.dumps(result,indent=2)+"\n")


if __name__ == "__main__":
    with TemporaryDirectory(prefix="cordis-lean-") as scratch:
        check(*sys.argv[1:], Path(scratch))
