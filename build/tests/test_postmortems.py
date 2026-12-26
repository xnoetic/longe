"""#279. Offline unit tests for build/check-postmortems.py (including deliberate red fixtures)."""
from __future__ import annotations

import importlib.util
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "build/check-postmortems.py"

SPEC = importlib.util.spec_from_file_location("check_postmortems", SCRIPT)
assert SPEC and SPEC.loader
CHECKER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(CHECKER)

VALID_TEMPLATE = """# NNN - 模板标题

日期：YYYY-MM-DD | 来源：#NNN / <commit> | 模块：<模块> | 相关规则：<R-xx / D-xx>

## 现象

现象描述。

## 原因

原因描述。

## 修法

修法描述。

## 防再犯

- 回归测试：`tests/sample_test.py`。
"""

VALID_README = """# 事故复盘库

## 索引

- [001-sample-bug.md](001-sample-bug.md) — 示例
"""

VALID_PAGE = """# 001 - 示例故障

日期：2026-12-26 | 来源：#279 / abc12345 | 模块：Host | 相关规则：R-1

## 现象

示例现象。

## 原因

示例原因。

## 修法

示例修法。

## 防再犯

- 回归测试：`tests/sample_test.py`。
"""


def make_repo(base: Path, *, page_text: str = VALID_PAGE, readme_text: str = VALID_README) -> Path:
    pm = base / "docs/postmortems"
    pm.mkdir(parents=True, exist_ok=True)
    (base / "tests").mkdir(parents=True, exist_ok=True)
    (base / "tests/sample_test.py").write_text("# synthetic test\n", encoding="utf-8")
    (pm / "TEMPLATE.md").write_text(VALID_TEMPLATE, encoding="utf-8")
    (pm / "README.md").write_text(readme_text, encoding="utf-8")
    (pm / "001-sample-bug.md").write_text(page_text, encoding="utf-8")
    return base


class PostmortemGateTests(unittest.TestCase):
    def test_current_repo_postmortems_pass_and_meet_line_budget(self):
        proc = subprocess.run(
            [sys.executable, "-B", str(SCRIPT)],
            cwd=ROOT,
            capture_output=True,
            text=True,
        )
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertIn("Postmortems ok:", proc.stdout)

        errors, summary = CHECKER.check_postmortems(ROOT)
        self.assertEqual(errors, [])
        self.assertGreaterEqual(summary["pages"], 6)

        pm_dir = ROOT / "docs/postmortems"
        pages = sorted(p for p in pm_dir.glob("[0-9][0-9][0-9]-*.md"))
        self.assertGreaterEqual(len(pages), 6)
        for page in pages:
            line_count = len(page.read_text(encoding="utf-8").splitlines())
            self.assertLessEqual(line_count, 60, f"{page.name} exceeds 60 lines ({line_count})")

    def test_missing_section_turns_red(self):
        broken = VALID_PAGE.replace("## 原因\n\n示例原因。\n\n", "")
        with TemporaryDirectory() as tmp:
            repo = make_repo(Path(tmp), page_text=broken)
            errors, _ = CHECKER.check_postmortems(repo)
            self.assertTrue(any("缺少固定章节" in e and "原因" in e for e in errors), errors)

            proc = subprocess.run(
                [sys.executable, "-B", str(SCRIPT), "--root", str(repo)],
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(proc.returncode, 0)

    def test_broken_prevention_path_turns_red(self):
        broken = VALID_PAGE.replace("tests/sample_test.py", "tests/does_not_exist_test.py")
        with TemporaryDirectory() as tmp:
            repo = make_repo(Path(tmp), page_text=broken)
            errors, _ = CHECKER.check_postmortems(repo)
            self.assertTrue(any("引用的路径不存在" in e for e in errors), errors)

    def test_non_test_path_only_in_prevention_turns_red(self):
        with TemporaryDirectory() as tmp:
            repo = make_repo(Path(tmp))
            (repo / "docs/notes.md").write_text("# notes\n", encoding="utf-8")
            broken = VALID_PAGE.replace("tests/sample_test.py", "docs/notes.md")
            (repo / "docs/postmortems/001-sample-bug.md").write_text(broken, encoding="utf-8")
            errors, _ = CHECKER.check_postmortems(repo)
            self.assertTrue(any("至少需要引用一个现存的测试或探针路径" in e for e in errors), errors)

    def test_missing_metadata_and_unindexed_page_turn_red(self):
        bad_meta = VALID_PAGE.replace(" | 相关规则：R-1", "")
        with TemporaryDirectory() as tmp:
            repo = make_repo(Path(tmp), page_text=bad_meta, readme_text="# 事故复盘库\n")
            errors, _ = CHECKER.check_postmortems(repo)
            self.assertTrue(any("缺少「相关规则」" in e for e in errors), errors)
            self.assertTrue(any("未索引复盘页" in e for e in errors), errors)

    def test_missing_template_turns_red(self):
        with TemporaryDirectory() as tmp:
            repo = make_repo(Path(tmp))
            (repo / "docs/postmortems/TEMPLATE.md").unlink()
            errors, _ = CHECKER.check_postmortems(repo)
            self.assertTrue(any("缺少复盘模板" in e for e in errors), errors)


if __name__ == "__main__":
    unittest.main()
