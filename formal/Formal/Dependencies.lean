import Formal.Admission

/-
Longe Host · M4 依赖：R-16～R-21 对全体应用的判定。先于实现写成，照语义包写。

实现到模型的映射表（实现名在 `host/Longe.Core/Dependencies.cs`）：
  App、World                  → Dependencies.Node、跨应用互斥里读出的全体应用
  present、awaitingRepair      → Dependencies.Present、Dependencies.AwaitingRepair
  unmet、dependents、refusing  → Dependencies.Unmet、Dependencies.Dependents、Dependencies.Refusing
  onCycle                     → Dependencies.OnCycle
  judge                       → Dependencies.Judge（与它批准的状态变更在同一次跨应用互斥的更新里）
  apply                       → 单一写入者按判定写入各应用的记录
  recheck                     → 启动复核（R-13、R-14、R-20、R-25），各应用各自进行

方向前提：
  * 应用由发布者和包 ID 合成的身份区分，这里写成字符串 `id`。发布者按 D-15 换钥后的轮换证明
    在 D-15 实现之前不在模型里，只按当前身份匹配（R-16 末句）。
  * 有结果待核对的应用（`pending`）按仍在启用处理（R-18），它的 `deps` 取在用的包与待生效的包的
    依赖之并，由实现在读出全体应用时合成；作为被依赖的一方，待核对不算在场（R-16）。
  * `judge` 和 `apply` 在同一次跨应用互斥的更新里，一步完成，其间没有别的应用改变（R-21）。
    中断等于这一步没有生效。存储原子性、跨进程互斥、回执各应用各自记录，在集成测试里核对。
  * 准入（Admission）先于本模型：不能依赖自己、依赖写法、能力和签名都在那里判定。
  * 成环按长度不超过应用数的路径判定。简单环不长于它经过的应用数，所以这与任意长度的环等价；
    这一步是图论的常识，本模型没有证明它。
-/
namespace Formal.Dependencies

open Formal.Admission

inductive St where
  | absent | active | disabled | repair
  deriving DecidableEq, Repr

/-- 一项依赖：被依赖应用的身份和版本范围（R-16）。 -/
structure Dep where
  target : String
  range : Range
  deriving DecidableEq, Repr

structure App where
  id : String
  st : St
  pending : Bool
  ver : Ver
  deps : List Dep
  dev : Bool
  deriving DecidableEq, Repr

abbrev World := List App

/-- 启用中：已启用，或有结果待核对的操作（R-18）。 -/
def App.enabled (a : App) : Bool := a.st == .active || a.pending

/-- R-16：依赖在场。这一身份的应用已启用、没有待核对的操作、在用版本落在范围内。 -/
def present (w : World) (d : Dep) : Bool :=
  w.any fun b => b.id == d.target && b.st == .active && !b.pending && d.range.has b.ver

/-- R-20：被依赖的应用需修复，依赖它的应用照常运行，管理页标出依赖待修复。 -/
def awaitingRepair (w : World) (d : Dep) : Bool :=
  w.any fun b => b.id == d.target && b.st == .repair

def held (w : World) (d : Dep) : Bool := present w d || awaitingRepair w d

/-- R-21：被依赖的应用靠开发者模式安装且在启用。 -/
def devTarget (w : World) (d : Dep) : Bool :=
  w.any fun b => b.id == d.target && b.enabled && b.dev

/-- 每个启用中的应用，每项依赖都在场或在等被依赖的应用修复。 -/
def depsHeld (w : World) : Prop :=
  ∀ a ∈ w, a.enabled = true → ∀ d ∈ a.deps, held w d = true

/-- 没有启用中的普通应用依赖启用中的、靠开发者模式安装的应用。 -/
def devRule (w : World) : Prop :=
  ∀ a ∈ w, a.enabled = true → a.dev = false → ∀ d ∈ a.deps, devTarget w d = false

/-- 依赖边：两端都在启用，前者有一项依赖指向后者。 -/
def edge (w : World) (a b : String) : Bool :=
  w.any (fun x => x.id == a && x.enabled && x.deps.any (·.target == b)) &&
    w.any (fun y => y.id == b && y.enabled)

/-- 走不超过 `n` 条依赖边能从 `a` 到 `b`。 -/
def reach (w : World) : Nat → String → String → Bool
  | 0, _, _ => false
  | n + 1, a, b => edge w a b || w.any (fun c => edge w a c.id && reach w n c.id b)

/-- 在环上的应用。 -/
def onCycle (w : World) : List String :=
  (w.filter fun c => reach w w.length c.id c.id).map (·.id)

def acyclic (w : World) : Prop := onCycle w = []

/-- 不变式：依赖都在、没有环、普通应用不依赖靠开发者模式安装的应用。 -/
def Inv (w : World) : Prop := depsHeld w ∧ devRule w ∧ acyclic w

/-- 让某款应用处于启用的包：版本、依赖、是否靠开发者模式安装。 -/
structure Pkg where
  ver : Ver
  deps : List Dep
  dev : Bool
  deriving DecidableEq, Repr

/-- 安装、升级、启用、恢复、重装同一版本都让 `x` 以包 `p` 启用（R-17）；停用、卸载让它不再启用（R-18）。 -/
inductive Act where
  | activate (x : String) (p : Pkg)
  | deactivate (x : String) (removed : Bool)
  deriving DecidableEq, Repr

def setApp (w : World) (x : String) (f : App → App) : World :=
  w.map fun a => if a.id == x then f a else a

def turnOn (p : Pkg) (a : App) : App :=
  { a with st := .active, pending := false, ver := p.ver, deps := p.deps, dev := p.dev }

def turnOff (removed : Bool) (a : App) : App :=
  { a with st := if removed then .absent else .disabled, pending := false }

def apply (w : World) : Act → World
  | .activate x p => setApp w x (turnOn p)
  | .deactivate x r => setApp w x (turnOff r)

inductive Out where
  | ok
  | unmet (deps : List Dep)
  | dependedOn (ids : List String)
  | cycle (ids : List String)
  deriving DecidableEq, Repr

def Out.code : Out → String
  | .ok => "OK"
  | .unmet _ => "DEPENDENCY_UNMET"
  | .dependedOn _ => "DEPENDED_ON"
  | .cycle _ => "DEPENDENCY_CYCLE"

/-- R-17、R-21：`x` 以 `p` 启用时不满足的依赖。依赖自己、不在场，或普通应用依赖靠开发者模式安装的应用。 -/
def unmet (w : World) (x : String) (p : Pkg) : List Dep :=
  p.deps.filter fun d => d.target == x || !present w d || (!p.dev && devTarget w d)

/-- R-18：启用中（含待核对）且有一项依赖指向 `x` 的应用。 -/
def dependents (w : World) (x : String) : List App :=
  w.filter fun a => a.id != x && a.enabled && a.deps.any (·.target == x)

/-- R-19、R-21：`x` 改用 `p` 后不接受它的、依赖它的应用：范围不含新版本，或普通应用遇上靠开发者模式安装的包。 -/
def refusing (w : World) (x : String) (p : Pkg) : List String :=
  ((dependents w x).filter fun a =>
    a.deps.any fun d => d.target == x && (!d.range.has p.ver || (p.dev && !a.dev))).map (·.id)

/-- R-17 至 R-21 的跨应用复核。同时不满足几项时先答复本应用的依赖，再答复依赖它的应用，最后答复成环。 -/
def judge (w : World) : Act → Out
  | .activate x p =>
    if !(unmet w x p).isEmpty then .unmet (unmet w x p)
    else if !(refusing w x p).isEmpty then .dependedOn (refusing w x p)
    else if !(onCycle (apply w (.activate x p))).isEmpty then .cycle (onCycle (apply w (.activate x p)))
    else .ok
  | .deactivate x _ =>
    if (dependents w x).isEmpty then .ok else .dependedOn ((dependents w x).map (·.id))

/-- 单一写入者：判定通过才写入，否则不变，被拦下的一方不留回执。 -/
def step (w : World) (a : Act) : World := if judge w a = .ok then apply w a else w

/-- 启动复核：在用的包不再通过准入的已启用应用进入修复，其他应用不动（R-13、R-14、R-20、R-25）。
有结果待核对、启动时核对不了的应用照 R-5 保持待核对，不在这里复核。 -/
def recheckOne (pass : App → Bool) (a : App) : App :=
  if a.st == .active && !a.pending && !pass a then { a with st := .repair } else a

def recheck (pass : App → Bool) (w : World) : World := w.map (recheckOne pass)

/-! ## 引理 -/

theorem setApp_any (w : World) (x : String) (f : App → App) (q : App → Bool)
    (h : ∀ a, a.id = x → q (f a) = q a) : (setApp w x f).any q = w.any q := by
  unfold setApp
  rw [List.any_map]
  congr 1
  funext a
  simp only [Function.comp]
  by_cases e : a.id = x
  · simp [e, h a e]
  · simp [e]

theorem turnOn_id (p : Pkg) (a : App) : (turnOn p a).id = a.id := rfl
theorem turnOff_id (r : Bool) (a : App) : (turnOff r a).id = a.id := rfl

/-- 只看身份不同于 `x` 的记录的条件，在改写 `x` 之后不变。 -/
theorem setApp_any_other (w : World) (x t : String) (f : App → App) (q : App → Bool)
    (hf : ∀ a, (f a).id = a.id) (ht : t ≠ x) :
    (setApp w x f).any (fun b => b.id == t && q b) = w.any (fun b => b.id == t && q b) := by
  apply setApp_any
  intro a e
  have : (a.id == t) = false := by simp [e]; exact fun h => ht h.symm
  simp [hf a, this]

theorem present_other (w : World) (x : String) (f : App → App) (d : Dep)
    (hf : ∀ a, (f a).id = a.id) (ht : d.target ≠ x) : present (setApp w x f) d = present w d := by
  unfold present
  have := setApp_any_other w x d.target f (fun b => b.st == .active && !b.pending && d.range.has b.ver) hf ht
  simpa [Bool.and_assoc] using this

theorem awaiting_other (w : World) (x : String) (f : App → App) (d : Dep)
    (hf : ∀ a, (f a).id = a.id) (ht : d.target ≠ x) :
    awaitingRepair (setApp w x f) d = awaitingRepair w d := by
  unfold awaitingRepair
  exact setApp_any_other w x d.target f (fun b => b.st == .repair) hf ht

theorem held_other (w : World) (x : String) (f : App → App) (d : Dep)
    (hf : ∀ a, (f a).id = a.id) (ht : d.target ≠ x) : held (setApp w x f) d = held w d := by
  simp [held, present_other w x f d hf ht, awaiting_other w x f d hf ht]

theorem devTarget_other (w : World) (x : String) (f : App → App) (d : Dep)
    (hf : ∀ a, (f a).id = a.id) (ht : d.target ≠ x) : devTarget (setApp w x f) d = devTarget w d := by
  unfold devTarget
  have := setApp_any_other w x d.target f (fun b => b.enabled && b.dev) hf ht
  simpa [Bool.and_assoc] using this

theorem mem_setApp (w : World) (x : String) (f : App → App) (a' : App) :
    a' ∈ setApp w x f ↔ ∃ a ∈ w, (if a.id == x then f a else a) = a' := by
  simp [setApp, List.mem_map]

/-- 存在 `x` 的记录时，改写后它就是 `f` 作用后的样子。 -/
theorem mem_setApp_target (w : World) (x : String) (f : App → App) (a : App)
    (ha : a ∈ w) (hx : a.id = x) : f a ∈ setApp w x f :=
  (mem_setApp w x f (f a)).mpr ⟨a, ha, by simp [hx]⟩

theorem turnOff_disabled (r : Bool) (a : App) : (turnOff r a).enabled = false := by
  cases r <;> simp [turnOff, App.enabled]

/-! ## R-17 至 R-21：判定通过的动作保持不变式 -/

theorem unmet_nil (w : World) (x : String) (p : Pkg) (h : unmet w x p = []) (d : Dep)
    (hd : d ∈ p.deps) : d.target ≠ x ∧ present w d = true ∧ (p.dev = false → devTarget w d = false) := by
  have : d ∉ unmet w x p := by simp [h]
  simp only [unmet, List.mem_filter, not_and, Bool.or_eq_true, beq_iff_eq, Bool.not_eq_true',
    Bool.and_eq_true] at this
  have := this hd
  refine ⟨fun e => this (Or.inl (Or.inl e)), ?_, ?_⟩
  · cases hp : present w d
    · exact absurd (Or.inl (Or.inr hp)) this
    · rfl
  · intro hdev
    cases hdt : devTarget w d
    · rfl
    · exact absurd (Or.inr ⟨hdev, hdt⟩) this

theorem refusing_nil (w : World) (x : String) (p : Pkg) (h : refusing w x p = []) (a : App)
    (ha : a ∈ w) (hid : a.id ≠ x) (hen : a.enabled = true) (d : Dep) (hd : d ∈ a.deps)
    (ht : d.target = x) : d.range.has p.ver = true ∧ (p.dev = true → a.dev = true) := by
  have hdep : a ∈ dependents w x := by
    simp only [dependents, List.mem_filter, Bool.and_eq_true, bne_iff_ne, ne_eq, List.any_eq_true,
      beq_iff_eq]
    exact ⟨ha, ⟨hid, hen⟩, d, hd, ht⟩
  have key : (a.deps.any fun d => d.target == x && (!d.range.has p.ver || (p.dev && !a.dev))) = false := by
    cases hk : (a.deps.any fun d => d.target == x && (!d.range.has p.ver || (p.dev && !a.dev)))
    · rfl
    · exfalso
      have : a.id ∈ refusing w x p := by
        simp only [refusing, List.mem_map, List.mem_filter]
        exact ⟨a, ⟨hdep, hk⟩, rfl⟩
      simp [h] at this
  rw [List.any_eq_false] at key
  have hk := key d hd
  constructor
  · cases hr : d.range.has p.ver
    · exfalso; apply hk; simp [ht, hr]
    · rfl
  · intro hp
    cases hdv : a.dev
    · exfalso; apply hk; simp [ht, hp, hdv]
    · rfl

theorem activate_ok (w : World) (x : String) (p : Pkg) (e : judge w (.activate x p) = .ok) :
    unmet w x p = [] ∧ refusing w x p = [] ∧ onCycle (apply w (.activate x p)) = [] := by
  unfold judge at e
  cases hu : unmet w x p with
  | cons _ _ => simp [hu] at e
  | nil =>
    cases hr : refusing w x p with
    | cons _ _ => simp [hu, hr] at e
    | nil =>
      cases hc : onCycle (apply w (.activate x p)) with
      | cons _ _ => simp [hu, hr, hc] at e
      | nil => exact ⟨rfl, rfl, rfl⟩

theorem deactivate_ok (w : World) (x : String) (r : Bool) (e : judge w (.deactivate x r) = .ok) :
    dependents w x = [] := by
  unfold judge at e
  cases hd : dependents w x with
  | nil => rfl
  | cons _ _ => simp [hd] at e

theorem not_dependent (w : World) (x : String) (h : dependents w x = []) (a : App) (ha : a ∈ w)
    (hid : a.id ≠ x) (hen : a.enabled = true) (d : Dep) (hd : d ∈ a.deps) : d.target ≠ x := by
  intro ht
  have : a ∈ dependents w x := by
    simp only [dependents, List.mem_filter, Bool.and_eq_true, bne_iff_ne, ne_eq, List.any_eq_true,
      beq_iff_eq]
    exact ⟨ha, ⟨hid, hen⟩, d, hd, ht⟩
  simp [h] at this

/-- 依赖指向 `x` 且依赖在场或在等修复时，`x` 的记录存在。 -/
theorem held_target_exists (w : World) (d : Dep) (h : held w d = true) : ∃ b ∈ w, b.id = d.target := by
  simp only [held, present, awaitingRepair, Bool.or_eq_true, List.any_eq_true, Bool.and_eq_true,
    beq_iff_eq] at h
  rcases h with ⟨b, hb, ⟨⟨⟨hid, _⟩, _⟩, _⟩⟩ | ⟨b, hb, hid, _⟩
  · exact ⟨b, hb, hid⟩
  · exact ⟨b, hb, hid⟩

-- R-17、R-19. 安装、升级、启用、恢复、重装同一版本生效时，新版本声明的每项依赖都在场，
-- 依赖它的启用中应用的依赖仍然满足。
theorem activation_holds_deps (w : World) (x : String) (p : Pkg) (hw : depsHeld w)
    (e : judge w (.activate x p) = .ok) : depsHeld (apply w (.activate x p)) := by
  obtain ⟨hu, hr, _⟩ := activate_ok w x p e
  intro a' ha' hen d hd
  simp only [apply] at ha' ⊢
  obtain ⟨a, ha, rfl⟩ := (mem_setApp w x (turnOn p) a').mp ha'
  by_cases hx : a.id = x
  · simp only [hx, beq_self_eq_true, ↓reduceIte] at hd
    obtain ⟨hne, hp, _⟩ := unmet_nil w x p hu d hd
    simp [held, present_other w x (turnOn p) d (turnOn_id p) hne, hp]
  · have hax : (a.id == x) = false := by simpa using hx
    simp only [hax, Bool.false_eq_true, ↓reduceIte] at hen hd
    by_cases ht : d.target = x
    · obtain ⟨hrange, _⟩ := refusing_nil w x p hr a ha hx hen d hd ht
      obtain ⟨b, hb, hbid⟩ := held_target_exists w d (hw a ha hen d hd)
      have hmem := mem_setApp_target w x (turnOn p) b hb (hbid.trans ht)
      simp only [held, present, Bool.or_eq_true, List.any_eq_true]
      left
      exact ⟨turnOn p b, hmem, by simp [turnOn, hbid, hrange]⟩
    · rw [held_other w x (turnOn p) d (turnOn_id p) ht]
      exact hw a ha hen d hd

-- R-18. 停用、卸载被依赖的应用生效时，没有启用中的应用因此失去依赖。
theorem deactivation_holds_deps (w : World) (x : String) (r : Bool) (hw : depsHeld w)
    (e : judge w (.deactivate x r) = .ok) : depsHeld (apply w (.deactivate x r)) := by
  have hd0 := deactivate_ok w x r e
  intro a' ha' hen d hd
  simp only [apply] at ha' ⊢
  obtain ⟨a, ha, rfl⟩ := (mem_setApp w x (turnOff r) a').mp ha'
  by_cases hx : a.id = x
  · simp [hx, turnOff_disabled] at hen
  · have hax : (a.id == x) = false := by simpa using hx
    simp only [hax, Bool.false_eq_true, ↓reduceIte] at hen hd
    have ht := not_dependent w x hd0 a ha hx hen d hd
    rw [held_other w x (turnOff r) d (turnOff_id r) ht]
    exact hw a ha hen d hd

theorem activation_keeps_dev_rule (w : World) (x : String) (p : Pkg) (hw : devRule w)
    (e : judge w (.activate x p) = .ok) : devRule (apply w (.activate x p)) := by
  obtain ⟨hu, hr, _⟩ := activate_ok w x p e
  intro a' ha' hen hdev d hd
  simp only [apply] at ha' ⊢
  obtain ⟨a, ha, rfl⟩ := (mem_setApp w x (turnOn p) a').mp ha'
  by_cases hx : a.id = x
  · simp only [hx, beq_self_eq_true, ↓reduceIte] at hd hdev
    obtain ⟨hne, _, hdt⟩ := unmet_nil w x p hu d hd
    rw [devTarget_other w x (turnOn p) d (turnOn_id p) hne]
    exact hdt hdev
  · have hax : (a.id == x) = false := by simpa using hx
    simp only [hax, Bool.false_eq_true, ↓reduceIte] at hen hd hdev
    by_cases ht : d.target = x
    · obtain ⟨_, hp⟩ := refusing_nil w x p hr a ha hx hen d hd ht
      have hpdev : p.dev = false := by
        cases hq : p.dev
        · rfl
        · simp [hp hq] at hdev
      cases hdt : devTarget (setApp w x (turnOn p)) d
      · rfl
      · exfalso
        simp only [devTarget, List.any_eq_true, Bool.and_eq_true, beq_iff_eq] at hdt
        obtain ⟨b', hb', ⟨hid, _⟩, hbd⟩ := hdt
        obtain ⟨b, _, rfl⟩ := (mem_setApp w x (turnOn p) b').mp hb'
        by_cases hbx : b.id = x
        · simp [hbx, turnOn, hpdev] at hbd
        · simp [hbx] at hid
          exact hbx (hid.trans ht)
    · rw [devTarget_other w x (turnOn p) d (turnOn_id p) ht]
      exact hw a ha hen hdev d hd

theorem deactivation_keeps_dev_rule (w : World) (x : String) (r : Bool) (hw : devRule w)
    (e : judge w (.deactivate x r) = .ok) : devRule (apply w (.deactivate x r)) := by
  have hd0 := deactivate_ok w x r e
  intro a' ha' hen hdev d hd
  simp only [apply] at ha' ⊢
  obtain ⟨a, ha, rfl⟩ := (mem_setApp w x (turnOff r) a').mp ha'
  by_cases hx : a.id = x
  · simp [hx, turnOff_disabled] at hen
  · have hax : (a.id == x) = false := by simpa using hx
    simp only [hax, Bool.false_eq_true, ↓reduceIte] at hen hd hdev
    rw [devTarget_other w x (turnOff r) d (turnOff_id r) (not_dependent w x hd0 a ha hx hen d hd)]
    exact hw a ha hen hdev d hd

/-! ## 只关不开的改写不会造出环 -/

/-- 一次逐条改写：身份、依赖不变，改写后启用则改写前也启用。 -/
structure Shrinking (g : App → App) : Prop where
  id_eq : ∀ a, (g a).id = a.id
  deps_eq : ∀ a, (g a).deps = a.deps
  enabled_le : ∀ a, (g a).enabled = true → a.enabled = true

theorem edge_shrink (w : World) (g : App → App) (hg : Shrinking g) (a b : String)
    (h : edge (w.map g) a b = true) : edge w a b = true := by
  simp only [edge, List.any_map, Function.comp, Bool.and_eq_true, List.any_eq_true, beq_iff_eq] at h ⊢
  obtain ⟨⟨x, hx, ⟨hxid, hxen⟩, hxd⟩, ⟨y, hy, hyid, hyen⟩⟩ := h
  refine ⟨⟨x, hx, ⟨?_, hg.enabled_le x hxen⟩, ?_⟩, ⟨y, hy, ?_, hg.enabled_le y hyen⟩⟩
  · rw [← hg.id_eq x]; exact hxid
  · rw [← hg.deps_eq x]; exact hxd
  · rw [← hg.id_eq y]; exact hyid

theorem reach_shrink (w : World) (g : App → App) (hg : Shrinking g) :
    ∀ n a b, reach (w.map g) n a b = true → reach w n a b = true
  | 0, _, _, h => by simp [reach] at h
  | n + 1, a, b, h => by
    simp only [reach, Bool.or_eq_true, List.any_map, Function.comp, List.any_eq_true,
      Bool.and_eq_true] at h ⊢
    rcases h with h | ⟨c, hc, hca, hcb⟩
    · exact Or.inl (edge_shrink w g hg a b h)
    · rw [hg.id_eq c] at hca hcb
      exact Or.inr ⟨c, hc, edge_shrink w g hg a c.id hca, reach_shrink w g hg n c.id b hcb⟩

theorem acyclic_shrink (w : World) (g : App → App) (hg : Shrinking g) (h : acyclic w) :
    acyclic (w.map g) := by
  unfold acyclic onCycle at *
  simp only [List.map_eq_nil_iff, List.filter_eq_nil_iff, List.mem_map, forall_exists_index,
    and_imp, List.length_map] at h ⊢
  intro a' a ha e
  subst e
  rw [hg.id_eq a]
  intro hr
  exact h a ha (reach_shrink w g hg _ a.id a.id hr)

theorem setApp_eq_map (w : World) (x : String) (f : App → App) :
    setApp w x f = w.map (fun a => if a.id == x then f a else a) := rfl

theorem turnOff_shrinking (x : String) (r : Bool) :
    Shrinking (fun a => if a.id == x then turnOff r a else a) where
  id_eq a := by by_cases h : a.id = x <;> simp [h, turnOff]
  deps_eq a := by by_cases h : a.id = x <;> simp [h, turnOff]
  enabled_le a := by
    by_cases h : a.id = x
    · simp [h, turnOff_disabled]
    · simp [h]

-- R-21. 停用、卸载只关不开，不会造出依赖环，无需做环检测。
theorem deactivation_keeps_acyclic (w : World) (x : String) (r : Bool) (h : acyclic w) :
    acyclic (apply w (.deactivate x r)) := by
  simp only [apply, setApp_eq_map]
  exact acyclic_shrink w _ (turnOff_shrinking x r) h

-- R-21. 判定通过的安装、升级、启用、恢复和重装同一版本之后，启用中的应用之间没有环。
theorem activation_acyclic (w : World) (x : String) (p : Pkg) (e : judge w (.activate x p) = .ok) :
    acyclic (apply w (.activate x p)) :=
  (activate_ok w x p e).2.2

-- R-17 至 R-21. 单一写入者的每一步都保持不变式：所列动作不会让任何启用中的应用失去依赖，
-- 启用中的应用之间没有环，没有启用中的普通应用依赖靠开发者模式安装的应用。
theorem step_preserves (w : World) (act : Act) (h : Inv w) : Inv (step w act) := by
  obtain ⟨hd, hv, hc⟩ := h
  unfold step
  by_cases e : judge w act = .ok
  · simp only [e, ↓reduceIte]
    cases act with
    | activate x p =>
      exact ⟨activation_holds_deps w x p hd e, activation_keeps_dev_rule w x p hv e,
        activation_acyclic w x p e⟩
    | deactivate x r =>
      exact ⟨deactivation_holds_deps w x r hd e, deactivation_keeps_dev_rule w x r hv e,
        deactivation_keeps_acyclic w x r hc⟩
  · simp only [e, ↓reduceIte]
    exact ⟨hd, hv, hc⟩

/-! ## R-21：冲突的两个动作至多一方生效 -/

-- 先让依赖 y 的 x 以 p 启用（判定通过后写入），再停用或卸载 y：被拦下。
theorem install_then_deactivate (w : World) (x y : String) (p : Pkg) (r : Bool) (d : Dep)
    (hd : d ∈ p.deps) (ht : d.target = y) (hxy : x ≠ y) (hx : ∃ a ∈ w, a.id = x) :
    judge (apply w (.activate x p)) (.deactivate y r) ≠ .ok := by
  intro e2
  have h0 := deactivate_ok _ y r e2
  obtain ⟨a, ha, hid⟩ := hx
  have hmem := mem_setApp_target w x (turnOn p) a ha hid
  have hnot := not_dependent _ y h0 (turnOn p a) hmem (by simp [turnOn, hid, hxy])
    (by simp [turnOn, App.enabled]) d (by simpa [turnOn] using hd)
  exact hnot ht

-- 先停用或卸载 y，再装依赖 y 的 x：依赖不在场，被拦下。
theorem deactivate_then_install (w : World) (x y : String) (p : Pkg) (r : Bool) (d : Dep)
    (hd : d ∈ p.deps) (ht : d.target = y) :
    judge (apply w (.deactivate y r)) (.activate x p) ≠ .ok := by
  intro e2
  obtain ⟨hu, _, _⟩ := activate_ok _ x p e2
  obtain ⟨_, hp, _⟩ := unmet_nil _ x p hu d hd
  simp only [apply, present, setApp, List.any_map, Function.comp, List.any_eq_true,
    Bool.and_eq_true, beq_iff_eq, Bool.not_eq_true'] at hp
  obtain ⟨b, _, ⟨⟨hid, hst⟩, _⟩, _⟩ := hp
  by_cases hb : b.id = y
  · cases r <;> simp [hb, turnOff] at hst
  · simp [hb] at hid
    exact hb (hid.trans ht)

-- 先让依赖 y 的 x 以 p 启用，再把 y 升级、恢复到 x 的范围以外：被拦下。
theorem install_then_leave_range (w : World) (x y : String) (p q : Pkg) (d : Dep)
    (hd : d ∈ p.deps) (ht : d.target = y) (hxy : x ≠ y) (hx : ∃ a ∈ w, a.id = x)
    (hout : d.range.has q.ver = false) : judge (apply w (.activate x p)) (.activate y q) ≠ .ok := by
  intro e2
  obtain ⟨_, hr, _⟩ := activate_ok _ y q e2
  obtain ⟨a, ha, hid⟩ := hx
  have hmem := mem_setApp_target w x (turnOn p) a ha hid
  have := refusing_nil _ y q hr (turnOn p a) hmem (by simp [turnOn, hid, hxy])
    (by simp [turnOn, App.enabled]) d (by simpa [turnOn] using hd) ht
  rw [hout] at this
  exact Bool.false_ne_true this.1

-- 先把 y 升级、恢复到范围以外，再装依赖 y 的 x：依赖不在场，被拦下。
theorem leave_range_then_install (w : World) (x y : String) (p q : Pkg) (d : Dep)
    (hd : d ∈ p.deps) (ht : d.target = y) (hout : d.range.has q.ver = false) :
    judge (apply w (.activate y q)) (.activate x p) ≠ .ok := by
  intro e2
  obtain ⟨hu, _, _⟩ := activate_ok _ x p e2
  obtain ⟨_, hp, _⟩ := unmet_nil _ x p hu d hd
  simp only [apply, present, setApp, List.any_map, Function.comp, List.any_eq_true,
    Bool.and_eq_true, beq_iff_eq, Bool.not_eq_true'] at hp
  obtain ⟨b, _, ⟨⟨hid, _⟩, _⟩, hin⟩ := hp
  by_cases hb : b.id = y
  · simp [hb, turnOn, hout] at hin
  · simp [hb] at hid
    exact hb (hid.trans ht)

-- R-21 末句. 没有依赖关系的应用不为这类复核等待：没有启用中的应用依赖 x 时，停用、卸载 x 总能通过。
theorem unrelated_deactivation_ok (w : World) (x : String) (r : Bool)
    (h : ∀ a ∈ w, a.id ≠ x → a.enabled = true → ∀ d ∈ a.deps, d.target ≠ x) :
    judge w (.deactivate x r) = .ok := by
  have : dependents w x = [] := by
    simp only [dependents, List.filter_eq_nil_iff, Bool.and_eq_true, bne_iff_ne, ne_eq,
      List.any_eq_true, beq_iff_eq, not_and, not_exists]
    rintro a ha ⟨hid, hen⟩ d hd ht
    exact h a ha hid hen d hd ht
  simp [judge, this]

/-! ## R-20：启动复核与被依赖的应用损坏 -/

-- R-20. 启动复核只改在用的包不再通过准入的已启用应用，其他应用的状态、待核对、版本、依赖都不变。
theorem recheck_changes_only_failing (pass : App → Bool) (a : App) (h : recheckOne pass a ≠ a) :
    a.st = .active ∧ a.pending = false ∧ pass a = false := by
  unfold recheckOne at h
  by_cases c : (a.st == .active && !a.pending && !pass a) = true
  · simp only [Bool.and_eq_true, beq_iff_eq, Bool.not_eq_true'] at c
    exact ⟨c.1.1, c.1.2, c.2⟩
  · simp [c] at h

-- R-13、R-14、R-25. 启动复核之后，处于启用、没有待核对操作的应用都通过准入。
theorem recheck_leaves_only_passing (pass : App → Bool) (w : World) (a : App)
    (ha : a ∈ recheck pass w) (hst : a.st = .active) (hp : a.pending = false) : pass a = true := by
  simp only [recheck, List.mem_map] at ha
  obtain ⟨b, _, rfl⟩ := ha
  unfold recheckOne at hst hp ⊢
  cases hb : b.st <;> cases hq : pass b <;> cases hpb : b.pending <;> simp_all

theorem recheckOne_shrinking (pass : App → Bool) : Shrinking (recheckOne pass) where
  id_eq a := by unfold recheckOne; split <;> rfl
  deps_eq a := by unfold recheckOne; split <;> rfl
  enabled_le a := by
    unfold recheckOne
    split
    · simp [App.enabled]; intro h; simp [h]
    · exact id

-- R-20. 被依赖的应用在启动复核中损坏，依赖它的应用的依赖改为待修复，仍算满足：
-- 复核不让任何应用失去依赖，也不造出环。
theorem recheck_holds_deps (pass : App → Bool) (w : World) (hw : depsHeld w) :
    depsHeld (recheck pass w) := by
  intro a' ha' hen d hd
  simp only [recheck, List.mem_map] at ha'
  obtain ⟨a, ha, rfl⟩ := ha'
  have hen0 := (recheckOne_shrinking pass).enabled_le a hen
  rw [(recheckOne_shrinking pass).deps_eq a] at hd
  have hh := hw a ha hen0 d hd
  simp only [held, present, awaitingRepair, recheck, List.any_map, Function.comp, Bool.or_eq_true,
    List.any_eq_true, Bool.and_eq_true, beq_iff_eq, Bool.not_eq_true'] at hh ⊢
  rcases hh with ⟨b, hb, ⟨⟨hid, hst⟩, hp⟩, hin⟩ | ⟨b, hb, hid, hst⟩
  · by_cases c : pass b = true
    · left
      refine ⟨b, hb, ?_⟩
      simp [recheckOne, hst, c, hid, hp, hin]
    · right
      refine ⟨b, hb, ?_⟩
      simp at c
      simp [recheckOne, hst, c, hid, hp]
  · right
    refine ⟨b, hb, ?_⟩
    simp [recheckOne, hst, hid]

theorem recheck_keeps_dev_rule (pass : App → Bool) (w : World) (hw : devRule w) :
    devRule (recheck pass w) := by
  intro a' ha' hen hdev d hd
  simp only [recheck, List.mem_map] at ha'
  obtain ⟨a, ha, rfl⟩ := ha'
  have hs := recheckOne_shrinking pass
  have hen0 := hs.enabled_le a hen
  rw [hs.deps_eq a] at hd
  have hdevEq : ∀ b, (recheckOne pass b).dev = b.dev := by
    intro b; unfold recheckOne; split <;> rfl
  have h0 := hw a ha hen0 (by rw [← hdevEq a]; exact hdev) d hd
  cases hdt : devTarget (recheck pass w) d
  · rfl
  · exfalso
    have : devTarget w d = true := by
      simp only [devTarget, recheck, List.any_map, Function.comp, List.any_eq_true, Bool.and_eq_true,
        beq_iff_eq] at hdt ⊢
      obtain ⟨b, hb, ⟨hid, hbe⟩, hbd⟩ := hdt
      refine ⟨b, hb, ⟨?_, hs.enabled_le b hbe⟩, ?_⟩
      · rw [← hs.id_eq b]; exact hid
      · rw [← hdevEq b]; exact hbd
    rw [h0] at this
    exact Bool.false_ne_true this

theorem recheck_keeps_acyclic (pass : App → Bool) (w : World) (h : acyclic w) :
    acyclic (recheck pass w) :=
  acyclic_shrink w _ (recheckOne_shrinking pass) h

theorem recheck_preserves (pass : App → Bool) (w : World) (h : Inv w) : Inv (recheck pass w) :=
  ⟨recheck_holds_deps pass w h.1, recheck_keeps_dev_rule pass w h.2.1, recheck_keeps_acyclic pass w h.2.2⟩

end Formal.Dependencies
