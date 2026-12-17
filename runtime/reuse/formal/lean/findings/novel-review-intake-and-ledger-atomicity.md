状态：fixed（回归测试 `Longe.Novel.Review.Tests.NovelReviewAggregationTests.*`；Core 37/37、Context 58/58、Review 22/22 全绿）

# novel-review-intake-and-ledger-atomicity —— 自动聚合缺失、半账、假 PatchReady、无 inflight claim

## Severity
High（作者改稿不产生账；崩溃留半账；计划假装可应用；并发/崩溃重复付费调用模型）

## C# location
- `src/Longe.Novel.Review.Local/NovelContinuityService.cs`
  - `AnalyzeImpactAsync`：修复前模型前无 inflight claim，ChangeSet 与 ImpactItem **逐条**写；
    提示只有 documentIds/修订。
  - `PlanRepairAsync`：修复前把 NeedsEdit 直接改 `PatchReady` 并生成 `repair-…` 假 proposalId。
  - `GetOutstandingAsync`：修复前只看 `Status != Closed`，已关闭但证据失效的改动集被隐藏。
  - `ReadJson`：损坏记录会被当成 `null` 继续（静默当空）。
- `src/Longe.Novel.Review.Local/NovelContinuityAggregator.cs`（新增）：修复前没有任何
  `INovelMaintenanceService` 订阅，作者正式改稿/设定不会产生任何 ChangeSet。
- `src/Longe.Novel.Review.Local/NovelReviewService.cs`：inflight 记录写入**不检查结果**、无 nonce，
  两个并发调用都可能通过检查并各自调用模型；未知枚举 kind/severity 被静默默认。
- `src/Longe.Novel.Review.Local/NovelRevisionProposalService.cs`：Draft 回执只比 RequestId（不比载荷），
  Apply 回执不绑 proposalId/授权标记。

## 反例（最小）
1. 作者改一章 → `GetOutstandingAsync` 永远为空（没人订阅 outbox）。
2. `AggregateDeterministic` 前身逐条写：进程在 ChangeSet 与第一个 item 之间崩溃 ⇒ 永久半账
   （ChangeSet 无 items，永远不关闭）。
3. `PlanRepair` 返回 `PatchReady` + `repair-cs-x-ch1`，但没有任何 proposal 记录 ⇒ 调用方按 id 应用必然 404。
4. 两次并发 `AnalyzeImpactAsync("same-request")` 都读到“无 inflight” ⇒ 两次模型调用（重复计费）。
5. 同 requestId 换草稿调用 `DraftAsync` ⇒ 旧的 replay 分支只看 RequestId，会把**别人的提案**返回给调用方。
6. 同 requestId 换 proposalId 调用 `ApplyAsync` ⇒ 重放旧回执（把 A 的应用结果当成 B 的）。
7. Waived 后改动集关闭；作者又改了这一章 ⇒ 豁免指纹失效，但简报里看不到它。

## Lean 模型 / 回归定理
`LongeFormal/Novel/ReviewIntake.lean`
- `at_most_once` / `unknown_never_calls` / `done_replays_instead_of_calling` / `unarmed_calls_once`：
  只有未武装的世代能调用模型，inflight/unknown 一律不调；
- `payload_mismatch_always_conflicts`：同 requestId 换载荷在任何状态下都拒绝；
- `committed_aggregate_is_atomic` / `partial_write_is_not_atomic`：ChangeSet+items+水位同事务；
- `plan_without_proposal_stays_needs_edit` / `plan_never_invents_proposal_id`：计划不造假；
- `closed_with_stale_evidence_is_outstanding` / `closed_and_fresh_is_hidden`：失效证据不被隐藏；
- `modification_by_any_actor_opens_ledger` / `agent_modification_of_existing_document_opens_ledger` /
  `agent_new_document_does_not_open_ledger` / `author_new_document_opens_ledger` /
  `derived_publication_never_opens_ledger` / `should_track_iff`：自动聚合的开账规则——修改已有文档
  无论谁改都开账、新建文档只有作者提交才开账、派生发布一律不开账（`shouldTrack` 三个布尔参数与
  `ShouldTrack` 的三个条件一一对应；2026-10-26 起与实现一致，见文末「追加缺陷（2026-10-26 模型失真：
  开账规则）」）；`legacy_author_only_rule_misses_agent_modification` 保留旧模型规则作反例。
`LongeFormal/Novel/ContinuityLedger.lean` / `RevisionSafety.lean` 的既有清账/关卡定理不变
（`patch_apply_not_synchronized`、`major_finding_forces_major` 等仍成立）。

## Fix
1. **自动聚合**（新 `NovelContinuityAggregator`）：订阅 `INovelMaintenanceService`，回调只入队（不阻塞保存），
   按**一次 core 事务**聚合成 ChangeSet，消费水位写到 core 附属记录（重启补课），并发用
   `(scope, book, branch)` 进程内闸门串行；首版只跟踪作者提交（`human:`）且非派生发布（该规则已被
   「追加修复（作者批准范围 / 旧章 / 修改类改动的开账规则）」收敛为：修改已有文档任何 actor 都开账、
   新建只有作者开账、派生发布不开账，现行规则见文末「追加缺陷（2026-10-26 模型失真：开账规则）」）。
2. **原子账**：`AggregateDeterministicAsync` / `AnalyzeImpactAsync` 用**一次** `AppendRecordsAsync`
   写 ChangeSet + 全部 items（+ 水位）。
3. **inflight claim**：`continuity.analysis-claim` / `review.claim`（nonce + 载荷指纹 + 状态），
   写不下 claim 就不调用；模型抛错 → claim 落 `unknown` 且后续 `novel/outcome-unknown` 不重调；
   `done` → 回放原结果；同 ID 异载荷 → `novel/request-conflict`。
4. **真实正文提示**：影响分析/审校都把固定修订的实际块文本送模型，引用不存在的块一律丢弃
   （语义候选必须带真实 SourceRef）。
5. **计划不造假**：`PlanRepairAsync` 只有真实登记过的 proposal 才推 `PatchReady`，否则留在 NeedsEdit 并清空 proposalId。
6. **回执绑载荷**：Draft 记录 `Fingerprint`（草稿指纹）；Apply 记录 `ProposalId` + `MajorDirectionAuthorized`；
   重放时三者任一不符即 `novel/request-conflict`。
7. **失败关闭**：记录体损坏 → `novel/corrupt`；未知 kind/severity → 拒绝该发现（不再默认降级成
   `needs-confirmation` / `info`，避免 Major 关卡被静默降级）。
8. **简报不隐藏失效**：`GetOutstandingAsync` 对 Closed 改动集重算账项，失效则按 Open 呈现。

## 追加修复（作者批准范围 / 旧章 / 修改类改动的开账规则）

**Severity** High（模型可自带 `ApprovedWriteScope` + 空 `FindingIds` 后应用旧章：修稿授权形同虚设）

**C# location**
- `src/Longe.Novel.Review/ContinuityContracts.cs`：新增 `NovelRepairScopeApproval`（冻结 DTO）与
  `NovelRepairAuthorization`；`ChangeSet.AuthorizedRepairScope` / `ImpactAnalysisRequest.AuthorizedRepairScope`
  从 `string?` 改为结构化授权；`IContinuityService.ApproveRepairScopeAsync`。
- `src/Longe.Novel.Review.Local/NovelContinuityService.cs`：`ApproveRepairScopeAsync`（Human-only +
  改动集 CAS + 同范围幂等 + 换载荷冲突 + 文档必须存在）。
- `src/Longe.Novel.Review/ReviewContracts.cs`：`ProposalDraft` 删除自报 `ApprovedWriteScope`，
  改为 `ChangeSetId` + `DocumentIds`；`RevisionPatchProposal` 增加 `ChangeSetId`，写范围由授权推导。
- `src/Longe.Novel.Review.Local/NovelRevisionProposalService.cs`：`ResolveAuthorizationAsync`
  （Agent/Task 必须有 `human:` 签发的持久授权；作者本人可按自己声明的范围）、逐文档/逐块推导校验、
  旧章需要 `AllowsPriorChapters`。
- `src/Longe.Novel.Review.Local/NovelContinuityAggregator.cs`：`ShouldTrack` 改为
  “修改既有文档（任何 actor）都开账 / 新建只有作者开账 / 派生发布排除”，结构变更事务也聚合。

**反例**
1. 模型草案自带 `ApprovedWriteScope` 覆盖旧章、`FindingIds = []` → 修复前 `DraftAsync` 只按自报范围校验，
   随后 `ApplyAsync` 直接改旧章。
2. Agent 修改既有正文（既有设定）→ 修复前 `ShouldTrack` 只看 `human:`，改动不产生账/不失效。
3. Agent 起草新章 → 若一律开账，会把正式审定永久拖成欠账（必须区分“新建无历史依赖”）。

**Lean / 回归定理**（`LongeFormal/Novel/ReviewIntake.lean`）
- `modification_by_any_actor_opens_ledger` / `agent_modification_of_existing_document_opens_ledger`：
  修改已有文档（作者 / Agent / 后台任务）一律开账；
- `agent_new_document_does_not_open_ledger` / `author_new_document_opens_ledger`：新建文档只有作者提交才开账；
- `derived_publication_never_opens_ledger`：派生发布（`DerivationVersion` 非空）一律不开账；
  `should_track_iff` 给出完整刻画（开账 ⇔ 非派生，且修改已有文档或作者提交）；
- `payload_mismatch_always_conflicts`：同 requestId 换载荷（含换批准范围）一律拒绝。

**回归测试**
- `RepairApproval_IsHumanOnly_AndScopeIsVerifiedAgainstPersistedApproval`：Agent 批准 → Forbidden；
  作者批准 + CAS；同 requestId 同范围幂等、换范围 RequestConflict。
- `Proposal_AgentCannotSelfAuthorizeScopeOrTouchUNApprovedDocuments`：无批准 / 多报文档 / 越权块 → ScopeDenied；
  批准范围内可登记，且推导出的 `ApprovedWriteScope` 只含批准文档。
- `Proposal_PriorChapterRepairRequiresExplicitAuthorAllowance`：旧章（ExpectedRevision < 当前）需
  `AllowsPriorChapters`，否则 ScopeDenied；作者补发后可登记。
- `AutoAggregation_TracksModificationsByAnyActorButNotNewGeneratedDocsOrDerivations`。

## 追加修复（聚合器收敛：分页/事务边界/唤醒竞态/卸载准入）

**Severity** High（大 outbox 下丢事务；自己写水位自激；入队与卸载竞态漏任务）

**C# location**：`src/Longe.Novel.Review.Local/NovelContinuityAggregator.cs`（重写）

**缺口与反例**
1. 原先用 assembly 级 `static ConcurrentDictionary` 做分支闸门 —— 违反 AGENTS「跨插件权威状态不放 assembly static」。
   改为实例内单消费者串行；跨实例竞争交给 core 的 createOnly/CAS 与 `AlreadyExists` 收敛。
2. 原先只读一页（`Max: 512`）就处理，尾部事件永远等下一次事件/重启 —— 现在**循环读到短页**。
3. 事务可能在页边界被切：现在先累积所有页再按事务分组（journal 里一个事务是一整行，累积后分组不会被切开），
   每个事务只建一份账。
4. 原先 `Schedule` 在“读完 → finally 删 key”窗口会吞掉新事件（依赖“下一轮会读最新”的假设）。
   现在回调只 `MarkDirty` + 唤醒，消费者取出并清空脏集后处理，处理期间的新事件会重新标脏并在下一轮必跑。
5. 原先 `_closing` 检查、`Task.Run`、`Track`、`Dispose` 快照不在同一把锁，可能漏掉刚建的任务或先 dispose CTS；
   现在准入、入队、出队、关闭都在 `_admission` 锁下，Dispose 先关准入再取消并 await 确切消费者任务；
   删除了没有作用的 `_active`/`_drained` 计数。
6. 自己写水位会产生新的 `RecordAppended`：纯记录事务（含本服务自己的水位/账项）**不建账也不写水位**，
   因此不会形成“写水位 → 新事件 → 再写水位”的自激环；代价是这些自身记录会在下次真实提交时被一并跨过。

**回归测试**
- `Aggregation_ReadsPastTheOutboxPageAndKeepsATransactionWhole`：520 条事件之后的一笔正文改动被跨页聚合，
  且重复排空不会重复建账。
- `Consumer_PicksUpCommitsThatArriveAfterADrain`：一次排空结束后新到的提交会被重新唤醒处理（不丢）。
- `Dispose_RacesWithEnqueuedEventsWithoutLosingOrThrowing`：写稿与卸载并发不抛异常；卸载后不再建账。
- `MissedTransactions_AreCaughtUpFromPersistedWatermark`：重启补扫不丢事务。

## 追加修复（Apply 授权撤销窗口 / 冻结意图 / 批准幂等）

**Severity** High（Draft 后作者收窄/撤销授权，旧 Agent proposal 仍能写；Apply 重试因重新读取而换载荷导致无法恢复原回执）

**C# location**
- `src/Longe.Novel.Review.Local/NovelRevisionProposalService.cs`：`ApplyAsync` 改为
  “冻结意图（完整提交载荷 + 授权记录修订 fence）→ 同事务提交 → 落回执”。
- `src/Longe.Novel.Review.Local/NovelContinuityService.cs`：`ApproveRepairScopeAsync` 改为
  requestId + 规范载荷指纹的**批准意向/回执**（与改动集更新同一事务）。

**反例**
1. 批准范围 broad → 起草 → 作者收窄（甚至撤销/关闭改动集）→ 旧提案 `ApplyAsync` 直接按
   `proposal.ApprovedWriteScope` 提交，授权窗口被绕过。
2. `ExpectedRevision` 可空（null = 不检查）：作者的一次误操作就能无 CAS 覆盖已有授权。
3. 批准幂等按“当前 scope 是否相同”判断：**不同 requestId 的 stale 批准**会悄悄成功；
   同 requestId 换 scope 在某些时序下也可能成功。
4. Apply 每次提交前重新读改动集并写入 `LastAppliedAt = UtcNow`：提交成功但回执没落盘时，
   重试会生成**不同的 core 载荷** → `novel/request-conflict`，原 receipt 无法恢复。

**Fix**
- `ApplyAsync`：Draft 的写范围不再直接使用；Apply 时**重新读取当前可信授权**（null ⇒ Agent 拒绝，
  Human 按自己范围），并把“授权记录修订”作为 fence 写进**同一个 core 事务**
  （改动集记录 CAS + 文档修订一起提交）：作者在中途收窄/撤销 ⇒ 整个事务回滚。
- 冻结意图 `review.proposal-apply-intent`：提交键、ReadSet/WriteScope/Changes/BaseSnapshot、
  改动集 fence body（含固定的 `LastAppliedProposalId`/`LastAppliedAt`）全部冻结；
  重放只按冻结值重放 core 同键，取回原 receipt，绝不重读生成新载荷。
- `ApproveRepairScopeAsync`：`ExpectedRevision` 改为**必填**（0/缺省 ⇒ `novel/invalid-request`）；
  requestId 幂等按 `(changeSetId, documents, blocks, allowsPriorChapters, expectedRevision, reason, actor)`
  的规范指纹判定，回执意图与授权写入同一事务；不同 requestId 的 stale 批准 ⇒ `novel/stale-revision`。
- `ApplyAsync` 回执绑定的布尔授权标记改成**双向不等即冲突**（true→false 与 false→true 都拒绝）。
- `RequireFindingAsync` 改为翻完报告的所有页（原先只看 100 条）。
- `ReviewReport.IsCurrentFor` 增加 BookId/BranchId 精确校验；基线只进 `Baselines`（不进 head 级 ReadSet），
  因此“基线钉 r1、文档 head r2”仍为 current，只有指针变化才失效。

**回归测试**
- `Proposal_NarrowedAfterDraft_IsDeniedAtApply`（收窄后旧提案 `ScopeDenied` 且不改稿）、
  `Proposal_ReplayAfterApprovalNarrowingStillReturnsOriginalReceipt`（已提交后收窄，重放只返原回执）、
  `Proposal_IntentFreezesTheWholeCommitPayloadForReplay`（意图冻结提交键/fence body，重放不新写修订）、
  `ApplyReplay_DirectionFlagMismatchInEitherDirectionConflicts`（布尔双向）、
  `RepairApproval_IsHumanOnly_AndPaylodIdempotent`（CAS 必填、同载荷幂等、换载荷/过期修订拒绝）、
  `RepairApproval_WithoutExpectedRevisionIsRejected`、
  `Proposal_PreexistingR1ManuscriptNeedsPriorDraftAllowance`（r1 也是旧稿，不看修订号）、
  `Report_IsCurrentAcrossABaselinePinnedBehindHead_AndFalseAfterRepoint`（含跨书/跨分支 false）。

## 追加修复（真实 core 故障注入：意图恢复 / 并发同请求）

**Severity** High（提交成功但回执未落盘的重试窗口；并发同 requestId 的批准/intent 因时间戳不同而载荷不同）

**Fix**
- `ApplyAsync`：当“冻结意图”的写入因并发而失败（载荷只因 `lastAppliedAt` 不同）时，**读回赢家的冻结意图**
  并用它继续提交；意图既写失败又读不到时抛 `novel/outcome-unknown`（core 提交键仍幂等，可安全重试）。
- `ApproveRepairScopeAsync`：任何写入失败（`AlreadyExists` / `Conflict` 等）都先读持久回执意图，
  按**规范载荷指纹**认赢家；不存在赢家才把原异常抛出去。
- `StoreOutcomeAsync`：回执写失败时先读持久回执并返回它（并发同 requestId 的胜者）；两边都不可得则
  `novel/outcome-unknown` 且保留重试语义。
- `ReviewAsync`：报告写失败（并发同 requestId）时读回赢家报告（同指纹），不产生第二份。

**回归测试（真实 core + 故障注入）**
- `Proposal_IntentRecoveryAfterOutcomeWriteFailureReturnsTheOriginalReceipt`：
  `BarrierStore` 让**文档提交真实成功**、紧接着的回执 `AppendRecordsAsync` 在落盘前失败一次；
  断言文档已推进一个修订且回执记录缺失 → 期间作者收窄授权 → 新 service 实例重放同 request：
  返回**原 core receipt**（`Replayed = true`）、文档修订与内容不变、回执随后落盘、再次重放仍返回同一回执。
- `ApplyBarrier_NarrowingCommitsFirst_TheApplyTransactionMustNotWrite`：
  `BarrierStore` 在带改动集 fence 的提交**之前**执行一次真实的“收窄授权”提交（推进改动集记录修订）⇒
  Apply 事务整体回滚，返回 `Conflict`，文档一个字都没改。
- `ConcurrentSameRequestApproval_ConvergesOnOnePersistedWinner` / `ConcurrentSameRequestApplyIntent_FreezesASingleCorePayload`：
  并发同 requestId 收敛到同一个持久赢家（同 `ApprovedAt` / 同 core `TransactionId`，文档只推进一个修订）。

## 追加修复（Apply 请求身份 claim：gate 与提交的异载荷竞争）

**Severity** High（同 requestId 下“false 走 GateRequired”与“true 直接提交”并发时，可能一个写稿、另一个无条件返回对方回执；竞态赢家分支也未校验回执身份）

**C# location**：`src/Longe.Novel.Review.Local/NovelRevisionProposalService.cs`
- 新增记录 `review.proposal-apply-claim`（id `apply-claim:{requestId}`），在 **gate / 意图 / 提交之前**写入，
  内容是唯一输入身份 `(requestId, proposalId, majorDirectionAuthorized, actorId)` 的规范指纹；
  指纹不符（同 requestId 换提案 / 换方向授权标记 / 换操作者）一律 `novel/request-conflict`。
- `StoreOutcomeAsync` 的“并发赢家”分支现在校验 `RequestId` / `ProposalId` / `MajorDirectionAuthorized`，
  不一致即 `novel/request-conflict`，绝不把别人的回执当成本次结果。
- 顶层重放同样校验上述三项（原有逻辑保留）。

**反例**
1. 同一 requestId，调用 A（flag=false，提案含 Major Finding）落到 `GateRequired` 并写回执；
   并发调用 B（flag=true）建意图并真实提交。之后 A 的重放/竞态分支直接返回 B 的 `Committed` 回执 ——
   输入身份未统一，调用方拿到与自己请求不符的结果。
2. 同 requestId 换提案：赢家分支只读 `RequestId` 就返回别人的 receipt。

**Lean / 回归定理**（`LongeFormal/Novel/ReviewIntake.lean`）
- `gate_and_commit_identities_differ`：`false` 与 `true` 是两份身份；
- `proposal_change_is_a_different_identity`：同请求换提案是另一份身份；
- `foreign_receipt_is_rejected` / `flag_mismatch_receipt_is_rejected` / `matching_receipt_is_accepted`：
  读回赢家回执必须三项身份全等。

**回归测试（真实 core 并发）**
- `ApplySameRequest_DifferentDirectionFlag_OnlyOneIdentityWins`：同 requestId 下
  “false→GateRequired”与“true→提交”并发；恰有一份身份被承认，另一条 `request-conflict`；
  若关卡身份赢则文档**一次都没写**，若提交身份赢则只写一次。
- `ApplySameRequest_DifferentProposal_IsRejectedAsConflict`：同 requestId 换提案 `request-conflict`，
  文档保持第一个提案的内容与修订。

## 追加修复（账的身份按事务归一 / 请求幂等校验 / 重扫描不越权）

**Severity** High（同一笔编辑事务出现两份账；同 requestId 换载荷伪幂等；重扫描覆盖作者批准/降级作者决策）

**C# location**
- `src/Longe.Novel.Review.Local/NovelContinuityService.cs`
  - 新增 `ChangeSetIdForTransaction(bookId, branchId, transactionId)`：`AnalyzeImpactAsync` 与
    `AggregateDeterministicAsync` **共用**这个身份（此前分别用 `Hash(requestId)` 与 `Hash("auto:" + tx)`）。
  - `AnalyzeImpactAsync` 重排：**请求身份 claim（payload 指纹）先于任何返回**核对（含模型不可用时），
    账已存在但 `Analyzed=false` 时走"升级"分支，`Analyzed=true` 时幂等返回。
  - `ChangeSetBody` 增加内部标记 `Analyzed`（自动账 false / 显式分析 true），用于区分"未做语义扫描"。
  - 升级重扫描时：ChangeSet 用 `ExpectedRevision` CAS 更新，并**保留**既有
    `AuthorizedRepairScope` / `LastAppliedProposalId` / `LastAppliedAt` / `Status`；请求体不再能携带授权。
  - 升级只动 `Unscanned` 账项（逐条 `ExpectedRevision` CAS）；`Waived/Deferred/Synchronized/NeedsEdit/PatchReady`
    一律保持原样，作者决策不被盲退。
  - 新增 `ValidateSameTransactionSources`：复用同事务账时，请求的 `(documentId, blockId, revision)` 向量
    必须与账本记录完全一致；新增 `ValidateChangesAgainstStoreAsync`：每个 change 的修订必须真实存在、
    `contentHash` 必须等于该修订的不可变内容哈希（伪造哈希/修订被拒）。
- `src/Longe.Novel.Review/ContinuityContracts.cs`：**删除** `ImpactAnalysisRequest.AuthorizedRepairScope`
  —— 影响分析请求不得携带（也不得改写）修稿授权；授权只能由人类经 `ApproveRepairScopeAsync` 签发。
  （否则 Agent 只要在 impact 请求里填 `ApprovedBy = "human:…"` 就能伪造作者批准。）
- `tests/Longe.WebHost.Browser.Tests/novel-repair-approval-flow.test.mjs`：`transactionId` 改用
  `commit.receipt.transactionId`（真实 core 事务 id），不再用假值 `tx-repair`。

**反例**
1. 自动聚合（`auto:<tx>`）与显式 `/impact`（`requestId`）为同一事务各建一份账 ⇒ 面板/导出把同一笔改动算两次。
2. 账已存在就 `return`：同 requestId 换 payload（或模型不可用时的重复调用）被当成幂等成功返回旧账。
3. 重扫描把请求体里的 `AuthorizedRepairScope` 写回账本 ⇒ Agent 可伪造 `ApprovedBy = human:` 的作者批准。
4. 重扫描用请求里的假 `contentHash`/修订复用别人的账。

**Lean / 回归定理**（`LongeFormal/Novel/ContinuityLedger.lean`）
- `request_keyed_ledger_duplicates`（修复前按 requestId ⇒ 同事务两份账）、
  `transaction_keyed_ledger_is_unique`（按事务 ⇒ 唯一）、
  `explicit_analysis_keeps_ledger_identity`（升级不改身份）、
  `rescan_only_upgrades_unscanned` / `rescan_upgrades_unscanned`（只升级未扫描项）、
  `claim_rejects_changed_payload` / `claim_accepts_same_payload`（同 requestId 换载荷冲突）。

**回归测试**
- `Impact_ExplicitAnalysisUpgradesTheAutomaticLedgerInsteadOfDuplicating`（真实 core outbox 的 transactionId；
  显式分析复用自动账、只升级 Unscanned 项、同事务仍只有一份账、模型只调一次）。
- `Impact_SameRequestIdDifferentPayloadConflictsEvenWhenTheLedgerExists`（模型不可用场景也冲突）。
- `Impact_DifferentRequestIdSameTransactionReusesTheAnalyzedLedger`（已分析账幂等复用，不再调模型）。
- `AutoAggregation_DoesNotDuplicateAnAlreadyAnalyzedTransaction`（先显式后自动聚合：不新增账且推进水位）。

## 追加修复（分析不得注入/覆盖修稿授权；真事务校验；Done 与结果同事务；显式重扫）

**Severity** High（Agent 可通过 impact 请求伪造作者批准；任意 tx 字符串造第二份账；账成功但 Done 写失败导致同 request 永久 Busy；模型从不可用变可用后永远无法补扫）

**C# location**：`src/Longe.Novel.Review/ContinuityContracts.cs`（删除 `ImpactAnalysisRequest.AuthorizedRepairScope`）、
`src/Longe.Novel.Review.Local/NovelContinuityService.cs`（`AnalyzeImpactAsync` 重排 + 新校验 + 原子批）。

**反例**
1. Agent 在 impact 请求里带 `authorizedRepairScope{ approvedBy: "human:owner" }` ⇒ 修复前会写进账本，
   `DraftAsync/ApplyAsync` 随后据此放行修稿（等于伪造作者批准）。
2. 任意新 `transactionId` 字符串 + 同一份 changes ⇒ 修复前能再造一份账（自动/显式双账的另一半根因）。
3. 结果记录与 claim `Done` 分两次事务：账已提交但 Done 写失败 ⇒ 同 requestId 永远 `novel/busy`。
4. `Analyzed=true` 永久早返：模型最初不可用留下的 `Uncovered` 永远无法补扫。

**修复**
- 删除 `ImpactAnalysisRequest.AuthorizedRepairScope`；分析只**保留**账本里已有的授权（`ApproveRepairScopeAsync`
  是人类唯一入口），没有既有授权时绝不生成。
- 校验前置到**所有早返之前**：`ValidateChangesAgainstStoreAsync`（修订必须真实存在、`contentHash` 必须等于不可变哈希）、
  `LoadTransactionChangesAsync`（事务必须真实出现在该分支 core outbox）+ `ValidateTransactionMatch`
  （`document/revision/previousRevision/contentHash/changedBlockIds` 与 outbox 完全一致）、
  `ValidateSameTransactionSources`（与既有账的来源向量一致）。
- claim `Done` 与 ChangeSet/ImpactItem **同一个 core 事务**提交（`ExpectedRevision: 1` CAS），
  不再有“账成功、Done 缺失”的窗口。
- 重扫描：账已 `Analyzed` 时，只有“新 requestId + 模型当前可用 + 仍存在 Unscanned/Uncovered 且原因是扫描缺口”
  才再扫一轮；`Waived/Deferred/Synchronized/NeedsEdit/PatchReady` 一律不动；无缺口时直接复用不调模型。

**Lean / 回归定理**（`ContinuityLedger.lean`）
- `legacy_request_can_forge_authorization`（修复前反例）、`analysis_never_creates_authorization`、
  `analysis_preserves_existing_authorization`；
- `request_keyed_ledger_duplicates` / `transaction_keyed_ledger_is_unique` / `explicit_analysis_keeps_ledger_identity` /
  `rescan_only_upgrades_unscanned` / `rescan_upgrades_unscanned` / `claim_rejects_changed_payload`。

**回归测试**
- `Impact_FabricatedTransactionOrMismatchedChangesAreRejected`（假 tx ⇒ `novel/not-found`；篡改 revision ⇒
  conflict/source-unresolved，且不留账）。
- `Impact_SuccessfulAnalysisReplaysWithoutCallingTheModelAgain`（Done 与结果同事务 ⇒ 重放不再调模型）。
- `Impact_AtomicBatchFailureLeavesNoHalfLedgerAndNewRequestCanRetry`（注入批次失败 ⇒ 无半账；同 request busy，
  新 request 可重试）。
- `Impact_ExplicitAnalysisUpgradesTheAutomaticLedgerInsteadOfDuplicating`（含显式重扫：缺口在则再扫、
  作者 waived 后不再扫）。
- `tests/Longe.Novel.Web.Tests/NovelRepairApprovalTests.Impact_http_body_cannot_inject_authorized_repair_scope`
  （HTTP 额外 `authorizedRepairScope` ⇒ 400 且 0 授权写入；需要 web 路由加两行拒绝，见交付说明）。

## 追加修复（claim Done 的 core 幂等键按请求绑定）

**Severity** Medium-High（同一份已分析账上，第二个合法的新 analysis 请求会被 `novel/request-conflict` 误拒）

**C# location**：`src/Longe.Novel.Review.Local/NovelContinuityService.cs` 的 `CreateClaimDoneAsync`
—— core `requestId` 从 `claim:{changeSetId}` 改为 `claim:{requestId}`（与 claim 准入路径一致）。
同一账本被不同 requestId 复用时，每个请求各自使用独立 core 键；账本本身仍按事务唯一。

**反例**：账已 `Analyzed` 且没有可重扫缺口（或剩余项已被作者 waived）⇒ 请求 B、C 各自调用
`AnalyzeImpactAsync` 都会走 `CreateClaimDoneAsync`；修复前两者共用 `claim:{changeSetId}`，
第二次因“同 core 键不同载荷”被 `novel/request-conflict` 拒（其实是合法新请求）。

**回归测试**：`Impact_RepeatedNewRequestsOnASettledLedgerAllSucceedWithoutModelCalls` ——
两个不同新 requestId 依次复用同一份已分析账都成功、模型不再调用；各自换载荷重放仍
`novel/request-conflict`；账项状态不被复用路径改写。

**Web 层验证**（integration 路由 + authority 的 Review 49/50 快照）：
`tests/Longe.Novel.Web.Tests` 现有 **62/62 通过**，其中 `NovelRepairApprovalTests` 3/3，
包含新增的 `Impact_http_body_cannot_inject_authorized_repair_scope`：
嵌套 `authorizedRepairScope` 在 `UnmappedMemberHandling.Disallow` 下于反序列化阶段被拒（400），
账本 0 写入 —— 不需要在路由新增任何请求字段或外层特判。

## 追加修复（outbox 分页把一条事务读成半截）

**Severity** High（合法的显式影响分析被误判成 `novel/request-conflict`；较早的事故被误判成 `novel/not-found`）

**C# location**：`src/Longe.Novel.Review.Local/NovelContinuityService.cs` 的 `LoadTransactionChangesAsync`
—— 旧实现每页 512 条，`if (matches.Count > 0 || events.Count < 512) break;`：
只要**本页**命中一条该事务的 `DocumentCommitted` 就停止，事务的其余文档落在后面的页里就读不到；
另外 `for (var page = 0; page < 100; page++)` 把 51200 条之后的事务当成不存在。

**反例（可重现）**
1. 跨页事务：一笔提交同时改 `chapter-0001`、`chapter-0002`，第一个 `DocumentCommitted` 恰好落在
   第 512 条（页末）⇒ 旧规则只读到 `chapter-0001`，`ValidateTransactionMatch` 认为请求携带的
   changes 与 outbox 不一致，合法分析被拒为 `novel/request-conflict`。
2. 深事务：同一事务位于第 101 页之后 ⇒ 旧规则读不到任何事件，报 `novel/not-found`
   （“事务不在 core outbox 里”）。

**修复**：按 outbox 单调游标 `while (true)` 读到短页/空页为止——不因本页命中而提前收工，也不设页数上限；
完整 changes 校验（`ValidateTransactionMatch`）保持不变。

**Lean / 回归定理**（`formal/lean/LongeFormal/Novel/ContinuityLedger.lean`）
- `scanFixed_reads_all_pages`：修好后的扫描结果 = 整个 outbox 的该事务文档集合（完整）；
- `legacy_scan_drops_later_pages` + `legacy_scan_reads_only_first_page`（反例：只读到 `[7]`，应为 `[7, 9]`）；
- `fixed_scan_keeps_later_pages` + `fixed_scan_reads_both_pages`；
- `capped_scan_reads_nothing_beyond_cap` + `fixed_scan_reads_beyond_any_cap`（页数上限缺陷）。

**回归测试**（`tests/Longe.Novel.Review.Tests/NovelReviewAggregationTests.cs`）
- `Impact_TransactionWhoseDocumentsSpanOutboxPagesStillValidatesCompletely`：用 `BarrierStore.OutboxVirtualPadding`
  让该事务第一个 `DocumentCommitted` 正好是第 512 条（第二页才有第二条），断言分析成功且
  `ChangedSources` 含两章。把旧规则放回去 ⇒ 该用例失败于 `ValidateTransactionMatch`（已实测）。
- `Impact_TransactionBehindManyOutboxPagesIsStillFoundInsteadOfReportedMissing`：填充 102 页，
  事务在页数上限之后；旧规则报 `not-found`（已实测失败），修复后正常建账。

## 追加缺陷（2026-10-26 模型失真：开账规则）

**Severity** Medium（模型与实现结论相反：形式化“证明”了 Agent 修改已有文档不开账，而实现开账；锚点
assumption 同向错误，会让后续改动被误判为“符合模型”）。无运行时缺陷，C# 行为本身正确。

**C# location**：`src/Longe.Novel.Review.Local/NovelContinuityAggregator.cs` 的 `ShouldTrack`：
`DerivationVersion is null && (PreviousRevision is not null || CommittedBy.StartsWith("human:", Ordinal))`。
关联 issue：#1050（步骤 1：订阅正式变更并让失效可追踪）；规格
`public/superpowers/specs/2026-10-25-novel-review-report-contract.md` §4「自动聚合范围」。

**反例（最小）**：Agent（`CommittedBy = session:…`）修改**已有**文档（`PreviousRevision` 非空，
`DerivationVersion` 为空）。
- 旧模型 `shouldTrack authorCommitted derived = authorCommitted && !derived`：代入
  `authorCommitted = false, derived = false` 得 `false`（不开账），并且
  `generated_commit_does_not_open_ledger : shouldTrack false false = false` 把它写成了定理；
- 实现：`DerivationVersion is null` 成立且 `PreviousRevision is not null` 成立 ⇒ `true`（开账）。
旧模型没有“是否已有文档”这一维度，根本无法表达该输入，因此无法发现与实现的分歧。

**成因**：实现按 #1050 步骤 1 收敛为“修改已有文档任何 actor 都开账 / 新建只有作者开账 / 派生发布排除”
（本文「追加修复（作者批准范围 / 旧章 / 修改类改动的开账规则）」节已记录该 C# 变更），但 Lean 模型
`shouldTrack`、锚点 assumption `continuity-tracks-author-commits-only` 以及本文 Lean 定理清单都没有同步：
清单仍把三个旧定理描述成覆盖“新建/派生/修改三类”，而模型里根本没有“修改”这一类。

**修复（模型失真，修模型而不是削弱定理；C# / 测试 / 运行时语义均未改）**
- `LongeFormal/Novel/ReviewIntake.lean`：`shouldTrack (authorCommitted preexisting derived : Bool)`
  `:= !derived && (preexisting || authorCommitted)`，三个参数与 C# 的三个条件一一对应；
- 删除旧定理 `generated_commit_does_not_open_ledger` / `derived_publication_does_not_open_ledger` /
  `author_edit_opens_ledger`，换为 `modification_by_any_actor_opens_ledger`（∀ 提交者）、
  `agent_modification_of_existing_document_opens_ledger`（回归）、`agent_new_document_does_not_open_ledger`、
  `author_new_document_opens_ledger`、`derived_publication_never_opens_ledger`（∀ 提交者、∀ 是否已有文档）、
  `should_track_iff`（完整刻画）；
- 旧规则保留为 `authorOnlyShouldTrack`，`legacy_author_only_rule_misses_agent_modification`（`decide`）
  给出最小反例：旧规则对 Agent 修改已有文档判 `false`，新规则判 `true`；
- 锚点 `formal/lean/anchors/Novel/ReviewIntake.yaml` 的 `ShouldTrack` 条目：`claims` 换为上述新定理；
  `assumptions` 换为 `committed-by-human-prefix-identifies-author` /
  `previous-revision-identifies-preexisting-document` / `derivation-version-identifies-derived-publication`，
  移除与实现相反的 `continuity-tracks-author-commits-only`；`reviewedAt` 更新。C# 未改，三元规范化哈希不变。

**抽象边界**：`CommittedBy` 只保留“是否 `human:` 前缀”的二值（`session:` / `task:` 对规则无差别）；
`PreviousRevision` / `DerivationVersion` 只保留“是否非空”。参数与 C# 条件的对应关系由锚点 assumptions
声明，不由 Lean 证明。

**C# 回归测试（权威，未改动）**：`tests/Longe.Novel.Review.Tests/NovelReviewAggregationTests.cs` 的
`AutoAggregation_TracksModificationsByAnyActorButNotNewGeneratedDocsOrDerivations`：
1) Agent 修改已有正文 ⇒ 开账（欠账数 2，建书 + Agent 修改）；2) Agent 新建文档 ⇒ 不开账（仍为 2）；
3) 派生发布（`PublishDerivedAsync`，`DerivationVersion` 非空）⇒ 不开账（仍为 2）。

**状态**：fixed（模型与实现、锚点、findings 已对齐；无 C# 语义变化）。
