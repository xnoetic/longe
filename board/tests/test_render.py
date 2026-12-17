"""render：用假 vmap 检查脚本怎么调它——临时文件、工作目录、不在仓库里留任何东西。真 vmap 见 test_integration.py。"""

from __future__ import annotations

import json
import os
import shutil
import stat
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from support import (
    LENDING_PROGRESS,
    LENDING_SCENARIOS,
    MILESTONES,
    STUB_SOURCE,
    Workspace,
    codes,
    install_stub,
    read_log,
)

OUT = "site/board/index.html"


class RenderBase(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)
        self.tools = Path(tempfile.mkdtemp(prefix="board-stub-"))
        self.addCleanup(shutil.rmtree, self.tools, ignore_errors=True)
        self.log = self.tools / "log.jsonl"
        self.use_env(VMAP_BIN=install_stub(self.tools), STUB_LOG=str(self.log))

    def use_env(self, **values: str) -> None:
        patcher = mock.patch.dict(os.environ, values)
        patcher.start()
        self.addCleanup(patcher.stop)

    def calls(self) -> list[dict]:
        return read_log(self.log)


class RenderCallsVmap(RenderBase):
    def test_renders_to_the_requested_path(self):
        result = self.ws.run("render", "--out", OUT)
        self.assertEqual(result.code, 0, result.err)
        html = self.ws.read(OUT)
        self.assertIn("<html", html)
        for title in ("借书", "读者办证", "还书和逾期", "图书入库", "馆藏盘点"):
            self.assertIn(f"<li>{title}</li>", html)
        self.assertIn(OUT, result.out)

    def test_exactly_one_call_and_it_is_render(self):
        self.ws.run("render", "--out", OUT)
        calls = self.calls()
        self.assertEqual(len(calls), 1)
        args = calls[0]["args"]
        self.assertEqual((args[0], args[1], args[3]), ("render", "--file", "--out"))
        self.assertEqual(Path(args[4]), self.ws.path(OUT).resolve())

    def test_vmap_gets_the_same_json_that_export_writes(self):
        self.ws.run("export", "--out", "exported.json")
        self.ws.run("render", "--out", OUT)
        self.assertEqual(self.calls()[0]["state"], json.loads(self.ws.read("exported.json")))

    def test_the_temporary_json_is_outside_the_repo_and_gone_afterwards(self):
        self.ws.run("render", "--out", OUT)
        staged = Path(self.calls()[0]["args"][2])
        self.assertTrue(staged.is_absolute())
        self.assertNotIn(self.ws.root.resolve(), [staged, *staged.parents])
        self.assertFalse(staged.exists())
        self.assertFalse(staged.parent.exists())

    def test_vmap_runs_in_a_temporary_directory_not_in_the_repo(self):
        self.ws.run("render", "--out", OUT)
        cwd = Path(self.calls()[0]["cwd"]).resolve()
        self.assertNotIn(self.ws.root.resolve(), [cwd, *cwd.parents])

    def test_the_repo_gains_only_the_page(self):
        before = self.ws.files()
        self.ws.run("render", "--out", OUT)
        after = self.ws.files()
        self.assertEqual(set(after) - set(before), {OUT})
        self.assertEqual({k: v for k, v in after.items() if k in before}, before)
        self.assertFalse(self.ws.exists(".vmap"))

    def test_a_vmap_that_writes_dot_vmap_into_its_working_directory_leaves_the_repo_clean(self):
        self.use_env(STUB_DOTVMAP="1")
        result = self.ws.run("render", "--out", OUT)
        self.assertEqual(result.code, 0, result.err)
        self.assertFalse(self.ws.exists(".vmap"))
        self.assertEqual([p for p in self.ws.files() if "vibe-map" in p], [])

    def test_a_relative_out_path_is_relative_to_where_the_command_runs(self):
        self.ws.run("render", "--out", "page.html")
        self.assertTrue(self.ws.exists("page.html"))

    def test_project_name_goes_into_the_input(self):
        self.ws.run("render", "--out", OUT, "--name", "图书馆")
        self.assertEqual(self.calls()[0]["state"]["project"]["name"], "图书馆")

    def test_json_contract(self):
        result = self.ws.run("render", "--out", OUT, "--json")
        data = result.json()
        self.assertEqual(result.code, 0)
        self.assertEqual((data["command"], data["ok"], data["status"], data["exit_code"]), ("render", True, "ok", 0))
        self.assertEqual((data["out"], data["semantics"]), (OUT, "semantics"))
        self.assertEqual(data["bytes"], len(self.ws.path(OUT).read_bytes()))
        self.assertEqual(data["errors"], [])

    def test_vmap_bin_may_be_a_relative_path(self):
        script = self.ws.path("tools/vmap")
        script.parent.mkdir()
        script.write_text("#!/usr/bin/env python3\n" + STUB_SOURCE, encoding="utf-8")
        script.chmod(script.stat().st_mode | stat.S_IXUSR)
        self.use_env(VMAP_BIN="./tools/vmap")
        result = self.ws.run("render", "--out", OUT)
        self.assertEqual(result.code, 0, result.err)
        self.assertEqual(len(self.calls()), 1)

    @unittest.skipIf(os.name == "nt", "PATH 里的可执行脚本只在类 Unix 上测")
    def test_vmap_is_found_on_path(self):
        bin_dir = self.tools / "bin"
        bin_dir.mkdir()
        script = bin_dir / "vmap"
        script.write_text("#!/usr/bin/env python3\n" + STUB_SOURCE, encoding="utf-8")
        script.chmod(script.stat().st_mode | stat.S_IXUSR)
        env = {k: v for k, v in os.environ.items() if k != "VMAP_BIN"}
        env["PATH"] = f"{bin_dir}{os.pathsep}{env.get('PATH', '')}"
        with mock.patch.dict(os.environ, env, clear=True):
            result = self.ws.run("render", "--out", OUT)
        self.assertEqual(result.code, 0, result.err)
        self.assertEqual(len(self.calls()), 1)

    def test_other_commands_never_call_vmap(self):
        for argv in (
            ["check"],
            ["status"],
            ["set", "lending/S-2", "完成"],
            ["export", "--out", "x.json"],
        ):
            self.assertEqual(self.ws.run(*argv).code, 0, argv)
        self.assertEqual(self.calls(), [])


class RenderFailures(RenderBase):
    def test_vmap_not_found(self):
        empty = self.tools / "empty"
        empty.mkdir()
        env = {k: v for k, v in os.environ.items() if k != "VMAP_BIN"}
        env["PATH"] = str(empty)
        with mock.patch.dict(os.environ, env, clear=True):
            result = self.ws.run("render", "--out", OUT, "--json")
        data = result.json()
        self.assertEqual(result.code, 1)
        self.assertEqual(codes(data["errors"]), ["vmap-not-found"])
        self.assertIn("VMAP_BIN", data["errors"][0]["message"])
        self.assertFalse(self.ws.exists("site"))
        self.assertEqual(self.calls(), [])

    def test_vmap_path_that_does_not_exist(self):
        self.use_env(VMAP_BIN=str(self.tools / "no-such-vmap"))
        result = self.ws.run("render", "--out", OUT, "--json")
        self.assertEqual(result.code, 1)
        self.assertEqual(codes(result.json()["errors"]), ["vmap-not-found"])

    def test_vmap_reports_an_error(self):
        self.use_env(STUB_FAIL="1")
        result = self.ws.run("render", "--out", OUT, "--json")
        data = result.json()
        self.assertEqual(result.code, 1)
        self.assertEqual(codes(data["errors"]), ["vmap-failed"])
        self.assertIn("stub failure", data["errors"][0]["message"])
        self.assertFalse(self.ws.exists(OUT))
        staged = Path(self.calls()[0]["args"][2])
        self.assertFalse(staged.exists(), "vmap 失败后临时文件也要删掉")

    def test_vmap_produces_an_empty_page(self):
        self.use_env(STUB_EMPTY="1")
        result = self.ws.run("render", "--out", OUT, "--json")
        self.assertEqual(result.code, 1)
        self.assertIn("没有产出页面", result.json()["errors"][0]["message"])

    def test_format_errors_exit_1_without_calling_vmap(self):
        self.ws.replace(LENDING_PROGRESS, "| S-2 | 进行中 | |", "| S-2 | 做完了 | |")
        result = self.ws.run("render", "--out", OUT)
        self.assertEqual(result.code, 1)
        self.assertEqual(self.calls(), [])

    def test_a_dangling_milestone_exits_1_without_calling_vmap(self):
        self.ws.replace(LENDING_SCENARIOS, "里程碑：M2", "里程碑：M9")
        result = self.ws.run("render", "--out", OUT, "--json")
        self.assertEqual(result.code, 1)
        self.assertEqual(codes(result.json()["errors"]), ["unknown-milestone"])
        self.assertEqual(self.calls(), [])
        self.assertFalse(self.ws.exists(OUT))

    def test_a_missing_milestones_file_with_mainlines_naming_milestones_exits_1(self):
        self.ws.remove(MILESTONES)
        result = self.ws.run("render", "--out", OUT)
        self.assertEqual(result.code, 1)
        self.assertEqual(self.calls(), [])

    def test_other_inconsistencies_render_with_a_warning(self):
        self.ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | 等裁定 D-12 |", "| S-4 | 挡住 | |")
        result = self.ws.run("render", "--out", OUT, "--json")
        self.assertEqual(result.code, 0, result.err)
        self.assertEqual(codes(result.json()["warnings"]), ["blocked-without-note"])
        self.assertTrue(self.ws.exists(OUT))


if __name__ == "__main__":
    unittest.main()
