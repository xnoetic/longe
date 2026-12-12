"""读语义包目录：发现模块、跨模块的依赖检查、错误汇总。"""

from __future__ import annotations

import shutil
import tempfile
import unittest
from pathlib import Path

from support import LIBRARY, board, chdir, doc


class LoadSemantics(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="board-load-"))
        self.addCleanup(shutil.rmtree, self.tmp, ignore_errors=True)

    def put(self, key: str, text: str, filename: str = "02-scenarios.md") -> None:
        directory = self.tmp / "semantics" / key
        directory.mkdir(parents=True, exist_ok=True)
        (directory / filename).write_text(doc(text), encoding="utf-8")

    def load(self):
        with chdir(self.tmp):
            return board.load_semantics(Path("semantics"))

    def load_issues(self):
        with self.assertRaises(board.BoardError) as ctx:
            self.load()
        return ctx.exception.issues

    def test_fixture_loads_in_directory_order(self):
        with chdir(LIBRARY):
            modules = board.load_semantics(Path("semantics"))
        self.assertEqual([m.key for m in modules], ["catalog", "lending"])
        self.assertEqual([m.display for m in modules], ["馆藏", "借阅"])
        self.assertEqual(modules[1].path, "semantics/lending/02-scenarios.md")

    def test_only_directories_with_a_scenarios_file_are_modules(self):
        self.put("lending", "# 借阅：场景\n## F-1 借书\n")
        self.put("notes", "随便写点什么\n", filename="README.md")
        self.put(".hidden", "# 隐藏：场景\n## F-1 不该读到\n")
        (self.tmp / "semantics" / "glossary.md").write_text("# 项目级词表\n", encoding="utf-8")
        self.assertEqual([m.key for m in self.load()], ["lending"])

    def test_module_directory_name_with_whitespace_is_rejected(self):
        self.put("my module", "# 借阅：场景\n## F-1 借书\n")
        issues = self.load_issues()
        self.assertEqual([i.code for i in issues], ["format"])
        self.assertIn("不能含空白", issues[0].message)
        self.assertEqual(issues[0].path, "semantics/my module/02-scenarios.md")

    def test_missing_directory(self):
        with chdir(self.tmp):
            with self.assertRaises(board.BoardError) as ctx:
                board.load_semantics(Path("semantics"))
        self.assertEqual(ctx.exception.issues[0].code, "input")
        self.assertIn("不存在", ctx.exception.issues[0].message)

    def test_directory_without_any_module_is_an_error(self):
        (self.tmp / "semantics").mkdir()
        issues = self.load_issues()
        self.assertIn("没有任何", issues[0].message)

    def test_format_errors_from_several_files_are_collected(self):
        self.put("lending", "# 借阅\n## F-1 借书\n")
        self.put("catalog", "# 馆藏：场景\n## F-1 入库\n### S-1 甲\n### S-1 乙\n")
        issues = self.load_issues()
        self.assertEqual(
            sorted((i.path, i.line) for i in issues),
            [("semantics/catalog/02-scenarios.md", 4), ("semantics/lending/02-scenarios.md", 1)],
        )

    # 依赖指向不存在的主线是「不一致」（check 退出 3），不是格式错误：读得进来，单独列出
    def unknown_deps(self):
        return board.unknown_dependency_issues(self.load())

    def test_dependency_on_unknown_mainline_in_same_module(self):
        self.put("lending", "# 借阅：场景\n## F-1 借书\n依赖：F-7\n")
        issues = self.unknown_deps()
        self.assertEqual(len(issues), 1)
        self.assertEqual(issues[0].code, "unknown-dependency")
        self.assertEqual((issues[0].path, issues[0].line), ("semantics/lending/02-scenarios.md", 3))
        self.assertIn("F-7", issues[0].message)

    def test_dependency_on_unknown_module(self):
        self.put("lending", "# 借阅：场景\n## F-1 借书\n依赖：catalog/F-1\n")
        issues = self.unknown_deps()
        self.assertEqual([i.code for i in issues], ["unknown-dependency"])
        self.assertIn("不存在的模块 catalog", issues[0].message)

    def test_dependency_on_unknown_mainline_in_other_module(self):
        self.put("lending", "# 借阅：场景\n## F-1 借书\n依赖：catalog/F-9\n")
        self.put("catalog", "# 馆藏：场景\n## F-1 入库\n")
        issues = self.unknown_deps()
        self.assertEqual([i.code for i in issues], ["unknown-dependency"])
        self.assertIn("catalog 的 F-9", issues[0].message)

    def test_known_dependencies_raise_nothing(self):
        with chdir(LIBRARY):
            modules = board.load_semantics(Path("semantics"))
        self.assertEqual(board.unknown_dependency_issues(modules), [])

    def test_dependency_on_itself(self):
        self.put("lending", "# 借阅：场景\n## F-1 借书\n依赖：F-1\n")
        issues = self.load_issues()
        self.assertEqual([i.code for i in issues], ["dependency-cycle"])
        self.assertEqual(issues[0].line, 3)

    def test_dependency_cycle_across_modules(self):
        self.put("a", "# 甲：场景\n## F-1 甲一\n依赖：b/F-1\n")
        self.put("b", "# 乙：场景\n## F-1 乙一\n依赖：a/F-1\n")
        issues = self.load_issues()
        self.assertEqual([i.code for i in issues], ["dependency-cycle"])
        self.assertIn("a-f1", issues[0].message)
        self.assertIn("b-f1", issues[0].message)
        self.assertIsNotNone(issues[0].line)

    def test_shared_dependency_is_not_a_cycle(self):
        self.put("a", "# 甲：场景\n## F-1 甲一\n依赖：b/F-1, c/F-1\n")
        self.put("b", "# 乙：场景\n## F-1 乙一\n依赖：c/F-1\n")
        self.put("c", "# 丙：场景\n## F-1 丙一\n")
        self.assertEqual([m.key for m in self.load()], ["a", "b", "c"])

    def test_unknown_dependencies_do_not_hide_a_cycle_elsewhere(self):
        self.put("a", "# 甲：场景\n## F-1 甲一\n依赖：b/F-1, a/F-9\n")
        self.put("b", "# 乙：场景\n## F-1 乙一\n依赖：a/F-1\n")
        issues = self.load_issues()
        self.assertEqual([i.code for i in issues], ["dependency-cycle"])

    def test_load_board_reads_progress_and_milestones(self):
        with chdir(LIBRARY):
            loaded = board.load_board(Path("semantics"))
        self.assertEqual([m.key for m in loaded.modules], ["catalog", "lending"])
        self.assertEqual([r.key for r in loaded.milestones.rows], ["M1", "M2"])
        self.assertEqual(loaded.progress["lending"].entry("F", 3), ("语义定稿", "等馆藏的 F-1", 9))
        self.assertEqual(loaded.progress["catalog"].entry("F", 2), ("提出", "", None))  # 没写，取默认值

    def test_load_board_without_progress_or_milestones_uses_defaults(self):
        self.put("lending", "# 借阅：场景\n## F-1 借书\n### S-1 甲\n")
        with chdir(self.tmp):
            loaded = board.load_board(Path("semantics"))
        self.assertFalse(loaded.milestones.exists)
        self.assertFalse(loaded.progress["lending"].exists)
        self.assertEqual(loaded.progress["lending"].entry("F", 1), ("提出", "", None))
        self.assertEqual(loaded.progress["lending"].entry("S", 1), ("未开始", "", None))

    def test_load_board_collects_errors_from_every_kind_of_file(self):
        self.put("lending", "# 借阅\n## F-1 借书\n")
        self.put("lending", "# 借阅：进度\n## 主线\n| 主线 | 阶段 |\n| --- | --- |\n", filename="progress.md")
        (self.tmp / "semantics" / "milestones.md").write_text(
            "| 键 | 名字 | 目标日期 | 状态 |\n| --- | --- | --- | --- |\n| M1 | 一期 | 明天 | 进行中 |\n",
            encoding="utf-8",
        )
        with chdir(self.tmp):
            with self.assertRaises(board.BoardError) as ctx:
                board.load_board(Path("semantics"))
        self.assertEqual(
            [(i.path, i.line) for i in ctx.exception.issues],
            [
                ("semantics/lending/02-scenarios.md", 1),
                ("semantics/lending/progress.md", 3),
                ("semantics/milestones.md", 3),
            ],
        )

    def test_non_utf8_progress_file_is_reported(self):
        self.put("lending", "# 借阅：场景\n## F-1 借书\n")
        (self.tmp / "semantics" / "lending" / "progress.md").write_bytes(b"\xff\xfe\x00bad")
        issues = self.load_issues_board()
        self.assertEqual(issues[0].code, "input")
        self.assertEqual(issues[0].path, "semantics/lending/progress.md")

    def load_issues_board(self):
        with chdir(self.tmp):
            with self.assertRaises(board.BoardError) as ctx:
                board.load_board(Path("semantics"))
        return ctx.exception.issues

    def test_non_utf8_file_is_reported(self):
        directory = self.tmp / "semantics" / "lending"
        directory.mkdir(parents=True)
        (directory / "02-scenarios.md").write_bytes(b"\xff\xfe\x00bad")
        issues = self.load_issues()
        self.assertEqual(issues[0].code, "input")
        self.assertEqual(issues[0].path, "semantics/lending/02-scenarios.md")


if __name__ == "__main__":
    unittest.main()
