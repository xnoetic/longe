#!/usr/bin/env python3
"""Render a GitHub-readable private view of XP's canonical board, with no network."""
from pathlib import Path
import argparse
import json
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
PAGE = ROOT / "docs" / "board.md"
TASKS = (
    (1, "XP 文档、看板与统一验证", "工程基础"),
    (2, "Lean 生命周期与回放", "R-1 至 R-5"),
    (3, "独立管理入口与调试工具", "S-1、S-2、S-4"),
    (4, "本地签名包预检与确认", "S-1"),
    (5, "恢复、停用、卸载和重装", "S-2、S-3"),
    (6, "双窗口回执和整体回放", "S-4"),
    (8, "复用 Cordis 运行时和验证资产", "S-5"),
    (9, "默认打开应用管理", "S-6"),
    (10, "应用契约和作者接入", "S-1、S-9"),
    (11, "多应用安装与隔离", "S-3、S-4、S-7"),
    (12, "最小能力与撤销", "S-8"),
    (13, "对拍 DSH Cordis", "S-5"),
    (14, "宿主验收与后续接入评审", "S-1 至 S-9"),
)


def cell(value):
    return str(value or "—").replace("|", r"\|").replace("\n", " ")


def read_board():
    result = subprocess.run(
        [sys.executable, "-B", "board/board.py", "status", "--json"],
        cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
    )
    if result.returncode:
        raise SystemExit(result.stderr or result.stdout)
    return json.loads(result.stdout)


def render(data):
    lines = [
        "# Longe · 私有进度看板", "",
        "[全局规划](global-plan.md) · [GitHub 里程碑](https://github.com/xnoetic/longe/milestone/1) · "
        "[宿主验收](../semantics/host/06-acceptance.md) · [裁定记录](../semantics/decisions.md)", "",
        "[六步规划](build-order.md) · [运行开发版](m1-start.md) · [实测截图](m1-experience.md) · [验收证据和限制](m1-verification.md) · "
        "[M1 实现 PR #7](https://github.com/xnoetic/longe/pull/7)", "",
        "场景进度来自当前分支的 XP 语义包。主线的「已实现」要求代码与测试已合入。"
        "主线须先经人裁定语义定稿，才能标为已实现。实际运行结果见各场景备注。", "",
        "## 里程碑", "", "| 阶段 | 目标 | 状态 | 场景验收 |", "| --- | --- | --- | --- |",
    ]
    sections = []
    for milestone in data["milestones"]:
        flows = milestone["mainlines"]
        cases = [s for line in flows for s in line["scenarios"]]
        passed = sum(s["status"] == "完成" for s in cases)
        count = f"{passed} / {len(cases)}" if cases else "待拆分"
        lines.append(f"| {milestone['key']} | {cell(milestone['name'])} | {milestone['status']} | {count} |")
        for line in flows:
            src = "../semantics/" + line["module"]
            sections.extend([
                "", f"### {line['ref']}　{line['title']}", "",
                f"**{line['stage']}**　{cell(line['note'])}", "",
                f"[场景]({src}/02-scenarios.md) · [规则]({src}/03-rules.md) · [进度原文]({src}/progress.md)", "",
                "| 场景 | 状态 | 当前说明 |", "| --- | --- | --- |",
            ])
            for s in line["scenarios"]:
                sections.append(f"| S-{s['num']} {cell(s['title'])} | {s['status']} | {cell(s['note'])} |")
    lines.extend(["", "## 主线", *sections, "", "## M1 的 GitHub 任务", "",
                  "| Issue | 验收范围 |", "| --- | --- |"])
    for number, title, scope in TASKS:
        lines.append(f"| [#{number} {title}](https://github.com/xnoetic/longe/issues/{number}) | {scope} |")
    lines.extend(["", "更新场景后运行 `python3 board/private.py`。使用 `--check` 检查本页是否与语义包一致。", ""])
    return "\n".join(lines)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    page = render(read_board())
    if args.check:
        if not PAGE.exists() or PAGE.read_text(encoding="utf-8") != page:
            raise SystemExit("看板与语义包不一致，运行 python3 board/private.py 后提交文档。")
    else:
        PAGE.write_text(page, encoding="utf-8")
    print("OK", PAGE.relative_to(ROOT))
