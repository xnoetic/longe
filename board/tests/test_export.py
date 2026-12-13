"""export：生成的 vibe-map JSON 和语义包的对应关系，确定性，写文件。"""

from __future__ import annotations

import json
import os
import unittest
from pathlib import Path
from unittest import mock

from support import (
    LENDING_PROGRESS,
    LENDING_SCENARIOS,
    MILESTONES,
    Workspace,
    board,
    by_id,
    chdir,
    codes,
    template,
)

OUT = "out/vibe-map.json"
LIB_DOCS = "semantics/lending/02-scenarios.md"


def export(ws: Workspace, *extra: str):
    """跑 export，返回（结果，生成的 JSON）。"""
    result = ws.run("export", "--out", OUT, *extra)
    data = json.loads(ws.read(OUT)) if ws.exists(OUT) else None
    return result, data


class ExportMapping(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)
        result, self.state = export(self.ws)
        self.assertEqual(result.code, 0, result.err)

    def test_top_level_keys(self):
        self.assertEqual(list(self.state), ["config", "project", "releases", "goals", "tasks"])

    def test_modules_become_products(self):
        self.assertEqual(
            self.state["config"]["products"],
            [
                {"key": "catalog", "label": {"en": "catalog", "zh": "馆藏"}},
                {"key": "lending", "label": {"en": "lending", "zh": "借阅"}},
            ],
        )

    def test_config_is_the_template_with_the_products_replaced(self):
        expected = template()
        expected["products"] = self.state["config"]["products"]
        self.assertEqual(self.state["config"], expected)

    def test_milestones_become_releases(self):
        self.assertEqual(
            self.state["releases"],
            [
                {"key": "M1", "label": {"en": "M1", "zh": "借还主流程"}, "target": "2027-01-31", "status": "open"},
                {"key": "M2", "label": {"en": "M2", "zh": "逾期与罚款"}, "status": "planned"},
            ],
        )

    def test_milestone_statuses_map(self):
        for zh, en in (("计划中", "planned"), ("进行中", "open"), ("已关闭", "closed")):
            with self.subTest(zh=zh):
                ws = Workspace(self)
                ws.replace(MILESTONES, "| M2 | 逾期与罚款 | | 计划中 |", f"| M2 | 逾期与罚款 | 2027-03-31 | {zh} |")
                _, state = export(ws)
                self.assertEqual(state["releases"][1]["status"], en)
                self.assertEqual(state["releases"][1]["target"], "2027-03-31")

    def test_mainlines_become_goals_in_module_then_file_order(self):
        self.assertEqual(
            [g["id"] for g in self.state["goals"]],
            ["catalog-f1", "catalog-f2", "lending-f1", "lending-f2", "lending-f3"],
        )

    def test_goal_fields(self):
        self.assertEqual(
            by_id(self.state["goals"], "lending-f1"),
            {
                "id": "lending-f1",
                "title": "借书",
                "description": "",
                "deps": ["lending-f2", "catalog-f1"],
                "closure": "scoped",
                "formal": "none",
                "product": "lending",
                "milestone": "M1",
                "issue_count": 0,
                "focus": False,
                "archived": False,
                "promoted_at": {},
                "regression_testable": False,
                "tests": [],
                "docs": [LIB_DOCS],
            },
        )

    def test_the_mainline_note_becomes_the_description(self):
        self.assertEqual(by_id(self.state["goals"], "lending-f3")["description"], "等馆藏的 F-1")

    def test_dependencies_are_mapped_to_goal_ids(self):
        self.assertEqual(by_id(self.state["goals"], "lending-f3")["deps"], ["lending-f1"])
        self.assertEqual(by_id(self.state["goals"], "catalog-f2")["deps"], ["catalog-f1"])
        self.assertEqual(by_id(self.state["goals"], "catalog-f1")["deps"], [])

    def test_scenarios_become_tasks_in_module_then_file_order(self):
        self.assertEqual(
            [t["id"] for t in self.state["tasks"]],
            ["catalog-s1", "catalog-s2", "catalog-s3", "lending-s1", "lending-s2", "lending-s3", "lending-s4", "lending-s5"],
        )

    def test_task_fields(self):
        self.assertEqual(
            by_id(self.state["tasks"], "lending-s4"),
            {
                "id": "lending-s4",
                "goal": "lending-f3",
                "title": "读者按期还书",
                "status": "blocked",
                "deps": [],
                "notes": "等裁定 D-12",
                "regression_testable": False,
                "tests": [],
                "docs": [LIB_DOCS],
            },
        )

    def test_a_task_points_at_its_own_mainline(self):
        self.assertEqual(by_id(self.state["tasks"], "lending-s3")["goal"], "lending-f2")
        self.assertEqual(by_id(self.state["tasks"], "catalog-s3")["goal"], "catalog-f2")

    def test_defaults_for_what_progress_does_not_mention(self):
        self.assertEqual(by_id(self.state["goals"], "catalog-f2")["closure"], "seed")
        self.assertEqual(by_id(self.state["tasks"], "lending-s5")["status"], "todo")
        self.assertEqual(by_id(self.state["tasks"], "lending-s5")["notes"], "")

    def test_project_name(self):
        self.assertEqual(self.state["project"], {"name": "看板", "description": ""})
        _, named = export(self.ws, "--name", "图书馆")
        self.assertEqual(named["project"]["name"], "图书馆")


class ExportStageAndStatusMaps(unittest.TestCase):
    def test_the_six_stages_map_to_the_six_closure_keys(self):
        ws = Workspace(self, library=False)
        scenario = "# 借阅：场景\n" + "".join(f"## F-{i} 主线{i}\n" for i in range(1, 7))
        progress = "## 主线\n\n| 主线 | 阶段 | 备注 |\n| --- | --- | --- |\n" + "".join(
            f"| F-{i} | {name} | |\n" for i, name in enumerate(board.STAGES, 1)
        )
        ws.write("semantics/lending/02-scenarios.md", scenario)
        ws.write("semantics/lending/progress.md", progress)
        result, state = export(ws)
        self.assertEqual(result.code, 0, result.err)
        self.assertEqual(
            [g["closure"] for g in state["goals"]], ["seed", "obligation", "scoped", "public", "bridged", "mature"]
        )

    def test_the_four_statuses_map_to_the_four_task_statuses(self):
        ws = Workspace(self, library=False)
        scenario = "# 借阅：场景\n## F-1 借书\n" + "".join(f"### S-{i} 场景{i}\n" for i in range(1, 5))
        progress = "## 场景\n\n| 场景 | 状态 | 备注 |\n| --- | --- | --- |\n" + "".join(
            f"| S-{i} | {name} | {'等人' if name == '挡住' else ''} |\n" for i, name in enumerate(board.STATUSES, 1)
        )
        ws.write("semantics/lending/02-scenarios.md", scenario)
        ws.write("semantics/lending/progress.md", progress)
        _, state = export(ws)
        self.assertEqual([t["status"] for t in state["tasks"]], ["todo", "in-progress", "blocked", "done"])
        self.assertEqual([t["notes"] for t in state["tasks"]], ["", "", "等人", ""])


class ExportOptionalParts(unittest.TestCase):
    def test_no_milestones_file_means_no_releases_and_goals_without_milestone(self):
        ws = Workspace(self, library=False)
        ws.write("semantics/lending/02-scenarios.md", "# 借阅：场景\n## F-1 借书\n### S-1 甲\n")
        result, state = export(ws)
        self.assertEqual(result.code, 0, result.err)
        self.assertNotIn("releases", state)
        self.assertNotIn("milestone", state["goals"][0])

    def test_closed_milestone_without_target(self):
        ws = Workspace(self)
        ws.replace(MILESTONES, "| M2 | 逾期与罚款 | | 计划中 |", "| M2 | 逾期与罚款 | | 已关闭 |")
        _, state = export(ws)
        self.assertEqual(state["releases"][1], {"key": "M2", "label": {"en": "M2", "zh": "逾期与罚款"}, "status": "closed"})

    def test_dependencies_listed_twice_become_one(self):
        ws = Workspace(self)
        ws.replace(LENDING_SCENARIOS, "依赖：F-2, catalog/F-1", "依赖：F-2, catalog/F-1, F-2")
        _, state = export(ws)
        self.assertEqual(by_id(state["goals"], "lending-f1")["deps"], ["lending-f2", "catalog-f1"])

    def test_a_mainline_without_a_milestone_has_no_milestone_key(self):
        ws = Workspace(self)
        ws.replace(LENDING_SCENARIOS, "里程碑：M1\n依赖：F-2, catalog/F-1", "依赖：F-2, catalog/F-1")
        _, state = export(ws)
        self.assertNotIn("milestone", by_id(state["goals"], "lending-f1"))
        self.assertEqual(by_id(state["goals"], "lending-f2")["milestone"], "M1")

    def test_a_pipe_or_quote_in_a_note_comes_through_unchanged(self):
        ws = Workspace(self)
        ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | 等裁定 D-12 |", '| S-4 | 挡住 | 等 A \\| B，说"好" |')
        _, state = export(ws)
        self.assertEqual(by_id(state["tasks"], "lending-s4")["notes"], '等 A | B，说"好"')


class ExportIsDeterministic(unittest.TestCase):
    def test_same_input_twice_gives_identical_bytes(self):
        ws = Workspace(self)
        ws.run("export", "--out", "a.json")
        ws.run("export", "--out", "b.json")
        self.assertEqual(ws.path("a.json").read_bytes(), ws.path("b.json").read_bytes())

    def test_the_builder_is_a_pure_function_of_its_input(self):
        ws = Workspace(self)
        with chdir(ws.root):
            loaded = board.load_board(Path("semantics"))
            first = board.state_text(board.build_vmap_state(loaded, project_name="看板"))
            second = board.state_text(board.build_vmap_state(loaded, project_name="看板"))
            reloaded = board.load_board(Path("semantics"))
            third = board.state_text(board.build_vmap_state(reloaded, project_name="看板"))
        self.assertEqual(first, second)
        self.assertEqual(first, third)

    def test_two_checkouts_in_different_directories_give_identical_bytes(self):
        one, two = Workspace(self), Workspace(self)
        one.run("export", "--out", "x.json")
        two.run("export", "--out", "x.json")
        self.assertEqual(one.path("x.json").read_bytes(), two.path("x.json").read_bytes())

    def test_the_file_is_utf8_json_with_a_final_newline(self):
        ws = Workspace(self)
        ws.run("export", "--out", "x.json")
        raw = ws.path("x.json").read_bytes()
        self.assertTrue(raw.endswith(b"}\n"))
        text = raw.decode("utf-8")
        self.assertIn("借书", text)  # 不转义成 \uXXXX
        self.assertEqual(json.loads(text)["project"]["name"], "看板")

    def test_changing_progress_changes_the_output(self):
        ws = Workspace(self)
        ws.run("export", "--out", "a.json")
        ws.run("set", "lending/S-2", "完成")
        ws.run("export", "--out", "b.json")
        self.assertNotEqual(ws.path("a.json").read_bytes(), ws.path("b.json").read_bytes())
        self.assertEqual(by_id(json.loads(ws.read("b.json"))["tasks"], "lending-s2")["status"], "done")


class ExportCommand(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)

    def test_writes_only_the_out_file_and_creates_its_directory(self):
        before = self.ws.files()
        result = self.ws.run("export", "--out", "deep/er/vibe-map.json")
        self.assertEqual(result.code, 0, result.err)
        after = self.ws.files()
        self.assertEqual(set(after) - set(before), {"deep/er/vibe-map.json"})
        self.assertEqual({k: v for k, v in after.items() if k in before}, before)
        self.assertFalse(self.ws.exists(".vmap"))

    def test_json_contract(self):
        result = self.ws.run("export", "--out", OUT, "--json")
        data = result.json()
        self.assertEqual((data["command"], data["ok"], data["status"], data["exit_code"]), ("export", True, "ok", 0))
        self.assertEqual((data["out"], data["semantics"]), (OUT, "semantics"))
        self.assertEqual(data["bytes"], len(self.ws.path(OUT).read_bytes()))
        self.assertEqual((data["errors"], data["warnings"]), ([], []))

    def test_format_errors_exit_1_and_write_nothing(self):
        self.ws.replace(LENDING_PROGRESS, "| S-2 | 进行中 | |", "| S-2 | 做完了 | |")
        result = self.ws.run("export", "--out", OUT)
        self.assertEqual(result.code, 1)
        self.assertFalse(self.ws.exists(OUT))

    def test_an_unknown_milestone_would_dangle_so_it_exits_1(self):
        self.ws.replace(LENDING_SCENARIOS, "里程碑：M2", "里程碑：M9")
        result = self.ws.run("export", "--out", OUT, "--json")
        data = result.json()
        self.assertEqual(result.code, 1)
        self.assertEqual(codes(data["errors"]), ["unknown-milestone"])
        self.assertFalse(self.ws.exists(OUT))

    def test_an_unknown_dependency_would_dangle_so_it_exits_1(self):
        self.ws.replace(LENDING_SCENARIOS, "依赖：F-2, catalog/F-1", "依赖：F-2, catalog/F-9")
        result = self.ws.run("export", "--out", OUT, "--json")
        self.assertEqual(result.code, 1)
        self.assertEqual(codes(result.json()["errors"]), ["unknown-dependency"])
        self.assertFalse(self.ws.exists(OUT))

    def test_other_inconsistencies_are_warnings_and_the_file_is_still_written(self):
        self.ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | 等裁定 D-12 |", "| S-4 | 挡住 | |")
        result = self.ws.run("export", "--out", OUT, "--json")
        data = result.json()
        self.assertEqual(result.code, 0, result.err)
        self.assertEqual(codes(data["warnings"]), ["blocked-without-note"])
        self.assertIn("警告：", result.err)
        self.assertTrue(self.ws.exists(OUT))

    def test_a_progress_row_for_a_missing_scenario_is_a_warning_and_is_left_out(self):
        self.ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | 等裁定 D-12 |", "| S-4 | 挡住 | 等裁定 D-12 |\n| S-9 | 完成 | |")
        result, state = export(self.ws)
        self.assertEqual(result.code, 0)
        self.assertNotIn("lending-s9", [t["id"] for t in state["tasks"]])

    def test_export_does_not_need_vmap(self):
        # 没有 VMAP_BIN，PATH 也指向一个空目录
        empty = self.ws.path("empty-bin")
        empty.mkdir()
        env = {k: v for k, v in os.environ.items() if k != "VMAP_BIN"}
        env["PATH"] = str(empty)
        with mock.patch.dict(os.environ, env, clear=True):
            self.assertEqual(self.ws.run("export", "--out", OUT).code, 0)


if __name__ == "__main__":
    unittest.main()
