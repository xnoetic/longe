状态：fixed（回归测试 `tests/Longe.Novel.Review.Tests/NovelSupersedeTests.cs`、`tests/Longe.Novel.Export.Tests/NovelExportTests.Audit_SupersededHistoryDoesNotBlockButConflictDoes`、`tests/Longe.WebHost.Browser.Tests/novel-supersede-flow.test.mjs`；Lead 审核返工后的新增用例在旧规则下 10 条失败，见下文「Lead 审核更正」）

# novel-changeset-supersede-conflict —— 取代无落点、同源冲突无写点；首版修复的取代/冲突结论依赖分析顺序

关联 issue：#1050（ChangeSet 影响账本，步骤 3：「作者新意图覆盖旧意图需记录 Supersedes，矛盾意图进入 Conflict，
不按最后 LLM 返回时间决定」）

## Severity
High（作者「以哪个意图为准」是这套账本唯一的冲突出口：取代不生效时，两条互斥的意图被当成普通欠账同时计划修稿、
同时被验证清账、一起进入成稿导出；结论随分析落地顺序变化时，同一段历史会给出相反的账本）

## C# location
- `src/Longe.Novel.Review/ContinuityContracts.cs`
  - `ImpactAnalysisRequest.Supersedes`：修复前**没有读取点**；`ChangeSetStatus.Superseded` 与 `ImpactState.Conflict`：
    修复前**没有写入点**。
  - `ChangeSet.SupersededBy` / `SupersededChangeSetIds` / `ConflictingChangeSetIds`、`IContinuityService.SupersedeAsync`：新增。
- `src/Longe.Novel.Review.Local/NovelContinuityService.cs`
  - `ResolveSupersedeAsync` / `CompareSources` / `AutoSupersedes`：成对取代规则；
  - `PlanLedgerWriteAsync` / `BuildSupersedeAsync` / `CarryIntoWinnerAsync` / `PlanCarryOverItems`：取代落地与「取代不丢账」；
  - `ReadLedgerAsync` / `HasSupersedeRelation` / `HasRepairRelation` / `ConflictItemChanges` / `ThrowIfConflictedAsync`：同源冲突；
  - `LoadTransactionAsync`（`TransactionFacts.RepairedChangeSetIds`）：修稿关系的来源；
  - `AnalyzeImpactAsync` / `AggregateDeterministicAsync`：两条建账路径共用上述规则，写入竞争时有界重建
    （`MaxLedgerWriteAttempts`）；
  - `RequireLiveChangeSetAsync` / `ThrowIfHistory`：历史只读门（`PlanRepairAsync` / `RecordVerificationAsync` /
    `ApproveRepairScopeAsync` / `DeferAsync` / `WaiveAsync`）；
  - `GetOutstandingAsync`：未清集合（被取代的是历史，不计入）；
  - `SupersedeAsync`：作者显式裁决。
- `src/Longe.Novel.Review.Local/NovelContinuityAggregator.cs`：`AggregateTransactionAsync` 从同一事务的 `RecordAppended`
  （改动集记录 = 修稿 fence）推导修稿关系。
- `src/Longe.Novel.Review.Local/NovelRevisionProposalService.cs`：`ResolveAuthorizationAsync`（登记）与
  `RequireCurrentAuthorizationAsync`（应用）拒绝被取代的改动集。

## 修复后的规则
1. **成对取代**：同一来源文档上**更新**的一方取代更旧的一方，当且仅当新方是作者编辑，或两方都不是作者编辑
   （非作者的连续编辑合并到最新那份）。非作者的更新编辑压在作者的意图上 ⇒ 两份都保留、构成同源冲突，只能由作者裁决。
   规则只看 core 单调分配的来源修订与 core outbox 里已验证的提交者，不看哪次分析先落地：后分析的旧编辑会「一建账就被取代」。
   交叉修改（各有新旧）不自动取代。生效的 Open 与 Closed 改动集都参与判定。
2. **修稿关系**：同一事务写了某份改动集的修稿 fence（只有应用已批准修稿的提交会这样写，模型工具不接受附属记录参数）⇒
   这笔改动是在执行那份账，两者之间既不取代也不冲突。
3. **取代不丢账**：被取代方未清的已确认目标并入仍生效的一方（`Unscanned` 占位不是欠账，不搬；冲突与已登记提案回到待修）；
   本账一建账就被取代时，本账连同它取代的旧账的欠账一起并入取代者，取代者若已关闭则按并入后的账项重开。
4. **历史只读**：被取代的改动集拒绝批准修稿、出计划、验证、延期、豁免、登记与应用修稿提案（`novel/invalid-state`）。
5. **作者独占裁决**：`SupersedeAsync` 与带 `supersedes` 的建账请求只接受 Human（Agent → `novel/forbidden`，一条记录都不落）。

## 反例（最小）
修复前（`Supersedes` 不读、`Superseded`/`Conflict` 不写）：同源冲突被当成合并、冲突账项被一次「通过」的验证清掉
（`legacy_conflict_cleared_by_verification`）、Agent 也能借取代把旧账移出未清清单。

## Lead 审核更正（2026-10-31）
WP-B 首版补上了取代与冲突，但规则写成「只有作者编辑会取代、且只取代**此刻已建账**的更旧未清账」，审核发现：

1. **结论依赖分析顺序**（违反「不按最后 LLM 返回时间决定」）：作者连改两次同一设定，按时间顺序建账没有冲突，
   先建新编辑的账（显式分析跑在聚合器前面时就会发生）则成了冲突；Agent 旧、作者新同理。
   `legacy_author_reedit_order_dependent`、`legacy_agent_then_author_order_dependent`；回归
   `pair_order_independent`、`pair_outcome`（任意作者/非作者组合、任意修订与目标）；C# `PairwiseRule_GivesTheSameLedgerInEitherAnalysisOrder`。
2. **两笔非作者编辑恒判冲突**：连续两次修稿同一章就要作者裁决。`legacy_agent_pair_always_conflicts`；回归同上。
3. **修稿改到被修改动集自己的来源**：Agent 应用 ⇒ 与之冲突、修稿计划被挡；作者应用 ⇒ 把它取代掉、授权与提案全部失效。
   `legacy_repair_on_own_source_breaks_repaired`；回归 `repair_edit_never_supersedes_repaired`、`repair_pair_never_conflicts`、
   `repair_on_own_source_keeps_repaired`；C# `RepairApplyOnOwnSource_NeitherConflictsWithNorSupersedesTheRepairedChangeSet`（聚合与显式两条路径）。
4. **历史可写**：被取代的账仍可批准、出计划、验证、延期、豁免、登记/应用提案。`legacy_history_accepts_repair_ops`；回归
   `history_rejects_every_repair_op`、`fixed_history_rejects_repair_ops`；C# `SupersededChangeSet_IsReadOnlyHistory`。
5. **已关闭的旧意图会复活**：取代只看 Open，作者再改同一来源后旧账的豁免证据失效，它作为未清账重新冒出来。
   C# `ClosedOlderIntent_IsSupersededByAuthorReEdit`。
6. **`GetOutstandingAsync` 分支写反**：首版把 Closed 一律列为未清、Open 只在有未清账项时才列，与 `ReviewIntake.outstanding`
   （`open_is_outstanding` / `closed_and_fresh_is_hidden`）不一致；已按模型还原。
7. **写入竞争卡死 claim**：显式分析与聚合器同时为同一事务建账时最终写入撞上 `AlreadyExists`/`StaleRevision`，claim 永远停在
   inflight（同 requestId 永远 Busy，换 requestId 又要再付模型费）。现在按最新账本有界重建（不重调模型），用尽才把 claim 落
   unknown。C# `ExplicitAnalysisRacingAggregation_RebuildsWithoutCallingTheModelAgain`。

首版 Lean 一节的「顺序无关」只对一个具体实例做了 `decide`，且有 `rfl` 证明恒等函数的空洞定理（`agent_supersede_writes_nothing`）；
已整节重写为全称定理。

## Lean 模型 / 回归定理
`LongeFormal/Novel/ContinuityLedger.lean`「取代与同源冲突（#1050 步骤 3）」一节：

- 修复前反例：`legacy_author_reedit_order_dependent`、`legacy_agent_then_author_order_dependent`、
  `legacy_agent_pair_always_conflicts`、`legacy_repair_on_own_source_breaks_repaired`、`legacy_history_accepts_repair_ops`、
  `legacy_conflict_cleared_by_verification`；
- 顺序无关与结论：`pair_order_independent`、`pair_outcome`；
- 安全性：`non_author_edit_never_supersedes_author`（非作者编辑永远不会让生效的作者意图失效）；
- 修稿关系：`repair_edit_never_supersedes_repaired`、`repair_pair_never_conflicts`、`repair_on_own_source_keeps_repaired`；
- 冲突只按来源：`different_sources_never_conflict`；
- 取代不丢账：`superseder_is_live_and_not_victim`、`analyze_preserves_outstanding`（全称）；
- 作者裁决：`non_human_explicit_supersede_rejected`、`explicit_supersede_resolves_conflict_and_keeps_debt`；
- 历史只读与导出：`history_rejects_every_repair_op`、`fixed_history_rejects_repair_ops`、`export_blocked_by_live_debt`、
  `superseded_history_does_not_block_export`；
- 冲突写入与门禁：`conflict_skips_unscanned_placeholder`、`conflict_marks_shared_source`、`conflict_cannot_be_cleared`、
  `non_conflict_verification_unchanged`、`conflict_blocks_repair`、`waiver_unblocks_own_side`。

锚点清单：`formal/lean/anchors/Novel/ContinuityLedger.yaml`（另：`ReviewIntake.yaml`、`RevisionSafety.yaml` 回填被改成员的哈希）。
