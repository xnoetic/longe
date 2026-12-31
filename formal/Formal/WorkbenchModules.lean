/-
Longe Host · M5 可替换的工作台模块：R-90～R-93（D-71、D-68 第二点、工作台 R-64）。先于实现写成，照语义包写。

实现到模型的映射表（实现在 `host/Longe.Core/WorkbenchModules.cs`、`Admission.cs`、`Wiring.cs`、`ViewRegistry.cs`）：
  ModuleKind            → WorkbenchModule（models / usage / terminal）
  isReplaceable         → WorkbenchModules.IsReplaceable（terminal 恒 false）
  admitTakeover         → Admission.TerminalTakeoverAllowed / WorkbenchModules.AdmitTakeover
  effectiveOwner        → WorkbenchModules.EffectiveOwner（Wiring.Answering 的工作台三模块特化）
  transition            → WorkbenchModules.Step（安装接替、无接替安装、手动切换、撤回、停用/修复/卸载回退、重选/在途作废）
  moduleViewAlive       → ViewRegistry.IsModuleViewAlive（三重存活判定）
  canOpenView           → ViewRegistry.CanOpenForApp（按应用配额与全局上限）

方向前提：
  * 工作台自带记为 `0`；两款测试或第三方提供方记为 `1`、`2`（`builtin = 0`）。
  * 终端接替硬拒绝（`TERMINAL_TAKEOVER_FORBIDDEN`）不依赖开发者模式或签名者（R-91、工作台待裁定 31）。
  * 密钥与自带设置零暴露（`secretsExposed = false`）是本模型的接口契约不变量；真实请求载荷与存储目录隔离由宿主/工作台集成测试核对。
-/
namespace Formal.WorkbenchModules

/-- 工作台三块对应正式接口：`longe.workbench.models@1`、`longe.workbench.usage@1`、`longe.workbench.terminal@1`。 -/
inductive ModuleKind where
  | models | usage | terminal
  deriving DecidableEq, Repr

/-- 提供方编号：`0` 表示工作台自带，`1`、`2` 表示其他已安装应用。 -/
abbrev ProviderId := Nat
def builtin : ProviderId := 0

/-- 接替提供方的当前运行状态。 -/
inductive RunState where
  | active | disabled | repair | removed
  deriving DecidableEq, Repr

/-- 准入时针对工作台模块接替的判定结果（R-91）。 -/
inductive AdmitOut where
  | ok | terminalForbidden
  deriving DecidableEq, Repr

/-- 动作结果（R-90、R-91）。 -/
inductive StepOut where
  | ok | terminalForbidden | takeoverChanged | notDeclared
  deriving DecidableEq, Repr

/-- R-90、R-91：只有模型配置与用量与额度开放接替；终端恒不开放。 -/
def isReplaceable : ModuleKind → Bool
  | .models => true
  | .usage => true
  | .terminal => false

/-- R-91：安装预检、提交与打包在确认前统一检查；任何试图接替终端的包（无论模式或签名者）恒被拒。 -/
def admitTakeover (m : ModuleKind) (supersedes : Bool) (_devMode : Bool) (_bundled : Bool) : AdmitOut :=
  if supersedes && !isReplaceable m then .terminalForbidden else .ok

/-- 单块工作台模块的状态。 -/
structure Slot where
  /-- 已同意的接替方；`none` 表示使用自带。 -/
  consent : Option ProviderId
  /-- 该接替方当前状态（仅当 `consent = some _` 时有意义）。 -/
  providerState : RunState
  /-- 在途调用是否因本次变更而作废。 -/
  inFlightVoided : Bool
  /-- 会话已选模型是否需要重新选择（仅 `models` 语义使用）。 -/
  reselectRequired : Bool
  /-- 是否将工作台自带设置或密钥交给接替应用（恒为 `false`）。 -/
  secretsExposed : Bool
  deriving DecidableEq, Repr

def Slot.initial : Slot :=
  { consent := none
    providerState := .active
    inFlightVoided := false
    reselectRequired := false
    secretsExposed := false }

/-- R-90：当前实际承接方。无同意、或接替方已停用/需修复/已卸载时，自动回退为工作台自带。 -/
def effectiveOwner (s : Slot) : ProviderId :=
  match s.consent with
  | none => builtin
  | some p =>
    match s.providerState with
    | .active => p
    | .disabled | .repair | .removed => builtin

/-- R-90：预检将列出的被接替对象；终端或未写 `supersedes` 时返回 `none`。 -/
def takeoverTarget (m : ModuleKind) (s : Slot) (incoming : ProviderId) (supersedes : Bool) : Option ProviderId :=
  if !supersedes || !isReplaceable m || incoming == builtin then none
  else
    let cur := effectiveOwner s
    if cur == incoming then none else some cur

/-- 施加提供方变化后的通用收尾：仅当 `models` 的实际承接方变化时作废在途调用并要求重选模型（R-92）。 -/
def settle (m : ModuleKind) (before after : Slot) : Slot :=
  let changed := effectiveOwner before != effectiveOwner after
  let isModels := m == .models
  { after with
    inFlightVoided := isModels && changed
    reselectRequired := isModels && (before.reselectRequired || changed)
    secretsExposed := false }

inductive Act where
  /-- 安装一个提供同一接口的应用；`seen` 是用户在预检里确认过的被接替对象。 -/
  | install (incoming : ProviderId) (supersedes : Bool) (seen : Option ProviderId)
  /-- 管理页手动切换到工作台自带（`none`）或另一款已装提供方（`some p`）。 -/
  | manualSwitch (target : Option ProviderId)
  /-- 当前接替方停用、需修复或卸载。 -/
  | providerStatus (next : RunState)
  /-- 用户在受信选择器重新选定模型（清除重选标记）。 -/
  | reselectModel
  deriving DecidableEq, Repr

/-- R-90～R-92：单步状态转移（纯函数）。 -/
def step (m : ModuleKind) (s : Slot) (a : Act) : StepOut × Slot :=
  match a with
  | .install incoming supersedes seen =>
    if supersedes && !isReplaceable m then
      (.terminalForbidden, s)
    else if !supersedes then
      (.ok, { s with inFlightVoided := false })
    else
      let target := takeoverTarget m s incoming true
      if seen != target then
        (.takeoverChanged, s)
      else
        match target with
        | none => (.ok, { s with inFlightVoided := false })
        | some _ =>
          let next := { s with consent := some incoming, providerState := .active }
          (.ok, settle m s next)
  | .manualSwitch target =>
    match target with
    | none =>
      let next := { s with consent := none, providerState := .active }
      (.ok, settle m s next)
    | some p =>
      if !isReplaceable m then
        (.terminalForbidden, s)
      else if p == builtin then
        let next := { s with consent := none, providerState := .active }
        (.ok, settle m s next)
      else
        let next := { s with consent := some p, providerState := .active }
        (.ok, settle m s next)
  | .providerStatus nextState =>
    match s.consent with
    | none => (.ok, { s with inFlightVoided := false })
    | some p =>
      let updated :=
        match nextState with
        | .removed => { s with consent := none, providerState := .removed }
        | st => { s with consent := some p, providerState := st }
      (.ok, settle m s updated)
  | .reselectModel =>
    (.ok, { s with reselectRequired := false, inFlightVoided := false })

def runSteps (m : ModuleKind) (s : Slot) (as : List Act) : Slot :=
  as.foldl (fun cur a => (step m cur a).2) s

/-- R-93、D-71 第八点：嵌入模块视图存活条件（三重同时有效）。 -/
def moduleViewAlive (providerActive providerGenMatch hostActive hostGenMatch consentUsable : Bool) : Bool :=
  providerActive && providerGenMatch && hostActive && hostGenMatch && consentUsable

/-- R-93、D-71 第八点：按应用配额与全局上限准入。 -/
def canOpenView (appLive totalLive maxPerApp maxGlobal : Nat) : Bool :=
  decide (appLive < maxPerApp) && decide (totalLive < maxGlobal)

/-! ## 核心定理 -/

-- R-91：无论开发者模式是否打开、是否随附签名，接替终端的请求恒在确认前被拒绝。
theorem terminal_takeover_always_refused (devMode bundled : Bool) :
    admitTakeover .terminal true devMode bundled = .terminalForbidden := rfl

-- R-91：安装终端接替包与手动切换终端均被硬拒绝且零状态改变。
theorem terminal_install_refused_noop (s : Slot) (p : ProviderId) (seen : Option ProviderId) :
    step .terminal s (.install p true seen) = (.terminalForbidden, s) := rfl

theorem terminal_manual_switch_refused_noop (s : Slot) (p : ProviderId) :
    step .terminal s (.manualSwitch (some p)) = (.terminalForbidden, s) := rfl

-- R-90 / S-86：提供终端接口但未写接替声明时允许准入，且不改变终端归属。
theorem unmarked_terminal_admitted (devMode bundled : Bool) :
    admitTakeover .terminal false devMode bundled = .ok := rfl

-- R-90 / S-86：无接替声明的安装不改变任何模块的当前归属与同意。
theorem unmarked_install_preserves_owner (m : ModuleKind) (s : Slot) (p : ProviderId) (seen : Option ProviderId) :
    let (out, next) := step m s (.install p false seen)
    out = .ok ∧ next.consent = s.consent ∧ effectiveOwner next = effectiveOwner s := by
  simp [step, effectiveOwner]

-- R-90 / S-85：预检清单变化时退回 TAKEOVER_CHANGED，状态完全不变。
theorem stale_takeover_preview_noop (m : ModuleKind) (s : Slot) (p : ProviderId) (seen : Option ProviderId)
    (hm : isReplaceable m = true) (hdiff : seen ≠ takeoverTarget m s p true) :
    step m s (.install p true seen) = (.takeoverChanged, s) := by
  have hne : (seen != takeoverTarget m s p true) = true := bne_iff_ne.mpr hdiff
  simp [step, hm, hne]

-- R-90 / S-85：已有一款接替应用时再装一款带接替声明并确认的新应用，后者接替前者。
theorem second_taker_replaces_first (m : ModuleKind) (s : Slot) (p : ProviderId)
    (hm : isReplaceable m = true) (hp : p ≠ builtin) (hcur : effectiveOwner s ≠ p) :
    let seen := takeoverTarget m s p true
    let (out, next) := step m s (.install p true seen)
    out = .ok ∧ next.consent = some p ∧ effectiveOwner next = p := by
  have hpb : (p == builtin) = false := beq_eq_false_iff_ne.mpr hp
  have ht : takeoverTarget m s p true = some (effectiveOwner s) := by
    simp [takeoverTarget, hm, hpb, hcur]
  simp only [step, ht, hm, Bool.not_true, Bool.and_false, Bool.false_eq_true, ↓reduceIte,
    bne_self_eq_false, settle, effectiveOwner, and_self]

-- R-90 / S-87：停用或修复后立即回退到工作台自带，同时保留同意。
theorem disabled_falls_back_keeps_consent (m : ModuleKind) (s : Slot) (p : ProviderId) (hc : s.consent = some p) :
    let (_, next) := step m s (.providerStatus .disabled)
    next.consent = some p ∧ effectiveOwner next = builtin := by
  simp [step, settle, hc, effectiveOwner]

theorem repair_falls_back_keeps_consent (m : ModuleKind) (s : Slot) (p : ProviderId) (hc : s.consent = some p) :
    let (_, next) := step m s (.providerStatus .repair)
    next.consent = some p ∧ effectiveOwner next = builtin := by
  simp [step, settle, hc, effectiveOwner]

-- R-90 / S-87：卸载后立即回退到工作台自带，且同意作废（不自动改接第三款）。
theorem removed_falls_back_voids_consent (m : ModuleKind) (s : Slot) (p : ProviderId) (hc : s.consent = some p) :
    let (_, next) := step m s (.providerStatus .removed)
    next.consent = none ∧ effectiveOwner next = builtin := by
  simp [step, settle, hc, effectiveOwner]

-- R-90 / S-86：手动换回工作台自带立即生效。
theorem manual_switch_to_builtin_restores_own (m : ModuleKind) (s : Slot) :
    let (out, next) := step m s (.manualSwitch none)
    out = .ok ∧ next.consent = none ∧ effectiveOwner next = builtin := by
  simp [step, settle, effectiveOwner]

-- R-91 不变量：任意合法步骤序列下，终端的同意恒为空、实际归属恒为工作台自带。
theorem terminal_step_preserves_builtin (s : Slot) (a : Act) (hc : s.consent = none) :
    (step .terminal s a).2.consent = none ∧ effectiveOwner (step .terminal s a).2 = builtin := by
  cases a with
  | install p sup seen =>
    cases sup <;> simp [step, isReplaceable, hc, effectiveOwner]
  | manualSwitch t =>
    cases t <;> simp [step, settle, isReplaceable, hc, effectiveOwner]
  | providerStatus st =>
    simp [step, hc, effectiveOwner]
  | reselectModel =>
    simp [step, hc, effectiveOwner]

theorem terminal_always_builtin (as : List Act) :
    let final := runSteps .terminal Slot.initial as
    final.consent = none ∧ effectiveOwner final = builtin := by
  have inv : ∀ (bs : List Act) (s : Slot), s.consent = none →
      (runSteps .terminal s bs).consent = none ∧ effectiveOwner (runSteps .terminal s bs) = builtin := by
    intro bs
    induction bs with
    | nil =>
      intro s hc
      exact ⟨hc, by simp [runSteps, effectiveOwner, hc]⟩
    | cons a bs ih =>
      intro s hc
      exact ih (step .terminal s a).2 (terminal_step_preserves_builtin s a hc).1
  exact inv as Slot.initial rfl

-- R-92 / S-88：模型配置模块的实际承接方发生变化时，必作废在途调用并要求重选模型。
theorem model_change_voids_flight_and_requires_reselect (before after : Slot)
    (h : effectiveOwner before ≠ effectiveOwner after) :
    let s := settle .models before after
    s.inFlightVoided = true ∧ s.reselectRequired = true := by
  have hne : (effectiveOwner before != effectiveOwner after) = true := bne_iff_ne.mpr h
  simp [settle, hne]

-- R-92 / D-17：任意步骤序列下工作台密钥与自带设置均不暴露给接替应用。
theorem step_never_exposes_secrets (m : ModuleKind) (s : Slot) (a : Act) (h : s.secretsExposed = false) :
    (step m s a).2.secretsExposed = false := by
  cases a with
  | install p sup seen =>
    dsimp [step]
    by_cases h1 : (sup && !isReplaceable m) = true
    · simp [h1, h]
    · by_cases h2 : (!sup) = true
      · simp [h1, h2, h]
      · simp only [h1, h2, Bool.false_eq_true, ↓reduceIte]
        by_cases h3 : (seen != takeoverTarget m s p true) = true
        · simp [h3, h]
        · simp only [h3, Bool.false_eq_true, ↓reduceIte]
          cases takeoverTarget m s p true <;> simp [settle, h]
  | manualSwitch t =>
    cases t with
    | none => simp [step, settle, h]
    | some p =>
      dsimp [step]
      by_cases h1 : (!isReplaceable m) = true
      · simp [h1, h]
      · by_cases h2 : (p == builtin) = true <;> simp [h1, h2, settle, h]
  | providerStatus st =>
    dsimp [step]
    cases s.consent with
    | none => simp [h]
    | some p => simp [settle]
  | reselectModel =>
    simp [step, h]

theorem run_never_exposes_secrets (m : ModuleKind) (as : List Act) :
    (runSteps m Slot.initial as).secretsExposed = false := by
  have inv : ∀ (bs : List Act) (s : Slot), s.secretsExposed = false →
      (runSteps m s bs).secretsExposed = false := by
    intro bs
    induction bs with
    | nil => intro s h; exact h
    | cons a bs ih => intro s h; exact ih (step m s a).2 (step_never_exposes_secrets m s a h)
  exact inv as Slot.initial rfl

-- R-93 / D-71 第八点：嵌入模块视图存活当且仅当提供方代次、宿主工作台代次与接线同意三者同时有效。
theorem embedded_view_triple_liveness (pAct pGen hAct hGen usable : Bool) :
    moduleViewAlive pAct pGen hAct hGen usable = true ↔
      pAct = true ∧ pGen = true ∧ hAct = true ∧ hGen = true ∧ usable = true := by
  simp [moduleViewAlive, Bool.and_eq_true, and_assoc]

-- R-93 / D-71 第八点：达到每应用配额或全局上限时拒绝新开视图。
theorem per_app_view_quota_enforced (appLive totalLive maxPerApp maxGlobal : Nat)
    (h : appLive ≥ maxPerApp) :
    canOpenView appLive totalLive maxPerApp maxGlobal = false := by
  simp [canOpenView, Nat.not_lt.mpr h]

theorem global_view_quota_enforced (appLive totalLive maxPerApp maxGlobal : Nat)
    (h : totalLive ≥ maxGlobal) :
    canOpenView appLive totalLive maxPerApp maxGlobal = false := by
  simp [canOpenView, Nat.not_lt.mpr h]

end Formal.WorkbenchModules
