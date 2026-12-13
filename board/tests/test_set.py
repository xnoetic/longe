"""set：新建进度文件、原地更新、幂等、拒绝不存在的编号和不合法的值。"""

from __future__ import annotations

import unittest

from support import (
    CATALOG_PROGRESS,
    LENDING_PROGRESS,
    LENDING_SCENARIOS,
    Workspace,
    board,
    doc,
    progress_ok,
)

MAIN_ONLY = doc(
    """
    # 借阅：进度

    ## 主线

    | 主线 | 阶段 | 备注 |
    | --- | --- | --- |
    | F-1 | 已实现 | |
    """
)


def diff_lines(old: str, new: str) -> list[tuple[str, str]]:
    """两段文本行数相同时，逐行比较，返回有差别的行对。"""
    a, b = old.split("\n"), new.split("\n")
    assert len(a) == len(b), (len(a), len(b))
    return [(x, y) for x, y in zip(a, b) if x != y]


class SetCreatesTheFile(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)
        self.ws.remove(LENDING_PROGRESS)

    def test_new_file_for_a_mainline_has_the_shape_in_the_spec(self):
        result = self.ws.run("set", "lending/F-1", "已实现")
        self.assertEqual(result.code, 0, result.err)
        self.assertEqual(
            self.ws.read(LENDING_PROGRESS),
            doc(
                """
                # 借阅：进度

                ## 主线

                | 主线 | 阶段 | 备注 |
                | --- | --- | --- |
                | F-1 | 已实现 | |

                ## 场景

                | 场景 | 状态 | 备注 |
                | --- | --- | --- |
                """
            ),
        )

    def test_new_file_for_a_scenario_with_a_note(self):
        result = self.ws.run("set", "lending/S-4", "挡住", "--note", "等裁定 D-12")
        self.assertEqual(result.code, 0, result.err)
        self.assertEqual(
            self.ws.read(LENDING_PROGRESS),
            doc(
                """
                # 借阅：进度

                ## 主线

                | 主线 | 阶段 | 备注 |
                | --- | --- | --- |

                ## 场景

                | 场景 | 状态 | 备注 |
                | --- | --- | --- |
                | S-4 | 挡住 | 等裁定 D-12 |
                """
            ),
        )

    def test_the_new_file_parses_and_passes_check(self):
        self.ws.run("set", "lending/S-1", "完成")
        progress = progress_ok(self.ws.read(LENDING_PROGRESS))
        self.assertEqual(progress.entry("S", 1)[0], "完成")
        self.assertEqual(self.ws.run("check").code, 0)

    def test_the_title_uses_the_module_name_from_the_scenario_file(self):
        self.ws.remove(CATALOG_PROGRESS)
        self.ws.run("set", "catalog/S-3", "进行中")
        self.assertTrue(self.ws.read(CATALOG_PROGRESS).startswith("# 馆藏：进度\n"))

    def test_summary_says_the_file_was_created(self):
        result = self.ws.run("set", "lending/S-1", "完成")
        self.assertIn("新建了", result.out)
        self.assertIn(LENDING_PROGRESS, result.out)


class SetUpdatesInPlace(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)
        self.original = self.ws.read(LENDING_PROGRESS)

    def test_only_the_one_row_changes(self):
        result = self.ws.run("set", "lending/S-2", "完成")
        self.assertEqual(result.code, 0, result.err)
        self.assertEqual(diff_lines(self.original, self.ws.read(LENDING_PROGRESS)), [("| S-2 | 进行中 | |", "| S-2 | 完成 | |")])

    def test_mainline_stage_changes_in_place(self):
        self.ws.run("set", "lending/F-1", "验收通过")
        self.assertEqual(
            diff_lines(self.original, self.ws.read(LENDING_PROGRESS)), [("| F-1 | 已实现 | |", "| F-1 | 验收通过 | |")]
        )

    def test_running_the_same_command_twice_leaves_the_file_byte_identical(self):
        self.ws.run("set", "lending/S-2", "完成")
        first = self.ws.path(LENDING_PROGRESS).read_bytes()
        second = self.ws.run("set", "lending/S-2", "完成", "--json")
        self.assertEqual(self.ws.path(LENDING_PROGRESS).read_bytes(), first)
        self.assertFalse(second.json()["changed"])
        self.assertIn("没有改动", second.err)

    def test_setting_the_same_value_as_already_written_changes_nothing(self):
        result = self.ws.run("set", "lending/S-1", "完成")
        self.assertEqual(result.code, 0)
        self.assertEqual(self.ws.read(LENDING_PROGRESS), self.original)

    def test_idempotent_for_a_new_row_and_a_new_file(self):
        for rel_cmd in (["set", "lending/S-5", "进行中", "--note", "开工"], ["set", "catalog/F-2", "语义定稿"]):
            self.ws.run(*rel_cmd)
            files = self.ws.files()
            again = self.ws.run(*rel_cmd, "--json")
            self.assertEqual(again.code, 0)
            self.assertEqual(self.ws.files(), files)
            self.assertFalse(again.json()["changed"])

    def test_a_note_is_kept_when_no_note_is_given(self):
        self.ws.run("set", "lending/S-4", "进行中")
        self.assertIn("| S-4 | 进行中 | 等裁定 D-12 |", self.ws.read(LENDING_PROGRESS))

    def test_a_new_note_replaces_the_old_one(self):
        result = self.ws.run("set", "lending/S-4", "挡住", "--note", "等裁定 D-13")
        self.assertIn("备注已更新", result.out)
        self.assertEqual(
            diff_lines(self.original, self.ws.read(LENDING_PROGRESS)),
            [("| S-4 | 挡住 | 等裁定 D-12 |", "| S-4 | 挡住 | 等裁定 D-13 |")],
        )

    def test_an_empty_note_clears_the_old_one(self):
        self.ws.run("set", "lending/S-4", "完成", "--note", "")
        self.assertIn("| S-4 | 完成 | |", self.ws.read(LENDING_PROGRESS))

    def test_a_note_with_a_pipe_is_escaped_and_survives_a_round_trip(self):
        self.ws.run("set", "lending/S-2", "进行中", "--note", "等 A | B")
        text = self.ws.read(LENDING_PROGRESS)
        self.assertIn(r"| S-2 | 进行中 | 等 A \| B |", text)
        self.assertEqual(progress_ok(text).entry("S", 2)[1], "等 A | B")
        self.ws.run("set", "lending/S-2", "进行中", "--note", "等 A | B")
        self.assertEqual(self.ws.read(LENDING_PROGRESS), text)

    def test_the_note_is_trimmed(self):
        self.ws.run("set", "lending/S-2", "进行中", "--note", "  开工了  ")
        self.assertIn("| S-2 | 进行中 | 开工了 |", self.ws.read(LENDING_PROGRESS))

    def test_a_row_written_with_extra_spaces_is_normalised_only_when_it_changes(self):
        self.ws.replace(LENDING_PROGRESS, "| S-2 | 进行中 | |", "|S-2|   进行中   |   |")
        untouched = self.ws.read(LENDING_PROGRESS)
        self.ws.run("set", "lending/S-2", "进行中")
        self.assertEqual(self.ws.read(LENDING_PROGRESS), untouched)
        self.ws.run("set", "lending/S-2", "完成")
        self.assertIn("\n| S-2 | 完成 | |\n", self.ws.read(LENDING_PROGRESS))

    def test_lowercase_target_is_accepted(self):
        self.ws.run("set", "lending/s-2", "完成")
        self.assertIn("| S-2 | 完成 | |", self.ws.read(LENDING_PROGRESS))

    def test_other_modules_files_are_not_touched(self):
        catalog = self.ws.path(CATALOG_PROGRESS).read_bytes()
        self.ws.run("set", "lending/S-2", "完成")
        self.assertEqual(self.ws.path(CATALOG_PROGRESS).read_bytes(), catalog)

    def test_other_content_and_row_order_are_not_touched(self):
        self.ws.write(
            LENDING_PROGRESS,
            doc(
                """
                # 借阅：进度

                这个文件由张三维护。

                ## 说明

                | 随便 | 一张表 |
                | --- | --- |
                | S-1 | 不是进度 |

                ## 场景

                | 场景 | 状态 | 备注 |
                | --- | --- | --- |
                | S-3 | 完成 | |
                | S-1 | 完成 | |

                表后面还有一段话。

                ## 主线

                | 主线 | 阶段 | 备注 |
                | --- | --- | --- |
                | F-2 | 验收通过 | |
                """
            ),
        )
        before = self.ws.read(LENDING_PROGRESS)
        self.ws.run("set", "lending/S-1", "进行中")
        self.assertEqual(diff_lines(before, self.ws.read(LENDING_PROGRESS)), [("| S-1 | 完成 | |", "| S-1 | 进行中 | |")])

    def test_extra_columns_are_kept_in_updated_rows_and_empty_in_new_ones(self):
        self.ws.write(
            LENDING_PROGRESS,
            doc(
                """
                ## 场景

                | 备注 | 负责人 | 状态 | 场景 |
                | --- | --- | --- | --- |
                | 等人 | 张三 | 进行中 | S-1 |
                """
            ),
        )
        self.ws.run("set", "lending/S-1", "完成")
        self.ws.run("set", "lending/S-2", "进行中")
        self.assertEqual(
            self.ws.read(LENDING_PROGRESS),
            doc(
                """
                ## 场景

                | 备注 | 负责人 | 状态 | 场景 |
                | --- | --- | --- | --- |
                | 等人 | 张三 | 完成 | S-1 |
                | | | 进行中 | S-2 |
                """
            ),
        )

    def test_crlf_file_keeps_crlf_everywhere(self):
        crlf = self.original.replace("\n", "\r\n")
        self.ws.write(LENDING_PROGRESS, crlf)
        self.ws.run("set", "lending/S-2", "完成")
        self.assertEqual(self.ws.read(LENDING_PROGRESS), crlf.replace("| S-2 | 进行中 | |", "| S-2 | 完成 | |"))
        self.ws.run("set", "lending/S-5", "进行中")
        self.assertEqual(
            self.ws.read(LENDING_PROGRESS),
            crlf.replace("| S-2 | 进行中 | |", "| S-2 | 完成 | |") + "| S-5 | 进行中 | |\r\n",
        )

    def test_bom_is_kept(self):
        self.ws.write(LENDING_PROGRESS, "﻿" + self.original)
        self.ws.run("set", "lending/S-2", "完成")
        self.assertTrue(self.ws.read(LENDING_PROGRESS).startswith("﻿# 借阅：进度"))


class SetInsertsRows(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)

    def test_missing_row_is_appended_when_it_has_the_largest_number(self):
        original = self.ws.read(LENDING_PROGRESS)
        self.ws.run("set", "lending/S-5", "进行中")
        self.assertEqual(self.ws.read(LENDING_PROGRESS), original + "| S-5 | 进行中 | |\n")

    def test_missing_mainline_row_is_appended_after_the_last_row(self):
        original = self.ws.read(CATALOG_PROGRESS)
        self.ws.run("set", "catalog/F-2", "语义定稿")
        self.assertEqual(
            self.ws.read(CATALOG_PROGRESS), original.replace("| F-1 | 稳定 | |\n", "| F-1 | 稳定 | |\n| F-2 | 语义定稿 | |\n")
        )

    def test_missing_row_goes_before_the_first_larger_number(self):
        self.ws.write(
            LENDING_PROGRESS,
            doc(
                """
                ## 场景

                | 场景 | 状态 | 备注 |
                | --- | --- | --- |
                | S-1 | 完成 | |
                | S-4 | 挡住 | 等裁定 |
                | S-5 | 未开始 | |
                """
            ),
        )
        self.ws.run("set", "lending/S-3", "进行中")
        rows = [line for line in self.ws.read(LENDING_PROGRESS).split("\n") if line.startswith("| S-")]
        self.assertEqual(rows, ["| S-1 | 完成 | |", "| S-3 | 进行中 | |", "| S-4 | 挡住 | 等裁定 |", "| S-5 | 未开始 | |"])

    def test_an_unsorted_table_keeps_its_order(self):
        self.ws.write(
            LENDING_PROGRESS,
            doc(
                """
                ## 场景

                | 场景 | 状态 | 备注 |
                | --- | --- | --- |
                | S-3 | 完成 | |
                | S-1 | 完成 | |
                """
            ),
        )
        self.ws.run("set", "lending/S-2", "进行中")
        rows = [line for line in self.ws.read(LENDING_PROGRESS).split("\n") if line.startswith("| S-")]
        self.assertEqual(rows, ["| S-2 | 进行中 | |", "| S-3 | 完成 | |", "| S-1 | 完成 | |"])

    def test_setting_the_default_value_writes_an_explicit_row(self):
        self.ws.run("set", "lending/S-5", "未开始")
        self.assertIn("| S-5 | 未开始 | |", self.ws.read(LENDING_PROGRESS))

    def test_missing_section_is_added_at_the_end(self):
        self.ws.write(LENDING_PROGRESS, MAIN_ONLY)
        self.ws.run("set", "lending/S-1", "完成")
        self.assertEqual(
            self.ws.read(LENDING_PROGRESS),
            MAIN_ONLY
            + "\n"
            + doc(
                """
                ## 场景

                | 场景 | 状态 | 备注 |
                | --- | --- | --- |
                | S-1 | 完成 | |
                """
            ),
        )

    def test_missing_section_after_a_trailing_blank_line(self):
        self.ws.write(LENDING_PROGRESS, MAIN_ONLY + "\n")
        self.ws.run("set", "lending/S-1", "完成")
        text = self.ws.read(LENDING_PROGRESS)
        self.assertNotIn("\n\n\n", text)
        self.assertEqual(progress_ok(text).entry("S", 1)[0], "完成")

    def test_heading_without_a_table_gets_one(self):
        self.ws.write(LENDING_PROGRESS, "# 借阅：进度\n\n## 主线\n\n## 场景\n\n| 场景 | 状态 | 备注 |\n| --- | --- | --- |\n")
        self.ws.run("set", "lending/F-1", "已实现")
        self.assertEqual(
            self.ws.read(LENDING_PROGRESS),
            doc(
                """
                # 借阅：进度

                ## 主线

                | 主线 | 阶段 | 备注 |
                | --- | --- | --- |
                | F-1 | 已实现 | |

                ## 场景

                | 场景 | 状态 | 备注 |
                | --- | --- | --- |
                """
            ),
        )

    def test_file_without_a_trailing_newline(self):
        self.ws.write(LENDING_PROGRESS, MAIN_ONLY.rstrip("\n"))
        self.ws.run("set", "lending/F-2", "语义定稿")
        self.assertEqual(self.ws.read(LENDING_PROGRESS), MAIN_ONLY + "| F-2 | 语义定稿 | |\n")

    def test_empty_file(self):
        self.ws.write(LENDING_PROGRESS, "")
        self.ws.run("set", "lending/F-1", "已实现")
        self.assertEqual(progress_ok(self.ws.read(LENDING_PROGRESS)).entry("F", 1)[0], "已实现")


class SetRejects(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)

    def assert_rejected(self, code: int, *argv: str, fragment: str = ""):
        before = self.ws.files()
        result = self.ws.run("set", *argv)
        self.assertEqual(result.code, code, result.err + result.out)
        self.assertIn(fragment, result.err)
        self.assertEqual(self.ws.files(), before, "被拒绝的命令不该改动任何文件")
        return result

    # 编号必须在场景文件里存在：退出 1
    def test_scenario_number_that_does_not_exist(self):
        result = self.assert_rejected(1, "lending/S-9", "完成", fragment="S-9")
        self.assertIn("02-scenarios.md", result.err)

    def test_mainline_number_that_does_not_exist(self):
        self.assert_rejected(1, "lending/F-9", "已实现", fragment="F-9")

    def test_the_number_is_checked_per_module(self):
        # catalog 只有 S-1 到 S-3
        self.assert_rejected(1, "catalog/S-4", "完成", fragment="S-4")

    def test_a_number_that_does_not_exist_does_not_create_a_file(self):
        self.ws.remove(LENDING_PROGRESS)
        result = self.ws.run("set", "lending/S-9", "完成")
        self.assertEqual(result.code, 1)
        self.assertFalse(self.ws.exists(LENDING_PROGRESS))

    def test_module_that_does_not_exist(self):
        result = self.assert_rejected(1, "ghost/S-1", "完成", fragment="没有模块 ghost")
        self.assertIn("catalog、lending", result.err)

    def test_module_name_that_looks_like_a_hidden_directory(self):
        self.ws.write("semantics/.hidden/02-scenarios.md", "# 隐藏：场景\n## F-1 甲\n### S-1 乙\n")
        self.assert_rejected(1, ".hidden/S-1", "完成", fragment="没有模块")

    def test_scenario_file_with_format_errors(self):
        self.ws.replace(LENDING_SCENARIOS, "# 借阅：场景", "# 借阅")
        self.assert_rejected(1, "lending/S-1", "完成", fragment=f"{LENDING_SCENARIOS}:1:")

    def test_progress_file_with_format_errors(self):
        self.ws.replace(LENDING_PROGRESS, "| S-2 | 进行中 | |", "| S-2 | 进行中 | |\n| S-2 | 完成 | |")
        self.assert_rejected(1, "lending/S-1", "完成", fragment="S-2 出现了两行")

    def test_progress_file_that_is_not_utf8(self):
        self.ws.path(LENDING_PROGRESS).write_bytes(b"\xff\xfe\x00bad")
        self.assert_rejected(1, "lending/S-1", "完成", fragment="读不了")

    # 值必须合法：退出 2
    def test_a_stage_name_for_a_scenario(self):
        result = self.assert_rejected(2, "lending/S-1", "已实现", fragment="状态「已实现」不认识")
        for name in board.STATUSES:
            self.assertIn(name, result.err)

    def test_a_status_name_for_a_mainline(self):
        result = self.assert_rejected(2, "lending/F-1", "完成", fragment="阶段「完成」不认识")
        for name in board.STAGES:
            self.assertIn(name, result.err)

    def test_a_made_up_value(self):
        self.assert_rejected(2, "lending/S-1", "做完了", fragment="不认识")
        self.assert_rejected(2, "lending/F-1", "", fragment="不认识")

    def test_every_valid_value_is_accepted(self):
        for index, stage in enumerate(board.STAGES):
            with self.subTest(stage=stage):
                self.assertEqual(self.ws.run("set", "lending/F-1", stage).code, 0)
        for status in board.STATUSES:
            with self.subTest(status=status):
                self.assertEqual(self.ws.run("set", "lending/S-5", status, "--note", "说明").code, 0)

    def test_malformed_target(self):
        for bad in ("S-1", "lending", "lending/1", "lending/S1", "lending/X-1", "lending/S-", "a/b/S-1", "lending/S-1x"):
            with self.subTest(bad=bad):
                self.assert_rejected(2, bad, "完成", fragment="目标要写成")

    def test_note_with_a_line_break(self):
        self.assert_rejected(2, "lending/S-1", "完成", "--note", "第一行\n第二行", fragment="不能换行")

    # 「挡住」要有备注
    def test_blocking_a_scenario_needs_a_note(self):
        self.assert_rejected(2, "lending/S-5", "挡住", fragment="--note")

    def test_blocking_a_scenario_that_already_has_a_note_is_fine(self):
        self.assertEqual(self.ws.run("set", "lending/S-4", "挡住").code, 0)
        self.assertEqual(self.ws.run("set", "lending/S-2", "挡住", "--note", "等 D-3").code, 0)

    def test_clearing_the_note_of_a_blocked_scenario_is_rejected(self):
        self.assert_rejected(2, "lending/S-4", "挡住", "--note", "", fragment="--note")

    def test_a_mainline_needs_no_note(self):
        self.assertEqual(self.ws.run("set", "lending/F-1", "语义定稿").code, 0)


class SetAndCheck(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)

    def test_json_contract(self):
        result = self.ws.run("set", "lending/S-2", "完成", "--json")
        data = result.json()
        self.assertEqual(result.code, 0)
        self.assertEqual((data["command"], data["ok"], data["status"], data["exit_code"]), ("set", True, "ok", 0))
        self.assertEqual(
            {k: data[k] for k in ("target", "module", "id", "kind", "value", "note", "changed", "row_created", "file_created", "file")},
            {
                "target": "lending/S-2",
                "module": "lending",
                "id": "lending-s2",
                "kind": "scenario",
                "value": "完成",
                "note": "",
                "changed": True,
                "row_created": False,
                "file_created": False,
                "file": LENDING_PROGRESS,
            },
        )
        self.assertEqual(data["previous"], {"value": "进行中", "note": ""})
        self.assertEqual(data["errors"], [])
        self.assertTrue(any("check" in step for step in data["next"]))

    def test_json_for_a_mainline_and_a_new_row(self):
        data = self.ws.run("set", "catalog/F-2", "语义定稿", "--json").json()
        self.assertEqual((data["kind"], data["id"], data["row_created"]), ("mainline", "catalog-f2", True))
        self.assertEqual(data["previous"], {"value": "提出", "note": ""})

    def test_json_on_rejection_has_the_error_and_nothing_else_on_stdout(self):
        result = self.ws.run("set", "lending/S-9", "完成", "--json")
        data = result.json()
        self.assertEqual((result.code, data["status"], data["exit_code"]), (1, "error", 1))
        self.assertEqual(data["errors"][0]["code"], "unknown-id")

    def test_usage_error_in_json_mode(self):
        result = self.ws.run("set", "lending/S-1", "做完了", "--json")
        data = result.json()
        self.assertEqual((result.code, data["status"], data["exit_code"]), (2, "error", 2))
        self.assertEqual(data["errors"][0]["code"], "usage")

    def test_set_then_check_passes_for_a_consistent_change(self):
        self.assertEqual(self.ws.run("set", "lending/S-5", "完成").code, 0)
        self.assertEqual(self.ws.run("set", "lending/S-2", "完成").code, 0)
        self.assertEqual(self.ws.run("set", "lending/F-1", "验收通过").code, 0)
        self.assertEqual(self.ws.run("check").code, 0)

    def test_set_does_not_judge_consistency_check_does(self):
        # 主线推到「验收通过」，但 S-2 还在进行中：set 照写，check 报不一致
        self.assertEqual(self.ws.run("set", "lending/F-1", "验收通过").code, 0)
        result = self.ws.run("check", "--json")
        self.assertEqual(result.code, 3)
        self.assertEqual(result.json()["inconsistencies"][0]["code"], "stage-scenarios-unfinished")

    def test_semantics_option(self):
        self.ws.write("other/lending/02-scenarios.md", "# 借阅：场景\n## F-1 借书\n### S-1 甲\n")
        result = self.ws.run("set", "lending/S-1", "完成", "--semantics", "other")
        self.assertEqual(result.code, 0, result.err)
        self.assertTrue(self.ws.exists("other/lending/progress.md"))
        self.assertIn("| S-1 | 完成 | |", self.ws.read("other/lending/progress.md"))


if __name__ == "__main__":
    unittest.main()
