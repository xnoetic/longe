import Formal.WorkerTaint

/-!
Longe Host · M4 统一双链指针引用协议（#228）：宿主 R-51 至 R-55 的形式化模型与安全证明。先于实现写成，照语义包写。

实现到模型的映射表（实现在 `runtime/workbench/Longe.Agent.Core/References/`、`host/Longe.Host/ReferenceRoutes.cs` 与 `runtime/workbench/Longe.Agent/`）：
  scopeAllowed     → ReferencePolicy.ScopeAllowed（跨项目、无痕与作用域隔离）
  isAuthorized     → ReferencePolicy.IsAuthorized（有效接线 + 资源授权 + 作用域）
  resolveRef       → ReferencePolicy.Resolve（先鉴权、再停运占位、再存在性、再水位门、最后卡片）
  renderCard       → ReferencePolicy.RenderCard（≤ 600 字卡片与 resolve 共用同一实时门禁）
  nextWatermark    → ReferencePolicy.NextWatermark（注入高敏对象单调抬升会话水位）
  replayRefs       → ReferencePolicy.Replay（Journal 仅存 URI 引用，回放时实时重验并累进水位）
  resolveSlot      → ReferenceSlotResolver.Resolve（单写者同 sessionId 逻辑槽位，不跨 Fork）

方向前提：
  * URI 与内联令牌的字符语法、转义、未知 `kind` 拒绝及 C#/JS 对拍由 `contracts/reference-parser-vectors.json` 与双端单测核对。
  * 600 字符截断、当轮 ≤ 24 张、早轮 ≤ 16 张的工程上限由 C# 运行时单测核对，本模型固化常量并证明安全与隔离性质。
  * 敏感等级直接复用 `Formal.WorkerTaint.SensLevel`（D-91 / D-102），保持四档水位定义唯一。
-/
namespace Formal.References

open Formal.WorkerTaint

/-- 指针引用协议常量（R-53）。 -/
def maxCardChars : Nat := 600
def maxCurrentTurnCards : Nat := 24
def maxPriorTurnCards : Nat := 16

/-- 引用类型（R-51）：内置七类 + M4 接线声明扩展类。 -/
inductive RefKind where
  | session
  | message
  | file
  | project
  | memory
  | rearview
  | app
  | ext
  deriving DecidableEq, Repr

/-- 引用作用域（R-51）。 -/
inductive RefScope where
  | session
  | project
  | global
  deriving DecidableEq, Repr

def kindScope : RefKind → RefScope
  | .session | .message => .session
  | .file | .project | .memory | .ext => .project
  | .rearview | .app => .global

/-- 接线实时授权状态（对齐宿主 R-30 至 R-33）。 -/
inductive WiringAuth where
  | active
  | revoked
  | staleGen
  | unconfirmed
  deriving DecidableEq, Repr

/-- 提供方运行状态（对齐宿主 R-31 / D-92 第四点 / R-40）。 -/
inductive ProviderRun where
  | running
  | pageClosed
  | workerDown
  deriving DecidableEq, Repr

/-- 调用方实时上下文与授权快照。 -/
structure AccessCtx where
  callerProject : Nat
  callerSession : Nat
  callerIncognito : Bool
  modelMaxSens : SensLevel
  sessionWatermark : SensLevel
  hasResourceGrant : Bool
  wiring : WiringAuth
  providerRun : ProviderRun
  isPageOnlyProvider : Bool
  deriving DecidableEq

/-- 目标引用对象的安全属性（不含原文正文）。 -/
structure TargetObj where
  existsObj : Bool
  kind : RefKind
  targetProject : Nat
  targetSession : Nat
  targetIncognito : Bool
  sensitivity : SensLevel
  hasLocalCorrelation : Bool
  deriving DecidableEq

/-- 解析或渲染精简卡片的唯一三种结果（R-53 / R-54）。 -/
inductive ResolveOutcome where
  | missing
  | providerStopped
  | card (level : SensLevel) (publicOnly : Bool)
  deriving DecidableEq

/-- R-53 / R-54. 跨应用、跨项目与无痕会话隔离判定。 -/
def scopeAllowed (ctx : AccessCtx) (obj : TargetObj) : Bool :=
  let sameSession := ctx.callerSession == obj.targetSession
  let sameProject := ctx.callerProject == obj.targetProject
  if obj.targetIncognito && !sameSession then false
  else match obj.kind with
  | .session | .message =>
    if ctx.callerIncognito then sameSession else sameProject
  | .memory | .file | .project =>
    if ctx.callerIncognito then false else sameProject
  | .rearview => true
  | .app | .ext => sameProject

/-- R-52 / R-54. 完整实时授权门：有效接线 + 资源授权 + 作用域隔离。 -/
def isAuthorized (ctx : AccessCtx) (obj : TargetObj) : Bool :=
  ctx.wiring == .active && ctx.hasResourceGrant && scopeAllowed ctx obj

/-- R-52 / R-53 / R-54. 结构化只读解析判定。
顺序严格为：授权门 → 停运占位 → 存在性 → 出域敏感水位门 → 返回卡片（`rearview` 强制仅公开四列）。 -/
def resolveRef (ctx : AccessCtx) (obj : TargetObj) : ResolveOutcome :=
  if !isAuthorized ctx obj then .missing
  else if ctx.isPageOnlyProvider && ctx.providerRun == .pageClosed then .providerStopped
  else if !ctx.isPageOnlyProvider && ctx.providerRun == .workerDown then .providerStopped
  else if !obj.existsObj then .missing
  else if !(decide (obj.sensitivity.rank ≤ ctx.modelMaxSens.rank)) then .missing
  else .card obj.sensitivity (obj.kind == .rearview)

/-- R-53. 渲染 ≤ 600 字符精简卡片必须过与 `resolveRef` 完全相同的实时授权与出域水位门。 -/
def renderCard (ctx : AccessCtx) (obj : TargetObj) : ResolveOutcome :=
  resolveRef ctx obj

/-- R-53. 成功注入对象卡片时单调抬升会话敏感水位；坍缩或停运占位不改变水位。 -/
def nextWatermark (current : SensLevel) (outcome : ResolveOutcome) : SensLevel :=
  match outcome with
  | .card lvl _ => sessionIngest current lvl
  | .missing | .providerStopped => current

/-- R-53. 日志只持久化有序 URI 引用列表；下一轮回放时按当前实时上下文逐条重验并单调累进水位。 -/
def replayRefs (ctx : AccessCtx) (refs : List TargetObj) : List ResolveOutcome × SensLevel :=
  refs.foldl (fun (acc, wm) obj =>
    let cur := { ctx with sessionWatermark := wm }
    let out := renderCard cur obj
    (acc ++ [out], nextWatermark wm out)
  ) ([], ctx.sessionWatermark)

/-- R-55. 单写者会话不可变日志中的逻辑轮次槽位记录。 -/
structure JournalSlotEvent where
  seq : Nat
  sessionId : Nat
  slotId : Nat
  isRetryOrAttemptFailed : Bool
  isCompacted : Bool
  deriving DecidableEq, Repr

/-- R-55. 单写者 `slotId` 寻址：严格限定同一 `sessionId`、忽略重试/失败事件与压缩标志偏移，
绝不跨 `Fork` 跳转至其他 `sessionId`。 -/
def resolveSlot (targetSession targetSlot : Nat) (events : List JournalSlotEvent) : Option JournalSlotEvent :=
  events.find? fun e => e.sessionId == targetSession && e.slotId == targetSlot && !e.isRetryOrAttemptFailed

/-! ## 安全、隔离、水位单调与单写者槽位性质 -/

/-- R-53 / R-54. 撤权、换代或未授权后，卡片渲染与 `resolveRef` 立即坍缩为 `(MISSING)`。 -/
theorem revoked_or_stale_collapses_to_missing (ctx : AccessCtx) (obj : TargetObj)
    (h : ctx.wiring ≠ .active ∨ ctx.hasResourceGrant = false) :
    resolveRef ctx obj = .missing ∧ renderCard ctx obj = .missing := by
  have hAuth : isAuthorized ctx obj = false := by
    cases h with
    | inl hw =>
      simp only [isAuthorized, Bool.and_eq_false_iff, beq_eq_false_iff_ne]
      exact Or.inl (Or.inl hw)
    | inr hg =>
      simp [isAuthorized, hg]
  simp [resolveRef, renderCard, hAuth]

/-- R-53. 从 `replayRefs` 的任意起始状态出发，未授权/撤权后全部回放卡片均坍缩为 `(MISSING)` 且水位不变。 -/
theorem replayRefs_unauthorized_fold_missing (ctx : AccessCtx) (refs : List TargetObj)
    (acc : List ResolveOutcome) (wm : SensLevel)
    (h : ctx.wiring ≠ .active ∨ ctx.hasResourceGrant = false) :
    refs.foldl (fun (a, w) obj =>
      let cur := { ctx with sessionWatermark := w }
      let out := renderCard cur obj
      (a ++ [out], nextWatermark w out)
    ) (acc, wm) = (acc ++ List.replicate refs.length ResolveOutcome.missing, wm) := by
  induction refs generalizing acc wm with
  | nil => simp
  | cons r rs ih =>
    simp only [List.foldl_cons, List.length_cons, List.replicate_succ]
    have hMiss : renderCard { ctx with sessionWatermark := wm } r = .missing :=
      (revoked_or_stale_collapses_to_missing { ctx with sessionWatermark := wm } r h).2
    have hRec := ih (acc ++ [.missing]) wm
    rw [hMiss]
    simpa [nextWatermark, List.append_assoc] using hRec

/-- R-53. 撤权或换代后回放日志中的全部 URI 引用列表，产出全为 `(MISSING)`，零旧文残留且不抬升水位。 -/
theorem replay_after_revoke_collapses_every_card (ctx : AccessCtx) (refs : List TargetObj)
    (h : ctx.wiring ≠ .active ∨ ctx.hasResourceGrant = false) :
    replayRefs ctx refs = (List.replicate refs.length ResolveOutcome.missing, ctx.sessionWatermark) := by
  simpa [replayRefs] using replayRefs_unauthorized_fold_missing ctx refs [] ctx.sessionWatermark h

/-- R-54. 不可区分性与零存在性泄露：未授权时，无论对象是否存在、敏感度如何、是否含本地关联列或提供方是否打开，
返回值恒为相同的 `.missing`。 -/
theorem unauthorized_indistinguishable (ctx : AccessCtx) (o1 o2 : TargetObj)
    (hUnauth1 : isAuthorized ctx o1 = false)
    (hUnauth2 : isAuthorized ctx o2 = false) :
    resolveRef ctx o1 = resolveRef ctx o2 := by
  simp [resolveRef, hUnauth1, hUnauth2]

/-- R-54. 返回 `PROVIDER_STOPPED` 必然蕴含调用方持有有效接线、资源授权且通过作用域隔离。 -/
theorem provider_stopped_requires_active_auth (ctx : AccessCtx) (obj : TargetObj)
    (h : resolveRef ctx obj = .providerStopped) :
    ctx.wiring = .active ∧ ctx.hasResourceGrant = true ∧ scopeAllowed ctx obj = true := by
  unfold resolveRef at h
  cases ha : isAuthorized ctx obj
  · simp [ha] at h
  · simp only [isAuthorized, Bool.and_eq_true, beq_iff_eq] at ha
    exact ⟨ha.1.1, ha.1.2, ha.2⟩

/-- R-54. 跨项目引用非 `rearview` 对象一律坍缩为 `(MISSING)`（即使在非无痕会话且已持有接线授权时）。 -/
theorem cross_project_collapses_to_missing (ctx : AccessCtx) (obj : TargetObj)
    (hKind : obj.kind ≠ .rearview)
    (hProj : ctx.callerProject ≠ obj.targetProject)
    (hDiffSess : ctx.callerSession ≠ obj.targetSession) :
    resolveRef ctx obj = .missing := by
  have hScope : scopeAllowed ctx obj = false := by
    unfold scopeAllowed
    simp only [beq_eq_false_iff_ne.mpr hDiffSess, beq_eq_false_iff_ne.mpr hProj]
    cases hInc : obj.targetIncognito <;> cases hK : obj.kind <;> cases hC : ctx.callerIncognito <;>
      simp_all
  simp [resolveRef, isAuthorized, hScope]

/-- R-54. 无痕目标对象绝不可被其他 `sessionId` 引用，一律坍缩为 `(MISSING)`。 -/
theorem incognito_target_isolated_across_sessions (ctx : AccessCtx) (obj : TargetObj)
    (hInc : obj.targetIncognito = true)
    (hDiffSess : ctx.callerSession ≠ obj.targetSession) :
    resolveRef ctx obj = .missing := by
  have hScope : scopeAllowed ctx obj = false := by
    simp [scopeAllowed, hInc, hDiffSess]
  simp [resolveRef, isAuthorized, hScope]

/-- R-54. 无痕会话绝不可读取记忆、文件或项目对象，一律坍缩为 `(MISSING)`。 -/
theorem incognito_caller_blocks_private_kinds (ctx : AccessCtx) (obj : TargetObj)
    (hInc : ctx.callerIncognito = true)
    (hKind : obj.kind = .memory ∨ obj.kind = .file ∨ obj.kind = .project) :
    resolveRef ctx obj = .missing := by
  have hScope : scopeAllowed ctx obj = false := by
    unfold scopeAllowed
    rcases hKind with hk | hk | hk <;>
      (cases obj.targetIncognito <;> cases (ctx.callerSession == obj.targetSession) <;>
        simp [hk, hInc])
  simp [resolveRef, isAuthorized, hScope]

/-- R-53. 超出当前模型 `EffectiveMaxSensitivity` 的对象，在任何提供方状态下都绝不会产出卡片。 -/
theorem over_watermark_never_emits_card (ctx : AccessCtx) (obj : TargetObj)
    (lvl : SensLevel) (pub : Bool)
    (hOver : ctx.modelMaxSens.rank < obj.sensitivity.rank) :
    resolveRef ctx obj ≠ .card lvl pub ∧ renderCard ctx obj ≠ .card lvl pub := by
  have hNe : resolveRef ctx obj ≠ .card lvl pub := by
    intro hCard
    unfold resolveRef at hCard
    by_cases hA : isAuthorized ctx obj = false
    · simp [hA] at hCard
    · simp only [Bool.not_eq_false] at hA
      simp only [hA, Bool.not_true, Bool.false_eq_true, ↓reduceIte] at hCard
      split at hCard
      · cases hCard
      · split at hCard
        · cases hCard
        · split at hCard
          · cases hCard
          · split at hCard
            · cases hCard
            · rename_i hLe
              have hLe' : obj.sensitivity.rank ≤ ctx.modelMaxSens.rank := by
                simpa using hLe
              omega
  exact ⟨hNe, hNe⟩

/-- R-53. 提供方在线时，超出当前模型 `EffectiveMaxSensitivity` 的对象，连精简卡片也直接坍缩为 `(MISSING)`。 -/
theorem over_watermark_running_collapses_to_missing (ctx : AccessCtx) (obj : TargetObj)
    (hRun : ctx.providerRun = .running)
    (hOver : ctx.modelMaxSens.rank < obj.sensitivity.rank) :
    resolveRef ctx obj = .missing ∧ renderCard ctx obj = .missing := by
  have hNotLe : ¬(obj.sensitivity.rank ≤ ctx.modelMaxSens.rank) := by omega
  have hRes : resolveRef ctx obj = .missing := by
    unfold resolveRef
    by_cases hA : isAuthorized ctx obj = false
    · simp [hA]
    · simp only [Bool.not_eq_false] at hA
      simp only [hA, hRun, Bool.not_true, Bool.false_eq_true, ↓reduceIte]
      by_cases hE : obj.existsObj = false
      · simp [hE]
      · simp only [Bool.not_eq_false] at hE
        simp [hE, hNotLe]
  exact ⟨hRes, hRes⟩

/-- R-53. 单步注入卡片后的水位单调不降，且成功注入卡片时水位至少达到该对象密级。 -/
theorem card_injection_monotone_raises_watermark (wm : SensLevel) (out : ResolveOutcome) :
    SensLevel.le wm (nextWatermark wm out) ∧
    (∀ lvl pub, out = .card lvl pub → SensLevel.le lvl (nextWatermark wm out)) := by
  cases out with
  | missing =>
    exact ⟨Nat.le_refl _, fun _ _ h => nomatch h⟩
  | providerStopped =>
    exact ⟨Nat.le_refl _, fun _ _ h => nomatch h⟩
  | card lvl pub =>
    simp only [nextWatermark, ResolveOutcome.card.injEq]
    refine ⟨(session_ingest_monotone wm lvl).1, ?_⟩
    intro l _ h
    rcases h with ⟨hl, _⟩
    subst hl
    exact (session_ingest_monotone wm lvl).2

/-- R-53. 回放折叠过程中的会话敏感水位单调不降。 -/
theorem replayRefs_fold_watermark_monotone (ctx : AccessCtx) (refs : List TargetObj)
    (acc : List ResolveOutcome) (wm : SensLevel) :
    SensLevel.le wm (refs.foldl (fun (a, w) obj =>
      let cur := { ctx with sessionWatermark := w }
      let out := renderCard cur obj
      (a ++ [out], nextWatermark w out)
    ) (acc, wm)).2 := by
  induction refs generalizing acc wm with
  | nil => exact Nat.le_refl _
  | cons r rs ih =>
    simp only [List.foldl_cons]
    have hStep : SensLevel.le wm (nextWatermark wm (renderCard { ctx with sessionWatermark := wm } r)) :=
      (card_injection_monotone_raises_watermark wm _).1
    exact Nat.le_trans hStep (ih (acc ++ [_]) _)

/-- R-53. 整轮引用回放不会降低会话敏感水位。 -/
theorem replay_watermark_monotone (ctx : AccessCtx) (refs : List TargetObj) :
    SensLevel.le ctx.sessionWatermark (replayRefs ctx refs).2 := by
  exact replayRefs_fold_watermark_monotone ctx refs [] ctx.sessionWatermark

/-- R-51 / #225. `rearview` 对象即使通过全部授权与水位门，返回的卡片也强制为 `publicOnly = true`（仅公开四列）。 -/
theorem rearview_always_public_only (ctx : AccessCtx) (obj : TargetObj) (lvl : SensLevel) (pub : Bool)
    (hKind : obj.kind = .rearview)
    (hCard : resolveRef ctx obj = .card lvl pub) :
    pub = true := by
  unfold resolveRef at hCard
  repeat (split at hCard <;> try cases hCard)
  simp [hKind]

/-- R-55. 单写者 `slotId` 命中结果必满足同 `sessionId`、同 `slotId` 且非重试/失败记录。 -/
theorem slot_never_crosses_fork_session (targetSession targetSlot : Nat)
    (events : List JournalSlotEvent) (ev : JournalSlotEvent)
    (h : resolveSlot targetSession targetSlot events = some ev) :
    ev.sessionId = targetSession ∧ ev.slotId = targetSlot ∧ ev.isRetryOrAttemptFailed = false := by
  unfold resolveSlot at h
  have hp := List.find?_some h
  simp only [Bool.and_eq_true, beq_iff_eq, Bool.not_eq_true'] at hp
  exact ⟨hp.1.1, hp.1.2, hp.2⟩

/-- R-55. 同链追加 `retry` 或 `attemptFailed` 事件不改变既有 `slotId` 的定位结果。 -/
theorem slot_stable_under_retry_append (targetSession targetSlot : Nat)
    (events : List JournalSlotEvent) (retryEv : JournalSlotEvent)
    (hRetry : retryEv.isRetryOrAttemptFailed = true) :
    resolveSlot targetSession targetSlot (events ++ [retryEv]) = resolveSlot targetSession targetSlot events := by
  induction events with
  | nil => simp [resolveSlot, hRetry]
  | cons e es ih =>
    simp only [List.cons_append, resolveSlot, List.find?_cons] at ih ⊢
    cases (e.sessionId == targetSession && e.slotId == targetSlot && !e.isRetryOrAttemptFailed)
    · exact ih
    · rfl

/-- R-55. 标记历史事件压缩标志（`isCompacted := true`）不改变 `slotId` 的命中位置与归属。 -/
theorem slot_stable_under_compaction_flag (targetSession targetSlot : Nat)
    (events : List JournalSlotEvent) :
    (resolveSlot targetSession targetSlot (events.map fun e => { e with isCompacted := true })).map
        (fun e => (e.seq, e.sessionId, e.slotId)) =
    (resolveSlot targetSession targetSlot events).map
        (fun e => (e.seq, e.sessionId, e.slotId)) := by
  induction events with
  | nil => rfl
  | cons e es ih =>
    simp only [List.map_cons, resolveSlot, List.find?_cons] at ih ⊢
    cases (e.sessionId == targetSession && e.slotId == targetSlot && !e.isRetryOrAttemptFailed)
    · exact ih
    · rfl

/-- R-55. 追加 `Fork` 产生的新 `sessionId` 记录绝不影响原 `sessionId` 的 `slotId` 解析结果。 -/
theorem slot_fork_copy_isolated (targetSession targetSlot : Nat)
    (events : List JournalSlotEvent) (forkEv : JournalSlotEvent)
    (hOther : forkEv.sessionId ≠ targetSession) :
    resolveSlot targetSession targetSlot (events ++ [forkEv]) = resolveSlot targetSession targetSlot events := by
  induction events with
  | nil =>
    simp [resolveSlot, beq_eq_false_iff_ne.mpr hOther]
  | cons e es ih =>
    simp only [List.cons_append, resolveSlot, List.find?_cons] at ih ⊢
    cases (e.sessionId == targetSession && e.slotId == targetSlot && !e.isRetryOrAttemptFailed)
    · exact ih
    · rfl

end Formal.References
