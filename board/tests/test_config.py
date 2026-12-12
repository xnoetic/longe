"""配置模板 board.config.json：六档键名不变，显示名和触发说明与语义包规格里的阶段表一致。"""

from __future__ import annotations

import re
import unittest

from support import HERE, board, template

# vmap 代码里写死的键：seed 是默认档，public 是 release_progress 判定「能不能关闭」的那一档
SIX_KEYS = ["seed", "obligation", "scoped", "public", "bridged", "mature"]
ZH_LABELS = ["提出", "语义定稿", "已实现", "验收通过", "形式化对拍通过", "稳定"]
SPEC = HERE.parents[3] / "method" / "semantic-package.md"  # 复制进项目后没有这份文档，相关用例跳过


class ConfigTemplate(unittest.TestCase):
    def setUp(self):
        self.config = template()
        self.tiers = {t["key"]: t for t in self.config["closure_tiers"]}

    def test_six_closure_keys_are_unchanged_and_in_order(self):
        self.assertEqual([t["key"] for t in self.config["closure_tiers"]], SIX_KEYS)

    def test_chinese_labels_are_the_xp_stages(self):
        self.assertEqual([t["label"]["zh"] for t in self.config["closure_tiers"]], ZH_LABELS)

    def test_keys_and_labels_agree_with_the_script(self):
        self.assertEqual([t["label"]["zh"] for t in self.config["closure_tiers"]], list(board.STAGES))
        self.assertEqual(
            [t["key"] for t in self.config["closure_tiers"]], [board.STAGE_CLOSURE[s] for s in board.STAGES]
        )

    def test_every_tier_has_english_label_and_both_triggers(self):
        for tier in self.config["closure_tiers"]:
            with self.subTest(tier=tier["key"]):
                for field in ("label", "trigger"):
                    self.assertTrue(tier[field]["en"].strip())
                    self.assertTrue(tier[field]["zh"].strip())

    def test_triggers_match_the_stage_table_in_the_spec(self):
        zh = {key: tier["trigger"]["zh"] for key, tier in self.tiers.items()}
        self.assertEqual(zh["seed"], "主线已写进场景文件")
        self.assertEqual(
            zh["obligation"],
            "词、场景、规则经人裁定，这条主线相关的待裁定清单已清空；标了「要形式化」的规则写明了要证的性质，模型和向量已合入",
        )
        self.assertEqual(zh["scoped"], "代码和单元测试已合入")
        self.assertEqual(zh["public"], "这条主线下所有场景的验收样例回放通过")
        self.assertIn("语义包里列出的性质全部证完", zh["bridged"])
        self.assertIn("公理审计通过", zh["bridged"])
        self.assertIn("向量在真实实现上回放一致", zh["bridged"])
        self.assertIn("没有这类规则的主线跳过这一步", zh["bridged"])
        self.assertIn("上线后一段时间没有因缺陷返工", zh["mature"])
        self.assertIn("多长时间由项目定", zh["mature"])

    def test_the_stable_stage_names_no_number_of_days(self):
        trigger = self.tiers["mature"]["trigger"]
        self.assertNotRegex(trigger["zh"], r"\d")
        self.assertNotIn("天", trigger["zh"])
        self.assertNotRegex(trigger["en"], r"\d")
        self.assertNotRegex(trigger["en"].lower(), r"\bdays?\b")

    def test_no_tier_mentions_the_old_wording(self):
        text = str([(t["label"], t["trigger"]) for t in self.config["closure_tiers"]])
        for word in ("Lean", "第 ⑥ 层", "语义包编号", "一条命令验证", "30"):
            self.assertNotIn(word, text)

    def test_no_github_wording_is_left_in_the_tiers(self):
        text = str([(t["label"], t["trigger"]) for t in self.config["closure_tiers"]]).lower()
        for word in ("issue", "assignee", "release notes", "incident", "changelog"):
            self.assertNotIn(word, text)

    def test_colors_are_rrggbb(self):
        for tier in self.config["closure_tiers"]:
            self.assertRegex(tier["color"], re.compile(r"^#[0-9a-fA-F]{6}$"))

    def test_only_the_default_product_is_listed(self):
        # 模块不写在模板里：export 和 render 生成输入时按语义包补
        self.assertEqual([p["key"] for p in self.config["products"]], ["default"])

    def test_other_fields_follow_vmap_defaults(self):
        self.assertEqual(self.config["version"], 1)
        self.assertEqual(
            [level["key"] for level in self.config["formal_levels"]], ["none", "sop", "checked", "audited"]
        )
        self.assertEqual(self.config["focus_quarter"]["border_color"], "#f43f5e")
        self.assertEqual(self.config["focus_quarter"]["border_width"], 3)
        self.assertEqual(self.config["archive_rule"], {"after_mature_days": 30, "opacity": 0.35})
        self.assertEqual(self.config["ui"]["default_lang"], "zh")

    def test_top_level_keys_are_exactly_the_config_block(self):
        self.assertEqual(
            set(self.config),
            {"version", "products", "closure_tiers", "formal_levels", "focus_quarter", "archive_rule", "ui"},
        )


@unittest.skipUnless(SPEC.is_file(), "没有找到 method/semantic-package.md：这个用例只在 xp 仓库里跑")
class StillMatchesTheSpec(unittest.TestCase):
    """脚本里的阶段名、状态名和规格文档（method/semantic-package.md）逐字一致，防止两边漂开。"""

    @classmethod
    def setUpClass(cls):
        cls.spec = SPEC.read_text(encoding="utf-8")

    def test_stage_table(self):
        rows = re.findall(r"^\| (\S+) \| .+ \|$", self.spec, flags=re.M)
        found = [name for name in rows if name in board.STAGES]
        self.assertEqual(found, list(board.STAGES))

    def test_scenario_statuses(self):
        self.assertIn("、".join(f"`{s}`" for s in board.STATUSES), self.spec)

    def test_milestone_statuses(self):
        self.assertIn("、".join(f"`{s}`" for s in board.MILESTONE_STATUSES), self.spec)

    def test_progress_headings_and_columns(self):
        self.assertIn("| 主线 | 阶段 | 备注 |", self.spec)
        self.assertIn("| 场景 | 状态 | 备注 |", self.spec)
        self.assertIn("| 键 | 名字 | 目标日期 | 状态 |", self.spec)

    def test_the_stage_triggers_in_the_spec_are_what_the_config_says(self):
        config = {t["label"]["zh"]: t["trigger"]["zh"] for t in template()["closure_tiers"]}
        for stage in ("提出", "语义定稿", "已实现", "验收通过"):
            self.assertRegex(self.spec, rf"\| {stage} \| {re.escape(config[stage])} \|")


if __name__ == "__main__":
    unittest.main()
