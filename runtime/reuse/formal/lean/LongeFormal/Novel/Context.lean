/-
上下文编译与派生投影的边界（M58 N04/N05）。

C# 锚点：
- `src/Longe.Novel.Context/NovelContext.cs`：`NovelContextRequest`（Purpose/TokenBudget/SecretAllowances）、
  `NovelContextStatus`、`NovelContextCoverage`
- `src/Longe.Novel.Context/NovelProjection.cs`：`NovelProjectionState`、`IBiographyExtractor`
- `extensions/longe-plugin-novel-context/NovelContextCompiler.cs`：硬约束先占预算、`InsufficientBudget`
  显式失败、秘密线索级脱敏、未来正文排除、覆盖/时效
- `extensions/longe-plugin-novel-context/NovelProjectionDefinition.cs`：arm memo、`superseded`、
  `outcome-unknown` 不重调；`LlmBiographyExtractor.cs`：未配置即不可用

建模假设：
- 预算按“段”计 token；硬段（指令 + 作者硬约束）先占预算且**永不裁剪**，放不下就整体失败；
- 秘密段落用 `Option String` 表达（`none` = 只给线索提示，不出现原文）；
- 未来正文按结构阅读位置比较，只有作者规划可读；
- 派生对模型的调用是 **at-most-once**：arm memo 先写者胜；武装之后可能 0 次调用
  （恢复已落盘的结果，或“结果未知”等待人工/重排裁决），绝不会第二次调用。

抽象掉：真实 tokenizer、字符串哈希、durable 存储与调度、HTTP 与 SSE。
-/
namespace LongeFormal.Novel.Context

/-- 段落角色：0 指令、1 作者硬约束、2 事实、3 正文、4 计划、5 未解析。 -/
structure Section where
  role : Nat
  tokens : Nat
  deriving DecidableEq, Repr

def isHard (s : Section) : Bool := s.role ≤ 1

def tokensOf (sections : List Section) : Nat :=
  (sections.map (fun s => s.tokens)).sum

def hardTokens (sections : List Section) : Nat :=
  tokensOf (sections.filter isHard)

/-- 编译状态：完整 / 降级（有缺口） / 预算不足（硬约束放不下）。 -/
inductive Status
  | complete
  | degraded
  | insufficientBudget
  deriving DecidableEq, Repr

/-- 前缀式预算裁剪：放不下就停在边界（不部分塞入半句）。 -/
def takeBudget : Nat → List Section → List Section
  | _, [] => []
  | b, s :: rest => if s.tokens ≤ b then s :: takeBudget (b - s.tokens) rest else []

/-- 编译信号：缺口（覆盖/未解析/过期）与预算截断是两个独立事实，不能靠“软段非空”推断。 -/
structure Signals where
  hasGaps : Bool
  truncated : Bool
  hardTokens : Nat
  softTokens : Nat
  budget : Nat

/-- 编译裁决：硬段放不下 ⇒ 失败（硬段原样保留）；否则按预算并入软段，并按**显式信号**定状态。 -/
def compile (signals : Signals) : Status × Nat :=
  if signals.hardTokens > signals.budget then
    (Status.insufficientBudget, signals.hardTokens)
  else
    (if signals.hasGaps || signals.truncated then Status.degraded else Status.complete,
     signals.hardTokens + min (signals.budget - signals.hardTokens) signals.softTokens)

/-- 成功（非预算失败）时，输出总量不超过预算。 -/
theorem successful_compile_within_budget (signals : Signals)
    (h : signals.hardTokens ≤ signals.budget) :
    (compile signals).2 ≤ signals.budget ∧ (compile signals).1 ≠ Status.insufficientBudget := by
  have hnot : ¬ signals.hardTokens > signals.budget := Nat.not_lt.mpr h
  have hemitted : signals.hardTokens
      + min (signals.budget - signals.hardTokens) signals.softTokens ≤ signals.budget := by
    have hmin : min (signals.budget - signals.hardTokens) signals.softTokens
        ≤ signals.budget - signals.hardTokens := Nat.min_le_left _ _
    omega
  cases hg : signals.hasGaps <;> cases ht : signals.truncated <;>
    simp [compile, hnot, hg, ht, hemitted]

/-- 硬段放不下：状态是显式预算失败，且输出正是完整硬段（大于预算，绝不静默裁掉）。 -/
theorem insufficient_budget_keeps_hard (signals : Signals)
    (h : signals.hardTokens > signals.budget) :
    (compile signals).1 = Status.insufficientBudget
      ∧ (compile signals).2 = signals.hardTokens
      ∧ signals.budget < (compile signals).2 := by
  have hc : compile signals = (Status.insufficientBudget, signals.hardTokens) := by
    simp [compile, h]
  rw [hc]
  exact ⟨rfl, rfl, h⟩

/-- 有缺口 ⇒ 只能降级（不会被当成完整）。 -/
theorem gaps_degrade (signals : Signals) (h : signals.hasGaps = true) :
    (compile signals).1 ≠ Status.complete := by
  by_cases hbusy : signals.hardTokens > signals.budget
  · rw [(insufficient_budget_keeps_hard signals hbusy).1]
    simp
  · have hnot : ¬ signals.hardTokens > signals.budget := hbusy
    cases ht : signals.truncated <;> simp [compile, hnot, h, ht]

/-- 预算截断过软段 ⇒ 只能降级（“没看完”不能宣称完整）。 -/
theorem truncation_degrades (signals : Signals) (h : signals.truncated = true) :
    (compile signals).1 ≠ Status.complete := by
  by_cases hbusy : signals.hardTokens > signals.budget
  · rw [(insufficient_budget_keeps_hard signals hbusy).1]
    simp
  · have hnot : ¬ signals.hardTokens > signals.budget := hbusy
    cases hg : signals.hasGaps <;> simp [compile, hnot, hg, h]

/-- 既没有缺口、也没有截断、硬段放得下 ⇒ 完整；**软段非空本身不足以判降级**。 -/
theorem no_gaps_no_truncation_complete (signals : Signals)
    (hgaps : signals.hasGaps = false) (htrunc : signals.truncated = false)
    (hbudget : signals.hardTokens ≤ signals.budget) (_hsoft : 0 < signals.softTokens) :
    (compile signals).1 = Status.complete := by
  have hnot : ¬ signals.hardTokens > signals.budget := Nat.not_lt.mpr hbudget
  simp [compile, hnot, hgaps, htrunc]

/-- 反例（修复前的近似规则）：把“软段非空”当成降级，会把无缺口的包错标成不完整。 -/
def compileBySoftPresence (signals : Signals) : Status :=
  if signals.softTokens = 0 then Status.complete else Status.degraded

theorem soft_presence_rule_mislabels_complete (signals : Signals)
    (hsoft : 0 < signals.softTokens) (hgaps : signals.hasGaps = false)
    (htrunc : signals.truncated = false) (hbudget : signals.hardTokens ≤ signals.budget) :
    compileBySoftPresence signals ≠ (compile signals).1 := by
  have hreal : (compile signals).1 = Status.complete :=
    no_gaps_no_truncation_complete signals hgaps htrunc hbudget hsoft
  have hsoftNe : signals.softTokens ≠ 0 := Nat.ne_of_gt hsoft
  rw [hreal]
  simp [compileBySoftPresence, hsoftNe]

/-- 秘密渲染：线索级只给固定提示（`none`），全文许可才给原文。 -/
def renderObject (clueOnly : Bool) (objectText : String) : Option String :=
  if clueOnly then none else some objectText

theorem clue_only_never_leaks_object (objectText : String) :
    renderObject true objectText = none := by
  simp [renderObject]

theorem full_allowance_shows_object (objectText : String) :
    renderObject false objectText = some objectText := by
  simp [renderObject]

/-- 正文片段边界：目标场景之前（含）可读；只有作者规划（purpose = 0）能读未来。 -/
def excerptAllowed (purpose docPosition scenePosition : Nat) : Bool :=
  if docPosition ≤ scenePosition then true else purpose = 0

theorem draft_scene_excludes_future (docPosition scenePosition : Nat)
    (h : docPosition > scenePosition) :
    excerptAllowed 1 docPosition scenePosition = false := by
  simp [excerptAllowed, Nat.not_le.mpr h]

/-- 作者规划可以读未来正文（作为 Plan 段）。 -/
theorem author_planning_allows_future (docPosition scenePosition : Nat)
    (h : docPosition > scenePosition) :
    excerptAllowed 0 docPosition scenePosition = true := by
  simp [excerptAllowed, Nat.not_le.mpr h]

/-- 没有目标场景时，起草/审校一律不含正文片段。 -/
def searchBound (purpose : Nat) (hasScene : Bool) : Bool :=
  hasScene || purpose = 0

theorem drafts_without_scene_exclude_story_text :
    searchBound 1 false = false := by
  simp [searchBound]

/-- 派生任务的输入：固定修订 + 当前修订 + arm memo 的持有者。 -/
structure ProjectionJob where
  pinnedRevision : Nat
  currentRevision : Nat
  armedNonce : Option String

/-- 一次派生的裁决（可执行的外部动作）。 -/
inductive Step
  | callModel
  | publishOnly
  | superseded
  | outcomeUnknown
  deriving DecidableEq, Repr

/-- 派生裁决：修订变了就先停；arm memo 被别人持有就不重调。 -/
def projectionStep (job : ProjectionJob) (nonce : String) : Step :=
  if job.pinnedRevision ≠ job.currentRevision then Step.superseded
  else
    match job.armedNonce with
    | none => Step.callModel
    | some holder => if holder = nonce then Step.callModel else Step.outcomeUnknown

/-- 作者抢先编辑：派生直接 superseded，不调用模型、不发布。 -/
theorem superseded_never_calls_model (job : ProjectionJob) (nonce : String)
    (h : job.pinnedRevision ≠ job.currentRevision) :
    projectionStep job nonce = Step.superseded := by
  simp [projectionStep, h]

/-- 上一次运行已武装：本次不得重调（避免重复付费），而是显式“结果未知”。 -/
theorem armed_by_other_generation_does_not_rearm (job : ProjectionJob) (nonce holder : String)
    (hne : job.pinnedRevision = job.currentRevision) (h : job.armedNonce = some holder) (hholder : holder ≠ nonce) :
    projectionStep job nonce = Step.outcomeUnknown := by
  simp [projectionStep, hne, h, hholder]

/-- 首次运行可以武装并调用一次。 -/
theorem first_run_arms (job : ProjectionJob) (nonce : String)
    (hne : job.pinnedRevision = job.currentRevision) (h : job.armedNonce = none) :
    projectionStep job nonce = Step.callModel := by
  simp [projectionStep, hne, h]

/-- 未配置模型时不能假装已同步：状态只有 Unavailable。 -/
inductive ProjectionState
  | unavailable
  | idle
  | queued
  | stale
  | failed
  deriving DecidableEq, Repr

def stateFor (configured : Bool) (job : Option Step) : ProjectionState :=
  if !configured then ProjectionState.unavailable
  else
    match job with
    | none => ProjectionState.idle
    | some Step.superseded => ProjectionState.stale
    | some Step.outcomeUnknown => ProjectionState.failed
    | some _ => ProjectionState.queued

theorem unconfigured_is_unavailable (job : Option Step) :
    stateFor false job = ProjectionState.unavailable := by
  simp [stateFor]

theorem unknown_outcome_is_failed :
    stateFor true (some Step.outcomeUnknown) = ProjectionState.failed := by
  simp [stateFor]

theorem superseded_is_stale :
    stateFor true (some Step.superseded) = ProjectionState.stale := by
  simp [stateFor]


/-! ### 原文片段不得旁路结构化过滤 -/

/-- 一个正文块携带的断言 id 集合。 -/
structure ExcerptBlock where
  blockId : String
  claimIds : List String

/-- 放行的断言集合（三轴过滤之后）。 -/
def excerptSafe (block : ExcerptBlock) (admitted : List String) : Bool :=
  block.claimIds.all (fun id => admitted.contains id)

/-- 被过滤掉的断言所引用的块，不能又以原文片段的形式进包。 -/
theorem filtered_claim_blocks_excerpt (block : ExcerptBlock) (admitted : List String) (claimId : String)
    (hmem : claimId ∈ block.claimIds) (hblocked : claimId ∉ admitted) :
    excerptSafe block admitted = false := by
  unfold excerptSafe
  apply List.all_eq_false.mpr
  exact ⟨claimId, hmem, by simpa using hblocked⟩

/-- 块里没有“未放行断言”时仍可读（不过度排除）。 -/
theorem excerpt_allowed_without_blocked_claims (block : ExcerptBlock) (admitted : List String)
    (h : ∀ id ∈ block.claimIds, id ∈ admitted) :
    excerptSafe block admitted = true := by
  unfold excerptSafe
  exact List.all_eq_true.mpr (fun id hid => by simpa using h id hid)

/-! ### 缓存 key 必须覆盖完整请求 -/

/-- 影响产物的请求字段（三轴 + 预算 + 秘密许可）。 -/
structure RequestKey where
  purpose : Nat
  pov : String
  storyTime : String
  reveal : String
  budget : Nat
  allowances : List String

/-- packId 的抽象：把完整请求 + readset + extractor 版本当成 key 的编码（哈希假设单射）。 -/
def packKey (request : RequestKey) (readSet : List String) (extractorVersion : String) : RequestKey × List String × String :=
  (request, readSet, extractorVersion)

theorem pack_key_covers_allowances (a b : RequestKey) (read : List String) (version : String)
    (h : a.allowances ≠ b.allowances) :
    packKey a read version ≠ packKey b read version := by
  intro heq
  exact h (congrArg (fun key => key.1.allowances) heq)

theorem pack_key_covers_story_time (a b : RequestKey) (read : List String) (version : String)
    (h : a.storyTime ≠ b.storyTime) :
    packKey a read version ≠ packKey b read version := by
  intro heq
  exact h (congrArg (fun key => key.1.storyTime) heq)

theorem pack_key_covers_readset (request : RequestKey) (r1 r2 : List String) (version : String)
    (h : r1 ≠ r2) :
    packKey request r1 version ≠ packKey request r2 version := by
  intro heq
  exact h (congrArg (fun key => key.2.1) heq)

/-! ### 覆盖率必须精确到修订 -/

/-- 某个覆盖单元是否覆盖了目标修订：修订必须精确相等（更新的水位不能替代旧修订）。 -/
def coversRevision (coveredRevision targetRevision : Nat) : Bool :=
  coveredRevision = targetRevision

theorem newer_coverage_does_not_cover_old_revision (covered target : Nat) (h : covered ≠ target) :
    coversRevision covered target = false := by
  simp [coversRevision, h]

/-! ### 派生的 arm / result 恢复与失败关闭 -/

inductive RunStep
  | call
  | publish
  | unknown
  | failClosed
  deriving DecidableEq, Repr

/-- 一次派生运行的裁决：已武装先恢复结果；未武装且不可用则失败关闭（不留阻塞标记）。 -/
def decideRun (armed : Option String) (storedResult : Bool) (available : Bool) : RunStep :=
  match armed with
  | some _ => if storedResult then RunStep.publish else RunStep.unknown
  | none => if available then RunStep.call else RunStep.failClosed

/-- 结果已落盘：即使模型现在不可用，也必须恢复并发布，而不是重调或失败。 -/
theorem stored_result_is_published_without_call (holder : String) :
    decideRun (some holder) true false = RunStep.publish := by
  simp [decideRun]

theorem stored_result_published_when_available (holder : String) :
    decideRun (some holder) true true = RunStep.publish := by
  simp [decideRun]

/-- 已武装但结果没落盘：禁止重调（宁可报结果未知）。 -/
theorem missing_result_after_arm_is_unknown (holder : String) (available : Bool) :
    decideRun (some holder) false available = RunStep.unknown := by
  simp [decideRun]

/-- 未武装且不可用：失败关闭，不写阻塞标记（配置好后仍可重试）。 -/
theorem unavailable_without_arm_fails_closed :
    decideRun none false false = RunStep.failClosed := by
  simp [decideRun]

/-- 一次运行是否真的调用了模型。 -/
def callsModel (armed : Option String) (storedResult : Bool) (available : Bool) : Bool :=
  decide (decideRun armed storedResult available = RunStep.call)

/-- **至多一次**：arm 已被某个世代占用后，无论有没有结果、模型是否可用，后续运行都不再调用。 -/
theorem at_most_once_after_arm (holder : String) (storedResult available : Bool) :
    callsModel (some holder) storedResult available = false := by
  cases storedResult <;> simp [callsModel, decideRun]

/-- 只有“从未武装且可用”的运行会调用（每次派生任务最多一次）。 -/
theorem call_only_when_unarmed :
    callsModel none false true = true := by
  simp [callsModel, decideRun]

/-- 未武装且可用：唯一允许调用模型的路径。 -/
theorem only_armed_unset_calls_model :
    decideRun none false true = RunStep.call := by
  simp [decideRun]

/-- publish 阶段输入不可解析：失败关闭，绝不用缺省 scope 兜底写别人的书。 -/
def publishStep (inputParsed candidateParsed : Bool) : RunStep :=
  if !inputParsed || !candidateParsed then RunStep.failClosed
  else RunStep.publish

theorem corrupt_publish_input_fails_closed (candidateParsed : Bool) :
    publishStep false candidateParsed = RunStep.failClosed := by
  simp [publishStep]

theorem corrupt_publish_candidate_fails_closed :
    publishStep true false = RunStep.failClosed := by
  simp [publishStep]

theorem valid_publish_input_publishes :
    publishStep true true = RunStep.publish := by
  simp [publishStep]

/-! ### 派生文档不污染正文、不自激 -/

/-- 是否安排一次新的派生：只有“正文文档提交、且不是派生自己的产物、且不是派生文档”才安排。 -/
def shouldSchedule (isDocumentCommitted isDerivedProduct isDerivedDocument : Bool) : Bool :=
  isDocumentCommitted && !isDerivedProduct && !isDerivedDocument

theorem derived_product_does_not_reschedule :
    shouldSchedule true true false = false := by
  simp [shouldSchedule]

theorem derived_document_does_not_reschedule :
    shouldSchedule true false true = false := by
  simp [shouldSchedule]

theorem manuscript_commit_schedules :
    shouldSchedule true false false = true := by
  simp [shouldSchedule]


/-! ### 基线按钉住修订读取、设定/计划分段、边界取最严格、全来源读集、最终 patch 入 memo -/

/-- 作者基线：指针钉在某个修订上（与文档当前 head 分开）。 -/
structure Baseline where
  documentId : String
  pinnedRevision : Nat
  docHeadRevision : Nat

/-- 基线停在新稿之前时必须显式记账（缺口可见，不静默跟稿）。 -/
def baselineGap (baseline : Baseline) : Bool :=
  decide (baseline.pinnedRevision < baseline.docHeadRevision)

theorem baseline_behind_head_is_reported (baseline : Baseline)
    (h : baseline.pinnedRevision < baseline.docHeadRevision) :
    baselineGap baseline = true := by
  simp [baselineGap, h]

theorem baseline_at_head_has_no_gap (baseline : Baseline)
    (h : ¬ baseline.pinnedRevision < baseline.docHeadRevision) :
    baselineGap baseline = false := by
  simp [baselineGap, h]

/-- 设定/计划分段角色。 -/
inductive ExcerptRole
  | authorIntent
  | plan
  | fact
  deriving DecidableEq, Repr

def authorSectionRole (isFuture : Bool) : ExcerptRole :=
  if isFuture then ExcerptRole.plan else ExcerptRole.authorIntent

/-- 边界之后的作者计划只能作为 Plan，绝不能作为已发生的事实。 -/
theorem future_plan_is_not_a_fact (isFuture : Bool) (h : isFuture = true) :
    authorSectionRole isFuture ≠ ExcerptRole.fact := by
  simp [authorSectionRole, h]

theorem setting_is_author_intent (isFuture : Bool) (h : isFuture = false) :
    authorSectionRole isFuture = ExcerptRole.authorIntent := by
  simp [authorSectionRole, h]

/-! ### 阅读边界取最严格者；未知边界保守排除 -/

/-- 两个已知边界取更严格（更靠前）的那个。 -/
def stricter (left right : Nat) : Nat := min left right

theorem stricter_within_left (left right : Nat) : stricter left right ≤ left := by
  unfold stricter
  exact Nat.min_le_left left right

theorem stricter_within_right (left right : Nat) : stricter left right ≤ right := by
  unfold stricter
  exact Nat.min_le_right left right

/-- 只有一个边界时它就是边界；两个都有时取最小；都没有时才是“无边界”。 -/
def pickBoundary (scene reveal : Option Nat) : Option Nat :=
  match scene, reveal with
  | none, x => x
  | y, none => y
  | some y, some x => some (stricter y x)

theorem picked_boundary_is_not_later_than_scene (scene reveal : Option Nat) (chosen value : Nat)
    (hscene : scene = some value) (h : pickBoundary scene reveal = some chosen) :
    chosen ≤ value := by
  subst hscene
  cases reveal with
  | none =>
      simp [pickBoundary] at h
      omega
  | some r =>
      simp only [pickBoundary] at h
      cases h
      exact stricter_within_left value r

theorem picked_boundary_is_not_later_than_reveal (scene reveal : Option Nat) (chosen value : Nat)
    (hreveal : reveal = some value) (h : pickBoundary scene reveal = some chosen) :
    chosen ≤ value := by
  subst hreveal
  cases scene with
  | none =>
      simp [pickBoundary] at h
      omega
  | some s =>
      simp only [pickBoundary] at h
      cases h
      exact stricter_within_right s value

/-- 边界不可判定（节点不在结构里）、位置不可判定、超出边界：三种情况都不放正文片段。 -/
def storyExcerptAllowed (boundaryKnown positionKnown withinBoundary : Bool) : Bool :=
  boundaryKnown && positionKnown && withinBoundary

theorem unknown_boundary_excludes_story (positionKnown withinBoundary : Bool) :
    storyExcerptAllowed false positionKnown withinBoundary = false := by
  simp [storyExcerptAllowed]

theorem unknown_position_excludes_story (withinBoundary : Bool) :
    storyExcerptAllowed true false withinBoundary = false := by
  simp [storyExcerptAllowed]

theorem outside_boundary_excludes_story :
    storyExcerptAllowed true true false = false := by
  simp [storyExcerptAllowed]

theorem known_position_inside_boundary_is_allowed :
    storyExcerptAllowed true true true = true := by
  simp [storyExcerptAllowed]

/-! ### 读集覆盖全部来源 -/

/-- readset 是否覆盖了断言的全部来源文档（任一来源改稿都要让包失效）。 -/
def readSetCovers (sources readSet : List String) : Bool :=
  sources.all (fun source => readSet.contains source)

theorem every_source_must_be_in_readset (sources readSet : List String) (source : String)
    (hmem : source ∈ sources) (hmissing : source ∉ readSet) :
    readSetCovers sources readSet = false := by
  unfold readSetCovers
  apply List.all_eq_false.mpr
  exact ⟨source, hmem, by simpa using hmissing⟩

theorem readset_with_all_sources_is_complete (sources readSet : List String)
    (h : ∀ source ∈ sources, source ∈ readSet) :
    readSetCovers sources readSet = true := by
  unfold readSetCovers
  exact List.all_eq_true.mpr (fun source hmem => by simpa using h source hmem)

/-! ### result memo 必须携带最终 patch -/

/-- 最终补全：未送出/截断的块并入 pending（已在 pending 里的不重复）。 -/
def finalizePending (pending extra : List String) : List String :=
  pending ++ extra.filter (fun block => !pending.contains block)

/-- 超出上限/被截断的块一定出现在最终 pending 里（不会因为写 memo 的时机而丢）。 -/
theorem oversize_blocks_stay_pending (pending extra : List String) (block : String)
    (hmem : block ∈ extra) :
    block ∈ finalizePending pending extra := by
  unfold finalizePending
  by_cases h : pending.contains block
  · have hmemPending : block ∈ pending := by simpa using h
    exact List.mem_append_left _ hmemPending
  · have hnotMem : ¬ block ∈ pending := by simpa using h
    apply List.mem_append_right
    exact List.mem_filter.mpr ⟨hmem, by simpa using hnotMem⟩

/-- result memo 的写入/恢复：写入发生在补全之后，恢复原样返回。 -/
structure ResultMemo where
  finalizedPending : List String

def writeResultMemo (patchPending : List String) : ResultMemo :=
  { finalizedPending := patchPending }

def recoverResultMemo (memo : ResultMemo) : List String :=
  memo.finalizedPending

/-- 正常路径与恢复路径拿到同一份 pending（恢复不会退化成正本的子集）。 -/
theorem recovery_returns_finalized_pending (patchPending : List String) :
    recoverResultMemo (writeResultMemo patchPending) = patchPending := rfl

/-- 写入的必须是补全后的集合：恢复结果一定包含全部超限块。 -/
theorem recovered_pending_contains_oversize (pending extra : List String) :
    recoverResultMemo (writeResultMemo (finalizePending pending extra))
      = finalizePending pending extra := rfl


/-! ### 读依赖合同：head 级依赖与作者基线依赖必须分开 -/

/-- 提交时交给 core 的读依赖：head 级（当前修订）+ 作者基线指针（钉住修订）。 -/
structure PackReadSet where
  headDeps : List (String × Nat)
  baseline : Option (String × Nat)

/-- core 对 head 级依赖的校验：每条依赖都必须等于该文档当前修订。 -/
def headDepsMatch (headRevision : String → Nat) (deps : List (String × Nat)) : Bool :=
  deps.all (fun entry => decide (headRevision entry.1 = entry.2))

/-- 提交门禁：head 级依赖全部匹配 + 基线指针未变。 -/
def commitGate (headRevision : String → Nat) (deps : List (String × Nat))
    (expectedPointer currentPointer : Option (String × Nat)) : Bool :=
  headDepsMatch headRevision deps && decide (expectedPointer = currentPointer)

/-- 反例（修复前的形状）：把钉在 r1 的基线塞进 head 级依赖，文档 head=r2 时必然判 stale。 -/
theorem pinned_baseline_in_head_deps_fails (headRevision : String → Nat) (doc : String)
    (rev cur : Nat) (hcur : headRevision doc = cur) (hne : rev ≠ cur) :
    headDepsMatch headRevision [(doc, rev)] = false := by
  have hne' : ¬ headRevision doc = rev := by
    rw [hcur]
    exact fun h => hne h.symm
  simp [headDepsMatch, hne']

/-- 修复后：基线不进 head 级依赖，head 级校验与基线钉在哪个修订无关。 -/
theorem baseline_outside_head_deps_keeps_head_check (headRevision : String → Nat)
    (deps : List (String × Nat)) (baseline : Option (String × Nat))
    (h : headDepsMatch headRevision deps = true) :
    commitGate headRevision deps baseline baseline = true := by
  simp [commitGate, h]

/-- head 级依赖不匹配（例如目标文档已改稿）：提交被拒。 -/
theorem head_dependency_mismatch_blocks (headRevision : String → Nat) (deps : List (String × Nat))
    (expected current : Option (String × Nat))
    (h : headDepsMatch headRevision deps = false) :
    commitGate headRevision deps expected current = false := by
  simp [commitGate, h]

/-- 基线指针改指（即使基线文档本身没改）：基于旧基线的提交被拒。 -/
theorem pointer_change_blocks (headRevision : String → Nat) (deps : List (String × Nat))
    (expected current : Option (String × Nat)) (hne : expected ≠ current) :
    commitGate headRevision deps expected current = false := by
  simp [commitGate, hne]

/-- 包的读依赖合同同时携带两部分：消费者直接用同一份合同，不需要自己再拼。 -/
def packContract (readSet : PackReadSet) : List (String × Nat) × Option (String × Nat) :=
  (readSet.headDeps, readSet.baseline)

theorem pack_contract_carries_baseline (readSet : PackReadSet) :
    (packContract readSet).2 = readSet.baseline := rfl

theorem pack_contract_carries_head_deps (readSet : PackReadSet) :
    (packContract readSet).1 = readSet.headDeps := rfl


/-! ### 外部调用失败的三种结局：确定拒绝 / 请求前不可用 / 结果未知 -/

/-- 调用失败的分类。 -/
inductive CallFailure
  | definiteReject
  | preRequestUnavailable
  | outcomeUnknown
  deriving DecidableEq, Repr

/-- provider 失败码分类：只有明确 4xx 拒绝与请求前不可用才算“非未知”，其余一律 unknown。 -/
def classifyFailure (code : Nat) : CallFailure :=
  if code = 0 ∨ code = 1 ∨ code = 2 then CallFailure.definiteReject        -- invalid-request / unsupported / context-window
  else if code = 3 ∨ code = 4 ∨ code = 5 then CallFailure.preRequestUnavailable  -- auth / quota / rate-limit
  else CallFailure.outcomeUnknown                                          -- timeout / transport / stream-closed / 5xx / 未分类

theorem transport_is_outcome_unknown (transport : Nat) (h : transport ≠ 0) (h2 : transport ≠ 1)
    (h3 : transport ≠ 2) (h4 : transport ≠ 3) (h5 : transport ≠ 4) (h6 : transport ≠ 5) :
    classifyFailure transport = CallFailure.outcomeUnknown := by
  simp [classifyFailure, h, h2, h3, h4, h5, h6]

theorem definite_rejection_is_not_unknown :
    classifyFailure 0 ≠ CallFailure.outcomeUnknown := by
  simp [classifyFailure]

theorem auth_is_pre_request_unavailable :
    classifyFailure 3 = CallFailure.preRequestUnavailable := by
  simp [classifyFailure]

/-- RequestExtension 涵盖“请求扩展准备 / 字段合并 / **2xx acceptance 失败**”：最后一种可能已计费，
    没有“请求未发出”的证据就不能当确定失败，必须是结果未知。 -/
theorem request_extension_is_outcome_unknown (requestExtension : Nat)
    (h : requestExtension ≠ 0) (h2 : requestExtension ≠ 1) (h3 : requestExtension ≠ 2)
    (h4 : requestExtension ≠ 3) (h5 : requestExtension ≠ 4) (h6 : requestExtension ≠ 5) :
    classifyFailure requestExtension = CallFailure.outcomeUnknown := by
  simp [classifyFailure, h, h2, h3, h4, h5, h6]

/-- 结果未知不能报成“未配置/确定失败”：三者是不同结局。 -/
theorem unknown_is_not_unavailable :
    CallFailure.outcomeUnknown ≠ CallFailure.preRequestUnavailable := by
  simp

theorem unknown_is_not_definite_rejection :
    CallFailure.outcomeUnknown ≠ CallFailure.definiteReject := by
  simp

/-- 投影结局标签：恢复路径必须与首跑一致（unknown 不得降级成 failed）。 -/
def failureOutcomeLabel (failure : Option CallFailure) : String :=
  match failure with
  | none => "published"
  | some CallFailure.outcomeUnknown => "outcome-unknown"
  | some _ => "failed"

theorem recovery_preserves_unknown_label (failure : CallFailure) (h : failure = CallFailure.outcomeUnknown) :
    failureOutcomeLabel (some failure) = "outcome-unknown" := by
  subst h
  rfl

theorem definite_failure_label (failure : CallFailure) (h : failure ≠ CallFailure.outcomeUnknown) :
    failureOutcomeLabel (some failure) = "failed" := by
  cases failure <;> simp_all [failureOutcomeLabel]

/-- 结果未知的作业不允许被自动重排（不自动重试）。 -/
def autoRetry (failure : Option CallFailure) : Bool :=
  match failure with
  | some CallFailure.outcomeUnknown => false
  | some CallFailure.preRequestUnavailable => true
  | some CallFailure.definiteReject => false
  | none => false

theorem outcome_unknown_never_auto_retries :
    autoRetry (some CallFailure.outcomeUnknown) = false := by
  simp [autoRetry]

theorem definite_rejection_never_auto_retries :
    autoRetry (some CallFailure.definiteReject) = false := by
  simp [autoRetry]
/-! ### 派生水位：同一 (文档, extractor) 键上只能前进

C# 锚点：
- `extensions/longe-plugin-novel-core/LocalNovelStore.Archive.cs`：`PlanDerived` 对
  `Coverage.InputRevisions` 的闸门（每个声明输入修订必须**同时**等于快照固定修订与分支 head 修订，
  否则整批 `StaleRevision`），以及水位写入
  `covered = written ? max(写入后修订, 声明修订) : 声明修订`；
- `extensions/longe-plugin-novel-core/LocalNovelStore.cs`：`branch.Watermarks[key] = …` 以
  `(DocumentId, ExtractorVersion)` 为键**整条覆盖**（last-write-wins），键里没有分支修订、也没有章号。

建模假设 / 抽象：
- 状态投影到**单个键**上：不同键之间互不读写（覆盖按 key 独立，闸门按文档独立），
  所以单调性只能是逐键性质；跨 key / 跨 extractor 的代际不共享水位，本模型不声称它们可比。
- 文档修订在实现里由提交递增（`nextRevision = document.Revision + 1`，作者提交同理）；
  模型把它当作 `rev` 的转移，不建模并发事务交错，也不建模崩溃恢复（journal 原子性另有模块）。
- `writesSelf = true` 表示本事务自己写了这篇文档的 AI 区块；真实规则把覆盖修订抬到**写入后**修订，
  因为 AI 区产物不是下一轮的输入。
- 水位记的是"覆盖到哪个修订"，与"章节顺序/最大章号"无关：模型里根本没有章号，也就没有
  "用最大章号冒充覆盖"的余地。
-/

/-- 单个 (文档, extractor) 键上的水位状态：文档当前修订 + 已覆盖修订（`none` = 尚无水位）。 -/
structure WatermarkState where
  /-- 文档当前修订（提交单调递增，从 1 起）。 -/
  rev : Nat
  /-- 已覆盖修订；`none` 表示这个键还没有任何水位。 -/
  completed : Option Nat
  deriving DecidableEq, Repr

/-- 一次派生发布在该键上的两条输入事实。 -/
structure Publish where
  /-- `Coverage.InputRevisions[doc]` 声明的输入修订。 -/
  declared : Nat
  /-- 本事务是否写入了该文档的 AI 区块。 -/
  writesSelf : Bool
  deriving DecidableEq, Repr

/-- 输入闸门：声明输入修订必须等于文档当前修订（快照固定修订与 head 必须同时匹配）。 -/
def gated (s : WatermarkState) (p : Publish) : Bool := p.declared == s.rev

/-- 覆盖到的修订：本事务写过该文档就抬到写入后修订，否则就是声明的输入修订。 -/
def covered (s : WatermarkState) (p : Publish) : Nat :=
  if p.writesSelf then max (s.rev + 1) p.declared else p.declared

/-- 一次被接受的派生发布：文档修订推进，水位整条覆盖。闸门不满足时整批拒绝（`none`）。 -/
def step (s : WatermarkState) (p : Publish) : Option WatermarkState :=
  if p.declared = s.rev then
    some { rev := (if p.writesSelf then s.rev + 1 else s.rev), completed := some (covered s p) }
  else none

/-- 按顺序应用一串发布：任一步闸门失败即整批拒绝（真实实现返回同一条 Conflict）。 -/
def stepList : WatermarkState → List Publish → Option WatermarkState
  | s, [] => some s
  | s, p :: rest =>
      match step s p with
      | none => none
      | some s' => stepList s' rest

/-- 不变式：水位永远不超前于文档当前修订。 -/
def Within (s : WatermarkState) : Prop := ∀ c, s.completed = some c → c ≤ s.rev

theorem initial_state_within (rev : Nat) : Within { rev := rev, completed := none } := by
  intro c hc
  cases hc

/-- 闸门本身就是"同一输入代际"的定义：声明修订 = 当前修订。 -/
theorem gate_means_same_generation (s : WatermarkState) (p : Publish) (h : p.declared = s.rev) :
    gated s p = true := by
  simp [gated, h]

/-- 晚到（或提前）的输入的发布被整批拒绝，水位不动。 -/
theorem step_rejects_other_generation (s : WatermarkState) (p : Publish) (h : p.declared ≠ s.rev) :
    step s p = none := by
  simp [step, h]

/-- 自写文档：覆盖修订抬到写入后修订，而不是停在声明的输入修订。 -/
theorem self_write_covers_post_revision (s : WatermarkState) (p : Publish)
    (h : p.declared = s.rev) (hw : p.writesSelf = true) :
    covered s p = s.rev + 1 := by
  simp only [covered, hw, h, ite_true]
  exact Nat.max_eq_left (Nat.le_succ s.rev)

/-- 不自写：覆盖修订就是声明的输入修订（不能顺手多记一块）。 -/
theorem read_only_covers_declared (s : WatermarkState) (p : Publish) (hw : p.writesSelf = false) :
    covered s p = p.declared := by
  simp [covered, hw]

/-- 一次被接受的发布之后，水位仍不超前于修订。 -/
theorem step_preserves_within (s : WatermarkState) (p : Publish) (s' : WatermarkState)
    (h : step s p = some s') : Within s' := by
  by_cases hEq : p.declared = s.rev
  · simp only [step, hEq, ite_true, Option.some.injEq] at h
    subst h
    intro c hc
    simp only [covered] at hc
    injection hc with hc
    subst hc
    by_cases hw : p.writesSelf
    · simp only [hw]
      rw [hEq]
      exact Nat.max_le.mpr ⟨Nat.le_refl _, Nat.le_succ _⟩
    · simp only [hw]
      rw [hEq]
      exact Nat.le_refl _
  · simp [step, hEq] at h

/-- **水位单调**：同一键上下一次被接受的发布，覆盖修订不倒退。 -/
theorem step_watermark_monotone (s : WatermarkState) (p : Publish) (s' : WatermarkState) (c : Nat)
    (_hin : s.completed = some c) (hle : c ≤ s.rev) (h : step s p = some s') :
    ∃ c', s'.completed = some c' ∧ c ≤ c' := by
  by_cases hEq : p.declared = s.rev
  · simp only [step, hEq, ite_true, Option.some.injEq] at h
    subst h
    refine ⟨covered s p, rfl, ?_⟩
    simp only [covered]
    by_cases hw : p.writesSelf
    · simp only [hw]
      exact Nat.le_trans hle (Nat.le_trans (Nat.le_succ s.rev) (Nat.le_max_left _ _))
    · simp only [hw]
      rw [hEq]
      exact hle
  · simp [step, hEq] at h

/-- **同一输入代际内水位单调**（直接定理）：一串闸门全部通过的发布跑完后，
    覆盖修订不低于开跑时的覆盖修订。 -/
theorem watermark_monotone_in_generation (s : WatermarkState) (ps : List Publish)
    (s' : WatermarkState) :
    ∀ (c : Nat), s.completed = some c → c ≤ s.rev → stepList s ps = some s' →
      ∃ c', s'.completed = some c' ∧ c ≤ c' := by
  induction ps generalizing s with
  | nil =>
      intro c hin hle h
      simp [stepList] at h
      subst h
      exact ⟨c, hin, Nat.le_refl c⟩
  | cons p rest ih =>
      intro c hin hle h
      simp only [stepList] at h
      cases hs : step s p with
      | none => simp [hs] at h
      | some s1 =>
          simp only [hs] at h
          obtain ⟨c1, hc1, hc1le⟩ := step_watermark_monotone s p s1 c hin hle hs
          have hwithin := step_preserves_within s p s1 hs
          obtain ⟨c2, hc2, hc2le⟩ := ih s1 c1 hc1 (hwithin c1 hc1) h
          exact ⟨c2, hc2, Nat.le_trans hc1le hc2le⟩

/-- 朴素规则（无闸门，直接把声明修订记成水位）：迟到派生会把水位**退回**。 -/
def legacyStep (s : WatermarkState) (p : Publish) : WatermarkState :=
  { rev := (if p.writesSelf then s.rev + 1 else s.rev), completed := some p.declared }

/-- 反例：head 与水位都已到修订 5，一条声明修订 3 的迟到派生在朴素规则下把水位退回 3。 -/
theorem legacy_watermark_regresses :
    (legacyStep { rev := 5, completed := some 5 } { declared := 3, writesSelf := false }).completed
      = some 3 := by
  decide

/-- 真实规则拒绝同一条迟到派生，因此不存在这种倒退。 -/
theorem gated_rejects_the_late_publish :
    step { rev := 5, completed := some 5 } { declared := 3, writesSelf := false } = none := by
  decide

/-- 倒退只可能来自"跨代际"的输入：声明修订小于当前修订时没有任何被接受的发布。 -/
theorem regression_requires_cross_generation (s : WatermarkState) (p : Publish) (s' : WatermarkState)
    (hlt : p.declared < s.rev) : step s p ≠ some s' := by
  have hne : p.declared ≠ s.rev := Nat.ne_of_lt hlt
  intro h
  rw [step_rejects_other_generation s p hne] at h
  exact nomatch h

end LongeFormal.Novel.Context
