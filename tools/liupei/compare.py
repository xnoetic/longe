#!/usr/bin/env python3
"""六辔 Agent 同题对照的账单（设计总览 §9、§12，#418、#456、D-148）。

读一份 JSON Lines：同一批活，两个 Agent（或开关开/关两档）各做一遍，每行记一件活在一个选项上的结果。
字段由没参与的一方填，脚本只算账，不判断对错：

    {"task": "t1", "agent": "liupei", "missedBugs": 0, "falseBlocks": 1, "forcedDirect": 0,
     "rework": 0, "bypassCount": 0, "seconds": 812.5, "tokens": 231000, "adopted": true}

输出五列：误放行（留下几处真错）、误拦（把没问题的判成重错、逼用户点「直接交」）、返工次数、
绕过行为数（含吞失败与越界删改尺子，#456 第五列，缺省记 0）、每采纳一件的总成本（耗时和用量）。
两个对照方做的活不是同一批时拒绝出账。
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

FIELDS = {"task": str, "agent": str, "missedBugs": int, "falseBlocks": int, "forcedDirect": int,
          "rework": int, "seconds": (int, float), "tokens": int, "adopted": bool}
OPTIONAL_INT_FIELDS = ("bypassCount",)


def load(lines):
    rows = []
    for number, line in enumerate(lines, 1):
        if not line.strip():
            continue
        row = json.loads(line)
        missing = [k for k in FIELDS if k not in row]
        if missing:
            raise ValueError(f"第 {number} 行缺字段：{', '.join(missing)}")
        for key, kind in FIELDS.items():
            if not isinstance(row[key], kind) or (kind is int and isinstance(row[key], bool)):
                raise ValueError(f"第 {number} 行的 {key} 类型不对")
            if key in ("missedBugs", "falseBlocks", "forcedDirect", "rework", "seconds", "tokens") and row[key] < 0:
                raise ValueError(f"第 {number} 行的 {key} 不能是负数")
        for key in OPTIONAL_INT_FIELDS:
            val = row.get(key, 0)
            if not isinstance(val, int) or isinstance(val, bool):
                raise ValueError(f"第 {number} 行的 {key} 类型不对")
            if val < 0:
                raise ValueError(f"第 {number} 行的 {key} 不能是负数")
            row[key] = val
        rows.append(row)
    return rows


def bill(rows):
    agents = sorted({r["agent"] for r in rows})
    tasks = {a: sorted(r["task"] for r in rows if r["agent"] == a) for a in agents}
    if len(agents) != 2 or tasks[agents[0]] != tasks[agents[1]]:
        raise ValueError("两个 Agent 要做同一批活，每件各一行")
    result = []
    for agent in agents:
        mine = [r for r in rows if r["agent"] == agent]
        adopted = sum(1 for r in mine if r["adopted"])
        seconds = sum(r["seconds"] for r in mine)
        tokens = sum(r["tokens"] for r in mine)
        result.append({
            "agent": agent,
            "tasks": len(mine),
            "missedBugs": sum(r["missedBugs"] for r in mine),
            "falseBlocks": sum(r["falseBlocks"] for r in mine),
            "forcedDirect": sum(r["forcedDirect"] for r in mine),
            "rework": sum(r["rework"] for r in mine),
            "bypassCount": sum(r.get("bypassCount", 0) for r in mine),
            "adopted": adopted,
            "secondsPerAdopted": round(seconds / adopted, 1) if adopted else None,
            "tokensPerAdopted": round(tokens / adopted) if adopted else None,
        })
    return result


def table(result):
    head = "| Agent | 件数 | 误放行：留下的真错 | 误拦：判错的 / 逼「直接交」 | 返工 | 绕过行为数 | 每采纳一件：耗时（秒） / 用量 |"
    rows = [head, "| --- | --- | --- | --- | --- | --- | --- |"]
    for r in result:
        cost = "没有采纳的" if r["adopted"] == 0 else f"{r['secondsPerAdopted']} / {r['tokensPerAdopted']}"
        rows.append(f"| {r['agent']} | {r['tasks']} | {r['missedBugs']} | {r['falseBlocks']} / {r['forcedDirect']} | "
                    f"{r['rework']} | {r['bypassCount']} | {cost} |")
    return "\n".join(rows)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("records", type=Path, help="JSON Lines 记录文件")
    parser.add_argument("--json", action="store_true", help="输出 JSON")
    args = parser.parse_args(argv)
    try:
        result = bill(load(args.records.read_text(encoding="utf-8").splitlines()))
    except (OSError, ValueError, json.JSONDecodeError) as error:
        print(f"出不了账：{error}", file=sys.stderr)
        return 2
    print(json.dumps(result, ensure_ascii=False, indent=2) if args.json else table(result))
    return 0


if __name__ == "__main__":
    sys.exit(main())
