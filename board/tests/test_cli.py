"""命令行：用法错误、退出码、--json 契约、不需要 vmap 的命令；再用子进程把脚本当脚本跑一遍。"""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from support import (
    BOARD_PY,
    LENDING_PROGRESS,
    Workspace,
    install_stub,
    read_log,
    run_main,
)

ENVELOPE = {"command", "ok", "status", "exit_code", "errors", "inconsistencies", "warnings", "next"}


class UsageErrors(unittest.TestCase):
    def assert_usage(self, *argv: str):
        result = run_main(list(argv))
        self.assertEqual(result.code, 2, f"{argv}\n{result.err}")
        return result

    def test_no_command(self):
        self.assert_usage()

    def test_unknown_command(self):
        self.assert_usage("sync")
        self.assert_usage("init", "--name", "图书馆")

    def test_unknown_option(self):
        self.assert_usage("check", "--file", "board/vibe-map.json")
        self.assert_usage("check", "--no-such-option")

    def test_options_are_not_abbreviated(self):
        self.assert_usage("check", "--sem", "semantics")

    def test_set_needs_a_target_and_a_value(self):
        self.assert_usage("set")
        self.assert_usage("set", "lending/S-1")

    def test_export_and_render_need_out(self):
        self.assert_usage("export")
        self.assert_usage("render")

    def test_the_removed_commands_and_options_are_gone(self):
        for argv in (["sync"], ["init"], ["render", "--out", "x.html", "--file", "y.json"]):
            with self.subTest(argv=argv):
                self.assert_usage(*argv)

    def test_help_exits_0(self):
        self.assertEqual(run_main(["--help"]).code, 0)
        self.assertEqual(run_main(["set", "--help"]).code, 0)


class ExitCodes(unittest.TestCase):
    def test_0_1_2_3(self):
        ws = Workspace(self)
        self.assertEqual(ws.run("check").code, 0)
        ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | 等裁定 D-12 |", "| S-4 | 挡住 | |")
        self.assertEqual(ws.run("check").code, 3)
        ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | |", "| S-4 | 做完了 | |")
        self.assertEqual(ws.run("check").code, 1)
        self.assertEqual(ws.run("check", "--bogus").code, 2)

    def test_only_check_returns_3(self):
        ws = Workspace(self)
        ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | 等裁定 D-12 |", "| S-4 | 挡住 | |")
        for argv in (["status"], ["export", "--out", "x.json"]):
            self.assertEqual(ws.run(*argv).code, 0, argv)

    def test_semantics_directory_without_modules(self):
        ws = Workspace(self, library=False)
        (ws.root / "semantics").mkdir()
        for argv in (["check"], ["status"], ["export", "--out", "x.json"]):
            result = ws.run(*argv)
            self.assertEqual(result.code, 1, argv)
            self.assertIn("没有任何", result.err)


class NoVmapNeeded(unittest.TestCase):
    """除 render 外都不需要 vmap：VMAP_BIN 指向一个会记日志的假 vmap，跑完日志是空的。"""

    def test_commands_work_without_vmap_and_never_call_it(self):
        ws = Workspace(self)
        tools = Path(tempfile.mkdtemp(prefix="board-stub-"))
        self.addCleanup(shutil.rmtree, tools, ignore_errors=True)
        log = tools / "log.jsonl"
        empty = tools / "empty"
        empty.mkdir()
        env = {k: v for k, v in os.environ.items() if k not in ("VMAP_BIN", "STUB_LOG")}
        env["PATH"] = str(empty)
        with mock.patch.dict(os.environ, env, clear=True):
            for argv in (["check"], ["status"], ["set", "lending/S-2", "完成"], ["export", "--out", "x.json"]):
                self.assertEqual(ws.run(*argv).code, 0, argv)
        with mock.patch.dict(os.environ, {"VMAP_BIN": install_stub(tools), "STUB_LOG": str(log)}):
            for argv in (["check"], ["status"], ["set", "lending/S-2", "进行中"], ["export", "--out", "x.json"]):
                self.assertEqual(ws.run(*argv).code, 0, argv)
        self.assertEqual(read_log(log), [])


class JsonContract(unittest.TestCase):
    def test_every_command_prints_one_json_document_with_the_same_envelope(self):
        ws = Workspace(self)
        for argv in (
            ["check", "--json"],
            ["status", "--json"],
            ["set", "lending/S-2", "完成", "--json"],
            ["export", "--out", "x.json", "--json"],
        ):
            with self.subTest(argv=argv):
                result = ws.run(*argv)
                data = result.json()  # 标准输出整个就是一份 JSON
                self.assertTrue(ENVELOPE <= set(data), set(data))
                self.assertEqual(data["command"], argv[0])
                self.assertEqual(data["exit_code"], result.code)

    def test_envelope_on_every_kind_of_failure(self):
        ws = Workspace(self)
        cases = {
            ("check", "--semantics", "nope", "--json"): (1, "error"),
            ("set", "lending/S-9", "完成", "--json"): (1, "error"),
            ("set", "lending/S-1", "做完了", "--json"): (2, "error"),
        }
        for argv, (code, status) in cases.items():
            with self.subTest(argv=argv):
                result = ws.run(*argv)
                data = result.json()
                self.assertEqual((result.code, data["status"], data["ok"]), (code, status, False))
                self.assertTrue(data["errors"])
                self.assertTrue(ENVELOPE <= set(data))

    def test_drift_envelope(self):
        ws = Workspace(self)
        ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | 等裁定 D-12 |", "| S-4 | 挡住 | |")
        result = ws.run("check", "--json")
        data = result.json()
        self.assertEqual((result.code, data["status"], data["ok"]), (3, "drift", False))
        self.assertEqual(data["errors"], [])
        self.assertEqual(len(data["inconsistencies"]), 1)
        for key in ("code", "message", "path", "line"):
            self.assertIn(key, data["inconsistencies"][0])

    def test_human_text_goes_to_stderr_in_json_mode(self):
        ws = Workspace(self)
        result = ws.run("check", "--json")
        self.assertIn("一致", result.err)
        self.assertNotIn("一致：", result.out)


class AsAScript(unittest.TestCase):
    """用子进程把 board.py 当脚本跑：标准输出、标准错误、退出码。"""

    def run_script(self, ws: Workspace, *argv: str) -> subprocess.CompletedProcess:
        return subprocess.run(
            [sys.executable, str(BOARD_PY), *argv],
            cwd=ws.root,
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
        )

    def test_check_passes(self):
        proc = self.run_script(Workspace(self), "check")
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertIn("一致", proc.stdout)
        self.assertEqual(proc.stderr, "")

    def test_check_finds_a_drift(self):
        ws = Workspace(self)
        ws.replace(LENDING_PROGRESS, "| S-4 | 挡住 | 等裁定 D-12 |", "| S-4 | 挡住 | |")
        proc = self.run_script(ws, "check")
        self.assertEqual(proc.returncode, 3)
        self.assertIn(f"{LENDING_PROGRESS}:18:", proc.stdout)

    def test_check_json_keeps_stdout_clean(self):
        proc = self.run_script(Workspace(self), "check", "--json")
        self.assertEqual(json.loads(proc.stdout)["status"], "ok")
        self.assertIn("一致", proc.stderr)

    def test_no_arguments_is_a_usage_error(self):
        proc = self.run_script(Workspace(self))
        self.assertEqual(proc.returncode, 2)
        self.assertIn("usage", proc.stderr.lower())

    def test_set_then_status_through_the_script(self):
        ws = Workspace(self)
        self.assertEqual(self.run_script(ws, "set", "lending/S-2", "完成", "--note", "验收样例 A-3 通过").returncode, 0)
        proc = self.run_script(ws, "status", "--module", "lending")
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertIn("lending/F-1 借书：已实现。场景 完成 2，挡住 0，进行中 0，未开始 0。", proc.stdout)

    def test_the_script_runs_from_any_directory(self):
        ws = Workspace(self)
        elsewhere = Path(tempfile.mkdtemp(prefix="board-elsewhere-"))
        self.addCleanup(shutil.rmtree, elsewhere, ignore_errors=True)
        proc = subprocess.run(
            [sys.executable, str(BOARD_PY), "check", "--semantics", str(ws.root / "semantics")],
            cwd=elsewhere,
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
        )
        self.assertEqual(proc.returncode, 0, proc.stderr)


if __name__ == "__main__":
    unittest.main()
