状态：fixed（issue [#1049](https://github.com/xnoetic/longe/issues/1049)、[#1055](https://github.com/xnoetic/longe/issues/1055) 场景 2；回归测试
`Longe.Novel.Production.Tests.NovelBatchDirectionGateTests`、`Longe.Novel.Core.Tests.NovelPayloadTests`、
`Longe.Novel.Web.Tests.NovelWebRoutesTests`、`Longe.WebHost.Browser.Tests.novel-production-flow.test.mjs`；
形式化 `LongeFormal/Novel/ProductionGate.lean`，锚点 `formal/lean/anchors/Novel/ProductionGate.yaml`）

# novel-batch-direction-gate —— 批次计划自报重大方向时不停下、直接动笔（#1049 缺口）

## Severity
High：这是「模型可以单方面改写故事主线」的越权，而且是花钱的越权。修复前一个已完成
计划的批次会在没有任何人看过方向的情况下继续写正文、审稿与修订——`maxModelCalls`
全部花掉；作者事后只能整章作废。作者批准的范围是「章数 + 预算 + 停止条件」，
`StopOnGateRequired` 已经写在契约里，但批量路径从来没有对应的关卡实现，
所以这个开关实际上是个空承诺。

## Source location（落地基线 `fb49684026217d25f2b74aed50aa2165c92ba300`）
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - `BuildStepPrompt`（`"plan"` 分支）：计划提示必须写明 `directionImpact`/`directionNotes`
    的字段契约与 none/minor/major 判据——否则真实模型永远不会自报方向，关卡永远不触发。
  - `NormalizePlanText`：计划文本先过共享载荷提取 `NovelPayload.Extract`，一层代码围栏
    只是包装而不是内容；提取后仍不是 JSON 才返回原文（后续 `ParsePlanDirection` fail closed）。
  - `ParsePlanDirection`：从计划信封读 `directionImpact`/`directionNotes`。缺省 = `none`；
    计划不可解析或取值不可识别 = `major`（fail closed，绝不把「看不懂」当成「没影响」）。
  - `PauseForDirectionGateAsync`：`major ∧ StopConditions.StopOnGateRequired` 才暂停；
    写 `production.direction-gate`（pending）→ `SetStateAsync(Paused, GateRequired)`，
    返回 `Incomplete("gate-required:ch{n}")`，计划调用已记账，正文一次都没发。
  - `RequireDirectionReleaseAsync`：起草步骤前的第二道闸，**`approved` 且指纹与本步影响
    记录一致**才放行；不一致（含缺失、pending、指纹不符）用 CAS 把关卡改回 pending
    （换成当前影响记录的指纹与说明）并暂停。
  - `WritePendingGateAsync` / `GetDirectionGateRecordAsync`：关卡记录的读改写（`CreateOnly`
    或 `ExpectedRevision` CAS），非 `Committed` 一律抛错。
  - `CommitStepAsync`：把 `production.direction-impact`（影响 + 指纹）与计划文档、提交标记
    写在同一事务里——崩溃后仍能重建关卡材料。
  - `RunApplyCoreAsync`：计划提交后评估关卡；`StopOnGateRequired = false` 时不暂停，
    但本章 brief 的 `OpenDecisions` 必须登记一条未决项（不静默放过）。
- `src/Longe.Novel.Core/NovelPayload.cs`（新增）
  - `Extract`：去首尾空白；整段被**一层**代码围栏（` ``` ` 或 ` ```lang `）包住才取内部
    载荷，其余原样返回；`NovelEnvelopeJson.TryParse`/`TryParseArray`/`Canonicalize` 与
    `NormalizePlanText`、`LlmBiographyExtractor.StripFences` 全部共用这一份实现。
- `src/Longe.Novel.Production/INovelGenerationModel.cs`
  - `NovelEnvelopeJson.TryParse`/`TryParseArray`/`Canonicalize` 先过 `NovelPayload.Extract`；
    指纹因此按提取后的载荷计算（围栏不改变指纹）。
- `src/Longe.Novel.Production.Local/NovelProductionService.DirectionGate.cs`（新增）
  - `DecideDirectionGateAsync`：`RequireHuman`（agent/task 调用在写任何记录之前 403）、
    章号 + 计划指纹双绑定、同 requestId 幂等、异载荷 409；重放按已落盘的裁决分派：
    `ReplayApprovalAsync`（仅当批次仍停在 `Paused` 时补一次
    `ResumeBatchAsync($"{requestId}:resume")`）与
    `ReplayRejectionAsync`（按回执冻结清单补发 `ApplyPendingAbortsAsync`）。
  - `ApproveGateAsync`：审批事务 = 操作回执 + 关卡 CAS（pending→approved），
    **阶段仍是 `Paused`**；第二步才 `ResumeBatchAsync`。两步之间崩溃后，同一 requestId
    的重放或普通 `batch-resume` 都能继续，不重跑计划、不额外花钱。
  - `RejectGateAsync`：`Cancelled` + `HoldDetail = direction-rejected:ch{n}`，
    并按冻结任务清单 `ApplyPendingAbortsAsync`；已花的钱与已成稿都保留。
- `src/Longe.Novel.Production.Local/NovelProductionService.cs`
  - `ResumeBatchAsync`：存在 pending 关卡时抛 `novel/gate-required`（409）——
    续跑不能绕过裁决。
  - `MaterializeAsync`：只有 `hold == GateRequired` 且存在 pending 关卡记录时才暴露
    `PendingDirectionGate`（章号、影响、计划步骤、计划指纹、方向说明）；已裁决未续跑时
    不暴露关卡材料，前端因此给「继续创作」而不是「放行/否决」。
- `src/Longe.Novel.Web/NovelWorkflowRoutes.cs`：`case "batch-gate"`。
- `web/packages/longe/client-novel/src/client/WorkflowPanel.tsx`：关卡卡（放行/否决 + 备注）；
  `gateRequired` 但无 pending 关卡时给「继续创作」（发 `batch-resume`）；
  `WritingViews.tsx` / `locales.ts`：写作模式只显示「等待作者方向决定」/「方向已裁决」，
  不出现「第 ? 章」。

## Defect
修复前 `NovelBatchEngine.RunApplyCoreAsync` 在计划步骤提交后直接进入起草：
`ProductionStopConditions.StopOnGateRequired` 从未被读取，`ProductionHoldReason` 里也没有
与「等待作者方向」对应的取值。于是：

1. 计划里自报「这章把旧案主线提前收束」也不会有任何中断；
2. 作者的批准（章数/预算）被模型单方面扩大解释成「主线也可以改」；
3. 只有 review 的 `StopOnHardConflict` 能拦住**已经写出来**的冲突，而方向错误在成稿前
   不可见，等发现时预算已花完。

浏览器验收（`novel-production-flow.test.mjs`，修复前基线）用真实宿主跑出的反例：
第 3 章计划自报 `directionImpact: "major"`，批次照常 `completed`，
`spend.modelCalls = 9`（预算顶格），`batch-resume`/`batch-gate` 调用次数都是 0。

### 第一轮评审发现的四个「关卡装上了但用不起来」的缺陷
1. **真实模型触发不了关卡**：`BuildStepPrompt` 的 `"plan"` 分支没有告诉模型
   `directionImpact`/`directionNotes` 的存在与判据。只有测试里的手工信封会自报，
   真实模型永远回 `none`——关卡在生产路径上是死代码。
   反例：`PlanPrompt_TeachesDirectionFields` 在修复前拿到的计划提示里没有任何
   `directionImpact` 字样。
2. **代码围栏 JSON 被当成「看不懂」**：`NovelEnvelopeJson.TryParse` 直接反序列化原文，
   一层 ` ```json ` 围栏的计划一律落到 `major`（看起来像 fail closed，实际是解析缺陷），
   围栏的正文信封在 main 上直接被 `Blocked`（`draft output is not a valid envelope`）。
   反例（Lean）：`legacy_fenced_envelope_is_rejected`；
   回归（Lean）：`fixed_fenced_envelope_is_accepted`、`fence_preserves_impact`、
   `fence_preserves_fingerprint`、`fenced_major_plan_pauses_like_plain`、
   `fenced_ordinary_plan_runs_unattended`、`fenced_envelope_reaches_drafting`。
3. **放行后的崩溃窗口把批次卡死**：`ApproveGateAsync` 先提交「回执 + 关卡 approved」，
   再 `ResumeBatchAsync`；两步之间崩溃后，同一 requestId 的重放走
   `FindStateOperationAsync` 早返回，批次永久 `Paused`。UI 在「`gateRequired` 但没有
   pending 关卡」时只给「取消批次」，写作模式侧栏显示「第 ? 章」。
   回归：`FailureBetweenApprovalAndResume_ReplaysIntoRunningBatch`、
   `PlainResume_AfterApprovalWithoutResume_Recovers`、`RejectedGate_ReplayReissuesAborts`；
   Lean `approval_keeps_batch_paused`、`replay_after_approval_crash_resumes`、
   `plain_resume_after_approval_crash_resumes`。
4. **动笔前的第二道闸没绑指纹**：`RequireDirectionReleaseAsync` 只看 `approved`，
   放行之后该章影响记录被改写（新指纹）仍会起草；`PauseForDirectionGateAsync`
   遇到「已裁决」直接跳过，关卡也就不会回到 pending。
   反例（Lean）：`dropping_trace_guard_drafts_without_approval`；
   回归：`draft_guard_rejects_stale_approval`、`DraftGuard_RewritesStaleApproval_WhenImpactFingerprintChanged`；
   崩溃路径回归：`draft_guard_writes_pending_gate_after_crash`、
   `DraftGuard_AfterCrashBeforePause_WritesPendingGateAndNeverDrafts`。

### 第三轮评审：三处“装上了但条件太宽 / 写在提示里反而有害 / 模型与代码不一致”
1. **放行重放的续跑条件太宽**：只看“批次 `Paused`”就补续跑，会把两种与本次放行无关的暂停
   当成崩溃窗口——后续章节已停在新关卡上等裁决（续跑被 `novel/gate-required` 拒绝，
   一次早已成功的放行重放反而报错），以及作者手动暂停（当时只是靠 `{requestId}:resume`
   的回执去重才没真续跑，属于碰巧）。现在要求四件事同时成立：批次 `Paused`、
   `HoldReason == GateRequired`、当前没有任何待裁决关卡、本次请求那一章的关卡已 `approved`。
   RED（修复前，新用例逐字）：
   `Longe.Novel.Core.NovelException : batch batch-80fc18ca35cb waits for the author's direction decision on ch2; approve or reject it first (batch-gate)`
   （`ReplayApprovalAsync` → `ResumeBatchAsync`）；
   `Longe.Novel.Core.NovelException : durable task provider not provisioned`
   （手动暂停后重放仍走进了续跑分支）。
2. **提示里写后果会诱导少报**：计划提示原本写着“标 major 时作者必须先确认方向，否则本章不会起草”，
   这等于告诉模型“报 major 会被拦”，会训练它为了不被拦而少报 major，关卡反而失效。
   提示只保留字段契约与判据，`PlanPrompt_TeachesDirectionFields` 改为同时断言“不会起草”“必须先确认”
   这类后果说明不出现。
3. **`gatedDraft` 的已否决分支与代码不一致**：代码在关卡已 `rejected` 时直接
   `Incomplete("direction-rejected:ch{n}")`（不改回 pending、不改状态、不动笔），模型却走
   `approvedFor = false` 分支把关卡改回 pending 并暂停。已按代码改成 rejected 时状态不变，
   并补回归定理 `rejected_gate_guard_keeps_state`；`any_prefix_draft_step_requires_approval`
   等既有定理仍成立。

## Lean model / counterexample
`LongeFormal/Novel/ProductionGate.lean`（A 段解析与围栏、B 段小机器、C/D 段解析与三种策略、
E 段动笔前的第二道闸、F 段放行两步、G 段否决与终态、H 段安全性质）。

- 修复前反例：
  - `legacy_major_drafts_without_gate` + `legacy_swallows_major_direction`：
    `(run .legacy [.plan 3 7 .declaredMajor, .draft] {})` 的 `phase = .done`、
    `draftCalls = 1`、`openDecisions = 0` —— 重大方向被照常起草，而且没有人知道。
  - `legacy_fenced_envelope_is_rejected`：main 上围栏信封被判非法（→ 整章 `Blocked`）。
  - `dropping_trace_guard_drafts_without_approval`：去掉第二道闸的起草规则在
    「计划已入账、即时暂停被跳过」的状态里写出正文（`draftCalls = 1`）。
- GREEN（回归定理，按策略/阶段分组）：
  - 解析：`unknown_declaration_is_major`、`gated_unknown_plan_pauses`、
    `absent_declaration_runs_unattended`（缺省 = none，与非 JSON 的 major 明确区分）、
    `fence_preserves_impact`、`fence_preserves_fingerprint`、
    `fixed_fenced_envelope_is_accepted`、`non_json_envelope_stays_invalid`、
    `fenced_major_plan_pauses_like_plain`、`fenced_ordinary_plan_runs_unattended`、
    `fenced_envelope_reaches_drafting`。
  - 三种策略：`gateOn_pauses_before_draft`（停在「计划已记账、正文零字」）、
    `gateOff_registers_open_decision`（不停但 brief 登记 1 条未决项）、
    `ordinary_plans_run_unattended`、`gate_adds_no_model_call`。
  - 第二道闸：`draft_guard_writes_pending_gate_after_crash`（崩溃窗口补写 pending 并暂停）、
    `draft_guard_rejects_stale_approval`（指纹不符改回 pending 带新指纹）、
    `rejected_gate_guard_keeps_state`（已否决时守卫什么都不改、不动笔——与代码的
    `direction-rejected` 分支一致）、
    `resume_and_draft_cannot_bypass_pending_gate`、`mismatched_chapter_keeps_gate_pending`、
    `later_major_chapter_blocks_further_drafts`、`paused_state_holds_pending_gate`。
  - 放行两步与重放：`approval_keeps_batch_paused`、
    `approval_resumes_without_replanning`（`planCalls` 仍是 1）、
    `replay_after_approval_crash_resumes`、`plain_resume_after_approval_crash_resumes`
    （重放与普通续跑到达同一状态）、`replay_when_not_paused_keeps_phase` /
    `replay_after_completion_keeps_done`（批次已在执行/完成时重放不回头、也不再补续跑，
    否则会与在飞任务抢同一 claim）、`replay_while_later_gate_pending_keeps_state`
    （后续章节停下等新裁决时，早先那次放行的重放不改状态、不改关卡、不动笔）、`repeated_approval_is_idempotent`（已放行时再裁决
    不改变状态，之后照常完成且计划只花一次）。
  - 否决与终态：`mismatched_fingerprint_keeps_gate_pending`、`rejection_is_terminal`、
    `rejection_keeps_spend`。
  - 任意轨迹的安全性质：`approvedFor_sound` / `approvedFor_complete`（放行判定的两个方向）、
    `non_draft_preserves_draft_calls`（只有起草步会写正文）、
    `draft_step_requires_matching_approval` 与
    `any_prefix_draft_step_requires_approval`（任意前缀之后的起草步都必须已有指纹一致的
    approved 关卡——轨迹是若干步的串联，因此覆盖任意动作序列的任意位置）。
- 与第一轮的改名对应：`gated_major_pauses_before_draft` → `gateOn_pauses_before_draft`；
  `absent_declaration_never_pauses` → `absent_declaration_runs_unattended`（原名与定理内容
  不符：它证明的正是「缺省不暂停」）；`unattended_major_is_listed_as_open_decision` →
  `gateOff_registers_open_decision`；`paused_or_cancelled_preserves_draft_calls` →
  `non_draft_preserves_draft_calls`（更强的「只有起草会写正文」）；
  `only_approval_leaves_waiting` → `draft_step_requires_matching_approval` /
  `any_prefix_draft_step_requires_approval`；`terminal_state_stays_cancelled` 由
  `rejection_is_terminal` + `non_draft_preserves_draft_calls` 取代；
  `repeated_approval_is_idempotent` 按「放行 + 续跑两步」的新语义重写。

## Reproduction
- `scripts/run-tests.sh Longe.Novel.Production.Tests`（全绿，`NovelBatchDirectionGateTests`
  22 条）：第一轮 13 条 + 本轮新增 9 条：
  `PlanPrompt_TeachesDirectionFields`、`FencedMajorPlan_GatesWithSameFingerprintAsUnfenced`、
  `FencedOrdinaryPlan_RunsUnattended`、`FencedDraftEnvelope_CommitsChapter`、
  `FailureBetweenApprovalAndResume_ReplaysIntoRunningBatch`、
  `PlainResume_AfterApprovalWithoutResume_Recovers`、`RejectedGate_ReplayReissuesAborts`、
  `DraftGuard_RewritesStaleApproval_WhenImpactFingerprintChanged`、
  `DraftGuard_AfterCrashBeforePause_WritesPendingGateAndNeverDrafts`；
  第三轮 2 条：`ReplayingApprovalThatAlreadyResumedStopsAtTheNextGate`、
  `ReplayingApprovalAfterAuthorPauseDoesNotResume`（共 24 条）。
  RED 证据（第一轮，baseline `ec47da661` 上临时探针）：
  `Assert.Single() Failure: The collection contained 2 items`（计划+正文各一次调用）、
  正文文档存在、状态不是 `Paused`。
- `scripts/run-tests.sh Longe.Novel.Core.Tests`：`NovelPayloadTests` 7 条
  （`PlainText_IsOnlyTrimmed`、`OneOuterFence_IsStripped`、`FenceInsideProse_IsNotRewritten`、
  `UnclosedFence_IsNotRewritten`、`NestedFence_IsNotRewritten`、
  `EmptyPayloadInsideFence_BecomesEmpty`、`NullBecomesEmpty`）。
- `scripts/run-tests.sh Longe.Novel.Web.Tests`：
  `Batch_gate_route_binds_chapter_fingerprint_and_decision`、
  `Batch_gate_route_reports_gate_required_as_409`。
- 浏览器（真实宿主 + 真实前端，证据 `/Users/eanzhao/Code/longe-artifacts/m58/batch-gate-r2/production/`）：
  `novel-production-flow.test.mjs` 在第 3 章触发真实关卡——`callsAtGate = 4`
  （第 2 章 3 次 + 第 3 章计划 1 次）、`resumeGuardStatus = 409`、
  `staleFingerprintStatus = 409`；**放行由作者在经典工作台的关卡卡上点击完成**
  （`surface = classic-workbench`，页面请求体带备注），之后批次 `completed` 且
  `spend.modelCalls = 9 = budget.maxModelCalls`，`batch-approve` 仍只有
  `approve-1`/`approve-2`，同一 requestId 的放行重放幂等。
- 前端单测（`web` `test:longe packages/longe/client-novel`）：
  `workflow.spec.tsx` 三条（等待时不出「继续创作」；无待裁决关卡时给「继续创作」且只发
  `batch-resume`；放行/否决各自只发一次 `batch-gate` 且带章号+指纹+备注）、
  `writing-views.spec.tsx` 两条（写作模式只显示等待提示；已裁决时不出现「第 ? 章」）。

## Fix
- 计划信封新增可选 `directionImpact`（`none|minor|major`）与 `directionNotes`；
  生效影响只取计划自报，硬冲突仍归 review 的 `StopOnHardConflict`；
  计划提示写清字段契约与 major 判据（否则真实模型不会自报）。
- 共享载荷提取 `NovelPayload.Extract`：一层代码围栏不是内容；信封解析、指纹计算、
  计划文本归一与传记提取共用同一份实现，指纹按提取后的载荷算。
- `major ∧ StopOnGateRequired` → 计划记账后立即 `Paused/GateRequired`，写 pending 关卡；
  起草步骤前再校验一次「approved 且指纹一致」，不一致就把关卡改回 pending 并暂停
  （崩溃窗口兜底）；`StopOnGateRequired = false` → 不暂停但 brief 的 `OpenDecisions`
  必须列一条。
- `POST /api/novel/{book}/batch-gate`（`approve`/`reject`）只接人类；
  放行绑定 `(batchId, chapter, planFingerprint, human actor)`；否决把批次推到 `Cancelled`，
  `HoldDetail = direction-rejected:ch{n}`，并中止冻结任务。
- 放行拆两步（裁决落盘 → 续跑），重放按裁决分派：已放行**只在崩溃窗口**里补一次续跑
  （暂停 + 暂停原因是方向关卡 + 无待裁决关卡 + 本次那一章已 approved），其余情况只返回当前批次；
  已否决补发中止；
  `batch-resume` 在 pending 关卡上返回 409 `novel/gate-required`；已裁决未续跑时前端给
  「继续创作」。
- 文档：`site/pages/novel.md` 与验收做法文档补充关卡语义与手工放行/否决步骤。

## Residual / not covered
- 关卡只在批量生产路径生效；修订提案路径的方向门（`ProposalApplyOutcome.GateRequired`）
  保持既有行为，未合并到同一段模型。
- `directionImpact` 完全信任计划自报：模型可以选择不自报。这是设计上的边界
  （硬冲突仍由 review 兜），不是遗漏；`gateOff_registers_open_decision`
  只保证「不暂停时必须记账」。
- 前端只建模了服务端语义；`WorkflowPanel` 的按钮、备注与请求体由 vitest 与浏览器车道
  覆盖，未进入 Lean（`WorkflowPanel.yaml` 的 claims 未新增）。
- 计划指纹用 `NovelHash.Sha256Hex`，模型里抽象为可比较的自然数；围栏语言标记的文本差异
  在模型里抽象为「是否有一层围栏」。
