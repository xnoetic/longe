#!/usr/bin/env python3
"""Unit tests for gate/formal_gate.py. No Lean needed: `python3 tests/test_formal_gate.py`."""
from __future__ import annotations

import contextlib
import io
import os
from pathlib import Path
import sys
import tempfile
import unittest

HERE = Path(__file__).resolve().parent


def _gate_dir() -> Path:
    """In the kit the gate sits at ../src/gate; after copying (src → formal/, tests → formal/tests/) at ../gate."""
    override = os.environ.get("FORMAL_GATE_DIR")
    candidates = [Path(override)] if override else [HERE.parent / "gate", HERE.parent / "src" / "gate"]
    for candidate in candidates:
        if (candidate / "formal_gate.py").is_file():
            return candidate
    raise SystemExit(f"formal_gate.py not found in {[str(c) for c in candidates]}; set FORMAL_GATE_DIR")


sys.path.insert(0, str(_gate_dir()))
import formal_gate as gate  # noqa: E402

MODEL = """\
/- header mentions sorry and `theorem fake_in_comment : True` -/
namespace Formal.Door

def label : String := "native_decide in a string"

theorem open_iff (a : Bool) : a = a := rfl

@[simp] theorem tagged' : True := trivial

namespace Inner
theorem nested : True := trivial
end Inner

private theorem hidden : True := trivial

theorem _root_.Elsewhere.rooted : True := trivial

theorem bound₁ (h₁' : True) : True := h₁'

theorem witness : (2 : Nat) + 2 = 4 := by native_decide

end Formal.Door

theorem top_level : True := trivial
"""


class TempDir(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def write(self, relative: str, text: str) -> Path:
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")
        return path


class StripTests(unittest.TestCase):
    def test_comments_strings_and_char_literals_are_blanked_in_place(self) -> None:
        source = "def a := \"sorry\" -- sorry\n/- sorry /- nested -/ sorry -/ def b := 's' ha' x\n"
        cleaned = gate.strip_lean_comments_and_strings(source)
        self.assertEqual(len(cleaned), len(source))
        self.assertNotIn("sorry", cleaned)
        self.assertNotIn("nested", cleaned)
        self.assertIn("ha' x", cleaned)  # a prime after an identifier is not a char literal
        self.assertNotIn("'s'", cleaned)


class TheoremNameTests(unittest.TestCase):
    def setUp(self) -> None:
        self.cleaned = gate.strip_lean_comments_and_strings(MODEL)

    def test_full_names_follow_namespaces(self) -> None:
        self.assertEqual(gate.declared_theorems(self.cleaned), [
            ("Formal.Door.open_iff", False),
            ("Formal.Door.tagged'", False),
            ("Formal.Door.Inner.nested", False),
            ("Formal.Door.hidden", True),
            ("Elsewhere.rooted", False),
            ("Formal.Door.bound₁", False),
            ("Formal.Door.witness", False),
            ("top_level", False),
        ])

    def test_theorem_at_names_the_enclosing_declaration(self) -> None:
        self.assertEqual(gate.theorem_at(self.cleaned, self.cleaned.index("native_decide")), "Formal.Door.witness")
        self.assertIsNone(gate.theorem_at(self.cleaned, 0))


class SourceCheckTests(TempDir):
    def check(self, whitelist: set[str]) -> list[str]:
        return gate.check_sources(self.root, gate.lean_sources(self.root), whitelist)

    def test_native_decide_needs_the_whitelist(self) -> None:
        self.write("Formal/Door.lean", MODEL)
        self.assertEqual(self.check(set()),
                         ["Formal/Door.lean: native_decide outside whitelist (Formal.Door.witness)"])
        self.assertEqual(self.check({"Formal.Door.witness"}), [])

    def test_forbidden_tokens_are_reported_and_build_output_is_skipped(self) -> None:
        self.write("Formal/Bad.lean", "theorem t : True := by sorry\naxiom cheat : False\n")
        self.write(".lake/build/Generated.lean", "axiom ignored : False\n")
        self.assertEqual(self.check(set()),
                         ["Formal/Bad.lean: forbidden sorry", "Formal/Bad.lean: forbidden axiom"])


class AuditTests(TempDir):
    def test_records_parse_plain_wrapped_and_primed_lines(self) -> None:
        records, errors = gate.audit_records(
            "'A.plain' does not depend on any axioms\n"
            "'A.mono'' depends on axioms: [propext, Quot.sound]\n"
            "'A.wrapped' depends on axioms: [propext,\n Classical.choice,\n Quot.sound]\n")
        self.assertEqual(errors, [])
        self.assertEqual(records, [
            ("A.plain", set()),
            ("A.mono'", {"propext", "Quot.sound"}),
            ("A.wrapped", {"propext", "Classical.choice", "Quot.sound"}),
        ])

    def test_unknown_output_is_an_error_not_skipped(self) -> None:
        records, errors = gate.audit_records("AxiomAudit.lean:3:14: error: unknown constant 'A.gone'\n")
        self.assertEqual(records, [])
        self.assertEqual(len(errors), 1)
        self.assertIn("unparseable AxiomAudit output line", errors[0])

    def test_only_standard_axioms_unless_whitelisted(self) -> None:
        records = [("A.ok", {"propext"}), ("A.stub", {"sorryAx"}), ("A.witness", {"Lean.ofReduceBool"})]
        self.assertEqual(gate.check_audit(records, {"A.witness"}), ["A.stub: unregistered axioms ['sorryAx']"])
        self.assertEqual(len(gate.check_audit([], set())), 1)

    def test_every_theorem_needs_an_audit_entry(self) -> None:
        self.write("Formal/Door.lean", MODEL)
        audit_file = self.write("AxiomAudit.lean", "import Formal\ntheorem not_a_model_theorem : True := trivial\n")
        audited = {"Formal.Door.open_iff", "Formal.Door.tagged'", "Formal.Door.Inner.nested",
                   "Elsewhere.rooted", "Formal.Door.bound₁", "Formal.Door.witness"}
        errors = gate.check_audit_completeness(
            self.root, gate.lean_sources(self.root), audit_file, audited, {"Formal.Door.witness", "Formal.Gone.old"})
        self.assertEqual(errors, [
            "Formal/Door.lean: private theorem Formal.Door.hidden cannot be audited; drop `private`",
            "Formal/Door.lean: theorem top_level has no `#print axioms` entry in AxiomAudit.lean",
            "whitelist entry Formal.Gone.old is not a declared theorem",
        ])

    def test_whitelist_is_one_name_per_line(self) -> None:
        path = self.write("axiom-whitelist.txt", "# comment\n\nA.witness\n")
        self.assertEqual(gate.load_whitelist(path), {"A.witness"})
        for bad in ("A.witness audit-exempt\n", "A.witness\nA.witness\n"):
            with self.assertRaises(ValueError):
                gate.load_whitelist(self.write("axiom-whitelist.txt", bad))


class VectorFileTests(TempDir):
    def errors_for(self, text: str) -> list[str]:
        self.write("vectors/sample-vectors.json", text)
        return gate.check_vector_files(self.root / "vectors")

    def test_the_one_shape_passes(self) -> None:
        self.assertEqual(self.errors_for(
            '{"vectors":[{"op":"gate","name":"a","expected":true},\n{"op":"gate","name":"b","expected":false}]}\n'), [])

    def test_other_shapes_are_rejected(self) -> None:
        for text, expected in (
                ('{"ops":["gate"],"vectors":[]}', "root must be exactly"),
                ('[{"op":"gate","name":"a"}]', "root must be exactly"),
                ('{"vectors":[{"name":"a"}]}', "vector #0 needs string 'op' and 'name'"),
                ('{"vectors":[{"op":"gate","name":"a"},{"op":"gate","name":"a"}]}', "vector #1 repeats op 'gate' name 'a'"),
                ('{"vectors":[', "not valid JSON")):
            with self.subTest(text=text):
                errors = self.errors_for(text)
                self.assertEqual(len(errors), 1)
                self.assertIn(expected, errors[0])

    def test_an_empty_vectors_directory_is_an_error(self) -> None:
        self.assertEqual(len(gate.check_vector_files(self.root / "vectors")), 1)


class ReplayResultTests(TempDir):
    TRX = ('<?xml version="1.0" encoding="utf-8"?>\n'
           '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><ResultSummary outcome="{outcome}">'
           '<Counters total="{total}" executed="{executed}" passed="{passed}" failed="{failed}" />'
           '</ResultSummary></TestRun>\n')

    def errors_for(self, **counters: object) -> list[str]:
        self.write("results/replay.trx", self.TRX.format(**counters))
        with contextlib.redirect_stdout(io.StringIO()):
            return gate.check_test_results(self.root / "results")

    def test_all_passed(self) -> None:
        self.assertEqual(self.errors_for(outcome="Completed", total=5, executed=5, passed=5, failed=0), [])

    def test_failed_skipped_or_empty_runs_do_not_pass(self) -> None:
        self.assertIn("1 failed, 0 not run, of 5",
                      self.errors_for(outcome="Failed", total=5, executed=5, passed=4, failed=1)[0])
        self.assertIn("0 failed, 2 not run, of 5",
                      self.errors_for(outcome="Completed", total=5, executed=3, passed=3, failed=0)[0])
        self.assertIn("no replay test ran",
                      self.errors_for(outcome="Completed", total=0, executed=0, passed=0, failed=0)[0])

    def test_a_missing_result_file_is_an_error(self) -> None:
        self.assertEqual(len(gate.check_test_results(self.root / "nowhere")), 1)


if __name__ == "__main__":
    unittest.main()
