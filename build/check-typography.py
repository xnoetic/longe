"""Enforce DESIGN.md's six typography rules across Host and Workbench stylesheets.

Usage:
    python3 -B build/check-typography.py [--report artifacts/verification/typography.json]
"""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import json
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[1]

CANONICAL_TOKENS: dict[str, str] = {
    "--font-sans": (
        '-apple-system,BlinkMacSystemFont,"Segoe UI","PingFang SC","Hiragino Sans GB",'
        '"Microsoft YaHei","Noto Sans CJK SC","Source Han Sans SC",system-ui,sans-serif'
    ),
    "--font-mono": (
        'ui-monospace,SFMono-Regular,Menlo,Consolas,'
        '"PingFang SC","Microsoft YaHei","Noto Sans CJK SC",monospace'
    ),
    "--font-serif": '"Songti SC","STSong","Noto Serif CJK SC","Source Han Serif SC",Georgia,serif',
    "--text-xs": "0.75rem",
    "--text-sm": "0.8125rem",
    "--text-base": "0.875rem",
    "--text-md": "1rem",
    "--text-lg": "1.125rem",
    "--text-xl": "1.5rem",
    "--weight-regular": "400",
    "--weight-medium": "500",
    "--weight-semibold": "600",
    "--leading-tight": "1.35",
    "--leading-ui": "1.55",
    "--leading-reading": "1.7",
}

HOST_DISPLAY_TOKENS: dict[str, str] = {
    "--font-brush": (
        '"Xingkai SC","STXingkai","华文行楷","Kaiti SC","KaiTi","STKaiti",'
        '"Songti SC","Noto Serif CJK SC",serif'
    ),
}

DISPLAY_SIZE_TOKENS = {
    "--text-hero",
    "--text-almanac",
    "--text-dial",
    "--text-dial-ring",
}

ALLOWED_FONT_FAMILIES = {
    "inherit",
    "var(--font-sans)",
    "var(--font-mono)",
    "var(--font-serif)",
    "var(--font-brush)",
}

# D-101. The owner settled these three on the prototype. File, selector, family and size must all match.
SMALL_DISPLAY = {
    ("web/deskband.css", "#termTop"): ("var(--font-brush)", "var(--text-lg)"),
    ("web/deskband.css", "[data-style=scroll] .deskOpen b"): ("var(--font-serif)", "var(--text-md)"),
    ("web/deskband.css", "[data-style=bamboo] .deskOpen b"): ("var(--font-serif)", "var(--text-md)"),
}

ALLOWED_FONT_SIZES = {
    "var(--text-xs)",
    "var(--text-sm)",
    "var(--text-base)",
    "var(--text-md)",
    "var(--text-lg)",
    "var(--text-xl)",
    "var(--text-hero)",
    "var(--text-almanac)",
    "var(--text-dial)",
    "var(--text-dial-ring)",
    "inherit",
    "0",
    "0.92em",
    ".92em",
}

DISPLAY_FONT_SIZES = {
    "var(--text-xl)",
    "var(--text-hero)",
    "var(--text-almanac)",
    "var(--text-dial)",
    "var(--text-dial-ring)",
}

ALLOWED_FONT_WEIGHTS = {
    "var(--weight-regular)",
    "var(--weight-medium)",
    "var(--weight-semibold)",
    "inherit",
}

ALLOWED_LINE_HEIGHTS = {
    "var(--leading-tight)",
    "var(--leading-ui)",
    "var(--leading-reading)",
    "1",
    "inherit",
    "normal",
}

ROOT_SELECTORS = {":root", "html", "html:root"}
MAX_POSITIVE_TRACKING_EM = 0.08
MIN_HERO_REM = 1.5
MIN_HERO_PX = 24.0


@dataclass(frozen=True)
class RuleBlock:
    selector: str
    at_context: tuple[str, ...]
    line: int
    declarations: tuple[tuple[str, str, int], ...]


def normalize_token_value(value: str) -> str:
    value = value.strip()
    # Normalize spaces around commas outside quoted strings.
    out: list[str] = []
    quote: str | None = None
    i = 0
    while i < len(value):
        ch = value[i]
        if quote:
            out.append(ch)
            if ch == quote and (i == 0 or value[i - 1] != "\\"):
                quote = None
            i += 1
            continue
        if ch in ('"', "'"):
            quote = ch
            out.append(ch)
            i += 1
            continue
        if ch == ",":
            while out and out[-1].isspace():
                out.pop()
            out.append(",")
            i += 1
            while i < len(value) and value[i].isspace():
                i += 1
            continue
        if ch.isspace():
            if out and not out[-1].isspace():
                out.append(" ")
            i += 1
            continue
        out.append(ch)
        i += 1
    return "".join(out).strip()


def normalize_value(value: str) -> str:
    value = re.sub(r"\s*!important\s*$", "", value.strip(), flags=re.IGNORECASE)
    return re.sub(r"\s+", " ", value).strip()


def strip_comments_preserve_lines(css: str) -> str:
    def repl(match: re.Match[str]) -> str:
        return "\n" * match.group(0).count("\n")

    return re.sub(r"/\*.*?\*/", repl, css, flags=re.DOTALL)


def split_top_level(text: str, sep: str, start_line: int) -> list[tuple[str, int]]:
    parts: list[tuple[str, int]] = []
    buf: list[str] = []
    quote: str | None = None
    paren = 0
    line = start_line
    part_line = start_line
    seen_non_ws = False
    for i, ch in enumerate(text):
        if ch == "\n":
            line += 1
        if quote:
            buf.append(ch)
            if ch == quote and (i == 0 or text[i - 1] != "\\"):
                quote = None
            continue
        if ch in ('"', "'"):
            if not seen_non_ws:
                part_line = line
                seen_non_ws = True
            quote = ch
            buf.append(ch)
            continue
        if ch == "(":
            paren += 1
            if not seen_non_ws:
                part_line = line
                seen_non_ws = True
            buf.append(ch)
            continue
        if ch == ")":
            paren = max(0, paren - 1)
            buf.append(ch)
            continue
        if ch == sep and paren == 0:
            item = "".join(buf).strip()
            if item:
                parts.append((item, part_line))
            buf = []
            seen_non_ws = False
            part_line = line
            continue
        if not ch.isspace() and not seen_non_ws:
            part_line = line
            seen_non_ws = True
        buf.append(ch)
    tail = "".join(buf).strip()
    if tail:
        parts.append((tail, part_line))
    return parts


def parse_declarations(body: str, start_line: int) -> tuple[tuple[str, str, int], ...]:
    decls: list[tuple[str, str, int]] = []
    for raw, line in split_top_level(body, ";", start_line):
        if ":" not in raw:
            continue
        prop, val = raw.split(":", 1)
        prop = prop.strip()
        if not prop.startswith("--"):
            prop = prop.lower()
        decls.append((prop, val.strip(), line))
    return tuple(decls)


def parse_css(css: str, base_line: int = 1) -> list[RuleBlock]:
    cleaned = strip_comments_preserve_lines(css)
    blocks: list[RuleBlock] = []

    def walk(src: str, start_line: int, at_context: tuple[str, ...]) -> None:
        i = 0
        n = len(src)
        line = start_line
        buf: list[str] = []
        buf_line = start_line
        seen_non_ws = False
        quote: str | None = None
        while i < n:
            ch = src[i]
            if quote:
                buf.append(ch)
                if ch == "\n":
                    line += 1
                if ch == quote and (i == 0 or src[i - 1] != "\\"):
                    quote = None
                i += 1
                continue
            if ch in ('"', "'"):
                if not seen_non_ws:
                    buf_line = line
                    seen_non_ws = True
                quote = ch
                buf.append(ch)
                i += 1
                continue
            if ch == "{":
                header = re.sub(r"\s+", " ", "".join(buf)).strip()
                header_line = buf_line
                buf = []
                seen_non_ws = False
                # Find matching closing brace.
                depth = 1
                body_start = i + 1
                body_line = line
                j = body_start
                q2: str | None = None
                while j < n and depth > 0:
                    c2 = src[j]
                    if c2 == "\n":
                        line += 1
                    if q2:
                        if c2 == q2 and src[j - 1] != "\\":
                            q2 = None
                    elif c2 in ('"', "'"):
                        q2 = c2
                    elif c2 == "{":
                        depth += 1
                    elif c2 == "}":
                        depth -= 1
                    j += 1
                body = src[body_start : j - 1]
                i = j
                if header.startswith("@"):
                    at_name = header.split(None, 1)[0].lower()
                    if at_name in ("@media", "@supports", "@container", "@layer"):
                        walk(body, body_line, at_context + (header,))
                    # Skip @keyframes and @font-face (checked separately if present).
                    elif at_name == "@font-face":
                        blocks.append(RuleBlock(header, at_context, header_line, parse_declarations(body, body_line)))
                elif header:
                    blocks.append(RuleBlock(header, at_context, header_line, parse_declarations(body, body_line)))
                continue
            if ch == ";" and not quote and "".join(buf).lstrip().startswith("@"):
                # Top-level @import / @charset / @layer statement.
                buf = []
                seen_non_ws = False
                i += 1
                continue
            if ch == "\n":
                line += 1
            elif not ch.isspace() and not seen_non_ws:
                buf_line = line
                seen_non_ws = True
            buf.append(ch)
            i += 1

    walk(cleaned, base_line, ())
    return blocks


def extract_html_style_blocks(html: str) -> list[tuple[str, int]]:
    blocks: list[tuple[str, int]] = []
    for match in re.finditer(r"<style\b[^>]*>(.*?)</style>", html, flags=re.DOTALL | re.IGNORECASE):
        start_line = html.count("\n", 0, match.start(1)) + 1
        blocks.append((match.group(1), start_line))
    return blocks


def is_root_selector(selector: str) -> bool:
    parts = [s.strip() for s in selector.split(",")]
    return bool(parts) and all(p in ROOT_SELECTORS for p in parts)


def is_retina_media(at_context: tuple[str, ...]) -> bool:
    return any(
        ctx.lower().startswith("@media")
        and ("min-resolution" in ctx.lower() and "2dppx" in ctx.lower() or "min-device-pixel-ratio" in ctx.lower())
        for ctx in at_context
    )


def validate_display_size_token(prop: str, value: str) -> str | None:
    if prop == "--text-hero" or value.startswith("clamp("):
        m = re.fullmatch(r"clamp\(\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^,]+?)\s*\)", value)
        if not m:
            return f"{prop} must use clamp(min, preferred, max)"
        min_part = m.group(1).strip()
        m_rem = re.fullmatch(r"(\d*(?:\.\d+)?)rem", min_part)
        m_px = re.fullmatch(r"(\d*(?:\.\d+)?)px", min_part)
        if m_rem and float(m_rem.group(1)) >= MIN_HERO_REM:
            return None
        if m_px and float(m_px.group(1)) >= MIN_HERO_PX:
            return None
        return f"{prop} minimum bound must be >= {MIN_HERO_REM}rem ({int(MIN_HERO_PX)}px), got {min_part!r}"
    m_rem = re.fullmatch(r"(\d*(?:\.\d+)?)rem", value)
    m_px = re.fullmatch(r"(\d*(?:\.\d+)?)px", value)
    if m_rem and float(m_rem.group(1)) >= MIN_HERO_REM:
        return None
    if m_px and float(m_px.group(1)) >= MIN_HERO_PX:
        return None
    return f"{prop} must be >= {MIN_HERO_REM}rem ({int(MIN_HERO_PX)}px), got {value!r}"


def check_letter_spacing(value: str) -> str | None:
    v = normalize_value(value).lower()
    if v in ("0", "0px", "0em", "0rem", "normal", "inherit"):
        return None
    if v.startswith("-"):
        return f"negative letter-spacing is forbidden for Chinese typography ({value})"
    m = re.fullmatch(r"\+?(\d*(?:\.\d+)?)em", v)
    if m and 0 < float(m.group(1)) <= MAX_POSITIVE_TRACKING_EM + 1e-9:
        return None
    return f"letter-spacing must be 0 or positive <= {MAX_POSITIVE_TRACKING_EM}em ({value})"


def check_css_text(path_label: str, css: str, base_line: int = 1) -> tuple[list[str], int, dict[str, str], dict[str, str]]:
    """Audit one CSS document. Returns (violations, checked_decls, root_tokens, root_props)."""
    violations: list[str] = []
    checked = 0
    root_tokens: dict[str, str] = {}
    root_props: dict[str, str] = {}

    for block in parse_css(css, base_line):
        if block.selector.lower() == "@font-face":
            violations.append(f"{path_label}:{block.line} [@font-face] external/custom @font-face is forbidden by DESIGN.md")
            continue

        decls = block.declarations
        decl_map: dict[str, str] = {}
        root_rule = is_root_selector(block.selector) and not block.at_context

        for prop, raw_val, line in decls:
            val = normalize_value(raw_val)
            decl_map[prop] = val

            if prop in CANONICAL_TOKENS:
                checked += 1
                norm_tok = normalize_token_value(val)
                expected = normalize_token_value(CANONICAL_TOKENS[prop])
                if norm_tok != expected:
                    violations.append(
                        f"{path_label}:{line} [{block.selector}] {prop} diverges from DESIGN.md: got {norm_tok!r}, expected {expected!r}"
                    )
                if root_rule:
                    root_tokens[prop] = norm_tok
                continue

            if prop in HOST_DISPLAY_TOKENS:
                checked += 1
                norm_tok = normalize_token_value(val)
                expected = normalize_token_value(HOST_DISPLAY_TOKENS[prop])
                if norm_tok != expected:
                    violations.append(
                        f"{path_label}:{line} [{block.selector}] {prop} diverges from DESIGN.md: got {norm_tok!r}, expected {expected!r}"
                    )
                continue

            if prop in DISPLAY_SIZE_TOKENS:
                checked += 1
                err = validate_display_size_token(prop, val)
                if err:
                    violations.append(f"{path_label}:{line} [{block.selector}] {err}")
                continue

            if prop == "font":
                checked += 1
                if val.lower() != "inherit":
                    violations.append(
                        f"{path_label}:{line} [{block.selector}] font shorthand forbidden (use explicit token properties): {raw_val}"
                    )
                continue

            if prop == "font-family":
                checked += 1
                if val not in ALLOWED_FONT_FAMILIES:
                    violations.append(
                        f"{path_label}:{line} [{block.selector}] font-family must use var(--font-sans|mono|serif|brush) or inherit: {raw_val}"
                    )
                if root_rule:
                    root_props["font-family"] = val
                continue

            if prop == "font-size":
                checked += 1
                if root_rule and val == "16px":
                    root_props["font-size"] = val
                elif val not in ALLOWED_FONT_SIZES:
                    violations.append(
                        f"{path_label}:{line} [{block.selector}] font-size outside 6-step scale (var(--text-xs..xl), 0.92em, 0, inherit): {raw_val}"
                    )
                continue

            if prop == "font-weight":
                checked += 1
                if val not in ALLOWED_FONT_WEIGHTS:
                    violations.append(
                        f"{path_label}:{line} [{block.selector}] font-weight must use var(--weight-regular|medium|semibold) or inherit: {raw_val}"
                    )
                continue

            if prop == "letter-spacing":
                checked += 1
                err = check_letter_spacing(val)
                if err:
                    violations.append(f"{path_label}:{line} [{block.selector}] {err}")
                continue

            if prop == "line-height":
                checked += 1
                if val not in ALLOWED_LINE_HEIGHTS:
                    violations.append(
                        f"{path_label}:{line} [{block.selector}] line-height must use var(--leading-tight|ui|reading), 1, normal or inherit: {raw_val}"
                    )
                if root_rule:
                    root_props["line-height"] = val
                continue

            if prop in ("-webkit-font-smoothing", "-moz-osx-font-smoothing"):
                checked += 1
                if val.lower() in ("antialiased", "grayscale") and not is_retina_media(block.at_context):
                    violations.append(
                        f"{path_label}:{line} [{block.selector}] {prop}: {val} must be scoped inside @media (min-resolution: 2dppx)"
                    )
                continue

        if decl_map.get("font-family") in ("var(--font-serif)", "var(--font-brush)"):
            named = SMALL_DISPLAY.get((path_label, block.selector)) == (decl_map["font-family"], decl_map.get("font-size"))
            if decl_map.get("font-size") not in DISPLAY_FONT_SIZES and not named:
                violations.append(
                    f"{path_label}:{block.line} [{block.selector}] {decl_map['font-family']} is restricted to >= 24px display titles (must declare a display font-size token)"
                )

    return violations, checked, root_tokens, root_props


def check_repository(root: Path = ROOT) -> dict[str, object]:
    violations: list[str] = []
    checked_files: list[str] = []
    total_decls = 0

    design_doc = root / "DESIGN.md"
    if not design_doc.is_file():
        violations.append("DESIGN.md: missing typography specification")
    else:
        doc_text = design_doc.read_text(encoding="utf-8")
        for token in (*CANONICAL_TOKENS, *HOST_DISPLAY_TOKENS):
            if token not in doc_text:
                violations.append(f"DESIGN.md: missing canonical token {token}")

    css_files = sorted([*root.glob("web/*.css"), *root.glob("apps/workbench/*.css"),
                        *root.glob("runtime/worker/Longe.Worker/wwwroot/workbench/*.css")])
    required_token_sources = {
        "web/shell.css": True,
        "apps/workbench/workbench.css": True,
        "web/index.html": False,
    }
    found_sources: dict[str, tuple[dict[str, str], dict[str, str]]] = {}

    for path in css_files:
        rel = path.relative_to(root).as_posix()
        checked_files.append(rel)
        v, count, root_tokens, root_props = check_css_text(rel, path.read_text(encoding="utf-8"))
        violations.extend(v)
        total_decls += count
        if rel in required_token_sources:
            found_sources[rel] = (root_tokens, root_props)

    index_html = root / "web/index.html"
    if index_html.is_file():
        rel = "web/index.html"
        checked_files.append(rel)
        merged_tokens: dict[str, str] = {}
        merged_props: dict[str, str] = {}
        for style_css, start_line in extract_html_style_blocks(index_html.read_text(encoding="utf-8")):
            v, count, root_tokens, root_props = check_css_text(rel, style_css, start_line)
            violations.extend(v)
            total_decls += count
            merged_tokens.update(root_tokens)
            merged_props.update(root_props)
        found_sources[rel] = (merged_tokens, merged_props)

    for rel, requires_root_font in required_token_sources.items():
        if rel not in found_sources:
            violations.append(f"{rel}: required typography token source missing")
            continue
        tokens, props = found_sources[rel]
        missing = [k for k in CANONICAL_TOKENS if k not in tokens]
        if missing:
            violations.append(f"{rel}: :root missing canonical typography tokens: {', '.join(missing)}")
        if requires_root_font:
            if props.get("font-size") != "16px":
                violations.append(f"{rel}: :root must set font-size: 16px (got {props.get('font-size')!r})")
            if props.get("font-family") != "var(--font-sans)":
                violations.append(f"{rel}: :root must set font-family: var(--font-sans) (got {props.get('font-family')!r})")
            if props.get("line-height") != "var(--leading-ui)":
                violations.append(f"{rel}: :root must set line-height: var(--leading-ui) (got {props.get('line-height')!r})")

    return {
        "pass": not violations,
        "files": checked_files,
        "checkedDeclarations": total_decls,
        "tests": len(checked_files) + len(CANONICAL_TOKENS),
        "failed": len(violations),
        "skips": [],
        "violations": violations,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Check Longe typography rules against DESIGN.md.")
    parser.add_argument("--report", type=Path, help="Optional JSON report path")
    args = parser.parse_args(argv)

    report = check_repository(ROOT)
    if args.report:
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    if report["pass"]:
        print(
            f"Typography check passed: {len(report['files'])} files, "
            f"{report['checkedDeclarations']} declarations verified"
        )
        return 0

    print(f"Typography check FAILED ({len(report['violations'])} violations):", file=sys.stderr)
    for item in report["violations"]:
        print("  -", item, file=sys.stderr)
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
