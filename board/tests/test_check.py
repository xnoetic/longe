"""check：一致的看板、每一种格式错误（退出 1）、每一条不一致规则（退出 3）。"""

from __future__ import annotations

import re
import unittest

from support import (
    CATALOG_PROGRESS,
    CATALOG_SCENARIOS,
    LENDING_PROGRESS,
    LENDING_SCENARIOS,
    MILESTONES,
    Workspace,
    codes,
)


def line_of(ws: Workspace, rel: str, text: str) -> int:
    """文件里第一行等于 text 的行号（从 1 数）。"""
    for no, line in enumerate(ws.read(rel).split("\n"), 1):
        if line.strip() == text.strip():
            return no
    raise AssertionError(f"{rel} 里没有这一行：{text}")


F1_ROW = "| F-1 | 已实现 | |"
S2_ROW = "| S-2 | 进行中 | |"
S4_ROW = "| S-4 | 挡住 | 等裁定 D-12 |"
M1_ROW = "| M1 | 借还主流程 | 2027-01-31 | 进行中 |"


class CheckPasses(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)

    def test_fixture_is_consistent(self):
        result = self.ws.run("check")
        self.assertEqual(result.code, 0, result.err + result.out)
        self.assertIn("一致", result.out)
        self.assertIn("2 个模块，5 条主线，8 个场景，2 个里程碑", result.out)

    def test_json_contract(self):
        result = self.ws.run("check", "--json")
        data = result.json()
        self.assertEqual(result.code, 0)
        self.assertEqual(data["command"], "check")
        self.assertEqual((data["ok"], data["status"], data["exit_code"]), (True, "ok", 0))
        self.assertEqual(data["modules"], ["catalog", "lending"])
        self.assertEqual(data["counts"], {"modules": 2, "mainlines": 5, "scenarios": 8, "milestones": 2})
        self.assertEqual((data["errors"], data["inconsistencies"], data["warnings"]), ([], [], []))

    def test_check_writes_nothing(self):
        before = self.ws.files()
        self.ws.run("check")
        self.assertEqual(self.ws.files(), before)

    def test_progress_file_missing_means_all_defaults(self):
        self.ws.remove(LENDING_PROGRESS)
        self.ws.remove(CATALOG_PROGRESS)
        self.assertEqual(self.ws.run("check").code, 0)

    def test_milestones_file_missing_is_fine_when_no_mainline_names_one(self):
        self.ws.remove(MILESTONES)
        for rel in (LENDING_SCENARIOS, CATALOG_SCENARIOS):
            self.ws.write(rel, re.sub(r"^里程碑：.*\n", "", self.ws.read(rel), flags=re.M))
        result = self.ws.run("check")
        self.assertEqual(result.code, 0, result.err + result.out)

    def test_closed_milestone_is_fine_when_every_mainline_passed_acceptance(self):
        self.ws.replace(MILESTONES, M1_ROW, M1_ROW.replace("进行中", "已关闭"))
        self.ws.replace(LENDING_PROGRESS, F1_ROW, "| F-1 | 验收通过 | |")
        self.ws.replace(LENDING_PROGRESS, S2_ROW, "| S-2 | 完成 | |")
        result = self.ws.run("check")
        self.assertEqual(result.code, 0, result.err + result.out)

    def test_mainline_without_scenarios_may_reach_any_stage(self):
        self.ws.replace(LENDING_SCENARIOS, "## F-2 读者办证", "## F-4 空主线\n\n## F-2 读者办证")
        self.ws.replace(LENDING_PROGRESS, F1_ROW, F1_ROW + "\n| F-4 | 稳定 | |")
        self.assertEqual(self.ws.run("check").code, 0)

    def test_scenarios_may_be_unfinished_before_acceptance(self):
        # 夹具里 lending F-1 在「已实现」，S-2 还在进行中，F-3 的 S-4 被挡住：都不算错
        self.assertEqual(self.ws.run("check").code, 0)

    def test_blocked_with_a_note_is_fine(self):
        self.assertIn("等裁定 D-12", self.ws.read(LENDING_PROGRESS))
        self.assertEqual(self.ws.run("check").code, 0)


class CheckFormatErrors(unittest.TestCase):
    """格式错误：退出 1，一次列全，带文件和行号。"""

    def setUp(self):
        self.ws = Workspace(self)

    def run_check(self):
        result = self.ws.run("check", "--json")
        return result, result.json()

    def test_errors_in_every_kind_of_file_are_listed_together(self):
        self.ws.replace(LENDING_SCENARIOS, "# 借阅：场景", "# 借阅")
        self.ws.replace(LENDING_PROGRESS, F1_ROW, "| F-1 | 已完成 | |")
        self.ws.replace(CATALOG_PROGRESS, "| S-2 | 完成 | |", "| S-2 | 完成 | |\n| S-1 | 完成 | |")
        self.ws.replace(MILESTONES, "| M2 | 逾期与罚款 | | 计划中 |", "| M2 | 逾期与罚款 | 明天 | 计划中 |")
        result, data = self.run_check()
        self.assertEqual(result.code, 1)
        self.assertEqual((data["ok"], data["status"], data["exit_code"]), (False, "error", 1))
        self.assertEqual(
            [(e["path"], e["line"]) for e in data["errors"]],
            [  # 按文件路径排序：02-scenarios.md 排在 progress.md 前面
                (CATALOG_PROGRESS, 15),
                (LENDING_SCENARIOS, 1),
                (LENDING_PROGRESS, 7),
                (MILESTONES, 6),
            ],
        )
        self.assertEqual(set(codes(data["errors"])), {"format"})
        self.assertIn(f"{LENDING_PROGRESS}:7:", result.err)

    def test_format_errors_hide_the_consistency_findings(self):
        self.ws.replace(LENDING_PROGRESS, S4_ROW, "| S-4 | 挡住 | |")  # 本来是一条不一致
        self.ws.replace(MILESTONES, "| M2 | 逾期与罚款 | | 计划中 |", "| M2 | 逾期与罚款 | | 搁置 |")
        result, data = self.run_check()
        self.assertEqual(result.code, 1)
        self.assertEqual(data["inconsistencies"], [])

    def test_scenario_file_format_errors_exit_1(self):
        self.ws.replace(LENDING_SCENARIOS, "### S-2 借阅数已满时借书被拒", "### S-1 借阅数已满时借书被拒")
        result, data = self.run_check()
        self.assertEqual(result.code, 1)
        self.assertIn("S-1 重复", data["errors"][0]["message"])

    def test_dependency_cycle_is_a_format_error(self):
        self.ws.replace(LENDING_SCENARIOS, "## F-2 读者办证\n里程碑：M1", "## F-2 读者办证\n里程碑：M1\n依赖：F-1")
        result, data = self.run_check()
        self.assertEqual(result.code, 1)
        self.assertEqual(codes(data["errors"]), ["dependency-cycle"])

    def test_progress_table_errors_exit_1(self):
        cases = {
            "缺列": ("| 主线 | 阶段 | 备注 |", "| 主线 | 阶段 |"),
            "阶段名不认识": (F1_ROW, "| F-1 | 做完了 | |"),
            "状态名不认识": (S2_ROW, "| S-2 | 做完了 | |"),
            "同一编号两行": (S2_ROW, S2_ROW + "\n" + S2_ROW),
            "主线表里写了场景编号": (F1_ROW, "| S-1 | 已实现 | |"),
            "场景表里写了主线编号": (S2_ROW, "| F-1 | 进行中 | |"),
        }
        for name, (old, new) in cases.items():
            with self.subTest(name):
                ws = Workspace(self)
                ws.replace(LENDING_PROGRESS, old, new)
                result = ws.run("check")
                self.assertEqual(result.code, 1, result.err)
                self.assertIn(LENDING_PROGRESS, result.err)

    def test_milestone_table_errors_exit_1(self):
        cases = {
            "缺列": ("| 键 | 名字 | 目标日期 | 状态 |", "| 键 | 名字 | 状态 |"),
            "状态不认识": (M1_ROW, "| M1 | 借还主流程 | 2027-01-31 | 开着 |"),
            "键含空白": (M1_ROW, "| M 1 | 借还主流程 | 2027-01-31 | 进行中 |"),
            "键重复": (M1_ROW, M1_ROW + "\n" + M1_ROW),
            "日期格式不对": (M1_ROW, "| M1 | 借还主流程 | 2027/01/31 | 进行中 |"),
        }
        for name, (old, new) in cases.items():
            with self.subTest(name):
                ws = Workspace(self)
                ws.replace(MILESTONES, old, new)
                result = ws.run("check")
                self.assertEqual(result.code, 1, result.err)
                self.assertIn(MILESTONES, result.err)

    def test_missing_semantics_directory_exits_1(self):
        result = self.ws.run("check", "--semantics", "nope")
        self.assertEqual(result.code, 1)
        self.assertIn("不存在", result.err)


class CheckInconsistencies(unittest.TestCase):
    """不一致：退出 3，每条规则各一个用例。"""

    def setUp(self):
        self.ws = Workspace(self)

    def check(self, expect_code: int = 3):
        result = self.ws.run("check", "--json")
        self.assertEqual(result.code, expect_code, result.err + result.out)
        return result, result.json()

    def assert_single(self, code: str, path: str, line: int, *fragments: str):
        result, data = self.check()
        self.assertEqual(data["errors"], [])
        self.assertEqual(codes(data["inconsistencies"]), [code], data["inconsistencies"])
        found = data["inconsistencies"][0]
        self.assertEqual((found["path"], found["line"]), (path, line))
        for fragment in fragments:
            self.assertIn(fragment, found["message"])
        self.assertEqual((data["ok"], data["status"], data["exit_code"]), (False, "drift", 3))
        return result, data

    # 进度表里有场景文件里没有的编号
    def test_progress_row_for_a_scenario_that_does_not_exist(self):
        self.ws.replace(LENDING_PROGRESS, S4_ROW, S4_ROW + "\n| S-9 | 完成 | |")
        self.assert_single(
            "unknown-progress-id", LENDING_PROGRESS, line_of(self.ws, LENDING_PROGRESS, "| S-9 | 完成 | |"), "S-9"
        )

    def test_progress_row_for_a_mainline_that_does_not_exist(self):
        self.ws.replace(LENDING_PROGRESS, "| F-3 | 语义定稿 | 等馆藏的 F-1 |", "| F-3 | 语义定稿 | 等馆藏的 F-1 |\n| F-9 | 提出 | |")
        self.assert_single(
            "unknown-progress-id", LENDING_PROGRESS, line_of(self.ws, LENDING_PROGRESS, "| F-9 | 提出 | |"), "F-9"
        )

    # 主线引用了 milestones.md 里没有的里程碑
    def test_mainline_names_a_milestone_that_is_not_in_the_table(self):
        self.ws.replace(LENDING_SCENARIOS, "里程碑：M2", "里程碑：M9")
        self.assert_single(
            "unknown-milestone",
            LENDING_SCENARIOS,
            line_of(self.ws, LENDING_SCENARIOS, "里程碑：M9"),
            "lending/F-3",
            "M9",
        )

    def test_mainline_names_a_milestone_but_the_file_is_missing(self):
        self.ws.remove(MILESTONES)
        result, data = self.check()
        self.assertEqual(set(codes(data["inconsistencies"])), {"unknown-milestone"})
        self.assertEqual(len(data["inconsistencies"]), 5)  # 五条主线都写了里程碑
        self.assertIn("不存在", data["inconsistencies"][0]["message"])

    # 里程碑「已关闭」但它下面有主线没到「验收通过」
    def test_closed_milestone_with_a_mainline_below_acceptance(self):
        self.ws.replace(MILESTONES, M1_ROW, M1_ROW.replace("进行中", "已关闭"))
        self.assert_single(
            "milestone-closed-unfinished",
            MILESTONES,
            line_of(self.ws, MILESTONES, M1_ROW.replace("进行中", "已关闭")),
            "M1",
            "lending/F-1",
            "已实现",
        )

    def test_closed_milestone_with_a_mainline_that_has_no_progress_row(self):
        self.ws.replace(MILESTONES, "| M2 | 逾期与罚款 | | 计划中 |", "| M2 | 逾期与罚款 | | 已关闭 |")
        result, data = self.check()
        self.assertEqual(set(codes(data["inconsistencies"])), {"milestone-closed-unfinished"})
        refs = " ".join(i["message"] for i in data["inconsistencies"])
        self.assertIn("catalog/F-2", refs)  # 没写进度，按默认的「提出」算
        self.assertIn("lending/F-3", refs)

    # 主线到了「验收通过」或更后，下面的场景都要「完成」
    def test_mainline_at_acceptance_or_later_with_unfinished_scenarios(self):
        for stage in ("验收通过", "形式化对拍通过", "稳定"):
            with self.subTest(stage=stage):
                ws = Workspace(self)
                ws.replace(LENDING_PROGRESS, F1_ROW, f"| F-1 | {stage} | |")
                result = ws.run("check", "--json")
                data = result.json()
                self.assertEqual(result.code, 3, result.err)
                self.assertEqual(codes(data["inconsistencies"]), ["stage-scenarios-unfinished"])
                found = data["inconsistencies"][0]
                self.assertEqual((found["path"], found["line"]), (LENDING_PROGRESS, line_of(ws, LENDING_PROGRESS, f"| F-1 | {stage} | |")))
                self.assertIn("S-2（进行中）", found["message"])
                self.assertNotIn("S-1", found["message"])  # 完成的不列

    def test_unfinished_scenarios_without_a_row_count_as_not_started(self):
        self.ws.replace(LENDING_PROGRESS, "| F-3 | 语义定稿 | 等馆藏的 F-1 |", "| F-3 | 验收通过 | |")
        result, data = self.check()
        self.assertEqual(codes(data["inconsistencies"]), ["stage-scenarios-unfinished"])
        message = data["inconsistencies"][0]["message"]
        self.assertIn("S-4（挡住）", message)
        self.assertIn("S-5（未开始）", message)

    # 场景是「挡住」但备注为空
    def test_blocked_scenario_without_a_note(self):
        self.ws.replace(LENDING_PROGRESS, S4_ROW, "| S-4 | 挡住 | |")
        self.assert_single(
            "blocked-without-note", LENDING_PROGRESS, line_of(self.ws, LENDING_PROGRESS, "| S-4 | 挡住 | |"), "lending/S-4"
        )

    def test_blocked_scenario_whose_note_is_only_spaces(self):
        self.ws.replace(LENDING_PROGRESS, S4_ROW, "| S-4 | 挡住 |    |")
        _, data = self.check()
        self.assertEqual(codes(data["inconsistencies"]), ["blocked-without-note"])

    # 依赖引用了不存在的主线
    def test_dependency_on_a_mainline_that_does_not_exist(self):
        self.ws.replace(LENDING_SCENARIOS, "依赖：F-2, catalog/F-1", "依赖：F-2, catalog/F-9")
        self.assert_single(
            "unknown-dependency",
            LENDING_SCENARIOS,
            line_of(self.ws, LENDING_SCENARIOS, "依赖：F-2, catalog/F-9"),
            "catalog",
            "F-9",
        )

    def test_dependency_on_a_module_that_does_not_exist(self):
        self.ws.replace(LENDING_SCENARIOS, "依赖：F-2, catalog/F-1", "依赖：F-2, ghost/F-1")
        self.assert_single(
            "unknown-dependency",
            LENDING_SCENARIOS,
            line_of(self.ws, LENDING_SCENARIOS, "依赖：F-2, ghost/F-1"),
            "ghost",
        )

    def test_dependency_on_a_mainline_in_the_same_module_that_does_not_exist(self):
        self.ws.replace(LENDING_SCENARIOS, "依赖：F-2, catalog/F-1", "依赖：F-7, catalog/F-1")
        self.assert_single(
            "unknown-dependency", LENDING_SCENARIOS, line_of(self.ws, LENDING_SCENARIOS, "依赖：F-7, catalog/F-1"), "F-7"
        )

    # 汇总
    def test_every_finding_is_listed_in_file_and_line_order(self):
        self.ws.replace(LENDING_PROGRESS, S4_ROW, "| S-4 | 挡住 | |\n| S-9 | 完成 | |")
        self.ws.replace(MILESTONES, M1_ROW, M1_ROW.replace("进行中", "已关闭"))
        self.ws.replace(LENDING_SCENARIOS, "依赖：F-2, catalog/F-1", "依赖：F-2, catalog/F-9")
        result, data = self.check()
        self.assertEqual(
            set(codes(data["inconsistencies"])),
            {"blocked-without-note", "unknown-progress-id", "milestone-closed-unfinished", "unknown-dependency"},
        )
        keys = [(i["path"], i["line"]) for i in data["inconsistencies"]]
        self.assertEqual(keys, sorted(keys))

    def test_human_output_lists_each_finding_with_file_and_line(self):
        self.ws.replace(LENDING_PROGRESS, S4_ROW, "| S-4 | 挡住 | |")
        result = self.ws.run("check")
        line = line_of(self.ws, LENDING_PROGRESS, "| S-4 | 挡住 | |")
        self.assertEqual(result.code, 3)
        self.assertIn("不一致：1 处", result.out)
        self.assertIn(f"  ! {LENDING_PROGRESS}:{line}: ", result.out)
        self.assertEqual(result.err, "")

    def test_fixing_the_finding_makes_check_pass_again(self):
        self.ws.replace(LENDING_PROGRESS, S4_ROW, "| S-4 | 挡住 | |")
        self.assertEqual(self.ws.run("check").code, 3)
        self.ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | |", S4_ROW)
        self.assertEqual(self.ws.run("check").code, 0)


if __name__ == "__main__":
    unittest.main()
