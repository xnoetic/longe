状态：fixed（回归测试 `Longe.Novel.Context.Tests.NovelProjectionTests.Definition_WritesDerivedCharacterDocumentAndLeavesManuscriptUntouched`、`Notification_IgnoresDerivedDocumentEvents`、`Definition_TruncatesLongBlockWithExactSpanAndLeavesPending`、`Definition_ResumesFromResultMemoAfterCheckpointCrash`、`Definition_RestartAfterArm_DoesNotRecallTheModel`、`Definition_PublishReplayIsIdempotent`、`Definition_CorruptPublishInputFailsClosed`、`LlmBiographyExtractorTests.Configured_ParsesAllThreeAxesStrictly`）

# novel-projection-recovery-and-target —— 派生写进正文并自激、结果窗口会丢、截断块哈希必失败、三轴永远抽不出来

## Severity
High（污染正文与导出；崩溃窗口丢已完成结果或重复付费；截断块让发布必然失败；三轴缺失让后端过滤永远命中不了）

## C# location
- `extensions/longe-plugin-novel-context/NovelProjectionDefinition.cs`（修复前）
  - `TargetDocument` 指向**正文文档**并写 `ai-summary` 块：导出会混入小传摘要；派生自己的
    `DocumentCommitted` 又会被订阅者当成"正文变更"，形成无限再提取。
  - 模型调用结果只放在返回的检查点里：**结果到检查点之间崩溃**就丢结果（下次只见到 arm ⇒ 结果未知）。
  - arm memo 的探测用同一个 key 写占位值，自己把自己挡住，导致恢复永远失败。
  - `MaxBlockCharacters` 截断后仍用**截断文本的哈希**当整块引文 ⇒ core 的整块校验必然
    `novel/source-unresolved`；且 `MaxInputBlocks` 之外的块没有任何 pending 记录，覆盖率仍宣称完整。
  - publish 阶段输入坏了会 `?? new NovelScope(LocalOwnerId, ...)` 兜底 ⇒ 可能替别人写书。
  - `LlmBiographyExtractor` 的 schema 只有 id/predicate/object/kind/blockId：`StoryTime` /
    `Reveal` / `Knowledge` 全部丢弃，派生断言永远是"时点未知"，三轴过滤永远排除。

## 反例（最小）
1. 发布一次派生：`ch1` 的修订被推进（AI 块写进正文），`bio` 文档不存在；导出/成书会读到"小传草稿"。
   随后 outbox 再收到 `DocumentCommitted`（DerivationVersion 非空）⇒ 再安排派生 ⇒ 无限。
2. 模型已返回、`Advance` 尚未提交就崩溃：restart 只看到 arm ⇒ `outcome-unknown`，已完成的结果丢失。
3. 块 700 字、`MaxBlockCharacters = 300`：来源 `QuoteHash = hash(前 300 字)`，core 用整块文本比对
   ⇒ 发布 Conflict（或更糟：被当成来源失效而撤回）。
4. `publish` 的检查点 body 不是合法 patch：旧代码回退到 `human:owner` 缺省 scope。
5. 模型 JSON 里写了 `storyTime`/`reveal`/`knowledge`：旧解析器全丢 ⇒ 断言 StoryTime=null，
   带时点/视角/读者边界的查询一律把它排除。

## Lean 模型 / 回归定理
`LongeFormal/Novel/Context.lean`
- `stored_result_is_published_without_call`：结果已落盘 ⇒ 即使模型不可用也发布，不重调；
- `missing_result_after_arm_is_unknown`：已武装但没结果 ⇒ 结果未知（禁止重调）；
- `unavailable_without_arm_fails_closed` / `only_armed_unset_calls_model`：唯一允许调用的路径；
- `corrupt_publish_input_fails_closed` / `corrupt_publish_candidate_fails_closed` /
  `valid_publish_input_publishes`：publish 失败关闭，不用缺省 scope 兜底；
- `derived_product_does_not_reschedule` / `derived_document_does_not_reschedule` /
  `manuscript_commit_schedules`：只有普通正文提交才安排派生（不自激）；
- `missing_block_is_not_coverage` / `pending_block_is_not_coverage`（截断/未送块必须留 pending）。
`LongeFormal/Novel/Authority.lean`：`slice_safe_bounds`（截断区间必须精确）。

## Fix
- **派生目标独立**：写到 `bio-<正文文档>`（`NovelDocumentKind.Character`），正文修订与块一字不改；
  目标修订在 extract 时固定（不存在 ⇒ 发布前由 core 建到 r1），重放同检查点保持同一载荷哈希。
- **不自激**：`OnDocumentCommitted` 忽略 `Document.DerivationVersion != null` 的产物事件与 `bio-*` 文档。
- **结果独立 memo**：结果按 arm nonce 写到 `result:<nonce>`（每代只写一次），先写 memo 再推进检查点；
  重启时**从记录里的 memo 直接恢复**（不受当前可用性影响），只有真的没有结果才判"结果未知"。
- **arm 不再自锁**：探测用记录里已有的 memo（`task.Memos`），仅在别人的 nonce 上做一次探测写占位。
- **截断用精确区间**：`NovelExtractionBlock` 追加可选 `Span` / `Truncated`（合同可选字段）；
  截断块用 `span + 前缀哈希` 做来源，且进 `PendingBlockIds`；超 `MaxInputBlocks` 的块同样 pending。
- **失败关闭**：publish 的检查点/输入不可解析 ⇒ Faulted，不回落缺省 scope。
- **三轴真抽取**：模型 schema 增加 `storyTime` / `reveal` / `knowledge`，逐字段严格校验
  （未知枚举、区间缺端点、结构里不存在的节点、非法角色 id 一律拒绝整次提取，不降级成"未知"）。

## 回归测试
- `Definition_WritesDerivedCharacterDocumentAndLeavesManuscriptUntouched`：写 `bio-ch1`（Character），
  正文修订与块不变。
- `Notification_IgnoresDerivedDocumentEvents`：派生事件与 `bio-*` 事件都不安排派生。
- `Definition_TruncatesLongBlockWithExactSpanAndLeavesPending`：来源 `span=[0,300)` + 前缀哈希，
  水位 `PendingBlockIds` 含该块。
- `Definition_ResumesFromResultMemoAfterCheckpointCrash`：重启只从 result memo 恢复，提取器调用次数不增。
- `Definition_RestartAfterArm_DoesNotRecallTheModel`：arm 无 result ⇒ 结果未知，0 次调用。
- `Definition_PublishReplayIsIdempotent`：同检查点重放不推进修订。
- `Definition_CorruptPublishInputFailsClosed`：坏输入 Faulted，且没有 `bio-*`、没有断言。
- `Configured_ParsesAllThreeAxesStrictly` / `Configured_RejectsUnknownNodesAndMalformedStoryTime` /
  `Configured_UsesSpanAndPendingForTruncatedBlocks`：三轴抽取与严格校验、截断区间。

## 追加修复（transport 结局）：可能已计费的失败被报成“未配置/确定失败”

**Severity** High（超时/传输中断/流提前关闭/5xx 的调用**可能已经计费**，却被标成
`novel/unavailable` 或确定失败；UI/重排据此会误判“什么都没发生”，与“结果未知需人工裁决”混淆）。

**C# location**
- `extensions/longe-plugin-novel-context/LlmBiographyExtractor.cs`：`ExtractAsync` 的 catch 分支与新增
  `ClassifyCallFailure` / `IsOutcomeUnknown`。
- `extensions/longe-plugin-novel-context/NovelProjectionDefinition.cs`：`FailureOutcome`、
  `ProjectionResultEnvelope` 保留原结局、`FromEnvelope` 恢复时不得降级。
- `extensions/longe-plugin-novel-context/BiographyProjectionService.cs`：`Classify` 映射
  `NovelProjectionState.OutcomeUnknown`（新增枚举成员）与明确文案。
- `src/Longe.Novel.Core/NovelFailure.cs`：新增稳定码 `novel/outcome-unknown`。
- `src/Longe.Novel.Context/NovelProjection.cs`：`NovelProjectionState.OutcomeUnknown`（追加在末尾，
  既有成员序号不变）。

**反例**
`LlmException(Transport)`（或 Timeout / StreamClosed / Server / MalformedResponse / EmptyResponse /
未分类 UNKNOWN / `HttpRequestException`）被统一映射成 `novel/unavailable`，durable outcome 记 `failed`，
状态显示“不可用（未配置）” —— 但请求可能已被 provider 接收并计费。

**Lean / 回归定理**（`LongeFormal/Novel/Context.lean`）
- `classifyFailure` + `transport_is_outcome_unknown`、`definite_rejection_is_not_unknown`、
  `auth_is_pre_request_unavailable`：只有明确 4xx 拒绝与请求前不可用（鉴权/配额/限流）算“非未知”；
- `unknown_is_not_unavailable` / `unknown_is_not_definite_rejection`：三者结局互不相同；
- `recovery_preserves_unknown_label` / `definite_failure_label`：恢复路径保持原结局；
- `outcome_unknown_never_auto_retries` / `definite_rejection_never_auto_retries`：不新增自动重试。

**Fix**
- 分类：`InvalidRequest/Unsupported/ContextWindowExceeded/ImageOffloadRequired/RequestExtension`
  → `novel/invalid-request`；`Auth/Quota/RateLimit` → `novel/unavailable`；
  **其余一律 `novel/outcome-unknown`**（含未分类、超时、传输、流关闭、5xx、畸形/空响应、`HttpRequestException`）。
- 结局传递：`ProjectionResultEnvelope` 保存原始 failure code，`FromEnvelope` 用 `FailureOutcome`
  还原 `outcome-unknown`；恢复不会把 unknown 降级成 `failed`。
- 状态面：`NovelProjectionState.OutcomeUnknown`（文案固定“调用结果未知（可能已计费），禁止自动重调：…”），
  与 `Unavailable`（未配置/不可用）和 `Failed`（确定失败）分开；不新增任何自动重试。

**回归测试**
- `LlmBiographyExtractorTests.CallFailuresThatMayHaveBeenBilled_AreOutcomeUnknown`（7 种码）、
  `TransportExceptionWithoutLlmCode_IsAlsoOutcomeUnknown`、
  `DefiniteRejectionsAreNotUnknown`（6 种确定拒绝/请求前不可用）。
- `NovelProjectionTests.Definition_TransportFailureIsOutcomeUnknownAndNeverRecalls`：
  首跑 `outcome-unknown` + Faulted → 重启恢复仍是 `outcome-unknown` 且提取器只调用 1 次 →
  状态显示 `OutcomeUnknown` 且文案含“结果未知”，没有发布任何断言。

## 追加修复（RequestExtension 2xx acceptance）：不能当“确定拒绝/可重调”

**Severity** High（`LlmErrorCodes.RequestExtension` 的合同覆盖“请求扩展准备 / 字段合并 / **2xx acceptance 失败**”：
最后一种说明请求**已经送达**、可能已计费；若归为 `novel/invalid-request`，调用方/UI 会以为“什么都没发生，
改改参数即可重试”，从而重复计费）。

**C# location**：`extensions/longe-plugin-novel-context/LlmBiographyExtractor.cs` 的 `ClassifyCallFailure`
（`RequestExtension` 从 definite 列表移出 → 归入保守 `novel/outcome-unknown`；没有“请求未发出”的证据就不判确定失败）。

**Lean**（`LongeFormal/Novel/Context.lean`）：`request_extension_is_outcome_unknown`——该码与
超时/传输/流关闭/5xx 同类，落到 `CallFailure.outcomeUnknown`；`unknown_is_not_definite_rejection` 继续保证它
不等于确定拒绝。

**回归**：`CallFailuresThatMayHaveBeenBilled_AreOutcomeUnknown` 增加 `RequestExtension`；
`Definition_RequestExtensionAcceptanceFailureIsUnknownAndNeverRecalled`（真实 `LlmBiographyExtractor` +
`LlmException(RequestExtension)` → durable 结局 `outcome-unknown`，重启只从 result memo 恢复，
provider 只被调用 1 次、不发布任何断言）。
