/-
Worker R-7 · R-3 · R-12 · D-88 · D-90 (Q3, Q4). Session-level monotonic sensitivity watermark
(taint gate), fail-closed missing/invalid tool tag handling, propagation across turns/forks/compaction/
saved memory, per-actual-source egress re-checking, alias minimum-level aggregation, high-sensitivity
memory injection filtering, and server-side independent cold review watermark enforcement.

实现到模型的映射表

| 实现（规划中 `Longe.Worker` 敏感水位与出域门禁模块，依据 `semantics/worker/03-rules.md`） | 模型 |
| --- | --- |
| R-7 §2 企业 MCP 工具返回密级分类与缺失/非法兜底（`WorkerTaintDecisions.ClassifyToolOutput`） | `classifyToolOutput` |
| R-7 §3 会话敏感水位单调摄入（`WorkerTaintDecisions.SessionIngest`） | `sessionIngest` |
| R-7 §3 新回合起始水位计算（`WorkerTaintDecisions.TurnStartLevel`） | `turnStartLevel` |
| R-7 §3 分叉 / 压缩摘要 / 保存个人记忆水位继承 | `forkLevel`、`compactSummaryLevel`、`savedMemoryLevel` |
| R-7 §4 高敏记忆注入过滤（`WorkerTaintDecisions.MemoryInjectable`） | `memoryInjectable` |
| R-7 §1 逻辑模型别名底层实际来源最低出域级别聚合（`WorkerTaintDecisions.AliasEffectiveLevel`） | `aliasEffectiveLevel` |
| R-7 §4 / R-12 按当前实际来源重判出域门禁（`WorkerTaintDecisions.CanEgress`） | `canEgress` |
| R-3 §4 / D-90 Q3 服务端独立冷复核模型水位约束（`WorkerTaintDecisions.CanColdReview`） | `canColdReview` |

方向前提

* 外部假设（R-7）：企业预置 MCP 不会把高敏业务结果主动误标为合法低密级标签；注册企业 MCP 工具时必填默认密级由工具注册校验单测（A-11）覆盖。
* 模型假定运行时在每次实际外发前（含重试与智能路由切换底层来源后）都调用 `canEgress` 并传入本次真实来源的出域等级，以及员工 BYOK / 外部个人 MCP 固定按最低出域档位（`l0Public` / `isExternalPersonalMcp = true`）传入，由路由与 MCP 网关集成测试（A-10、A-11、A-17）覆盖。
* 记忆注入被跳过时向用户提示「少带了几条」、以及冷复核材料包剥离主会话历史与个人记忆，由集成测试（A-6）覆盖。
-/
namespace Formal.WorkerTaint

/-- Worker R-7. Four-tier data sensitivity / egress trust scale:
`l0Public` (0, external-byok / external personal MCP ceiling) < `l1Internal` (1) <
`l2Confidential` (2) < `l3Secret` (3, restricted / internal-only). -/
inductive SensLevel where
  | l0Public
  | l1Internal
  | l2Confidential
  | l3Secret
  deriving DecidableEq

/-- Numeric rank of a sensitivity level (0..3). -/
def SensLevel.rank : SensLevel → Nat
  | .l0Public => 0
  | .l1Internal => 1
  | .l2Confidential => 2
  | .l3Secret => 3

/-- Ordering predicate on sensitivity levels: `le a b` iff `a.rank ≤ b.rank`. -/
def SensLevel.le (a b : SensLevel) : Prop := a.rank ≤ b.rank

/-- Higher of two sensitivity levels. -/
def maxLevel (a b : SensLevel) : SensLevel :=
  if b.rank ≤ a.rank then a else b

/-- Lower of two sensitivity levels. -/
def minLevel (a b : SensLevel) : SensLevel :=
  if a.rank ≤ b.rank then a else b

/-- Worker R-7 §2. Classify an enterprise MCP tool output.
If the runtime sensitivity tag is missing (`none`) or unrecognized/invalid (`tagValid = false`),
fail closed to `.l3Secret` (highest restricted level).
Otherwise take `maxLevel declaredDefault tag` so a runtime tag can escalate but never downgrade
below the tool's declared default sensitivity. -/
def classifyToolOutput
    (declaredDefault : SensLevel)
    (runtimeTag : Option SensLevel)
    (tagValid : Bool) : SensLevel :=
  match tagValid, runtimeTag with
  | true, some tag => maxLevel declaredDefault tag
  | _, _ => .l3Secret

/-- Worker R-7 §3. Monotonic session watermark update on ingesting new content. -/
def sessionIngest (current incoming : SensLevel) : SensLevel :=
  maxLevel current incoming

/-- Worker R-7 §3. Fold monotonic session watermark over a sequence of ingested items. -/
def ingestAll (initial : SensLevel) (items : List SensLevel) : SensLevel :=
  items.foldl sessionIngest initial

/-- Worker R-7 §3. New turn starting watermark = max of session history watermark,
highest injected memory watermark, and attachment sensitivity level. -/
def turnStartLevel
    (sessionLevel maxInjectedMemoryLevel maxAttachmentLevel : SensLevel) : SensLevel :=
  maxLevel sessionLevel (maxLevel maxInjectedMemoryLevel maxAttachmentLevel)

/-- Worker R-7 §3. Forked session inherits parent session watermark verbatim. -/
def forkLevel (parentLevel : SensLevel) : SensLevel := parentLevel

/-- Worker R-7 §3. Compaction summary inherits session watermark verbatim. -/
def compactSummaryLevel (sessionLevel : SensLevel) : SensLevel := sessionLevel

/-- Worker R-7 §3, R-3 §2. Saved personal memory inherits the session watermark at save time. -/
def savedMemoryLevel (sessionLevel : SensLevel) : SensLevel := sessionLevel

/-- Worker R-7 §4. A personal memory entry is injectable iff its sensitivity watermark does not
exceed the target model's maximum allowed egress level. -/
def memoryInjectable (memLevel targetModelMaxLevel : SensLevel) : Bool :=
  decide (memLevel.rank ≤ targetModelMaxLevel.rank)

/-- Worker R-7 §1. Logical model alias effective egress level is the minimum over all its
underlying actual sources (`none` if empty). Administrators cannot override upward. -/
def aliasEffectiveLevel : List SensLevel → Option SensLevel
  | [] => none
  | x :: xs => some (xs.foldl minLevel x)

/-- Worker R-7 §4, R-12. Egress gate re-evaluated before every actual model call (including retries
and smart-router failovers) and before every external MCP call.
External personal MCPs are forced to the lowest trust tier (`l0Public`), regardless of any nominal
label; all other sources require `turnLevel.rank ≤ actualSourceMaxLevel.rank`. -/
def canEgress
    (turnLevel actualSourceMaxLevel : SensLevel)
    (isExternalPersonalMcp : Bool) : Bool :=
  let effectiveMax := if isExternalPersonalMcp then .l0Public else actualSourceMaxLevel
  decide (turnLevel.rank ≤ effectiveMax.rank)

/-- Worker R-3 §4, R-7, D-90 Q3. Server-side independent cold review strips chat history and
personal memory, and its chosen review model must satisfy the current session's sensitivity watermark. -/
def canColdReview (sessionLevel reviewModelMaxLevel : SensLevel) : Bool :=
  canEgress sessionLevel reviewModelMaxLevel false

/-- Exact rank of `maxLevel`. -/
theorem maxLevel_rank (a b : SensLevel) :
    (maxLevel a b).rank = max a.rank b.rank := by
  cases a <;> cases b <;> rfl

/-- Exact rank of `minLevel`. -/
theorem minLevel_rank (a b : SensLevel) :
    (minLevel a b).rank = min a.rank b.rank := by
  cases a <;> cases b <;> rfl

/-- Worker R-7 §2. Missing or invalid runtime sensitivity tag always fails closed to `.l3Secret`. -/
theorem missing_or_invalid_tag_fails_closed_secret
    (declaredDefault : SensLevel) (runtimeTag : Option SensLevel) (tagValid : Bool)
    (h : tagValid = false ∨ runtimeTag = none) :
    classifyToolOutput declaredDefault runtimeTag tagValid = .l3Secret := by
  cases h with
  | inl hInv => simp [classifyToolOutput, hInv]
  | inr hNone => cases tagValid <;> simp [classifyToolOutput, hNone]

/-- Worker R-7 §2. Classified tool output is never below the tool's declared default sensitivity. -/
theorem classify_tool_output_at_least_default
    (declaredDefault : SensLevel) (runtimeTag : Option SensLevel) (tagValid : Bool) :
    SensLevel.le declaredDefault (classifyToolOutput declaredDefault runtimeTag tagValid) := by
  cases tagValid with
  | false =>
    cases declaredDefault <;> simp [classifyToolOutput, SensLevel.le, SensLevel.rank]
  | true =>
    cases runtimeTag with
    | none =>
      cases declaredDefault <;> simp [classifyToolOutput, SensLevel.le, SensLevel.rank]
    | some tag =>
      simp only [classifyToolOutput, SensLevel.le, maxLevel_rank]
      omega

/-- Worker R-7 §3. Single session ingest is monotonic in both current watermark and incoming item. -/
theorem session_ingest_monotone (current incoming : SensLevel) :
    SensLevel.le current (sessionIngest current incoming) ∧
    SensLevel.le incoming (sessionIngest current incoming) := by
  simp only [sessionIngest, SensLevel.le, maxLevel_rank]
  omega

/-- Worker R-7 §3. Appending any sequence of items (including low-sensitivity tool outputs,
model responses, or skill prompts) never lowers the session watermark. -/
theorem session_ingest_all_monotone (initial : SensLevel) (items : List SensLevel) :
    SensLevel.le initial (ingestAll initial items) := by
  induction items generalizing initial with
  | nil =>
    simp [ingestAll, SensLevel.le]
  | cons x xs ih =>
    simp only [ingestAll, List.foldl_cons]
    have hStep : SensLevel.le initial (sessionIngest initial x) := (session_ingest_monotone initial x).1
    have hRest : SensLevel.le (sessionIngest initial x) (ingestAll (sessionIngest initial x) xs) :=
      ih (sessionIngest initial x)
    exact Nat.le_trans hStep hRest

/-- Worker R-7 §3. Turn start level is at least the session watermark, injected memory watermark,
and attachment sensitivity level. -/
theorem turn_start_at_least_session_and_inputs
    (sessionLevel maxInjectedMemoryLevel maxAttachmentLevel : SensLevel) :
    SensLevel.le sessionLevel (turnStartLevel sessionLevel maxInjectedMemoryLevel maxAttachmentLevel) ∧
    SensLevel.le maxInjectedMemoryLevel (turnStartLevel sessionLevel maxInjectedMemoryLevel maxAttachmentLevel) ∧
    SensLevel.le maxAttachmentLevel (turnStartLevel sessionLevel maxInjectedMemoryLevel maxAttachmentLevel) := by
  simp only [turnStartLevel, SensLevel.le, maxLevel_rank]
  omega

/-- Worker R-7 §4, R-12. Any non-public sensitivity level is unconditionally blocked from
egressing to an external personal MCP, regardless of any nominal source tier. -/
theorem high_sens_blocks_external_personal_mcp
    (turnLevel actualSourceMaxLevel : SensLevel)
    (hNonPublic : turnLevel ≠ .l0Public) :
    canEgress turnLevel actualSourceMaxLevel true = false := by
  cases turnLevel <;> simp [canEgress, SensLevel.rank] at hNonPublic ⊢

/-- Worker R-7 §3–§4. Once high-sensitivity data is ingested in any prior turn, even after
arbitrary subsequent low-sensitivity appends, session fork, compaction summary, and starting a new turn,
egress to any lower-trust actual model source (including after router failover) is blocked. -/
theorem high_sens_blocks_lower_actual_source_even_after_fork_and_compact
    (init high : SensLevel) (more : List SensLevel)
    (mem attach actualSource : SensLevel) (isExt : Bool)
    (hLow : actualSource.rank < high.rank) :
    let afterIngest := ingestAll (sessionIngest init high) more
    let afterForkCompact := compactSummaryLevel (forkLevel afterIngest)
    let nextTurn := turnStartLevel afterForkCompact mem attach
    canEgress nextTurn actualSource isExt = false := by
  dsimp only
  have h1 : high.rank ≤ (sessionIngest init high).rank := (session_ingest_monotone init high).2
  have h2 : (sessionIngest init high).rank ≤ (ingestAll (sessionIngest init high) more).rank :=
    session_ingest_all_monotone (sessionIngest init high) more
  have h3 : (ingestAll (sessionIngest init high) more).rank ≤
      (turnStartLevel (compactSummaryLevel (forkLevel (ingestAll (sessionIngest init high) more))) mem attach).rank := by
    simpa [forkLevel, compactSummaryLevel] using
      (turn_start_at_least_session_and_inputs (ingestAll (sessionIngest init high) more) mem attach).1
  have hHigh : high.rank ≤
      (turnStartLevel (compactSummaryLevel (forkLevel (ingestAll (sessionIngest init high) more))) mem attach).rank :=
    Nat.le_trans h1 (Nat.le_trans h2 h3)
  cases isExt
  · simp only [canEgress, Bool.false_eq_true, ↓reduceIte, decide_eq_false_iff_not]
    omega
  · apply high_sens_blocks_external_personal_mcp
    intro hEq
    rw [hEq] at hHigh
    change high.rank ≤ 0 at hHigh
    omega

/-- Worker R-7 §4. Personal memory above the target model's egress tier is never injected. -/
theorem memory_above_model_level_never_injected
    (memLevel targetModelMaxLevel : SensLevel)
    (hAbove : targetModelMaxLevel.rank < memLevel.rank) :
    memoryInjectable memLevel targetModelMaxLevel = false := by
  simp only [memoryInjectable, decide_eq_false_iff_not]
  omega

/-- Worker R-7 §3–§4, R-3 §2. Memory saved from a high-sensitivity session inherits the session
watermark and is never injected into a lower-trust target model. -/
theorem saved_memory_above_model_level_never_injected
    (sessionLevel targetModelMaxLevel : SensLevel)
    (hAbove : targetModelMaxLevel.rank < sessionLevel.rank) :
    memoryInjectable (savedMemoryLevel sessionLevel) targetModelMaxLevel = false := by
  exact memory_above_model_level_never_injected sessionLevel targetModelMaxLevel hAbove

/-- Helper for `alias_level_le_every_source`: folding `minLevel` produces a level `≤ acc` and `≤` every element. -/
theorem foldl_minLevel_le_init_and_mem (acc : SensLevel) (xs : List SensLevel) :
    SensLevel.le (xs.foldl minLevel acc) acc ∧
    ∀ s, s ∈ xs → SensLevel.le (xs.foldl minLevel acc) s := by
  induction xs generalizing acc with
  | nil =>
    exact ⟨Nat.le_refl _, fun _ h => nomatch h⟩
  | cons y ys ih =>
    simp only [List.foldl_cons]
    have hSub := ih (minLevel acc y)
    have hMinAcc : (minLevel acc y).rank ≤ acc.rank := by rw [minLevel_rank]; omega
    have hMinY : (minLevel acc y).rank ≤ y.rank := by rw [minLevel_rank]; omega
    constructor
    · exact Nat.le_trans hSub.1 hMinAcc
    · intro s hs
      cases hs with
      | head => exact Nat.le_trans hSub.1 hMinY
      | tail _ hTail => exact hSub.2 s hTail

/-- Worker R-7 §1. An alias's effective egress level is at most the level of every underlying source. -/
theorem alias_level_le_every_source
    (sourceLevels : List SensLevel) (eff s : SensLevel)
    (hEff : aliasEffectiveLevel sourceLevels = some eff)
    (hMem : s ∈ sourceLevels) :
    SensLevel.le eff s := by
  cases sourceLevels with
  | nil => cases hMem
  | cons x xs =>
    simp only [aliasEffectiveLevel, Option.some.injEq] at hEff
    subst hEff
    have hFold := foldl_minLevel_le_init_and_mem x xs
    cases hMem with
    | head => exact hFold.1
    | tail _ hTail => exact hFold.2 s hTail

/-- Worker R-3 §4, R-7, D-90 Q3. Server-side independent cold review respects the current
session watermark and rejects any review model whose egress level is below the session watermark. -/
theorem cold_review_respects_session_watermark
    (sessionLevel reviewModelMaxLevel : SensLevel)
    (hLow : reviewModelMaxLevel.rank < sessionLevel.rank) :
    canColdReview sessionLevel reviewModelMaxLevel = false := by
  simp only [canColdReview, canEgress, Bool.false_eq_true, ↓reduceIte, decide_eq_false_iff_not]
  omega

end Formal.WorkerTaint
