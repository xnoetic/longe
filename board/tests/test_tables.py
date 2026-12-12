"""进度表和里程碑表：表格行的切分，能认的写法，和每一种格式错误。"""

from __future__ import annotations

import unittest

from support import (
    board,
    library_text,
    lines_of,
    milestones_issues,
    milestones_ok,
    progress_issues,
    progress_ok,
)

PROGRESS_PATH = "semantics/lending/progress.md"
MILESTONES_PATH = "semantics/milestones.md"


class SplitRow(unittest.TestCase):
    def test_plain_row(self):
        self.assertEqual(board.split_row("| a | b |"), ["a", "b"])

    def test_empty_cell_is_kept(self):
        self.assertEqual(board.split_row("| F-1 | 已实现 | |"), ["F-1", "已实现", ""])

    def test_row_without_trailing_pipe(self):
        self.assertEqual(board.split_row("| a | b"), ["a", "b"])

    def test_row_with_indent_and_trailing_space(self):
        self.assertEqual(board.split_row("   | a | b |  "), ["a", "b"])

    def test_escaped_pipe_stays_in_the_cell(self):
        self.assertEqual(board.split_row(r"| a \| b | c |"), ["a | b", "c"])

    def test_not_a_row(self):
        self.assertIsNone(board.split_row("一些话"))
        self.assertIsNone(board.split_row(""))
        self.assertIsNone(board.split_row("## 主线"))

    def test_separator_row(self):
        self.assertTrue(board.is_separator(board.split_row("| --- | :---: | ---: |")))
        self.assertFalse(board.is_separator(board.split_row("| a | b |")))
        self.assertFalse(board.is_separator(None))
        self.assertFalse(board.is_separator([]))

    def test_format_row_matches_the_spec_shape(self):
        self.assertEqual(board.format_row(["F-1", "已实现", ""]), "| F-1 | 已实现 | |")
        self.assertEqual(board.format_row(["F-2", "语义定稿", "等馆藏的 F-1"]), "| F-2 | 语义定稿 | 等馆藏的 F-1 |")

    def test_format_row_round_trips_with_pipes_in_cells(self):
        cells = ["S-3", "挡住", "等 A | B 两边"]
        self.assertEqual(board.split_row(board.format_row(cells)), cells)


class ParseProgress(unittest.TestCase):
    def test_fixture_lending(self):
        progress = progress_ok(library_text("lending/progress.md"))
        self.assertTrue(progress.exists)
        self.assertEqual(progress.entry("F", 1), ("已实现", "", 7))
        self.assertEqual(progress.entry("F", 3), ("语义定稿", "等馆藏的 F-1", 9))
        self.assertEqual(progress.entry("S", 2), ("进行中", "", 16))
        self.assertEqual(progress.entry("S", 4), ("挡住", "等裁定 D-12", 18))

    def test_not_written_means_default(self):
        progress = progress_ok(library_text("lending/progress.md"))
        self.assertEqual(progress.entry("S", 5), ("未开始", "", None))
        self.assertEqual(progress.entry("F", 9), ("提出", "", None))

    def test_missing_file_means_all_defaults_and_no_error(self):
        progress, issues = board.parse_progress(None, path=PROGRESS_PATH)
        self.assertEqual(issues, [])
        self.assertFalse(progress.exists)
        self.assertEqual(progress.entry("F", 1)[0], "提出")
        self.assertEqual(progress.entry("S", 1)[0], "未开始")

    def test_empty_file_means_all_defaults(self):
        progress = progress_ok("")
        self.assertTrue(progress.exists)
        self.assertEqual(progress.entry("S", 1)[0], "未开始")

    def test_header_only_tables_have_no_rows(self):
        progress = progress_ok(
            """
            # 借阅：进度

            ## 主线

            | 主线 | 阶段 | 备注 |
            | --- | --- | --- |

            ## 场景

            | 场景 | 状态 | 备注 |
            | --- | --- | --- |
            """
        )
        self.assertEqual([len(s.rows) for s in progress.sections.values()], [0, 0])

    def test_every_stage_and_status_is_accepted(self):
        stages = "\n".join(f"| F-{i} | {name} | |" for i, name in enumerate(board.STAGES, 1))
        statuses = "\n".join(f"| S-{i} | {name} | |" for i, name in enumerate(board.STATUSES, 1))
        progress = progress_ok(
            f"## 主线\n\n| 主线 | 阶段 | 备注 |\n| --- | --- | --- |\n{stages}\n\n"
            f"## 场景\n\n| 场景 | 状态 | 备注 |\n| --- | --- | --- |\n{statuses}\n"
        )
        self.assertEqual([progress.entry("F", i)[0] for i in range(1, 7)], list(board.STAGES))
        self.assertEqual([progress.entry("S", i)[0] for i in range(1, 5)], list(board.STATUSES))

    def test_columns_are_found_by_name_and_extra_columns_are_allowed(self):
        progress = progress_ok(
            """
            ## 主线

            | 备注 | 负责人 | 阶段 | 主线 |
            | --- | --- | --- | --- |
            | 等裁定 | 张三 | 语义定稿 | F-1 |
            """
        )
        self.assertEqual(progress.entry("F", 1)[:2], ("语义定稿", "等裁定"))

    def test_note_may_contain_an_escaped_pipe(self):
        progress = progress_ok(
            "## 场景\n\n| 场景 | 状态 | 备注 |\n| --- | --- | --- |\n| S-1 | 挡住 | 等 A \\| B |\n"
        )
        self.assertEqual(progress.entry("S", 1)[:2], ("挡住", "等 A | B"))

    def test_tables_under_other_headings_are_ignored(self):
        progress = progress_ok(
            """
            # 借阅：进度

            ## 说明

            | 随便 | 一张表 |
            | --- | --- |
            | S-1 | 乱写 |

            ## 场景

            | 场景 | 状态 | 备注 |
            | --- | --- | --- |
            | S-1 | 完成 | |
            """
        )
        self.assertEqual(progress.entry("S", 1)[0], "完成")

    def test_only_the_first_table_in_a_section_counts(self):
        progress = progress_ok(
            """
            ## 场景

            | 场景 | 状态 | 备注 |
            | --- | --- | --- |
            | S-1 | 完成 | |

            | 场景 | 状态 | 备注 |
            | --- | --- | --- |
            | S-2 | 完成 | |
            """
        )
        self.assertEqual(progress.entry("S", 2)[0], "未开始")

    def test_tables_inside_code_fences_are_ignored(self):
        progress = progress_ok(
            "## 场景\n\n```\n| 场景 | 状态 | 备注 |\n| --- | --- | --- |\n| S-1 | 完成 | |\n```\n"
        )
        self.assertEqual(progress.entry("S", 1)[0], "未开始")

    def test_leading_zero_is_the_same_number(self):
        progress = progress_ok("## 主线\n\n| 主线 | 阶段 | 备注 |\n| --- | --- | --- |\n| F-01 | 已实现 | |\n")
        self.assertEqual(progress.entry("F", 1)[0], "已实现")

    def test_bom_and_crlf(self):
        text = "﻿# 借阅：进度\r\n\r\n## 场景\r\n\r\n| 场景 | 状态 | 备注 |\r\n| --- | --- | --- |\r\n| S-1 | 完成 | |\r\n"
        progress, issues = board.parse_progress(text, path=PROGRESS_PATH)
        self.assertEqual(issues, [])
        self.assertEqual(progress.entry("S", 1), ("完成", "", 7))


class ParseProgressErrors(unittest.TestCase):
    MAIN = "## 主线\n\n| 主线 | 阶段 | 备注 |\n| --- | --- | --- |\n"
    SCEN = "## 场景\n\n| 场景 | 状态 | 备注 |\n| --- | --- | --- |\n"

    def assert_one(self, text: str, line: int, fragment: str):
        issues = progress_issues(text)
        self.assertEqual(len(issues), 1, lines_of(issues))
        self.assertEqual(issues[0].line, line, lines_of(issues))
        self.assertIn(fragment, issues[0].message)
        self.assertEqual(issues[0].path, PROGRESS_PATH)
        self.assertEqual(issues[0].code, "format")

    def test_missing_note_column(self):
        self.assert_one("## 主线\n\n| 主线 | 阶段 |\n| --- | --- |\n| F-1 | 已实现 |\n", 3, "缺列：备注")

    def test_missing_stage_column(self):
        self.assert_one("## 主线\n\n| 主线 | 状态 | 备注 |\n| --- | --- | --- |\n", 3, "缺列：阶段")

    def test_scenario_table_with_stage_column(self):
        self.assert_one("## 场景\n\n| 场景 | 阶段 | 备注 |\n| --- | --- | --- |\n", 3, "缺列：状态")

    def test_missing_id_column(self):
        self.assert_one("## 场景\n\n| 编号 | 状态 | 备注 |\n| --- | --- | --- |\n", 3, "缺列：场景")

    def test_unknown_stage(self):
        self.assert_one(self.MAIN + "| F-1 | 已完成 | |\n", 5, "阶段「已完成」不认识")

    def test_unknown_stage_message_lists_the_valid_ones(self):
        message = progress_issues(self.MAIN + "| F-1 | 完成 | |\n")[0].message
        for name in board.STAGES:
            self.assertIn(name, message)

    def test_a_status_name_is_not_a_stage(self):
        self.assert_one(self.MAIN + "| F-1 | 进行中 | |\n", 5, "阶段「进行中」不认识")

    def test_a_stage_name_is_not_a_status(self):
        self.assert_one(self.SCEN + "| S-1 | 已实现 | |\n", 5, "状态「已实现」不认识")

    def test_unknown_status(self):
        self.assert_one(self.SCEN + "| S-1 | 做完了 | |\n", 5, "状态「做完了」不认识")

    def test_empty_value(self):
        self.assert_one(self.SCEN + "| S-1 | | |\n", 5, "状态「」不认识")

    def test_duplicate_mainline_row(self):
        self.assert_one(self.MAIN + "| F-1 | 已实现 | |\n| F-1 | 验收通过 | |\n", 6, "F-1 出现了两行（第 5 行已有）")

    def test_duplicate_scenario_row(self):
        self.assert_one(self.SCEN + "| S-2 | 完成 | |\n| S-2 | 进行中 | |\n", 6, "S-2 出现了两行（第 5 行已有）")

    def test_duplicate_with_leading_zero(self):
        self.assert_one(self.SCEN + "| S-2 | 完成 | |\n| S-02 | 进行中 | |\n", 6, "S-2 出现了两行")

    def test_scenario_number_in_the_mainline_table(self):
        self.assert_one(self.MAIN + "| S-1 | 已实现 | |\n", 5, "主线表里写了场景编号 S-1")

    def test_mainline_number_in_the_scenario_table(self):
        self.assert_one(self.SCEN + "| F-1 | 完成 | |\n", 5, "场景表里写了主线编号 F-1")

    def test_bad_number(self):
        for bad in ("1", "F1", "f-1", "F-x", "借书"):
            with self.subTest(bad=bad):
                self.assert_one(self.MAIN + f"| {bad} | 已实现 | |\n", 5, "写法不对")

    def test_row_with_too_few_cells(self):
        self.assert_one(self.SCEN + "| S-1 | 完成 |\n", 5, "这一行有 2 列，表头有 3 列")

    def test_row_with_too_many_cells(self):
        self.assert_one(self.SCEN + "| S-1 | 完成 | | 多的 |\n", 5, "这一行有 4 列，表头有 3 列")

    def test_missing_separator_row(self):
        self.assert_one("## 场景\n\n| 场景 | 状态 | 备注 |\n| S-1 | 完成 | |\n", 3, "缺分隔行")

    def test_section_written_twice(self):
        self.assert_one(self.SCEN + "\n## 场景\n", 6, "「## 场景」出现了两次（第 1 行已有）")

    def test_all_problems_are_reported_not_just_the_first(self):
        issues = progress_issues(
            self.MAIN
            + "| F-1 | 已完成 | |\n| S-1 | 已实现 | |\n| F-2 | 已实现 | |\n| F-2 | 稳定 | |\n\n"
            + self.SCEN
            + "| S-1 | 做完了 | |\n| F-9 | 完成 | |\n| S-2 | 完成 |\n"
        )
        self.assertEqual(sorted(i.line for i in issues), [5, 6, 8, 14, 15, 16], lines_of(issues))

    def test_issue_text_has_file_and_line(self):
        issues = progress_issues(self.MAIN + "| F-1 | 已完成 | |\n")
        self.assertTrue(issues[0].text().startswith("semantics/lending/progress.md:5: "))


class ParseMilestones(unittest.TestCase):
    def test_fixture(self):
        milestones = milestones_ok(library_text("milestones.md"))
        self.assertTrue(milestones.exists)
        self.assertEqual(
            [(r.key, r.name, r.target, r.status, r.line) for r in milestones.rows],
            [("M1", "借还主流程", "2027-01-31", "进行中", 5), ("M2", "逾期与罚款", "", "计划中", 6)],
        )
        self.assertEqual(milestones.get("M2").target, "")
        self.assertIsNone(milestones.get("M9"))

    def test_missing_file_is_not_an_error(self):
        milestones, issues = board.parse_milestones(None, path=MILESTONES_PATH)
        self.assertEqual(issues, [])
        self.assertFalse(milestones.exists)
        self.assertEqual(milestones.rows, [])

    def test_file_without_a_table_has_no_milestones(self):
        milestones = milestones_ok("# 里程碑\n\n还没定。\n")
        self.assertEqual(milestones.rows, [])

    def test_all_three_statuses(self):
        milestones = milestones_ok(
            """
            | 键 | 名字 | 目标日期 | 状态 |
            | --- | --- | --- | --- |
            | M1 | 一 | | 计划中 |
            | M2 | 二 | | 进行中 |
            | M3 | 三 | | 已关闭 |
            """
        )
        self.assertEqual([r.status for r in milestones.rows], list(board.MILESTONE_STATUSES))

    def test_columns_are_found_by_name(self):
        milestones = milestones_ok(
            "| 状态 | 键 | 名字 | 目标日期 |\n| --- | --- | --- | --- |\n| 进行中 | M1 | 一期 | 2027-02-28 |\n"
        )
        self.assertEqual((milestones.rows[0].key, milestones.rows[0].target), ("M1", "2027-02-28"))

    def test_leap_day_is_a_date(self):
        milestones = milestones_ok(
            "| 键 | 名字 | 目标日期 | 状态 |\n| --- | --- | --- | --- |\n| M1 | 一期 | 2028-02-29 | 计划中 |\n"
        )
        self.assertEqual(milestones.rows[0].target, "2028-02-29")


class ParseMilestonesErrors(unittest.TestCase):
    HEAD = "| 键 | 名字 | 目标日期 | 状态 |\n| --- | --- | --- | --- |\n"

    def assert_one(self, text: str, line: int, fragment: str):
        issues = milestones_issues(text)
        self.assertEqual(len(issues), 1, lines_of(issues))
        self.assertEqual(issues[0].line, line, lines_of(issues))
        self.assertIn(fragment, issues[0].message)
        self.assertEqual(issues[0].path, MILESTONES_PATH)
        self.assertEqual(issues[0].code, "format")

    def test_missing_columns(self):
        self.assert_one("| 键 | 名字 | 状态 |\n| --- | --- | --- |\n", 1, "缺列：目标日期")
        self.assert_one("| 键 | 目标日期 | 状态 |\n| --- | --- | --- |\n", 1, "缺列：名字")
        self.assert_one("| 名字 | 目标日期 | 状态 |\n| --- | --- | --- |\n", 1, "缺列：键")
        self.assert_one("| 键 | 名字 | 目标日期 |\n| --- | --- | --- |\n", 1, "缺列：状态")

    def test_unknown_status(self):
        self.assert_one(self.HEAD + "| M1 | 一期 | | 做完了 |\n", 3, "状态「做完了」不认识")

    def test_unknown_status_message_lists_the_valid_ones(self):
        message = milestones_issues(self.HEAD + "| M1 | 一期 | | 关闭 |\n")[0].message
        for name in board.MILESTONE_STATUSES:
            self.assertIn(name, message)

    def test_empty_status(self):
        self.assert_one(self.HEAD + "| M1 | 一期 | | |\n", 3, "状态「」不认识")

    def test_key_with_whitespace(self):
        self.assert_one(self.HEAD + "| 第 一期 | 一期 | | 计划中 |\n", 3, "键不能含空白")

    def test_empty_key(self):
        self.assert_one(self.HEAD + "| | 一期 | | 计划中 |\n", 3, "键不能为空")

    def test_duplicate_key(self):
        self.assert_one(self.HEAD + "| M1 | 一期 | | 计划中 |\n| M1 | 又一期 | | 计划中 |\n", 4, "M1 出现了两行（第 3 行已有）")

    def test_bad_dates(self):
        for bad in ("2027-1-5", "2027/01/05", "2027-02-30", "2027-13-01", "明天", "2027-01", "20270105"):
            with self.subTest(bad=bad):
                self.assert_one(self.HEAD + f"| M1 | 一期 | {bad} | 计划中 |\n", 3, "要写成 年-月-日")

    def test_empty_name(self):
        self.assert_one(self.HEAD + "| M1 | | | 计划中 |\n", 3, "名字不能为空")

    def test_row_with_wrong_number_of_cells(self):
        self.assert_one(self.HEAD + "| M1 | 一期 | 计划中 |\n", 3, "这一行有 3 列，表头有 4 列")

    def test_missing_separator_row(self):
        self.assert_one("| 键 | 名字 | 目标日期 | 状态 |\n| M1 | 一期 | | 计划中 |\n", 1, "缺分隔行")

    def test_all_problems_are_reported_not_just_the_first(self):
        issues = milestones_issues(
            self.HEAD
            + "| M1 | 一期 | 明天 | 计划中 |\n"
            + "| M 2 | 二期 | | 进行中 |\n"
            + "| M3 | 三期 | | 做完了 |\n"
            + "| M3 | 四期 | | 计划中 |\n"
        )
        self.assertEqual([i.line for i in issues], [3, 4, 5, 6], lines_of(issues))


if __name__ == "__main__":
    unittest.main()
