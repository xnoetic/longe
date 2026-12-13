/-
# LongeFormal.Cordis.LifecycleFlow —— 共享生命周期流原语：双栈重入分类、共享失效源、流种类隔离与 RunOutsideCleanup 剥离语义

## 对应 C# 源

- `src/Cordis/LifecycleFlow.cs`（#1080）
  - `LifecycleFlowKind`：`ScopeCleanup` / `PackageCleanup` / `CompositionLifecycle`；`IsCleanupKind` 仅认前两者。
  - `LifecycleCleanupJoin`：`External` / `InlineSelf` / `YieldedSelf`。
  - `EnterScopeCleanup` / `ScopeCleanupLease.ExitInline` / `ScopeCleanupLease.Dispose`：
    同时压入 `[ThreadStatic] t_inlineScope`（仅覆盖首个 `await` 让出前的同步前缀）与
    `AsyncLocal<ActiveFrame?> s_active`（跨 `await` 及继承 `ExecutionContext` 的子任务传播）；
    `ExitInline` 只弹出内联帧，`Dispose` 幂等调用 `ActiveFrame.Deactivate()` 并恢复 `s_active`。
  - `EnterActive` / `ActiveLease.Dispose` / `ActiveFrame.Deactivate` / `ActiveFrame.Relink`：
    为 `PackageCleanup` 与 `CompositionLifecycle` 压入活动帧；退出时原子清空 `_owner`/`_target`
    （并通过 `_origin` 共享同一失效源），使悬垂子任务立即观察到帧失效且不钉住可收集 ALC。
  - `IsInlineScopeCleanupWithin` / `IsInlineScopeCleanupCausedBy` / `HasActiveScopeCleanup` /
    `IsActiveScopeCleanupWithin` / `IsActiveScopeCleanupCausedBy` / `ClassifyScopeCleanup` /
    `ClassifyServiceCleanup` / `IsActive`。
  - `RunOutsideCleanup` / `StripCleanupFrames`：剥离 `ScopeCleanup` 与 `PackageCleanup` 帧，
    保留非 cleanup 的 `CompositionLifecycle` 帧并以 `Relink` 共享原帧 `_origin` 失效状态，
    在新线程（空 `t_inlineScope`）启动后台任务。
- 四个消费端（消除原先四套平行 `ThreadStatic`/`AsyncLocal` 帧栈）：
  - `src/Cordis/EffectScope.cs`（`InvokeCleanupCallbackAsync`、`RequestDisposal`、`RunOutsideCleanup`）
  - `src/Cordis/PluginHandle.cs`（`IsActiveCleanup`、`RestartAsync`、`DisposeAsync`）与
    `src/Cordis/Registry.cs`（`ServiceRegistration.DisposeAsync`）
  - `src/Cordis.Loader/MountedComposition.cs`（`IsInsideLifecycle`、`EnterLifecycle`）
  - `src/Cordis.Scripting/DynamicPackageRegistry.Cleanup.cs`（`IsSelfHandleCleanup`、`RequestOwnedDisposal`）

## 建模假设

1. `EffectScope`、服务注册、组合宿主与动态包 handle 统一用 `Nat` 标识；作用域祖先与因果链由
   `ScopeGraph`（`within` 满足自反性 `within s s = true`，`causes s` 给出触发 `s` 卸载的
   `(registrationId, providerScope)` 列表）刻画。
2. `[ThreadStatic]` 内联栈建模为每执行上下文私有的 `inlineScopes : List Nat`：同线程同步前缀
   压栈、`exitInline` 弹栈，`forkThreadPoolChild`（`Task.Run`）在新线程上从空内联栈 `[]` 开始。
3. `AsyncLocal<ActiveFrame?>` 的共享可变失效单元建模为 `OriginTable`（`originId ↦ Option OriginCell`）
   加上每执行上下文持有的不可变链表快照 `activeOrigins : List Nat`。`Deactivate()` 将对应
   `originId` 置为 `none`，所有继承了该 `originId`（或经 `Relink` 共享 `_origin`）的子上下文
   立即观察到 `IsActive = false`。

## 抽象掉的东西

- CLR `ExecutionContext` 写时复制底层容器、`Interlocked.Exchange` 内存屏障细节、GC 弱引用收集与
  日志告警输出（`LifecycleFallback.Write`）。
-/

namespace LongeFormal.Cordis.LifecycleFlow

/-! ## §1 流种类、重入分类与共享失效表 -/

/-- 对应 `Cordis.LifecycleFlowKind`。 -/
inductive FlowKind where
  | scopeCleanup
  | packageCleanup
  | compositionLifecycle
  deriving DecidableEq, Repr

/-- 对应 `LifecycleFlow.IsCleanupKind`。 -/
def FlowKind.isCleanup : FlowKind → Bool
  | .scopeCleanup => true
  | .packageCleanup => true
  | .compositionLifecycle => false

/-- 对应 `Cordis.LifecycleCleanupJoin`。 -/
inductive CleanupJoin where
  | external
  | inlineSelf
  | yieldedSelf
  deriving DecidableEq, Repr

/-- 一个活动帧背后的权威槽位（`ActiveFrame` 的 `_origin` 目标：`_owner` 与 `_target` 非空即存活）。 -/
structure OriginCell where
  kind : FlowKind
  owner : Nat
  target : Option Nat
  deriving DecidableEq, Repr

/-- 所有已分配 `ActiveFrame` 共享的存活表；`cells id = none` 表示该帧已 `Deactivate()`。 -/
structure OriginTable where
  nextId : Nat
  cells : Nat → Option OriginCell

def OriginTable.empty : OriginTable := ⟨0, fun _ => none⟩

def OriginTable.alloc (t : OriginTable) (cell : OriginCell) : OriginTable × Nat :=
  ({ nextId := t.nextId + 1
     cells := fun id => if id = t.nextId then some cell else t.cells id },
   t.nextId)

def OriginTable.deactivate (t : OriginTable) (originId : Nat) : OriginTable :=
  { t with cells := fun id => if id = originId then none else t.cells id }

/-- 单个执行流的 ambient 状态：`[ThreadStatic]` 内联栈 + `AsyncLocal` 活动帧链（按 `originId` 引用）。 -/
structure AmbientCtx where
  inlineScopes : List Nat
  activeOrigins : List Nat
  deriving DecidableEq, Repr

def AmbientCtx.empty : AmbientCtx := ⟨[], []⟩

/-- 派生线程池子任务（`Task.Run`）：不继承 `[ThreadStatic]` 内联栈，仅继承 `AsyncLocal` 活动帧链。 -/
def forkThreadPoolChild (ctx : AmbientCtx) : AmbientCtx :=
  { inlineScopes := [], activeOrigins := ctx.activeOrigins }

/-- 作用域包含关系与 `CleanupCauseSet` 因果边 `(registrationId, providerOwnerScope)`。 -/
structure ScopeGraph where
  within : Nat → Nat → Bool
  causes : Nat → List (Nat × Nat)

/-! ## §2 核心判定与帧生命周期操作 -/

def isInlineScopeCleanupWithin (g : ScopeGraph) (ctx : AmbientCtx) (owner : Nat) : Bool :=
  ctx.inlineScopes.any fun frameScope =>
    g.within frameScope owner ||
      (g.causes frameScope).any (fun (_, causalOwner) => g.within causalOwner owner)

def isInlineScopeCleanupCausedBy (g : ScopeGraph) (ctx : AmbientCtx) (reg : Nat) : Bool :=
  ctx.inlineScopes.any fun frameScope =>
    (g.causes frameScope).any (fun (r, _) => r == reg)

def hasActiveScopeCleanup (t : OriginTable) (ctx : AmbientCtx) : Bool :=
  ctx.activeOrigins.any fun oid =>
    match t.cells oid with
    | some c => c.kind == .scopeCleanup
    | none => false

def isActiveScopeCleanupWithin (g : ScopeGraph) (t : OriginTable) (ctx : AmbientCtx) (owner : Nat) : Bool :=
  ctx.activeOrigins.any fun oid =>
    match t.cells oid with
    | some c => c.kind == .scopeCleanup && g.within c.owner owner
    | none => false

def isActiveScopeCleanupCausedBy (g : ScopeGraph) (t : OriginTable) (ctx : AmbientCtx) (reg : Nat) : Bool :=
  ctx.activeOrigins.any fun oid =>
    match t.cells oid with
    | some c => c.kind == .scopeCleanup && (g.causes c.owner).any (fun (r, _) => r == reg)
    | none => false

def classifyScopeCleanup (g : ScopeGraph) (t : OriginTable) (ctx : AmbientCtx) (owner : Nat) : CleanupJoin :=
  if isInlineScopeCleanupWithin g ctx owner then .inlineSelf
  else if isActiveScopeCleanupWithin g t ctx owner then .yieldedSelf
  else .external

def classifyServiceCleanup (g : ScopeGraph) (t : OriginTable) (ctx : AmbientCtx) (owner reg : Nat) : CleanupJoin :=
  if isInlineScopeCleanupCausedBy g ctx reg then .inlineSelf
  else if !isInlineScopeCleanupWithin g ctx owner &&
      (isActiveScopeCleanupWithin g t ctx owner || isActiveScopeCleanupCausedBy g t ctx reg) then .yieldedSelf
  else .external

def isActive (t : OriginTable) (ctx : AmbientCtx) (kind : FlowKind) (owner : Nat) (target : Option Nat) : Bool :=
  ctx.activeOrigins.any fun oid =>
    match t.cells oid with
    | some c =>
        c.kind == kind && c.owner == owner &&
          match target with
          | none => true
          | some tgt => c.target == some tgt
    | none => false

/-- `ScopeCleanupLease`：记住前序内联栈、前序活动栈及本次分配的 `originId`。 -/
structure ScopeCleanupLease where
  prevInline : List Nat
  prevActive : List Nat
  originId : Nat
  deriving DecidableEq, Repr

def enterScopeCleanup (t : OriginTable) (ctx : AmbientCtx) (scope : Nat) :
    OriginTable × AmbientCtx × ScopeCleanupLease :=
  let (t', oid) := t.alloc ⟨.scopeCleanup, scope, none⟩
  let lease : ScopeCleanupLease := ⟨ctx.inlineScopes, ctx.activeOrigins, oid⟩
  let ctx' : AmbientCtx := ⟨scope :: ctx.inlineScopes, oid :: ctx.activeOrigins⟩
  (t', ctx', lease)

/-- 首个 `await` 让出后退出同步前缀：仅恢复 `t_inlineScope`，保持 `s_active` 中的活动帧。 -/
def exitInline (ctx : AmbientCtx) (lease : ScopeCleanupLease) : AmbientCtx :=
  { ctx with inlineScopes := lease.prevInline }

/-- callback 完整结束：恢复内联栈、恢复本上下文活动栈，并在 `OriginTable` 中原子失效 `originId`。 -/
def disposeScopeCleanup (t : OriginTable) (_ctx : AmbientCtx) (lease : ScopeCleanupLease) :
    OriginTable × AmbientCtx :=
  (t.deactivate lease.originId, ⟨lease.prevInline, lease.prevActive⟩)

/-- `ActiveLease`（用于 `PackageCleanup` 与 `CompositionLifecycle`）。 -/
structure ActiveLease where
  prevActive : List Nat
  originId : Nat
  deriving DecidableEq, Repr

def enterActive (t : OriginTable) (ctx : AmbientCtx) (kind : FlowKind) (owner : Nat)
    (target : Option Nat := none) : OriginTable × AmbientCtx × ActiveLease :=
  let (t', oid) := t.alloc ⟨kind, owner, target⟩
  let lease : ActiveLease := ⟨ctx.activeOrigins, oid⟩
  let ctx' : AmbientCtx := { ctx with activeOrigins := oid :: ctx.activeOrigins }
  (t', ctx', lease)

def disposeActive (t : OriginTable) (ctx : AmbientCtx) (lease : ActiveLease) :
    OriginTable × AmbientCtx :=
  (t.deactivate lease.originId, { ctx with activeOrigins := lease.prevActive })

/-- `StripCleanupFrames`（带 `ActiveFrame.Relink`）：丢弃 cleanup 帧与已失效帧，保留的帧复用原 `originId`。 -/
def stripCleanupFrames (t : OriginTable) (origins : List Nat) : List Nat :=
  origins.filter fun oid =>
    match t.cells oid with
    | some c => !c.kind.isCleanup
    | none => false

/-- `RunOutsideCleanup` 派生出的子任务上下文：空内联栈 + 剥离 cleanup 后的活动帧链。 -/
def spawnOutsideCleanup (t : OriginTable) (ctx : AmbientCtx) : AmbientCtx :=
  { inlineScopes := [], activeOrigins := stripCleanupFrames t ctx.activeOrigins }

/-! ## §3 双阶段 ScopeCleanup 转移：InlineSelf → YieldedSelf → External 与跨线程隔离 -/

/-- 自反作用域下的单层进入：同步前缀内 `classifyScopeCleanup = .inlineSelf`。 -/
theorem enterScopeCleanup_is_inlineSelf (g : ScopeGraph) (t : OriginTable) (ctx : AmbientCtx)
    (scope : Nat) (hrefl : g.within scope scope = true) :
    let (t', ctx', _) := enterScopeCleanup t ctx scope
    classifyScopeCleanup g t' ctx' scope = .inlineSelf := by
  simp [enterScopeCleanup, classifyScopeCleanup, isInlineScopeCleanupWithin, hrefl]

/-- 首个 `await` 让出（`exitInline`）后，若外层无同子树内联帧，分类从 `.inlineSelf` 转为 `.yieldedSelf`。 -/
theorem exitInline_transitions_inline_to_yielded (g : ScopeGraph) (t : OriginTable) (ctx : AmbientCtx)
    (scope : Nat) (hrefl : g.within scope scope = true)
    (houter : isInlineScopeCleanupWithin g ctx scope = false) :
    let (t', ctx1, lease) := enterScopeCleanup t ctx scope
    let ctx2 := exitInline ctx1 lease
    classifyScopeCleanup g t' ctx2 scope = .yieldedSelf := by
  dsimp only [enterScopeCleanup, exitInline, OriginTable.alloc, classifyScopeCleanup]
  have hinline :
      isInlineScopeCleanupWithin g
        { inlineScopes := ctx.inlineScopes, activeOrigins := t.nextId :: ctx.activeOrigins } scope = false := by
    simpa [isInlineScopeCleanupWithin] using houter
  have hactive :
      isActiveScopeCleanupWithin g
        { nextId := t.nextId + 1
          cells := fun id => if id = t.nextId then some ⟨.scopeCleanup, scope, none⟩ else t.cells id }
        { inlineScopes := ctx.inlineScopes, activeOrigins := t.nextId :: ctx.activeOrigins }
        scope = true := by
    simp [isActiveScopeCleanupWithin, hrefl]
  rw [hinline, hactive]
  decide

/-- 在同步前缀尚未退出时，`Task.Run` 派生的线程池子任务不继承 `[ThreadStatic]` 内联栈，
因此不会误走“跳过等待直接返回”的 `.inlineSelf`，而是观察到 `.yieldedSelf`。 -/
theorem forked_child_sees_yielded_not_inline (g : ScopeGraph) (t : OriginTable) (ctx : AmbientCtx)
    (scope : Nat) (hrefl : g.within scope scope = true) :
    let (t', ctx1, _) := enterScopeCleanup t ctx scope
    classifyScopeCleanup g t' (forkThreadPoolChild ctx1) scope = .yieldedSelf := by
  simp [enterScopeCleanup, forkThreadPoolChild, classifyScopeCleanup,
    isInlineScopeCleanupWithin, isActiveScopeCleanupWithin, OriginTable.alloc, hrefl]

/-! ## §4 共享失效源 vs 值拷贝帧反例（悬垂子任务立即失效） -/

/-- 错误设计对照：`AsyncLocal` 直接存不可变值帧（无 `Deactivate()` 共享失效槽位）。 -/
def legacyValueHasScopeCleanup (frames : List OriginCell) : Bool :=
  frames.any fun c => c.kind == .scopeCleanup

/-- 反例：值拷贝帧下，cleanup 期间派生的悬垂子任务继承了帧列表快照；父 callback 结束后仅恢复父上下文，
子任务上下文仍永久认为自己处于 active cleanup。 -/
theorem legacy_value_frame_leaks_in_outliving_child :
    let parentBefore : List OriginCell := []
    let parentDuring : List OriginCell := ⟨.scopeCleanup, 1, none⟩ :: parentBefore
    let childInherited := parentDuring
    let _parentAfter := parentBefore
    legacyValueHasScopeCleanup childInherited = true := by
  decide

/-- 正确设计：从空环境进入一次 `ScopeCleanup`，派生悬垂子任务后父 callback `Dispose` 租约，
不仅父上下文回到 `.external`，悬垂子任务也因 `OriginTable.deactivate` 立即回到 `.external`。 -/
theorem disposeScopeCleanup_expires_inherited_child (g : ScopeGraph) (t : OriginTable) (scope : Nat) :
    let (t1, ctx1, lease) := enterScopeCleanup t AmbientCtx.empty scope
    let outlivingChild := forkThreadPoolChild ctx1
    let (t2, ctx2) := disposeScopeCleanup t1 ctx1 lease
    classifyScopeCleanup g t2 ctx2 scope = .external ∧
      classifyScopeCleanup g t2 outlivingChild scope = .external ∧
      hasActiveScopeCleanup t2 outlivingChild = false := by
  simp [enterScopeCleanup, forkThreadPoolChild, disposeScopeCleanup, AmbientCtx.empty,
    OriginTable.alloc, OriginTable.deactivate, classifyScopeCleanup,
    isInlineScopeCleanupWithin, isActiveScopeCleanupWithin, hasActiveScopeCleanup]

/-- 通用引理：`deactivate oid` 后，任意 `oid` 均不再匹配任何 `isActive` 查询。 -/
theorem isActive_false_on_singleton_deactivated (t : OriginTable) (oid : Nat)
    (kind : FlowKind) (owner : Nat) (target : Option Nat) :
    isActive (t.deactivate oid) ⟨[], [oid]⟩ kind owner target = false := by
  simp [isActive, OriginTable.deactivate]

/-! ## §5 流种类隔离（Kind Isolation）：三种生命周期流互不串扰 -/

private theorem any_cells_insert_fresh (cells : Nat → Option OriginCell) (freshId : Nat)
    (newCell : OriginCell) (p : OriginCell → Bool) (origins : List Nat)
    (hfresh : ∀ oid ∈ origins, oid ≠ freshId) :
    origins.any (fun oid =>
      match (if oid = freshId then some newCell else cells oid) with
      | some c => p c
      | none => false) =
    origins.any (fun oid =>
      match cells oid with
      | some c => p c
      | none => false) := by
  induction origins with
  | nil => rfl
  | cons hd tl ih =>
    have hne : hd ≠ freshId := hfresh hd (List.mem_cons.mpr (Or.inl rfl))
    have htl : ∀ oid ∈ tl, oid ≠ freshId := fun oid hm => hfresh oid (List.mem_cons.mpr (Or.inr hm))
    simp only [List.any_cons, hne, ↓reduceIte, ih htl]

/-- 压入非 `ScopeCleanup` 的帧（如 `PackageCleanup` 或 `CompositionLifecycle`）绝不会改变
`hasActiveScopeCleanup`、`isActiveScopeCleanupWithin` 或 `classifyScopeCleanup`。 -/
theorem nonScope_enterActive_preserves_scope_queries (g : ScopeGraph) (t : OriginTable)
    (ctx : AmbientCtx) (kind : FlowKind) (owner : Nat) (target : Option Nat) (probe : Nat)
    (hfresh : ∀ oid ∈ ctx.activeOrigins, oid ≠ t.nextId)
    (hkind : kind ≠ .scopeCleanup) :
    let (t', ctx', _) := enterActive t ctx kind owner target
    hasActiveScopeCleanup t' ctx' = hasActiveScopeCleanup t ctx ∧
      isActiveScopeCleanupWithin g t' ctx' probe = isActiveScopeCleanupWithin g t ctx probe ∧
      classifyScopeCleanup g t' ctx' probe = classifyScopeCleanup g t ctx probe := by
  dsimp only [enterActive, OriginTable.alloc]
  have hk : (kind == FlowKind.scopeCleanup) = false := beq_eq_false_iff_ne.mpr hkind
  have h1 :
      hasActiveScopeCleanup
        { nextId := t.nextId + 1
          cells := fun id => if id = t.nextId then some ⟨kind, owner, target⟩ else t.cells id }
        { ctx with activeOrigins := t.nextId :: ctx.activeOrigins } =
      hasActiveScopeCleanup t ctx := by
    simp only [hasActiveScopeCleanup, List.any_cons, ↓reduceIte, hk, Bool.false_or]
    exact any_cells_insert_fresh t.cells t.nextId ⟨kind, owner, target⟩
      (fun c => c.kind == .scopeCleanup) ctx.activeOrigins hfresh
  have h2 :
      isActiveScopeCleanupWithin g
        { nextId := t.nextId + 1
          cells := fun id => if id = t.nextId then some ⟨kind, owner, target⟩ else t.cells id }
        { ctx with activeOrigins := t.nextId :: ctx.activeOrigins }
        probe =
      isActiveScopeCleanupWithin g t ctx probe := by
    simp only [isActiveScopeCleanupWithin, List.any_cons, ↓reduceIte, hk, Bool.false_and, Bool.false_or]
    exact any_cells_insert_fresh t.cells t.nextId ⟨kind, owner, target⟩
      (fun c => c.kind == .scopeCleanup && g.within c.owner probe) ctx.activeOrigins hfresh
  refine ⟨h1, h2, ?_⟩
  simp only [classifyScopeCleanup, isInlineScopeCleanupWithin, h2]
  rfl

/-- 推论：空上下文中进入 `CompositionLifecycle` 或 `PackageCleanup` 不会伪造任何 scope cleanup 信号。 -/
theorem composition_and_package_never_trigger_scope_cleanup (g : ScopeGraph) (owner probe : Nat) :
    let (t1, ctx1, _) := enterActive OriginTable.empty AmbientCtx.empty .compositionLifecycle owner none
    let (t2, ctx2, _) := enterActive t1 ctx1 .packageCleanup owner (some 99)
    hasActiveScopeCleanup t2 ctx2 = false ∧
      classifyScopeCleanup g t2 ctx2 probe = .external ∧
      isActive t2 ctx2 .compositionLifecycle owner none = true ∧
      isActive t2 ctx2 .packageCleanup owner (some 99) = true := by
  simp [enterActive, OriginTable.empty, AmbientCtx.empty, OriginTable.alloc,
    hasActiveScopeCleanup, classifyScopeCleanup, isInlineScopeCleanupWithin,
    isActiveScopeCleanupWithin, isActive]

/-- 动态包 handle exact target 隔离：正在清理 `handleA` 的 `PackageCleanup` 不会把同注册表下的
`handleB ≠ handleA` 误判为 self-cleanup。 -/
theorem packageCleanup_exact_target_isolation (regOwner handleA handleB : Nat)
    (hne : handleA ≠ handleB) :
    let (t1, ctx1, _) := enterActive OriginTable.empty AmbientCtx.empty .packageCleanup regOwner (some handleA)
    isActive t1 ctx1 .packageCleanup regOwner (some handleA) = true ∧
      isActive t1 ctx1 .packageCleanup regOwner (some handleB) = false := by
  have hbeq : (some handleA == some handleB) = false := by
    apply beq_eq_false_iff_ne.mpr
    intro h
    exact hne (Option.some.inj h)
  simp [enterActive, OriginTable.empty, AmbientCtx.empty, OriginTable.alloc, isActive, hbeq]

/-! ## §6 RunOutsideCleanup：剥离 cleanup 帧、保留组合帧并经 Relink 传播原帧失效 -/

/-- `spawnOutsideCleanup` 剥离所有 `ScopeCleanup` 与 `PackageCleanup` 帧：后台任务内不再命中任何 cleanup。 -/
theorem runOutsideCleanup_clears_scope_and_package_cleanup (g : ScopeGraph) (t : OriginTable)
    (ctx : AmbientCtx) (owner : Nat) (target : Option Nat) :
    let child := spawnOutsideCleanup t ctx
    hasActiveScopeCleanup t child = false ∧
      classifyScopeCleanup g t child owner = .external ∧
      isActive t child .packageCleanup owner target = false := by
  refine ⟨?_, ?_, ?_⟩
  · simp only [spawnOutsideCleanup, hasActiveScopeCleanup, stripCleanupFrames, Bool.eq_false_iff]
    intro h
    obtain ⟨oid, hmem, hpred⟩ := List.any_eq_true.mp h
    have hf := (List.mem_filter.mp hmem).2
    cases hc : t.cells oid with
    | none => simp [hc] at hpred
    | some c =>
      simp [hc] at hpred hf
      rw [hpred] at hf
      simp [FlowKind.isCleanup] at hf
  · simp only [spawnOutsideCleanup, classifyScopeCleanup, isInlineScopeCleanupWithin,
      List.any_nil, Bool.false_eq_true, ↓reduceIte]
    have hact : isActiveScopeCleanupWithin g t ⟨[], stripCleanupFrames t ctx.activeOrigins⟩ owner = false := by
      rw [Bool.eq_false_iff]
      intro h
      obtain ⟨oid, hmem, hpred⟩ := List.any_eq_true.mp h
      have hf := (List.mem_filter.mp hmem).2
      cases hc : t.cells oid with
      | none => simp [hc] at hpred
      | some c =>
        simp [hc] at hpred hf
        rcases hpred with ⟨hk, _⟩
        rw [hk] at hf
        simp [FlowKind.isCleanup] at hf
    simp [hact]
  · simp only [spawnOutsideCleanup, isActive, stripCleanupFrames, Bool.eq_false_iff]
    intro h
    obtain ⟨oid, hmem, hpred⟩ := List.any_eq_true.mp h
    have hf := (List.mem_filter.mp hmem).2
    cases hc : t.cells oid with
    | none => simp [hc] at hpred
    | some c =>
      simp [hc] at hpred hf
      rcases hpred with ⟨⟨hk, _⟩, _⟩
      rw [hk] at hf
      simp [FlowKind.isCleanup] at hf

/-- `spawnOutsideCleanup` 完整保留活动的 `CompositionLifecycle` 帧。 -/
theorem runOutsideCleanup_preserves_composition (t : OriginTable) (ctx : AmbientCtx) (compOwner : Nat) :
    isActive t (spawnOutsideCleanup t ctx) .compositionLifecycle compOwner none =
      isActive t ctx .compositionLifecycle compOwner none := by
  apply Bool.eq_iff_iff.mpr
  simp only [spawnOutsideCleanup, isActive, stripCleanupFrames, List.any_eq_true, List.mem_filter]
  constructor
  · rintro ⟨oid, ⟨hmem, _⟩, hmatch⟩
    exact ⟨oid, hmem, hmatch⟩
  · rintro ⟨oid, hmem, hmatch⟩
    refine ⟨oid, ⟨hmem, ?_⟩, hmatch⟩
    cases hc : t.cells oid with
    | none => simp [hc] at hmatch
    | some c =>
      simp [hc] at hmatch ⊢
      rcases hmatch with ⟨hk, _⟩
      rw [hk]
      decide

/-- 错误剥离对照：若 `StripCleanupFrames` 重建链表时直接 `new ActiveFrame(kind, owner, target, parent)`
而不通过 `_origin` 回链原帧，会分配出独立的存活槽位。 -/
def naiveStripCopy (t : OriginTable) (origins : List Nat) : OriginTable × List Nat :=
  origins.foldr
    (fun oid (accT, accIds) =>
      match accT.cells oid with
      | some c =>
          if !c.kind.isCleanup then
            let (accT', freshId) := accT.alloc c
            (accT', freshId :: accIds)
          else (accT, accIds)
      | none => (accT, accIds))
    (t, [])

/-- 反例（`naiveStripCopy`）：外层组合事务进入后又进入一次 `ScopeCleanup`，此时 `RunOutsideCleanup`
若为保留的 `CompositionLifecycle` 帧新建独立槽位，外层组合事务结束后关闭原 lease 无法使后台子任务里的副本失效。 -/
theorem naiveStripCopy_leaks_after_origin_deactivated :
    let (t1, ctx1, compLease) := enterActive OriginTable.empty AmbientCtx.empty .compositionLifecycle 7 none
    let (t2, ctx2, _) := enterScopeCleanup t1 ctx1 42
    let (t3, copiedOrigins) := naiveStripCopy t2 ctx2.activeOrigins
    let child : AmbientCtx := ⟨[], copiedOrigins⟩
    let (t4, _) := disposeActive t3 ctx1 compLease
    isActive t4 child .compositionLifecycle 7 none = true := by
  decide

/-- 正确回归（`Relink` 共享 `_origin`）：同一嵌套场景下，后台子任务在组合事务进行中能观察到
`CompositionLifecycle = true`（且 `hasActiveScopeCleanup = false`），而一旦外层组合 lease `Dispose`，
后台子任务里的 `CompositionLifecycle` 也立即同步失效为 `false`。 -/
theorem stripCleanup_propagates_origin_deactivation :
    let (t1, ctx1, compLease) := enterActive OriginTable.empty AmbientCtx.empty .compositionLifecycle 7 none
    let (t2, ctx2, _) := enterScopeCleanup t1 ctx1 42
    let child := spawnOutsideCleanup t2 ctx2
    let (t3, _) := disposeActive t2 ctx1 compLease
    hasActiveScopeCleanup t2 child = false ∧
      isActive t2 child .compositionLifecycle 7 none = true ∧
      isActive t3 child .compositionLifecycle 7 none = false := by
  decide

/-! ## §7 因果 ServiceRegistration 重入与 PluginHandle exact 子树边界 -/

/-- 当 provider `provScope` 的服务 `regId` 卸载因果触发依赖插件 `consumerScope` 的 cleanup（`provScope ≠ consumerScope`）：
1. 同步前缀内：`ServiceRegistration.DisposeAsync` 命中 `.inlineSelf`；
2. `consumerScope` 让出（`exitInline`）后：`ServiceRegistration.DisposeAsync` 转为 `.yieldedSelf`，
   但 `isActiveScopeCleanupWithin provScope` 保持 `false`——`PluginHandle.IsActiveCleanup` 不会把消费端的
   异步 cleanup 误判为 provider 自身仍在执行 cleanup callback。 -/
theorem causal_service_cleanup_respects_exact_subtree_boundary :
    let g : ScopeGraph :=
      { within := fun a b => a == b
        causes := fun s => if s == 20 then [(99, 10)] else [] }
    let (t1, ctxInline, lease) := enterScopeCleanup OriginTable.empty AmbientCtx.empty 20
    let ctxYielded := exitInline ctxInline lease
    classifyServiceCleanup g t1 ctxInline 10 99 = .inlineSelf ∧
      classifyScopeCleanup g t1 ctxInline 10 = .inlineSelf ∧
      classifyServiceCleanup g t1 ctxYielded 10 99 = .yieldedSelf ∧
      isActiveScopeCleanupWithin g t1 ctxYielded 10 = false := by
  decide

end LongeFormal.Cordis.LifecycleFlow
