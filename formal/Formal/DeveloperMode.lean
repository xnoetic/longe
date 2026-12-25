import Formal.Admission
import Formal.Dependencies

/-
Longe Host · M4 开发者模式：R-22、R-23、R-25、R-47 的开关、默认打开、同版本重装和启动复核。先于实现写成，照语义包写。

实现到模型的映射表（实现名在 `host/Longe.Core/DeveloperMode.cs`）：
  Who、Req          → DeveloperMode 请求的发起者与动作
  switch            → DeveloperMode.Switch（打开要确认；关闭与停用靠它安装的应用在同一次更新里）
  busy              → DeveloperMode.Busy（靠它安装、有结果待核对的应用）
  closeWorld        → DeveloperMode.Close
  versionGate       → DeveloperMode.VersionGate（升级、同版本重装或版本冲突）
  reliesOnMode      → DeveloperMode.ReliesOnMode（靠开发者模式安装：本机开发密钥签名或列了试验接口）
  Stored、boot      → DeveloperMode.Boot（DeveloperModeRecord.Read 把文件读成三种情形之一）
  passes            → 启动复核：在用的包按当时的开关和登记再过一次准入

方向前提：
  * 受信界面：只有应用管理里本机用户的请求被认作 `owner`。应用页、安装包、Agent 和执行者的请求
    在实现的鉴权里分开，这里写成别的 `Who`。
  * 开关按本机用户档案记下，重启后保持；关闭的中断按关闭意图日志在启动时续完。这两点在集成测试里核对，
    模型里一次关闭是一步。
  * 用户每次打开或关闭都写下记录，写不下去就不算换过；只是启动不写。这两点在集成测试里核对。
  * 启用、升级、恢复各自先过 Admission 的准入，再过 Dependencies 的跨应用复核。
-/
namespace Formal.DeveloperMode

open Formal.Admission Formal.Dependencies

inductive Who where
  | owner | agent | executor | appPage
  deriving DecidableEq, Repr

inductive Req where
  | turnOn | turnOff
  deriving DecidableEq, Repr

structure Machine where
  mode : Bool
  world : World

inductive Out where
  | done
  | refused
  | pending (ids : List String)
  deriving DecidableEq, Repr

/-- R-23：靠开发者模式安装、有结果待核对的应用。 -/
def busy (w : World) : List String := (w.filter fun a => a.dev && a.pending).map (·.id)

/-- R-23：停用靠开发者模式安装的已启用应用，保留内容；其他应用不变，需修复的保持需修复。 -/
def closeOne (a : App) : App := if a.dev && a.st == .active then { a with st := .disabled } else a

def closeWorld (w : World) : World := w.map closeOne

/-- R-22、R-23：只有本机用户确认才打开或关闭；关闭时有待核对的就不关。 -/
def switch (m : Machine) (who : Who) (confirmed : Bool) : Req → Machine × Out
  | .turnOn => if who == .owner && confirmed then ({ m with mode := true }, .done) else (m, .refused)
  | .turnOff =>
    if who == .owner && confirmed then
      if (busy m.world).isEmpty then ({ mode := false, world := closeWorld m.world }, .done)
      else (m, .pending (busy m.world))
    else (m, .refused)

def run (m : Machine) : List (Who × Bool × Req) → Machine
  | [] => m
  | (who, c, r) :: rest => run (switch m who c r).1 rest

/-- 模式关闭时，没有一款靠它安装的应用处于启用。 -/
def clean (m : Machine) : Prop := m.mode = false → ∀ a ∈ m.world, a.dev = true → a.enabled = false

/-- R-22：靠开发者模式安装，即本机开发密钥签名或列了试验接口。受信发布者签名、只用正式接口的包不算，
在模式下重装过同一版本也不算（D-64 第五点）。 -/
def reliesOnMode (p : Facts) : Bool := p.signer == .localKey || !p.experimental.isEmpty

inductive VersionStep where
  | upgrade | replace | conflict
  deriving DecidableEq, Repr

/-- R-22 第三项：同一身份用同一版本号的另一份包重装，只在模式打开时可以；
内容相同（摘要相同）的包不算另一份。其他情况照旧：更高版本是升级，否则版本冲突。 -/
def versionGate (mode : Bool) (current candidate : Ver) (sameDigest : Bool) : VersionStep :=
  if current.lt candidate then .upgrade
  else if candidate = current && !sameDigest && mode then .replace
  else .conflict

/-! ## 开关 -/

-- R-22. 没有用户在受信界面确认，开发者模式不会从关闭变为打开。
theorem only_owner_confirmed_turns_on (m : Machine) (who : Who) (c : Bool) (r : Req)
    (off : m.mode = false) (on : (switch m who c r).1.mode = true) :
    who = .owner ∧ c = true ∧ r = .turnOn := by
  cases r with
  | turnOn =>
    by_cases h : (who == .owner && c) = true
    · simp only [Bool.and_eq_true, beq_iff_eq] at h
      exact ⟨h.1, h.2, rfl⟩
    · simp [switch, h, off] at on
  | turnOff =>
    unfold switch at on
    by_cases h : (who == .owner && c) = true
    · by_cases e : (busy m.world).isEmpty = true
      · simp [h, e] at on
      · simp [h, e, off] at on
    · simp [h, off] at on

-- D-56. 打开不安装、不启用、不升级任何应用。
theorem turning_on_changes_no_app (m : Machine) (who : Who) (c : Bool) :
    (switch m who c .turnOn).1.world = m.world := by
  simp only [switch]
  split <;> rfl

theorem closeOne_normal (a : App) (h : a.dev = false) : closeOne a = a := by
  simp [closeOne, h]

theorem closeOne_disables (a : App) (hp : a.dev = true → a.pending = false) (hd : (closeOne a).dev = true) :
    (closeOne a).enabled = false := by
  unfold closeOne at hd ⊢
  by_cases c : (a.dev && a.st == .active) = true
  · simp only [c, ↓reduceIte] at hd ⊢
    simp [App.enabled, hp hd]
  · simp only [c, Bool.false_eq_true, ↓reduceIte] at hd ⊢
    simp only [Bool.and_eq_true, beq_iff_eq, not_and] at c
    simp [App.enabled, c hd, hp hd]

theorem busy_nil (w : World) (h : busy w = []) (a : App) (ha : a ∈ w) (hd : a.dev = true) :
    a.pending = false := by
  cases hp : a.pending
  · rfl
  · have : a.id ∈ busy w := by
      simp only [busy, List.mem_map, List.mem_filter, Bool.and_eq_true]
      exact ⟨a, ⟨ha, hd, hp⟩, rfl⟩
    simp [h] at this

-- R-23. 开发者模式关闭时，没有一款靠它安装的应用处于启用。
theorem turned_off_has_no_dev_enabled (m m' : Machine) (who : Who) (c : Bool)
    (e : switch m who c .turnOff = (m', .done)) :
    m'.mode = false ∧ ∀ a ∈ m'.world, a.dev = true → a.enabled = false := by
  unfold switch at e
  by_cases h : (who == .owner && c) = true
  · by_cases b : (busy m.world).isEmpty = true
    · simp only [h, b, ↓reduceIte, Prod.mk.injEq] at e
      obtain ⟨rfl, _⟩ := e
      refine ⟨rfl, ?_⟩
      intro a' ha' hd
      simp only [closeWorld, List.mem_map] at ha'
      obtain ⟨a, ha, rfl⟩ := ha'
      have hb : busy m.world = [] := by simpa using b
      exact closeOne_disables a (busy_nil m.world hb a ha) hd
    · simp [h, b] at e
  · simp [h] at e

-- R-23. 靠它安装的应用有结果待核对时不关闭，答复 PENDING 并列出这些应用，什么都不变。
theorem pending_blocks_turning_off (m : Machine) (h : busy m.world ≠ []) :
    switch m .owner true .turnOff = (m, .pending (busy m.world)) := by
  have : (busy m.world).isEmpty = false := by
    cases e : busy m.world
    · exact absurd e h
    · rfl
  simp [switch, this]

-- R-23. 关闭只停用靠它安装的应用，其他应用不变。
theorem turning_off_keeps_normal_apps (a : App) (h : a.dev = false) :
    closeOne a = a := closeOne_normal a h

theorem closeOne_shrinking : Shrinking closeOne where
  id_eq a := by unfold closeOne; split <;> rfl
  deps_eq a := by unfold closeOne; split <;> rfl
  enabled_le a := by
    unfold closeOne
    split
    · simp [App.enabled]; intro h; simp [h]
    · exact id

theorem closeOne_dev (a : App) : (closeOne a).dev = a.dev := by
  unfold closeOne; split <;> rfl

-- R-23. 因 R-21 没有普通应用依赖靠开发者模式安装的应用，关闭不让其他应用失去依赖，也不造出环。
theorem turning_off_preserves (w : World) (h : Inv w) (hb : busy w = []) : Inv (closeWorld w) := by
  obtain ⟨hd, hv, hc⟩ := h
  have nodev : ∀ a ∈ closeWorld w, a.dev = true → a.enabled = false := by
    intro a' ha' hdv
    simp only [closeWorld, List.mem_map] at ha'
    obtain ⟨a, ha, rfl⟩ := ha'
    exact closeOne_disables a (busy_nil w hb a ha) hdv
  refine ⟨?_, ?_, acyclic_shrink w closeOne closeOne_shrinking hc⟩
  · intro a' ha' hen d hdep
    have hmem := ha'
    simp only [closeWorld, List.mem_map] at ha'
    obtain ⟨a, ha, rfl⟩ := ha'
    have hadev : a.dev = false := by
      cases hq : a.dev
      · rfl
      · have := nodev (closeOne a) hmem (by rw [closeOne_dev]; exact hq)
        rw [hen] at this
        simp at this
    rw [closeOne_normal a hadev] at hen hdep
    have hdt := hv a ha hen hadev d hdep
    have hh := hd a ha hen d hdep
    simp only [held, present, awaitingRepair, closeWorld, List.any_map, Function.comp,
      Bool.or_eq_true, List.any_eq_true, Bool.and_eq_true, beq_iff_eq, Bool.not_eq_true'] at hh ⊢
    rcases hh with ⟨b, hb', ⟨⟨hid, hst⟩, hp⟩, hin⟩ | ⟨b, hb', hid, hst⟩
    · have hbdev : b.dev = false := by
        cases hq : b.dev
        · rfl
        · exfalso
          have : devTarget w d = true := by
            simp only [devTarget, List.any_eq_true, Bool.and_eq_true, beq_iff_eq]
            exact ⟨b, hb', ⟨hid, by simp [App.enabled, hst]⟩, hq⟩
          rw [hdt] at this
          exact Bool.false_ne_true this
      left
      exact ⟨b, hb', by simp [closeOne_normal b hbdev, hid, hst, hp, hin]⟩
    · right
      exact ⟨b, hb', by simp [closeOne, hid, hst]⟩
  · intro a' _ _ _ d _
    cases hdt : devTarget (closeWorld w) d
    · rfl
    · exfalso
      simp only [devTarget, List.any_eq_true, Bool.and_eq_true, beq_iff_eq] at hdt
      obtain ⟨b, hb', ⟨_, hen⟩, hbd⟩ := hdt
      rw [nodev b hb' hbd] at hen
      exact Bool.false_ne_true hen

/-- 一次开关之后处于启用的应用，开关之前就以同一份记录处于启用。 -/
theorem switch_never_enables (m : Machine) (who : Who) (c : Bool) (r : Req) (a : App)
    (ha : a ∈ (switch m who c r).1.world) (hen : a.enabled = true) : a ∈ m.world := by
  cases r with
  | turnOn => rw [turning_on_changes_no_app] at ha; exact ha
  | turnOff =>
    unfold switch at ha
    by_cases h : (who == .owner && c) = true
    · by_cases b : (busy m.world).isEmpty = true
      · simp only [h, b, ↓reduceIte, closeWorld, List.mem_map] at ha
        obtain ⟨a0, ha0, rfl⟩ := ha
        have hb : busy m.world = [] := by simpa using b
        by_cases hc : (a0.dev && a0.st == .active) = true
        · exfalso
          simp only [Bool.and_eq_true, beq_iff_eq] at hc
          have hp := busy_nil m.world hb a0 ha0 hc.1
          simp [closeOne, hc, App.enabled, hp] at hen
        · simp only [closeOne, hc, Bool.false_eq_true, ↓reduceIte]
          exact ha0
      · simp only [h, b, Bool.false_eq_true, ↓reduceIte] at ha; exact ha
    · simp only [h, Bool.false_eq_true, ↓reduceIte] at ha; exact ha

-- R-23. 任意次开关都不会让一款应用自行启用：之后处于启用的应用，之前就以同一份记录处于启用。
-- 再次打开不恢复启用，由用户逐个启用。
theorem switches_never_enable (m : Machine) (es : List (Who × Bool × Req)) :
    ∀ a ∈ (run m es).world, a.enabled = true → a ∈ m.world := by
  induction es generalizing m with
  | nil => intro a ha _; exact ha
  | cons e rest ih =>
    obtain ⟨who, c, r⟩ := e
    intro a ha hen
    exact switch_never_enables m who c r a (ih (switch m who c r).1 a ha hen) hen

-- R-22、R-23. 每一次开关都保持「模式关闭时没有靠它安装的应用处于启用」。
theorem switch_keeps_clean (m : Machine) (who : Who) (c : Bool) (r : Req) (h : clean m) :
    clean (switch m who c r).1 := by
  intro off a ha hd
  cases r with
  | turnOn =>
    unfold switch at off ha
    by_cases g : (who == .owner && c) = true
    · simp [g] at off
    · simp only [g, Bool.false_eq_true, ↓reduceIte] at off ha
      exact h off a ha hd
  | turnOff =>
    cases e : switch m who c .turnOff with
    | mk m' out =>
      rw [e] at off ha
      cases out with
      | done => exact (turned_off_has_no_dev_enabled m m' who c e).2 a ha hd
      | refused =>
        unfold switch at e
        by_cases g : (who == .owner && c) = true
        · by_cases b : (busy m.world).isEmpty = true <;> simp [g, b] at e
        · simp only [g, Bool.false_eq_true, ↓reduceIte, Prod.mk.injEq] at e
          obtain ⟨rfl, _⟩ := e
          exact h off a ha hd
      | pending ids =>
        unfold switch at e
        by_cases g : (who == .owner && c) = true
        · by_cases b : (busy m.world).isEmpty = true
          · simp [g, b] at e
          · simp only [g, b, Bool.false_eq_true, ↓reduceIte, Prod.mk.injEq] at e
            obtain ⟨rfl, _⟩ := e
            exact h off a ha hd
        · simp [g] at e

-- R-22、R-23. 模式关闭时准入、启用的包都不靠开发者模式，启用之后仍然没有靠它安装的应用处于启用。
theorem closed_activation_stays_clean (h : HostFacts) (m : Machine) (p : Facts) (c : Contract)
    (x : String) (v : Ver) (ds : List Dep) (hm : h.mode = false) (off : m.mode = false)
    (e : inspect h p = .accept c) (hc : clean m) :
    clean ⟨m.mode, apply m.world (.activate x ⟨v, ds, reliesOnMode p⟩)⟩ := by
  obtain ⟨hs, hx⟩ := closed_mode_accepts_only_formal h p c hm e
  have hr : reliesOnMode p = false := by
    simp [reliesOnMode, hx]
    cases q : p.signer <;> simp_all
  intro _ a' ha' hd
  simp only [apply, setApp, List.mem_map] at ha'
  obtain ⟨a, ha, rfl⟩ := ha'
  by_cases hid : a.id = x
  · simp [hid, turnOn, hr] at hd
  · simp only [hid, beq_iff_eq, ↓reduceIte] at hd ⊢
    exact hc off a ha hd

/-! ## R-47 默认打开 -/

/-- 启动时从盘上读到的记录：没有、写着开或关、读不出来或内容不对。 -/
inductive Stored where
  | missing
  | written (on : Bool)
  | unreadable
  deriving DecidableEq, Repr

/-- R-47. 没有记录按打开算，有记录照记录，读不出来按关闭算。 -/
def boot : Stored → Bool
  | .missing => true
  | .written on => on
  | .unreadable => false

/-- 一次运行：启动时读记录，随后用户的开关逐次写下。没有换过就不写。 -/
structure Life where
  disk : Stored
  mode : Bool

inductive Moment where
  | reboot
  | asks (who : Who) (confirmed : Bool) (r : Req)
  deriving DecidableEq, Repr

def live (w : World) (l : Life) : Moment → Life
  | .reboot => { l with mode := boot l.disk }
  | .asks who c r =>
    match switch ⟨l.mode, w⟩ who c r with
    | (m, .done) => ⟨.written m.mode, m.mode⟩
    | _ => l

-- R-47. 用户关掉以后，只要没有用户再确认打开，任意次重启、任意多的请求之后都还是关着。
theorem closed_stays_closed (w : World) (ms : List Moment)
    (h : ∀ m ∈ ms, m ≠ .asks .owner true .turnOn) :
    ms.foldl (live w) ⟨.written false, false⟩ = ⟨.written false, false⟩ := by
  induction ms with
  | nil => rfl
  | cons m rest ih =>
    have one : live w ⟨.written false, false⟩ m = ⟨.written false, false⟩ := by
      cases m with
      | reboot => rfl
      | asks who c r =>
        have hm := h _ List.mem_cons_self
        cases r with
        | turnOn =>
          have g : (who == .owner && c) = false := by
            cases who <;> cases c <;> simp_all
          simp [live, switch, g]
        | turnOff =>
          by_cases g : (who == .owner && c) = true
          · by_cases b : (busy w).isEmpty = true <;> simp [live, switch, g, b]
          · simp [live, switch, g]
    rw [List.foldl_cons, one]
    exact ih fun x hx => h x (List.mem_cons_of_mem _ hx)

-- R-47. 记录读不出来不会放宽任何一项：启动后是关着的，要用户确认才打开。
theorem unreadable_never_relaxes (w : World) (who : Who) (c : Bool) (r : Req)
    (h : (live w ⟨.unreadable, boot .unreadable⟩ (.asks who c r)).mode = true) :
    who = .owner ∧ c = true ∧ r = .turnOn := by
  refine only_owner_confirmed_turns_on ⟨false, w⟩ who c r rfl ?_
  simp only [live, boot] at h
  split at h
  · rename_i m e; rw [e]; exact h
  · simp at h

-- R-47. 只有从没选过的档案才是默认打开。写下过选择的，启动时照写下的来。
theorem default_only_without_a_choice (s : Stored) (h : boot s = true) :
    s = .missing ∨ s = .written true := by
  cases s with
  | missing => exact .inl rfl
  | written on => right; simpa [boot] using h
  | unreadable => simp [boot] at h

/-! ## 同版本重装 -/

-- R-22. 模式关闭时同一版本号的另一份包不能重装，按版本冲突拒绝。
theorem replace_needs_mode (current candidate : Ver) (same : Bool) :
    versionGate false current candidate same ≠ .replace := by
  unfold versionGate
  split
  · simp
  · simp

-- R-22. 开发者模式只把同版本的另一份包从版本冲突改为重装，升级的判定不变。
theorem mode_only_adds_replace (current candidate : Ver) (same : Bool) :
    (versionGate true current candidate same = .upgrade ↔ versionGate false current candidate same = .upgrade) ∧
    (versionGate true current candidate same = .conflict → versionGate false current candidate same = .conflict) := by
  unfold versionGate
  by_cases l : current.lt candidate = true
  · simp [l]
  · simp only [l, Bool.false_eq_true, ↓reduceIte, Bool.and_true, Bool.and_false]
    by_cases q : (decide (candidate = current) && !same) = true <;> simp [q]

/-! ## 启动复核：R-13、R-25 -/

/-- 启动复核的判定：在用的包按当时的开关和登记再过一次准入。 -/
def passes (h : HostFacts) (factsOf : App → Facts) (a : App) : Bool :=
  match inspect h (factsOf a) with
  | .accept _ => true
  | .reject _ => false

-- R-13. 启动复核之后，没有一款存旧写法清单的应用处于启用（待核对的照 R-5 另行核对）。
theorem recheck_drops_outdated (h : HostFacts) (factsOf : App → Facts) (w : World) (a : App)
    (ha : a ∈ recheck (passes h factsOf) w) (hst : a.st = .active) (idle : a.pending = false) :
    (factsOf a).outdated = false := by
  have hp := recheck_leaves_only_passing (passes h factsOf) w a ha hst idle
  unfold passes at hp
  cases e : inspect h (factsOf a) with
  | reject r => simp [e] at hp
  | accept c =>
    exact ((formalCheck_accept _ _ _ c).mp ((accepted_iff h _ c).mp e).2.2.1).2.1

-- R-25. 试验接口转正或取消后，启动复核之后没有一款列着未登记试验接口的应用处于启用。
theorem recheck_drops_unregistered (h : HostFacts) (factsOf : App → Facts) (w : World) (a : App)
    (ha : a ∈ recheck (passes h factsOf) w) (hst : a.st = .active) (idle : a.pending = false) (n : String)
    (hn : n ∈ (factsOf a).experimental) : n ∈ h.registered := by
  have hp := recheck_leaves_only_passing (passes h factsOf) w a ha hst idle
  unfold passes at hp
  cases e : inspect h (factsOf a) with
  | reject r => simp [e] at hp
  | accept c =>
    have hx := ((accepted_iff h _ c).mp e).2.2.2
    simp only [experimentalOk, Bool.or_eq_true, List.isEmpty_iff, Bool.and_eq_true,
      List.all_eq_true, List.contains_iff_mem] at hx
    rcases hx with hx | ⟨_, hx⟩
    · simp [hx] at hn
    · simpa using hx n hn

end Formal.DeveloperMode
