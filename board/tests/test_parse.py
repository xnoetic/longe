"""场景文件的解析：能认的写法，和每一种格式错误。"""

from __future__ import annotations

import unittest

from support import board, library_text, parse_issues, parse_ok


class ParseStructure(unittest.TestCase):
    def test_fixture_lending(self):
        module = parse_ok(library_text("lending/02-scenarios.md"))
        self.assertEqual(module.key, "lending")
        self.assertEqual(module.display, "借阅")
        self.assertEqual([m.num for m in module.mainlines], [1, 2, 3])
        self.assertEqual([m.title for m in module.mainlines], ["借书", "读者办证", "还书和逾期"])
        self.assertEqual([m.milestone for m in module.mainlines], ["M1", "M1", "M2"])
        self.assertEqual(
            [[s.num for s in m.scenarios] for m in module.mainlines], [[1, 2], [3], [4, 5]]
        )
        first = module.mainlines[0]
        self.assertEqual([(d.module, d.num) for d in first.deps], [(None, 2), ("catalog", 1)])
        self.assertEqual(first.scenarios[0].title, "读者借出一本在架的书")
        self.assertEqual(first.scenarios[0].mainline, 1)

    def test_line_numbers_are_recorded(self):
        first = parse_ok(library_text("lending/02-scenarios.md")).mainlines[0]
        self.assertEqual(first.line, 5)
        self.assertEqual(first.milestone_line, 6)
        self.assertEqual(first.deps_line, 7)
        self.assertEqual(first.scenarios[0].line, 11)
        self.assertEqual(first.deps[1].line, 7)

    def test_scenario_numbers_do_not_restart_per_mainline(self):
        module = parse_ok(
            """
            # 借阅：场景
            ## F-1 借书
            ### S-1 甲
            ## F-2 办证
            ### S-2 乙
            """
        )
        self.assertEqual([(s.num, s.mainline) for m in module.mainlines for s in m.scenarios], [(1, 1), (2, 2)])

    def test_metadata_is_optional(self):
        mainline = parse_ok("# 借阅：场景\n## F-1 借书\n### S-1 甲\n").mainlines[0]
        self.assertIsNone(mainline.milestone)
        self.assertEqual(mainline.deps, [])

    def test_metadata_may_follow_blank_lines(self):
        mainline = parse_ok(
            """
            # 借阅：场景

            ## F-1 借书

            里程碑：M1

            依赖：F-2

            ## F-2 办证
            """
        ).mainlines[0]
        self.assertEqual(mainline.milestone, "M1")
        self.assertEqual([(d.module, d.num) for d in mainline.deps], [(None, 2)])

    def test_ascii_colon_and_fullwidth_comma_are_accepted(self):
        mainline = parse_ok(
            """
            # 借阅:场景
            ## F-1 借书
            里程碑:M1
            依赖: F-2，catalog/F-1
            ## F-2 办证
            """
        ).mainlines[0]
        self.assertEqual(mainline.milestone, "M1")
        self.assertEqual([(d.module, d.num) for d in mainline.deps], [(None, 2), ("catalog", 1)])

    def test_headings_inside_code_fences_are_ignored(self):
        module = parse_ok(
            """
            # 借阅：场景
            ## F-1 借书
            ```markdown
            ## F-9 这不是主线
            ### S-9 这不是场景
            ```
            ### S-1 真场景
            ~~~
            ## F-8 这也不是
            ~~~
            """
        )
        self.assertEqual([m.num for m in module.mainlines], [1])
        self.assertEqual([s.num for s in module.mainlines[0].scenarios], [1])

    def test_prose_headings_do_not_break_parsing(self):
        module = parse_ok(
            """
            # 借阅：场景
            ## 说明
            一些话。
            ## F-1 借书
            ### 备注
            ### S-1 甲
            #### 做不成的情况
            """
        )
        self.assertEqual([s.num for s in module.mainlines[0].scenarios], [1])

    def test_metadata_like_line_inside_a_scenario_is_just_text(self):
        mainline = parse_ok(
            """
            # 借阅：场景
            ## F-1 借书
            ### S-1 甲
            依赖：读者要有证
            """
        ).mainlines[0]
        self.assertIsNone(mainline.milestone)
        self.assertEqual(mainline.deps, [])

    def test_metadata_like_line_after_a_sub_heading_is_plain_text(self):
        # 主线标题之后又出现了别的标题：后面的「里程碑：」行不再是元数据，既不识别也不报错
        mainline = parse_ok("# 借阅：场景\n## F-1 借书\n#### 说明\n里程碑：M1\n").mainlines[0]
        self.assertIsNone(mainline.milestone)

    def test_bom_and_crlf(self):
        module, issues = board.parse_scenarios(
            "\ufeff# 借阅：场景\r\n## F-1 借书\r\n里程碑：M1\r\n### S-1 甲\r\n",
            key="lending",
            path="semantics/lending/02-scenarios.md",
        )
        self.assertEqual(issues, [])
        self.assertEqual(module.mainlines[0].milestone, "M1")
        self.assertEqual(module.mainlines[0].scenarios[0].line, 4)

    def test_module_with_no_mainline_is_allowed(self):
        module = parse_ok("# 借阅：场景\n\n还没写主线。\n")
        self.assertEqual(module.mainlines, [])

    def test_display_name_may_contain_a_colon(self):
        self.assertEqual(parse_ok("# 借阅：外借：场景\n").display, "借阅：外借")


def lines_of(issues):
    return [(i.line, i.message) for i in issues]


class ParseErrors(unittest.TestCase):
    def assert_one(self, text: str, line: int, fragment: str):
        issues = parse_issues(text)
        self.assertEqual(len(issues), 1, lines_of(issues))
        self.assertEqual(issues[0].line, line, lines_of(issues))
        self.assertIn(fragment, issues[0].message)
        self.assertEqual(issues[0].path, "semantics/lending/02-scenarios.md")
        self.assertEqual(issues[0].code, "format")

    def test_missing_h1(self):
        self.assert_one("## F-1 借书\n### S-1 甲\n", 1, "缺少一级标题")

    def test_h1_without_suffix(self):
        self.assert_one("# 借阅\n## F-1 借书\n", 1, "一级标题应写成")

    def test_second_h1(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n# 另一个：场景\n", 3, "第二个一级标题")

    def test_scenario_before_any_mainline(self):
        self.assert_one("# 借阅：场景\n### S-1 甲\n## F-1 借书\n", 2, "不在任何主线下面")

    def test_scenario_after_a_non_mainline_section(self):
        self.assert_one(
            "# 借阅：场景\n## F-1 借书\n### S-1 甲\n## 附录\n### S-2 乙\n", 5, "不在任何主线下面"
        )

    def test_mainline_without_name(self):
        self.assert_one("# 借阅：场景\n## F-1\n", 2, "主线标题应写成")

    def test_mainline_typos(self):
        self.assert_one("# 借阅：场景\n## F1 借书\n", 2, "主线标题应写成")
        self.assert_one("# 借阅：场景\n## F-1借书\n", 2, "主线标题应写成")

    def test_scenario_typos(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n### S1 甲\n", 3, "场景标题应写成")
        self.assert_one("# 借阅：场景\n## F-1 借书\n### S-1\n", 3, "场景标题应写成")

    def test_duplicate_mainline_number(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n## F-1 还书\n", 3, "F-1 重复（第 2 行已有）")

    def test_duplicate_mainline_number_with_leading_zero(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n## F-01 还书\n", 3, "F-1 重复")

    def test_duplicate_scenario_number_even_across_mainlines(self):
        self.assert_one(
            "# 借阅：场景\n## F-1 借书\n### S-1 甲\n## F-2 办证\n### S-1 乙\n", 5, "S-1 重复（第 3 行已有）"
        )

    def test_two_milestone_lines(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n里程碑：M1\n里程碑：M2\n", 4, "两行「里程碑：」")

    def test_empty_milestone(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n里程碑：\n", 3, "后面要写里程碑的键")

    def test_milestone_with_space(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n里程碑：第 一期\n", 3, "不能含空白")

    def test_two_dependency_lines(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n依赖：F-2\n依赖：F-3\n", 4, "两行「依赖：」")

    def test_empty_dependency_line(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n依赖：\n", 3, "后面要写主线")

    def test_bad_dependency_items(self):
        for bad in ("F1", "F-x", "lending/S-1", "catalog/", "a/b/F-1"):
            with self.subTest(bad=bad):
                self.assert_one(f"# 借阅：场景\n## F-1 借书\n依赖：{bad}\n", 3, "写法不对")

    def test_trailing_comma_in_dependencies(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n依赖：F-2,\n", 3, "写法不对")

    def test_metadata_after_other_content(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n读者借书。\n里程碑：M1\n", 4, "必须紧跟在主线标题下面")

    def test_unclosed_code_fence(self):
        self.assert_one("# 借阅：场景\n## F-1 借书\n```\n### S-1 甲\n", 3, "代码围栏没有闭合")

    def test_all_problems_are_reported_not_just_the_first(self):
        issues = parse_issues(
            """
            # 借阅
            ## F1 借书
            ### S-1 甲
            ## F-2 办证
            依赖：F-x
            """
        )
        self.assertEqual(sorted(i.line for i in issues), [1, 2, 3, 5], lines_of(issues))

    def test_issue_text_has_file_and_line(self):
        issues = parse_issues("# 借阅\n")
        self.assertTrue(issues[0].text().startswith("semantics/lending/02-scenarios.md:1: "))


if __name__ == "__main__":
    unittest.main()
