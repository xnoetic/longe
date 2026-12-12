#!/usr/bin/env python3
"""board.py：项目看板。进度的事实源在语义包里，本脚本读它、检查它、改它，并生成看板页面。

读的文件（都在语义包目录下，默认 semantics/）：
  <模块>/02-scenarios.md   主线和场景（结构）
  <模块>/progress.md       每条主线走到哪一步、每个场景的状态（进度）；可以没有
  milestones.md            里程碑；可以没有

子命令：
  check    检查一致性；不需要 vmap
  status   打印进度摘要，按里程碑分组；不需要 vmap
  set      改一条进度：set <模块>/<F-n 或 S-n> <值> [--note 文本]；不需要 vmap
  export   把生成的 vibe-map JSON 写到指定文件，供排查；不需要 vmap
  render   生成 JSON，交给 vmap render 渲染成 HTML 页面；只有这条需要 vmap

vmap 只当渲染器：JSON 写在临时目录里，渲染完就删，仓库里不留 vmap 的状态文件，也不出现 .vmap/。

退出码：0 成功；1 输入读不了或格式错误（含找不到 vmap、vmap 报错）；2 用法错误；3 check 发现不一致。

只用标准库，Python 3.11 及以上。完整说明见同目录的 resource.md（复制到项目后见 AGENTS.md 里的记录）。
"""

from __future__ import annotations

import argparse
import datetime
import io
import json
import os
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

EXIT_OK = 0
EXIT_ERROR = 1
EXIT_USAGE = 2
EXIT_DRIFT = 3

SCENARIOS_FILE = "02-scenarios.md"
PROGRESS_FILE = "progress.md"
MILESTONES_FILE = "milestones.md"
DEFAULT_SEMANTICS = "semantics"
DEFAULT_PROJECT_NAME = "看板"
TEMPLATE_FILE = "board.config.json"
VMAP_ENV = "VMAP_BIN"

# 主线的六个阶段，按流程顺序；对应 vmap 的 closure 键（键名由 vmap 写死，见 resource.md）
STAGES = ("提出", "语义定稿", "已实现", "验收通过", "形式化对拍通过", "稳定")
STAGE_CLOSURE = dict(zip(STAGES, ("seed", "obligation", "scoped", "public", "bridged", "mature")))
DEFAULT_STAGE = STAGES[0]
ACCEPTED_INDEX = STAGES.index("验收通过")  # 到了这一步，下面的场景都要「完成」

# 场景的四种状态
STATUSES = ("未开始", "进行中", "挡住", "完成")
STATUS_TASK = dict(zip(STATUSES, ("todo", "in-progress", "blocked", "done")))
DEFAULT_STATUS = STATUSES[0]
BLOCKED = "挡住"
DONE = "完成"

# 里程碑的三种状态
MILESTONE_STATUSES = ("计划中", "进行中", "已关闭")
MILESTONE_RELEASE = dict(zip(MILESTONE_STATUSES, ("planned", "open", "closed")))
CLOSED = "已关闭"

# 渲染时挡住的不一致：JSON 里会出现指向不存在对象的引用
BLOCKING_CODES = ("unknown-milestone", "unknown-dependency")


# ---------------------------------------------------------------------------
# 问题与错误
# ---------------------------------------------------------------------------


@dataclass(frozen=True)
class Issue:
    """一条问题：稳定的 code、给人看的 message，必要时带文件和行号。"""

    code: str
    message: str
    path: str | None = None
    line: int | None = None

    def text(self) -> str:
        where = ""
        if self.path:
            where = f"{self.path}:{self.line}: " if self.line else f"{self.path}: "
        return f"{where}{self.message}"

    def to_json(self) -> dict[str, Any]:
        out: dict[str, Any] = {"code": self.code, "message": self.message}
        if self.path:
            out["path"] = self.path
        if self.line:
            out["line"] = self.line
        return out

    def sort_key(self) -> tuple[str, int, str, str]:
        return (self.path or "", self.line or 0, self.code, self.message)


class BoardError(Exception):
    """输入读不了或格式错误，对应退出码 1。"""

    def __init__(self, issues: list[Issue]):
        super().__init__("; ".join(issue.text() for issue in issues))
        self.issues = issues


class UsageError(Exception):
    """命令行用法错误，对应退出码 2。"""

    def __init__(self, message: str):
        super().__init__(message)
        self.message = message


def fail(code: str, message: str, path: str | None = None, line: int | None = None) -> BoardError:
    return BoardError([Issue(code, message, path, line)])


# ---------------------------------------------------------------------------
# 场景文件的解析
# ---------------------------------------------------------------------------


@dataclass
class DepRef:
    module: str | None  # None 表示同一个模块
    num: int
    raw: str
    line: int


@dataclass
class Scenario:
    num: int
    title: str
    line: int
    mainline: int  # 所属主线的编号


@dataclass
class Mainline:
    num: int
    title: str
    line: int
    milestone: str | None = None
    milestone_line: int | None = None
    deps: list[DepRef] = field(default_factory=list)
    deps_line: int | None = None
    scenarios: list[Scenario] = field(default_factory=list)


@dataclass
class Module:
    key: str  # 模块目录名，也是 product 的键
    display: str  # 一级标题里「：场景」之前的部分
    path: str  # 场景文件的相对路径，用于报错和 docs
    mainlines: list[Mainline] = field(default_factory=list)

    def mainline(self, num: int) -> Mainline | None:
        return next((m for m in self.mainlines if m.num == num), None)

    def scenario_nums(self) -> set[int]:
        return {s.num for m in self.mainlines for s in m.scenarios}


HEADING_RE = re.compile(r"^(#{1,6})[ \t]+(.*?)[ \t]*$")
FENCE_RE = re.compile(r"^ {0,3}(`{3,}|~{3,})")
MODULE_TITLE_RE = re.compile(r"^(?P<name>.+?)\s*[：:]\s*场景$")
MAINLINE_RE = re.compile(r"^F-(?P<num>\d+)\s+(?P<title>\S.*)$")
MAINLINE_LIKE_RE = re.compile(r"^F\s*-?\s*\d")
SCENARIO_RE = re.compile(r"^S-(?P<num>\d+)\s+(?P<title>\S.*)$")
SCENARIO_LIKE_RE = re.compile(r"^S\s*-?\s*\d")
META_RE = re.compile(r"^(?P<key>里程碑|依赖)[ \t]*[：:][ \t]*(?P<value>.*?)[ \t]*$")
DEP_ITEM_RE = re.compile(r"^(?:(?P<module>[^/\s]+)/)?F-(?P<num>\d+)$")


def goal_id(module_key: str, num: int) -> str:
    return f"{module_key}-f{num}"


def task_id(module_key: str, num: int) -> str:
    return f"{module_key}-s{num}"


def split_lines(text: str) -> list[str]:
    """按 \\n、\\r\\n、\\r 切行，保留每行的行尾，改写文件时原样写回。"""
    return io.StringIO(text, newline="").readlines()


def line_contents(lines: list[str]) -> list[str]:
    """去掉行尾；第一行去掉 BOM。"""
    contents = [line.rstrip("\r\n") for line in lines]
    if contents:
        contents[0] = contents[0].lstrip("﻿")
    return contents


def parse_scenarios(text: str, *, key: str, path: str) -> tuple[Module, list[Issue]]:
    """解析一个模块的 02-scenarios.md。

    返回模块和这个文件里发现的全部格式问题（不在第一个问题处停下）。
    代码围栏里的内容不识别标题。
    """
    issues: list[Issue] = []

    def err(message: str, line: int, code: str = "format") -> None:
        issues.append(Issue(code, message, path, line))

    lines = line_contents(split_lines(text))
    display: str | None = None
    h1_line: int | None = None
    mainlines: list[Mainline] = []
    seen_f: dict[int, int] = {}
    seen_s: dict[int, int] = {}
    current: Mainline | None = None
    fence: tuple[str, int] | None = None
    fence_line = 0
    after_f = False  # 刚过主线标题，还没遇到别的标题
    meta_open = False  # 标题下面紧跟的区域：只允许空行和元数据行

    for no, raw in enumerate(lines, 1):
        fm = FENCE_RE.match(raw)
        if fence is not None:
            if (
                fm
                and fm.group(1)[0] == fence[0]
                and len(fm.group(1)) >= fence[1]
                and not raw.strip()[len(fm.group(1)) :].strip()
            ):
                fence = None
            continue
        if fm:
            fence = (fm.group(1)[0], len(fm.group(1)))
            fence_line = no
            meta_open = False
            continue

        hm = HEADING_RE.match(raw)
        if hm:
            level = len(hm.group(1))
            title = hm.group(2).strip()
            after_f = False
            meta_open = False
            if level == 1:
                if h1_line is not None:
                    err(f"出现第二个一级标题（第 {h1_line} 行已有）；一个文件只写一个模块", no)
                else:
                    h1_line = no
                    mm = MODULE_TITLE_RE.match(title)
                    if mm:
                        display = mm.group("name").strip()
                    else:
                        err(f"一级标题应写成「# <模块名>：场景」，现在是「{title}」", no)
            elif level == 2:
                current = None
                mm = MAINLINE_RE.match(title)
                if mm:
                    num = int(mm.group("num"))
                    mainline = Mainline(num=num, title=mm.group("title"), line=no)
                    if num in seen_f:
                        err(f"主线 F-{num} 重复（第 {seen_f[num]} 行已有）", no)
                    else:
                        seen_f[num] = no
                        mainlines.append(mainline)
                    current = mainline
                    after_f = True
                    meta_open = True
                elif MAINLINE_LIKE_RE.match(title):
                    err(f"主线标题应写成「## F-<序号> <名字>」，现在是「{title}」", no)
                # 别的二级标题：结束当前主线，它下面的场景不属于任何主线
            elif level == 3:
                sm = SCENARIO_RE.match(title)
                if sm:
                    num = int(sm.group("num"))
                    duplicated = num in seen_s
                    if duplicated:
                        err(
                            f"场景 S-{num} 重复（第 {seen_s[num]} 行已有）；"
                            "S 编号在一个模块里唯一，不随主线重新计数",
                            no,
                        )
                    else:
                        seen_s[num] = no
                    if current is None:
                        err(f"场景 S-{num} 不在任何主线下面；先写「## F-<序号> <名字>」", no)
                    elif not duplicated:
                        current.scenarios.append(
                            Scenario(num=num, title=sm.group("title"), line=no, mainline=current.num)
                        )
                elif SCENARIO_LIKE_RE.match(title):
                    err(f"场景标题应写成「### S-<序号> <名字>」，现在是「{title}」", no)
            continue

        stripped = raw.strip()
        if not stripped or not after_f or current is None:
            continue
        mm = META_RE.match(stripped)
        if mm is None:
            meta_open = False
            continue
        if not meta_open:
            err(f"「{mm.group('key')}：」行必须紧跟在主线标题下面，中间不能有别的内容", no)
            continue
        value = mm.group("value")
        if mm.group("key") == "里程碑":
            if current.milestone_line is not None:
                err("同一条主线写了两行「里程碑：」", no)
            elif not value:
                err("「里程碑：」后面要写里程碑的键", no)
            elif re.search(r"\s", value):
                err(f"里程碑的键不能含空白：「{value}」", no)
            else:
                current.milestone = value
                current.milestone_line = no
        else:
            if current.deps_line is not None:
                err("同一条主线写了两行「依赖：」", no)
                continue
            current.deps_line = no
            if not value:
                err("「依赖：」后面要写主线，例如 F-2 或 catalog/F-1", no)
                continue
            for item in re.split(r"[ \t]*[,，][ \t]*", value):
                item = item.strip()
                dm = DEP_ITEM_RE.match(item)
                if dm is None:
                    err(
                        f"依赖项「{item}」写法不对；同模块写 F-<序号>，跨模块写 <模块目录名>/F-<序号>",
                        no,
                    )
                else:
                    current.deps.append(
                        DepRef(module=dm.group("module"), num=int(dm.group("num")), raw=item, line=no)
                    )

    if fence is not None:
        err("代码围栏没有闭合（从这一行开始）", fence_line)
    if h1_line is None:
        err("缺少一级标题「# <模块名>：场景」", 1)

    return Module(key=key, display=display or key, path=path, mainlines=mainlines), issues


def _resolve_dependency(module: Module, dep: DepRef, by_key: dict[str, Module]) -> tuple[str, int] | Issue:
    """依赖指向的主线 (模块键, 编号)；指向不存在的模块或主线时返回问题。"""
    target_key = dep.module or module.key
    target = by_key.get(target_key)
    if target is None:
        return Issue(
            "unknown-dependency",
            f"依赖「{dep.raw}」引用了不存在的模块 {target_key}（找不到 {target_key}/{SCENARIOS_FILE}）",
            module.path,
            dep.line,
        )
    if target.mainline(dep.num) is None:
        return Issue(
            "unknown-dependency",
            f"依赖「{dep.raw}」引用了不存在的主线 {target_key} 的 F-{dep.num}",
            module.path,
            dep.line,
        )
    return (target_key, dep.num)


def unknown_dependency_issues(modules: list[Module]) -> list[Issue]:
    """依赖引用了不存在的模块或主线。这是不一致（check 退出 3），不是格式错误。"""
    by_key = {module.key: module for module in modules}
    issues: list[Issue] = []
    for module in modules:
        for mainline in module.mainlines:
            for dep in mainline.deps:
                found = _resolve_dependency(module, dep, by_key)
                if isinstance(found, Issue):
                    issues.append(found)
    return issues


def cycle_issues(modules: list[Module]) -> list[Issue]:
    """主线依赖成环，包括依赖自己。这是格式错误（退出 1）。指向不存在的主线的依赖不参与。"""
    issues: list[Issue] = []
    by_key = {module.key: module for module in modules}
    edges: dict[tuple[str, int], list[tuple[tuple[str, int], DepRef, Module]]] = {}

    for module in modules:
        for mainline in module.mainlines:
            for dep in mainline.deps:
                found = _resolve_dependency(module, dep, by_key)
                if isinstance(found, Issue):
                    continue
                if found == (module.key, mainline.num):
                    issues.append(
                        Issue("dependency-cycle", f"主线 F-{mainline.num} 依赖了它自己", module.path, dep.line)
                    )
                    continue
                edges.setdefault((module.key, mainline.num), []).append((found, dep, module))

    state: dict[tuple[str, int], int] = {}  # 1 在栈上，2 已完成
    stack: list[tuple[str, int]] = []

    def visit(node: tuple[str, int]) -> None:
        state[node] = 1
        stack.append(node)
        for target, dep, module in edges.get(node, []):
            if state.get(target) == 1:
                cycle = stack[stack.index(target) :] + [target]
                names = " → ".join(goal_id(*n) for n in cycle)
                issues.append(Issue("dependency-cycle", f"主线依赖成环：{names}", module.path, dep.line))
            elif target not in state:
                visit(target)
        stack.pop()
        state[node] = 2

    for module in modules:
        for mainline in module.mainlines:
            node = (module.key, mainline.num)
            if node not in state:
                visit(node)
    return issues


def display_path(path: Path) -> str:
    try:
        rel = os.path.relpath(path)
    except ValueError:
        rel = str(path)
    return rel.replace(os.sep, "/")


def read_text_file(path: Path) -> str:
    """按原样读（不翻译行尾，不去 BOM）；读不了时抛 input 错误。"""
    shown = display_path(path)
    try:
        return path.read_bytes().decode("utf-8")
    except (OSError, UnicodeDecodeError) as exc:
        raise fail("input", f"读不了文件：{exc}", shown)


def collect_modules(semantics_dir: Path) -> tuple[list[Module], list[Issue]]:
    """读语义包目录下每个模块的 02-scenarios.md，返回模块和全部格式问题（含依赖成环）。"""
    if not semantics_dir.is_dir():
        raise fail("input", f"语义包目录不存在：{display_path(semantics_dir)}")
    modules: list[Module] = []
    issues: list[Issue] = []
    for child in sorted(semantics_dir.iterdir(), key=lambda p: p.name):
        if not child.is_dir() or child.name.startswith("."):
            continue
        scenarios_file = child / SCENARIOS_FILE
        if not scenarios_file.is_file():
            continue
        shown = display_path(scenarios_file)
        if re.search(r"\s", child.name):
            issues.append(
                Issue("format", f"模块目录名不能含空白：「{child.name}」（它是 product 的键和 id 的前缀）", shown)
            )
            continue
        try:
            text = scenarios_file.read_bytes().decode("utf-8")
        except (OSError, UnicodeDecodeError) as exc:
            issues.append(Issue("input", f"读不了场景文件：{exc}", shown))
            continue
        module, found = parse_scenarios(text, key=child.name, path=shown)
        modules.append(module)
        issues.extend(found)
    if not modules and not issues:
        raise fail(
            "input",
            f"{display_path(semantics_dir)} 下没有任何 <模块>/{SCENARIOS_FILE}；检查 --semantics 是否指对了目录",
        )
    issues.extend(cycle_issues(modules))
    return modules, issues


def load_semantics(semantics_dir: Path) -> list[Module]:
    """只读场景文件。有任何格式问题就整体报错。"""
    modules, issues = collect_modules(semantics_dir)
    if issues:
        raise BoardError(issues)
    return modules


# ---------------------------------------------------------------------------
# 表格：进度表和里程碑表
# ---------------------------------------------------------------------------

SEPARATOR_CELL_RE = re.compile(r"^:?-+:?$")
DATE_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
PROGRESS_ID_RE = re.compile(r"^(?P<kind>[FS])-(?P<num>\d+)$")


def split_row(raw: str) -> list[str] | None:
    """一行 Markdown 表格切成单元格（去首尾空白，`\\|` 还原成 `|`）。不是表格行返回 None。"""
    line = raw.strip()
    if not line.startswith("|"):
        return None
    cells: list[str] = []
    current: list[str] = []
    i, n = 1, len(line)
    while i < n:
        ch = line[i]
        if ch == "\\" and i + 1 < n and line[i + 1] == "|":
            current.append("|")
            i += 2
            continue
        if ch == "|":
            cells.append("".join(current).strip())
            current = []
        else:
            current.append(ch)
        i += 1
    tail = "".join(current).strip()
    if tail:  # 行尾没有竖线时，最后一格还在 current 里
        cells.append(tail)
    return cells


def is_separator(cells: list[str] | None) -> bool:
    return bool(cells) and all(SEPARATOR_CELL_RE.match(cell) for cell in cells or [])


def format_row(cells: list[str]) -> str:
    """生成一行表格。空格子只留一个空格：`| F-1 | 已实现 | |`。"""
    parts = [" " + cell.replace("|", "\\|") + " " if cell else " " for cell in cells]
    return "|" + "|".join(parts) + "|"


@dataclass
class RawTable:
    header_idx: int
    header: list[str]
    sep_idx: int | None
    rows: list[tuple[int, list[str]]]  # (行下标，单元格)


def read_table(contents: list[str], header_idx: int) -> RawTable:
    """从表头行读一张表：表头、分隔行、连续的数据行。"""
    header = split_row(contents[header_idx]) or []
    sep_idx: int | None = None
    rows: list[tuple[int, list[str]]] = []
    if header_idx + 1 < len(contents) and is_separator(split_row(contents[header_idx + 1])):
        sep_idx = header_idx + 1
        j = sep_idx + 1
        while j < len(contents):
            cells = split_row(contents[j])
            if cells is None:
                break
            rows.append((j, cells))
            j += 1
    return RawTable(header_idx, header, sep_idx, rows)


def column_index(header: list[str], names: tuple[str, ...]) -> tuple[dict[str, int], list[str]]:
    """按列名找列；返回 名字→下标 和缺的列。"""
    found: dict[str, int] = {}
    for idx, name in enumerate(header):
        found.setdefault(name, idx)
    return {n: found[n] for n in names if n in found}, [n for n in names if n not in found]


def fence_tracker():
    """返回一个函数：喂一行，告诉你这一行是不是在代码围栏里（含围栏线本身）。"""
    state: dict[str, Any] = {"fence": None}

    def inside(raw: str) -> bool:
        fm = FENCE_RE.match(raw)
        fence = state["fence"]
        if fence is not None:
            if (
                fm
                and fm.group(1)[0] == fence[0]
                and len(fm.group(1)) >= fence[1]
                and not raw.strip()[len(fm.group(1)) :].strip()
            ):
                state["fence"] = None
            return True
        if fm:
            state["fence"] = (fm.group(1)[0], len(fm.group(1)))
            return True
        return False

    return inside


# ---------------------------------------------------------------------------
# 进度文件（<模块>/progress.md）
# ---------------------------------------------------------------------------

# 节名 → (编号字母, 值的列名, 允许的值)
SECTION_SPECS: dict[str, tuple[str, str, tuple[str, ...]]] = {
    "主线": ("F", "阶段", STAGES),
    "场景": ("S", "状态", STATUSES),
}


@dataclass
class Row:
    idx: int  # 行下标（0 起），行号是 idx + 1
    num: int
    cells: list[str]
    value: str
    note: str

    @property
    def line(self) -> int:
        return self.idx + 1


@dataclass
class Section:
    name: str  # 主线 | 场景
    heading_idx: int
    header_idx: int | None = None
    sep_idx: int | None = None
    columns: dict[str, int] = field(default_factory=dict)
    ncols: int = 0
    rows: list[Row] = field(default_factory=list)

    def row(self, num: int) -> Row | None:
        return next((r for r in self.rows if r.num == num), None)


@dataclass
class Progress:
    path: str
    exists: bool = False
    lines: list[str] = field(default_factory=list)  # 带行尾，原样
    sections: dict[str, Section] = field(default_factory=dict)

    def entry(self, kind: str, num: int) -> tuple[str, str, int | None]:
        """(值, 备注, 所在行号)；没写的是默认值，行号是 None。"""
        section = self.sections.get("主线" if kind == "F" else "场景")
        row = section.row(num) if section else None
        if row is None:
            return (DEFAULT_STAGE if kind == "F" else DEFAULT_STATUS, "", None)
        return (row.value, row.note, row.line)


def parse_progress(text: str | None, *, path: str) -> tuple[Progress, list[Issue]]:
    """解析一个模块的 progress.md。text 为 None 表示文件不存在（全部取默认值，不算错）。

    返回进度和全部格式问题（不在第一个问题处停下）。
    """
    progress = Progress(path=path)
    if text is None:
        return progress, []
    progress.exists = True
    progress.lines = split_lines(text)
    contents = line_contents(progress.lines)
    issues: list[Issue] = []

    def err(message: str, idx: int) -> None:
        issues.append(Issue("format", message, path, idx + 1))

    inside_fence = fence_tracker()
    current: Section | None = None
    for idx, raw in enumerate(contents):
        if inside_fence(raw):
            continue
        hm = HEADING_RE.match(raw)
        if hm:
            level, title = len(hm.group(1)), hm.group(2).strip()
            if level == 1:
                current = None
            elif level == 2:
                current = None
                if title in SECTION_SPECS:
                    if title in progress.sections:
                        err(
                            f"「## {title}」出现了两次（第 {progress.sections[title].heading_idx + 1} 行已有）",
                            idx,
                        )
                    else:
                        current = Section(name=title, heading_idx=idx)
                        progress.sections[title] = current
            continue
        if current is None or current.header_idx is not None or split_row(raw) is None:
            continue
        _parse_progress_table(current, contents, idx, path, issues)
    return progress, issues


def _parse_progress_table(section: Section, contents: list[str], header_idx: int, path: str, issues: list[Issue]) -> None:
    letter, value_name, allowed = SECTION_SPECS[section.name]
    other_letter = "S" if letter == "F" else "F"
    expected = (section.name, value_name, "备注")
    table = read_table(contents, header_idx)
    section.header_idx = header_idx
    section.sep_idx = table.sep_idx
    section.ncols = len(table.header)

    def err(message: str, idx: int) -> None:
        issues.append(Issue("format", message, path, idx + 1))

    columns, missing = column_index(table.header, expected)
    if missing:
        err(
            f"进度表缺列：{'、'.join(missing)}；「## {section.name}」下的表头应是"
            f"「| {' | '.join(expected)} |」",
            header_idx,
        )
        return
    section.columns = columns
    if table.sep_idx is None:
        err("表头下面缺分隔行（| --- | --- | --- |）", header_idx)
        return

    seen: dict[int, int] = {}
    id_col, value_col, note_col = columns[section.name], columns[value_name], columns["备注"]
    for idx, cells in table.rows:
        if len(cells) != len(table.header):
            err(f"这一行有 {len(cells)} 列，表头有 {len(table.header)} 列", idx)
            continue
        ok = True
        raw_id = cells[id_col]
        im = PROGRESS_ID_RE.match(raw_id)
        if im is None:
            err(f"编号「{raw_id}」写法不对；这张表里写 {letter}-<序号>", idx)
            continue
        if im.group("kind") == other_letter:
            what = "主线表里写了场景编号" if section.name == "主线" else "场景表里写了主线编号"
            err(f"{what} {raw_id}；主线进度写在「## 主线」，场景进度写在「## 场景」", idx)
            continue
        num = int(im.group("num"))
        if cells[value_col] not in allowed:
            err(
                f"{raw_id} 的{value_name}「{cells[value_col]}」不认识；可用：{'、'.join(allowed)}",
                idx,
            )
            ok = False
        if num in seen:
            err(f"{letter}-{num} 出现了两行（第 {seen[num] + 1} 行已有）", idx)
            ok = False
        else:
            seen[num] = idx
        if ok:
            section.rows.append(Row(idx, num, cells, cells[value_col], cells[note_col]))


# ---------------------------------------------------------------------------
# 里程碑文件（milestones.md）
# ---------------------------------------------------------------------------

MILESTONE_COLUMNS = ("键", "名字", "目标日期", "状态")


@dataclass
class MilestoneRow:
    key: str
    name: str
    target: str  # 空字符串表示没写
    status: str
    line: int


@dataclass
class Milestones:
    path: str
    exists: bool = False
    rows: list[MilestoneRow] = field(default_factory=list)

    def get(self, key: str) -> MilestoneRow | None:
        return next((r for r in self.rows if r.key == key), None)


def parse_milestones(text: str | None, *, path: str) -> tuple[Milestones, list[Issue]]:
    """解析 milestones.md。text 为 None 表示文件不存在。表格取文件里的第一张。"""
    milestones = Milestones(path=path)
    if text is None:
        return milestones, []
    milestones.exists = True
    contents = line_contents(split_lines(text))
    issues: list[Issue] = []

    def err(message: str, idx: int) -> None:
        issues.append(Issue("format", message, path, idx + 1))

    inside_fence = fence_tracker()
    header_idx: int | None = None
    for idx, raw in enumerate(contents):
        if inside_fence(raw):
            continue
        if split_row(raw) is not None:
            header_idx = idx
            break
    if header_idx is None:
        return milestones, issues

    table = read_table(contents, header_idx)
    columns, missing = column_index(table.header, MILESTONE_COLUMNS)
    if missing:
        err(
            f"里程碑表缺列：{'、'.join(missing)}；表头应是「| {' | '.join(MILESTONE_COLUMNS)} |」",
            header_idx,
        )
        return milestones, issues
    if table.sep_idx is None:
        err("表头下面缺分隔行（| --- | --- | --- | --- |）", header_idx)
        return milestones, issues

    seen: dict[str, int] = {}
    for idx, cells in table.rows:
        if len(cells) != len(table.header):
            err(f"这一行有 {len(cells)} 列，表头有 {len(table.header)} 列", idx)
            continue
        key = cells[columns["键"]]
        name = cells[columns["名字"]]
        target = cells[columns["目标日期"]]
        status = cells[columns["状态"]]
        ok = True
        if not key:
            err("里程碑的键不能为空", idx)
            ok = False
        elif re.search(r"\s", key):
            err(f"里程碑的键不能含空白：「{key}」", idx)
            ok = False
        elif key in seen:
            err(f"里程碑 {key} 出现了两行（第 {seen[key] + 1} 行已有）", idx)
            ok = False
        if key and key not in seen:
            seen[key] = idx
        if not name:
            err(f"里程碑 {key or '（无键）'} 的名字不能为空", idx)
            ok = False
        if target and not _is_date(target):
            err(f"里程碑 {key or '（无键）'} 的目标日期「{target}」要写成 年-月-日，例如 2027-01-31", idx)
            ok = False
        if status not in MILESTONE_STATUSES:
            err(
                f"里程碑 {key or '（无键）'} 的状态「{status}」不认识；可用：{'、'.join(MILESTONE_STATUSES)}",
                idx,
            )
            ok = False
        if ok:
            milestones.rows.append(MilestoneRow(key, name, target, status, idx + 1))
    return milestones, issues


def _is_date(value: str) -> bool:
    if not DATE_RE.match(value):
        return False
    try:
        datetime.date.fromisoformat(value)
    except ValueError:
        return False
    return True


# ---------------------------------------------------------------------------
# 整个看板的输入
# ---------------------------------------------------------------------------


@dataclass
class Board:
    semantics: str  # 显示用的语义包目录
    modules: list[Module]
    progress: dict[str, Progress]  # 模块键 → 进度（文件不存在时是全默认的空进度）
    milestones: Milestones


def progress_path(semantics_dir: Path, key: str) -> Path:
    return semantics_dir / key / PROGRESS_FILE


def load_board(semantics_dir: Path) -> Board:
    """读场景文件、各模块的 progress.md、milestones.md。有任何格式问题就整体报错，一次列全。"""
    modules, issues = collect_modules(semantics_dir)
    progress: dict[str, Progress] = {}
    for module in modules:
        path = progress_path(semantics_dir, module.key)
        shown = display_path(path)
        text: str | None = None
        if path.is_file():
            try:
                text = path.read_bytes().decode("utf-8")
            except (OSError, UnicodeDecodeError) as exc:
                issues.append(Issue("input", f"读不了进度文件：{exc}", shown))
                progress[module.key] = Progress(path=shown)
                continue
        parsed, found = parse_progress(text, path=shown)
        progress[module.key] = parsed
        issues.extend(found)

    ms_path = semantics_dir / MILESTONES_FILE
    ms_text: str | None = None
    if ms_path.is_file():
        try:
            ms_text = ms_path.read_bytes().decode("utf-8")
        except (OSError, UnicodeDecodeError) as exc:
            issues.append(Issue("input", f"读不了里程碑文件：{exc}", display_path(ms_path)))
    milestones, found = parse_milestones(ms_text, path=display_path(ms_path))
    issues.extend(found)

    if issues:
        raise BoardError(sorted(issues, key=Issue.sort_key))
    return Board(display_path(semantics_dir), modules, progress, milestones)


# ---------------------------------------------------------------------------
# 一致性检查
# ---------------------------------------------------------------------------


def stage_index(stage: str) -> int:
    return STAGES.index(stage)


def check_consistency(board: Board) -> list[Issue]:
    """格式都对之后的一致性检查，返回全部不一致（按文件和行号排序）。"""
    issues: list[Issue] = []
    milestones = board.milestones
    for module in board.modules:
        progress = board.progress[module.key]
        mainline_nums = {m.num for m in module.mainlines}
        scenario_nums = module.scenario_nums()

        # 进度表里有场景文件里没有的编号
        for name, valid, letter in (("主线", mainline_nums, "F"), ("场景", scenario_nums, "S")):
            section = progress.sections.get(name)
            for row in section.rows if section else []:
                if row.num not in valid:
                    issues.append(
                        Issue(
                            "unknown-progress-id",
                            f"进度表里的 {letter}-{row.num} 在 {module.path} 里没有；"
                            "场景文件里删了它，或者编号写错了",
                            progress.path,
                            row.line,
                        )
                    )

        for mainline in module.mainlines:
            stage, _, stage_line = progress.entry("F", mainline.num)
            ref = f"{module.key}/F-{mainline.num}"

            # 主线引用的里程碑要存在；已关闭的里程碑下面的主线都要到「验收通过」
            if mainline.milestone is not None:
                row = milestones.get(mainline.milestone)
                if row is None:
                    if milestones.exists:
                        hint = f"{milestones.path} 里没有这个键"
                    else:
                        hint = f"{milestones.path} 不存在"
                    issues.append(
                        Issue(
                            "unknown-milestone",
                            f"主线 {ref} 的里程碑「{mainline.milestone}」不存在：{hint}",
                            module.path,
                            mainline.milestone_line,
                        )
                    )
                elif row.status == CLOSED and stage_index(stage) < ACCEPTED_INDEX:
                    issues.append(
                        Issue(
                            "milestone-closed-unfinished",
                            f"里程碑 {row.key} 已关闭，但它下面的主线 {ref} 还在「{stage}」，"
                            "没到「验收通过」；先推进这条主线，或者把里程碑改回「进行中」",
                            milestones.path,
                            row.line,
                        )
                    )

            # 主线到了「验收通过」或更后，下面的场景都要「完成」
            if stage_index(stage) >= ACCEPTED_INDEX:
                unfinished = []
                for scenario in mainline.scenarios:
                    status, _, _ = progress.entry("S", scenario.num)
                    if status != DONE:
                        unfinished.append(f"S-{scenario.num}（{status}）")
                if unfinished:
                    issues.append(
                        Issue(
                            "stage-scenarios-unfinished",
                            f"主线 {ref} 已到「{stage}」，但场景 {'、'.join(unfinished)} 不是「{DONE}」",
                            progress.path,
                            stage_line,
                        )
                    )

        # 「挡住」要写备注
        for mainline in module.mainlines:
            for scenario in mainline.scenarios:
                status, note, line = progress.entry("S", scenario.num)
                if status == BLOCKED and not note:
                    issues.append(
                        Issue(
                            "blocked-without-note",
                            f"场景 {module.key}/S-{scenario.num} 是「{BLOCKED}」，但备注是空的；写明被什么挡住",
                            progress.path,
                            line,
                        )
                    )

    issues.extend(unknown_dependency_issues(board.modules))
    return sorted(issues, key=Issue.sort_key)


# ---------------------------------------------------------------------------
# 视图：把结构和进度合在一起
# ---------------------------------------------------------------------------


@dataclass
class ScenarioView:
    module: str
    num: int
    title: str
    status: str
    note: str

    @property
    def id(self) -> str:
        return task_id(self.module, self.num)

    @property
    def ref(self) -> str:
        return f"{self.module}/S-{self.num}"


@dataclass
class MainlineView:
    module: Module
    mainline: Mainline
    stage: str
    note: str
    scenarios: list[ScenarioView]

    @property
    def id(self) -> str:
        return goal_id(self.module.key, self.mainline.num)

    @property
    def ref(self) -> str:
        return f"{self.module.key}/F-{self.mainline.num}"

    @property
    def deps(self) -> list[str]:
        out: list[str] = []
        for dep in self.mainline.deps:
            gid = goal_id(dep.module or self.module.key, dep.num)
            if gid not in out:
                out.append(gid)
        return out

    def counts(self) -> dict[str, int]:
        counts = {status: 0 for status in STATUSES}
        for scenario in self.scenarios:
            counts[scenario.status] += 1
        return counts


def board_views(board: Board) -> list[MainlineView]:
    """全部主线，按模块目录名排序，模块内按场景文件里的顺序。没写的进度取默认值。"""
    views: list[MainlineView] = []
    for module in board.modules:
        progress = board.progress[module.key]
        for mainline in module.mainlines:
            stage, note, _ = progress.entry("F", mainline.num)
            scenarios = []
            for scenario in mainline.scenarios:
                status, s_note, _ = progress.entry("S", scenario.num)
                scenarios.append(ScenarioView(module.key, scenario.num, scenario.title, status, s_note))
            views.append(MainlineView(module, mainline, stage, note, scenarios))
    return views


# ---------------------------------------------------------------------------
# status
# ---------------------------------------------------------------------------


def mainline_json(view: MainlineView) -> dict[str, Any]:
    return {
        "id": view.id,
        "ref": view.ref,
        "module": view.module.key,
        "num": view.mainline.num,
        "title": view.mainline.title,
        "milestone": view.mainline.milestone,
        "stage": view.stage,
        "note": view.note,
        "deps": view.deps,
        "scenario_counts": view.counts(),
        "scenarios": [
            {"id": s.id, "ref": s.ref, "num": s.num, "title": s.title, "status": s.status, "note": s.note}
            for s in view.scenarios
        ],
        "blocked": [
            {"id": s.id, "ref": s.ref, "num": s.num, "title": s.title, "note": s.note}
            for s in view.scenarios
            if s.status == BLOCKED
        ],
    }


def build_groups(board: Board, views: list[MainlineView], *, hide_empty: bool, only: str | None) -> list[dict[str, Any]]:
    """按里程碑分组：milestones.md 里的顺序；主线引用了但没定义的键排在后面。"""
    groups: list[dict[str, Any]] = []
    defined = {row.key for row in board.milestones.rows}
    for row in board.milestones.rows:
        groups.append(
            {
                "key": row.key,
                "name": row.name,
                "target": row.target or None,
                "status": row.status,
                "defined": True,
                "mainlines": [v for v in views if v.mainline.milestone == row.key],
            }
        )
    for view in views:
        key = view.mainline.milestone
        if key is not None and key not in defined and not any(g["key"] == key for g in groups):
            groups.append(
                {
                    "key": key,
                    "name": None,
                    "target": None,
                    "status": None,
                    "defined": False,
                    "mainlines": [v for v in views if v.mainline.milestone == key],
                }
            )
    if only is not None:
        groups = [g for g in groups if g["key"] == only]
    elif hide_empty:
        groups = [g for g in groups if g["mainlines"]]
    return groups


def group_heading(group: dict[str, Any]) -> str:
    if not group["defined"]:
        return f"{group['key']}（{MILESTONES_FILE} 里没有这个里程碑）"
    parts = [group["status"]]
    if group["target"]:
        parts.append(f"目标 {group['target']}")
    return f"{group['key']} {group['name']}（{'，'.join(parts)}）"


def mainline_lines(view: MainlineView) -> list[str]:
    counts = view.counts()
    count_text = "，".join(f"{status} {counts[status]}" for status in reversed(STATUSES))
    scenarios_text = f"场景 {count_text}" if view.scenarios else "没有场景"
    lines = [f"  {view.ref} {view.mainline.title}：{view.stage}。{scenarios_text}。"]
    if view.note:
        lines.append(f"    备注：{view.note}")
    for scenario in view.scenarios:
        if scenario.status == BLOCKED:
            lines.append(f"    挡住：S-{scenario.num} {scenario.title}：{scenario.note}")
    return lines


def run_status(args: argparse.Namespace) -> "Report":
    board = load_board(Path(args.semantics))
    warnings = check_consistency(board)
    views = board_views(board)

    module_keys = [m.key for m in board.modules]
    if args.module is not None and args.module not in module_keys:
        raise fail("input", f"没有模块 {args.module}；现有模块：{'、'.join(module_keys)}")
    known_milestones = {r.key for r in board.milestones.rows} | {
        v.mainline.milestone for v in views if v.mainline.milestone is not None
    }
    if args.milestone is not None and args.milestone not in known_milestones:
        listed = "、".join(sorted(known_milestones)) or "（一个都没有）"
        raise fail("input", f"没有里程碑 {args.milestone}；现有：{listed}")

    if args.module is not None:
        views = [v for v in views if v.module.key == args.module]
    if args.milestone is not None:
        views = [v for v in views if v.mainline.milestone == args.milestone]
    filtered = args.module is not None or args.milestone is not None

    groups = build_groups(board, views, hide_empty=filtered, only=args.milestone)
    unassigned = [] if args.milestone is not None else [v for v in views if v.mainline.milestone is None]

    scenario_total = sum(len(v.scenarios) for v in views)
    totals = {
        "mainlines": len(views),
        "scenarios": scenario_total,
        "stages": {stage: sum(1 for v in views if v.stage == stage) for stage in STAGES},
        "scenario_status": {
            status: sum(1 for v in views for s in v.scenarios if s.status == status) for status in STATUSES
        },
    }

    lines: list[str] = []
    scope = "、".join(
        part
        for part in (
            f"里程碑 {args.milestone}" if args.milestone is not None else "",
            f"模块 {args.module}" if args.module is not None else "",
        )
        if part
    )
    head = f"进度：{len(views)} 条主线，{scenario_total} 个场景"
    if scope:
        head += f"（只看{scope}）"
    lines.append(head)
    stage_text = "，".join(f"{stage} {totals['stages'][stage]}" for stage in STAGES)
    lines.append(f"阶段：{stage_text}")
    for group in groups:
        lines.append("")
        lines.append(group_heading(group))
        if not group["mainlines"]:
            lines.append("  没有主线")
        for view in group["mainlines"]:
            lines.extend(mainline_lines(view))
    if unassigned:
        lines.append("")
        lines.append("未归入里程碑")
        for view in unassigned:
            lines.extend(mainline_lines(view))

    data = {
        "semantics": board.semantics,
        "filter": {"milestone": args.milestone, "module": args.module},
        "totals": totals,
        "milestones": [
            {**{k: v for k, v in g.items() if k != "mainlines"}, "mainlines": [mainline_json(v) for v in g["mainlines"]]}
            for g in groups
        ],
        "no_milestone": [mainline_json(v) for v in unassigned],
    }
    return Report("status", EXIT_OK, "ok", data=data, body=lines, warnings=warnings)


# ---------------------------------------------------------------------------
# check
# ---------------------------------------------------------------------------


def run_check(args: argparse.Namespace) -> "Report":
    board = load_board(Path(args.semantics))
    problems = check_consistency(board)
    counts = {
        "modules": len(board.modules),
        "mainlines": sum(len(m.mainlines) for m in board.modules),
        "scenarios": sum(len(m.scenario_nums()) for m in board.modules),
        "milestones": len(board.milestones.rows),
    }
    data = {"semantics": board.semantics, "modules": [m.key for m in board.modules], "counts": counts}
    scope = (
        f"{counts['modules']} 个模块，{counts['mainlines']} 条主线，"
        f"{counts['scenarios']} 个场景，{counts['milestones']} 个里程碑"
    )
    if not problems:
        return Report("check", EXIT_OK, "ok", f"一致：{scope}。", data=data)
    return Report(
        "check",
        EXIT_DRIFT,
        "drift",
        f"不一致：{len(problems)} 处（{scope}）。",
        data=data,
        inconsistencies=problems,
    )


# ---------------------------------------------------------------------------
# export：生成 vibe-map 的输入 JSON
# ---------------------------------------------------------------------------


def load_template() -> dict[str, Any]:
    path = Path(__file__).resolve().with_name(TEMPLATE_FILE)
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        raise fail("template", f"读不了配置模板 {path}：{exc}")
    if not isinstance(data, dict) or not data.get("closure_tiers"):
        raise fail("template", f"配置模板 {path} 不是 vmap 的 config 块")
    return data


def build_vmap_state(board: Board, *, project_name: str) -> dict[str, Any]:
    """生成 vibe-map 的输入。纯函数：同一份输入生成两次，结果逐字节相同。

    模块 → product；里程碑 → release；主线 → goal；场景 → task。
    """
    config = load_template()
    config["products"] = [
        {"key": m.key, "label": {"en": m.key, "zh": m.display}} for m in board.modules
    ]
    releases = []
    for row in board.milestones.rows:
        release: dict[str, Any] = {"key": row.key, "label": {"en": row.key, "zh": row.name}}
        if row.target:
            release["target"] = row.target
        release["status"] = MILESTONE_RELEASE[row.status]
        releases.append(release)

    goals: list[dict[str, Any]] = []
    tasks: list[dict[str, Any]] = []
    for view in board_views(board):
        goal: dict[str, Any] = {
            "id": view.id,
            "title": view.mainline.title,
            "description": view.note,
            "deps": view.deps,
            "closure": STAGE_CLOSURE[view.stage],
            "formal": "none",
            "product": view.module.key,
        }
        if view.mainline.milestone is not None:
            goal["milestone"] = view.mainline.milestone
        goal.update(
            {
                "issue_count": 0,
                "focus": False,
                "archived": False,
                "promoted_at": {},
                "regression_testable": False,
                "tests": [],
                "docs": [view.module.path],
            }
        )
        goals.append(goal)
        for scenario in view.scenarios:
            tasks.append(
                {
                    "id": scenario.id,
                    "goal": view.id,
                    "title": scenario.title,
                    "status": STATUS_TASK[scenario.status],
                    "deps": [],
                    "notes": scenario.note,
                    "regression_testable": False,
                    "tests": [],
                    "docs": [view.module.path],
                }
            )

    state: dict[str, Any] = {"config": config, "project": {"name": project_name, "description": ""}}
    if releases:
        state["releases"] = releases
    state["goals"] = goals
    state["tasks"] = tasks
    return state


def state_text(state: dict[str, Any]) -> str:
    return json.dumps(state, ensure_ascii=False, indent=2) + "\n"


def prepare_state(args: argparse.Namespace) -> tuple[Board, str, list[Issue]]:
    """export 和 render 共用：读输入，拦住会让 JSON 指向不存在对象的不一致，生成 JSON 文本。

    其余的不一致不拦，作为警告返回。
    """
    board = load_board(Path(args.semantics))
    problems = check_consistency(board)
    blocking = [p for p in problems if p.code in BLOCKING_CODES]
    if blocking:
        raise BoardError(blocking)
    warnings = [p for p in problems if p.code not in BLOCKING_CODES]
    return board, state_text(build_vmap_state(board, project_name=args.name)), warnings


def run_export(args: argparse.Namespace) -> "Report":
    board, text, warnings = prepare_state(args)
    out = Path(args.out)
    try:
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_text(text, encoding="utf-8", newline="\n")
    except OSError as exc:
        raise fail("input", f"写不了 {args.out}：{exc}")
    return Report(
        "export",
        EXIT_OK,
        "ok",
        f"已导出到 {args.out}。",
        data={"semantics": board.semantics, "out": args.out, "bytes": len(text.encode("utf-8"))},
        warnings=warnings,
    )


# ---------------------------------------------------------------------------
# render：只有这条需要 vmap
# ---------------------------------------------------------------------------


def vmap_command() -> list[str] | None:
    override = os.environ.get(VMAP_ENV)
    if override:
        command = shlex.split(override)
        if not command:
            return None
        if os.sep in command[0] and not os.path.isabs(command[0]):
            command[0] = os.path.abspath(command[0])  # 下面会换工作目录，相对路径要先定下来
        return command
    found = shutil.which("vmap")
    return [found] if found else None


def require_vmap() -> list[str]:
    command = vmap_command()
    if command is None:
        raise fail(
            "vmap-not-found",
            f"找不到 vmap：装好 vmap（v0.7.2 及以上）并放进 PATH，或把环境变量 {VMAP_ENV} 设成它的路径。"
            "Intel 芯片的 Mac 没有预编译版本，需要自己编译",
        )
    return command


def run_vmap(args: list[str], *, cwd: Path) -> str:
    command = require_vmap()
    try:
        proc = subprocess.run(
            [*command, *args],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
            cwd=cwd,
        )
    except OSError as exc:
        raise fail("vmap-not-found", f"无法运行 vmap（{exc}）；检查 PATH 或 {VMAP_ENV}")
    output = (proc.stdout + proc.stderr).strip()
    if proc.returncode != 0:
        raise fail("vmap-failed", f"vmap {args[0]} 失败（退出码 {proc.returncode}）：{output}")
    return output


def run_render(args: argparse.Namespace) -> "Report":
    board, text, warnings = prepare_state(args)
    require_vmap()
    out = Path(args.out).resolve()
    out.parent.mkdir(parents=True, exist_ok=True)
    # JSON 和 vmap 的工作目录都放在临时目录里：用完即删，仓库里不会留下状态文件或 .vmap/
    with tempfile.TemporaryDirectory(prefix="board-") as tmp:
        staged = Path(tmp) / "vibe-map.json"
        staged.write_text(text, encoding="utf-8", newline="\n")
        run_vmap(["render", "--file", str(staged), "--out", str(out)], cwd=Path(tmp))
    if not out.is_file() or out.stat().st_size == 0:
        raise fail("vmap-failed", "vmap render 没有产出页面", args.out)
    return Report(
        "render",
        EXIT_OK,
        "ok",
        f"已渲染到 {args.out}。",
        data={"semantics": board.semantics, "out": args.out, "bytes": out.stat().st_size},
        warnings=warnings,
    )


# ---------------------------------------------------------------------------
# set：改一条进度
# ---------------------------------------------------------------------------

TARGET_RE = re.compile(r"^(?P<module>[^/\s]+)/(?P<kind>[FSfs])-(?P<num>\d+)$")


@dataclass
class SetResult:
    text: str
    changed: bool
    row_created: bool
    previous_value: str
    previous_note: str


def _eol(lines: list[str]) -> str:
    for line in lines:
        ending = line[len(line.rstrip("\r\n")) :]
        if ending:
            return ending
    return "\n"


def _table_head(section: str) -> tuple[str, str]:
    letter, value_name, _ = SECTION_SPECS[section]
    return format_row([section, value_name, "备注"]), format_row(["---", "---", "---"])


def new_progress_skeleton(display: str) -> str:
    """没有 progress.md 时的样子：两张表头齐全的空表。"""
    out = [f"# {display}：进度", ""]
    for section in ("主线", "场景"):
        header, sep = _table_head(section)
        out += [f"## {section}", "", header, sep, ""]
    return "\n".join(out[:-1]) + "\n"


def _reparse(text: str, path: str) -> Progress:
    progress, issues = parse_progress(text, path=path)
    if issues:
        raise BoardError(issues)
    return progress


def set_progress(
    text: str,
    *,
    path: str,
    kind: str,
    num: int,
    value: str,
    note: str | None,
) -> SetResult:
    """在 progress.md 的文本里改一条进度，返回新文本。

    已有的行原地更新；没有的行插在第一个编号更大的行前面，没有更大的就接在表尾；
    其他行的字节不动。note 为 None 时保留原备注。
    """
    section_name = "主线" if kind == "F" else "场景"
    letter, value_name, _ = SECTION_SPECS[section_name]
    progress = _reparse(text, path)
    nl = _eol(progress.lines)
    section = progress.sections.get(section_name)

    # 节或表不存在：先补出空表，再走同一条插入路径
    if section is None:
        if text and not text.endswith(("\n", "\r")):
            text += nl
        header, sep = _table_head(section_name)
        if text.strip() and not text.endswith((nl + nl, "\n\n")):
            text += nl
        text += nl.join([f"## {section_name}", "", header, sep]) + nl
        progress = _reparse(text, path)
        section = progress.sections[section_name]
    elif section.header_idx is None:
        header, sep = _table_head(section_name)
        lines = list(progress.lines)
        at = section.heading_idx + 1
        if lines[section.heading_idx].rstrip("\r\n") == lines[section.heading_idx]:
            lines[section.heading_idx] += nl  # 标题是最后一行且没有行尾
        block = [nl, header + nl, sep + nl]
        if at < len(lines) and lines[at].strip():
            block.append(nl)
        lines[at:at] = block
        text = "".join(lines)
        progress = _reparse(text, path)
        section = progress.sections[section_name]

    lines = list(progress.lines)
    existing = section.row(num)
    columns = section.columns
    ref = f"{letter}-{num}"
    if existing is not None:
        new_note = existing.note if note is None else note
        if existing.value == value and existing.note == new_note:
            return SetResult(text, False, False, existing.value, existing.note)
        cells = list(existing.cells)
        cells[columns[value_name]] = value
        cells[columns["备注"]] = new_note
        old_line = lines[existing.idx]
        ending = old_line[len(old_line.rstrip("\r\n")) :]
        lines[existing.idx] = format_row(cells) + ending
        return SetResult("".join(lines), True, False, existing.value, existing.note)

    cells = [""] * section.ncols
    cells[columns[section_name]] = ref
    cells[columns[value_name]] = value
    cells[columns["备注"]] = note or ""
    later = next((r for r in section.rows if r.num > num), None)
    if later is not None:
        at = later.idx
    elif section.rows:
        at = section.rows[-1].idx + 1
    else:
        at = (section.sep_idx if section.sep_idx is not None else section.header_idx) + 1  # type: ignore[operator]
    if at > 0 and at <= len(lines) and lines[at - 1].rstrip("\r\n") == lines[at - 1]:
        lines[at - 1] += nl  # 插在没有行尾的最后一行后面
    lines.insert(at, format_row(cells) + nl)
    default = DEFAULT_STAGE if kind == "F" else DEFAULT_STATUS
    return SetResult("".join(lines), True, True, default, "")


def parse_target(target: str) -> tuple[str, str, int]:
    m = TARGET_RE.match(target)
    if m is None:
        raise UsageError(
            f"目标要写成 <模块目录名>/F-<序号>（主线）或 <模块目录名>/S-<序号>（场景），现在是「{target}」"
        )
    return m.group("module"), m.group("kind").upper(), int(m.group("num"))


def run_set(args: argparse.Namespace) -> "Report":
    module_key, kind, num = parse_target(args.target)
    value = args.value
    allowed = STAGES if kind == "F" else STATUSES
    what = "阶段" if kind == "F" else "状态"
    if value not in allowed:
        raise UsageError(f"{what}「{value}」不认识；{'主线' if kind == 'F' else '场景'}的{what}只能是：{'、'.join(allowed)}")
    note = None if args.note is None else args.note.strip()
    if note is not None and re.search(r"[\r\n]", note):
        raise UsageError("--note 不能换行；备注写在表格的一格里")

    semantics_dir = Path(args.semantics)
    scenarios_file = semantics_dir / module_key / SCENARIOS_FILE
    if module_key.startswith(".") or not scenarios_file.is_file():
        known: list[str] = []
        if semantics_dir.is_dir():
            known = sorted(
                c.name
                for c in semantics_dir.iterdir()
                if c.is_dir() and not c.name.startswith(".") and (c / SCENARIOS_FILE).is_file()
            )
        listed = "、".join(known) if known else "（一个都没有）"
        raise fail("input", f"没有模块 {module_key}（找不到 {display_path(scenarios_file)}）；现有模块：{listed}")
    shown_scenarios = display_path(scenarios_file)
    module, issues = parse_scenarios(read_text_file(scenarios_file), key=module_key, path=shown_scenarios)
    if issues:
        raise BoardError(issues)
    if kind == "F":
        found = module.mainline(num) is not None
    else:
        found = num in module.scenario_nums()
    if not found:
        raise fail(
            "unknown-id",
            f"{'主线 F' if kind == 'F' else '场景 S'}-{num} 在 {shown_scenarios} 里没有；"
            "编号以场景文件为准，先在那里写出来",
        )

    path = progress_path(semantics_dir, module_key)
    shown = display_path(path)
    file_created = not path.is_file()
    text = new_progress_skeleton(module.display) if file_created else read_text_file(path)

    progress = _reparse(text, shown)
    section = progress.sections.get("主线" if kind == "F" else "场景")
    existing_row = section.row(num) if section else None
    final_note = (existing_row.note if existing_row else "") if note is None else note
    if kind == "S" and value == BLOCKED and not final_note:
        raise UsageError(f"场景标「{BLOCKED}」时要写明被什么挡住：加上 --note <文本>")

    result = set_progress(text, path=shown, kind=kind, num=num, value=value, note=note)
    written = False
    if result.changed or file_created:
        try:
            path.write_bytes(result.text.encode("utf-8"))
        except OSError as exc:
            raise fail("input", f"写不了进度文件：{exc}", shown)
        written = True

    ref = f"{module_key}/{kind}-{num}"
    saved_value, saved_note, _ = parse_progress(result.text, path=shown)[0].entry(kind, num)
    if not written:
        summary = f"{ref} 已经是「{value}」，文件没有改动。"
    elif result.row_created:
        summary = f"{ref}：{value}（在 {shown} 里新增了一行）。"
        if file_created:
            summary = f"{ref}：{value}（新建了 {shown}）。"
    elif result.previous_value != value:
        summary = f"{ref}：{result.previous_value} → {value}。"
    else:
        summary = f"{ref}：备注已更新。"
    return Report(
        "set",
        EXIT_OK,
        "ok",
        summary if summary.endswith("。") else summary + "。",
        data={
            "target": ref,
            "module": module_key,
            "id": goal_id(module_key, num) if kind == "F" else task_id(module_key, num),
            "kind": "mainline" if kind == "F" else "scenario",
            "value": saved_value,
            "note": saved_note,
            "previous": {"value": result.previous_value, "note": result.previous_note},
            "changed": written,
            "row_created": result.row_created,
            "file_created": file_created,
            "file": shown,
        },
        next=["python3 " + display_path(Path(__file__)) + " check"],
    )


# ---------------------------------------------------------------------------
# 报告和命令行
# ---------------------------------------------------------------------------


@dataclass
class Report:
    command: str
    exit_code: int
    status: str  # ok | drift | error
    summary: str = ""
    data: dict[str, Any] = field(default_factory=dict)
    body: list[str] = field(default_factory=list)  # status 的正文
    issues: list[Issue] = field(default_factory=list)  # 输入读不了、格式错误、用法错误
    inconsistencies: list[Issue] = field(default_factory=list)  # check 发现的不一致
    warnings: list[Issue] = field(default_factory=list)  # 不影响结果的不一致
    next: list[str] = field(default_factory=list)

    def to_json(self) -> dict[str, Any]:
        return {
            "command": self.command,
            "ok": self.status == "ok",
            "status": self.status,
            "exit_code": self.exit_code,
            **self.data,
            "errors": [i.to_json() for i in self.issues],
            "inconsistencies": [i.to_json() for i in self.inconsistencies],
            "warnings": [i.to_json() for i in self.warnings],
            "next": self.next,
        }


def error_report(command: str, issues: list[Issue], exit_code: int = EXIT_ERROR) -> Report:
    return Report(command, exit_code, "error", "失败。", issues=issues)


def emit(report: Report, json_mode: bool) -> None:
    """人读的内容在 --json 时走标准错误，标准输出只留一份 JSON。"""
    out = sys.stderr if json_mode or report.status == "error" else sys.stdout
    if report.summary:
        print(report.summary, file=out)
    for line in report.body:
        print(line, file=out)
    for issue in report.inconsistencies:
        print(f"  ! {issue.text()}", file=out)
    for issue in report.issues:
        print(f"错误：{issue.text()}", file=sys.stderr)
    for issue in report.warnings:
        print(f"警告：{issue.text()}", file=sys.stderr)
    for step in report.next:
        print(f"下一步：{step}", file=out)
    if json_mode:
        print(json.dumps(report.to_json(), ensure_ascii=False, indent=2), file=sys.stdout)


def build_parser() -> argparse.ArgumentParser:
    common = argparse.ArgumentParser(add_help=False, allow_abbrev=False)
    common.add_argument(
        "--semantics",
        default=DEFAULT_SEMANTICS,
        metavar="目录",
        help=f"语义包目录（默认 {DEFAULT_SEMANTICS}）",
    )
    common.add_argument(
        "--json",
        action="store_true",
        help="标准输出只打一份 JSON；给人看的内容改走标准错误",
    )
    named = argparse.ArgumentParser(add_help=False, allow_abbrev=False)
    named.add_argument(
        "--name",
        default=DEFAULT_PROJECT_NAME,
        metavar="项目名",
        help=f"写进页面标题的项目名（默认「{DEFAULT_PROJECT_NAME}」）",
    )

    parser = argparse.ArgumentParser(
        prog="board.py",
        allow_abbrev=False,
        description="项目看板：读语义包里的主线、场景、进度和里程碑，检查、查看、修改，并渲染成页面。",
        epilog="退出码：0 成功；1 输入读不了或格式错误；2 用法错误；3 check 发现不一致。",
    )
    sub = parser.add_subparsers(dest="command", required=True, metavar="命令")

    sub.add_parser("check", parents=[common], allow_abbrev=False, help="检查一致性；不一致时退出 3")

    p = sub.add_parser("status", parents=[common], allow_abbrev=False, help="打印进度摘要，按里程碑分组")
    p.add_argument("--milestone", metavar="键", help="只看这个里程碑")
    p.add_argument("--module", metavar="模块目录名", help="只看这个模块")

    p = sub.add_parser("set", parents=[common], allow_abbrev=False, help="改一条进度")
    p.add_argument("target", metavar="<模块>/<F-n 或 S-n>", help="例如 lending/S-1、lending/F-2")
    p.add_argument(
        "value",
        metavar="值",
        help=f"主线写阶段（{'、'.join(STAGES)}）；场景写状态（{'、'.join(STATUSES)}）",
    )
    p.add_argument("--note", metavar="文本", help="备注；不写就保留原来的，写空串清掉")

    p = sub.add_parser(
        "export", parents=[common, named], allow_abbrev=False, help="把生成的 vibe-map JSON 写到指定文件，供排查"
    )
    p.add_argument("--out", required=True, metavar="文件", help="JSON 输出路径")

    p = sub.add_parser(
        "render", parents=[common, named], allow_abbrev=False, help="调 vmap render 渲染成 HTML 页面（需要 vmap）"
    )
    p.add_argument("--out", required=True, metavar="路径", help="HTML 输出路径")
    return parser


HANDLERS = {
    "check": run_check,
    "status": run_status,
    "set": run_set,
    "export": run_export,
    "render": run_render,
}


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    try:
        args = parser.parse_args(argv)
    except SystemExit as exc:
        return exc.code if isinstance(exc.code, int) else EXIT_USAGE
    try:
        report = HANDLERS[args.command](args)
    except BoardError as exc:
        report = error_report(args.command, exc.issues)
    except UsageError as exc:
        report = error_report(args.command, [Issue("usage", exc.message)], EXIT_USAGE)
    emit(report, args.json)
    return report.exit_code


if __name__ == "__main__":
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8")  # type: ignore[union-attr]
        except (AttributeError, ValueError):
            pass
    sys.exit(main())
