/-
Worker R-4 · R-5 · D-88 · D-90 (Q2). Server configuration revision semantics: stale catalog rejection,
in-flight text revision freeze, monotonic boundary tightening (effective = stricter of accepted and live),
and pre-publish fixed-header budget trial across all allowed model aliases.

实现到模型的映射表

| 实现（规划中 `Longe.Worker` 配置与发布门禁模块，依据 `semantics/worker/03-rules.md`） | 模型 |
| --- | --- |
| R-4 §3 显式技能目录修订与摘要提交准入（`WorkerConfigDecisions.CheckSubmit`） | `checkSubmit` |
| R-4 §1 在途回合文案修订冻结（`WorkerConfigDecisions.EffectiveTextRev`） | `effectiveTextRev` |
| R-4 §2 在途回合与活跃会话边界只减不增（`WorkerConfigDecisions.EffectiveBoundary`） | `effectiveBoundary` |
| R-5 单模型窗口固定头容量预算检查（`WorkerConfigDecisions.CheckFixedHeaderBudget`） | `checkFixedHeaderBudget` |
| R-5 Profile 发布前逐别名最小窗口试算（`WorkerConfigDecisions.CheckProfilePublish`） | `checkProfilePublish` |

方向前提

* 模型假定配置发布与回滚单调递增 `CatalogRev` 与 `TextRev`（回滚生成新修订号而非复用已失效修订号），不改写已结束回合的历史日志，由持久化仓储单测（A-7、A-8）覆盖。
* 被 `checkSubmit` 拒绝的请求必须原样保留用户草稿且不创建新回合，由集成测试（A-8）覆盖。
* `sourceEgressCap` 以非负整数编码出域信任等级上限（数值越低越严格，与 `WorkerTaint.SensLevel.rank` 同序）；数值与实际来源级别的映射由集成测试（A-7、A-10）覆盖。
* 固定头字节计算采用 UTF-8 字节长度且不含可覆写第 0 层底座的校验，具体字节统计与第 0 层防删改检查由提示词装配单测（A-7）覆盖。
-/
namespace Formal.WorkerConfig

/-- Worker R-4 §3. Admission decision for a turn submission referencing a skill catalog revision. -/
inductive SubmitDecision where
  | accept
  | rejectStaleCatalog
  | rejectDigestMismatch
  deriving DecidableEq

/-- Worker R-4 §3. Skill catalog submit admission check.
Rejects whenever the submitted catalog revision differs from the current revision,
or when the referenced skill identifier/content digest does not match the active catalog. -/
def checkSubmit (submittedCatalogRev currentCatalogRev : Nat) (digestMatch : Bool) : SubmitDecision :=
  if submittedCatalogRev ≠ currentCatalogRev then .rejectStaleCatalog
  else if !digestMatch then .rejectDigestMismatch
  else .accept

/-- Worker R-4 §2, D-90 Q2. "What is allowed / boundary" policy evaluated before every outbound
model, tool, or cross-client operation. Tightening applies immediately; widening never expands
an already-accepted in-flight turn. -/
structure BoundaryPolicy where
  toolAllowed : Bool
  providerEnabled : Bool
  sourceEgressCap : Nat
  crossClientSessionRead : Bool
  personalMcpEnabled : Bool
  deriving DecidableEq

/-- Partial order on boundary policies: `le a b` means `a` is at least as strict as `b`. -/
def BoundaryPolicy.le (a b : BoundaryPolicy) : Prop :=
  (a.toolAllowed = true → b.toolAllowed = true) ∧
  (a.providerEnabled = true → b.providerEnabled = true) ∧
  a.sourceEgressCap ≤ b.sourceEgressCap ∧
  (a.crossClientSessionRead = true → b.crossClientSessionRead = true) ∧
  (a.personalMcpEnabled = true → b.personalMcpEnabled = true)

/-- Worker R-4 §1–§2. State frozen when a turn is accepted. -/
structure InFlightTurn where
  acceptedTextRev : Nat
  acceptedBoundary : BoundaryPolicy
  deriving DecidableEq

/-- Worker R-4 §1–§2. Current live server configuration revision. -/
structure LiveConfig where
  currentTextRev : Nat
  currentBoundary : BoundaryPolicy
  deriving DecidableEq

/-- Worker R-4 §1. "How to say" configuration (Layer 1 System Prompt and skill text) stays
strictly frozen at the revision recorded when the turn was accepted. -/
def effectiveTextRev (turn : InFlightTurn) (_live : LiveConfig) : Nat :=
  turn.acceptedTextRev

/-- Worker R-4 §2. Effective boundary for an in-flight turn is the pointwise stricter
(meet) of the accepted boundary and the current live boundary. -/
def effectiveBoundary (accepted current : BoundaryPolicy) : BoundaryPolicy :=
  { toolAllowed := accepted.toolAllowed && current.toolAllowed
    providerEnabled := accepted.providerEnabled && current.providerEnabled
    sourceEgressCap := min accepted.sourceEgressCap current.sourceEgressCap
    crossClientSessionRead := accepted.crossClientSessionRead && current.crossClientSessionRead
    personalMcpEnabled := accepted.personalMcpEnabled && current.personalMcpEnabled }

/-- Worker R-5. Single-window fixed-header budget check:
total fixed header (`layer0 + layer1 + alwaysOnSkills`) must be `<= maxFixedBytes` (default 64 KiB)
and `<= 60%` of `effectiveMaxInputBytes` (reserving at least 40% for dialogue and tool outputs),
with a strictly positive input window. -/
def checkFixedHeaderBudget
    (layer0Bytes layer1Bytes alwaysOnSkillBytes effectiveMaxInputBytes maxFixedBytes : Nat) : Bool :=
  let total := layer0Bytes + layer1Bytes + alwaysOnSkillBytes
  decide (total ≤ maxFixedBytes ∧ total * 10 ≤ effectiveMaxInputBytes * 6 ∧ effectiveMaxInputBytes > 0)

/-- Worker R-5. Pre-publish check across every model alias allowed by an Agent Profile
(using each alias's minimum underlying context window). Rejects if the alias list is empty
or if any alias cannot fit the fixed header within both bounds. -/
def checkProfilePublish (fixedBytes maxFixedBytes : Nat) (aliasMinWindows : List Nat) : Bool :=
  !aliasMinWindows.isEmpty &&
  aliasMinWindows.all (fun w => decide (fixedBytes ≤ maxFixedBytes ∧ fixedBytes * 10 ≤ w * 6 ∧ w > 0))

/-- Worker R-4 §3. Any mismatched (stale or bogus) catalog revision is always rejected. -/
theorem stale_catalog_always_rejected
    (submittedCatalogRev currentCatalogRev : Nat) (digestMatch : Bool)
    (h : submittedCatalogRev ≠ currentCatalogRev) :
    checkSubmit submittedCatalogRev currentCatalogRev digestMatch = .rejectStaleCatalog := by
  simp [checkSubmit, h]

/-- Worker R-4 §3. A digest mismatch is never accepted (rejected as stale or digest mismatch). -/
theorem digest_mismatch_always_rejected
    (submittedCatalogRev currentCatalogRev : Nat) :
    checkSubmit submittedCatalogRev currentCatalogRev false ≠ .accept := by
  by_cases h : submittedCatalogRev = currentCatalogRev <;> simp [checkSubmit, h]

/-- Worker R-4 §3. Exact acceptance condition for catalog-bound submissions. -/
theorem submit_accept_iff
    (submittedCatalogRev currentCatalogRev : Nat) (digestMatch : Bool) :
    checkSubmit submittedCatalogRev currentCatalogRev digestMatch = .accept ↔
      submittedCatalogRev = currentCatalogRev ∧ digestMatch = true := by
  by_cases h : submittedCatalogRev = currentCatalogRev <;> cases digestMatch <;>
    simp [checkSubmit, h]

/-- Worker R-4 §1. Live text revisions never alter an in-flight turn's frozen text revision. -/
theorem in_flight_text_rev_frozen
    (turn : InFlightTurn) (live1 live2 : LiveConfig) :
    effectiveTextRev turn live1 = turn.acceptedTextRev ∧
    effectiveTextRev turn live1 = effectiveTextRev turn live2 := by
  exact ⟨rfl, rfl⟩

/-- Worker R-4 §2. Tightening any live boundary takes effect immediately on the in-flight turn. -/
theorem effective_boundary_tightening_immediate
    (accepted current : BoundaryPolicy) :
    (current.toolAllowed = false → (effectiveBoundary accepted current).toolAllowed = false) ∧
    (current.providerEnabled = false → (effectiveBoundary accepted current).providerEnabled = false) ∧
    (effectiveBoundary accepted current).sourceEgressCap ≤ current.sourceEgressCap ∧
    (current.crossClientSessionRead = false → (effectiveBoundary accepted current).crossClientSessionRead = false) ∧
    (current.personalMcpEnabled = false → (effectiveBoundary accepted current).personalMcpEnabled = false) := by
  refine ⟨?_, ?_, ?_, ?_, ?_⟩
  · intro h; simp [effectiveBoundary, h]
  · intro h; simp [effectiveBoundary, h]
  · simp [effectiveBoundary]; omega
  · intro h; simp [effectiveBoundary, h]
  · intro h; simp [effectiveBoundary, h]

/-- Worker R-4 §2. Widening any live boundary never expands what was denied at turn acceptance. -/
theorem effective_boundary_widening_never_expands_inflight
    (accepted current : BoundaryPolicy) :
    (accepted.toolAllowed = false → (effectiveBoundary accepted current).toolAllowed = false) ∧
    (accepted.providerEnabled = false → (effectiveBoundary accepted current).providerEnabled = false) ∧
    (effectiveBoundary accepted current).sourceEgressCap ≤ accepted.sourceEgressCap ∧
    (accepted.crossClientSessionRead = false → (effectiveBoundary accepted current).crossClientSessionRead = false) ∧
    (accepted.personalMcpEnabled = false → (effectiveBoundary accepted current).personalMcpEnabled = false) := by
  refine ⟨?_, ?_, ?_, ?_, ?_⟩
  · intro h; simp [effectiveBoundary, h]
  · intro h; simp [effectiveBoundary, h]
  · simp [effectiveBoundary]; omega
  · intro h; simp [effectiveBoundary, h]
  · intro h; simp [effectiveBoundary, h]

/-- Worker R-4 §2. Effective boundary is always at least as strict as both accepted and live. -/
theorem effective_boundary_le_both
    (accepted current : BoundaryPolicy) :
    BoundaryPolicy.le (effectiveBoundary accepted current) accepted ∧
    BoundaryPolicy.le (effectiveBoundary accepted current) current := by
  constructor
  · refine ⟨?_, ?_, ?_, ?_, ?_⟩
    · intro h; cases ha : accepted.toolAllowed <;> simp [effectiveBoundary, ha] at h ⊢
    · intro h; cases ha : accepted.providerEnabled <;> simp [effectiveBoundary, ha] at h ⊢
    · simp [effectiveBoundary]; omega
    · intro h; cases ha : accepted.crossClientSessionRead <;> simp [effectiveBoundary, ha] at h ⊢
    · intro h; cases ha : accepted.personalMcpEnabled <;> simp [effectiveBoundary, ha] at h ⊢
  · refine ⟨?_, ?_, ?_, ?_, ?_⟩
    · intro h; cases hc : current.toolAllowed <;> simp [effectiveBoundary, hc] at h ⊢
    · intro h; cases hc : current.providerEnabled <;> simp [effectiveBoundary, hc] at h ⊢
    · simp [effectiveBoundary]; omega
    · intro h; cases hc : current.crossClientSessionRead <;> simp [effectiveBoundary, hc] at h ⊢
    · intro h; cases hc : current.personalMcpEnabled <;> simp [effectiveBoundary, hc] at h ⊢

/-- Worker R-4 §2. Effective boundary meet is idempotent (`p ⊓ p = p`). -/
theorem effective_boundary_idempotent (p : BoundaryPolicy) :
    effectiveBoundary p p = p := by
  cases p with
  | mk t pr cap cr mcp =>
    cases t <;> cases pr <;> cases cr <;> cases mcp <;> simp [effectiveBoundary]

/-- Worker R-4 §2. Effective boundary meet is monotone in both arguments. -/
theorem effective_boundary_monotone
    (a₁ a₂ c₁ c₂ : BoundaryPolicy)
    (ha : BoundaryPolicy.le a₁ a₂)
    (hc : BoundaryPolicy.le c₁ c₂) :
    BoundaryPolicy.le (effectiveBoundary a₁ c₁) (effectiveBoundary a₂ c₂) := by
  rcases ha with ⟨hat, hap, hacap, hacr, hamcp⟩
  rcases hc with ⟨hct, hcp, hccap, hccr, hcmcp⟩
  refine ⟨?_, ?_, ?_, ?_, ?_⟩
  · intro h
    have h1 : a₁.toolAllowed = true ∧ c₁.toolAllowed = true := by
      simpa [effectiveBoundary, Bool.and_eq_true] using h
    simp [effectiveBoundary, hat h1.1, hct h1.2]
  · intro h
    have h1 : a₁.providerEnabled = true ∧ c₁.providerEnabled = true := by
      simpa [effectiveBoundary, Bool.and_eq_true] using h
    simp [effectiveBoundary, hap h1.1, hcp h1.2]
  · simp [effectiveBoundary]; omega
  · intro h
    have h1 : a₁.crossClientSessionRead = true ∧ c₁.crossClientSessionRead = true := by
      simpa [effectiveBoundary, Bool.and_eq_true] using h
    simp [effectiveBoundary, hacr h1.1, hccr h1.2]
  · intro h
    have h1 : a₁.personalMcpEnabled = true ∧ c₁.personalMcpEnabled = true := by
      simpa [effectiveBoundary, Bool.and_eq_true] using h
    simp [effectiveBoundary, hamcp h1.1, hcmcp h1.2]

/-- Worker R-5. Profile publish fails whenever any allowed alias's minimum window overflows
the fixed-header cap, exceeds 60% of the window, or has zero window size. -/
theorem publish_fails_if_any_alias_overflows
    (fixedBytes maxFixedBytes : Nat) (aliasMinWindows : List Nat) (w : Nat)
    (hMem : w ∈ aliasMinWindows)
    (hOverflow : fixedBytes > maxFixedBytes ∨ fixedBytes * 10 > w * 6 ∨ w = 0) :
    checkProfilePublish fixedBytes maxFixedBytes aliasMinWindows = false := by
  cases hEmpty : aliasMinWindows.isEmpty
  · simp only [checkProfilePublish, hEmpty, Bool.not_false, Bool.true_and]
    cases hAll : aliasMinWindows.all (fun x => decide (fixedBytes ≤ maxFixedBytes ∧ fixedBytes * 10 ≤ x * 6 ∧ x > 0))
    · rfl
    · have hW := List.all_eq_true.mp hAll w hMem
      have hCond : fixedBytes ≤ maxFixedBytes ∧ fixedBytes * 10 ≤ w * 6 ∧ w > 0 := of_decide_eq_true hW
      omega
  · simp [checkProfilePublish, hEmpty]

/-- Worker R-5. Profile publish fails when no model aliases are configured. -/
theorem publish_fails_when_alias_list_empty
    (fixedBytes maxFixedBytes : Nat) :
    checkProfilePublish fixedBytes maxFixedBytes [] = false := by
  rfl

/-- Worker R-5. Single-alias profile publish agrees identically with `checkFixedHeaderBudget`. -/
theorem single_alias_publish_eq_fixed_budget
    (layer0 layer1 skills window maxFixed : Nat) :
    checkProfilePublish (layer0 + layer1 + skills) maxFixed [window] =
      checkFixedHeaderBudget layer0 layer1 skills window maxFixed := by
  simp [checkProfilePublish, checkFixedHeaderBudget]

end Formal.WorkerConfig
