#!/usr/bin/env python3
"""#279. Zero-dependency offline gate for docs/postmortems/.

Checks:
- docs/postmortems/README.md and TEMPLATE.md exist and follow template structure;
- Every NNN-slug.md page has complete header metadata (日期 / 来源 / 模块 / 相关规则),
  all four required sections (现象 / 原因 / 修法 / 防再犯), and is indexed in README.md;
- Every backticked repo path in「防再犯」exists inside the repository, and at least one
  points to an existing test or probe file.
"""
from __future__ import annotations

import argparse
from pathlib import Path, PurePosixPath
import re
import sys

ROOT = Path(__file__).resolve().parents[1]
POSTMORTEM_DIR = Path("docs/postmortems")
POSTMORTEM_NAME_RE = re.compile(r"^(\d{3})-([a-z0-9][a-z0-9-]*)\.md$")
REQUIRED_META_KEYS = ("日期", "来源", "模块", "相关规则")
REQUIRED_SECTIONS = ("现象", "原因", "修法", "防再犯")
DATE_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
INDEX_LINK_RE = re.compile(r"\]\((\d{3}-[^)\s]+\.md)\)")
BACKTICK_RE = re.compile(r"`([^`\n]+)`")

KNOWN_TOP_DIRS = (
    "apps/",
    "board/",
    "build/",
    "contracts/",
    "delivery/",
    "desktop/",
    "docs/",
    "docs-site/",
    "formal/",
    "host/",
    "prototypes/",
    "runtime/",
    "semantics/",
    "tests/",
    "tools/",
    "web/",
)

TEST_PROBE_DIR_PREFIXES = (
    "tests/",
    "build/tests/",
    "formal/tests/",
    "formal/gate/",
    "formal/vectors/",
    "tools/perf/",
)


def is_path_candidate(token: str) -> bool:
    if not token or any(ch.isspace() for ch in token):
        return False
    if token.startswith(("http://", "https://")):
        return False
    if "/" not in token:
        return False
    if token.startswith(("/", "./", "../")):
        return True
    if token.startswith(KNOWN_TOP_DIRS):
        return True
    if re.search(r"\.[A-Za-z0-9]{1,8}$", token):
        return True
    return False


def is_safe_repo_path(token: str) -> bool:
    if token.startswith("/") or "\\" in token:
        return False
    parts = PurePosixPath(token).parts
    return bool(parts) and all(part not in ("", ".", "..") for part in parts)


def is_test_or_probe_path(rel_path: str) -> bool:
    if rel_path.startswith(TEST_PROBE_DIR_PREFIXES):
        return True
    name = PurePosixPath(rel_path).name.lower()
    return (
        name.startswith(("test_", "check-"))
        or ".test." in name
        or ".spec." in name
        or name.endswith(("tests.cs", "test.cs", "_test.go", "_test.py"))
        or "probe" in name
    )


def parse_sections(text: str) -> tuple[list[str], list[tuple[str, str]]]:
    lines = text.splitlines()
    preamble: list[str] = []
    sections: list[tuple[str, str]] = []
    current_heading: str | None = None
    current_body: list[str] = []

    for line in lines[1:]:
        if line.startswith("## "):
            if current_heading is not None:
                sections.append((current_heading, "\n".join(current_body).strip()))
            current_heading = line[3:].strip()
            current_body = []
        elif current_heading is None:
            preamble.append(line)
        else:
            current_body.append(line)

    if current_heading is not None:
        sections.append((current_heading, "\n".join(current_body).strip()))
    return preamble, sections


def parse_metadata(preamble: list[str]) -> dict[str, str]:
    for line in preamble:
        stripped = line.strip()
        if not stripped or "|" not in stripped:
            continue
        meta: dict[str, str] = {}
        for part in stripped.split("|"):
            chunk = part.strip()
            if "：" in chunk:
                k, v = chunk.split("：", 1)
            elif ":" in chunk:
                k, v = chunk.split(":", 1)
            else:
                continue
            meta[k.strip()] = v.strip()
        if any(key in meta for key in REQUIRED_META_KEYS):
            return meta
    return {}


def check_postmortems(root: Path = ROOT) -> tuple[list[str], dict]:
    errors: list[str] = []
    pm_dir = root / POSTMORTEM_DIR
    readme_path = pm_dir / "README.md"
    template_path = pm_dir / "TEMPLATE.md"

    if not pm_dir.is_dir():
        return [f"缺少复盘目录：{POSTMORTEM_DIR}"], {}
    if not readme_path.is_file():
        errors.append(f"缺少复盘索引：{POSTMORTEM_DIR / 'README.md'}")
    if not template_path.is_file():
        errors.append(f"缺少复盘模板：{POSTMORTEM_DIR / 'TEMPLATE.md'}")
    if errors:
        return errors, {}

    readme_text = readme_path.read_text(encoding="utf-8")
    template_text = template_path.read_text(encoding="utf-8")
    if not readme_text.startswith("# ") or readme_text.count("```") % 2 != 0:
        errors.append("docs/postmortems/README.md 标题或代码块围栏不合法")
    if not template_text.startswith("# ") or template_text.count("```") % 2 != 0:
        errors.append("docs/postmortems/TEMPLATE.md 标题或代码块围栏不合法")

    tpl_preamble, tpl_sections = parse_sections(template_text)
    tpl_meta = parse_metadata(tpl_preamble)
    for key in REQUIRED_META_KEYS:
        if not tpl_meta.get(key):
            errors.append(f"docs/postmortems/TEMPLATE.md 头部元数据缺少「{key}」")
    tpl_headings = [h for h, _ in tpl_sections]
    if tuple(tpl_headings) != REQUIRED_SECTIONS:
        errors.append(
            f"docs/postmortems/TEMPLATE.md 四节标题必须为 {list(REQUIRED_SECTIONS)}，实际为 {tpl_headings}"
        )

    indexed = set(INDEX_LINK_RE.findall(readme_text))
    page_files: list[Path] = []
    seen_numbers: dict[str, str] = {}
    for entry in sorted(pm_dir.glob("*.md")):
        if entry.name in ("README.md", "TEMPLATE.md"):
            continue
        match = POSTMORTEM_NAME_RE.match(entry.name)
        if not match:
            errors.append(f"复盘文件名不符合 NNN-slug.md 规范：{entry.relative_to(root)}")
            continue
        num = match.group(1)
        if num in seen_numbers:
            errors.append(f"复盘编号重复（{num}）：{seen_numbers[num]} 与 {entry.name}")
        seen_numbers[num] = entry.name
        page_files.append(entry)

    if not page_files:
        errors.append("docs/postmortems/ 中至少需要 1 篇复盘页（NNN-slug.md）")

    existing_names = {p.name for p in page_files}
    for missing in sorted(existing_names - indexed):
        errors.append(f"docs/postmortems/README.md 未索引复盘页：{missing}")
    for dangling in sorted(indexed - existing_names):
        errors.append(f"docs/postmortems/README.md 索引了不存在的复盘页：{dangling}")

    verified_paths = 0
    for page in page_files:
        rel = page.relative_to(root)
        text = page.read_text(encoding="utf-8")
        if not text.startswith("# ") or text.count("```") % 2 != 0:
            errors.append(f"{rel}: 标题必须以 `# ` 开头且代码块围栏闭合")
            continue

        preamble, sections = parse_sections(text)
        meta = parse_metadata(preamble)
        for key in REQUIRED_META_KEYS:
            val = meta.get(key, "")
            if not val:
                errors.append(f"{rel}: 头部元数据缺少「{key}」")
        date_val = meta.get("日期", "")
        if date_val and not DATE_RE.match(date_val):
            errors.append(f"{rel}: 元数据日期格式必须为 YYYY-MM-DD，实际为「{date_val}」")

        section_map = {h: body for h, body in sections}
        headings = [h for h, _ in sections]
        missing_sections = [s for s in REQUIRED_SECTIONS if s not in section_map]
        if missing_sections:
            errors.append(f"{rel}: 缺少固定章节：{missing_sections}")
            continue
        if [h for h in headings if h in REQUIRED_SECTIONS] != list(REQUIRED_SECTIONS):
            errors.append(f"{rel}: 固定四节顺序必须为 {list(REQUIRED_SECTIONS)}")

        for sec in REQUIRED_SECTIONS:
            if not section_map[sec].strip():
                errors.append(f"{rel}: 章节「## {sec}」内容为空")

        prevention_body = section_map["防再犯"]
        candidates = [tok for tok in BACKTICK_RE.findall(prevention_body) if is_path_candidate(tok)]
        if not candidates:
            errors.append(f"{rel}: 「## 防再犯」未用反引号引用任何仓库内测试或探针路径")
            continue

        has_test_probe = False
        for tok in candidates:
            if not is_safe_repo_path(tok):
                errors.append(f"{rel}: 「## 防再犯」引用了非法的绝对或越界路径：{tok}")
                continue
            target = (root / tok).resolve()
            if not target.is_relative_to(root.resolve()) or not target.exists():
                errors.append(f"{rel}: 「## 防再犯」引用的路径不存在：{tok}")
                continue
            verified_paths += 1
            if is_test_or_probe_path(tok):
                has_test_probe = True

        if not has_test_probe:
            errors.append(f"{rel}: 「## 防再犯」至少需要引用一个现存的测试或探针路径")

    summary = {"pages": len(page_files), "verifiedPaths": verified_paths}
    return errors, summary


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=ROOT, help="仓库根目录（默认当前仓库）")
    args = parser.parse_args(argv)

    errors, summary = check_postmortems(args.root.resolve())
    if errors:
        for err in errors:
            print(f"ERROR: {err}", file=sys.stderr)
        return 1
    print(f"Postmortems ok: {summary['pages']} pages, {summary['verifiedPaths']} verified prevention paths")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
