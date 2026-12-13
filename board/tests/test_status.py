"""status：按里程碑分组的进度摘要；文字输出和 JSON 结构；筛选。"""

from __future__ import annotations

import unittest

from support import LENDING_PROGRESS, LENDING_SCENARIOS, MILESTONES, Workspace, codes, doc

M2_ROW = "| M2 | 逾期与罚款 | | 计划中 |"

FIXTURE_OUTPUT = doc(
    """
    进度：5 条主线，8 个场景
    阶段：提出 1，语义定稿 1，已实现 1，验收通过 1，形式化对拍通过 0，稳定 1

    M1 借还主流程（进行中，目标 2027-01-31）
      catalog/F-1 图书入库：稳定。场景 完成 2，挡住 0，进行中 0，未开始 0。
      lending/F-1 借书：已实现。场景 完成 1，挡住 0，进行中 1，未开始 0。
      lending/F-2 读者办证：验收通过。场景 完成 1，挡住 0，进行中 0，未开始 0。

    M2 逾期与罚款（计划中）
      catalog/F-2 馆藏盘点：提出。场景 完成 0，挡住 0，进行中 0，未开始 1。
      lending/F-3 还书和逾期：语义定稿。场景 完成 0，挡住 1，进行中 0，未开始 1。
        备注：等馆藏的 F-1
        挡住：S-4 读者按期还书：等裁定 D-12
    """
)


def refs(group) -> list[str]:
    return [m["ref"] for m in group["mainlines"]]


class StatusText(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)

    def test_full_output_for_the_fixture(self):
        result = self.ws.run("status")
        self.assertEqual(result.code, 0, result.err)
        self.assertEqual(result.out, FIXTURE_OUTPUT)
        self.assertEqual(result.err, "")

    def test_milestone_filter_in_text(self):
        result = self.ws.run("status", "--milestone", "M2")
        self.assertEqual(result.code, 0)
        self.assertIn("进度：2 条主线，3 个场景（只看里程碑 M2）", result.out)
        self.assertIn("lending/F-3", result.out)
        self.assertNotIn("M1 借还主流程", result.out)

    def test_module_filter_in_text(self):
        result = self.ws.run("status", "--module", "catalog")
        self.assertIn("（只看模块 catalog）", result.out)
        self.assertIn("catalog/F-1", result.out)
        self.assertNotIn("lending/", result.out)

    def test_both_filters_together(self):
        result = self.ws.run("status", "--milestone", "M1", "--module", "lending")
        self.assertIn("进度：2 条主线", result.out)
        self.assertIn("（只看里程碑 M1、模块 lending）", result.out)
        self.assertNotIn("catalog/", result.out)

    def test_mainline_without_scenarios_says_so(self):
        self.ws.replace(LENDING_SCENARIOS, "## F-2 读者办证", "## F-4 空主线\n\n## F-2 读者办证")
        result = self.ws.run("status", "--module", "lending")
        self.assertIn("lending/F-4 空主线：提出。没有场景。", result.out)

    def test_status_writes_nothing(self):
        before = self.ws.files()
        self.ws.run("status")
        self.ws.run("status", "--json")
        self.assertEqual(self.ws.files(), before)


class StatusJson(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)
        self.result = self.ws.run("status", "--json")
        self.data = self.result.json()

    def test_envelope(self):
        self.assertEqual(self.result.code, 0)
        data = self.data
        self.assertEqual((data["command"], data["ok"], data["status"], data["exit_code"]), ("status", True, "ok", 0))
        self.assertEqual(data["semantics"], "semantics")
        self.assertEqual(data["filter"], {"milestone": None, "module": None})
        self.assertEqual((data["errors"], data["inconsistencies"], data["warnings"]), ([], [], []))
        self.assertEqual(set(data), {
            "command", "ok", "status", "exit_code", "semantics", "filter", "totals",
            "milestones", "no_milestone", "errors", "inconsistencies", "warnings", "next",
        })

    def test_stdout_is_only_json_and_the_text_goes_to_stderr(self):
        self.assertEqual(self.result.err, FIXTURE_OUTPUT)

    def test_totals(self):
        totals = self.data["totals"]
        self.assertEqual((totals["mainlines"], totals["scenarios"]), (5, 8))
        self.assertEqual(
            totals["stages"],
            {"提出": 1, "语义定稿": 1, "已实现": 1, "验收通过": 1, "形式化对拍通过": 0, "稳定": 1},
        )
        self.assertEqual(totals["scenario_status"], {"未开始": 2, "进行中": 1, "挡住": 1, "完成": 4})

    def test_milestone_groups_follow_the_milestones_file(self):
        groups = self.data["milestones"]
        self.assertEqual([g["key"] for g in groups], ["M1", "M2"])
        m1, m2 = groups
        self.assertEqual(
            {k: m1[k] for k in ("key", "name", "target", "status", "defined")},
            {"key": "M1", "name": "借还主流程", "target": "2027-01-31", "status": "进行中", "defined": True},
        )
        self.assertEqual((m2["target"], m2["status"]), (None, "计划中"))
        self.assertEqual(refs(m1), ["catalog/F-1", "lending/F-1", "lending/F-2"])
        self.assertEqual(refs(m2), ["catalog/F-2", "lending/F-3"])
        self.assertEqual(self.data["no_milestone"], [])

    def test_mainline_entry(self):
        f3 = self.data["milestones"][1]["mainlines"][1]
        self.assertEqual(
            {k: f3[k] for k in ("id", "ref", "module", "num", "title", "milestone", "stage", "note", "deps")},
            {
                "id": "lending-f3",
                "ref": "lending/F-3",
                "module": "lending",
                "num": 3,
                "title": "还书和逾期",
                "milestone": "M2",
                "stage": "语义定稿",
                "note": "等馆藏的 F-1",
                "deps": ["lending-f1"],
            },
        )
        self.assertEqual(f3["scenario_counts"], {"未开始": 1, "进行中": 0, "挡住": 1, "完成": 0})
        self.assertEqual(
            f3["blocked"],
            [{"id": "lending-s4", "ref": "lending/S-4", "num": 4, "title": "读者按期还书", "note": "等裁定 D-12"}],
        )
        self.assertEqual(
            [(s["ref"], s["status"], s["note"]) for s in f3["scenarios"]],
            [("lending/S-4", "挡住", "等裁定 D-12"), ("lending/S-5", "未开始", "")],
        )

    def test_dependencies_are_goal_ids_across_modules(self):
        f1 = self.data["milestones"][0]["mainlines"][1]
        self.assertEqual((f1["ref"], f1["deps"]), ("lending/F-1", ["lending-f2", "catalog-f1"]))

    def test_defaults_show_up_for_what_is_not_written(self):
        catalog_f2 = self.data["milestones"][1]["mainlines"][0]
        self.assertEqual((catalog_f2["stage"], catalog_f2["scenarios"][0]["status"]), ("提出", "未开始"))


class StatusFilters(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)

    def status(self, *argv: str):
        result = self.ws.run("status", "--json", *argv)
        self.assertEqual(result.code, 0, result.err)
        return result.json()

    def test_milestone_filter(self):
        data = self.status("--milestone", "M2")
        self.assertEqual(data["filter"], {"milestone": "M2", "module": None})
        self.assertEqual([g["key"] for g in data["milestones"]], ["M2"])
        self.assertEqual(refs(data["milestones"][0]), ["catalog/F-2", "lending/F-3"])
        self.assertEqual(data["totals"]["mainlines"], 2)
        self.assertEqual(data["no_milestone"], [])

    def test_module_filter(self):
        data = self.status("--module", "lending")
        self.assertEqual([refs(g) for g in data["milestones"]], [["lending/F-1", "lending/F-2"], ["lending/F-3"]])
        self.assertEqual((data["totals"]["mainlines"], data["totals"]["scenarios"]), (3, 5))

    def test_both_filters(self):
        data = self.status("--milestone", "M1", "--module", "lending")
        self.assertEqual([refs(g) for g in data["milestones"]], [["lending/F-1", "lending/F-2"]])

    def test_both_filters_on_the_other_module(self):
        data = self.status("--milestone", "M2", "--module", "catalog")
        self.assertEqual([refs(g) for g in data["milestones"]], [["catalog/F-2"]])

    def test_unknown_milestone_exits_1(self):
        result = self.ws.run("status", "--milestone", "M9")
        self.assertEqual(result.code, 1)
        self.assertIn("没有里程碑 M9", result.err)
        self.assertIn("M1、M2", result.err)

    def test_unknown_module_exits_1(self):
        result = self.ws.run("status", "--module", "ghost")
        self.assertEqual(result.code, 1)
        self.assertIn("没有模块 ghost", result.err)
        self.assertIn("catalog、lending", result.err)

    def test_a_milestone_with_no_mainline_is_listed_unless_a_module_filter_hides_it(self):
        self.ws.replace(MILESTONES, M2_ROW, M2_ROW + "\n| M3 | 预约 | | 计划中 |")
        self.assertEqual([g["key"] for g in self.status()["milestones"]], ["M1", "M2", "M3"])
        self.assertEqual([g["key"] for g in self.status("--module", "lending")["milestones"]], ["M1", "M2"])
        only = self.status("--milestone", "M3")
        self.assertEqual([(g["key"], g["mainlines"]) for g in only["milestones"]], [("M3", [])])
        text = self.ws.run("status", "--milestone", "M3").out
        self.assertIn("M3 预约（计划中）", text)
        self.assertIn("没有主线", text)

    def test_mainlines_without_a_milestone_are_listed_apart(self):
        self.ws.replace(LENDING_SCENARIOS, "## F-2 读者办证", "## F-4 预约\n\n### S-6 读者预约\n\n## F-2 读者办证")
        data = self.status()
        self.assertEqual([m["ref"] for m in data["no_milestone"]], ["lending/F-4"])
        self.assertIsNone(data["no_milestone"][0]["milestone"])
        text = self.ws.run("status").out
        self.assertIn("\n未归入里程碑\n  lending/F-4 预约：提出。", text)
        self.assertEqual(self.status("--milestone", "M1")["no_milestone"], [])

    def test_a_milestone_named_by_a_mainline_but_missing_from_the_file(self):
        self.ws.replace(MILESTONES, M2_ROW, "")
        result = self.ws.run("status", "--json")
        data = result.json()
        self.assertEqual(result.code, 0)  # status 照样列出来，不一致作为警告
        self.assertEqual([g["key"] for g in data["milestones"]], ["M1", "M2"])
        m2 = data["milestones"][1]
        self.assertEqual((m2["defined"], m2["name"], m2["status"]), (False, None, None))
        self.assertEqual(codes(data["warnings"]), ["unknown-milestone", "unknown-milestone"])
        self.assertIn("警告：", result.err)
        self.assertIn("M2（milestones.md 里没有这个里程碑）", result.err)
        self.assertEqual(self.status("--milestone", "M2")["milestones"][0]["key"], "M2")


class StatusWithProblems(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)

    def test_inconsistencies_are_warnings_and_do_not_change_the_exit_code(self):
        self.ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | 等裁定 D-12 |", "| S-4 | 挡住 | |")
        result = self.ws.run("status")
        self.assertEqual(result.code, 0)
        self.assertIn("警告：", result.err)
        self.assertIn("lending/S-4", result.err)
        self.assertIn("挡住：S-4 读者按期还书：", result.out)  # 备注是空的，照列

    def test_format_errors_exit_1(self):
        self.ws.replace(LENDING_PROGRESS, "| S-2 | 进行中 | |", "| S-2 | 做完了 | |")
        result = self.ws.run("status")
        self.assertEqual(result.code, 1)
        self.assertIn(f"{LENDING_PROGRESS}:16:", result.err)
        self.assertEqual(result.out, "")

    def test_missing_semantics_directory_exits_1(self):
        self.assertEqual(self.ws.run("status", "--semantics", "nope").code, 1)

    def test_no_progress_and_no_milestones_files_at_all(self):
        ws = Workspace(self, library=False)
        ws.write("semantics/lending/02-scenarios.md", "# 借阅：场景\n## F-1 借书\n### S-1 甲\n### S-2 乙\n")
        result = ws.run("status", "--json")
        data = result.json()
        self.assertEqual(result.code, 0, result.err)
        self.assertEqual(data["milestones"], [])
        self.assertEqual([m["stage"] for m in data["no_milestone"]], ["提出"])
        self.assertEqual(data["no_milestone"][0]["scenario_counts"], {"未开始": 2, "进行中": 0, "挡住": 0, "完成": 0})


if __name__ == "__main__":
    unittest.main()
