#!/usr/bin/env python3
"""#281. Offline consistency check and manual drift review for yetone/alma borrowings.

Offline mode (safe for build/verify.sh and unit tests, never accesses the network):
    python3 -B build/review-alma.py --check
    python3 -B build/review-alma.py --compare-tree /path/to/alma-tree.json

Manual review mode (run only by humans/agents before starting an Alma-borrowed issue;
uses `gh api` and MUST NOT be invoked by build/verify.sh per D-20):
    python3 -B build/review-alma.py --compare-sha <commit-sha>
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path, PurePosixPath
import re
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_BASELINE = Path("tests/alma/baselines.json")
DEFAULT_REFERENCE = Path("docs/alma-reference.md")
DEFAULT_NOTICES = Path("THIRD-PARTY-NOTICES.md")

ALLOWED_BORROWINGS = ("只借思路", "移植测试向量", "移植代码或正则")
ATTRIBUTION_BORROWINGS = ("移植测试向量", "移植代码或正则")
REQUIRED_SECTIONS = ("哪一版对哪一版", "完整对照表", "刻意没抄的部分", "复看节奏与许可边界")

HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
PERMALINK_RE = re.compile(
    r"^\[`([^`]+)`\]\(https://github\.com/yetone/alma/blob/([0-9a-f]{40})/([^)\s]+)\)$"
)
BLOB_CELL_RE = re.compile(r"^`([0-9a-f]{40})`$")
ISSUE_LINK_RE = re.compile(r"\[#(\d+)\]\(https://github\.com/xnoetic/longe/issues/(\d+)\)")

STOP_TOKENS = {
    "ts", "tsx", "js", "mjs", "go", "md", "json", "txt", "test", "tests", "spec",
    "lib", "src", "docs", "electron", "shared", "internal", "server", "postmortem",
    "index", "core", "auto", "check", "file", "files", "what", "from", "that",
    "with", "when", "into", "over", "after", "before", "never", "still", "more",
    "only", "same", "alma", "added", "design", "contract", "testdata", "support",
}


def is_safe_rel_path(path_str: str) -> bool:
    if not path_str or path_str.startswith("/") or "\\" in path_str:
        return False
    parts = PurePosixPath(path_str).parts
    return bool(parts) and all(part not in ("", ".", "..") for part in parts)


def extract_topic_tokens(path_str: str) -> set[str]:
    stem = PurePosixPath(path_str).name
    # Strip trailing suffixes such as .test.ts, .spec.ts, .md, .go, .ts, .json
    stem = re.sub(r"\.(test|spec)\.[a-z0-9]+$", "", stem, flags=re.I)
    stem = re.sub(r"\.[a-z0-9]+$", "", stem, flags=re.I)
    # Split camelCase before splitting separators
    spaced = re.sub(r"([a-z0-9])([A-Z])", r"\1 \2", stem)
    raw_tokens = re.split(r"[^a-zA-Z0-9]+", spaced.lower())
    return {tok for tok in raw_tokens if len(tok) >= 3 and not tok.isdigit() and tok not in STOP_TOKENS}


def parse_reference_table(doc_text: str) -> tuple[list[dict], list[str]]:
    errors: list[str] = []
    lines = doc_text.splitlines()
    start = None
    for idx, line in enumerate(lines):
        if line.strip() == "## 完整对照表":
            start = idx + 1
            break
    if start is None:
        return [], ["docs/alma-reference.md 缺少「## 完整对照表」一节"]

    end = len(lines)
    for idx in range(start, len(lines)):
        if lines[idx].startswith("## "):
            end = idx
            break

    table_lines = [line.strip() for line in lines[start:end] if line.strip().startswith("|")]
    if len(table_lines) < 3:
        return [], ["docs/alma-reference.md 的「完整对照表」缺少表头或数据行"]

    rows: list[dict] = []
    for row_idx, line in enumerate(table_lines[2:], start=1):
        cells = [cell.strip() for cell in line.strip("|").split("|")]
        if len(cells) != 5:
            errors.append(f"完整对照表第 {row_idx} 行列数不为 5：{line}")
            continue
        issues_cell, path_cell, blob_cell, borrowing_cell, status_cell = cells

        issue_matches = ISSUE_LINK_RE.findall(issues_cell)
        if not issue_matches:
            errors.append(f"完整对照表第 {row_idx} 行缺少有效票号链接：{issues_cell}")
            issues: list[int] = []
        else:
            issues = []
            for label_num, url_num in issue_matches:
                if label_num != url_num:
                    errors.append(f"完整对照表第 {row_idx} 行票号与链接不一致：#{label_num} vs #{url_num}")
                issues.append(int(label_num))

        pm = PERMALINK_RE.match(path_cell)
        if not pm:
            errors.append(f"完整对照表第 {row_idx} 行不是完整的 40 位 SHA 永久链接：{path_cell}")
            continue
        label_path, commit_sha, url_path = pm.groups()
        if label_path != url_path:
            errors.append(f"完整对照表第 {row_idx} 行显示路径与链接路径不一致：{label_path} vs {url_path}")

        bm = BLOB_CELL_RE.match(blob_cell)
        if not bm:
            errors.append(f"完整对照表第 {row_idx} 行 blob 摘要格式无效：{blob_cell}")
            continue
        blob_sha = bm.group(1)

        if borrowing_cell not in ALLOWED_BORROWINGS:
            errors.append(f"完整对照表第 {row_idx} 行借法不在允许三档内：{borrowing_cell}")

        rows.append(
            {
                "path": label_path,
                "sha": commit_sha,
                "blob": blob_sha,
                "borrowing": borrowing_cell,
                "issues": issues,
                "status": status_cell,
            }
        )
    return rows, errors


def check_ledger(
    root: Path = ROOT,
    baseline_rel: Path = DEFAULT_BASELINE,
    reference_rel: Path = DEFAULT_REFERENCE,
    notices_rel: Path = DEFAULT_NOTICES,
) -> tuple[list[str], dict]:
    errors: list[str] = []
    baseline_path = root / baseline_rel
    reference_path = root / reference_rel
    notices_path = root / notices_rel

    for label, path in (
        ("基线清单", baseline_path),
        ("来源台账", reference_path),
        ("第三方许可声明", notices_path),
    ):
        if not path.is_file():
            errors.append(f"缺少{label}：{path.relative_to(root)}")
    if errors:
        return errors, {}

    try:
        manifest = json.loads(baseline_path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exc:
        return [f"{baseline_rel} JSON 解析失败：{exc}"], {}

    if manifest.get("version") != 1:
        errors.append(f"{baseline_rel}: version 必须为 1")
    if manifest.get("repository") != "yetone/alma":
        errors.append(f"{baseline_rel}: repository 必须为 yetone/alma")
    if manifest.get("license") != "MIT" or manifest.get("licensePath") != "LICENSE":
        errors.append(f"{baseline_rel}: license/licensePath 必须为 MIT / LICENSE")

    for field in ("licenseBlob", "longe"):
        val = manifest.get(field)
        if not isinstance(val, str) or not HEX40_RE.match(val):
            errors.append(f"{baseline_rel}: {field} 必须为 40 位小写十六进制 SHA")

    initial_pin = manifest.get("initialPin") or {}
    review_baseline = manifest.get("reviewBaseline") or {}
    initial_sha = initial_pin.get("sha", "")
    baseline_sha = review_baseline.get("sha", "")
    if not isinstance(initial_sha, str) or not HEX40_RE.match(initial_sha):
        errors.append(f"{baseline_rel}: initialPin.sha 必须为 40 位 SHA")
    if not isinstance(baseline_sha, str) or not HEX40_RE.match(baseline_sha):
        errors.append(f"{baseline_rel}: reviewBaseline.sha 必须为 40 位 SHA")

    files = manifest.get("files")
    if not isinstance(files, list) or not files:
        errors.append(f"{baseline_rel}: files 必须为非空数组")
        return errors, {}

    by_path: dict[str, dict] = {}
    for idx, entry in enumerate(files):
        if not isinstance(entry, dict):
            errors.append(f"{baseline_rel}: files[{idx}] 必须为对象")
            continue
        path_str = entry.get("path", "")
        if not isinstance(path_str, str) or not is_safe_rel_path(path_str):
            errors.append(f"{baseline_rel}: files[{idx}].path 非法：{path_str!r}")
            continue
        if path_str in by_path:
            errors.append(f"{baseline_rel}: 重复路径 {path_str}")
            continue
        by_path[path_str] = entry

        if entry.get("sha") != baseline_sha:
            errors.append(f"{baseline_rel}: {path_str} 的 sha 与 reviewBaseline.sha 不一致")
        if not isinstance(entry.get("blob"), str) or not HEX40_RE.match(entry["blob"]):
            errors.append(f"{baseline_rel}: {path_str} 的 blob 必须为 40 位 SHA")
        init_blob = entry.get("initialPinBlob")
        if init_blob is not None and (not isinstance(init_blob, str) or not HEX40_RE.match(init_blob)):
            errors.append(f"{baseline_rel}: {path_str} 的 initialPinBlob 必须为 null 或 40 位 SHA")
        if entry.get("license") != "MIT":
            errors.append(f"{baseline_rel}: {path_str} 的 license 必须为 MIT")
        borrowing = entry.get("borrowing")
        if borrowing not in ALLOWED_BORROWINGS:
            errors.append(f"{baseline_rel}: {path_str} 的 borrowing 非法：{borrowing!r}")
        issues = entry.get("issues")
        if not isinstance(issues, list) or not issues or not all(isinstance(n, int) and n > 0 for n in issues):
            errors.append(f"{baseline_rel}: {path_str} 的 issues 必须为非空正整数数组")
        if not isinstance(entry.get("status"), str) or not entry["status"].strip():
            errors.append(f"{baseline_rel}: {path_str} 缺少 status")

        ported = entry.get("portedTargets", [])
        if not isinstance(ported, list) or not all(isinstance(t, str) and is_safe_rel_path(t) for t in ported):
            errors.append(f"{baseline_rel}: {path_str} 的 portedTargets 必须为安全相对路径列表")
        elif ported:
            if borrowing not in ATTRIBUTION_BORROWINGS:
                errors.append(
                    f"{baseline_rel}: {path_str} 登记了 portedTargets，但 borrowing 为「{borrowing}」而非移植档"
                )
            for target_rel in ported:
                target_file = root / target_rel
                if not target_file.is_file():
                    errors.append(f"{baseline_rel}: {path_str} 声明的移植目标文件不存在：{target_rel}")
                    continue
                header = "\n".join(target_file.read_text(encoding="utf-8", errors="replace").splitlines()[:40])
                expected_url = f"https://github.com/yetone/alma/blob/{entry['sha']}/{path_str}"
                if expected_url not in header:
                    errors.append(f"移植目标文件 {target_rel} 头部缺少上游永久链接（{expected_url}）")
                if "MIT" not in header:
                    errors.append(f"移植目标文件 {target_rel} 头部缺少 MIT 许可声明")

    expected_dirs = sorted({str(PurePosixPath(p).parent) for p in by_path if "/" in p})
    actual_dirs = manifest.get("watchedDirectories")
    if actual_dirs != expected_dirs:
        errors.append(
            f"{baseline_rel}: watchedDirectories 与台账文件所在目录不一致（期望 {expected_dirs}，实际 {actual_dirs}）"
        )

    doc_text = reference_path.read_text(encoding="utf-8")
    if not doc_text.startswith("# ") or doc_text.count("```") % 2 != 0:
        errors.append(f"{reference_rel}: 标题或代码块围栏不合法")
    for sec in REQUIRED_SECTIONS:
        if f"## {sec}" not in doc_text:
            errors.append(f"{reference_rel}: 缺少必要章节「## {sec}」")
    for anchor_label, anchor_sha in (
        ("Longe 主干 SHA", manifest.get("longe", "")),
        ("初始钉版 SHA", initial_sha),
        ("复看基线 SHA", baseline_sha),
    ):
        if anchor_sha and anchor_sha not in doc_text:
            errors.append(f"{reference_rel}: 未记录完整的 {anchor_label}（{anchor_sha}）")

    doc_rows, parse_errors = parse_reference_table(doc_text)
    errors.extend(parse_errors)
    doc_by_path: dict[str, dict] = {}
    for row in doc_rows:
        if row["path"] in doc_by_path:
            errors.append(f"{reference_rel}: 完整对照表出现重复路径 {row['path']}")
            continue
        doc_by_path[row["path"]] = row

    missing_in_doc = sorted(set(by_path) - set(doc_by_path))
    extra_in_doc = sorted(set(doc_by_path) - set(by_path))
    if missing_in_doc:
        errors.append(f"{reference_rel}: 缺少 baselines.json 中的路径：{missing_in_doc}")
    if extra_in_doc:
        errors.append(f"{reference_rel}: 包含 baselines.json 未登记的路径：{extra_in_doc}")

    for path_str in sorted(set(by_path) & set(doc_by_path)):
        m_row = by_path[path_str]
        d_row = doc_by_path[path_str]
        if m_row["sha"] != d_row["sha"]:
            errors.append(f"永久链接 SHA 不一致（{path_str}）：json={m_row['sha']} doc={d_row['sha']}")
        if m_row["blob"] != d_row["blob"]:
            errors.append(f"blob 摘要不一致（{path_str}）：json={m_row['blob']} doc={d_row['blob']}")
        if m_row["borrowing"] != d_row["borrowing"]:
            errors.append(f"借法不一致（{path_str}）：json={m_row['borrowing']} doc={d_row['borrowing']}")
        if sorted(m_row["issues"]) != sorted(d_row["issues"]):
            errors.append(f"票号不一致（{path_str}）：json={m_row['issues']} doc={d_row['issues']}")
        if m_row.get("status") != d_row["status"]:
            errors.append(f"状态不一致（{path_str}）：json={m_row.get('status')} doc={d_row['status']}")

    notices_text = notices_path.read_text(encoding="utf-8")
    if not notices_text.startswith("# ") or notices_text.count("```") % 2 != 0:
        errors.append(f"{notices_rel}: 标题或代码块围栏不合法")
    for required_text in (
        "yetone/alma",
        "MIT License",
        "Copyright (c) 2025-2026 yetone",
        manifest.get("licenseBlob", ""),
    ):
        if required_text and required_text not in notices_text:
            errors.append(f"{notices_rel}: 缺少必要内容「{required_text}」")

    summary = {
        "files": len(by_path),
        "watchedDirectories": len(expected_dirs),
        "baselineSha": baseline_sha,
        "initialPinSha": initial_sha,
    }
    return errors, summary


def compare_tree(manifest: dict, tree_data: dict, base_tree: dict | None = None) -> dict:
    if not isinstance(tree_data, dict) or "tree" not in tree_data:
        raise ValueError("目标树 JSON 缺少 tree 字段")
    if tree_data.get("truncated") is True:
        raise ValueError("目标树 JSON 被 GitHub 截断（truncated=true），无法可靠对比")

    base_blobs: set[str] | None = None
    if base_tree is not None:
        if not isinstance(base_tree, dict) or "tree" not in base_tree:
            raise ValueError("基线树 JSON 缺少 tree 字段")
        if base_tree.get("truncated") is True:
            raise ValueError("基线树 JSON 被 GitHub 截断（truncated=true），无法可靠对比")
        base_blobs = {
            row["path"]
            for row in base_tree["tree"]
            if isinstance(row, dict) and row.get("type") == "blob" and isinstance(row.get("path"), str)
        }

    target_blobs = {
        row["path"]: row["sha"]
        for row in tree_data["tree"]
        if isinstance(row, dict) and row.get("type") == "blob" and isinstance(row.get("path"), str)
    }

    tracked = {entry["path"]: entry for entry in manifest["files"]}
    watched_dirs = set(manifest.get("watchedDirectories", []))

    # Build topic-token index from tracked files for highlighting same-topic additions
    topic_index: dict[str, set[int]] = {}
    dir_tokens: dict[str, set[str]] = {}
    for path_str, entry in tracked.items():
        toks = extract_topic_tokens(path_str)
        parent = str(PurePosixPath(path_str).parent) if "/" in path_str else ""
        dir_tokens.setdefault(parent, set()).update(toks)
        for tok in toks:
            topic_index.setdefault(tok, set()).update(entry.get("issues", []))

    changed: list[dict] = []
    deleted: list[dict] = []
    for path_str in sorted(tracked):
        entry = tracked[path_str]
        target_blob = target_blobs.get(path_str)
        if target_blob is None:
            deleted.append(
                {
                    "path": path_str,
                    "baselineBlob": entry["blob"],
                    "issues": entry["issues"],
                    "borrowing": entry["borrowing"],
                }
            )
        elif target_blob != entry["blob"]:
            changed.append(
                {
                    "path": path_str,
                    "baselineBlob": entry["blob"],
                    "targetBlob": target_blob,
                    "issues": entry["issues"],
                    "borrowing": entry["borrowing"],
                }
            )

    added_in_watched: list[dict] = []
    for path_str in sorted(target_blobs):
        if path_str in tracked or "/" not in path_str:
            continue
        if base_blobs is not None and path_str in base_blobs:
            continue
        parent = str(PurePosixPath(path_str).parent)
        if parent not in watched_dirs:
            continue
        toks = extract_topic_tokens(path_str)
        matched = sorted(toks & set(topic_index))
        related_issues = sorted({num for tok in matched for num in topic_index[tok]})
        added_in_watched.append(
            {
                "path": path_str,
                "directory": parent,
                "blob": target_blobs[path_str],
                "matchedTopics": matched,
                "relatedIssues": related_issues,
            }
        )

    license_path = manifest.get("licensePath", "LICENSE")
    license_blob = target_blobs.get(license_path)
    license_changed = license_blob != manifest.get("licenseBlob")

    return {
        "baselineSha": manifest.get("reviewBaseline", {}).get("sha"),
        "targetSha": tree_data.get("sha"),
        "licenseChanged": license_changed,
        "licenseTargetBlob": license_blob,
        "changed": changed,
        "deleted": deleted,
        "addedInWatchedDirs": added_in_watched,
        "sameTopicAdded": [row for row in added_in_watched if row["matchedTopics"]],
    }


def fetch_tree_via_gh(repo: str, sha: str) -> dict:
    raw = subprocess.check_output(
        ["gh", "api", f"repos/{repo}/git/trees/{sha}?recursive=1"],
        text=True,
    )
    return json.loads(raw)


def format_compare_report(report: dict) -> str:
    lines = [
        f"Alma 漂移复看：{report.get('baselineSha')} -> {report.get('targetSha')}",
        f"- 许可文件变更：{'是' if report['licenseChanged'] else '否'}",
        f"- 台账文件变化：{len(report['changed'])} 份",
        f"- 台账文件删除：{len(report['deleted'])} 份",
        f"- 监视目录新增：{len(report['addedInWatchedDirs'])} 份（其中同主题词命中 {len(report['sameTopicAdded'])} 份）",
    ]
    if report["changed"]:
        lines.append("\n## 1. Blob 发生变化的文件")
        for row in report["changed"]:
            issues = ",".join(f"#{n}" for n in row["issues"])
            lines.append(
                f"  - {row['path']} ({issues}, {row['borrowing']}): {row['baselineBlob'][:12]} -> {row['targetBlob'][:12]}"
            )
    if report["deleted"]:
        lines.append("\n## 2. 已删除的台账文件")
        for row in report["deleted"]:
            issues = ",".join(f"#{n}" for n in row["issues"])
            lines.append(f"  - {row['path']} ({issues}, {row['borrowing']}, 原 blob {row['baselineBlob'][:12]})")
    if report["addedInWatchedDirs"]:
        lines.append("\n## 3. 监视目录新增文件")
        for row in report["addedInWatchedDirs"]:
            tag = ""
            if row["matchedTopics"]:
                issues = ",".join(f"#{n}" for n in row["relatedIssues"])
                tag = f" [同主题: {', '.join(row['matchedTopics'])}; 关联 {issues}]"
            lines.append(f"  + {row['path']} ({row['blob'][:12]}){tag}")
    return "\n".join(lines)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--check", action="store_true", help="离线校验台账、基线清单与第三方声明一致性")
    mode.add_argument("--compare-tree", type=Path, help="离线对比指定的 GitHub recursive tree JSON 文件")
    mode.add_argument("--compare-sha", type=str, help="人工复看：通过 gh api 拉取指定 SHA 树并与基线对比")
    parser.add_argument("--root", type=Path, default=ROOT, help="仓库根目录（默认当前仓库）")
    parser.add_argument("--baseline", type=Path, default=None, help="自定义 baselines.json 路径")
    parser.add_argument("--base-tree", type=Path, default=None, help="可选：基线 SHA 对应的 tree JSON，用于过滤监视目录中原本已存在的无关文件")
    parser.add_argument("--json", action="store_true", help="以 JSON 输出对比结果")
    args = parser.parse_args(argv)

    root = args.root.resolve()
    if args.check:
        errors, summary = check_ledger(root=root)
        if errors:
            for err in errors:
                print(f"ERROR: {err}", file=sys.stderr)
            return 1
        print(
            f"Alma ledger ok: {summary['files']} files, "
            f"{summary['watchedDirectories']} watched directories, "
            f"baseline {summary['baselineSha'][:12]}, THIRD-PARTY-NOTICES.md verified"
        )
        return 0

    baseline_path = args.baseline.resolve() if args.baseline else (root / DEFAULT_BASELINE)
    manifest = json.loads(baseline_path.read_text(encoding="utf-8"))

    base_tree = json.loads(args.base_tree.read_text(encoding="utf-8")) if args.base_tree else None
    if args.compare_tree:
        tree_data = json.loads(args.compare_tree.read_text(encoding="utf-8"))
    else:
        tree_data = fetch_tree_via_gh(manifest["repository"], args.compare_sha)
        if base_tree is None:
            baseline_sha = manifest.get("reviewBaseline", {}).get("sha")
            if baseline_sha == args.compare_sha or tree_data.get("sha") == baseline_sha:
                base_tree = tree_data
            elif baseline_sha:
                base_tree = fetch_tree_via_gh(manifest["repository"], baseline_sha)

    report = compare_tree(manifest, tree_data, base_tree=base_tree)
    try:
        if args.json:
            print(json.dumps(report, ensure_ascii=False, indent=2))
        else:
            print(format_compare_report(report))
    except BrokenPipeError:
        return 0
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
