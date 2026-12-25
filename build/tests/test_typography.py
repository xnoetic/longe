"""Regression tests for build/check-typography.py (DESIGN.md six typography rules)."""
from __future__ import annotations

import importlib.util
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("check_typography", ROOT / "build/check-typography.py")
MOD = importlib.util.module_from_spec(SPEC)
assert SPEC and SPEC.loader
sys.modules[SPEC.name] = MOD
SPEC.loader.exec_module(MOD)


class TypographyRuleTests(unittest.TestCase):
    def test_valid_rules_pass(self):
        css = "\n".join([
            ":root {",
            *(f"  {k}: {v};" for k, v in MOD.CANONICAL_TOKENS.items()),
            "  font-family: var(--font-sans);",
            "  font-size: 16px;",
            "  line-height: var(--leading-ui);",
            "}",
            "h2 { font-size: var(--text-lg); font-weight: var(--weight-semibold); line-height: var(--leading-tight); letter-spacing: 0; }",
            "code { font-family: var(--font-mono); font-size: 0.92em; }",
            ".termTitle { font-family: var(--font-serif); font-size: var(--text-xl); font-weight: var(--weight-semibold); letter-spacing: 0.06em; }",
            ".iconBtn { font-size: 0; }",
            "@media (min-resolution: 2dppx) { :root { -webkit-font-smoothing: antialiased; -moz-osx-font-smoothing: grayscale; } }",
        ])
        violations, count, tokens, props = MOD.check_css_text("sample.css", css)
        self.assertEqual(violations, [])
        self.assertGreater(count, 10)
        self.assertEqual(len(tokens), len(MOD.CANONICAL_TOKENS))
        self.assertEqual(props["font-size"], "16px")

    def test_rejects_off_scale_and_sub_12px_font_size(self):
        css = ".a { font-size: 11px; } .b { font-size: .86rem; } .c { font-size: 12.5px; }"
        violations, *_ = MOD.check_css_text("bad.css", css)
        self.assertEqual(len(violations), 3)

    def test_rejects_non_discrete_or_bare_font_weights(self):
        css = ".a { font-weight: 560; } .b { font-weight: 620; } .c { font-weight: 450; } .d { font-weight: 700; }"
        violations, *_ = MOD.check_css_text("bad.css", css)
        self.assertEqual(len(violations), 4)

    def test_rejects_negative_or_excessive_letter_spacing(self):
        css = "h1 { letter-spacing: -.018em; } .tag { letter-spacing: 0.12em; } .ok { letter-spacing: 0.06em; }"
        violations, *_ = MOD.check_css_text("bad.css", css)
        self.assertEqual(len(violations), 2)

    def test_rejects_off_scale_line_height(self):
        css = "p { line-height: 1.8; } .row { line-height: 14px; } .ok { line-height: var(--leading-reading); }"
        violations, *_ = MOD.check_css_text("bad.css", css)
        self.assertEqual(len(violations), 2)

    def test_rejects_small_serif_and_font_shorthand(self):
        css = (
            '.smallSerif { font-family: var(--font-serif); font-size: var(--text-sm); }\n'
            '.smallBrush { font-family: var(--font-brush); font-size: var(--text-base); }\n'
            '.shorthand { font: 600 15px/1.35 "Songti SC", serif; }\n'
            '.hardcoded { font-family: "PingFang SC", sans-serif; }\n'
        )
        violations, *_ = MOD.check_css_text("bad.css", css)
        self.assertEqual(len(violations), 4)

    def test_small_display_is_only_the_three_named_on_the_desk(self):
        css = "#termTop { font-family: var(--font-brush); font-size: var(--text-lg); }"
        self.assertEqual(MOD.check_css_text("web/deskband.css", css)[0], [])
        self.assertEqual(len(MOD.SMALL_DISPLAY), 3)
        for path, changed in (
                ("web/shell.css", css),
                ("web/deskband.css", css.replace("#termTop", "#other")),
                ("web/deskband.css", css.replace("--text-lg", "--text-sm")),
                ("web/deskband.css", css.replace("--font-brush", "--font-serif"))):
            self.assertEqual(len(MOD.check_css_text(path, changed)[0]), 1, changed)

    def test_accepts_display_brush_calligraphy(self):
        css = (
            ':root { --font-brush: "Xingkai SC","STXingkai","华文行楷","Kaiti SC","KaiTi","STKaiti","Songti SC","Noto Serif CJK SC",serif;'
            ' --text-almanac: 2.25rem; --text-dial: clamp(1.5rem, 27cqi, 6rem); }\n'
            '#almanac { font-family: var(--font-brush); font-size: var(--text-almanac); font-weight: var(--weight-semibold); line-height: 1; letter-spacing: 0.04em; }\n'
            '#dialName { font-family: var(--font-brush); font-size: var(--text-dial); font-weight: var(--weight-semibold); line-height: 1; }\n'
        )
        violations, *_ = MOD.check_css_text("dial.css", css)
        self.assertEqual(violations, [])

    def test_rejects_unscoped_font_smoothing(self):
        css = ":root { -webkit-font-smoothing: antialiased; -moz-osx-font-smoothing: grayscale; }"
        violations, *_ = MOD.check_css_text("bad.css", css)
        self.assertEqual(len(violations), 2)

    def test_rejects_divergent_token_value_and_small_hero_clamp(self):
        css = ":root { --text-xs: 0.68rem; --text-hero: clamp(1rem, 3vw, 2rem); }"
        violations, *_ = MOD.check_css_text("bad.css", css)
        self.assertEqual(len(violations), 2)

    def test_repository_stylesheets_pass(self):
        report = MOD.check_repository(ROOT)
        self.assertTrue(report["pass"], "\n".join(report["violations"]))


if __name__ == "__main__":
    unittest.main()
