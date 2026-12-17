状态：fixed（issue [#1118](https://github.com/xnoetic/longe/issues/1118)；回归测试 `Longe.Novel.Review.Tests.NovelReviewBaselineEvidenceTests`；形式化 `LongeFormal/Novel/ReviewEvidence.lean`）

# novel-review-baseline-evidence-rejected —— 审校证据只认被审正文，引用创作契约的发现整条被丢弃

## Severity
Medium（不是崩溃，而是「该报的问题被静默吞掉 + 覆盖状态失真」）：
M58 DeepSeek 真实试写（`m58/live-final4/live-trial`）第 2–4 章每份审校报告的
`coverageComplete` 都是 `false`，`unknownAreas` 里都有一笔
`invalid-evidence:unknown-document:creative-contract`。模型把创作契约（`documentId=creative-contract`，
报告 `baselines.intent` 钉在 r2）的条款一并列进 evidence 时，`ValidateFinding` 只在本次扫描集合
（只有被审那一章）里查文档，于是**整条发现被丢弃**——恰恰是最该报的「违反创作契约」类发现
（例如第 4 章新增了契约里没有的腾退限期线、婚宴线）。作者既看不到这条结论，也分不清
「真没查到」与「证据格式被拒」。

## Source location
- `src/Longe.Novel.Review.Local/NovelReviewService.cs`
  - `ValidateFinding`（约 394 行）：修复前
    `if (envelope.DocumentId is null || !documents.TryGetValue(...))` /
    `if (!documents.TryGetValue(evidenceDocumentId, out var evidenceDocument))`
    只查 `documents`（= `request.ScopeDocumentIds` 里成功读到的文档），因此任何
    `creative-contract` 引用一律 `invalid-evidence:unknown-document:creative-contract`。
  - `LoadBaselinesAsync`（约 480 行）：本就把 `Snapshot.CanonRevision` / `Snapshot.IntentRevision`
    指向的文档按**钉住修订**读出来；`BuildReviewPrompt`（约 514 行）也把基线块写进提示——
    即「拿契约当意图基线」与「不能用契约条款作证据」这两个事实同时存在。
  - `ReviewAsync`（约 286 行）：被拒发现只留一个 `unknownAreas` 代码，报告里没有任何
    可读的被拒清单。
- `src/Longe.Novel.Review/ReviewContracts.cs`
  - `Finding`（55 行）：只有一个 `Evidence` 列表，没有区分「被审正文引用」与「基线参照引用」的位置。
  - `ReviewReport`（127 行）：没有 `RejectedFindings`。

## 反例（修复前的真实规则）
把一次审校抽象为「每个发现给出一个证据列表」，证据来自三处之一：被审正文（`manuscript`）、
报告钉住的作者基线（`baseline`）、以及两者之外（`foreign`）。修复前的规则
（`ReviewEvidence.lean` 的 `legacyIntake`）是：

```
legacyClassify e = if e.source = manuscript then <块/引文校验> else .error (unknownDocument e.documentId)
```

最小反例（`manuscriptRef` = 第 3 章正文一句，`contractRef` = 契约 r2 的 `contract-body` 一句，
钉住表 `pinnedContract = [(2, 2)]`）：

```lean
theorem legacy_rejects_contract_clause_evidence :
    legacyIntake [manuscriptRef, contractRef] = .reject (.unknownDocument 2)
theorem legacy_report_loses_finding_and_is_incomplete :
    (runLegacyFindings [[manuscriptRef, contractRef]]).adopted.length = 0
    ∧ (runLegacyFindings [[manuscriptRef, contractRef]]).rejected.length = 1
    ∧ coverageComplete (runLegacyFindings [[manuscriptRef, contractRef]]) = false
```

即：一条「正文 + 契约」的混合证据发现 → 采纳 0 条、拒绝 1 条、报告覆盖不完整。
这与 live 记录一致（第 2–4 章各丢一条发现，每份报告都标未覆盖完全）。

## 修复
- 证据接受面（`intake`）：`manuscript` 与 `baseline` 都是合法来源，但**逐块同样严格**——
  块必须存在、引文必须在该修订的块文本里命中；`baseline` 还要求文档**在钉住表里**
  （等价于 `LoadBaselinesAsync` 真的读到了这份基线文档），不在表里仍是 `unknown-document`。
  `foreign` 同样是 `unknown-document`。**校验器不做修订号比对**：基线文档由
  `LoadBaselinesAsync` 按钉住修订加载，`NovelSourceRef.Revision` 直接取加载文档的修订号，
  所以「引用落在钉住修订上」是加载器的构造性质（模型写在文件头「建模假设」里，并由
  `Review_BaselineEvidenceUsesPinnedRevisionNotHead` 用真实 store 覆盖）。
- 必须锚定被审正文：采纳后正文证据非空，否则 `invalid-evidence:baseline-only:<documentId>`
  （原因点名被引用的基线文档，而不是笼统的「未知文档」）。
- 结构安全：基线引用进 `Finding.BaselineEvidence`（默认空、可缺省、旧记录可读），
  `Finding.Evidence` 仍只放正文引用，因此 `NovelRevisionProposalService.ValidateFindingOwnershipAsync`、
  `EffectiveDirectionImpactAsync`、`NovelContinuityService`、`NovelExportService`、
  `NovelBatchEngine` 里「按 evidence 文档推导目标/写范围/影响」的路径都拿不到契约块。
- 可读性：`ReviewReport.RejectedFindings` 记序号、`documentId`、`kind`、解释截断摘要与原因码；
  `unknownAreas` 继续记覆盖缺口（覆盖不完整就是不完整）。
- 提示词：明确「evidence 至少要有一条指向被审正文；可附带引用作者基线（契约/正史）块作为依据，
  但只有基线证据的发现一律不采纳」。

回归定理（`formal/lean/LongeFormal/Novel/ReviewEvidence.lean`）：

```lean
theorem fixed_accepts_contract_clause_evidence :
    intake pinnedContract [manuscriptRef, contractRef] = .accept [manuscriptRef] [contractRef]
theorem accepted_manuscript_nonempty : intake pinned evs = .accept ms bl → ms ≠ []
theorem accepted_baseline_evidence_located_and_pinned :
    intake pinned evs = .accept ms bl →
      ∀ e ∈ bl, e.source = .baseline ∧ e.blockExists = true ∧ e.quoteMatches = true
        ∧ isPinned pinned e.documentId = true
theorem fixed_rejects_baseline_only_with_reason :
    intake pinnedContract [contractRef] = .reject (.baselineOnly 2)
-- 引文取自 head 新稿、钉住修订的块文本里没有 ⇒ quote-mismatch（校验器只比对块文本）
theorem baseline_evidence_quoting_head_only_text_is_rejected :
    intake pinnedContract [manuscriptRef, contractHeadTextRef]
      = .reject (.quoteMismatch 2 3)
-- 守恒与不回退（对任意信封列表 / 任意钉住表成立）
theorem adopted_plus_rejected_counts_every_envelope (pinned) (envelopes) :
    (runFindings pinned envelopes).adopted.length
        + (runFindings pinned envelopes).rejected.length = envelopes.length
theorem legacy_accepted_is_still_accepted (pinned) (evs) (ms) (bl) :
    legacyIntake evs = .accept ms bl → intake pinned evs = .accept ms []
theorem baseline_evidence_never_a_repair_target (ms bl) (hB : ∀ e ∈ bl, e.source = .baseline) :
    repairTargets (ms ++ bl) = repairTargets ms
theorem rejection_means_incomplete (report : Report) (h : report.rejected ≠ []) :
    coverageComplete report = false
```

## 未覆盖（诚实边界）
- 模型不证明「引文比对算法」正确（`quoteMatches` 是抽象布尔，C# 用
  `block.Text.Contains(quote, StringComparison.Ordinal)`）；它只证明可定位性逐条被要求。
- 模型不建模报告持久化/编解码与 `missingEvidence`、豁免、发现状态机。
- 基线修订的**加载**（`GetDocumentAsync` 带钉住修订）不在模型里证明，也不在 C# 校验器里体现：
  模型照实只要求「基线文档在钉住表里」+ 块/引文可定位，修订号来自加载器。「引用落在钉住修订上」
  由 `Review_BaselineEvidenceUsesPinnedRevisionNotHead`（契约 head r3 / 钉住 r2）用真实 store 覆盖。
- 信封级 `documentId` 校验（C# `ValidateFinding` 的 `anchorKnown`）未建模：它只决定
  `RejectedFinding.DocumentId` 的记录值与被拒时机，不改变证据项的接受面。
