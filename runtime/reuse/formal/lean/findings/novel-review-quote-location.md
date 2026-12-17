状态：fixed（issue [#1122](https://github.com/xnoetic/longe/issues/1122) 的验收补修；测试
`Longe.Novel.Review.Tests.NovelReviewQuoteLocationTests` / `NovelReviewChapterSampleTests`；
形式化 `LongeFormal/Novel/ReviewQuoteLocation.lean`）

# novel-review-quote-location —— 跨段落拼接的引文被 `quote-mismatch` 误拒（#1122 补修）

## Severity
Medium（不是崩溃，而是「内容逐字正确却被整条丢弃」）：
M58 后续在 #1122 落地提交上的真实单章审校（DeepSeek deepseek-flash，1 次调用）返回 10 条发现，
采纳 7 条 + 确定性检查 2 条 = 报告 9 条；**被拒 3 条，原因全是
`invalid-evidence:quote-mismatch:chapter-0001/body`**：

| 条 | quote | 原文里的真实形态 |
|---|---|---|
| 手机朝向矛盾（major，第一章 4 处硬伤之一） | 「手机屏幕还亮着，那条通知在上面。他没有翻过来。」 | 「…在上面。⏎⏎他没有翻过来。」 |
| 「那条通知」悬空指代（needs-confirmation） | 同上 | 同上 |
| 取件日期重复（文风建议） | 「取件日期：留空。笔停了一下。他把取件日期那一栏空着。」 | 「留空。⏎⏎笔停了一下。…」 |

也就是说：模型把相邻两段拼成了一句（丢掉段落之间的 `"\n\n"`），内容逐字正确，但
`ValidateFinding` 只做 ordinal 精确查找，于是整条发现被拒——#1122 的「4 处硬伤」里
手机朝向那一处就是这样丢的（其余 3 处已作为 major 采纳）。

## 源码锚点（修复前，`origin/main` 07f48b23f 之前的 #1122 落地提交 fcfd1860b）

- `src/Longe.Novel.Review.Local/NovelReviewService.cs` `ValidateFinding`：
  ```csharp
  if (!string.IsNullOrEmpty(item.Quote) &&
      !block.Text.Contains(item.Quote, StringComparison.Ordinal))
  {
      return Reject($"invalid-evidence:quote-mismatch:{evidenceDocumentId}/{item.BlockId}");
  }
  ... new NovelSourceSpan(block.Text.IndexOf(item.Quote, StringComparison.Ordinal), item.Quote.Length)
  ... NovelHash.Sha256Hex(item.Quote)
  ```
  精确匹配失败即整条拒绝；`Span`/`QuoteHash` 也都按模型给的 quote 计算。

## 修复

- 新增 `NovelReviewService.TryLocateQuote`：先 exact ordinal；失败后把正文与 quote 各自去掉全部
  空白字符（`char.IsWhiteSpace`，含换行）再查找一次，命中后把区间映射回**原文**下标
  （起点 = 命中区间第一个非空白字符的原文下标，终点 = 最后一个非空白字符的原文下标 + 1）。
  去空白后仍不是子串就按原样拒绝（原因码与顺序都不变）。
- `NovelSourceRef.Span` 记映射后的原文区间；`QuoteHash` 改成对**原文切片**求哈希
  （与 core 的 `NovelJson.HashText` 同算法：UTF-8 SHA-256 小写 hex），不再对模型给的 quote 求哈希
  ——精确命中时两者相同（回归测试钉住）。
- 正文证据与基线证据走同一条规则（#1118 的接受面其余语义不变）。
- 审校系统提示补一句「quote 必须是正文里连续的原文，不要把相邻段落拼成一句话；需要引用两处时
  拆成两条 evidence」。

## Lean（`formal/lean/LongeFormal/Novel/ReviewQuoteLocation.lean`）

正文/引文都是 `List Char`，`space` 是空白谓词，`squeeze` 去掉全部空白。
`locate text quote` 返回**区间** `(start, length)`，分支与 C# `TryLocateQuote` 逐条对应：
空引文 ⇒ none；`exactAt = some i` ⇒ `(i, quote.length)`；否则把去空白后的引文在去空白后的正文里
找首个位置 h，起点取第 h 个非空白字符的原文下标（模型里 `nthNonSpace text h`，即 C# 的 `ps[h]`）、
长度取 `ps[h+n-1] + 1 - ps[h]`；找不到 ⇒ none。

- 反例（修复前只认精确 infix）：`legacy_rejects_cross_paragraph`（`decide`：正文「甲。⏎⏎乙。」
  的跨段落引文精确查找失败）、`cross_paragraph_span`（`decide`：修复后同一引文给出区间 `(0, 6)`）、
  `cross_paragraph_slice`（`decide`：该区间切片就是含 `⏎⏎` 的原文，`QuoteHash` 哈希的正是这 6 个字符）。
- 回归（对任意正文与 quote）：
  - ① `locate_exact_same_span`：精确命中时给出与精确定位相同的区间；
  - ② `locate_slice_matches`：命中时**区间切片去空白后恰好等于引文去空白后**（`QuoteHash` 哈希的那段原文）；
  - ③ `locate_none_of_not_infix`：去空白后不是子串 ⇒ 仍拒绝；
  - ④ `locate_bounds`（区间落在正文内）与 `locate_length_pos`（引文非空时长度为正）；
  - ⑤ `locate_complete`：去空白后能匹配 ⇒ 一定定位成功（本次「误拒」缺陷的回归定理）。
- 支撑引理：`take_matches`（前缀切片的去空白长度）、`slice_matches`（下标窗口 ↔ 去空白流）、
  `nthNonSpace_le`、`nthNonSpace_lt_length`、`nthNonSpace_isSome`、`findInfix_some_of_prefix`。
- 抽象掉：Unicode 空白全集（`space` 只取四种）、UTF-16 码元语义、SHA-256 本身
  （模型只保证「被哈希的切片就是 `locate` 给出的区间」，切片字符串与哈希算法由 C# 与 xUnit 钉住）。

## 真实样本 fixture

- 新增 `tests/Longe.Novel.Review.Tests/Fixtures/live-m58/review-response-live.chapter-0001.r2.json`
  = 上面那次真实审校的模型输出 JSON 数组（10 条，只有数组本体，不含请求/请求头/凭据字段）。
- 删掉手写样例；`LiveM58Fixture`、`NovelReviewChapterSampleTests` 与
  `novel-live-trial.mjs --review-sample`（dry-run 缺省应答与回执里的 `reply.kind`）都改为引用
  live 应答；fixture README 不再写本机绝对路径。
- 回放断言：4 处章内硬伤（夹克颜色 / 手机朝向 / 动作顺序 / 视角）都是
  `verifiable-conflict` + `major`，「那条通知」是 `needs-confirmation`，被拒 **0** 条；
  跨段落命中的 Span 切片含 `"\n\n"` 且 `QuoteHash` 等于切片哈希；精确命中时 `QuoteHash` 等于
  quote 的哈希。

## 仍未解决 / 有意不做

- 空白不敏感只放宽空白：内容不符（例如「转过来」vs「翻过来」）仍拒绝（单测覆盖）。
- 不建模「首个命中位置」的先后顺序，也不建模哈希算法本身（见 Lean 文件头「抽象掉」）。
- 悬空指代仍没有确定性规则（#1122 原判断：需要分词才能低误报）。
