/-
# Cordis 锁外执行插件生命周期与 handle 状态发射单调性（#1223，复审 #35）

## 对应 C# 生产代码与成员锚点

### §1 scope 链锁内执行插件代码（#1223 原始修复）
- `src/Cordis/Context.cs` `Context.Plugin(IPlugin, PluginMountPolicy, object?)`：publish 回调只 `Track`，
  返回后才调用启动委托，Apply 因此不在 scope 链锁内执行。
- `src/Cordis/Registry.cs` `Registry.Track`：`_gate` 内只登记图，返回启动委托。
- `src/Cordis/EffectScope.cs` `EffectScope.TryRunWhileHierarchyActive(Action)`：apply 路径持
  root→…→owner 整条链锁。
- `src/Cordis/LockOrder.cs` `LockOrder.AssertPluginCodeAllowed`：DEBUG 下拒绝在任何 scope 锁内运行
  插件代码；对应本节 `pluginCodeAllowed`。

### §2 handle 状态发射单调（#1223 复审 #35）
- `src/Cordis/PluginHandle.cs` `PluginHandle.EmitStatus`：决定（`_statusClosed` / `_disposed` /
  activation 认领）与入队同在 `_stateGate` 内，投递在全部 Cordis 族锁之外。
- `src/Cordis/PluginHandle.cs` `PluginHandle.EnqueueStatusLocked` / `PluginHandle.DrainStatusQueue`：
  单投递者按 FIFO 顺序投递，投递顺序 = 决定顺序。
- `src/Cordis/Registry.cs` `Registry.Track`：启动委托只作 `!handle.IsDisposed` 预检，真正的过期判定在
  `EmitStatus` 的状态锁内——修复前它只有那道锁外预检，于是「判定通过后 unmount 走完」的窗口里
  `Pending` 会落在 `Disposed` 之后。

## 建模假设与抽象
- §1：scope 锁门用 `Nat`（`ScopeId`）表示，链按 root→leaf 排列且必然含 root；
  `chainConflict` 建模「登记方需要获取的门里有一把正被 Apply 方持有」。是否真死锁取决于调用方
  是否同步等待登记，故死锁结论写在该定理的说明里，模型本身只证「冲突必然存在」。
- §2：`EmitState` 是 `PluginHandle` 的状态投影：`closed`=`_statusClosed`、`disposed`=`_disposed`、
  `phase`=`_phase`、`facts`=按投递顺序的 `cordis/fiber-status` 事实序列。
  `EmitState.gate` 照抄 `EmitStatus` 的两道闸门（终态已入队 / 卸载已开始且这是 `Pending`），
  `EmitState.emit` 照抄「决定后追加事实并推进 phase」，`EmitState.emitLegacy` 照抄修复前
  「无闸门、直接写 phase 并投递」。
- 抽象掉 Monitor、任务调度、事件监听器与真异步；`runNew`/`runLegacy` 把任意并发交错投影成一条
  发射序列，再折叠成最终状态。
- 未建模投递队列的并发细节（单投递者与 FIFO 由 `_drainingStatus` 与尾部入队保证）；本节证明的是
  与队列无关的性质：决定顺序一旦含终态，之后不再决定任何非终态。

## 建模边界
`PluginHandle.Phase`（`PluginRowPhase`）与 `FiberPhase` 的映射只取「终态/非终态」这一维；
`Failed`/`Active` 等在闸门里与 `Pending` 同等对待（只有 `Pending` 带 `_disposed` 附加条件），
故 `Phase` 只保留 6 个取值而不区分 `PluginRowPhase` 的其他投影字段。
-/

import LongeFormal.Cordis.LockOrder

namespace LongeFormal.Cordis.ScopeLifecycleLocks

open LongeFormal.Cordis.LockOrder (Lineage ScopeEnterAllowed IsScopeAncestorIn)

/-! ## §1 scope 链锁内执行插件代码 -/

theorem id_contains_of_mem {l : List Nat} {a : Nat} (h : a ∈ l) : l.contains a = true :=
  List.contains_iff_mem.mpr h

/-- 登记方需要获取的门里是否有一把正被 Apply 方持有（非空交集 ⇒ 互等的必要条件）。 -/
def chainConflict (held needed : List Nat) : Bool :=
  needed.any (fun id => held.contains id)

/-- **回归（全称）**：插件代码不在任何 scope 锁内执行时，兄弟 scope 的登记永远不与已持锁冲突。 -/
theorem apply_outside_chain_never_conflicts (needed : List Nat) :
    chainConflict [] needed = false := by
  simp [chainConflict]

/-- **修复前反例（全称）**：Apply 在持 root→…→owner 链锁时执行，兄弟登记要再取它自己的链，
两条链都含 root，于是 Apply 方与登记方互等（#1223 的 `Plugin(...)` 持有 root 门死锁）。 -/
theorem apply_inside_chain_always_conflicts
    (held needed : List Nat) (root : Nat) (hheld : root ∈ held) (hneeded : root ∈ needed) :
    chainConflict held needed = true := by
  unfold chainConflict
  rw [List.any_eq_true]
  exact ⟨root, hneeded, id_contains_of_mem hheld⟩

/-- DEBUG 断言：`LockOrder.AssertPluginCodeAllowed` 在持有任意 scope 锁时失败（`IsHolding` 为真）。 -/
def pluginCodeAllowed (heldChain : List Nat) : Bool := heldChain.isEmpty

theorem plugin_code_rejected_while_holding_a_chain
    (held : List Nat) (h : held ≠ []) : pluginCodeAllowed held = false := by
  simp [pluginCodeAllowed, h]

theorem plugin_code_allowed_without_any_scope_lock : pluginCodeAllowed [] = true := by
  simp [pluginCodeAllowed]

/-! ### §1b `Context.OwnEffect` 的发布动作不得在 publication cut 内执行（#1223 复审 #35 交叉核对）

生产路径：`Context.OwnEffect` 的发布动作实际是「登记另一个 context 的 effect」
（`Longe.Core.SystemPrompt.SystemPromptRegistry.RegisterAssemblyListener` → 该服务自己 context 的
`OnWaterfall`；`Longe.Presets.PresetBoundServices` 的各个 `Register*`、`Longe.Core.Tools` 的
`ToolRegistryContextExtensions` 同型）。发布若在 cut 内执行，就会在持有调用方 scope 链锁时
再取服务方 scope 链锁——两条链互不为祖先，DEBUG 报 `Cordis lock-order violation`
（`bundles-tests` 里 `scoped-tool-guidance` 的 apply 失败就是这个），Release 下是互等风险。
-/

/-- `Context.OwnEffect` 一次调用里的操作项（照 `OwnEffect` / `EffectScope.RegisterEffect` 的实现形状）。 -/
inductive OwnEffectOp where
  /-- 进入 `RegisterEffect` 的 publication cut：取本 context 的整条 scope 链锁。 -/
  | acquireChain
  /-- 在 cut 内登记清理兜底（`EffectRegistration`，disposer = `OwnedEffect.DisposeFromScopeAsync`）。 -/
  | registerCleanup
  /-- 离开 cut，释放 scope 链锁。 -/
  | releaseChain
  /-- 执行调用方给的发布动作。 -/
  | publish
  deriving DecidableEq, Repr

/-- 修复前的操作表：发布动作仍在 cut 内（`RegisterEffect(disposer, () => owned.Publish(publish))`）。 -/
def legacyOps : List OwnEffectOp :=
  [.acquireChain, .registerCleanup, .publish, .releaseChain]

/-- 修复后的操作表：先在 cut 内登记清理，退出 cut 后再发布会。 -/
def fixedOps : List OwnEffectOp :=
  [.acquireChain, .registerCleanup, .releaseChain, .publish]

/-- 单个操作对「当前持有的 scope 门」的作用。 -/
def heldAt (op : OwnEffectOp) (holding callerChain : List Nat) : List Nat :=
  match op with
  | .acquireChain => callerChain
  | .releaseChain => []
  | .registerCleanup => holding
  | .publish => holding

/-- 沿操作表折叠，得到每个操作项**执行时**持有的门。 -/
def heldTrace (callerChain : List Nat) : List OwnEffectOp → List Nat → List (OwnEffectOp × List Nat)
  | [], _ => []
  | op :: rest, holding =>
      let next := heldAt op holding callerChain
      (op, next) :: heldTrace callerChain rest next

/-- 发布动作执行时持有的门（由操作表折叠得到，不是常量）。 -/
def heldAtPublish (ops : List OwnEffectOp) (callerChain : List Nat) : List Nat :=
  match (heldTrace callerChain ops []).find? (fun entry => entry.1 = OwnEffectOp.publish) with
  | some entry => entry.2
  | none => []

/-- 操作表是否「先登记清理、后发布」（兜底不能因为挪动顺序而丢失）。 -/
def cleanupBeforePublish (ops : List OwnEffectOp) : Bool :=
  go false ops
  where
    /-- 折叠「是否已登记清理」；只有 `publish` 分支读 `seen`。 -/
    go : Bool → List OwnEffectOp → Bool
      | _, [] => true
      | _seen, .registerCleanup :: rest => go true rest
      | seen, .publish :: rest => seen && go seen rest
      | seen, _ :: rest => go seen rest

/-- **修复前（全称）**：旧操作表在发布时持有的正是调用方的整条 scope 链。 -/
theorem legacy_publish_holds_the_caller_chain (callerChain : List Nat) :
    heldAtPublish legacyOps callerChain = callerChain := by
  simp [heldAtPublish, legacyOps, heldTrace, heldAt]

/-- **回归（全称）**：新操作表在发布时不持任何 scope 门。 -/
theorem fixed_publish_holds_no_gate (callerChain : List Nat) :
    heldAtPublish fixedOps callerChain = [] := by
  simp [heldAtPublish, fixedOps, heldTrace, heldAt]

/-- **回归**：两种顺序都仍然「先登记清理、后发布」，兜底没有被挪丢。 -/
theorem both_orders_register_cleanup_before_publish :
    cleanupBeforePublish legacyOps = true ∧ cleanupBeforePublish fixedOps = true := by
  decide

/-- **修复前反例（全称）**：只要调用方链里有一把门不是服务方 scope 的祖先（兄弟子树即如此），
在 cut 内发布的登记就会被 `LockOrder.Enter` 判成乱序。 -/
theorem legacy_own_effect_publish_nests_a_sibling_chain
    (w : Lineage) (callerChain : List Nat) (service : Nat)
    (h : ∃ gate, gate ∈ callerChain ∧ gate ∉ w.lex service) :
    ScopeEnterAllowed w.lex (heldAtPublish legacyOps callerChain) service = false := by
  rw [legacy_publish_holds_the_caller_chain]
  obtain ⟨gate, hmem, hnot⟩ := h
  unfold ScopeEnterAllowed IsScopeAncestorIn
  have hall : ((callerChain.all fun g => (w.lex service).contains g) = true) →
      (w.lex service).contains gate = true :=
    fun hc => List.all_eq_true.mp hc gate hmem
  cases hcase : (callerChain.all fun g => (w.lex service).contains g) with
  | false => rfl
  | true => exact absurd (List.contains_iff_mem.mp (hall hcase)) hnot

/-- **回归定理（全称）**：发布动作在 cut 之外执行后，无论服务方在哪个兄弟子树，
这次登记都不再嵌套任何 scope 链锁。 -/
theorem fixed_own_effect_publish_takes_no_gate
    (w : Lineage) (callerChain : List Nat) (service : Nat) :
    ScopeEnterAllowed w.lex (heldAtPublish fixedOps callerChain) service = true := by
  rw [fixed_publish_holds_no_gate]
  simp [ScopeEnterAllowed]

/-- 具体交错：root(0) 下两个兄弟 scope——调用方 1、服务方 2。
旧顺序发布时持 `[0, 1]` 去登记 2 的 effect（判为乱序），新顺序不持任何门。 -/
def siblingLineage : Lineage :=
  { lex := fun id => match id with
      | 0 => [0]
      | 1 => [1, 0]
      | 2 => [2, 0]
      | _ => []
    rt := fun id => match id with
      | 0 => [0]
      | 1 => [1, 0]
      | 2 => [2, 0]
      | _ => [] }

-- `#eval` 证据：(false, true)
#eval (ScopeEnterAllowed siblingLineage.lex (heldAtPublish legacyOps [0, 1]) 2,
  ScopeEnterAllowed siblingLineage.lex (heldAtPublish fixedOps [0, 1]) 2)

/-- **修复前反例（最小实例）**：同一交错下旧顺序被判乱序，新顺序放行。 -/
theorem sibling_publish_witness :
    ScopeEnterAllowed siblingLineage.lex (heldAtPublish legacyOps [0, 1]) 2 = false
      ∧ ScopeEnterAllowed siblingLineage.lex (heldAtPublish fixedOps [0, 1]) 2 = true := by
  decide

/-! ### §1c 发布移出 cut 后的竞态兜底（`OwnedEffect.Publish` 的发布后复核） -/

/-- `OwnedEffect` 的可观察状态：清理是否已开始、已发布资源、仍然存活的资源。 -/
structure OwnedState where
  /-- `OwnedEffect._disposed`：清理已开始。 -/
  disposed : Bool
  /-- `OwnedEffect._resource`：最近一次发布的资源。 -/
  resource : Option Nat
  /-- 仍然存活（尚未被释放）的资源。 -/
  live : List Nat

/-- `OwnedEffect.Publish`：先发布，再按 `_disposed` 复核（为真则立即释放刚发布的资源）。 -/
def OwnedState.publishFixed (s : OwnedState) (id : Nat) : OwnedState :=
  let published := { s with resource := some id }
  if published.disposed then
    { published with resource := none }
  else
    { published with live := id :: published.live }

/-- **回归定理（全称）**：清理已经开始时，发布出去立刻就被释放——把发布移出 cut 不会泄漏资源。 -/
theorem fixed_publish_after_cleanup_started_leaks_nothing
    (s : OwnedState) (id : Nat) (h : s.disposed = true) :
    (s.publishFixed id).resource = none
      ∧ (s.publishFixed id).live = s.live := by
  unfold OwnedState.publishFixed
  simp [h]

/-- **回归定理（全称）**：清理尚未开始时，发布出去的资源留在存活集合里，交给清理回收。 -/
theorem fixed_publish_before_cleanup_keeps_the_resource
    (s : OwnedState) (id : Nat) (h : s.disposed = false) :
    (s.publishFixed id).resource = some id
      ∧ id ∈ (s.publishFixed id).live := by
  unfold OwnedState.publishFixed
  simp [h]

/-! ## §2 handle 状态发射单调 -/

inductive Phase where
  | pending | loading | active | failed | unloading | disposed
  deriving DecidableEq, Repr, BEq

structure EmitState where
  closed : Bool
  disposed : Bool
  phase : Phase
  facts : List Phase
  deriving DecidableEq, Repr

def EmitState.gate (s : EmitState) (p : Phase) : Option Phase :=
  if p = Phase.disposed then some Phase.disposed
  else if s.closed then none
  else if p = Phase.pending then (if s.disposed then none else some p)
  else some p

def EmitState.emit (s : EmitState) (p : Phase) : EmitState :=
  match s.gate p with
  | none => s
  | some q =>
      { closed := s.closed || decide (q = Phase.disposed),
        disposed := s.disposed,
        phase := q,
        facts := s.facts ++ [q] }

def EmitState.emitLegacy (s : EmitState) (p : Phase) : EmitState :=
  { closed := s.closed || decide (p = Phase.disposed),
    disposed := s.disposed,
    phase := p,
    facts := s.facts ++ [p] }

def EmitState.markDisposed (s : EmitState) : EmitState := { s with disposed := true }

def runNew (s : EmitState) (steps : List Phase) : EmitState := steps.foldl EmitState.emit s

def NoResurface : List Phase → Bool
  | [] => true
  | p :: rest => if p = Phase.disposed then rest.all (fun q => decide (q = Phase.disposed)) else NoResurface rest

def initial : EmitState := { closed := false, disposed := false, phase := .pending, facts := [] }

/-- `Registry.Track` 返回的启动委托：`handle.Pending is not null` 的判定已在此之前完成，迟到的
发射沿用它（这正是修复前不再复核的竞态窗口）。 -/
def trackDelegate
    (emit : EmitState → Phase → EmitState) (decidedPending : Bool) (s : EmitState) : EmitState :=
  if decidedPending then emit s Phase.pending else s

/-- 交错剧本（修复前）：判定 pending 通过 → 并发 unmount 走完（Unloading、Disposed 已投递）
→ 迟到的启动委托再发 Pending。 -/
def legacyStale : EmitState :=
  trackDelegate EmitState.emitLegacy true
    (EmitState.emitLegacy
      (EmitState.emitLegacy initial.markDisposed Phase.unloading) Phase.disposed)

/-- 同一交错剧本（修复后）。 -/
def newStale : EmitState :=
  trackDelegate EmitState.emit true
    (EmitState.emit (EmitState.emit initial.markDisposed Phase.unloading) Phase.disposed)

#eval (legacyStale.facts, legacyStale.phase)
#eval (newStale.facts, newStale.phase)

/-- **修复前反例**：同一交错下 `Disposed` 之后又投递了 `Pending`，且 `_phase` 从终态回退。 -/
theorem legacy_stale_pending_after_terminal_resurfaces :
    NoResurface legacyStale.facts = false ∧ legacyStale.phase = Phase.pending := by
  decide

/-- **回归定理**：同一交错下修复后的闸门丢弃迟到的 `Pending`，终态与事实序列都不回退。 -/
theorem new_stale_pending_after_terminal_is_dropped :
    NoResurface newStale.facts = true ∧ newStale.phase = Phase.disposed := by
  decide

theorem gate_some_of_ne_terminal (s : EmitState) (p : Phase)
    (hp : p ≠ Phase.disposed) (hc : s.closed = false)
    (hnp : ¬ (p = Phase.pending ∧ s.disposed = true)) :
    s.gate p = some p := by
  unfold EmitState.gate
  by_cases hpp : p = Phase.pending
  · have hd : s.disposed = false := by
      cases h : s.disposed with
      | false => rfl
      | true => exact absurd ⟨hpp, h⟩ hnp
    simp [hc, hpp, hd]
  · simp [hp, hc, hpp]

theorem gate_none_after_terminal (s : EmitState) (p : Phase)
    (hc : s.closed = true) (hp : p ≠ Phase.disposed) :
    s.gate p = none := by
  unfold EmitState.gate
  simp [hp, hc]

theorem gate_none_on_late_pending (s : EmitState)
    (hd : s.disposed = true) (ho : s.closed = false) :
    s.gate Phase.pending = none := by
  unfold EmitState.gate
  simp [hd, ho]

/-- 终态已入队后，任何非终态事实都被闸门丢弃（对任意状态、任意非终态阶段全称）。 -/
theorem new_rejects_every_nonterminal_after_terminal
    (s : EmitState) (p : Phase) (hclosed : s.closed = true) (hp : p ≠ Phase.disposed) :
    s.emit p = s := by
  unfold EmitState.emit
  rw [gate_none_after_terminal s p hclosed hp]

/-- 卸载已开始但终态尚未入队时，迟到的 `Pending` 同样被丢弃（`Registry.Track` 的窗口）。 -/
theorem new_rejects_pending_after_disposal_started
    (s : EmitState) (hdisposed : s.disposed = true) (hopen : s.closed = false) :
    s.emit Phase.pending = s := by
  unfold EmitState.emit
  rw [gate_none_on_late_pending s hdisposed hopen]

theorem noResurface_append_terminal (l : List Phase) :
    NoResurface l = true → NoResurface (l ++ [Phase.disposed]) = true := by
  induction l with
  | nil => intro _; simp [NoResurface]
  | cons p rest ih =>
      intro h
      by_cases hp : p = Phase.disposed
      · simp only [NoResurface, List.cons_append, ite_eq_left hp] at h ⊢
        rw [List.all_append]
        simp [h]
      · simp only [NoResurface, List.cons_append, ite_eq_right hp] at h ⊢
        exact ih h

theorem noResurface_append_nonterminal (l : List Phase) (p : Phase)
    (hp : p ≠ Phase.disposed)
    (hall : l.all (fun q => decide (q ≠ Phase.disposed)) = true)
    (hres : NoResurface l = true) :
    NoResurface (l ++ [p]) = true := by
  induction l with
  | nil => simp [NoResurface, hp]
  | cons q rest ih =>
      simp only [List.all_cons, Bool.and_eq_true] at hall
      obtain ⟨hq, hrest⟩ := hall
      have hq' : q ≠ Phase.disposed := of_decide_eq_true hq
      simp only [NoResurface, List.cons_append, ite_eq_right hq']
      exact ih hrest (by simpa [NoResurface, ite_eq_right hq'] using hres)

/-- 修复后状态的可观察不变量：事实序列不回退、终态吸收 `phase`、
以及「终态未入队 ⇒ 序列里没有终态」（由闸门保证）。 -/
def Invariant (s : EmitState) : Prop :=
  NoResurface s.facts = true
    ∧ (s.closed = true → s.phase = Phase.disposed)
    ∧ (s.closed = false → s.facts.all (fun q => decide (q ≠ Phase.disposed)) = true)

theorem emit_passes (s : EmitState) (p : Phase) (hp : p ≠ Phase.disposed) (hc : s.closed = false)
    (hnp : ¬ (p = Phase.pending ∧ s.disposed = true)) :
    s.emit p = { closed := false, disposed := s.disposed, phase := p, facts := s.facts ++ [p] } := by
  unfold EmitState.emit
  rw [gate_some_of_ne_terminal s p hp hc hnp]
  simp [hp, hc]

theorem emit_preserves_invariant (s : EmitState) (p : Phase) (h : Invariant s) :
    Invariant (s.emit p) := by
  obtain ⟨hres, hclosed, hopen⟩ := h
  by_cases hp : p = Phase.disposed
  · subst hp
    have hdec : s.gate Phase.disposed = some Phase.disposed := by
      unfold EmitState.gate
      simp
    unfold EmitState.emit
    rw [hdec]
    refine ⟨noResurface_append_terminal s.facts hres, ?_, ?_⟩
    · intro _; rfl
    · intro hc; simp at hc
  · cases hs : s.closed with
    | true =>
        rw [new_rejects_every_nonterminal_after_terminal s p hs hp]
        exact ⟨hres, hclosed, hopen⟩
    | false =>
        cases hd : s.disposed with
        | false =>
            rw [emit_passes s p hp hs (by simp [hd])]
            refine ⟨noResurface_append_nonterminal s.facts p hp (hopen hs) hres, ?_, ?_⟩
            · intro hbad; simp at hbad
            · intro _
              rw [List.all_append]
              simp only [Bool.and_eq_true]
              exact ⟨hopen hs, by simp [hp]⟩
        | true =>
            by_cases hpp : p = Phase.pending
            · have hgoal : s.emit p = s := by
                rw [hpp]
                exact new_rejects_pending_after_disposal_started s hd hs
              rw [hgoal]
              exact ⟨hres, hclosed, hopen⟩
            · rw [emit_passes s p hp hs (by simp [hpp])]
              refine ⟨noResurface_append_nonterminal s.facts p hp (hopen hs) hres, ?_, ?_⟩
              · intro hbad; simp at hbad
              · intro _
                rw [List.all_append]
                simp only [Bool.and_eq_true]
                exact ⟨hopen hs, by simp [hp]⟩

theorem trace_preserves (s : EmitState) (steps : List Phase) (h : Invariant s) :
    Invariant (runNew s steps) := by
  induction steps generalizing s with
  | nil => exact h
  | cons p rest ih => exact ih (s.emit p) (emit_preserves_invariant s p h)

theorem initial_invariant : Invariant initial := by
  refine ⟨?_, ?_, ?_⟩
  · simp [initial, NoResurface]
  · intro hc; simp [initial] at hc
  · intro _; simp [initial]

/-- **回归定理（全称）**：修复后的规则对任意初始状态、任意发射序列都保持可观察不变量，
因此 `Disposed` 之后再不会被任何非终态事实覆盖。 -/
theorem new_trace_preserves_invariant (s : EmitState) (steps : List Phase) (h : Invariant s) :
    Invariant (runNew s steps) :=
  trace_preserves s steps h

/-- **回归定理（全称）**：任意发射序列下都不会出现「终态之后又发非终态」。 -/
theorem new_trace_no_resurface (s : EmitState) (steps : List Phase) (h : Invariant s) :
    NoResurface (runNew s steps).facts = true :=
  (trace_preserves s steps h).1

/-- **回归定理（全称）**：终态一旦入队，`_phase` 永远停在 `disposed`。 -/
theorem new_trace_terminal_absorbs_phase (s : EmitState) (steps : List Phase) (h : Invariant s)
    (hclosed : (runNew s steps).closed = true) :
    (runNew s steps).phase = Phase.disposed :=
  (trace_preserves s steps h).2.1 hclosed

/-- **回归定理（全称）**：迟到的启动委托在终态已入队后不再产生任何事实。 -/
theorem new_track_delegate_drops_stale_pending
    (s : EmitState) (h : s.closed = true) :
    trackDelegate EmitState.emit true s = s := by
  unfold trackDelegate
  simp [new_rejects_every_nonterminal_after_terminal s Phase.pending h (by decide)]

/-- 新 mount 从 `initial` 出发的任意生命周期发射序列都不回退。 -/
theorem new_lifecycle_trace_no_resurface (steps : List Phase) :
    NoResurface (runNew initial steps).facts = true :=
  new_trace_no_resurface initial steps initial_invariant

/-- 新 mount 从 `initial` 出发一旦进入终态，`phase` 就停在 `disposed`。 -/
theorem new_lifecycle_trace_terminal (steps : List Phase)
    (hclosed : (runNew initial steps).closed = true) :
    (runNew initial steps).phase = Phase.disposed :=
  new_trace_terminal_absorbs_phase initial steps initial_invariant hclosed


/-! ### §2b 投递协议的多线程小步模型（#1223 复审 #35 返工）

`PluginHandle.DrainStatusQueue` 的正确性依赖两件事：**同一 handle 只有一个投递者**，以及
**派发顺序 = 入队顺序**。这里把协议建成小步状态机：共享的队列 `queue` / 投递者标志 `draining`、
两个线程各自的投递者身份 `drainer0`/`drainer1` 与「已出队未派发」的 `latch0`/`latch1`，
以及可观察的 `enqueued`/`delivered` 序列。`DeliveryReach legacy s` 的构造子逐条对应
`EnqueueStatusLocked`（入队）、成为投递者（`_drainingStatus` 为 false 的那一次入队）、
`DrainStatusQueue` 的取队首/派发/队列空复位，以及旧规则 `finally` 的无条件复位
（`DeliveryReach.staleReset`，只在 `legacy = true` 时可用）。

- 反例（旧规则）：`delivery_legacy_two_drainers_reachable` 给出真实可达的两个投递者状态；
  `delivery_legacy_order_breaks` 给出同一交错下派发顺序不再等于入队顺序。
- 回归（新规则，对任意交错全称）：`delivery_fixed_at_most_one_drainer`（至多一个投递者）、
  `delivery_fixed_order`（已派发序列恒为入队序列的前缀）、
  `delivery_fixed_rejects_stale_reset`（没有 `finally` 式复位这条边）。
- 建模假设：一次入队与「是否成为投递者」拆成两步（`enqueue0`/`enqueue1` 与 `claim0`/`claim1`），
  这是真实原子步骤的超集，因此安全性质对真实交错同样成立；取队首与派发拆成两步
  （`take`/`deliver`）才是两个投递者能造成倒序的真实原因。抽象掉 Monitor、调度器与监听器本身。
-/

structure Delivery where
  enqueued : List Phase
  queue : List Phase
  draining : Bool
  drainer0 : Bool
  drainer1 : Bool
  latch0 : Option Phase
  latch1 : Option Phase
  delivered : List Phase
  deriving DecidableEq, Repr

def deliveryLatches (s : Delivery) : List Phase :=
  (match s.latch0 with | some a => [a] | none => []) ++
  (match s.latch1 with | some a => [a] | none => [])

def deliveryInitial : Delivery :=
  { enqueued := [], queue := [], draining := false, drainer0 := false, drainer1 := false,
    latch0 := none, latch1 := none, delivered := [] }

def DeliveryInv (s : Delivery) : Prop :=
  (s.drainer0 = false ∨ s.drainer1 = false)
    ∧ (s.draining = true ↔ (s.drainer0 = true ∨ s.drainer1 = true))
    ∧ s.enqueued = s.delivered ++ deliveryLatches s ++ s.queue
    ∧ (s.latch0 = none ∨ s.drainer0 = true)
    ∧ (s.latch1 = none ∨ s.drainer1 = true)

inductive DeliveryReach (legacy : Bool) : Delivery → Prop where
  | init : DeliveryReach legacy deliveryInitial
  | enqueue0 {s : Delivery} (p : Phase) : DeliveryReach legacy s →
      DeliveryReach legacy { s with enqueued := s.enqueued ++ [p], queue := s.queue ++ [p] }
  | enqueue1 {s : Delivery} (p : Phase) : DeliveryReach legacy s →
      DeliveryReach legacy { s with enqueued := s.enqueued ++ [p], queue := s.queue ++ [p] }
  | claim0 {s : Delivery} : DeliveryReach legacy s → s.draining = false →
      DeliveryReach legacy { s with draining := true, drainer0 := true }
  | claim1 {s : Delivery} : DeliveryReach legacy s → s.draining = false →
      DeliveryReach legacy { s with draining := true, drainer1 := true }
  | take0 {s : Delivery} (p : Phase) (rest : List Phase) :
      DeliveryReach legacy s → s.drainer0 = true → s.latch0 = none → s.queue = p :: rest →
      DeliveryReach legacy { s with queue := rest, latch0 := some p }
  | take1 {s : Delivery} (p : Phase) (rest : List Phase) :
      DeliveryReach legacy s → s.drainer1 = true → s.latch1 = none → s.queue = p :: rest →
      DeliveryReach legacy { s with queue := rest, latch1 := some p }
  | deliver0 {s : Delivery} (p : Phase) : DeliveryReach legacy s → s.latch0 = some p →
      DeliveryReach legacy { s with latch0 := none, delivered := s.delivered ++ [p] }
  | deliver1 {s : Delivery} (p : Phase) : DeliveryReach legacy s → s.latch1 = some p →
      DeliveryReach legacy { s with latch1 := none, delivered := s.delivered ++ [p] }
  | leave0 {s : Delivery} : DeliveryReach legacy s → s.drainer0 = true → s.latch0 = none →
      s.queue = [] → DeliveryReach legacy { s with drainer0 := false, draining := false }
  | leave1 {s : Delivery} : DeliveryReach legacy s → s.drainer1 = true → s.latch1 = none →
      s.queue = [] → DeliveryReach legacy { s with drainer1 := false, draining := false }
  | staleReset {s : Delivery} : legacy = true → DeliveryReach legacy s →
      DeliveryReach legacy { s with draining := false }


def deliveryOrderPreserved (s : Delivery) : Bool :=
  decide (s.delivered = s.enqueued.take s.delivered.length)

theorem deliveryInitial_inv : DeliveryInv deliveryInitial := by
  refine ⟨?_, ?_, ?_, ?_, ?_⟩ <;> simp [deliveryInitial, deliveryLatches]

set_option maxHeartbeats 1000000 in
theorem delivery_reach_inv {st : Delivery} (h : DeliveryReach false st) : DeliveryInv st := by
  induction h with
  | init => exact deliveryInitial_inv
  | enqueue0 p prev ih =>
      rename_i s
      obtain ⟨hsingle, hflag, hlist, hx0, hx1⟩ := ih
      refine ⟨hsingle, hflag, ?_, hx0, hx1⟩
      rw [hlist]; simp [deliveryLatches, List.append_assoc]
  | enqueue1 p prev ih =>
      rename_i s
      obtain ⟨hsingle, hflag, hlist, hx0, hx1⟩ := ih
      refine ⟨hsingle, hflag, ?_, hx0, hx1⟩
      rw [hlist]; simp [deliveryLatches, List.append_assoc]
  | claim0 prev hd ih =>
      rename_i s
      obtain ⟨hsingle, hflag, hlist, hx0, hx1⟩ := ih
      have hb0 : s.drainer0 = false := by
        by_cases h0 : s.drainer0 = true
        · exact absurd (hflag.mpr (Or.inl h0)) (by simp [hd])
        · simpa using h0
      have hb1 : s.drainer1 = false := by
        by_cases h1 : s.drainer1 = true
        · exact absurd (hflag.mpr (Or.inr h1)) (by simp [hd])
        · simpa using h1
      have hl1 : s.latch1 = none := by
        match hx1 with
        | Or.inl hl => exact hl
        | Or.inr hd1 => exact absurd hd1 (by simp [hb1])
      refine ⟨Or.inr hb1, ?_, hlist, ?_, ?_⟩
      · simp
      · exact Or.inr (by simp)
      · exact Or.inl hl1
  | claim1 prev hd ih =>
      rename_i s
      obtain ⟨hsingle, hflag, hlist, hx0, hx1⟩ := ih
      have hb0 : s.drainer0 = false := by
        by_cases h0 : s.drainer0 = true
        · exact absurd (hflag.mpr (Or.inl h0)) (by simp [hd])
        · simpa using h0
      have hb1 : s.drainer1 = false := by
        by_cases h1 : s.drainer1 = true
        · exact absurd (hflag.mpr (Or.inr h1)) (by simp [hd])
        · simpa using h1
      have hl0 : s.latch0 = none := by
        match hx0 with
        | Or.inl hl => exact hl
        | Or.inr hd0 => exact absurd hd0 (by simp [hb0])
      refine ⟨Or.inl hb0, ?_, hlist, ?_, ?_⟩
      · simp
      · exact Or.inl hl0
      · exact Or.inr (by simp)
  | take0 p rest prev hd hl hq ih =>
      rename_i s
      obtain ⟨hsingle, hflag, hlist, hx0, hx1⟩ := ih
      have hb1 : s.drainer1 = false := by
        match hsingle with
        | Or.inl h => exact absurd hd (by simp [h])
        | Or.inr h => exact h
      have hl1 : s.latch1 = none := by
        match hx1 with
        | Or.inl hl => exact hl
        | Or.inr hd1 => exact absurd hd1 (by simp [hb1])
      rw [hq] at hlist
      refine ⟨Or.inr hb1, ?_, ?_, ?_, ?_⟩
      · simpa using hflag
      · rw [hlist]; simp [deliveryLatches, hl, hl1, List.append_assoc]
      · exact Or.inr hd
      · exact Or.inl hl1
  | take1 p rest prev hd hl hq ih =>
      rename_i s
      obtain ⟨hsingle, hflag, hlist, hx0, hx1⟩ := ih
      have hb0 : s.drainer0 = false := by
        match hsingle with
        | Or.inl h => exact h
        | Or.inr h => exact absurd hd (by simp [h])
      have hl0 : s.latch0 = none := by
        match hx0 with
        | Or.inl hl => exact hl
        | Or.inr hd0 => exact absurd hd0 (by simp [hb0])
      rw [hq] at hlist
      refine ⟨Or.inl hb0, ?_, ?_, ?_, ?_⟩
      · simpa using hflag
      · rw [hlist]; simp [deliveryLatches, hl, hl0, List.append_assoc]
      · exact Or.inl hl0
      · exact Or.inr hd
  | deliver0 p prev hl ih =>
      rename_i s
      obtain ⟨hsingle, hflag, hlist, hx0, hx1⟩ := ih
      have hd0 : s.drainer0 = true := by
        match hx0 with
        | Or.inl h => exact absurd h (by simp [hl])
        | Or.inr h => exact h
      have hb1 : s.drainer1 = false := by
        match hsingle with
        | Or.inl h => exact absurd hd0 (by simp [h])
        | Or.inr h => exact h
      have hl1 : s.latch1 = none := by
        match hx1 with
        | Or.inl h => exact h
        | Or.inr h => exact absurd h (by simp [hb1])
      refine ⟨hsingle, hflag, ?_, ?_, hx1⟩
      · rw [hlist]; simp [deliveryLatches, hl, hl1, List.append_assoc]
      · exact Or.inl rfl
  | deliver1 p prev hl ih =>
      rename_i s
      obtain ⟨hsingle, hflag, hlist, hx0, hx1⟩ := ih
      have hd1 : s.drainer1 = true := by
        match hx1 with
        | Or.inl h => exact absurd h (by simp [hl])
        | Or.inr h => exact h
      have hb0 : s.drainer0 = false := by
        match hsingle with
        | Or.inl h => exact h
        | Or.inr h => exact absurd hd1 (by simp [h])
      have hl0 : s.latch0 = none := by
        match hx0 with
        | Or.inl h => exact h
        | Or.inr h => exact absurd h (by simp [hb0])
      refine ⟨hsingle, hflag, ?_, hx0, ?_⟩
      · rw [hlist]; simp [deliveryLatches, hl, hl0, List.append_assoc]
      · exact Or.inl rfl
  | leave0 prev hd hl hq ih =>
      rename_i s
      obtain ⟨hsingle, hflag, hlist, hx0, hx1⟩ := ih
      have hd1 : s.drainer1 = false := by
        match hsingle with
        | Or.inl h => exact absurd hd (by simp [h])
        | Or.inr h => exact h
      refine ⟨Or.inl rfl, ?_, hlist, ?_, hx1⟩
      · constructor
        · intro h; exact absurd h (by simp)
        · intro h; rcases h with h0 | h1
          · simp at h0
          · simp [hd1] at h1
      · exact Or.inl hl
  | leave1 prev hd hl hq ih =>
      rename_i s
      obtain ⟨hsingle, hflag, hlist, hx0, hx1⟩ := ih
      have hd0 : s.drainer0 = false := by
        match hsingle with
        | Or.inl h => exact h
        | Or.inr h => exact absurd hd (by simp [h])
      refine ⟨Or.inr rfl, ?_, hlist, hx0, ?_⟩
      · constructor
        · intro h; exact absurd h (by simp)
        · intro h; rcases h with h0 | h1
          · simp [hd0] at h0
          · simp at h1
      · exact Or.inl hl
  | staleReset hlegacy prev ih =>
      cases hlegacy


/-! ### 旧规则的并发交错：两个投递者同时存在，派发顺序与入队顺序不一致 -/

def d0 : Delivery := deliveryInitial

def d1 : Delivery :=
  { d0 with enqueued := d0.enqueued ++ [Phase.disposed], queue := d0.queue ++ [Phase.disposed] }

def d2 : Delivery := { d1 with draining := true, drainer0 := true }

def d3 : Delivery := { d2 with queue := [], latch0 := some Phase.disposed }

def d4 : Delivery := { d3 with latch0 := none, delivered := d3.delivered ++ [Phase.disposed] }

def d5 : Delivery := { d4 with drainer0 := false, draining := false }

def d6 : Delivery :=
  { d5 with enqueued := d5.enqueued ++ [Phase.pending], queue := d5.queue ++ [Phase.pending] }

def d7 : Delivery := { d6 with draining := true, drainer1 := true }

def d8 : Delivery := { d7 with draining := false }

def d9 : Delivery :=
  { d8 with enqueued := d8.enqueued ++ [Phase.loading], queue := d8.queue ++ [Phase.loading] }

def d10 : Delivery := { d9 with draining := true, drainer0 := true }

def d11 : Delivery := { d10 with queue := [Phase.loading], latch1 := some Phase.pending }

def d12 : Delivery := { d11 with queue := [], latch0 := some Phase.loading }

def d13 : Delivery := { d12 with latch0 := none, delivered := d12.delivered ++ [Phase.loading] }

def d14 : Delivery := { d13 with latch1 := none, delivered := d13.delivered ++ [Phase.pending] }

theorem delivery_legacy_chain : DeliveryReach true d14 := by
  have s1 : DeliveryReach true d1 := DeliveryReach.enqueue0 _ DeliveryReach.init
  have s2 : DeliveryReach true d2 := DeliveryReach.claim0 s1 (by decide)
  have s3 : DeliveryReach true d3 := DeliveryReach.take0 Phase.disposed [] s2 (by decide) (by decide) (by decide)
  have s4 : DeliveryReach true d4 := DeliveryReach.deliver0 Phase.disposed s3 (by decide)
  have s5 : DeliveryReach true d5 := DeliveryReach.leave0 s4 (by decide) (by decide) (by decide)
  have s6 : DeliveryReach true d6 := DeliveryReach.enqueue1 _ s5
  have s7 : DeliveryReach true d7 := DeliveryReach.claim1 s6 (by decide)
  have s8 : DeliveryReach true d8 := DeliveryReach.staleReset rfl s7
  have s9 : DeliveryReach true d9 := DeliveryReach.enqueue0 _ s8
  have s10 : DeliveryReach true d10 := DeliveryReach.claim0 s9 (by decide)
  have s11 : DeliveryReach true d11 := DeliveryReach.take1 Phase.pending [Phase.loading] s10 (by decide) (by decide) (by decide)
  have s12 : DeliveryReach true d12 := DeliveryReach.take0 Phase.loading [] s11 (by decide) (by decide) (by decide)
  have s13 : DeliveryReach true d13 := DeliveryReach.deliver0 Phase.loading s12 (by decide)
  exact DeliveryReach.deliver1 Phase.pending s13 (by decide)

/-- **修复前反例**：旧规则下 `finally` 无条件复位标志，允许同一 handle 同时存在两个投递者。 -/
theorem delivery_legacy_two_drainers_reachable :
    ∃ s : Delivery, DeliveryReach true s ∧ s.drainer0 = true ∧ s.drainer1 = true :=
  ⟨d14, delivery_legacy_chain, by decide, by decide⟩

/-- **修复前反例**：同一交错下派发顺序（`loading` 先于 `pending`）不再等于入队顺序。 -/
theorem delivery_legacy_order_breaks :
    ∃ s : Delivery, DeliveryReach true s ∧ deliveryOrderPreserved s = false :=
  ⟨d14, delivery_legacy_chain, by decide⟩

/-! ### 修复后：投递者至多一个、派发顺序等于入队顺序（对任意交错全称） -/

/-- **回归定理（全称）**：修复后的规则下，任意可达状态至多只有一个投递者。 -/
theorem delivery_fixed_at_most_one_drainer {s : Delivery} (h : DeliveryReach false s) :
    s.drainer0 = false ∨ s.drainer1 = false :=
  (delivery_reach_inv h).1

/-- **回归定理（全称）**：修复后的规则下，任意可达状态的已派发序列都是入队序列的前缀——
多线程派发不会把后来的事实投到更早的事实之前。 -/
theorem delivery_fixed_order {s : Delivery} (h : DeliveryReach false s) : deliveryOrderPreserved s = true := by
  have hq := (delivery_reach_inv h).2.2.1
  unfold deliveryOrderPreserved
  rw [hq]
  simp [List.append_assoc]

/-- **回归定理（全称）**：修复后的规则不允许 `finally` 式的无条件复位（模型里根本没有这条边）。 -/
theorem delivery_fixed_rejects_stale_reset : ¬ DeliveryReach false d14 := by
  intro h
  have := delivery_fixed_at_most_one_drainer h
  have h0 : d14.drainer0 = true := by decide
  have h1 : d14.drainer1 = true := by decide
  rw [h0, h1] at this
  exact absurd this (by simp)


end LongeFormal.Cordis.ScopeLifecycleLocks
