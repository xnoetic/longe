/-
Workbench R-2 / R-3 / R-10 / R-16 / R-17 / R-25 / R-51 · D-109 · #278.
Turn steering: multi-input admission, idempotency, bounded queuing, safe-boundary delivery,
and terminal settlement back to draft without authority escalation or auto-starting a new turn.

实现到模型的映射表（实现在 `runtime/workbench/Longe.Agent.Core/TurnSteeringCore.cs`
与 `runtime/workbench/Longe.Agent/AgentDesk.cs`、`TaskDriver.cs`）：

| 实现 | 模型 |
| --- | --- |
| `TurnSteeringCore.MaxQueue` | `maxQueue` |
| `TurnSteeringCore.SlotOf` | `slotOf` |
| `TurnSteeringCore.DecideAccept` | `decideAccept` |
| `TurnSteeringCore.IsSafeBoundary` | `isSafeBoundary` |
| `TurnSteeringCore.DecideDeliver` | `decideDeliver` |
| `TurnSteeringCore.Accept` | `acceptSteer` |
| `TurnSteeringCore.Deliver` | `deliverSteers` |
| `TurnSteeringCore.Terminate` | `terminateTurn` |
| `TurnSteeringCore.Run` | `run` |

方向前提（模型外由集成测试与宿主门禁核对）：
* `validBinding` 涵盖会话非只读/非归档、草稿版本与附件列表一致、授权版本 `Revision` 匹配、
  R-25 附件可读且模型支持图片、请求载荷不含越权字段（`Wire.Json` 严格拒收未知字段）以及非空内容。
* `validEgress` 在真正进入下一步模型请求前按 R-51 与 R-25 复核当前授权版本、目的地、模型图片能力与附件完整性。
* 实际写盘原子性、双窗草稿隔离（R-16）与外部模型流不中断在 `TurnSteeringTests.cs` 中实测。
-/
namespace Formal.TurnSteering

/-- D-109, #278. Maximum undelivered steering inputs queued per active turn. -/
def maxQueue : Nat := 4

inductive ExecutorKind where
  | longe
  | liupei
  | localAgent
  deriving DecidableEq, Repr

inductive TurnPhase where
  | idle
  | accepted
  | running
  | waiting
  | stopping
  | completed
  | declined
  | failed
  | stopped
  | interrupted
  deriving DecidableEq, Repr

def isTerminal : TurnPhase → Bool
  | .completed | .declined | .failed | .stopped | .interrupted => true
  | _ => false

/-- Sub-state when `phase = .waiting`. Plan confirmation (`plan` / `projectPlan` / `projectPlanAmend`)
is separated so D-109 #3 can reject steering admission explicitly without mixing into plan revision. -/
inductive WaitKind where
  | none
  | planConfirm
  | actionApproval
  | docApproval
  | question
  deriving DecidableEq, Repr

/-- Canonical execution slot projected from `(TurnPhase, WaitKind)`. -/
inductive SteerSlot where
  | idle
  | accepted
  | running
  | waitingPlanConfirm
  | waitingActionApproval
  | waitingDocApproval
  | waitingQuestion
  | stopping
  | terminal
  deriving DecidableEq, Repr

def slotOf : TurnPhase → WaitKind → SteerSlot
  | .idle, _ => .idle
  | .accepted, .none => .accepted
  | .running, .none => .running
  | .waiting, .planConfirm => .waitingPlanConfirm
  | .waiting, .actionApproval => .waitingActionApproval
  | .waiting, .docApproval => .waitingDocApproval
  | .waiting, .question => .waitingQuestion
  | .stopping, _ => .stopping
  | p, _ => if isTerminal p then .terminal else .idle

inductive SeenSteer where
  | missing
  | same
  | conflict
  deriving DecidableEq, Repr

inductive AcceptVerdict where
  | accepted
  | replayed
  | conflict
  | unsupportedExecutor
  | waitingPlanConfirm
  | waitingDecision
  | notRunning
  | stale
  | queueFull
  deriving DecidableEq, Repr

/-- R-2 / D-109. Pure steering admission decision before mutating the queue. -/
def decideAccept (seen : SeenSteer) (executor : ExecutorKind) (slot : SteerSlot)
    -- D-109: queueFull includes the capacity of the single draft used on return.
    (validBinding queueFull : Bool) : AcceptVerdict :=
  match seen with
  | .same => .replayed
  | .conflict => .conflict
  | .missing =>
    if executor != .longe then .unsupportedExecutor
    else if !validBinding then .stale
    else match slot with
      | .waitingPlanConfirm => .waitingPlanConfirm
      | .waitingDocApproval | .waitingQuestion => .waitingDecision
      | .accepted | .running | .waitingActionApproval =>
          if queueFull then .queueFull else .accepted
      | .idle | .stopping | .terminal => .notRunning

/-- Facts checked right before delivering queued steering inputs into the next model step. -/
structure BoundaryFacts where
  toolsBalanced : Bool
  noPendingApproval : Bool
  noActiveIssuing : Bool
  notStreaming : Bool
  notWaitingPlan : Bool
  deriving DecidableEq, Repr

/-- R-3 / R-10 / D-109. Delivery is permitted ONLY at a closed safe boundary. -/
def isSafeBoundary (slot : SteerSlot) (b : BoundaryFacts) : Bool :=
  slot == .running &&
  b.toolsBalanced &&
  b.noPendingApproval &&
  b.noActiveIssuing &&
  b.notStreaming &&
  b.notWaitingPlan

inductive DeliverDecision where
  | deliver
  | empty
  | unsafeBoundary
  | staleEgress
  deriving DecidableEq, Repr

def decideDeliver (hasQueued safeBoundary validEgress : Bool) : DeliverDecision :=
  if !hasQueued then .empty
  else if !safeBoundary then .unsafeBoundary
  else if !validEgress then .staleEgress
  else .deliver

inductive DeliverVerdict where
  | delivered (count : Nat)
  | empty
  | unsafeBoundary
  | staleEgress
  deriving DecidableEq, Repr

/-- Turn authority fields that steering is strictly forbidden from altering. -/
structure Authority where
  accessMode : Nat
  approvedGrants : Nat
  modelId : Nat
  destinationId : Nat
  deriving DecidableEq, Repr

/-- One steering request identity + payload fingerprint. -/
structure SteerInput where
  requestId : Nat
  fingerprint : Nat
  deriving DecidableEq, Repr

/-- Authoritative per-turn steering state. -/
structure TurnState where
  executor : ExecutorKind
  phase : TurnPhase
  wait : WaitKind
  authority : Authority
  queue : List SteerInput
  delivered : List (SteerInput × Nat)
  notDelivered : List SteerInput
  newTurnsStarted : Nat
  deriving DecidableEq, Repr

def initTurn (executor : ExecutorKind) (authority : Authority) : TurnState :=
  { executor := executor
    phase := .accepted
    wait := .none
    authority := authority
    queue := []
    delivered := []
    notDelivered := []
    newTurnsStarted := 0 }

def deliveredEntries (s : TurnState) : List SteerInput :=
  s.delivered.map Prod.fst

def allEntries (s : TurnState) : List SteerInput :=
  s.queue ++ deliveredEntries s ++ s.notDelivered

def countId (xs : List SteerInput) (reqId : Nat) : Nat :=
  (xs.filter (fun e => e.requestId == reqId)).length

def seenOf (s : TurnState) (req : SteerInput) : SeenSteer :=
  match (allEntries s).find? (fun e => e.requestId == req.requestId) with
  | none => .missing
  | some existing => if existing.fingerprint == req.fingerprint then .same else .conflict

def acceptSteer (s : TurnState) (req : SteerInput) (validBinding : Bool) : AcceptVerdict × TurnState :=
  let v := decideAccept (seenOf s req) s.executor (slotOf s.phase s.wait) validBinding
    (decide (maxQueue ≤ s.queue.length))
  match v with
  | .accepted => (.accepted, { s with queue := s.queue ++ [req] })
  | other => (other, s)

def deliverSteers (s : TurnState) (b : BoundaryFacts) (stepNum : Nat) (validEgress : Bool) :
    DeliverVerdict × TurnState :=
  match decideDeliver (!s.queue.isEmpty) (isSafeBoundary (slotOf s.phase s.wait) b) validEgress with
  | .empty => (.empty, s)
  | .unsafeBoundary => (.unsafeBoundary, s)
  | .staleEgress => (.staleEgress, s)
  | .deliver =>
      let moved := s.queue.map (fun e => (e, stepNum))
      (.delivered s.queue.length, { s with queue := [], delivered := s.delivered ++ moved })

def terminateTurn (s : TurnState) (terminalPhase : TurnPhase) : Bool × TurnState :=
  if !isTerminal terminalPhase || isTerminal s.phase || s.phase == .idle then (false, s)
  else
    (true, { s with
      phase := terminalPhase
      wait := .none
      queue := []
      notDelivered := s.notDelivered ++ s.queue })

inductive SteerEvent where
  | accept (req : SteerInput) (validBinding : Bool)
  | deliver (b : BoundaryFacts) (stepNum : Nat) (validEgress : Bool)
  | setPhase (nextPhase : TurnPhase) (nextWait : WaitKind)
  | terminate (terminalPhase : TurnPhase)
  deriving DecidableEq, Repr

def step (s : TurnState) : SteerEvent → TurnState
  | .accept req validBinding => (acceptSteer s req validBinding).2
  | .deliver b stepNum validEgress => (deliverSteers s b stepNum validEgress).2
  | .setPhase nextPhase nextWait =>
      if isTerminal s.phase || isTerminal nextPhase || nextPhase == .idle then s
      else { s with phase := nextPhase, wait := nextWait }
  | .terminate tp => (terminateTurn s tp).2

def run (s : TurnState) (es : List SteerEvent) : TurnState :=
  es.foldl step s

def WellFormed (s : TurnState) : Prop :=
  (∀ rid : Nat, countId (allEntries s) rid ≤ 1) ∧
  s.queue.length ≤ maxQueue ∧
  (isTerminal s.phase = true → s.queue = [])

/-! ## 基础引理 -/

theorem countId_nil (rid : Nat) : countId [] rid = 0 := rfl

theorem countId_append (xs ys : List SteerInput) (rid : Nat) :
    countId (xs ++ ys) rid = countId xs rid + countId ys rid := by
  simp [countId, List.filter_append]

theorem countId_singleton (e : SteerInput) (rid : Nat) :
    countId [e] rid = if e.requestId == rid then 1 else 0 := by
  unfold countId
  cases h : (e.requestId == rid) <;> simp [h]

theorem find_none_implies_countId_zero (xs : List SteerInput) (rid : Nat)
    (h : xs.find? (fun e => e.requestId == rid) = none) :
    countId xs rid = 0 := by
  induction xs with
  | nil => rfl
  | cons x rest ih =>
    simp only [List.find?] at h
    cases hx : (x.requestId == rid) with
    | true => simp [hx] at h
    | false =>
      simp only [hx] at h
      have hrest := ih h
      simp only [countId, List.filter_cons, hx, Bool.false_eq_true, ↓reduceIte]
      exact hrest

theorem map_fst_zip_step (xs : List SteerInput) (stepNum : Nat) :
    (xs.map (fun e => (e, stepNum))).map Prod.fst = xs := by
  induction xs with
  | nil => rfl
  | cons x rest ih => simp [ih]

theorem countId_allEntries_eq (s : TurnState) (rid : Nat) :
    countId (allEntries s) rid =
      countId s.queue rid + countId (deliveredEntries s) rid + countId s.notDelivered rid := by
  simp only [allEntries, countId_append]

theorem decideAccept_accepted_facts (seen : SeenSteer) (exec : ExecutorKind) (slot : SteerSlot)
    (vb qf : Bool) (h : decideAccept seen exec slot vb qf = .accepted) :
    seen = .missing ∧ exec = .longe ∧ vb = true ∧ qf = false ∧
    (slot = .accepted ∨ slot = .running ∨ slot = .waitingActionApproval) := by
  cases seen with
  | same => simp [decideAccept] at h
  | conflict => simp [decideAccept] at h
  | missing =>
    cases exec with
    | liupei => simp [decideAccept] at h
    | localAgent => simp [decideAccept] at h
    | longe =>
      cases vb with
      | false => simp [decideAccept] at h
      | true =>
        cases slot <;> cases qf <;> simp [decideAccept] at h ⊢

theorem slotOf_not_terminal (p : TurnPhase) (w : WaitKind)
    (h : slotOf p w = .accepted ∨ slotOf p w = .running ∨ slotOf p w = .waitingActionApproval) :
    isTerminal p = false := by
  revert h
  cases p <;> cases w <;> decide

theorem acceptSteer_preserves_wellFormed (s : TurnState) (req : SteerInput) (validBinding : Bool)
    (hwf : WellFormed s) :
    WellFormed (acceptSteer s req validBinding).2 := by
  rcases hwf with ⟨huniq, hbound, hterm⟩
  unfold acceptSteer
  dsimp only
  cases hv : decideAccept (seenOf s req) s.executor (slotOf s.phase s.wait) validBinding
      (decide (maxQueue ≤ s.queue.length))
  · -- .accepted
    have hf := decideAccept_accepted_facts _ _ _ _ _ hv
    rcases hf with ⟨hseen, _, _, hqFalse, hslot⟩
    have hlt : s.queue.length < maxQueue := by
      have hnot : ¬ (maxQueue ≤ s.queue.length) := of_decide_eq_false hqFalse
      omega
    have hnotTerm : isTerminal s.phase = false := slotOf_not_terminal s.phase s.wait hslot
    refine ⟨?_, ?_, ?_⟩
    · intro rid
      rw [countId_allEntries_eq]
      dsimp only [deliveredEntries]
      rw [countId_append, countId_singleton]
      have hcur := huniq rid
      rw [countId_allEntries_eq] at hcur
      dsimp only [deliveredEntries] at hcur
      cases heq : (req.requestId == rid) with
      | false =>
        simp only [Bool.false_eq_true, ↓reduceIte]
        omega
      | true =>
        have hrid : req.requestId = rid := eq_of_beq heq
        have hfind : (allEntries s).find? (fun e => e.requestId == rid) = none := by
          subst hrid
          unfold seenOf at hseen
          cases hf2 : (allEntries s).find? (fun e => e.requestId == req.requestId) with
          | none => rfl
          | some e =>
            simp only [hf2] at hseen
            split at hseen <;> contradiction
        have hzero := find_none_implies_countId_zero (allEntries s) rid hfind
        rw [countId_allEntries_eq] at hzero
        dsimp only [deliveredEntries] at hzero
        simp only [↓reduceIte]
        omega
    · simp only [List.length_append, List.length_singleton]
      omega
    · intro ht
      simp [hnotTerm] at ht
  all_goals exact ⟨huniq, hbound, hterm⟩

theorem deliverSteers_preserves_wellFormed (s : TurnState) (b : BoundaryFacts) (stepNum : Nat)
    (validEgress : Bool) (hwf : WellFormed s) :
    WellFormed (deliverSteers s b stepNum validEgress).2 := by
  rcases hwf with ⟨huniq, hbound, hterm⟩
  unfold deliverSteers
  cases decideDeliver (!s.queue.isEmpty) (isSafeBoundary (slotOf s.phase s.wait) b) validEgress
  · -- .deliver
    dsimp only
    refine ⟨?_, ?_, ?_⟩
    · intro rid
      have hcur := huniq rid
      rw [countId_allEntries_eq] at hcur ⊢
      dsimp only [deliveredEntries] at hcur ⊢
      rw [countId_nil, List.map_append, map_fst_zip_step, countId_append]
      omega
    · simp [maxQueue]
    · intro _; rfl
  all_goals exact ⟨huniq, hbound, hterm⟩

theorem terminateTurn_preserves_wellFormed (s : TurnState) (tp : TurnPhase)
    (hwf : WellFormed s) :
    WellFormed (terminateTurn s tp).2 := by
  rcases hwf with ⟨huniq, hbound, hterm⟩
  unfold terminateTurn
  by_cases hcond : (!isTerminal tp || isTerminal s.phase || s.phase == .idle) = true
  · simp [hcond]; exact ⟨huniq, hbound, hterm⟩
  · simp only [Bool.not_eq_true] at hcond
    simp only [hcond, Bool.false_eq_true, ↓reduceIte]
    refine ⟨?_, ?_, ?_⟩
    · intro rid
      have hcur := huniq rid
      rw [countId_allEntries_eq] at hcur ⊢
      dsimp only [deliveredEntries] at hcur ⊢
      rw [countId_nil, countId_append]
      omega
    · simp [maxQueue]
    · intro _; rfl

theorem step_preserves_wellFormed (s : TurnState) (e : SteerEvent) (hwf : WellFormed s) :
    WellFormed (step s e) := by
  cases e with
  | accept req validBinding => exact acceptSteer_preserves_wellFormed s req validBinding hwf
  | deliver b stepNum validEgress => exact deliverSteers_preserves_wellFormed s b stepNum validEgress hwf
  | setPhase nextPhase nextWait =>
    unfold step
    by_cases hcond : (isTerminal s.phase || isTerminal nextPhase || nextPhase == .idle) = true
    · simp [hcond, hwf]
    · simp only [Bool.not_eq_true] at hcond
      have hnt : isTerminal nextPhase = false := by
        cases h1 : isTerminal s.phase <;> cases h2 : isTerminal nextPhase <;>
          cases h3 : (nextPhase == .idle) <;> simp_all
      simp only [hcond, Bool.false_eq_true, ↓reduceIte]
      rcases hwf with ⟨huniq, hbound, _⟩
      exact ⟨huniq, hbound, fun ht => by simp [hnt] at ht⟩
  | terminate tp => exact terminateTurn_preserves_wellFormed s tp hwf

theorem run_preserves_wellFormed (s : TurnState) (es : List SteerEvent) (hwf : WellFormed s) :
    WellFormed (run s es) := by
  induction es generalizing s with
  | nil => exact hwf
  | cons e rest ih =>
    exact ih (step s e) (step_preserves_wellFormed s e hwf)

theorem initTurn_wellFormed (executor : ExecutorKind) (authority : Authority) :
    WellFormed (initTurn executor authority) := by
  refine ⟨?_, ?_, ?_⟩
  · intro rid; simp [initTurn, allEntries, deliveredEntries, countId]
  · simp [initTurn, maxQueue]
  · intro _; rfl

theorem step_preserves_accepted_count (s : TurnState) (e : SteerEvent) (rid : Nat) :
    countId (allEntries s) rid ≤ countId (allEntries (step s e)) rid := by
  cases e with
  | accept req validBinding =>
    dsimp only [step, acceptSteer]
    cases decideAccept (seenOf s req) s.executor (slotOf s.phase s.wait) validBinding
        (decide (maxQueue ≤ s.queue.length))
    · rw [countId_allEntries_eq, countId_allEntries_eq]
      dsimp only [deliveredEntries]
      rw [countId_append]
      omega
    all_goals exact Nat.le_refl _
  | deliver b stepNum validEgress =>
    dsimp only [step, deliverSteers]
    cases decideDeliver (!s.queue.isEmpty) (isSafeBoundary (slotOf s.phase s.wait) b) validEgress
    · rw [countId_allEntries_eq, countId_allEntries_eq]
      dsimp only [deliveredEntries]
      rw [countId_nil, List.map_append, map_fst_zip_step, countId_append]
      omega
    all_goals exact Nat.le_refl _
  | setPhase nextPhase nextWait =>
    dsimp only [step]
    by_cases h : (isTerminal s.phase || isTerminal nextPhase || nextPhase == .idle) = true
    · simp [h]
    · simp only [Bool.not_eq_true] at h
      simp only [h, Bool.false_eq_true, ↓reduceIte]
      exact Nat.le_refl _
  | terminate tp =>
    dsimp only [step, terminateTurn]
    by_cases h : (!isTerminal tp || isTerminal s.phase || s.phase == .idle) = true
    · simp [h]
    · simp only [Bool.not_eq_true] at h
      simp only [h, Bool.false_eq_true, ↓reduceIte]
      rw [countId_allEntries_eq, countId_allEntries_eq]
      dsimp only [deliveredEntries]
      rw [countId_nil, countId_append]
      omega

theorem run_preserves_accepted_count (s : TurnState) (es : List SteerEvent) (rid : Nat) :
    countId (allEntries s) rid ≤ countId (allEntries (run s es)) rid := by
  induction es generalizing s with
  | nil => exact Nat.le_refl _
  | cons e rest ih =>
    exact Nat.le_trans (step_preserves_accepted_count s e rid) (ih (step s e))

/-! ## 五条核心独立性质（D-109, #278） -/

/-- 性质 1（唯一终局）：每条已受理的插话在任务终态时恰好有一个终局（`Delivered` 或 `NotDelivered`），
既不丢失（总计不为 0）也不重复送达或双重结算（总计不为 ≥ 2）。 -/
theorem steer_unique_disposition (s : TurnState) (rid : Nat)
    (hwf : WellFormed s) (hterm : isTerminal s.phase = true)
    (hseen : 0 < countId (allEntries s) rid) :
    s.queue = [] ∧
    ((countId (deliveredEntries s) rid = 1 ∧ countId s.notDelivered rid = 0) ∨
     (countId (deliveredEntries s) rid = 0 ∧ countId s.notDelivered rid = 1)) := by
  rcases hwf with ⟨huniq, _, hqTerm⟩
  have hq : s.queue = [] := hqTerm hterm
  have hle : countId (allEntries s) rid ≤ 1 := huniq rid
  have heq : countId (allEntries s) rid = 1 := by omega
  rw [countId_allEntries_eq, hq, countId_nil] at heq
  refine ⟨hq, ?_⟩
  omega

/-- 性质 1 推论（全程轨迹）：从初始状态经任意事件序列，一旦某条插话被受理，后续到达终态时
必然不丢失且恰好落入 `Delivered` 或 `NotDelivered` 之一。 -/
theorem steer_trace_unique_disposition (executor : ExecutorKind) (authority : Authority)
    (pre post : List SteerEvent) (req : SteerInput) (validBinding : Bool)
    (hacc : (acceptSteer (run (initTurn executor authority) pre) req validBinding).1 = .accepted)
    (hterm : isTerminal (run (initTurn executor authority) (pre ++ [.accept req validBinding] ++ post)).phase = true) :
    let final := run (initTurn executor authority) (pre ++ [.accept req validBinding] ++ post)
    final.queue = [] ∧
    ((countId (deliveredEntries final) req.requestId = 1 ∧ countId final.notDelivered req.requestId = 0) ∨
     (countId (deliveredEntries final) req.requestId = 0 ∧ countId final.notDelivered req.requestId = 1)) := by
  let s0 := run (initTurn executor authority) pre
  let s1 := step s0 (.accept req validBinding)
  have hrun : run (initTurn executor authority) (pre ++ [.accept req validBinding] ++ post) = run s1 post := by
    simp [run, List.foldl_append, s0, s1]
  have hwfFinal : WellFormed (run s1 post) := by
    rw [← hrun]
    exact run_preserves_wellFormed _ _ (initTurn_wellFormed executor authority)
  have htermFinal : isTerminal (run s1 post).phase = true := by
    rw [← hrun]
    exact hterm
  have hacc0 : (acceptSteer s0 req validBinding).1 = .accepted := hacc
  have hpos1 : 0 < countId (allEntries s1) req.requestId := by
    have hs1 : s1 = { s0 with queue := s0.queue ++ [req] } := by
      dsimp only [s1, step, acceptSteer]
      dsimp only [acceptSteer] at hacc0
      cases hv : decideAccept (seenOf s0 req) s0.executor (slotOf s0.phase s0.wait) validBinding
          (decide (maxQueue ≤ s0.queue.length))
      · rfl
      all_goals rw [hv] at hacc0; contradiction
    rw [hs1, countId_allEntries_eq]
    dsimp only [deliveredEntries]
    rw [countId_append, countId_singleton]
    simp only [beq_self_eq_true, ↓reduceIte]
    omega
  have hposFinal : 0 < countId (allEntries (run s1 post)) req.requestId :=
    Nat.lt_of_lt_of_le hpos1 (run_preserves_accepted_count s1 post req.requestId)
  dsimp only
  rw [hrun]
  exact steer_unique_disposition (run s1 post) req.requestId hwfFinal htermFinal hposFinal

/-- 性质 2（安全边界送达）：只有在安全边界（`running` ∧ 无等待 ∧ 工具全闭合 ∧ 无待决审批 ∧
无提交中操作 ∧ 流未进行中 ∧ 非计划等待确认态 ∧ 外发有效）且队列非空时才会发生 `steerDelivered`。 -/
theorem steer_delivered_only_at_safe_boundary (s : TurnState) (b : BoundaryFacts)
    (stepNum : Nat) (validEgress : Bool) (n : Nat) (s' : TurnState)
    (h : deliverSteers s b stepNum validEgress = (.delivered n, s')) :
    s.phase = .running ∧
    s.wait = .none ∧
    b.toolsBalanced = true ∧
    b.noPendingApproval = true ∧
    b.noActiveIssuing = true ∧
    b.notStreaming = true ∧
    b.notWaitingPlan = true ∧
    validEgress = true ∧
    0 < n := by
  unfold deliverSteers at h
  cases hq : s.queue with
  | nil => simp [hq, decideDeliver] at h
  | cons x xs =>
    cases hsb : isSafeBoundary (slotOf s.phase s.wait) b with
    | false => simp [hq, hsb, decideDeliver] at h
    | true =>
      cases hve : validEgress with
      | false => simp [hq, hsb, hve, decideDeliver] at h
      | true =>
        simp only [hq, List.isEmpty_cons, Bool.not_false, hsb, hve, decideDeliver] at h
        have hlen : n = xs.length + 1 := by
          cases h
          simp
        simp only [isSafeBoundary, Bool.and_eq_true, beq_iff_eq] at hsb
        rcases hsb with ⟨⟨⟨⟨⟨hslot, htb⟩, hnpa⟩, hnai⟩, hns⟩, hnwp⟩
        have hpw : s.phase = .running ∧ s.wait = .none := by
          revert hslot
          cases s.phase <;> cases s.wait <;> decide
        exact ⟨hpw.1, hpw.2, htb, hnpa, hnai, hns, hnwp, rfl, by omega⟩

/-- 性质 3（停止、失败或提前结束全部退回草稿，绝不自动开启新任务）：
终局时所有排队插话按原序全部转为 `notDelivered`，已送达记录不变，队列清空，且不开启新任务。 -/
theorem steer_stop_or_fail_returns_draft (s : TurnState) (tp : TurnPhase) (s' : TurnState)
    (hTerm : isTerminal tp = true) (hActive : isTerminal s.phase = false) (hNotIdle : s.phase ≠ .idle)
    (h : terminateTurn s tp = (true, s')) :
    s'.phase = tp ∧
    s'.queue = [] ∧
    s'.delivered = s.delivered ∧
    s'.notDelivered = s.notDelivered ++ s.queue ∧
    s'.newTurnsStarted = s.newTurnsStarted := by
  have hIdleBool : (s.phase == .idle) = false := by
    cases hp : s.phase <;> simp [hp] at hNotIdle ⊢
  unfold terminateTurn at h
  simp [hTerm, hActive, hIdleBool] at h
  subst h
  exact ⟨rfl, rfl, rfl, rfl, rfl⟩

/-- 性质 3 推论：插话子系统的任意事件序列永远不会自动开启新任务。 -/
theorem steer_run_never_starts_new_turn (s : TurnState) (es : List SteerEvent) :
    (run s es).newTurnsStarted = s.newTurnsStarted := by
  induction es generalizing s with
  | nil => rfl
  | cons e rest ih =>
    have hstep : (step s e).newTurnsStarted = s.newTurnsStarted := by
      cases e with
      | accept req validBinding =>
        dsimp only [step, acceptSteer]
        cases decideAccept (seenOf s req) s.executor (slotOf s.phase s.wait) validBinding
            (decide (maxQueue ≤ s.queue.length)) <;> rfl
      | deliver b stepNum validEgress =>
        dsimp only [step, deliverSteers]
        cases decideDeliver (!s.queue.isEmpty) (isSafeBoundary (slotOf s.phase s.wait) b) validEgress <;> rfl
      | setPhase nextPhase nextWait =>
        dsimp only [step]
        by_cases h : (isTerminal s.phase || isTerminal nextPhase || nextPhase == .idle) = true
        · simp [h]
        · simp [h]
      | terminate tp =>
        dsimp only [step, terminateTurn]
        by_cases h : (!isTerminal tp || isTerminal s.phase || s.phase == .idle) = true
        · simp [h]
        · simp [h]
    simpa [run, List.foldl_cons, hstep] using ih (step s e)

/-- 性质 4（不赋权）：任意插话受理、送达或终局结算序列绝不改变访问模式、已批准数、模型或外发目的地。 -/
theorem steer_never_escalates_authority (s : TurnState) (es : List SteerEvent) :
    (run s es).authority = s.authority := by
  induction es generalizing s with
  | nil => rfl
  | cons e rest ih =>
    have hstep : (step s e).authority = s.authority := by
      cases e with
      | accept req validBinding =>
        dsimp only [step, acceptSteer]
        cases decideAccept (seenOf s req) s.executor (slotOf s.phase s.wait) validBinding
            (decide (maxQueue ≤ s.queue.length)) <;> rfl
      | deliver b stepNum validEgress =>
        dsimp only [step, deliverSteers]
        cases decideDeliver (!s.queue.isEmpty) (isSafeBoundary (slotOf s.phase s.wait) b) validEgress <;> rfl
      | setPhase nextPhase nextWait =>
        dsimp only [step]
        by_cases h : (isTerminal s.phase || isTerminal nextPhase || nextPhase == .idle) = true
        · simp [h]
        · simp [h]
      | terminate tp =>
        dsimp only [step, terminateTurn]
        by_cases h : (!isTerminal tp || isTerminal s.phase || s.phase == .idle) = true
        · simp [h]
        · simp [h]
    simpa [run, List.foldl_cons, hstep] using ih (step s e)

/-- 性质 4 补充（D-109 #3）：计划模式下等待用户确认计划时，新插话被拒且不改变状态与等待态。 -/
theorem steer_plan_confirm_rejected (s : TurnState) (req : SteerInput) (validBinding : Bool)
    (hExec : s.executor = .longe) (hPhase : s.phase = .waiting) (hWait : s.wait = .planConfirm)
    (hFresh : seenOf s req = .missing) (hValid : validBinding = true) :
    acceptSteer s req validBinding = (.waitingPlanConfirm, s) := by
  simp [acceptSteer, hFresh, hExec, hPhase, hWait, slotOf, hValid, decideAccept]

/-- 性质 4 补充：受理插话绝不解除或改变任何待决审批/等待状态。 -/
theorem steer_accept_preserves_wait_and_authority (s : TurnState) (req : SteerInput) (validBinding : Bool) :
    (acceptSteer s req validBinding).2.wait = s.wait ∧
    (acceptSteer s req validBinding).2.authority = s.authority := by
  dsimp only [acceptSteer]
  cases decideAccept (seenOf s req) s.executor (slotOf s.phase s.wait) validBinding
      (decide (maxQueue ≤ s.queue.length)) <;> exact ⟨rfl, rfl⟩

/-- 性质 5（幂等与有界）：相同 `requestId` + 同指纹幂等返回 `.replayed` 且不改状态；
同 `requestId` + 异指纹返回 `.conflict`；未见过的新请求在队列满上限 `maxQueue` 时被拒且不改状态；
且任意可达状态的队列长度始终不超过 `maxQueue`。 -/
theorem steer_idempotent_and_bounded (s : TurnState) (req : SteerInput) (validBinding : Bool)
    (es : List SteerEvent) (hwf : WellFormed s) :
    (seenOf s req = .same → acceptSteer s req validBinding = (.replayed, s)) ∧
    (seenOf s req = .conflict → acceptSteer s req validBinding = (.conflict, s)) ∧
    (seenOf s req = .missing → maxQueue ≤ s.queue.length →
      (acceptSteer s req validBinding).1 ≠ .accepted ∧ (acceptSteer s req validBinding).2 = s) ∧
    (run s es).queue.length ≤ maxQueue := by
  refine ⟨?_, ?_, ?_, ?_⟩
  · intro hsame
    simp [acceptSteer, hsame, decideAccept]
  · intro hconf
    simp [acceptSteer, hconf, decideAccept]
  · intro hmiss hfull
    have hq : decide (maxQueue ≤ s.queue.length) = true := decide_eq_true hfull
    unfold acceptSteer
    simp only [hmiss, hq]
    cases s.executor with
    | liupei => simp [decideAccept]
    | localAgent => simp [decideAccept]
    | longe =>
      cases validBinding with
      | false => simp [decideAccept]
      | true => cases slotOf s.phase s.wait <;> simp [decideAccept]
  · exact (run_preserves_wellFormed s es hwf).2.1

end Formal.TurnSteering
