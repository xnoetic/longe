"""集成测试：用真的 vmap 渲染。

机器上没有 vmap 时整个文件跳过，并在跳过原因里说明。
vmap 的找法和脚本一致：环境变量 VMAP_BIN，否则 PATH 里的 vmap。
"""

from __future__ import annotations

import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from support import BOARD_PY, LENDING_PROGRESS, MILESTONES, Workspace, board, by_id

REAL_VMAP = board.vmap_command()
SKIP_REASON = (
    "没有找到 vmap，集成测试没有跑：它验证 render 用真的 vmap 渲染出页面，页面里有主线的标题，"
    "跑完仓库里没有 .vmap/ 也没有 vmap 的状态文件。"
    "装好 vmap v0.7.2 并放进 PATH，或把环境变量 VMAP_BIN 设成它的路径后重跑。"
)

OUT = "site/board/index.html"


@unittest.skipUnless(REAL_VMAP, SKIP_REASON)
class RealVmap(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self)

    def board(self, *argv: str, expect: int = 0) -> subprocess.CompletedProcess:
        """把 board.py 当脚本跑，和真实使用一样。"""
        proc = subprocess.run(
            [sys.executable, str(BOARD_PY), *argv],
            cwd=self.ws.root,
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
        )
        self.assertEqual(
            proc.returncode, expect, f"board.py {' '.join(argv)}\nstdout:\n{proc.stdout}\nstderr:\n{proc.stderr}"
        )
        return proc

    def test_render_produces_a_page_with_the_mainline_titles(self):
        proc = self.board("render", "--out", OUT)
        self.assertIn("已渲染", proc.stdout)
        html = self.ws.read(OUT)
        self.assertGreater(len(html), 1000)
        self.assertIn("<html", html.lower())
        for title in ("借书", "读者办证", "还书和逾期", "图书入库", "馆藏盘点"):
            self.assertIn(title, html, f"页面里找不到主线「{title}」")
        for text in ("借还主流程", "逾期与罚款", "2027-01-31", "等裁定 D-12"):
            self.assertIn(text, html)
        self.assertIn("看板", html)  # 项目名进了页面标题

    def test_the_repo_has_no_dot_vmap_and_no_state_file_afterwards(self):
        before = self.ws.files()
        self.board("render", "--out", OUT)
        after = self.ws.files()
        self.assertFalse((self.ws.root / ".vmap").exists())
        self.assertEqual(set(after) - set(before), {OUT}, "渲染只该多出一个页面文件")
        self.assertEqual({k: v for k, v in after.items() if k in before}, before, "渲染不该改动已有文件")
        leftovers = [p for p in after if p.endswith("vibe-map.json") or p.startswith(".vmap")]
        self.assertEqual(leftovers, [])
        self.assertEqual(sorted(p.name for p in self.ws.root.iterdir()), ["semantics", "site"])

    def test_a_progress_change_shows_up_in_the_next_render(self):
        self.board("render", "--out", "a.html")
        self.board("set", "lending/S-5", "进行中", "--note", "开工了QQQ")
        self.board("render", "--out", "b.html")
        self.assertNotIn("开工了QQQ", self.ws.read("a.html"))
        self.assertIn("开工了QQQ", self.ws.read("b.html"))

    def test_the_generated_json_passes_vmaps_own_validation(self):
        # render 不校验输入；import 会。把导出的 JSON 交给 import 验一遍，写在临时目录里
        self.board("export", "--out", "exported.json")
        work = Path(tempfile.mkdtemp(prefix="board-vmap-import-"))
        self.addCleanup(shutil.rmtree, work, ignore_errors=True)
        proc = subprocess.run(
            [*REAL_VMAP, "import", "--in", str(self.ws.path("exported.json")), "--file", str(work / "state.json"), "--no-render"],
            cwd=work,
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
        )
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        state = json.loads((work / "state.json").read_text(encoding="utf-8"))
        self.assertEqual(by_id(state["goals"], "lending-f1")["closure"], "scoped")
        self.assertEqual(by_id(state["tasks"], "lending-s4")["status"], "blocked")

    def test_a_closed_milestone_and_all_six_stages_still_validate(self):
        ws = self.ws
        ws.replace(MILESTONES, "| M1 | 借还主流程 | 2027-01-31 | 进行中 |", "| M1 | 借还主流程 | 2027-01-31 | 已关闭 |")
        ws.replace(LENDING_PROGRESS, "| F-1 | 已实现 | |", "| F-1 | 形式化对拍通过 | |")
        ws.replace(LENDING_PROGRESS, "| S-2 | 进行中 | |", "| S-2 | 完成 | |")
        self.board("check")
        self.board("render", "--out", OUT)
        self.assertGreater(len(ws.read(OUT)), 1000)

    def test_render_with_a_failing_input_leaves_the_repo_alone(self):
        self.ws.replace(LENDING_PROGRESS, "| S-2 | 进行中 | |", "| S-2 | 做完了 | |")
        before = self.ws.files()
        self.board("render", "--out", OUT, expect=1)
        self.assertEqual(self.ws.files(), before)


if __name__ == "__main__":
    unittest.main()
