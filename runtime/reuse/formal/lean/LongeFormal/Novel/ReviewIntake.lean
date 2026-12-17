/-
# novel-review-intake：审校/影响分析的 intake 纪律

## 对应 C# 源
- `src/Longe.Novel.Review.Local/NovelContinuityService.cs`
  - `AnalyzeImpactAsync`：模型调用前先写 nonce + 载荷指纹的 inflight claim（`continuity.analysis-claim`），
    claim 写失败/已被占 ⇒ 绝不调用模型；模型抛错 ⇒ claim 落 `unknown`，后续一律
    `novel/outcome-unknown` 不重调；`done` ⇒ 回放原 ChangeSet；
  - `AggregateDeterministicAsync`：ChangeSet + 全部 ImpactItem + 消费水位在**同一个 core 事务**提交；
  - `PlanRepairAsync`：只有真实登记过的 proposal 才能把账项推进 `PatchReady`，计划阶段不生成 proposalId；
  - `GetOutstandingAsync`：未清（Open）的改动集一律算未清；已关闭的改动集若证据失效（账项被读路径降级）
    必须重新算作未清账；已被取代的改动集是历史、不计入（取代规则见 `ContinuityLedger` 的取代一节）；
  - 写入竞争（`AlreadyExists` / `StaleRevision`）时按最新账本有界重建，绝不重调模型；重建用尽 ⇒ claim 落 `unknown`
    （与模型抛错同一条 at-most-once 纪律）。
- `src/Longe.Novel.Review.Local/NovelContinuityAggregator.cs`
  - `ShouldTrack`（#1050 步骤 1）：派生发布（`DerivationVersion` 非空）一律不开账；修改已有
    文档/设定/结构（`PreviousRevision` 非空）无论谁改（作者 `human:`、Agent `session:`、后台任务
    `task:`）都开账；新建文档只有作者提交（`CommittedBy` 以 `human:` 开头）才开账。
    回归测试：`tests/Longe.Novel.Review.Tests/NovelReviewAggregationTests.cs` 的
    `AutoAggregation_TracksModificationsByAnyActorButNotNewGeneratedDocsOrDerivations`。
- `src/Longe.Novel.Review.Local/NovelReviewService.cs`
  - `ReviewAsync`：同样的 claim 纪律（写不下 claim 就不调用模型）。

## 建模
一次 intake 抽象为 `Claim`（是否已有持有者、是否有结果）；聚合抽象为一次原子写入
（ChangeSet + items + watermark 同一事务）；计划抽象为“是否有真实 proposal”。
“已关闭但证据失效”抽象为 `closed ∧ stale`。
开账规则抽象为三个布尔，与 `ShouldTrack` 的三个条件一一对应：`authorCommitted`
（`CommittedBy` 以 `human:` 开头）、`preexisting`（`PreviousRevision` 非空）、`derived`
（`DerivationVersion` 非空）。

## 抽象掉
- 记录 CAS 的 revision 细节、JSON 编解码、真实 durable 调度与线程交错。
- 具体的模型输出内容（只保留“成功 / 显式失败 / 结果未知”三态）。
- `CommittedBy` 只保留“是否 `human:` 前缀”的二值（`session:` / `task:` 等非作者 actor 对开账
  规则无差别）；`PreviousRevision` / `DerivationVersion` 只保留“是否非空”，不建模具体修订号或派生版本值。
-/

namespace LongeFormal.Novel.ReviewIntake

/-! ### 模型调用的 at-most-once 纪律 -/

/-- 一次 intake 的调用状态：未武装 / 已被某代持有（可能已有结果）/ 结果未知。 -/
inductive CallState where
  | unarmed
  | inflight (nonce : Nat)
  | done
  | unknown
  deriving DecidableEq, Repr

/-- 一次运行的裁决。 -/
inductive Verdict where
  | callModel
  | replayResult
  | refuseUnknown
  | refuseConflict
  deriving DecidableEq, Repr

/-- 是否允许本次调用模型：只有“未武装”的世代可以。 -/
def decide (state : CallState) (payloadMatches : Bool) : Verdict :=
  match state with
  | CallState.unarmed => if payloadMatches then Verdict.callModel else Verdict.refuseConflict
  | CallState.inflight _ => if payloadMatches then Verdict.refuseUnknown else Verdict.refuseConflict
  | CallState.done => if payloadMatches then Verdict.replayResult else Verdict.refuseConflict
  | CallState.unknown => if payloadMatches then Verdict.refuseUnknown else Verdict.refuseConflict

/-- 只有未武装的世代允许调用模型（并发/重启都不会出现第二次调用）。 -/
theorem at_most_once (nonce : Nat) (payloadOk : Bool) :
    decide (CallState.inflight nonce) payloadOk ≠ Verdict.callModel := by
  cases payloadOk <;> simp [decide]

theorem unknown_never_calls (payloadOk : Bool) :
    decide CallState.unknown payloadOk ≠ Verdict.callModel := by
  cases payloadOk <;> simp [decide]

theorem done_replays_instead_of_calling :
    decide CallState.done true = Verdict.replayResult := by
  simp [decide]

theorem unarmed_calls_once :
    decide CallState.unarmed true = Verdict.callModel := by
  simp [decide]

/-- 同 requestId 换载荷：无论处于哪个状态都必须拒绝（不能拿别人的结果）。 -/
theorem payload_mismatch_always_conflicts (state : CallState) :
    decide state false = Verdict.refuseConflict := by
  cases state <;> simp [decide]

/-! ### 自动聚合：ChangeSet + items + 水位同事务 -/

/-- 一次聚合的结果：要么三样都在，要么一样都没有（不存在“半账”）。 -/
structure Aggregate where
  changeSet : Bool
  items : Bool
  watermark : Bool

def atomic (state : Aggregate) : Bool :=
  state.changeSet = state.items ∧ state.items = state.watermark

/-- 一次事务写入的聚合结果。 -/
def commitAggregate : Aggregate := ⟨true, true, true⟩

theorem committed_aggregate_is_atomic : atomic commitAggregate := by
  simp [atomic, commitAggregate]

/-- 反例（修复前）：先写 ChangeSet 再逐条写 items，崩溃会留下永久半账。 -/
theorem partial_write_is_not_atomic : atomic ⟨true, false, false⟩ = false := by
  simp [atomic]

/-! ### 计划：没有真实提案不得 PatchReady -/

def planState (hasRegisteredProposal : Bool) : String :=
  if hasRegisteredProposal then "patch-ready" else "needs-edit"

theorem plan_without_proposal_stays_needs_edit :
    planState false = "needs-edit" := by
  simp [planState]

theorem plan_with_proposal_is_patch_ready :
    planState true = "patch-ready" := by
  simp [planState]

/-- 计划阶段不生成 proposalId（假 id 会让账项看起来“可应用”）。 -/
def planProposalId (registered : Option Nat) : Option Nat := registered

theorem plan_never_invents_proposal_id :
    planProposalId none = none := rfl

/-! ### 已关闭的改动集不得隐藏失效证据 -/

structure ChangeSetState where
  closed : Bool
  staleEvidence : Bool

/-- 简报投影：关闭但证据失效的改动集仍然算未清账。 -/
def outstanding (state : ChangeSetState) : Bool :=
  !state.closed || state.staleEvidence

theorem closed_with_stale_evidence_is_outstanding :
    outstanding ⟨true, true⟩ = true := by
  simp [outstanding]

theorem closed_and_fresh_is_hidden :
    outstanding ⟨true, false⟩ = false := by
  simp [outstanding]

theorem open_is_outstanding :
    outstanding ⟨false, false⟩ = true := by
  simp [outstanding]

/-! ### 自动聚合的开账规则：修改类任何 actor 都开账，新建只看作者，派生不开 -/

/-- 是否开新账（对应 `NovelContinuityAggregator.ShouldTrack`）：派生发布一律不开；
修改已有文档无论谁改都开；新建文档只有作者提交才开。

参数与 C# 条件一一对应：
- `authorCommitted` ↔ `CommittedBy.StartsWith("human:", Ordinal)`
- `preexisting` ↔ `PreviousRevision is not null`（改的是已有文档/设定/结构）
- `derived` ↔ `DerivationVersion is not null`（core 派生事务：小传/索引产物） -/
def shouldTrack (authorCommitted preexisting derived : Bool) : Bool :=
  !derived && (preexisting || authorCommitted)

/-- 修改已有文档对任何提交者都开账（作者 / Agent / 后台任务无差别）。 -/
theorem modification_by_any_actor_opens_ledger (authorCommitted : Bool) :
    shouldTrack authorCommitted true false = true := by
  simp [shouldTrack]

/-- 回归：Agent 修改已有文档开账（修复前的模型判为不开账）。 -/
theorem agent_modification_of_existing_document_opens_ledger :
    shouldTrack false true false = true := by
  simp [shouldTrack]

/-- Agent 新建文档不开账：新文档没有历史依赖，AI 起草的第一版不构成“旧稿未同步”。 -/
theorem agent_new_document_does_not_open_ledger :
    shouldTrack false false false = false := by
  simp [shouldTrack]

/-- 作者新建文档开账。 -/
theorem author_new_document_opens_ledger :
    shouldTrack true false false = true := by
  simp [shouldTrack]

/-- 派生发布无论由谁提交、是否改已有文档都不开账。 -/
theorem derived_publication_never_opens_ledger (authorCommitted preexisting : Bool) :
    shouldTrack authorCommitted preexisting true = false := by
  simp [shouldTrack]

/-- 完整刻画：开账 ⇔ 非派生发布，且（修改已有文档 或 作者提交）。 -/
theorem should_track_iff (authorCommitted preexisting derived : Bool) :
    shouldTrack authorCommitted preexisting derived = true ↔
      derived = false ∧ (preexisting = true ∨ authorCommitted = true) := by
  cases authorCommitted <;> cases preexisting <;> cases derived <;> simp [shouldTrack]

/-- 修复前的模型规则（与实现不一致）：只看“作者提交且非派生”，没有“已有文档”维度。 -/
def authorOnlyShouldTrack (authorCommitted derived : Bool) : Bool :=
  authorCommitted && !derived

/-- 反例（修复前的模型）：Agent 修改已有文档——旧规则判不开账，而实现（及现模型）开账。
这正是旧模型形式化“证明”了与实现相反结论的最小输入。 -/
theorem legacy_author_only_rule_misses_agent_modification :
    authorOnlyShouldTrack false false = false ∧ shouldTrack false true false = true := by
  decide


/-! ### 修稿授权：只有作者批准的范围可被代理使用 -/

open Classical

/-- 持久批准（文档集合 + 是否允许旧章 + 签发者是否人类）。 -/
structure Approval where
  documents : List Nat
  allowsPriorChapters : Bool
  approvedByHuman : Bool

/-- 草案声明的目标文档。
`targetPreexistingManuscript` 表示“目标正文在本改动集之前就已存在”（旧稿），
判定**不看修订号**：r1 也可能是很久以前的旧章，r20 也可能是刚写的。 -/
structure Draft where
  documents : List Nat
  isHuman : Bool
  targetPreexistingManuscript : Bool

/-- 批准是否覆盖草案的全部目标文档。 -/
def Covered (approval : Approval) (draft : Draft) : Prop :=
  ∀ document, document ∈ draft.documents → document ∈ approval.documents

inductive DraftVerdict where
  | accept
  | denyScope
  | denyPriorChapter
  | denyNoApproval
  deriving DecidableEq, Repr

/-- 草案准入：代理必须有**人类签发**且覆盖全部目标文档的批准；旧章还需显式允许。 -/
noncomputable def draftVerdict (approval : Option Approval) (draft : Draft) : DraftVerdict :=
  match approval with
  | none => if draft.isHuman = true then DraftVerdict.accept else DraftVerdict.denyNoApproval
  | some approved =>
      if approved.approvedByHuman = false && draft.isHuman = false then DraftVerdict.denyNoApproval
      else if ¬ Covered approved draft then DraftVerdict.denyScope
      else if draft.targetPreexistingManuscript = true && approved.allowsPriorChapters = false && draft.isHuman = false then
        DraftVerdict.denyPriorChapter
      else DraftVerdict.accept

/-- 代理没有批准时一律拒绝（不能靠自报 write scope）。 -/
theorem agent_without_approval_is_denied (draft : Draft) (h : draft.isHuman = false) :
    draftVerdict none draft = DraftVerdict.denyNoApproval := by
  simp [draftVerdict, h]

/-- 代理草案超出批准文档集：拒绝。 -/
theorem agent_out_of_scope_is_denied (approved : Approval) (draft : Draft)
    (hHuman : draft.isHuman = false) (hApproved : approved.approvedByHuman = true)
    (hScope : ¬ Covered approved draft) :
    draftVerdict (some approved) draft = DraftVerdict.denyScope := by
  simp [draftVerdict, hHuman, hApproved, hScope]

/-- 非人类签发的“批准”对代理无效。 -/
theorem agent_cannot_use_non_human_approval (approved : Approval) (draft : Draft)
    (hDraftHuman : draft.isHuman = false) (hApproved : approved.approvedByHuman = false) :
    draftVerdict (some approved) draft = DraftVerdict.denyNoApproval := by
  simp [draftVerdict, hDraftHuman, hApproved]

/-- 旧稿（预先存在的正文）需要显式允许；与修订号无关。 -/
theorem prior_draft_requires_allowance (approved : Approval) (draft : Draft)
    (hHuman : draft.isHuman = false) (hApproved : approved.approvedByHuman = true)
    (hCovered : Covered approved draft) (hPrior : draft.targetPreexistingManuscript = true)
    (hAllow : approved.allowsPriorChapters = false) :
    draftVerdict (some approved) draft = DraftVerdict.denyPriorChapter := by
  simp [draftVerdict, hHuman, hApproved, hCovered, hPrior, hAllow]

/-- 人类签发 + 覆盖 + 旧章已允许（或不是旧章）⇒ 接受。 -/
theorem approval_fully_covering_is_accepted (approved : Approval) (draft : Draft)
    (hHuman : draft.isHuman = false) (hApproved : approved.approvedByHuman = true)
    (hCovered : Covered approved draft)
    (hPriorOk : draft.targetPreexistingManuscript = false ∨ approved.allowsPriorChapters = true) :
    draftVerdict (some approved) draft = DraftVerdict.accept := by
  rcases hPriorOk with hPrior | hAllow
  · simp [draftVerdict, hHuman, hApproved, hCovered, hPrior]
  · by_cases hPrior : draft.targetPreexistingManuscript = true
    · simp [draftVerdict, hHuman, hApproved, hCovered, hPrior, hAllow]
    · simp [draftVerdict, hHuman, hApproved, hCovered, hPrior]

/-- 作者本人（Human）没有批准也能直接登记草案（作者就是权威）。 -/
theorem human_draft_without_approval_is_accepted (draft : Draft) (hHuman : draft.isHuman = true) :
    draftVerdict none draft = DraftVerdict.accept := by
  simp [draftVerdict, hHuman]

/-- 批准只能由人类签发。 -/
def canApprove (isHuman : Bool) : Bool := isHuman

theorem agent_cannot_approve : canApprove false = false := by
  simp [canApprove]

theorem human_can_approve : canApprove true = true := by
  simp [canApprove]


/-! ### 应用请求的唯一输入身份 -/

/-- 一次 Apply 请求的输入身份：requestId + 提案 + 方向授权标记 + 操作者。 -/
structure ApplyIdentity where
  requestId : Nat
  proposalId : Nat
  majorAuthorized : Bool
  actorId : Nat
  deriving DecidableEq, Repr

/-- 同 requestId 只承认一份输入身份（四个字段全部相等）。 -/
def sameIdentity (left right : ApplyIdentity) : Bool :=
  (left.requestId == right.requestId)
    && (left.proposalId == right.proposalId)
    && (left.majorAuthorized == right.majorAuthorized)
    && (left.actorId == right.actorId)

/-- “false 走方向关卡”与“true 直接提交”是**两份**输入身份：并发时只能有一份被承认。 -/
theorem gate_and_commit_identities_differ (requestId proposalId actorId : Nat) :
    sameIdentity
        ⟨requestId, proposalId, false, actorId⟩
        ⟨requestId, proposalId, true, actorId⟩ = false := by
  simp [sameIdentity]

/-- 同一请求换提案也是另一份输入身份。 -/
theorem proposal_change_is_a_different_identity (requestId firstProposal secondProposal actorId : Nat)
    (h : firstProposal ≠ secondProposal) :
    sameIdentity
        ⟨requestId, firstProposal, true, actorId⟩
        ⟨requestId, secondProposal, true, actorId⟩ = false := by
  have hEq : (firstProposal == secondProposal) = false := by
    simpa using (beq_eq_false_iff_ne.mpr h)
  simp [sameIdentity, hEq]

/-- 持久回执的身份面：读回赢家回执时必须与本次请求身份一致。 -/
structure ApplyReceiptIdentity where
  requestId : Nat
  proposalId : Nat
  majorAuthorized : Bool

def receiptMatches (receipt : ApplyReceiptIdentity) (identity : ApplyIdentity) : Bool :=
  (receipt.requestId == identity.requestId)
    && (receipt.proposalId == identity.proposalId)
    && (receipt.majorAuthorized == identity.majorAuthorized)

/-- 别人的回执（提案不同）绝不能被当作本次结果。 -/
theorem foreign_receipt_is_rejected (receipt : ApplyReceiptIdentity) (identity : ApplyIdentity)
    (h : receipt.proposalId ≠ identity.proposalId) :
    receiptMatches receipt identity = false := by
  have hEq : (receipt.proposalId == identity.proposalId) = false := by
    simpa using (beq_eq_false_iff_ne.mpr h)
  simp [receiptMatches, hEq]

/-- 方向授权标记不同同样不能复用回执。 -/
theorem flag_mismatch_receipt_is_rejected (receipt : ApplyReceiptIdentity) (identity : ApplyIdentity)
    (h : receipt.majorAuthorized ≠ identity.majorAuthorized) :
    receiptMatches receipt identity = false := by
  have hEq : (receipt.majorAuthorized == identity.majorAuthorized) = false := by
    simpa using (beq_eq_false_iff_ne.mpr h)
  simp [receiptMatches, hEq]

/-- 身份完全一致才接受回执。 -/
theorem matching_receipt_is_accepted (identity : ApplyIdentity) :
    receiptMatches
        ⟨identity.requestId, identity.proposalId, identity.majorAuthorized⟩
        identity = true := by
  simp [receiptMatches]

end LongeFormal.Novel.ReviewIntake
