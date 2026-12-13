/-!
# Cordis StartupCoordinator — root 启动单一结局、disposal 栅栏与 RunWhenReady 认领互斥

## 1. 对应 C# 源文件与成员锚点
- `src/Cordis/ContextStartup.cs`
  - `StartupCoordinator.StartAsync`：`Created → Starting` 只由首个调用者完成并创建
    唯一 `_startup` TCS；`Starting`/`Ready`/`Failed` 加入同一任务；`Disposing`/`Disposed`
    拒绝（`DisposedBeforeStartup`）。
  - `StartupCoordinator.RunWhenReady`：`Created`/`Starting` 入队，`Ready` 立即运行，
    `Failed` 抛粘滞失败，`Disposing`/`Disposed` 抛 `ObjectDisposedException`（不入队）。
  - `StartupCoordinator.MarkDisposing` / `MarkDisposed`：`Disposing` 吸收；
    `_startup?.TrySetException`，取消全部未认领登记。
  - `StartupCoordinator.RunStartupAsync`：仅 `_phase == Starting` 且全部登记已 drain
    才置 `Ready` 并 `TrySetResult`；失败时 `Starting → Failed`，非 `Starting`（已
    Disposing）只记录失败；`finally` 取消孤儿登记并 `TrySetException`。
  - `StartupCoordinator.Registration.TryClaim` / `Complete` / `Fail` / `CancelPending`：
    `Pending → Claimed` 与 `Pending → Cancelled` 由同一 CAS 互斥；`Completion` 用
    `TrySet*`，先写者胜。

## 2. 建模假设
- 每个 `lock (_gate)` 临界区与每个 CAS 是一个原子转移；`TaskCompletionSource.TrySet*`
  建模为“`none` 才写入”的 `trySet`。
- 登记表建模为 `Nat → Reg` 的槽位函数（`absent` 表示尚未登记），`count` 是下一个
  空槽；C# 在 `Ready` 后清空 `_registrations` 只影响簿记，不影响已返回给调用方的
  `Completion`，因此模型保留槽位以便陈述逐登记性质。
- owner scope 卸载导致的 `CancelPending`（effect disposer / `TryClaim` 观察到 owner
  不活跃）建模为任意时刻可发生的 `cancel i`。
- `drainOk` 的前提“没有 `pending`/`claimed` 登记”对应 drain 循环逐个认领并等待
  `Settled`：C# 在 `_drainIndex >= _registrations.Count` 时才置 `Ready`。

## 3. 抽象掉了什么
- `AsyncLocal` 启动帧（`IsWithinActiveStartup` 的自等待拒绝）、`ready` 事件派发、
  quiescence 登记、`internal/error` 发射与 correlation、失败聚合（`AggregateException`）、
  `ExceptionDispatchInfo` 的抛出细节；`Failed` 时 `RunWhenReady` 的同步抛出建模为拒绝。

## 4. 结果
- `startup_outcome_sticky`：启动结局一旦确定，任何后续事件不再改变（所有调用方共享）。
- `disposing_absorbing`：进入 `Disposing`/`Disposed` 后不再回到任何启动阶段。
- `ready_implies_success` / `success_after_disposing_impossible`：`Ready` 必然伴随成功
  结局；若 `MarkDisposing` 早于成功，结局永远不是成功（disposal 栅栏）。
- `register_rejected_after_disposing`：disposal 开始后登记不入表。
- `claim_cancel_exclusive` / `cancelled_never_ran` / `completion_sticky`：同一登记的
  回调运行与取消互斥，`Completion` 至多写一次，已取消的登记绝不执行回调。
- 本模块未发现缺陷（审查结论见 Cordis 补全报告）。
-/

namespace LongeFormal.Cordis.StartupCoordinator

inductive Phase
  | created | starting | ready | failed | disposing | disposed
  deriving Repr, DecidableEq

inductive Outcome
  | ok | fail | canceled
  deriving Repr, DecidableEq

inductive RegState
  | absent | pending | claimed | finished | cancelled
  deriving Repr, DecidableEq

structure Reg where
  state : RegState := .absent
  ran : Bool := false
  completion : Option Outcome := none
  deriving Repr, DecidableEq

def trySet (o : Option Outcome) (v : Outcome) : Option Outcome :=
  match o with
  | none => some v
  | some x => some x

structure SS where
  phase : Phase := .created
  startup : Option Outcome := none
  regs : Nat → Reg := fun _ => {}
  count : Nat := 0

inductive Ev
  | start
  | register
  | claim (i : Nat)
  | cancel (i : Nat)
  | finish (i : Nat) (ok : Bool)
  | drainOk
  | drainFail
  | markDisposing
  | markDisposed

def isDisposing : Phase → Bool
  | .disposing | .disposed => true
  | _ => false

def update (f : Nat → Reg) (i : Nat) (g : Reg → Reg) : Nat → Reg :=
  fun j => if j = i then g (f j) else f j

/-- `CancelPending`：只有 `Pending` 可以被取消。 -/
def cancelReg (r : Reg) : Reg :=
  if r.state = .pending then { r with state := .cancelled, completion := trySet r.completion .canceled }
  else r

/-- `TryClaim` 成功并开始执行回调。 -/
def claimReg (r : Reg) : Reg :=
  if r.state = .pending then { r with state := .claimed, ran := true } else r

/-- `Complete` / `Fail`：只在已认领后发生。 -/
def finishReg (ok : Bool) (r : Reg) : Reg :=
  if r.state = .claimed then
    { r with state := .finished, completion := trySet r.completion (if ok then .ok else .fail) }
  else r

def allSettled (s : SS) : Bool :=
  (List.range s.count).all fun j => (s.regs j).state != .pending && (s.regs j).state != .claimed

def markDisposingS (s : SS) : SS :=
  if isDisposing s.phase then s
  else { s with phase := .disposing, startup := trySet s.startup .fail,
                regs := fun j => cancelReg (s.regs j) }

def step (s : SS) : Ev → SS
  | .start => if s.phase = .created then { s with phase := .starting } else s
  | .register =>
    match s.phase with
    | .created | .starting | .ready =>
      { s with regs := update s.regs s.count (fun _ => { state := .pending }), count := s.count + 1 }
    | _ => s
  | .claim i => if i < s.count then { s with regs := update s.regs i claimReg } else s
  | .cancel i => if i < s.count then { s with regs := update s.regs i cancelReg } else s
  | .finish i ok => if i < s.count then { s with regs := update s.regs i (finishReg ok) } else s
  | .drainOk =>
    if s.phase = .starting ∧ allSettled s = true then
      { s with phase := .ready, startup := trySet s.startup .ok }
    else s
  | .drainFail =>
    if s.phase = .starting then { s with phase := .failed, startup := trySet s.startup .fail }
    else if isDisposing s.phase then { s with startup := trySet s.startup .fail }
    else s
  | .markDisposing => markDisposingS s
  | .markDisposed => { markDisposingS s with phase := .disposed }

def run (s : SS) (es : List Ev) : SS := es.foldl step s

theorem trySet_some (x v : Outcome) : trySet (some x) v = some x := rfl

theorem trySet_sticky {o : Option Outcome} {x : Outcome} (h : o = some x) (v : Outcome) :
    trySet o v = some x := by subst h; rfl

/-! ## 启动结局与 disposal 栅栏 -/

theorem markDisposingS_startup (s : SS) (x : Outcome) (h : s.startup = some x) :
    (markDisposingS s).startup = some x := by
  unfold markDisposingS; split <;> simp [h, trySet]

theorem step_startup_sticky (s : SS) (e : Ev) (x : Outcome) (h : s.startup = some x) :
    (step s e).startup = some x := by
  cases e <;> simp only [step]
  case start => split <;> simp [h]
  case register => split <;> simp [h]
  case claim i => split <;> simp [h]
  case cancel i => split <;> simp [h]
  case finish i ok => split <;> simp [h]
  case drainOk => split <;> simp [h, trySet]
  case drainFail => split <;> (try split) <;> simp [h, trySet]
  case markDisposing => exact markDisposingS_startup s x h
  case markDisposed => exact markDisposingS_startup s x h

/-- 启动结局粘滞：所有调用方观察同一终态。 -/
theorem startup_outcome_sticky (es : List Ev) :
    ∀ s x, s.startup = some x → (run s es).startup = some x := by
  induction es with
  | nil => intro s x h; exact h
  | cons e es ih => intro s x h; exact ih _ x (step_startup_sticky s e x h)

theorem markDisposingS_phase (s : SS) : isDisposing (markDisposingS s).phase = true := by
  unfold markDisposingS; split
  · assumption
  · rfl

theorem step_disposing (s : SS) (e : Ev) (h : isDisposing s.phase = true) :
    isDisposing (step s e).phase = true := by
  have hs : s.phase ≠ .created ∧ s.phase ≠ .starting ∧ s.phase ≠ .ready := by
    cases hp : s.phase <;> simp_all [isDisposing]
  cases e <;> simp only [step]
  case start => simp [hs.1, h]
  case register =>
    cases hp : s.phase <;> simp_all [isDisposing]
  case claim i => split <;> simp [h]
  case cancel i => split <;> simp [h]
  case finish i ok => split <;> simp [h]
  case drainOk => simp [hs.2.1, h]
  case drainFail => simp [hs.2.1, h]
  case markDisposing => exact markDisposingS_phase s
  case markDisposed => rfl

/-- disposal 吸收：一旦开始，永不回到 `Created`/`Starting`/`Ready`/`Failed`。 -/
theorem disposing_absorbing (es : List Ev) :
    ∀ s, isDisposing s.phase = true → isDisposing (run s es).phase = true := by
  induction es with
  | nil => intro s h; exact h
  | cons e es ih => intro s h; exact ih _ (step_disposing s e h)

/-- 阶段/结局不变量：启动前结局未定；`Ready` 必伴随成功结局。 -/
def PhaseInv (s : SS) : Prop :=
  (s.phase = .created → s.startup = none) ∧
  (s.phase = .starting → s.startup = none) ∧
  (s.phase = .ready → s.startup = some .ok)

theorem markDisposingS_phaseInv (s : SS) (h : PhaseInv s) : PhaseInv (markDisposingS s) := by
  unfold markDisposingS
  split
  · exact h
  · simp [PhaseInv]

theorem step_phaseInv (s : SS) (e : Ev) (h : PhaseInv s) : PhaseInv (step s e) := by
  obtain ⟨hc, hs, hr⟩ := h
  cases e <;> simp only [step]
  case start =>
    split
    · rename_i hp; exact ⟨by simp, fun _ => hc hp, by simp⟩
    · exact ⟨hc, hs, hr⟩
  case register => split <;> exact ⟨hc, hs, hr⟩
  case claim i => split <;> exact ⟨hc, hs, hr⟩
  case cancel i => split <;> exact ⟨hc, hs, hr⟩
  case finish i ok => split <;> exact ⟨hc, hs, hr⟩
  case drainOk =>
    split
    · rename_i hp
      have hn := hs hp.1
      refine ⟨by simp, by simp, fun _ => ?_⟩
      simp [hn, trySet]
    · exact ⟨hc, hs, hr⟩
  case drainFail =>
    split
    · simp [PhaseInv]
    · split
      · rename_i hp1 hp2
        refine ⟨?_, ?_, ?_⟩ <;> intro hp <;> simp only at hp <;> simp [hp, isDisposing] at hp2
      · exact ⟨hc, hs, hr⟩
  case markDisposing => exact markDisposingS_phaseInv s ⟨hc, hs, hr⟩
  case markDisposed =>
    have := markDisposingS_phaseInv s ⟨hc, hs, hr⟩
    simp [PhaseInv]

theorem phaseInv_run (es : List Ev) : ∀ s, PhaseInv s → PhaseInv (run s es) := by
  induction es with
  | nil => intro s h; exact h
  | cons e es ih => intro s h; exact ih _ (step_phaseInv s e h)

theorem phaseInv_init : PhaseInv {} := by simp [PhaseInv]

/-- 从初始状态出发的任意迹：`Ready` 必然伴随成功结局。 -/
theorem ready_implies_success (es : List Ev) :
    (run {} es).phase = .ready → (run {} es).startup = some .ok :=
  (phaseInv_run es {} phaseInv_init).2.2

/-- disposal 栅栏：若 `MarkDisposing` 真正发生（此前不在 disposal）时尚未成功，
    此后任意迹上结局都不是成功。 -/
theorem success_after_disposing_impossible (s : SS) (es : List Ev)
    (hfresh : isDisposing s.phase = false) (hnot : s.startup ≠ some .ok) :
    (run (markDisposingS s) es).startup ≠ some .ok := by
  have hm : ∃ x, (markDisposingS s).startup = some x ∧ x ≠ .ok := by
    unfold markDisposingS
    simp only [hfresh, Bool.false_eq_true, ite_false]
    cases hst : s.startup with
    | none => exact ⟨.fail, rfl, by decide⟩
    | some x => exact ⟨x, rfl, fun hx => hnot (by rw [hst, hx])⟩
  obtain ⟨x, hx, hne⟩ := hm
  rw [startup_outcome_sticky es _ x hx]
  intro h; exact hne (Option.some.inj h)

/-- 具体迹：启动中途 disposal 后，即便 drain 收尾，结局也只能是失败。 -/
example : (run {} [.start, .register, .claim 0, .markDisposing, .finish 0 true, .drainOk]).startup
    = some .fail := by decide

/-- 具体迹：未认领登记被 disposal 取消，其后的认领不再执行回调。 -/
example : ((run {} [.start, .register, .markDisposing, .claim 0]).regs 0).ran = false := by decide

/-- disposal 开始后登记不入表（`RunWhenReady` 抛 `ObjectDisposedException`）。 -/
theorem register_rejected_after_disposing (s : SS) (h : isDisposing s.phase = true) :
    (step s .register).count = s.count := by
  simp only [step]
  cases hp : s.phase <;> simp_all [isDisposing]

/-! ## 登记认领互斥 -/

/-- 单个登记的不变量。 -/
def RegInv (r : Reg) : Prop :=
  (r.state = .absent → r.ran = false ∧ r.completion = none) ∧
  (r.state = .pending → r.ran = false ∧ r.completion = none) ∧
  (r.state = .claimed → r.ran = true ∧ r.completion = none) ∧
  (r.state = .finished → r.ran = true ∧ r.completion ≠ none ∧ r.completion ≠ some .canceled) ∧
  (r.state = .cancelled → r.ran = false ∧ r.completion = some .canceled)

theorem regInv_cancel (r : Reg) (h : RegInv r) : RegInv (cancelReg r) := by
  unfold cancelReg
  split
  · rename_i hp
    have := h.2.1 hp
    simp [RegInv, this, trySet]
  · exact h

theorem regInv_claim (r : Reg) (h : RegInv r) : RegInv (claimReg r) := by
  unfold claimReg
  split
  · rename_i hp
    have := h.2.1 hp
    simp [RegInv, this]
  · exact h

theorem regInv_finish (ok : Bool) (r : Reg) (h : RegInv r) : RegInv (finishReg ok r) := by
  unfold finishReg
  split
  · rename_i hp
    have := h.2.2.1 hp
    cases ok <;> simp [RegInv, this, trySet]
  · exact h

theorem regInv_fresh : RegInv { state := .pending } := by simp [RegInv]

/-- 全局不变量：每个槽位满足 `RegInv`，`count` 之外的槽位未被使用。 -/
def Inv (s : SS) : Prop :=
  (∀ j, RegInv (s.regs j)) ∧ (∀ j, s.count ≤ j → s.regs j = {})

theorem inv_update (s : SS) (i : Nat) (g : Reg → Reg) (hg : ∀ r, RegInv r → RegInv (g r))
    (h : Inv s) (hi : i < s.count) :
    Inv { s with regs := update s.regs i g } := by
  refine ⟨fun j => ?_, fun j hj => ?_⟩
  · simp only [update]; split
    · exact hg _ (h.1 j)
    · exact h.1 j
  · simp only at hj
    simp only [update]
    have : j ≠ i := by omega
    simp [this, h.2 j hj]

theorem step_inv (s : SS) (e : Ev) (h : Inv s) : Inv (step s e) := by
  cases e <;> simp only [step]
  case start => split <;> exact h
  case register =>
    have hreg : Inv { s with regs := update s.regs s.count (fun _ => { state := .pending }),
                              count := s.count + 1 } := by
      refine ⟨fun j => ?_, fun j hj => ?_⟩
      · simp only [update]; split
        · exact regInv_fresh
        · exact h.1 j
      · simp only [update]
        have : j ≠ s.count := by simp at hj; omega
        simp only [this, ite_false]
        exact h.2 j (by simp at hj; omega)
    split <;> first | exact hreg | exact h
  case claim i => split
                  · exact inv_update s i _ regInv_claim h (by assumption)
                  · exact h
  case cancel i => split
                   · exact inv_update s i _ regInv_cancel h (by assumption)
                   · exact h
  case finish i ok => split
                      · exact inv_update s i _ (regInv_finish ok) h (by assumption)
                      · exact h
  case drainOk => split <;> exact ⟨h.1, h.2⟩
  case drainFail => split
                    · exact ⟨h.1, h.2⟩
                    · split <;> exact ⟨h.1, h.2⟩
  case markDisposing =>
    unfold markDisposingS; split
    · exact h
    · refine ⟨fun j => regInv_cancel _ (h.1 j), fun j hj => ?_⟩
      simp only at hj ⊢
      rw [h.2 j hj]; rfl
  case markDisposed =>
    unfold markDisposingS; split
    · exact ⟨h.1, h.2⟩
    · refine ⟨fun j => regInv_cancel _ (h.1 j), fun j hj => ?_⟩
      simp only at hj ⊢
      rw [h.2 j hj]; rfl

theorem inv_run (es : List Ev) : ∀ s, Inv s → Inv (run s es) := by
  induction es with
  | nil => intro s h; exact h
  | cons e es ih => intro s h; exact ih _ (step_inv s e h)

theorem inv_init : Inv {} := by
  refine ⟨fun j => ?_, fun j _ => rfl⟩
  simp [RegInv]

/-- 同一登记的回调执行与取消互斥（`TryClaim` 与 `CancelPending` 共享一个 CAS）。 -/
theorem claim_cancel_exclusive (es : List Ev) (j : Nat) :
    ¬ (((run {} es).regs j).ran = true ∧ ((run {} es).regs j).state = .cancelled) := by
  intro ⟨hran, hc⟩
  have := ((inv_run es {} inv_init).1 j).2.2.2.2 hc
  rw [this.1] at hran; exact Bool.false_ne_true hran

/-- 已取消的登记以 canceled 结局完成，绝不执行回调。 -/
theorem cancelled_never_ran (es : List Ev) (j : Nat)
    (hc : ((run {} es).regs j).state = .cancelled) :
    ((run {} es).regs j).ran = false ∧ ((run {} es).regs j).completion = some .canceled :=
  ((inv_run es {} inv_init).1 j).2.2.2.2 hc

theorem step_completion_sticky (s : SS) (e : Ev) (i : Nat) (x : Outcome)
    (hi : i < s.count) (hx : (s.regs i).completion = some x) :
    i < (step s e).count ∧ ((step s e).regs i).completion = some x := by
  have hcancel : (cancelReg (s.regs i)).completion = some x := by
    unfold cancelReg; split <;> simp [hx, trySet]
  have hclaim : (claimReg (s.regs i)).completion = some x := by
    unfold claimReg; split <;> simp [hx]
  have hfinish : ∀ ok, (finishReg ok (s.regs i)).completion = some x := by
    intro ok; unfold finishReg; split <;> simp [hx, trySet]
  cases e <;> simp only [step]
  case start => split <;> exact ⟨hi, hx⟩
  case register =>
    split
    all_goals first
      | exact ⟨hi, hx⟩
      | (refine ⟨by simp; omega, ?_⟩
         simp only [update]
         have : i ≠ s.count := by omega
         simp [this, hx])
  case claim k =>
    split
    · refine ⟨hi, ?_⟩; simp only [update]; split
      · rename_i he; subst he; exact hclaim
      · exact hx
    · exact ⟨hi, hx⟩
  case cancel k =>
    split
    · refine ⟨hi, ?_⟩; simp only [update]; split
      · rename_i he; subst he; exact hcancel
      · exact hx
    · exact ⟨hi, hx⟩
  case finish k ok =>
    split
    · refine ⟨hi, ?_⟩; simp only [update]; split
      · rename_i he; subst he; exact hfinish ok
      · exact hx
    · exact ⟨hi, hx⟩
  case drainOk => split <;> exact ⟨hi, hx⟩
  case drainFail => split
                    · exact ⟨hi, hx⟩
                    · split <;> exact ⟨hi, hx⟩
  case markDisposing =>
    unfold markDisposingS; split
    · exact ⟨hi, hx⟩
    · exact ⟨hi, hcancel⟩
  case markDisposed =>
    unfold markDisposingS; split
    · exact ⟨hi, hx⟩
    · exact ⟨hi, hcancel⟩

/-- 登记的 `Completion` 至多写一次：一旦确定，任意后续迹不改变。 -/
theorem completion_sticky (es : List Ev) :
    ∀ s i x, i < s.count → (s.regs i).completion = some x →
      ((run s es).regs i).completion = some x := by
  induction es with
  | nil => intro s i x _ hx; exact hx
  | cons e es ih =>
    intro s i x hi hx
    have ⟨hi', hx'⟩ := step_completion_sticky s e i x hi hx
    exact ih _ i x hi' hx'

end LongeFormal.Cordis.StartupCoordinator
