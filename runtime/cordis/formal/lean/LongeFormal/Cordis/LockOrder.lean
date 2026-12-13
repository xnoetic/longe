/-!
# Cordis 核心锁序 — EffectScope 链锁 → Registry._gate → PluginHandle._stateGate（#1076）

## 1. 对应 C# 源文件与成员锚点
- `src/Cordis/LockOrder.cs`：`LockRank`（`Scope = 1`、`Registry = 2`、`PluginState = 3`）与
  `LockOrder.Enter` 的 DEBUG 持锁栈断言（重入放行；scope 只允许祖先→后代；其余同级或逆序即违例）。
- `src/Cordis/EffectScope.cs`
  - `EffectScope.TryRunWhileHierarchyActive`：root→leaf 逐层 `lock (scope._gate)`，action 在最内层执行。
  - `EffectScope.RegisterEffect`：`publish()` 只登记；`Context` 在返回后启动生命周期，禁止锁内插件代码。
  - `EffectScope.State`：修复前 `lock (_gate) { return _state; }`；修复后 `volatile` 字段无锁读。
- `src/Cordis/Registry.cs`
  - `Registry.PreparePublicationBatchCommit`：scope 链锁内 `lock (_gate)`（边 1，允许方向）。
  - `Registry.SetOwnedAsync` / `Registry.PrepareSatisfiedPluginsLocked`：`_gate` 内读
    `handle.ParentScope.IsDisposed`（修复前经 `State` 取 scope 锁 = 边 2，倒置）。
  - `Registry.Track` / `PrepareRestart` / `RemoveRegistrationAsync`：`_gate` 内
    `handle.PrepareReconcile`（取 `_stateGate`，边 4，允许方向）。
- `src/Cordis/PluginHandle.cs`
  - `PluginHandle.Activate`：`_stateGate` 内读 `_parent.Scope.IsDisposed`（修复前边 3，倒置）。
  - `PluginHandle.PrepareReconcile`：`_stateGate` 内 `CleanupCauses.Add`（叶子锁）。
  - `PluginHandle.ApplySafely`：`AssertPluginCodeAllowed` 拒绝在 scope 锁内运行 Apply。

## 2. 建模假设
- 锁抽象为 `Lock`：scope 锁带祖先链深度 `depth`（root = 0）与身份，`Registry._gate` 全 root 唯一，
  `_stateGate` 带 handle 身份，叶子锁（`EventService._gate`、`CleanupCauseSet._gate`、
  `ServiceRegistration._gate`、`ContextStartup._gate`）统一为 `leaf`。
- 规约键 `key`：`(族等级, 深度)` 字典序。scope 链锁只沿祖先链向更深处获取，这一点由
  `TryRunWhileHierarchyActive` 的构造与 DEBUG 祖先方向检查共同保证；插件代码必须在链外执行。
- 线程快照 `Thread`：已持有的锁 `held` 与正在等待（尚未持有、非重入）的锁 `waiting`。
  等待图边 `WaitsOn a b`：`a` 等待的锁正被 `b` 持有。死锁 = 等待图上的环。
- 修复前/后的「持有→获取」边表逐条对应上面的 C# 成员；修复只删除了 scope 锁出现在
  `Registry`/`PluginState` 之后的两类边（状态读改为无锁 volatile 读）。

## 3. 抽象掉了什么
- Monitor 的公平性、调度器与实际阻塞时长；`async` 续体（任何 `await` 都不在 `lock` 体内）。
- 锁内读到的 scope 状态只是快照这一数据层面事实：修复前读完即释放 scope 锁，同样只是快照，
  因此改为 volatile 读不改变任何判定的语义（由 xUnit `LockOrderTests` 与既有激活图测试覆盖）。
- 叶子锁内部不再取任何三族锁（代码审查前提），叶子锁之间的相对顺序不建模。

## 4. 结果
- 修复前反例：`legacy_table_has_inversion`（边表中存在违反键序的获取，`decide`）与
  `legacy_two_thread_deadlock`（`SetOwnedAsync` 持 `Registry._gate` 等 scope P，
  `PreparePublicationBatchCommit` 持 root→P 链等 `Registry._gate`，构成长度 2 的等待环）。
- 修复后：`fixed_table_disciplined`（全部获取边严格递增，`decide`）、
  `waitPath_key_lt`（守规线程的等待路径上等待键严格递增）与
  `no_wait_cycle`（任意多个守规线程的等待图无环，即不会死锁）。
- `fixed_table_threads_disciplined`：边表中的每条获取边实例化为线程快照后都满足守规前提，
  把一般定理落到具体 C# 路径上。
-/

namespace LongeFormal.Cordis.LockOrder

/-- Cordis 核心锁的抽象。 -/
inductive Lock where
  /-- `EffectScope._gate`：`depth` 为祖先链深度（root = 0），`id` 区分同深度的不同 scope。 -/
  | scope (depth : Nat) (id : Nat)
  /-- `Registry._gate`：root 级唯一。 -/
  | registry
  /-- `PluginHandle._stateGate`：每个 handle 一把。 -/
  | state (handle : Nat)
  /-- 叶子锁：锁内不再取三族锁。 -/
  | leaf (id : Nat)
  deriving DecidableEq, Repr

/-- 规约键：`(族等级, 深度)`，与 `LockRank` 数值一致（叶子锁排在最后）。 -/
def key : Lock → Nat × Nat
  | .scope d _ => (1, d)
  | .registry  => (2, 0)
  | .state _   => (3, 0)
  | .leaf _    => (4, 0)

/-- 字典序严格小于。 -/
def KeyLt (a b : Nat × Nat) : Prop := a.1 < b.1 ∨ (a.1 = b.1 ∧ a.2 < b.2)

instance (a b : Nat × Nat) : Decidable (KeyLt a b) := by
  unfold KeyLt; exact inferInstance

theorem keyLt_irrefl (a : Nat × Nat) : ¬ KeyLt a a := by
  unfold KeyLt; omega

theorem keyLt_trans {a b c : Nat × Nat} (h₁ : KeyLt a b) (h₂ : KeyLt b c) : KeyLt a c := by
  unfold KeyLt at *; omega

/-! ## 「持有 → 获取」边表 -/

/-- 一条代码路径上的获取：在持有 `held` 时去取 `acquires`。 -/
structure Acq where
  site : String
  held : List Lock
  acquires : Lock
  deriving Repr

/-- 一条获取是否守规：所取锁的键严格大于每把已持有锁的键。 -/
def Acq.ok (a : Acq) : Bool := a.held.all (fun h => decide (KeyLt (key h) (key a.acquires)))

/-- 两层祖先链（root → P）与一个 dependent handle 的代表实例。 -/
def root : Lock := .scope 0 0
def scopeP : Lock := .scope 1 1
def stateH : Lock := .state 7

/-- 修复后仍存在的全部跨族获取边（允许方向）。 -/
def fixedTable : List Acq :=
  [ -- TryRunWhileHierarchyActive：root→leaf 逐层取锁
    { site := "EffectScope.TryRunWhileHierarchyActive", held := [root], acquires := scopeP },
    -- MarkTreeUnloadingLocked：持父锁取子锁
    { site := "EffectScope.MarkTreeUnloading", held := [root], acquires := scopeP },
    -- 边 1：发布批次在链锁内取 Registry._gate
    { site := "Registry.PreparePublicationBatchCommit", held := [root, scopeP], acquires := .registry },
    -- RegisterEffect.publish → Context.Provide → Registry.Provide
    { site := "EffectScope.RegisterEffect/Registry.Provide", held := [root, scopeP], acquires := .registry },
    -- Registry.Provide → PrepareSatisfiedPluginsLocked → PrepareReconcile（链锁 + Registry 内）
    { site := "Registry.Provide/PluginHandle.PrepareReconcile", held := [root, scopeP, .registry], acquires := stateH },
    -- PublicationBatchCommit 内 tryActivate → TryActivateForPublication
    { site := "PluginHandle.TryActivateForPublication", held := [root, scopeP, .registry], acquires := stateH },
    -- 边 4：Registry._gate → _stateGate
    { site := "Registry.SetOwnedAsync/PrepareReconcile", held := [.registry], acquires := stateH },
    { site := "Registry.Track/PrepareReconcile", held := [.registry], acquires := stateH },
    { site := "Registry.PrepareRestart/PrepareReconcile", held := [.registry], acquires := stateH },
    { site := "Registry.RemoveRegistrationAsync/PrepareReconcile", held := [.registry], acquires := stateH },
    -- 叶子锁
    { site := "PluginHandle.PrepareReconcile/CleanupCauseSet.Add", held := [.registry, stateH], acquires := .leaf 0 },
    { site := "Context.On/EventService.Add", held := [root, scopeP], acquires := .leaf 1 },
    { site := "Context.RunWhenReady/ContextStartup", held := [root, scopeP], acquires := .leaf 2 } ]

/-- 修复前额外存在的倒置边：scope 状态读在 `Registry._gate` / `_stateGate` 内取 scope 锁。 -/
def legacyInversions : List Acq :=
  [ { site := "Registry.SetOwnedAsync/EffectScope.State", held := [.registry], acquires := scopeP },
    { site := "Registry.PrepareSatisfiedPluginsLocked/EffectScope.State", held := [.registry], acquires := scopeP },
    { site := "PluginHandle.Activate/EffectScope.State", held := [stateH], acquires := scopeP } ]

def legacyTable : List Acq := fixedTable ++ legacyInversions

/-- **修复前反例（边表）**：存在违反键序的获取。 -/
theorem legacy_table_has_inversion : legacyTable.any (fun a => !a.ok) = true := by decide

/-- 三条倒置边全部违规。 -/
theorem legacy_inversions_all_violate : legacyInversions.all (fun a => !a.ok) = true := by decide

/-- **修复后**：边表中的每条获取都严格递增。 -/
theorem fixed_table_disciplined : fixedTable.all Acq.ok = true := by decide

/-! ## 等待图与无环性 -/

/-- 线程快照：已持有的锁与正在等待的锁。 -/
structure Thread where
  held : List Lock
  waiting : Lock
  deriving Repr

/-- 守规：等待的锁严格大于每把已持有的锁。 -/
def Disciplined (t : Thread) : Prop := ∀ h ∈ t.held, KeyLt (key h) (key t.waiting)

/-- 等待图边：`a` 等待的锁正被 `b` 持有。 -/
def WaitsOn (a b : Thread) : Prop := a.waiting ∈ b.held

/-- 线程集合 `S` 内的非空等待路径。 -/
inductive WaitPath (S : Thread → Prop) : Thread → Thread → Prop where
  | edge {a b : Thread} : S a → S b → WaitsOn a b → WaitPath S a b
  | step {a b c : Thread} : S a → WaitsOn a b → WaitPath S b c → WaitPath S a c

theorem WaitPath.start_mem {S : Thread → Prop} {a b : Thread} : WaitPath S a b → S a
  | .edge ha _ _ => ha
  | .step ha _ _ => ha

/-- 守规线程的等待路径上，等待键严格递增。 -/
theorem waitPath_key_lt {S : Thread → Prop} (hS : ∀ t, S t → Disciplined t) :
    ∀ {a b : Thread}, WaitPath S a b → KeyLt (key a.waiting) (key b.waiting)
  | _, _, .edge _ hb hw => hS _ hb _ hw
  | _, _, .step _ hw rest =>
    keyLt_trans (hS _ rest.start_mem _ hw) (waitPath_key_lt hS rest)

/-- **无死锁**：任意多个守规线程构成的等待图没有环。 -/
theorem no_wait_cycle {S : Thread → Prop} (hS : ∀ t, S t → Disciplined t) (a : Thread) :
    ¬ WaitPath S a a :=
  fun h => keyLt_irrefl _ (waitPath_key_lt hS h)

/-- 一条获取边对应的线程快照。 -/
def Acq.thread (a : Acq) : Thread := { held := a.held, waiting := a.acquires }

theorem disciplined_of_ok (a : Acq) (h : a.ok = true) : Disciplined a.thread := by
  intro x hx
  simp only [Acq.ok, List.all_eq_true, decide_eq_true_eq] at h
  exact h x hx

/-- 修复后边表实例化出的线程全部守规，因此由它们组成的任意等待图都无环。 -/
theorem fixed_table_threads_disciplined : ∀ a ∈ fixedTable, Disciplined a.thread := by
  intro a ha
  apply disciplined_of_ok
  have h := fixed_table_disciplined
  simp only [List.all_eq_true] at h
  exact h a ha

theorem fixed_table_no_wait_cycle (t : Thread) :
    ¬ WaitPath (fun x => ∃ a ∈ fixedTable, x = a.thread) t t := by
  apply no_wait_cycle
  rintro x ⟨a, ha, rfl⟩
  exact fixed_table_threads_disciplined a ha

/-! ## 修复前的两线程死锁剧本 -/

/-- 线程 A：`SetOwnedAsync` 持 `Registry._gate`，读 candidate 父 scope P 的状态（旧 `State` 取锁）。 -/
def threadA : Thread := { held := [.registry], waiting := scopeP }

/-- 线程 B：P 子树内 apply 完成，`PreparePublicationBatchCommit` 持 root→P 链，等 `Registry._gate`。 -/
def threadB : Thread := { held := [root, scopeP], waiting := .registry }

def legacyPair (t : Thread) : Prop := t = threadA ∨ t = threadB

/-- **修复前死锁**：A 与 B 互等，等待图出现长度 2 的环。 -/
theorem legacy_two_thread_deadlock : WaitPath legacyPair threadA threadA := by
  refine .step (Or.inl rfl) (b := threadB) ?_ (.edge (Or.inr rfl) (Or.inl rfl) ?_)
  · show scopeP ∈ [root, scopeP]; decide
  · show Lock.registry ∈ [Lock.registry]; decide

/-- 反例中的线程 A 正是不守规的那一方（它对应被修复删除的倒置边）。 -/
theorem legacy_threadA_undisciplined : ¬ Disciplined threadA := by
  intro h
  exact absurd (h .registry (by decide)) (by decide)



/-! ## scope 血缘判定：运行期父指针 vs 创建期不可变血缘（#1223 复审 #35）

### 对应 C# 生产代码

- `src/Cordis/LockOrder.cs` `LockOrder.IsScopeAncestor`：修复前沿 `EffectScope.RuntimeParent` 向上走，
  修复后改为调用 `EffectScope.IsLexicalSelfOrAncestorOf`（不读运行期父指针）。
- `src/Cordis/EffectScope.cs` `EffectScope.IsLexicalSelfOrAncestorOf`：创建期固定的血缘判定；
  血缘节点只存 `ScopeId`，不存 scope 引用。
- `src/Cordis/EffectScope.cs` `EffectScope.DisposeCoreAsync`：其 finally 只持子 scope 的 `_gate`
  就把 `_parent` 清成 `null`——这就是本节的 `Lineage.dispose` 转移。
- `src/Cordis/EffectScope.cs` `EffectScope.TryRunWhileHierarchyActive`：先按运行期父指针快照整条
  祖先链，再逐层加锁；`LockOrder.Enter` 在取得子锁时才做祖先判定。快照与判定之间的
  并发 `DisposeCoreAsync` 就是本节模型的交错。

### 建模假设与抽象

- 一个 scope 用 `Nat` 身份（`ScopeId`）表示；祖先链用 `List Nat`（自身 → … → root）表示，
  正好对应 `_lexicalLineage` 链表与「沿 `RuntimeParent` 走出的链」两者。
- `rt`（运行期链）在创建时等于 `lex`（创建期链），此后只能被 `DisposeCoreAsync` 把自己截成
  `[self]`；所以「运行期链是创建期链的子序列」在生产中是恒真不变量（父指针从不被改写）。
  本模型把它作为定理的显式前提，不假设它自动成立。
- 抽象掉 Monitor 的公平性、`Enter` 的其他族等级（Registry / PluginState / 叶子锁）、
  重入放行（`ReferenceEquals(gate)` 命中即返回）与线程本地持锁栈本身；
  `ScopeEnterAllowed` 只建模「已持有一串 scope 门后取一把 scope 门」这一条判定，
  即 `LockOrder.Enter` 内对每条已持有 scope 门的 `IsScopeAncestor` 合取。
-/

/-- scope 的两种祖先链视图（均含自身，按自身 → … → root 排列）。 -/
structure Lineage where
  /-- 创建期血缘链（`EffectScope._lexicalLineage`）：创建后不可变。 -/
  lex : Nat → List Nat
  /-- 运行期父指针链（沿 `EffectScope.RuntimeParent` 走出的链）：可被并发 dispose 截断。 -/
  rt : Nat → List Nat

/-- `EffectScope.IsScopeAncestor` 的判定：沿给定链检查 `ancestor` 是否出现（含自身）。 -/
def IsScopeAncestorIn (chain : Nat → List Nat) (ancestor descendant : Nat) : Bool :=
  (chain descendant).contains ancestor

/-- `LockOrder.Enter` 对「已持有一串 scope 门后取一把 scope 门」的判定：
每把已持有的门都必须是待取 scope 的自身或祖先。 -/
def ScopeEnterAllowed (chain : Nat → List Nat) (held : List Nat) (acquire : Nat) : Bool :=
  held.all (fun gate => IsScopeAncestorIn chain gate acquire)

/-- 快照：`TryRunWhileHierarchyActive` 在加锁前按运行期父指针取出的整条链，去掉自身。 -/
def heldSnapshot (w : Lineage) (child : Nat) : List Nat :=
  (w.rt child).filter (fun id => id ≠ child)

/-- `EffectScope.DisposeCoreAsync` 的 finally：只把该 scope 自己的运行期父指针清空。 -/
def Lineage.dispose (w : Lineage) (child : Nat) : Lineage :=
  { w with rt := fun id => if id = child then [child] else w.rt id }

/-- 修复前的判定（`IsScopeAncestor` 读 `RuntimeParent`）。 -/
def EnterOld (w : Lineage) (held : List Nat) (acquire : Nat) : Bool :=
  ScopeEnterAllowed w.rt held acquire

/-- 修复后的判定（`IsLexicalSelfOrAncestorOf` 读创建期血缘）。 -/
def EnterNew (w : Lineage) (held : List Nat) (acquire : Nat) : Bool :=
  ScopeEnterAllowed w.lex held acquire

/-- 真实交错下的旧判定：快照在 dispose 之前取，判定发生在 dispose 之后。 -/
def EnterOldAfterDispose (w : Lineage) (child : Nat) : Bool :=
  EnterOld (w.dispose child) (heldSnapshot w child) child

/-- 同一交错下的新判定。 -/
def EnterNewAfterDispose (w : Lineage) (child : Nat) : Bool :=
  EnterNew (w.dispose child) (heldSnapshot w child) child

/-- 反例世界的创建期血缘：root(0) ← parent(1) ← child(2)。 -/
def witnessLex (id : Nat) : List Nat :=
  match id with
  | 0 => [0]
  | 1 => [1, 0]
  | 2 => [2, 1, 0]
  | _ => []

/-- **修复前反例（最小实例）**：同上三条 scope 的链；并发 dispose 前运行期链与创建期链一致。 -/
def witness : Lineage := { lex := witnessLex, rt := witnessLex }

/-- 单门判定的化简：取一把 scope 门时的允许性只取决于该 scope 的祖先链。 -/
theorem scopeEnterAllowed_single (chain : Nat → List Nat) (gate acquire : Nat) :
    ScopeEnterAllowed chain [gate] acquire = (chain acquire).contains gate := by
  simp [ScopeEnterAllowed, IsScopeAncestorIn]

theorem contains_of_mem {l : List Nat} {a : Nat} (h : a ∈ l) : l.contains a = true :=
  List.contains_iff_mem.mpr h

theorem contains_false_of_not_mem {l : List Nat} {a : Nat} (h : a ∉ l) : l.contains a = false := by
  rw [Bool.eq_false_iff]
  intro hc
  exact h (List.contains_iff_mem.mp hc)

theorem dispose_rt_self (w : Lineage) (child : Nat) : (w.dispose child).rt child = [child] := by
  simp [Lineage.dispose]

theorem dispose_lex (w : Lineage) (child : Nat) : (w.dispose child).lex = w.lex := rfl

-- `#eval` 证据：同一交错下旧判定 `false`（C# 抛 Cordis lock-order violation），新判定 `true`。
#eval (EnterOldAfterDispose witness 2, EnterNewAfterDispose witness 2)

/-- **修复前反例（定理形式）**：存在真实可达的交错——`IsScopeAncestor(1, 2)` 在 child 的并发
dispose 之后读到已清空的运行期父指针，把合法的父→子加锁判成同级乱序（`false`）；
同一交错下新判定按创建期血缘放行。 -/
theorem legacy_misreport_witness :
    EnterOldAfterDispose witness 2 = false ∧ EnterNewAfterDispose witness 2 = true := by
  decide

/-- 旧判定在运行期链未被清空时与新判定一致：模型照实反映「修复前的代码本来是对的」。 -/
theorem legacy_matches_new_when_runtime_chain_intact
    (w : Lineage) (held : List Nat) (acquire : Nat) (h : w.rt acquire = w.lex acquire) :
    EnterOld w held acquire = EnterNew w held acquire := by
  unfold EnterOld EnterNew ScopeEnterAllowed IsScopeAncestorIn
  rw [h]

/-- **修复前反例（全称形式）**：只要 `parent` 是 `child` 的严格祖先，child 的并发 dispose 之后
旧判定必然拒绝这条合法的父→子加锁。 -/
theorem legacy_rejects_live_ancestor_after_disposal
    (w : Lineage) (parent child : Nat) (hne : parent ≠ child) :
    EnterOld (w.dispose child) [parent] child = false := by
  unfold EnterOld
  rw [scopeEnterAllowed_single, dispose_rt_self]
  exact contains_false_of_not_mem (by simp [hne])

/-- **回归定理（全称）**：同一交错下，新判定对任何真祖先都放行——判断只依赖创建期血缘，
所以「快照后并发 dispose」不会造成误报。 -/
theorem fixed_accepts_live_ancestor_after_disposal
    (w : Lineage) (parent child : Nat) (hmem : parent ∈ w.lex child) :
    EnterNew (w.dispose child) [parent] child = true := by
  unfold EnterNew
  rw [scopeEnterAllowed_single, dispose_lex]
  exact contains_of_mem hmem

/-- **回归定理（全称）**：`TryRunWhileHierarchyActive` 的整条快照链（运行期链是创建期链的子序列）
在任意并发 dispose 下都不会被新判定误报。 -/
theorem fixed_never_misreports_the_snapshot_chain
    (w : Lineage) (child : Nat)
    (hsub : ∀ id, ∀ x ∈ w.rt id, x ∈ w.lex id) :
    EnterNewAfterDispose w child = true := by
  unfold EnterNewAfterDispose EnterNew ScopeEnterAllowed
  rw [List.all_eq_true]
  intro gate hgate
  rw [IsScopeAncestorIn, dispose_lex]
  unfold heldSnapshot at hgate
  exact contains_of_mem (hsub child gate ((List.mem_filter.mp hgate).1))

/-- **回归定理（全称）**：真正乱序的兄弟子树加锁仍被新判定拒绝（断言没有被削弱）。 -/
theorem fixed_still_rejects_non_ancestor
    (w : Lineage) (gate child : Nat) (hnot : gate ∉ w.lex child) :
    EnterNew (w.dispose child) [gate] child = false := by
  unfold EnterNew
  rw [scopeEnterAllowed_single, dispose_lex]
  exact contains_false_of_not_mem hnot

end LongeFormal.Cordis.LockOrder
