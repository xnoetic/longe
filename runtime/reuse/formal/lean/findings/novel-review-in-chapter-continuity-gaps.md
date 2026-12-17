状态：fixed（issue [#1122](https://github.com/xnoetic/longe/issues/1122)；测试
`Longe.Novel.Review.Tests.NovelReviewStyleTests.SystemPrompt_CarriesInChapterChecklistAndStyleCriteria`、
`NovelReviewChapterSampleTests`；无新增状态/接受面语义的确定性规则——见下文「为什么没加悬空指代规则」）

# novel-review-in-chapter-continuity-gaps —— 审校漏检章内硬伤（#1122）

## Severity
Medium（不是崩溃，而是「审校提示缺判据 ⇒ 章内硬伤漏检」）：
M58 真实试写第一章（`/Users/eanzhao/Code/longe-artifacts/m58/live-final4/live-trial/chapters/chapter-0001.md`，
1711 字）人工逐句核对出 4 处章内硬伤，`batch-6107c73fda07:ch1:review` 的审校只报了 2 处
（`coverageComplete=true`，两条都停在未决）：

| # | 原文 | 审校 |
|---|---|---|
| 1 | 「洗得发白的蓝夹克」→ 结尾「红色的夹克袖口」 | 检出 |
| 2 | 后盖已开、机芯已看，下文又「递表过来」；同段「林致远没抬头」却「他看见……」 | 检出 |
| 3 | 手机已「屏幕朝下扣在柜台角上」，结尾又「屏幕还亮着，那条通知在上面」，前文只有一通来电 | 未检出 |
| 4 | 「超声清洗机的盖扣上，按了开关」缺主语 | 未检出（语言层） |

## 源码锚点（修复前，`origin/main` 032618648）

- `src/Longe.Novel.Review.Local/NovelReviewService.cs` `ReviewAsync` 的系统提示（约 249 行）：
  只有「只依据固定修订正文证据判断」「证据不足用 needs-confirmation」「审美建议不得标成硬冲突」
  这类总则，**没有**任何「拿本章前文对照」的判据——模型只能凭自己的注意力决定查什么。
- 同文件 `BuildReviewPrompt`：正文按块拼进用户提示（这一半是对的，问题只在系统提示缺判据）。
- 同文件 `ValidateFinding`：只校验证据可定位，没有种类级要求。

## 修复（提示词判据 + 文风分流）

系统提示改为 `BuildSystemPrompt(styleRequested)`，固定追加**章内一致性检查清单**：

- ① 同一人物的外观/衣着（颜色、部件、磨损）前后是否一致；
- ② 物件的位置、朝向、开合状态（扣上/打开、放下/拿在手里）是否前后矛盾；
- ③ 动作顺序是否自相矛盾（已完成的动作不能在后文又当成第一次发生）；
- ④「那/这 + 量词」类指代在本章前文有没有出现过对应对象，没有前文对象的悬空指代用 needs-confirmation；
- ⑤ 视角是否矛盾（写「没抬头」却又「看见」）；
- 语言层问题（缺主语、病句、标点、用字）用 style-suggestion，**不得**标成硬冲突。

措辞刻意写成「逐条拿本章前文对照，只报能在原文里指出两处依据的问题」，没有「必须检出」这类
诱导造假的说法（单测 `SystemPrompt_CarriesInChapterChecklistAndStyleCriteria` 同时断言
`DoesNotContain("必须检出")` / `DoesNotContain("必须报")`）。

第 4 处（缺主语）按语言层处理：报告它可以，但只能是 style-suggestion——单章审校样本回放测试
`ReviewSample_ChapterOne_AdoptsTheFourInChapterDefectsAndKeepsStyleAsSuggestion` 断言
「含『缺主语』的那条 kind = style-suggestion」且不存在同内容的 verifiable-conflict。

## 为什么没加「悬空指代」确定性规则

要求 2 允许「误报可控才加，否则说明」。实测：在真实四章上用一个朴素规则
（`那 + 量词(条只张份件把块根台…，不含「个」) + 1–4 字名词`，取该名词是否在本章前文出现过）
扫描，命中 7/3/6/3 处，绝大多数是误报：

```
ch1 「那只手往上看」  ← 名词边界判错（吞掉了后面的动词）
ch1 「那件洗得发白」  ← 同上
ch1 「那根蓝色的线」  ← 前文其实出现过「蓝色的…工装线」
ch2 「那张单子」      ← 前文有「房屋权属那张单子,我都核对过」（半角逗号写法）
ch3 「那只一样」      ← 「父亲那只一样」，名词是「表」不是「一样」
```

中文名词边界需要分词/词性信息，仓库里没有这样的依赖；用闭集名词表又太脆。
按「低误报优先」，本单**不加**这条确定性规则，只保留提示词判据（④），并把实测结果留在这里。
因此本单**没有**新增确定性规则 ⇒ 悬空指代的「修复前反例/修复后回归定理」不适用；
本单唯一改变审校语义的部分是文风类发现（覆盖与接受面），形式化见
`novel-review-style-findings.md` 与 `LongeFormal/Novel/ReviewStyle.lean`。

## 回归样本（#1122 验收要求）

- 单章审校样本：`tests/Longe.Novel.Review.Tests/Fixtures/live-m58/chapter-0001.r2.txt`
  （真实第一章，逐字节）+ 契约 r2 + 真实单章审校应答
  （`review-response-live.chapter-0001.r2.json`）。
- `NovelReviewChapterSampleTests` 断言 1–3 都被采纳（按解释关键字定位：`夹克颜色` /
  `动作顺序` / `视角矛盾` / `那条通知`），4 只能是 style-suggestion；
  另有一条断言「去掉那条 style-suggestion 的 quote 后它被拒、其余不受影响」。
- 真实模型回放入口：`novel-live-trial.mjs --review-sample <fixture 目录>`（预算上限 1 次调用，
  回执标记 `routed-replay`，不冒充真实）。#1122 落地后已经在真实 DeepSeek 上跑过一次，
  真实应答就是 fixture 里的 `review-response-live.chapter-0001.r2.json`；那次运行暴露的
  「跨段落引文被误拒」由 #1122 补修修掉（见 `novel-review-quote-location.md`）。

## 仍未解决 / 有意不做

- 提示词判据只能提高检出概率，不能保证「4 处全检出」；确定性补强的可靠做法需要中文分词或
  结构化物件状态表，超出本单范围。
- 本单没有改审校的发现种类/状态机（除文风类的覆盖与 quote 要求），因此 #1122 侧不新增 Lean 模型。
