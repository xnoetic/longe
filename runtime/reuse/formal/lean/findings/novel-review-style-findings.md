状态：fixed（issue [#1121](https://github.com/xnoetic/longe/issues/1121) 的「审校增加文风类发现」部分；测试
`Longe.Novel.Review.Tests.NovelReviewStyleTests` / `NovelReviewChapterSampleTests` /
`Longe.Novel.Production.Tests.NovelBatchTests.Batch_ReviewRequestsStyleExplicitly_AndStyleFindingsNeverPause`；
形式化 `LongeFormal/Novel/ReviewStyle.lean`）

# novel-review-style-findings —— 审校只查一致性与约束，不查文风（#1121）

## Severity
Medium（不是崩溃，而是「审校结构上不可能报文风」）：
M58 真实试写（`/Users/eanzhao/Code/longe-artifacts/m58/live-final4/live-trial/`，4 章约 7000 字）
被所有者总编回看判为「故事成立，但 AI 腔重、细节过多、啰嗦」。四个批次审校报告
（`records/review-report.json`）里没有任何一条文风类发现——不是模型没看出来，而是：

- 批次审校请求 `ReviewCheckKinds.Default` = `[rules, semantic, placeholder]`，**从不请求 style**；
- 审校提示只说「审美建议不得标成硬冲突」，没有给模型任何文风判据；
- `style-suggestion` 的证据不要求 quote——即使模型报了文风建议，作者也无法定位到要改的句子。

## 源码锚点（修复前，`origin/main` 032618648）

- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs` `RunReviewCoreAsync`（约 755 行）：
  `new ReviewRequest(snapshot, [documentId], [], ReviewCheckKinds.Default, …)`。
- `src/Longe.Novel.Review.Local/NovelReviewService.cs` `ReviewAsync`：规则/占位检查之外只有一次语义调用，
  提示词里没有文风判据；`ValidateFinding` 对任何种类都不要求 quote。
- `src/Longe.Novel.Review/ReviewContracts.cs` `ReviewCheckKinds`：`Style = "style"` 早就存在，
  但没有任何调用方请求它。

## 反例（修复前的真实规则）

`LongeFormal/Novel/ReviewStyle.lean`：

```lean
def batchKindsLegacy : List CheckKind := defaultKinds            -- [rules, semantic, placeholder]
def deterministicStyleFindings (kinds) (textHasTics : Bool) : List Finding :=
  if requestsStyle kinds && textHasTics then [styleFinding] else []

theorem legacy_batch_never_reports_style (textHasTics : Bool) :
    deterministicStyleFindings batchKindsLegacy textHasTics = []          -- 无论正文如何
theorem legacy_accepts_style_without_quote :
    acceptLegacy styleFindingWithoutQuote = none                           -- 没引文也收
```

即：第一章正文有 8 次「了一下」、一处对白回声（问「停了几年了？」答「停了几年了。」），
而修复前的批次请求结构上不可能产出任何文风发现；同时不带宽引文的 style-suggestion 会被直接接受，
作者无从定位。

## 修复

1. **批次显式请求 style**（只改请求处）：`[.. ReviewCheckKinds.Default, ReviewCheckKinds.Style]`。
   `ReviewCheckKinds.Default` 的语义不变，Web 端默认请求仍是 Default。
2. **确定性检查（零模型调用，低误报）**：
   - 口头禅套语频次：词表 `StyleTics = ["了一下"]`，要求同时满足「出现次数 ≥ 3」与
     「每千字 > 4.0」（真实四章 2.3–4.7‰，只有第一章超阈值）；报 style-suggestion/minor，
     解释写清次数、频次与改写方向。
   - 对白回声：相邻两句引号对白里，前一句是问句、后一句去掉句末标点后逐字相同；
     报 style-suggestion/minor 并引用两句（真实四章只有第一章那处）。
3. **模型文风判据**：同一次语义调用的系统提示里追加 ⑥–⑪ 六条判据（段尾套路、细节反复、
   象征点破、只有动作没有内心、节奏单一、对白回声），要求 `style-suggestion` 的 evidence
   必须带能定位的原句 quote，解释写成「问题：…；改写方向：…」。
4. **接受面**：`ValidateFinding` 对 `style-suggestion` 要求正文证据带非空 quote，
   否则 `invalid-evidence:style-quote-missing:<doc>/<block>`（进入 `RejectedFindings`）。
5. **覆盖记账**（分支顺序与 C# `ReviewAsync` 逐字一致）：Style 只在「请求了 style ∧ 请求了 semantic ∧
   扫描集合非空 ∧ 模型可用 ∧ 预算允许 ∧ 输出可解析」时计入 `checkedKinds`；否则按分支记
   `style-model-not-requested`（没请求语义）/ `style-no-scanned-documents`（范围内没有可扫文档）/
   `style-model-unavailable`（模型不可用）/ `style-model-calls-not-permitted`（预算为 0）/
   `style-output-unparsed`（输出不可解析）——一律不把未跑的检查记成已覆盖。
6. **不影响硬冲突**：文风发现恒为 `StyleSuggestion`，批次的 `needsRevision` 只认
   `VerifiableConflict` + critical/major，因此文风建议永不触发修订轮、永不暂停批次。

## 回归定理（`formal/lean/LongeFormal/Novel/ReviewStyle.lean`）

```lean
theorem fixed_batch_reports_style (textHasTics : Bool) : …          -- 修复后请求含 style
theorem style_is_not_in_default : requestsStyle defaultKinds = false
theorem fixed_rejects_style_without_quote : accept styleFindingWithoutQuote = some "invalid-evidence:style-quote-missing"
theorem accepted_style_has_locatable_quote (finding) (h : accept finding = none) (hStyle : …) :
    finding.hasQuote = true ∧ finding.locatable = true
theorem accept_non_style_unchanged (finding) (hKind) : accept finding = acceptLegacy finding
theorem style_finding_never_requires_revision (findings) (finding) (hKind) : needsRevision (finding :: findings) = needsRevision findings
theorem major_conflict_requires_revision (findings) : needsRevision (hardConflict :: findings) = true
theorem style_covered_iff_all_conditions (plan) :
    style ∈ covered plan ↔ (requestsStyle kinds ∧ semanticRequested ∧ scannedAny ∧ modelAvailable ∧ budgetAllows ∧ outputParsed)
theorem uncovered_style_has_gap (plan) (hRequested) (hNotCovered) : styleGaps plan ≠ []
theorem gap_when_semantic_not_requested (plan) (hRequested) (hSemantic) : styleGaps plan = ["style-model-not-requested"]
theorem gap_when_no_scanned_documents (plan) (hRequested) (hSemantic) (hScanned) : styleGaps plan = ["style-no-scanned-documents"]
theorem gap_when_model_unavailable (plan) (…) : styleGaps plan = ["style-model-unavailable"]
theorem gap_when_budget_zero (plan) (… hBudget : budgetAllows = false) : styleGaps plan = ["style-model-calls-not-permitted"]
theorem gap_when_output_unparsed (plan) (… hParsed : outputParsed = false) : styleGaps plan = ["style-output-unparsed"]
theorem full_coverage_has_no_gap (plan) (六个条件都成立) : style ∈ covered plan ∧ styleGaps plan = []
theorem unrequested_style_is_silent (plan) (h) : style ∉ covered plan ∧ styleGaps plan = []
theorem unavailable_model_is_partial_coverage (plan) (…) : style ∉ covered plan ∧ styleGaps plan = ["style-model-unavailable"]
theorem zero_budget_is_partial_coverage (plan) (…) : style ∉ covered plan ∧ styleGaps plan = ["style-model-calls-not-permitted"]
theorem no_scanned_documents_is_partial_coverage (plan) (…) : style ∉ covered plan ∧ styleGaps plan = ["style-no-scanned-documents"]
```

## 单章审校样本（配合 #1122）

`tests/Longe.Novel.Review.Tests/Fixtures/live-m58/`：真实第一章 r2 原文 + 契约 r2 +
`review-response-live.chapter-0001.r2.json`（**真实单章审校样本输出**：DeepSeek deepseek-flash）。
`NovelReviewChapterSampleTests` 回放这份应答并断言：章内硬伤 1–3 被采纳、缺主语那条只能是
style-suggestion、确定性检查报出「了一下」8 次与对白回声、无引文的 style-suggestion 被拒。

Lead 用 `node tests/Longe.WebHost.Browser.Tests/novel-live-trial.mjs --evidence <dir>
--review-sample tests/Longe.Novel.Review.Tests/Fixtures/live-m58 --route deepseek/deepseek-flash`
可跑一次真实模型（预算上限 1 次调用），回执写在 `<dir>/review-sample/ReviewSampleReceipt.json`，
并把 `sample.reply.kind` 标成 `model`（手写样例时标 `handwritten`）。

## 仍未解决 / 有意不做

- 「文风效果」本身无法用回放验证：需要在改动后的提交上用同一份简报与校准再做一次真实试写，
  由所有者对照 #1121 的样例重读（本单只交付机械部分）。
- 确定性检查只覆盖两个低误报判据；段尾套路、象征点破等仍依赖模型判据
  （阈值/词表在 C# 常量里，扩表要同步改测试）。
- 覆盖模型对齐的那次返工：C# 在「请求了 style 但扫描集合为空」分支原先**没有任何** style 缺口，
  已补 `style-no-scanned-documents`（单测 `StyleCoverage_NoScannedDocumentRecordsItsOwnGap`，先 RED）；
  Lean 的 `Plan` 因此补齐 `semanticRequested` / `scannedAny` / `outputParsed` 三位，
  `styleGaps` 按 C# 分支顺序逐字产出缺口码。
- 起草与修订提示词的文风约束在 #1123 的另一单里（本单只动批次审校请求那一处）。
