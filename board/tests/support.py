"""测试共用的东西：加载 board.py、夹具、临时工作区、假 vmap、在目录里跑 main。

board.py 的位置有两种：xp 里在 ../src/board.py，复制进项目后在 ../board.py。两种都找。
夹具是一套与业务无关的虚构图书馆：lending（借阅）、catalog（馆藏）两个模块，
加上 milestones.md 和各模块的 progress.md。
"""

from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import os
import shlex
import shutil
import sys
import tempfile
import textwrap
import unittest
from dataclasses import dataclass
from pathlib import Path
from typing import Any
from unittest import mock

HERE = Path(__file__).resolve().parent
LIBRARY = HERE / "fixtures" / "library"  # 下面是 semantics/，里面有 milestones.md 和两个模块


def _find_board() -> Path:
    for candidate in (HERE.parent / "src" / "board.py", HERE.parent / "board.py"):
        if candidate.is_file():
            return candidate
    raise FileNotFoundError("找不到 board.py：期望在 ../src/board.py 或 ../board.py")


BOARD_PY = _find_board()


def _load_board():
    spec = importlib.util.spec_from_file_location("board", BOARD_PY)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules["board"] = module  # dataclass 解析注解时要在 sys.modules 里找到本模块
    spec.loader.exec_module(module)
    return module


board = _load_board()

LENDING_SCENARIOS = "semantics/lending/02-scenarios.md"
LENDING_PROGRESS = "semantics/lending/progress.md"
CATALOG_SCENARIOS = "semantics/catalog/02-scenarios.md"
CATALOG_PROGRESS = "semantics/catalog/progress.md"
MILESTONES = "semantics/milestones.md"


def doc(text: str) -> str:
    """去掉公共缩进和开头的空行，方便在测试里内联写文件；行号从 1 开始数。"""
    return textwrap.dedent(text).lstrip("\n")


def parse_ok(text: str, key: str = "lending", path: str | None = None):
    module, issues = board.parse_scenarios(doc(text), key=key, path=path or f"semantics/{key}/02-scenarios.md")
    assert issues == [], [i.text() for i in issues]
    return module


def parse_issues(text: str, key: str = "lending") -> list:
    _, issues = board.parse_scenarios(doc(text), key=key, path=f"semantics/{key}/02-scenarios.md")
    return issues


def progress_ok(text: str, path: str = "semantics/lending/progress.md"):
    progress, issues = board.parse_progress(doc(text), path=path)
    assert issues == [], [i.text() for i in issues]
    return progress


def progress_issues(text: str, path: str = "semantics/lending/progress.md") -> list:
    return board.parse_progress(doc(text), path=path)[1]


def milestones_ok(text: str, path: str = MILESTONES):
    milestones, issues = board.parse_milestones(doc(text), path=path)
    assert issues == [], [i.text() for i in issues]
    return milestones


def milestones_issues(text: str, path: str = MILESTONES) -> list:
    return board.parse_milestones(doc(text), path=path)[1]


def library_text(rel: str) -> str:
    """夹具里 semantics/ 下的一个文件，例如 library_text("lending/02-scenarios.md")。"""
    return (LIBRARY / "semantics" / rel).read_text(encoding="utf-8")


@contextlib.contextmanager
def chdir(path: Path):
    old = os.getcwd()
    os.chdir(path)
    try:
        yield
    finally:
        os.chdir(old)


def lines_of(issues) -> list[tuple[int | None, str]]:
    return [(i.line, i.message) for i in issues]


def template() -> dict[str, Any]:
    return json.loads((BOARD_PY.parent / "board.config.json").read_text(encoding="utf-8"))


def by_id(items: list[dict[str, Any]], node_id: str) -> dict[str, Any]:
    for item in items:
        if item["id"] == node_id:
            return item
    raise KeyError(node_id)


@dataclass
class Result:
    code: int
    out: str
    err: str

    def json(self) -> dict[str, Any]:
        return json.loads(self.out)


def run_main(argv: list[str]) -> Result:
    """在当前进程里跑 board.main，返回（退出码，标准输出，标准错误）。"""
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        code = board.main(argv)
    return Result(code, out.getvalue(), err.getvalue())


class Workspace:
    """一个临时目录，里面有夹具的 semantics/ 副本。命令在这个目录里跑，路径是相对的。"""

    def __init__(self, test: unittest.TestCase, *, library: bool = True):
        self.root = Path(tempfile.mkdtemp(prefix="board-test-"))
        test.addCleanup(shutil.rmtree, self.root, ignore_errors=True)
        if library:
            shutil.copytree(LIBRARY / "semantics", self.root / "semantics")

    def path(self, rel: str) -> Path:
        return self.root / rel

    def write(self, rel: str, text: str) -> None:
        target = self.path(rel)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(text.encode("utf-8"))

    def read(self, rel: str) -> str:
        return self.path(rel).read_bytes().decode("utf-8")

    def exists(self, rel: str) -> bool:
        return self.path(rel).exists()

    def remove(self, rel: str) -> None:
        self.path(rel).unlink()

    def replace(self, rel: str, old: str, new: str) -> None:
        text = self.read(rel)
        assert old in text, f"{rel} 里没有 {old!r}"
        self.write(rel, text.replace(old, new, 1))

    def run(self, *argv: str) -> Result:
        with chdir(self.root):
            return run_main(list(argv))

    def files(self) -> dict[str, bytes]:
        """目录下所有文件（相对路径 → 内容），用来比较「有没有多出文件」。"""
        found: dict[str, bytes] = {}
        for p in sorted(self.root.rglob("*")):
            if p.is_file():
                found[p.relative_to(self.root).as_posix()] = p.read_bytes()
        return found


def codes(issues) -> list[str]:
    return [i["code"] if isinstance(i, dict) else i.code for i in issues]


# 假 vmap：只实现 render。把收到的参数、--file 的内容和当时的工作目录记到 STUB_LOG，
# 方便检查脚本怎么调它。真 vmap 的行为由集成测试验证。
STUB_SOURCE = r'''
import json, os, sys

args = sys.argv[1:]
log = os.environ.get("STUB_LOG")


def opt(name):
    return args[args.index(name) + 1]


if log:
    entry = {"args": args, "cwd": os.getcwd()}
    if "--file" in args and os.path.isfile(opt("--file")):
        with open(opt("--file"), encoding="utf-8") as fh:
            entry["state"] = json.load(fh)
    with open(log, "a", encoding="utf-8") as fh:
        fh.write(json.dumps(entry, ensure_ascii=False) + "\n")
if os.environ.get("STUB_FAIL"):
    print("error: stub failure")
    sys.exit(1)
if os.environ.get("STUB_DOTVMAP"):
    os.makedirs(".vmap", exist_ok=True)  # 真 vmap 的自动渲染会这样写；渲染命令不该写进仓库
    with open(".vmap/vibe-map.json", "w", encoding="utf-8") as fh:
        fh.write("{}")

if args and args[0] == "render":
    out = opt("--out")
    os.makedirs(os.path.dirname(out) or ".", exist_ok=True)
    with open(out, "w", encoding="utf-8") as fh:
        if os.environ.get("STUB_EMPTY"):
            fh.write("")
        else:
            with open(opt("--file"), encoding="utf-8") as src:
                data = json.load(src)
            titles = "".join("<li>%s</li>" % g["title"] for g in data["goals"])
            fh.write("<!doctype html><html><body><ul>%s</ul></body></html>" % titles)
    print("rendered -> " + out)
else:
    print("usage")
    sys.exit(2)
'''


def install_stub(directory: Path) -> str:
    """把假 vmap 写到 directory，返回可以放进 VMAP_BIN 的命令行。"""
    script = directory / "stub_vmap.py"
    script.write_text(STUB_SOURCE, encoding="utf-8")
    return f"{shlex.quote(sys.executable)} {shlex.quote(str(script))}"


def patched_env(**values: str):
    return mock.patch.dict(os.environ, values)


def read_log(path: Path) -> list[dict[str, Any]]:
    if not path.exists():
        return []
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines() if line.strip()]
