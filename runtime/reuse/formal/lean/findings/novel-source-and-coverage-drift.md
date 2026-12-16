状态：fixed（回归测试 `Longe.Novel.Core.Tests.NovelStoreArchiveDerivedTests.QueryClaims_SourceRewrittenLater_IsUnresolvedForNewSnapshotButHistoryStays`、`QueryClaims_CoverageNeedsExactRevisionAndCompleteBlockSetPerExtractor`、`Longe.Novel.Context.Tests.NovelContextCompileTests.Compile_IsCompleteWhenEveryDocumentIsCoveredAtThatRevision`；提交见落地基线）

# novel-source-and-coverage-drift —— 旧快照读未来证据 / 来源被改写后仍被当作当前事实 / 覆盖率按">= 修订"且不看块集合

## Severity
High（故事档案的"证据有效性"与"索引完整性"都会被高估：作者改稿后旧的派生断言仍被当作当前事实；只处理一个块或只处理旧修订也能宣称整篇已覆盖）

## C# location
- `extensions/longe-plugin-novel-core/LocalNovelStore.Archive.cs`
  - `QueryClaimsAsync`：修复前遍历**当前** `branch.Claims`（用当前字典冒充历史语义），只做
    `SourceFailure(..., snapshot.DocumentRevisions)`（来源修订 ≤ 快照 + 旧修订原文是否匹配），
    没有复核"快照修订上该块/区间/引文是否仍然成立"。
  - `HasFullCoverage`：修复前遍历 `branch.Watermarks`，条件是 `CompletedRevision >= 快照修订`。
  - `ClaimsAt` / `VisibleAt`：修复前按"断言首次写入的 branchRevision ≤ 快照修订"过滤，
    导致"先取快照 → 派生稍后完成"这种正常 N04 流程查不到结果；同时无法表达"依据旧来源的版本仍对旧快照可见"。
- `extensions/longe-plugin-novel-core/LocalNovelStore.cs`：`NovelDerivationWatermarkState` /
  `NovelBranchRuntime.Watermarks` 只保存每个 (doc, extractor) 的**最新**水位，`IndexedBlockIds`/
  `PendingBlockIds` 完全没有被消费。

## Defect
三个独立缺陷，共同点是"把不可信/不完整的状态当成可信/完整"：

1. **来源改写后旧断言仍可信**：作者把来源块 r1 改写成 r2，新快照（r2）查询时，
   `source.Revision = 1 ≤ 2` 且 r1 的不可变原文仍与 `QuoteHash` 一致 ⇒ 判定"有效"，
   于是**用 r1 的旧原文证明 r2 的当前事实**。
2. **旧快照读未来来源/晚到决策**：按当前字典取断言内容（而不是当时的版本），
   于是旧快照能看到后来才产生的来源与作者决策。
3. **覆盖率不精确**：`CompletedRevision >= 修订` 允许"旧修订的水位"覆盖新修订；
   完全没有块级信息，所以"只处理一个块"也能宣称整篇覆盖。

## 反例（最小）
1. 书 `ch1` 有 `c1`（"第一段原文"）、`c2`；派生断言 `cl1` 引用 `c1@r1` 并带引文哈希。
   作者改 `c1` → r2。r2 快照查询：修复前 `cl1` 命中（用 r1 原文"证明"r2）。
2. 同一笔：快照 S(r1) → 派生完成于 r2 → 查询 S。修复前（按写入修订过滤）查不到，
   与 N04 "正文保存后异步派生、UI 仍用当前快照" 的正常流程冲突。
3. `ch1` 有 2 个块，派生 coverage 只声明 `IndexedBlockIds = ["c1"]`：修复前 `Complete = true`。

## Lean 模型 / 回归定理
- `LongeFormal/Novel/Story.lean`
  - `rewritten_source_is_not_valid`（块内容摘要 ≠ 引文 ⇒ 快照修订上无效）、
    `deleted_block_is_not_valid`；
  - `missing_block_is_not_coverage`、`pending_block_is_not_coverage`、`full_coverage`；
  - `author_decision_hidden_before_its_revision`、`older_derivation_stays_visible`、
    `future_source_hidden`（可见性按来源向量，不按写入时刻；作者决策是时间线事件）。
- `LongeFormal/Novel/Authority.lean`：`slice_safe_bounds`（来源区间校验）。

## Fix
- `QueryClaimsAsync` 改为 `PinnedSources(...)`：来源修订必须在快照向量内、旧修订原文与引文一致，
  **并且**在快照修订上该块仍存在、区间合法、原文仍与引文哈希一致；不满足即 `UnresolvedClaimIds`
  显式排除（不混入可信结果），旧快照按当时的原文仍然有效。
- `ClaimsAt` 改为按快照读历史版本：候选版本 = 来源全部落在快照向量内的版本（派生完成时刻无关），
  作者决策/撤回额外要求写入修订 ≤ 快照修订；无来源版本（撤回后清空）按时间线处理。
- 覆盖持久化升级为精确三元组 `(document, extractorVersion, revision) → {indexed, pending}`：
  每次派生写入该修订的完整块级结论；`HasFullCoverage` 要求某个 extractor 版本对快照里**每个**
  文档的**该修订**都块级完整（pending 为空且所有块被索引），旧修订水位不能替代新修订。
- 合同追加两个**可选**字段（`NovelDerivationWatermark.IndexedBlockIds` / `PendingBlockIds`），
  P3 的索引状态读取同一事实；既有调用点不受影响。
- 水位修订语义修正：本事务写过的输入文档覆盖到写入后修订（AI 区产物不是下一轮输入）。

## 回归测试
- `QueryClaims_SourceRewrittenLater_IsUnresolvedForNewSnapshotButHistoryStays`：改写 → 新快照
  unresolved、旧快照仍命中、只改其他块不影响、恢复原文后重新可信。
- `QueryClaims_CoverageNeedsExactRevisionAndCompleteBlockSetPerExtractor`：单块覆盖 false、
  同版本全块覆盖 true、其他 extractor 版本不能顶替、正文再改一块后 false。
- `QueryClaims_LateDerivationIsVisibleForTheSnapshotItWasComputedFrom`：快照 → 派生 → 查同一快照命中。
- `QueryClaims_OldSnapshotKeepsClaimSemantics_NotLaterDecision`：旧快照仍是 provisional。
