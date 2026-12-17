/-
# LongeFormal.DurableTasks.UnloadOrder —— durable-tasks 插件卸载顺序的 Lean 模型（#994）

## 对应 C# 源
- `extensions/longe-plugin-durable-tasks/DurableTasksPlugin.cs` `Apply`
  （修复后：L102–105 `context.Effect`（scheduler/存储释放）→ L109–113 `context.Provide`×4 →
  L116–120 `context.Inject` admission 子作用域 → L121 `scheduler.Start()`；
  修复前 733b7bb9b：Provide L98–102 → Inject L105–107 → Effect L110–115 → Start L117）。
- `src/Cordis/EffectScope.cs` `DisposeCoreAsync`（L704 起）：先逆序回收子作用域
  （L762–766），再逆序执行自身 disposer（L797 起）——LIFO 语义的实现点。
- `src/Cordis/Context.cs` `Provide`（L253 起）：经
  `Scope.RegisterEffect(() => registration.DisposeAsync())` 把服务移除挂为 scope
  disposer——Provide 的回收即服务移除。
- `src/Cordis/Registry.cs` `RemoveRegistrationAsync`（L749 起）+ `ConvergeAsync`
  （L817）：移除服务时把注入该服务的活跃插件逐一停用，并等待其清理完成——
  依赖插件的 disposer 嵌套在 provideService 的回收里执行。
- `extensions/longe-plugin-durable-tasks/DurableTaskScheduler.cs` `DisposeAsync`
  （L1127 起）：排空在飞执行后于 L1171 释放 `scheduler.lock` 内核租约。
- `src/Longe.LocalStorage/OwnerOnlyPath.cs` `OpenExclusiveLease`（L1747 起）：
  内核锁，活持有者不失租；另一宿主能拿到租约当且仅当持有者已 dispose 该租约。

## 建模假设
- durable-tasks scope 的自身 disposer 只有两种：`resourceDispose`（Effect：排空
  调度器、释放租约、关闭存储）与 `provideService`（Provide×4——模型允许出现
  任意多次）。
- 依赖插件（webhook-durable/jobs-durable 等经 `Inject` 依赖 `IDurableTasks` 的插件）
  的拆卸嵌套在 provideService 的回收内：服务移除 → 激活图停用依赖插件并等待其
  清理（Registry.RemoveRegistrationAsync + ConvergeAsync）。其 disposer 在那一刻
  观察环境：存储是否开着、租约是否仍被持有。
- admission 子作用域（Inject child）总在所有自身 disposer 之前回收
  （EffectScope.DisposeCoreAsync 的子作用域先行回收），与注册先后无关，且不触碰
  租约/存储，因此不进自身 disposer 列表。
- 「另一个宿主能拿到租约」当且仅当 resourceDispose 已回收（租约已释放）。

## 抽象掉的东西
- 排空/租约释放/存储关闭的内部异步细节——抽象为原子的 resourceDispose 环境翻转。
- 依赖插件 disposer 的具体调用（AbortAsync / OpenExclusiveLease）——抽象为对环境的
  一次读。
- 多个 resourceDispose 的语义差异（真实插件只有一个 Effect；模型对任意列表建模，
  重复 resourceDispose 幂等）。
-/

namespace LongeFormal.DurableTasks.UnloadOrder

/-- durable-tasks scope 的自身 disposer 种类。 -/
inductive OwnDisposer where
  | resourceDispose   -- Effect：排空调度器、释放内核租约、关闭存储
  | provideService    -- Provide：服务注册（回收 = 移除服务并等待依赖插件拆完）
  deriving DecidableEq, Repr

/-- 依赖插件拆卸瞬间观察到的资源环境。 -/
structure ResourceState where
  storeOpen : Bool
  leaseHeld : Bool
  deriving DecidableEq, Repr

/-- 初始环境：存储开着、租约被本宿主持有。 -/
def healthyState : ResourceState := ⟨true, true⟩

/-- resourceDispose 回收后的环境：存储已关、租约已释放。 -/
def releasedState : ResourceState := ⟨false, false⟩

/-- 依赖插件可正常拆卸：存储开着且租约仍被持有。 -/
def Healthy (s : ResourceState) : Prop := s.storeOpen = true ∧ s.leaseHeld = true

/-- 第二宿主视角：能拿到 scheduler.lock 当且仅当租约已释放（resourceDispose 已回收）。 -/
def SecondHostAcquires (s : ResourceState) : Prop := s.leaseHeld = false

/-- 执行序（LIFO 逆序）回收轨迹：provideService 回收瞬间，服务移除驱动依赖插件
    停用，其 disposer 观察到当时的资源环境（provideService 自身不翻转环境）。 -/
def trace : List OwnDisposer → ResourceState → List ResourceState
  | [], _ => []
  | .provideService :: rest, s => s :: trace rest s
  | .resourceDispose :: rest, _ => trace rest releasedState

/-- 注册序 `ds` 的完整回收轨迹：admission 子作用域先行回收（不触碰资源环境），
    随后自身 disposer 按 LIFO 逆序执行。 -/
def reclaimTrace (ds : List OwnDisposer) : List ResourceState :=
  trace ds.reverse healthyState

/-- 列表中是否出现 provideService。 -/
def hasProvide : List OwnDisposer → Bool
  | [] => false
  | .provideService :: _ => true
  | .resourceDispose :: rest => hasProvide rest

/-- 执行序上「resourceDispose 之后不再有 provideService」——依赖插件的拆卸全部
    排在资源释放之前。 -/
def NoProvideAfterResource : List OwnDisposer → Bool
  | [] => true
  | .provideService :: rest => NoProvideAfterResource rest
  | .resourceDispose :: rest => !hasProvide rest

/-- 注册序上「resourceDispose 注册在所有 provideService 之前」（修复位置）：
    LIFO 下即执行序无 provide-after-resource。 -/
def ResourceRegisteredFirst (ds : List OwnDisposer) : Bool :=
  NoProvideAfterResource ds.reverse

-- ---- 辅助引理 ----

/-- 无 provideService 的列表只剩 resourceDispose。 -/
theorem all_resource_of_hasProvide_false {l : List OwnDisposer}
    (h : hasProvide l = false) : ∀ d ∈ l, d = .resourceDispose := by
  induction l with
  | nil => intro d hd; simp at hd
  | cons d rest ih =>
      cases d with
      | provideService => simp [hasProvide] at h
      | resourceDispose =>
          have hrest : hasProvide rest = false := by simpa [hasProvide] using h
          intro d' hd'
          rcases List.mem_cons.mp hd' with rfl | hd''
          · rfl
          · exact ih hrest d' hd''

/-- 全 resourceDispose 的列表没有 provideService。 -/
theorem hasProvide_false_of_all_resource {l : List OwnDisposer}
    (h : ∀ d ∈ l, d = .resourceDispose) : hasProvide l = false := by
  induction l with
  | nil => rfl
  | cons d rest ih =>
      have hd : d = .resourceDispose := h d (List.mem_cons_self)
      subst hd
      have hrest : ∀ d' ∈ rest, d' = .resourceDispose :=
        fun d' hd' => h d' (List.mem_cons_of_mem _ hd')
      simpa [hasProvide] using ih hrest

/-- 回收轨迹里的观察环境只有两种：初始环境或 releasedState
    （只有 resourceDispose 翻转环境，且翻转幂等）。 -/
theorem mem_trace {es : List OwnDisposer} {s x : ResourceState}
    (h : x ∈ trace es s) : x = s ∨ x = releasedState := by
  induction es generalizing s with
  | nil => simp [trace] at h
  | cons d rest ih =>
      cases d with
      | provideService =>
          rcases List.mem_cons.mp h with rfl | h'
          · exact Or.inl rfl
          · exact ih h'
      | resourceDispose =>
          rcases ih h with h' | h'
          · exact Or.inr h'
          · exact Or.inr h'

/-- releasedState 不健康：存储已关、租约已释放。 -/
theorem not_healthy_released : ¬ Healthy releasedState := by
  intro h
  exact absurd h.1 (by decide)

/-- 执行序中还有 provideService 待回收 ⇒ 回收轨迹非空（依赖插件还会被拆卸）。 -/
theorem trace_nonempty_of_hasProvide {es : List OwnDisposer} {s : ResourceState}
    (h : hasProvide es = true) : ∃ x, x ∈ trace es s := by
  induction es generalizing s with
  | nil => simp [hasProvide] at h
  | cons d rest ih =>
      cases d with
      | provideService => exact ⟨s, by simp [trace]⟩
      | resourceDispose =>
          have hrest : hasProvide rest = true := by simpa [hasProvide] using h
          rcases ih hrest with ⟨x, hx⟩
          exact ⟨x, by simpa [trace] using hx⟩

/-- 执行序中没有 provideService ⇒ 回收轨迹为空（没有依赖插件拆卸可观察）。 -/
theorem trace_eq_nil_of_hasProvide_false {es : List OwnDisposer} {s : ResourceState}
    (h : hasProvide es = false) : trace es s = [] := by
  induction es generalizing s with
  | nil => rfl
  | cons d rest ih =>
      cases d with
      | provideService => simp [hasProvide] at h
      | resourceDispose =>
          have hrest : hasProvide rest = false := by simpa [hasProvide] using h
          simpa [trace] using ih hrest

/-- 主引理（执行序）：从健康环境出发，依赖插件每次拆卸都观察到「存储开着且
    租约仍被持有」，当且仅当执行序中 resourceDispose 之后不再有 provideService。 -/
theorem trace_healthy_iff_no_provide_after_resource
    (es : List OwnDisposer) (s : ResourceState) (hs : Healthy s) :
    (∀ x ∈ trace es s, Healthy x) ↔ NoProvideAfterResource es = true := by
  induction es generalizing s with
  | nil => simp [trace, NoProvideAfterResource]
  | cons d rest ih =>
      cases d with
      | provideService =>
          constructor
          · intro h
            have hrest : ∀ x ∈ trace rest s, Healthy x :=
              fun x hx => h x (List.mem_cons_of_mem s hx)
            have := (ih s hs).1 hrest
            simpa [NoProvideAfterResource] using this
          · intro h x hx
            have hNPR : NoProvideAfterResource rest = true := by
              simpa [NoProvideAfterResource] using h
            rcases List.mem_cons.mp hx with rfl | hx'
            · exact hs
            · exact (ih s hs).2 hNPR x hx'
      | resourceDispose =>
          simp only [trace]
          constructor
          · intro h
            simp only [NoProvideAfterResource]
            by_cases hp : hasProvide rest = true
            · rcases trace_nonempty_of_hasProvide (s := releasedState) hp with ⟨x, hx⟩
              have hhealth : Healthy x := h x hx
              rcases mem_trace hx with rfl | rfl
              · exact absurd hhealth not_healthy_released
              · exact absurd hhealth not_healthy_released
            · cases hbb : hasProvide rest with
              | false => rfl
              | true => exact absurd hbb hp
          · intro h x hx
            have hp : hasProvide rest = false := by
              have h' : (!hasProvide rest) = true := by
                simpa [NoProvideAfterResource] using h
              cases hbb : hasProvide rest with
              | false => rfl
              | true => rw [hbb] at h'; cases h'
            rw [trace_eq_nil_of_hasProvide_false (s := releasedState) hp] at hx
            simp at hx

-- ---- 注册序上的回归定理（LIFO：执行序 = 注册序的逆序） ----

/-- 回归定理（覆盖所有注册顺序）：对任意自身 disposer 注册序，依赖插件拆卸时
    观察到「存储开着且租约仍被持有」，当且仅当 resourceDispose 注册在所有
    provideService 之前（修复位置）。 -/
theorem dependent_teardown_healthy_iff_resource_first (ds : List OwnDisposer) :
    (∀ s ∈ reclaimTrace ds, Healthy s) ↔ ResourceRegisteredFirst ds = true :=
  trace_healthy_iff_no_provide_after_resource ds.reverse healthyState ⟨rfl, rfl⟩

/-- 前缀全是 provideService 时，执行序判定由后缀决定。 -/
theorem no_provide_after_resource_app_provides {pre post : List OwnDisposer}
    (h : ∀ d ∈ pre, d = .provideService) :
    NoProvideAfterResource (pre ++ post) = NoProvideAfterResource post := by
  induction pre with
  | nil => rfl
  | cons d rest ih =>
      have hd : d = .provideService := h d (List.mem_cons_self)
      subst hd
      have hrest : ∀ d' ∈ rest, d' = .provideService :=
        fun d' hd' => h d' (List.mem_cons_of_mem _ hd')
      simpa [List.cons_append, NoProvideAfterResource] using ih hrest

/-- 全是 resourceDispose 的列表满足执行序判定。 -/
theorem no_provide_after_resource_of_all_resource {post : List OwnDisposer}
    (h : ∀ d ∈ post, d = .resourceDispose) :
    NoProvideAfterResource post = true := by
  induction post with
  | nil => rfl
  | cons d rest ih =>
      have hd : d = .resourceDispose := h d (List.mem_cons_self)
      subst hd
      have hrest : ∀ d' ∈ rest, d' = .resourceDispose :=
        fun d' hd' => h d' (List.mem_cons_of_mem _ hd')
      have hp : hasProvide rest = false := hasProvide_false_of_all_resource hrest
      simp [NoProvideAfterResource, hp]

/-- 执行序刻画：无 provide-after-resource 当且仅当列表是「provideService 前缀 ++
    resourceDispose 后缀」。 -/
theorem no_provide_after_resource_iff (es : List OwnDisposer) :
    NoProvideAfterResource es = true ↔
      ∃ pre post, es = pre ++ post
        ∧ (∀ d ∈ pre, d = .provideService)
        ∧ (∀ d ∈ post, d = .resourceDispose) := by
  constructor
  · induction es with
    | nil =>
        intro _
        exact ⟨[], [], rfl, fun d hd => by simp at hd, fun d hd => by simp at hd⟩
    | cons d rest ih =>
        intro h
        cases d with
        | provideService =>
            have hrest : NoProvideAfterResource rest = true := by
              simpa [NoProvideAfterResource] using h
            rcases ih hrest with ⟨pre, post, hsum, hpre, hpost⟩
            refine ⟨.provideService :: pre, post, ?_, ?_, hpost⟩
            · rw [hsum]
              rfl
            · intro d' hd'
              rcases List.mem_cons.mp hd' with rfl | hd''
              · rfl
              · exact hpre d' hd''
        | resourceDispose =>
            have h' : (!hasProvide rest) = true := by
              simpa [NoProvideAfterResource] using h
            have hp : hasProvide rest = false := by
              cases hbb : hasProvide rest with
              | false => rfl
              | true => rw [hbb] at h'; cases h'
            have hall : ∀ d' ∈ rest, d' = .resourceDispose :=
              all_resource_of_hasProvide_false hp
            refine ⟨[], .resourceDispose :: rest, rfl, fun d' hd' => by simp at hd', ?_⟩
            intro d' hd'
            rcases List.mem_cons.mp hd' with rfl | hd''
            · rfl
            · exact hall d' hd''
  · rintro ⟨pre, post, hsum, hpre, hpost⟩
    rw [hsum, no_provide_after_resource_app_provides hpre]
    exact no_provide_after_resource_of_all_resource hpost

/-- 注册序刻画：resourceDispose 注册在所有 provideService 之前，当且仅当注册序
    是「resourceDispose 前缀 ++ provideService 后缀」。 -/
theorem resource_registered_first_iff (ds : List OwnDisposer) :
    ResourceRegisteredFirst ds = true ↔
      ∃ pre post, ds = pre ++ post
        ∧ (∀ d ∈ pre, d = .resourceDispose)
        ∧ (∀ d ∈ post, d = .provideService) := by
  constructor
  · intro h
    rcases (no_provide_after_resource_iff ds.reverse).1 h with ⟨pre, post, hsum, hpre, hpost⟩
    refine ⟨post.reverse, pre.reverse, ?_, ?_, ?_⟩
    · calc ds = ds.reverse.reverse := (List.reverse_reverse ds).symm
        _ = post.reverse ++ pre.reverse := by rw [hsum, List.reverse_append]
    · intro d hd
      exact hpost d (List.mem_reverse.mp hd)
    · intro d hd
      exact hpre d (List.mem_reverse.mp hd)
  · rintro ⟨pre, post, hsum, hpre, hpost⟩
    apply (no_provide_after_resource_iff ds.reverse).2
    refine ⟨post.reverse, pre.reverse, ?_, ?_, ?_⟩
    · rw [hsum, List.reverse_append]
    · intro d hd
      exact hpost d (List.mem_reverse.mp hd)
    · intro d hd
      exact hpre d (List.mem_reverse.mp hd)

-- ---- 修复前反例与修复后实例 ----

/-- 修复前注册序（733b7bb9b：Provide×4 → Inject → Effect；Inject 子作用域不进
    自身 disposer 列表——子作用域先行回收）。 -/
def orderBefore : List OwnDisposer :=
  [.provideService, .provideService, .provideService, .provideService, .resourceDispose]

/-- 修复后注册序：Effect → Provide×4 → Inject。 -/
def orderAfter : List OwnDisposer :=
  [.resourceDispose, .provideService, .provideService, .provideService, .provideService]

-- #994 修复前反例（`#eval` 可见）：执行序中 resourceDispose 最先回收，依赖插件
-- 四次拆卸全部观察到 [releasedState, releasedState, releasedState, releasedState]
-- ——存储已关、租约已释放。
#eval reclaimTrace orderBefore

/-- 依赖插件可正常拆卸（Bool 判定版）：存储开着且租约仍被持有。 -/
def healthyB (s : ResourceState) : Bool := s.storeOpen && s.leaseHeld

/-- #994 修复前反例（回归锚）：修复前注册序下依赖插件每次拆卸都观察到
    「存储已关、租约已释放」。 -/
theorem before_dependent_teardown_unhealthy :
    (reclaimTrace orderBefore).all (fun s => !healthyB s) = true := by
  decide

/-- 修复后实例：依赖插件四次拆卸全部观察到「存储开着、租约仍被持有」。
    一般情形由 `dependent_teardown_healthy_iff_resource_first` 覆盖。 -/
theorem after_dependent_teardown_healthy :
    (reclaimTrace orderAfter).all healthyB = true := by
  decide

/-- （第二宿主）修复位置下，依赖插件拆卸期间另一个宿主拿不到租约——
    `dependent_teardown_healthy_iff_resource_first` 的直接推论。 -/
theorem second_host_cannot_acquire_during_dependent_teardown (ds : List OwnDisposer)
    (h : ResourceRegisteredFirst ds = true) :
    ∀ s ∈ reclaimTrace ds, ¬ SecondHostAcquires s := by
  intro s hs hacq
  have hhealthy := (dependent_teardown_healthy_iff_resource_first ds).2 h s hs
  have hheld : s.leaseHeld = false := hacq
  rw [hhealthy.2] at hheld
  cases hheld

end LongeFormal.DurableTasks.UnloadOrder
