#!/usr/bin/env python3
"""Validation helpers for the container-free formal verification gate.

The shell entry point owns the tool invocation; this module keeps output and
source-policy checks deterministic and easy to exercise without Lean.
Standard library only.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET


STANDARD_AXIOMS = {"propext", "Quot.sound", "Classical.choice"}
FORBIDDEN = (
    "native_decide",
    "ofReduceBool",
    "implemented_by",
    "extern",
    "unsafe",
    "opaque",
    "skipKernelTC",
    "sorryAx",
    "sorry",
    "admit",
    "axiom",
)

_CHAR_LITERAL_RE = re.compile(r"^'(?:\\[^\n']|[^'\\\n])'")
_IDENT_CHAR_RE = re.compile(r"[\w'?!]")


# Unicode-aware: Lean names may carry Greek letters and subscripts (`bound₁`).
IDENT = r"[^\W\d][\w'?!]*(?:\.[^\W\d][\w'?!]*)*"
# A declaration starts a line, optionally behind attributes / `set_option … in` and
# visibility modifiers.
THEOREM_DECLARATION_RE = re.compile(
    r"^\s*(?:(?:@\[[^\]]*\]|attribute\s+\[[^\]]*\]\s+in|set_option\s+[^\r\n]+\s+in)\s*)*"
    r"(?P<modifiers>(?:(?:private|protected|nonrec)\s+)*)theorem\s+(?P<name>" + IDENT + ")",
    re.MULTILINE)


def load_whitelist(path: Path) -> set[str]:
    """Whitelist lines are one full theorem name each; `#` starts a comment line."""
    entries: set[str] = set()
    for lineno, raw in enumerate(path.read_text(encoding="utf-8").splitlines(), start=1):
        line = raw.strip()
        if not line or line.startswith("#"):
            continue
        name, *rest = line.split()
        if rest:
            raise ValueError(f"{path}:{lineno}: expected one theorem name, found extra text {rest}")
        if name in entries:
            raise ValueError(f"{path}:{lineno}: duplicate whitelist entry {name}")
        entries.add(name)
    return entries


def _char_literal_length(source: str, index: int) -> int:
    """Return length of a Lean char literal starting at index, or 0 if not one.

    Lean identifiers may contain trailing/internal apostrophes (`ha'`, `ih'`),
    so an apostrophe immediately following an identifier character is never a
    character literal opener.
    """
    if index > 0 and _IDENT_CHAR_RE.match(source[index - 1]):
        return 0
    match = _CHAR_LITERAL_RE.match(source[index:])
    return len(match.group(0)) if match else 0


def strip_lean_comments_and_strings(source: str) -> str:
    """Remove comments and literals while preserving line/column spacing."""
    out: list[str] = []
    i = 0
    depth = 0
    in_string = False
    while i < len(source):
        if depth:
            if source.startswith("/-", i):
                depth += 1
                out.extend("  ")
                i += 2
            elif source.startswith("-/", i):
                depth -= 1
                out.extend("  ")
                i += 2
            else:
                out.append("\n" if source[i] == "\n" else " ")
                i += 1
            continue
        if in_string:
            if source[i] == "\\":
                if i + 1 < len(source) and source[i + 1] == "\n":
                    out.extend(" \n")
                else:
                    out.extend("  ")
                i += 2
            elif source[i] == '"':
                in_string = False
                out.append(" ")
                i += 1
            else:
                out.append("\n" if source[i] == "\n" else " ")
                i += 1
            continue
        if source.startswith("/-", i):
            depth = 1
            out.extend("  ")
            i += 2
        elif source.startswith("--", i):
            while i < len(source) and source[i] != "\n":
                out.append(" ")
                i += 1
        elif source[i] == '"':
            in_string = True
            out.append(" ")
            i += 1
        elif source[i] == "'":
            char_len = _char_literal_length(source, i)
            if char_len > 0:
                out.extend(" " * char_len)
                i += char_len
            else:
                out.append(source[i])
                i += 1
        else:
            out.append(source[i])
            i += 1
    return "".join(out)


def enclosing_namespace(cleaned: str, position: int) -> str:
    """Namespace path at `position` the way Lean resolves it: nested `namespace`
    declarations stack and `end <name>` closes the matching innermost components."""
    stack: list[str] = []
    for decl in re.finditer(r"\b(namespace|end)\s+(" + IDENT + ")", cleaned[:position]):
        components = decl.group(2).split(".")
        if decl.group(1) == "namespace":
            stack.extend(components)
        elif len(stack) >= len(components) and stack[len(stack) - len(components):] == components:
            del stack[len(stack) - len(components):]
    return ".".join(stack)


def _full_name(cleaned: str, match: re.Match[str]) -> str:
    name = match.group("name")
    if name.startswith("_root_."):
        return name[len("_root_."):]
    namespace = enclosing_namespace(cleaned, match.start("name"))
    return f"{namespace}.{name}" if namespace else name


def declared_theorems(cleaned: str) -> list[tuple[str, bool]]:
    """`(full name, is private)` of every theorem declared in a comment-stripped source, in order."""
    return [(_full_name(cleaned, m), "private" in m.group("modifiers").split())
            for m in THEOREM_DECLARATION_RE.finditer(cleaned)]


def theorem_at(cleaned: str, position: int) -> str | None:
    """Full name of the theorem declaration enclosing `position` (comment-stripped)."""
    matches = list(THEOREM_DECLARATION_RE.finditer(cleaned[:position]))
    return _full_name(cleaned, matches[-1]) if matches else None


def lean_sources(formal_root: Path) -> dict[Path, str]:
    """Comment-stripped text of every Lean file of the project, build output excluded."""
    return {file: strip_lean_comments_and_strings(file.read_text(encoding="utf-8"))
            for file in sorted(formal_root.rglob("*.lean"))
            if ".lake" not in file.relative_to(formal_root).parts}


def check_sources(formal_root: Path, sources: dict[Path, str], whitelist: set[str]) -> list[str]:
    errors: list[str] = []
    for file, cleaned in sources.items():
        relative = file.relative_to(formal_root).as_posix()
        for token in FORBIDDEN:
            for match in re.finditer(r"\b" + re.escape(token) + r"\b", cleaned):
                if token == "native_decide":
                    theorem = theorem_at(cleaned, match.start())
                    if theorem in whitelist:
                        continue
                    errors.append(f"{relative}: {token} outside whitelist ({theorem or 'unknown theorem'})")
                else:
                    errors.append(f"{relative}: forbidden {token}")
    return errors


# Theorem names may end in primes (`mono'`), so the name is everything between the
# opening quote and the last `' does not` / `' depends`.
AUDIT_LINE_RE = re.compile(
    r"^'(.+)' (?:does not depend on any axioms|depends on axioms: \[(.*?)\])$")


def audit_records(output: str) -> tuple[list[tuple[str, set[str]]], list[str]]:
    """Parse `lake env lean AxiomAudit.lean` output into (theorem, axioms) records.

    Lean wraps a long axiom list over several lines; continuation lines (indented,
    after an unterminated `[`) are joined before matching. Every other non-blank line
    that does not match the `#print axioms` shape is returned as an error — the
    parser never silently skips output it does not understand."""
    records: list[tuple[str, set[str]]] = []
    errors: list[str] = []
    pending: str | None = None
    for raw in output.splitlines():
        line = raw.strip()
        if pending is not None:
            if not line:
                errors.append(f"unterminated #print axioms output: {pending}")
                pending = None
                continue
            pending = f"{pending} {line}"
            if not pending.endswith("]"):
                continue
            line, pending = pending, None
        elif not line:
            continue
        elif line.startswith("'") and "depends on axioms: [" in line and not line.endswith("]"):
            pending = line
            continue
        match = AUDIT_LINE_RE.match(line)
        if not match:
            errors.append(f"unparseable AxiomAudit output line: {line}")
            continue
        theorem, raw_axioms = match.groups()
        axioms = {item.strip() for item in (raw_axioms or "").split(",") if item.strip()}
        records.append((theorem, axioms))
    if pending is not None:
        errors.append(f"unterminated #print axioms output: {pending}")
    return records, errors


def check_audit(records: list[tuple[str, set[str]]], whitelist: set[str]) -> list[str]:
    errors: list[str] = []
    for theorem, axioms in records:
        extra = axioms - STANDARD_AXIOMS
        if extra and theorem not in whitelist:
            errors.append(f"{theorem}: unregistered axioms {sorted(extra)}")
    if not records:
        errors.append("AxiomAudit.lean produced no parseable #print axioms output")
    return errors


def check_audit_completeness(formal_root: Path, sources: dict[Path, str], audit_file: Path,
                             audited: set[str], whitelist: set[str]) -> list[str]:
    """Every declared theorem needs its own `#print axioms` line: an unaudited theorem
    could depend on anything. `private` theorems cannot be named from the audit file."""
    errors: list[str] = []
    declared: set[str] = set()
    for file, cleaned in sources.items():
        if file.resolve() == audit_file.resolve():
            continue
        relative = file.relative_to(formal_root).as_posix()
        for name, is_private in declared_theorems(cleaned):
            declared.add(name)
            if is_private:
                errors.append(f"{relative}: private theorem {name} cannot be audited; drop `private`")
            elif name not in audited:
                errors.append(f"{relative}: theorem {name} has no `#print axioms` entry in {audit_file.name}")
    for name in sorted(whitelist - declared):
        errors.append(f"whitelist entry {name} is not a declared theorem")
    return errors


def check_vector_files(vectors_dir: Path) -> list[str]:
    """The one accepted shape: `{"vectors":[{"op":…,"name":…,…}]}`, `(op, name)` unique per file."""
    errors: list[str] = []
    files = sorted(vectors_dir.glob("*.json")) if vectors_dir.is_dir() else []
    if not files:
        return [f"{vectors_dir}: no vector files"]
    for file in files:
        try:
            document = json.loads(file.read_text(encoding="utf-8"))
        except ValueError as error:
            errors.append(f"{file.name}: not valid JSON: {error}")
            continue
        if not isinstance(document, dict) or set(document) != {"vectors"} or not isinstance(document["vectors"], list):
            errors.append(f'{file.name}: root must be exactly {{"vectors":[…]}}')
            continue
        seen: set[tuple[str, str]] = set()
        for index, vector in enumerate(document["vectors"]):
            if not isinstance(vector, dict) or not all(
                    isinstance(vector.get(key), str) and vector[key] for key in ("op", "name")):
                errors.append(f"{file.name}: vector #{index} needs string 'op' and 'name'")
                continue
            key = (vector["op"], vector["name"])
            if key in seen:
                errors.append(f"{file.name}: vector #{index} repeats op '{key[0]}' name '{key[1]}'")
            seen.add(key)
    return errors


def check_test_results(results_dir: Path) -> list[str]:
    """Judge the replay from the result files, not from the runner's exit code:
    at least one test, and every test passed (a skipped replay verified nothing)."""
    errors: list[str] = []
    files = sorted(results_dir.rglob("*.trx")) if results_dir.is_dir() else []
    if not files:
        return [f"{results_dir}: no test result file (.trx)"]
    for file in files:
        counters = next((node for node in ET.parse(file).iter() if node.tag.endswith("}Counters")), None)
        if counters is None:
            errors.append(f"{file.name}: no result counters")
            continue
        total, passed, failed = (int(counters.get(key, "0")) for key in ("total", "passed", "failed"))
        if total == 0:
            errors.append(f"{file.name}: no replay test ran")
        elif passed != total:
            errors.append(f"{file.name}: {failed} failed, {total - passed - failed} not run, of {total} tests")
        else:
            print(f"formal gate: {file.name}: {passed}/{total} replay tests passed")
    return errors


def run_check(args: argparse.Namespace) -> list[str]:
    formal_root: Path = args.formal_root
    audit_file: Path = args.audit_file or formal_root / "AxiomAudit.lean"
    whitelist = load_whitelist(args.whitelist)
    sources = lean_sources(formal_root)
    records, errors = audit_records(args.audit_output.read_text(encoding="utf-8"))
    errors = check_sources(formal_root, sources, whitelist) + errors
    errors.extend(check_audit(records, whitelist))
    errors.extend(check_audit_completeness(
        formal_root, sources, audit_file, {theorem for theorem, _ in records}, whitelist))
    errors.extend(check_vector_files(args.vectors_dir or formal_root / "vectors"))
    return errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    check = commands.add_parser("check", help="source policy, axiom audit, audit completeness, vector shape")
    check.add_argument("--formal-root", type=Path, required=True)
    check.add_argument("--whitelist", type=Path, required=True)
    check.add_argument("--audit-output", type=Path, required=True)
    check.add_argument("--audit-file", type=Path)
    check.add_argument("--vectors-dir", type=Path)
    replay = commands.add_parser("replay-results", help="judge the replay tests from their .trx files")
    replay.add_argument("results_dir", type=Path)
    args = parser.parse_args(argv)
    try:
        errors = run_check(args) if args.command == "check" else check_test_results(args.results_dir)
    except (OSError, ValueError, ET.ParseError) as error:
        errors = [str(error)]
    for error in errors:
        print(f"formal gate: {error}", file=sys.stderr)
    return 1 if errors else 0


if __name__ == "__main__":
    raise SystemExit(main())
