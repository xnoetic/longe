/-
Longe Host · M4 接线：R-29～R-36 对接线的判定。先于实现写成，照语义包写。

实现到模型的映射表（实现在 `host/Longe.Core/Wiring.cs`、`WiringCenter.cs`）：
  App                 → WiringNode（一款应用自己的安装记录里与接线有关的部分，R-31、R-33）
  Consent             → WiringConsent（一条同意，由单一写入者落盘，R-30）
  live                → Wiring.Live（同意没有作废，R-33）
  widened             → Wiring.Widened（有一项变宽，等重新确认，R-32）
  status              → Wiring.Status（每次调用时现算的「当前能不能用」，R-31）
  taken               → Wiring.Taken（安装预检列出的接替清单，R-34）
  installs            → Wiring.Installs（这一次算不算安装，R-34、D-93）
  answering           → Wiring.Answering（一次调用由谁承接，含用回自己带着的那一块，R-34）
  judge、apply、step   → ApplicationCenter 跨应用互斥内的 WiringCenter 单一写入步骤
  Act.boot            → Wiring.Boot / ApplicationCenter.GiveDefaults（启动时按随附目录的默认计划补接线，R-35）
  begin、delivers      → Wiring.Begin、Wiring.Delivers（一次调用的受理和结果交付，R-36）
  dispatch            → Wiring.Dispatch（跨应用接线派发与宿主填入调用方身份，R-36、#333）

方向前提：
  * 应用由身份区分，这里写成字符串 `id`；`key` 是当前发布者公钥。D-15 的轮换证明实现之前，
    换了公钥就是另一款应用，`key` 不同的分支只说明轮换之后接线怎样处理（R-32）。
  * `rev` 是这款应用自己的安装记录的修订，只增不减。`since` 是这一项声明从哪个修订起连续存在，
    和安装记录在同一次更新里写。各应用的记录是分开的文件，没有跨应用的原子提交，所以作废
    由 `since` 推出，不写进对方或同意的记录（R-33）。
  * 范围、能力写成自然数的列表，只用到「包含」。范围是使用方要用的操作名的集合（D-92 第六点）。
  * 接替只在安装时发生、换掉全部只接一个提供方的使用方、变回原范围即可用，这三处照
    D-92 第二、三、五点写。`unmarked_keeps_direction` 不依赖它们。
  * 第一次安装没有成功的应用写成 `damage`：停在需修复，仍是第 0 代。
  * 页面关掉时，它承接的在途调用由运行作用域结束，跨应用调用期间不持锁、结果只交付一次、
    存储原子性，都在集成测试里核对。
  * 清单准入（R-11、R-29）和依赖复核（R-16 至 R-21）先于本模型判定。
-/
namespace Formal.Wiring

inductive St where
  | absent | active | disabled | repair
  deriving DecidableEq, Repr

/-- 一项开放的接口：结构摘要，和从本应用哪个修订起连续开放着这一结构。 -/
structure Offer where
  digest : Nat
  since : Nat
  deriving DecidableEq, Repr

/-- 一项要用的接口：能否同时接多个提供方、要用的范围，和从哪个修订起连续声明着。 -/
structure Use where
  many : Bool
  scope : List Nat
  since : Nat
  deriving DecidableEq, Repr

structure App where
  st : St
  pending : Bool
  /-- 当前这一代有页面在承接（D-69 第一点：界面关了就不工作）。 -/
  serving : Bool
  gen : Nat
  rev : Nat
  key : Nat
  caps : List Nat
  offers : String → Option Offer
  uses : String → Option Use

/-- R-30. 一条同意。`userAt`、`providerAt` 是确认时两边安装记录的修订，不是代次。 -/
structure Consent where
  user : String
  provider : String
  iface : String
  digest : Nat
  scope : List Nat
  userKey : Nat
  providerKey : Nat
  userCaps : List Nat
  providerCaps : List Nat
  userAt : Nat
  providerAt : Nat
  serial : Nat
  deriving DecidableEq, Repr

/-- 谁用谁的哪个接口。 -/
structure Link where
  user : String
  provider : String
  iface : String
  deriving DecidableEq, Repr

/-- 接替清单的一行：哪款使用方的哪个接口。 -/
structure Mark where
  user : String
  iface : String
  deriving DecidableEq, Repr

/-- `settled` 是已经定过的接线：给过默认接线，或用户自己确认、接替、撤回过（R-35）。 -/
structure World where
  ids : List String
  ifaces : List String
  apps : String → App
  consents : List Consent
  settled : List Link
  next : Nat

/-- 一份安装包里与接线有关的声明（R-29）。 -/
structure Pkg where
  key : Nat
  caps : List Nat
  offers : String → Option Nat
  uses : String → Option (Bool × List Nat)
  supersedes : String → Bool

/-! ## 当前能不能用（R-31 至 R-33） -/

def within (xs ys : List Nat) : Bool := xs.all fun x => ys.contains x

/-- 使用方从确认那时起一直声明着这个接口。 -/
def wanted (a : App) (c : Consent) : Bool :=
  match a.uses c.iface with
  | some u => decide (u.since ≤ c.userAt)
  | none => false

/-- 提供方从确认那时起一直开放着这个接口，结构没变。 -/
def offered (a : App) (c : Consent) : Bool :=
  match a.offers c.iface with
  | some o => o.digest == c.digest && decide (o.since ≤ c.providerAt)
  | none => false

/-- R-33. 同意没有作废。 -/
def live (w : World) (c : Consent) : Bool :=
  wanted (w.apps c.user) c && offered (w.apps c.provider) c

def scopeHeld (a : App) (c : Consent) : Bool :=
  match a.uses c.iface with
  | some u => within u.scope c.scope
  | none => true

/-- R-32. 有一项变宽：任一边换了公钥、多要了能力，或使用方要用的范围变大。 -/
def widened (w : World) (c : Consent) : Bool :=
  (w.apps c.user).key != c.userKey || (w.apps c.provider).key != c.providerKey ||
    !within (w.apps c.user).caps c.userCaps || !within (w.apps c.provider).caps c.providerCaps ||
    !scopeHeld (w.apps c.user) c

/-- 当前这一代在运行。有结果待核对的不算。 -/
def up (a : App) : Bool := a.st == .active && !a.pending && a.serving

inductive Status where
  | usable | stopped | reconfirm | void
  deriving DecidableEq, Repr

/-- R-31. 每次调用时现算，不落盘。 -/
def status (w : World) (c : Consent) : Status :=
  if !live w c then .void
  else if widened w c then .reconfirm
  else if up (w.apps c.user) && up (w.apps c.provider) then .usable
  else .stopped

/-! ## 动作 -/

def isMany (w : World) (u i : String) : Bool :=
  match (w.apps u).uses i with
  | some s => s.many
  | none => false

/-- 安装、升级、启用、恢复、重装同一版本后的记录。没变的声明沿用原来的 `since`，其余从这次修订算起。
从可以接多个改成只接一个时重新算起：分不清该留哪一个（R-33）。 -/
def turnOn (p : Pkg) (a : App) : App :=
  { st := .active, pending := false, serving := false, gen := a.gen + 1, rev := a.rev + 1,
    key := p.key, caps := p.caps,
    offers := fun i => (p.offers i).map fun d =>
      match a.offers i with
      | some o => if o.digest = d then ⟨d, o.since⟩ else ⟨d, a.rev + 1⟩
      | none => ⟨d, a.rev + 1⟩
    uses := fun i => (p.uses i).map fun (m, s) =>
      match a.uses i with
      | some o => if o.many = true ∧ m = false then ⟨m, s, a.rev + 1⟩ else ⟨m, s, o.since⟩
      | none => ⟨m, s, a.rev + 1⟩ }

/-- 停用留着声明；卸载后不再有当前安装包，声明清空（T-14）。 -/
def turnOff (removed : Bool) (a : App) : App :=
  { a with
    st := if removed then .absent else .disabled
    pending := false, serving := false, rev := a.rev + 1
    offers := if removed then fun _ => none else a.offers
    uses := if removed then fun _ => none else a.uses }

def broken (a : App) : App := { a with st := .repair, serving := false, rev := a.rev + 1 }

def paged (on : Bool) (a : App) : App := { a with serving := on }

def setApp (w : World) (x : String) (f : App → App) : World :=
  { w with apps := fun y => if y = x then f (w.apps y) else w.apps y }

/-- 照两边当前的声明写出一条同意。自己用自己开放的接口不经接线。 -/
def mint (w : World) (l : Link) : Option Consent :=
  if l.user = l.provider then none else
  match (w.apps l.user).uses l.iface, (w.apps l.provider).offers l.iface with
  | some s, some o =>
    some { user := l.user, provider := l.provider, iface := l.iface, digest := o.digest, scope := s.scope,
           userKey := (w.apps l.user).key, providerKey := (w.apps l.provider).key,
           userCaps := (w.apps l.user).caps, providerCaps := (w.apps l.provider).caps,
           userAt := (w.apps l.user).rev, providerAt := (w.apps l.provider).rev, serial := w.next }
  | _, _ => none

/-- 新同意要换掉的旧同意：只接一个的，换掉这款使用方这个接口上的全部；能接多个的，只换掉同一提供方的。 -/
def replaced (many : Bool) (l : Link) (c : Consent) : Bool :=
  c.user == l.user && c.iface == l.iface && (!many || c.provider == l.provider)

def grant (w : World) (l : Link) : World :=
  match mint w l with
  | some c =>
    { w with consents := w.consents.filter (fun e => !replaced (isMany w l.user l.iface) l e) ++ [c],
             settled := w.settled ++ [l], next := w.next + 1 }
  | none => w

def revoked (w : World) (l : Link) : World :=
  { w with consents := w.consents.filter fun e => !replaced true l e, settled := w.settled ++ [l] }

/-- R-34. 现任：有效的接线指向的提供方；没有接线、使用方自己带着这一块时，就是它自己。 -/
def current (w : World) (u i : String) : Option (String × Nat) :=
  match w.consents.find? fun c => c.user == u && c.iface == i && live w c with
  | some c => some (c.provider, c.digest)
  | none => ((w.apps u).offers i).map fun o => (u, o.digest)

/-- 停用或需修复。页面没有打开、有结果待核对不算；卸载的同意已经作废，`current` 里就没有它。 -/
def laidOff (a : App) : Bool := a.st == .disabled || a.st == .repair

/-- R-34、D-71 第二点. 一次调用由谁承接：现任。现任停用或需修复，而使用方只接一个、自己又带着这一块时，由它自己。 -/
def answering (w : World) (u i : String) : Option String :=
  (current w u i).map fun (q, _) =>
    if laidOff (w.apps q) && ((w.apps u).offers i).isSome && !isMany w u i then u else q

/-- 装上 `x` 会不会接替 `u` 的接口 `i`：包里写了接替、`u` 只接一个、现任是别人、结构与现任相同。 -/
def takes (w : World) (x : String) (p : Pkg) (u i : String) : Bool :=
  u != x && p.supersedes i &&
    (match (w.apps u).uses i with | some s => !s.many | none => false) &&
    (match current w u i with | some (q, d) => q != x && p.offers i == some d | none => false)

/-- 怎样换上这一代。`replace` 是重装同一版本，`reinstall` 是卸载后重装。 -/
inductive How where
  | install | reinstall | upgrade | replace | enable | restore
  deriving DecidableEq, Repr

/-- R-34、D-93. 算不算安装。还是第 0 代的应用从来没有装成过，再装一次走的是恢复，也算。 -/
def installs (a : App) : How → Bool
  | .install | .reinstall => true
  | .restore => a.gen == 0
  | .upgrade | .replace | .enable => false

/-- R-34. 安装预检列出的接替清单。只有安装能接替。 -/
def taken (w : World) (x : String) (p : Pkg) (how : How) : List Mark :=
  if installs (w.apps x) how then
    w.ids.flatMap fun u => (w.ifaces.filter fun i => takes w x p u i).map fun i => ⟨u, i⟩
  else []

/-- R-35. 这一条默认接线还没有定过。只接一个的，同一接口上定过任何一条都算定过。 -/
def fresh (w : World) (l : Link) : Bool :=
  !w.settled.any fun t => t.user == l.user && t.iface == l.iface &&
    (!isMany w l.user l.iface || t.provider == l.provider)

inductive Act where
  /-- `seen` 是用户确认时预检里列着的接替清单。 -/
  | activate (x : String) (p : Pkg) (how : How) (seen : List Mark)
  | deactivate (x : String) (removed : Bool)
  | damage (x : String)
  | page (x : String) (on : Bool)
  | confirm (l : Link)
  | revoke (l : Link)
  | boot (plan : List Link)

inductive Out where
  | ok | takeoverChanged | notDeclared
  deriving DecidableEq, Repr

def judge (w : World) : Act → Out
  | .activate x p how seen => if seen = taken w x p how then .ok else .takeoverChanged
  | .confirm l => if (mint w l).isSome then .ok else .notDeclared
  | _ => .ok

def apply (w : World) : Act → World
  | .activate x p _ seen => seen.foldl (fun w m => grant w ⟨m.user, x, m.iface⟩) (setApp w x (turnOn p))
  | .deactivate x r => setApp w x (turnOff r)
  | .damage x => setApp w x broken
  | .page x on => setApp w x (paged on)
  | .confirm l => grant w l
  | .revoke l => revoked w l
  | .boot plan => plan.foldl (fun w l => if fresh w l then grant w l else w) w

/-- 单一写入者：判定通过才写入，否则不变。 -/
def step (w : World) (a : Act) : World := if judge w a = .ok then apply w a else w

def run (w : World) (as : List Act) : World := as.foldl step w

/-! ## 一次调用（R-36） -/

structure Call where
  consent : Consent
  userGen : Nat
  providerGen : Nat
  deriving DecidableEq, Repr

def begin (w : World) (c : Consent) : Option Call :=
  if c ∈ w.consents ∧ status w c = .usable then
    some ⟨c, (w.apps c.user).gen, (w.apps c.provider).gen⟩
  else none

/-- 结果回来时再核一次：同意还是那一条、现在能用、两边还是受理时的那一代。 -/
def delivers (w : World) (k : Call) : Bool :=
  w.consents.contains k.consent && status w k.consent == .usable &&
    (w.apps k.consent.user).gen == k.userGen && (w.apps k.consent.provider).gen == k.providerGen

/-! ## 引理 -/

/-- 这款使用方在这个接口上的全部同意：它指向谁。 -/
def pointsTo (w : World) (u i : String) : List Consent :=
  w.consents.filter fun c => c.user == u && c.iface == i

theorem setApp_same (w : World) (x : String) (f : App → App) : (setApp w x f).apps x = f (w.apps x) := by
  simp [setApp]

theorem setApp_other (w : World) (x y : String) (f : App → App) (h : y ≠ x) :
    (setApp w x f).apps y = w.apps y := by simp [setApp, h]

theorem grant_apps (w : World) (l : Link) : (grant w l).apps = w.apps := by
  unfold grant; split <;> rfl

theorem grants_apps (x : String) (ms : List Mark) :
    ∀ w, (ms.foldl (fun w m => grant w ⟨m.user, x, m.iface⟩) w).apps = w.apps := by
  induction ms with
  | nil => intro w; rfl
  | cons m ms ih => intro w; rw [List.foldl_cons, ih, grant_apps]

theorem boots_apps (plan : List Link) :
    ∀ w, (plan.foldl (fun w l => if fresh w l then grant w l else w) w).apps = w.apps := by
  induction plan with
  | nil => intro w; rfl
  | cons l ls ih =>
    intro w
    rw [List.foldl_cons, ih]
    split
    · exact grant_apps w l
    · rfl

theorem mint_fields (w : World) (l : Link) (c : Consent) (h : mint w l = some c) :
    c.user = l.user ∧ c.provider = l.provider ∧ c.iface = l.iface ∧ c.serial = w.next ∧
      c.userAt = (w.apps l.user).rev ∧ c.providerAt = (w.apps l.provider).rev ∧ l.user ≠ l.provider := by
  unfold mint at h
  split at h
  · simp at h
  · rename_i hne
    split at h
    · simp only [Option.some.injEq] at h
      subst h
      exact ⟨rfl, rfl, rfl, rfl, rfl, rfl, hne⟩
    · simp at h

/-- 给一条接线，不动别的使用方、别的接口的同意。 -/
theorem grant_other (w : World) (l : Link) (u i : String) (h : ¬(l.user = u ∧ l.iface = i)) :
    pointsTo (grant w l) u i = pointsTo w u i := by
  unfold grant
  cases hm : mint w l with
  | none => rfl
  | some c =>
    obtain ⟨hu, _, hi, _⟩ := mint_fields w l c hm
    have hc : (c.user == u && c.iface == i) = false := by
      rw [hu, hi]
      simp only [Bool.and_eq_false_iff, beq_eq_false_iff_ne, ne_eq]
      by_cases e : l.user = u
      · exact Or.inr fun e' => h ⟨e, e'⟩
      · exact Or.inl e
    simp only [pointsTo, List.filter_append, List.filter_cons, hc, Bool.false_eq_true, ↓reduceIte,
      List.filter_nil, List.append_nil, List.filter_filter]
    apply List.filter_congr
    intro e _
    by_cases he : (e.user == u && e.iface == i) = true
    · simp only [Bool.and_eq_true, beq_iff_eq] at he
      have : replaced (isMany w l.user l.iface) l e = false := by
        simp only [replaced, Bool.and_eq_false_iff, beq_eq_false_iff_ne, ne_eq]
        left
        by_cases e1 : e.user = l.user
        · exact Or.inr fun e2 => h ⟨e1.symm.trans he.1, e2.symm.trans he.2⟩
        · exact Or.inl e1
      simp [he.1, he.2, this]
    · simp only [Bool.not_eq_true] at he
      simp [he]

/-! ## 没有经用户确认，接线不改变指向谁（D-73 第六点、D-68 第二点） -/

-- R-34. 预检里没有标出的使用方和接口，装上任何包之后指向谁都不变。
-- 不论清单怎样算出来、包里声明了什么、这次是安装还是升级，都成立。
theorem unmarked_keeps_direction (w : World) (x : String) (p : Pkg) (how : How) (seen : List Mark)
    (u i : String) (h : (⟨u, i⟩ : Mark) ∉ seen) :
    pointsTo (step w (.activate x p how seen)) u i = pointsTo w u i := by
  unfold step
  split
  · simp only [apply]
    have key : ∀ (ms : List Mark) (w' : World), (⟨u, i⟩ : Mark) ∉ ms →
        pointsTo (ms.foldl (fun w m => grant w ⟨m.user, x, m.iface⟩) w') u i = pointsTo w' u i := by
      intro ms
      induction ms with
      | nil => intro w' _; rfl
      | cons m ms ih =>
        intro w' hm
        simp only [List.mem_cons, not_or] at hm
        rw [List.foldl_cons, ih _ hm.2]
        apply grant_other
        rintro ⟨e1, e2⟩
        exact hm.1 (by cases m; simp_all)
    rw [key seen _ h]
    rfl
  · rfl

-- R-34. 没写接替的包，预检的接替清单是空的。
theorem undeclared_takes_nothing (w : World) (x : String) (p : Pkg) (how : How)
    (h : ∀ i, p.supersedes i = false) : taken w x p how = [] := by
  unfold taken
  split
  · simp [takes, h]
  · rfl

-- R-34. 升级、启用和重装同一版本都不接替。
theorem upgrade_takes_nothing (w : World) (x : String) (p : Pkg) :
    taken w x p .upgrade = [] ∧ taken w x p .replace = [] ∧ taken w x p .enable = [] := ⟨rfl, rfl, rfl⟩

-- R-34、D-93. 从来没有装成过的，再装一次列出的清单和第一次安装时算出来的一样。
theorem failed_first_install_is_an_install (w : World) (x : String) (p : Pkg) (h : (w.apps x).gen = 0) :
    taken w x p .restore = taken w x p .install := by
  simp [taken, installs, h]

-- R-34、D-93. 装成过的，恢复不接替。
theorem restore_takes_nothing (w : World) (x : String) (p : Pkg) (h : 0 < (w.apps x).gen) :
    taken w x p .restore = [] := by
  have e : installs (w.apps x) .restore = false := by simpa [installs] using Nat.ne_of_gt h
  simp [taken, e]

-- R-34. 清单列着的每一行：使用方不是自己、只接一个提供方、包里写了接替，也开放着这个接口。
theorem taken_is_declared (w : World) (x : String) (p : Pkg) (how : How) (m : Mark)
    (h : m ∈ taken w x p how) :
    m.user ≠ x ∧ p.supersedes m.iface = true ∧ isMany w m.user m.iface = false ∧
      (p.offers m.iface).isSome = true := by
  unfold taken at h
  split at h
  · simp only [List.mem_flatMap, List.mem_map, List.mem_filter] at h
    obtain ⟨u, _, i, ⟨_, ht⟩, rfl⟩ := h
    simp only [takes, Bool.and_eq_true, bne_iff_ne, ne_eq] at ht
    obtain ⟨⟨⟨hx, hs⟩, hm⟩, hc⟩ := ht
    refine ⟨hx, hs, ?_, ?_⟩
    · unfold isMany
      cases hu : (w.apps u).uses i with
      | none => rfl
      | some s => simpa [hu] using hm
    · cases hq : current w u i with
      | none => simp [hq] at hc
      | some q =>
        simp only [hq, Bool.and_eq_true, beq_iff_eq] at hc
        simp [hc.2]
  · simp at h

-- R-34. 用户看过的接替清单和提交时算出来的不一样，就不安装，什么都不变。
theorem stale_preview_changes_nothing (w : World) (x : String) (p : Pkg) (how : How) (seen : List Mark)
    (h : seen ≠ taken w x p how) : step w (.activate x p how seen) = w := by
  simp [step, judge, h]

theorem grant_points (w : World) (l : Link) (c : Consent) (h : mint w l = some c)
    (hm : isMany w l.user l.iface = false) : pointsTo (grant w l) l.user l.iface = [c] := by
  obtain ⟨hu, _, hi, _⟩ := mint_fields w l c h
  have old : (w.consents.filter fun e => !replaced (isMany w l.user l.iface) l e).filter
      (fun e => e.user == l.user && e.iface == l.iface) = [] := by
    simp only [List.filter_filter, List.filter_eq_nil_iff, replaced, hm, Bool.not_false, Bool.true_or,
      Bool.and_true, Bool.and_eq_true, Bool.not_eq_true', not_and]
    intro e _ h1 h2
    simp [h1] at h2
  simp only [grant, h, pointsTo, List.filter_append, old, List.nil_append]
  simp [hu, hi]

-- R-34. 用户确认了标着接替的安装，清单上每一行随即只指向新装的这一款。
theorem takeover_moves (w : World) (x : String) (p : Pkg) (how : How) (m : Mark)
    (h : m ∈ taken w x p how) :
    ∃ c, pointsTo (step w (.activate x p how (taken w x p how))) m.user m.iface = [c] ∧
      c.provider = x := by
  obtain ⟨hne, _, hmany, hoff⟩ := taken_is_declared w x p how m h
  have huse : ((w.apps m.user).uses m.iface).isSome = true := by
    unfold taken at h
    split at h
    · simp only [List.mem_flatMap, List.mem_map, List.mem_filter] at h
      obtain ⟨u, _, i, ⟨_, ht⟩, rfl⟩ := h
      simp only [takes, Bool.and_eq_true] at ht
      cases hu : (w.apps u).uses i with
      | none => simp [hu] at ht
      | some s => rfl
    · simp at h
  have mints : ∀ v : World, v.apps = (setApp w x (turnOn p)).apps →
      ∃ c, mint v ⟨m.user, x, m.iface⟩ = some c := by
    intro v hv
    obtain ⟨s, hs⟩ := Option.isSome_iff_exists.mp huse
    obtain ⟨d, hd⟩ := Option.isSome_iff_exists.mp hoff
    have h1 : (v.apps m.user).uses m.iface = some s := by rw [hv, setApp_other w x _ _ hne]; exact hs
    have h2 : ∃ o, (v.apps x).offers m.iface = some o := by
      rw [hv, setApp_same]; simp [turnOn, hd]
    obtain ⟨o, h2⟩ := h2
    simp [mint, hne, h1, h2]
  have go : ∀ (ms : List Mark) (v : World), v.apps = (setApp w x (turnOn p)).apps →
      (m ∈ ms ∨ ∃ c, pointsTo v m.user m.iface = [c] ∧ c.provider = x) →
      ∃ c, pointsTo (ms.foldl (fun w m => grant w ⟨m.user, x, m.iface⟩) v) m.user m.iface = [c] ∧
        c.provider = x := by
    intro ms
    induction ms with
    | nil => intro v _ h; exact h.resolve_left (by simp)
    | cons n ms ih =>
      intro v hv h
      rw [List.foldl_cons]
      apply ih _ (by rw [grant_apps]; exact hv)
      by_cases e : n = m
      · subst e
        right
        obtain ⟨c, hc⟩ := mints v hv
        refine ⟨c, grant_points v _ c hc ?_, (mint_fields v _ c hc).2.1⟩
        simpa [isMany, hv, setApp_other w x _ _ hne] using hmany
      · rcases h with h | ⟨c, h⟩
        · left
          rcases List.mem_cons.mp h with h | h
          · exact absurd h.symm e
          · exact h
        · right
          refine ⟨c, ?_, h.2⟩
          rw [grant_other]
          · exact h.1
          · rintro ⟨e1, e2⟩
            exact e (by cases n; cases m; simp_all)
  have := go (taken w x p how) (setApp w x (turnOn p)) rfl (Or.inl h)
  simpa [step, judge, apply] using this

/-- 这一步由用户决定了 `u` 的接口 `i`：确认、撤回，或确认了标着它的安装。 -/
def decides (u i : String) : Act → Prop
  | .activate _ _ _ seen => (⟨u, i⟩ : Mark) ∈ seen
  | .confirm l => l.user = u ∧ l.iface = i
  | .revoke l => l.user = u ∧ l.iface = i
  | _ => False

/-- 只接一个提供方的接口已经定过。 -/
def settledFor (w : World) (u i : String) : Prop := ∃ t ∈ w.settled, t.user = u ∧ t.iface = i

theorem grant_settled (w : World) (l : Link) (u i : String) (h : settledFor w u i) :
    settledFor (grant w l) u i := by
  obtain ⟨t, ht, e⟩ := h
  unfold grant
  split
  · exact ⟨t, List.mem_append_left _ ht, e⟩
  · exact ⟨t, ht, e⟩

theorem revoked_other (w : World) (l : Link) (u i : String) (h : ¬(l.user = u ∧ l.iface = i)) :
    pointsTo (revoked w l) u i = pointsTo w u i := by
  simp only [pointsTo, revoked, List.filter_filter]
  apply List.filter_congr
  intro e _
  by_cases he : (e.user == u && e.iface == i) = true
  · simp only [Bool.and_eq_true, beq_iff_eq] at he
    have : replaced true l e = false := by
      simp only [replaced, Bool.and_eq_false_iff, beq_eq_false_iff_ne, ne_eq]
      left
      by_cases e1 : e.user = l.user
      · exact Or.inr fun e2 => h ⟨e1.symm.trans he.1, e2.symm.trans he.2⟩
      · exact Or.inl e1
    simp [he.1, he.2, this]
  · simp only [Bool.not_eq_true] at he
    simp [he]

/-- R-35. 启动按默认计划补接线，不动已经定过的、只接一个的接口。 -/
theorem boot_keeps_settled (plan : List Link) (u i : String) : ∀ w : World,
    settledFor w u i → isMany w u i = false →
    pointsTo (plan.foldl (fun w l => if fresh w l then grant w l else w) w) u i = pointsTo w u i := by
  induction plan with
  | nil => intro w _ _; rfl
  | cons l ls ih =>
    intro w hs hm
    rw [List.foldl_cons]
    by_cases hf : fresh w l = true
    · simp only [hf, ↓reduceIte]
      have hne : ¬(l.user = u ∧ l.iface = i) := by
        rintro ⟨e1, e2⟩
        obtain ⟨t, ht, t1, t2⟩ := hs
        simp only [fresh, Bool.not_eq_true', List.any_eq_false] at hf
        apply hf t ht
        simp [t1, t2, e1, e2, hm]
      have hm' : isMany (grant w l) u i = false := by simpa [isMany, grant_apps] using hm
      rw [ih _ (grant_settled w l u i hs) hm', grant_other w l u i hne]
    · simp only [hf, Bool.false_eq_true, ↓reduceIte]
      exact ih w hs hm

-- D-73 第六点第 2 条. 只接一个提供方、已经定过的接口，除了用户自己的决定，没有哪一步能改变它指向谁：
-- 装别的包、升级、停用、卸载、损坏、开关页面、重启都不行。
theorem only_the_user_redirects (w : World) (a : Act) (u i : String) (h : ¬decides u i a)
    (hs : settledFor w u i) (hm : isMany w u i = false) :
    pointsTo (step w a) u i = pointsTo w u i := by
  cases a with
  | activate x p how seen => exact unmarked_keeps_direction w x p how seen u i h
  | deactivate x r => rfl
  | damage x => rfl
  | page x on => rfl
  | confirm l =>
    unfold step; split
    · exact grant_other w l u i h
    · rfl
  | revoke l => exact revoked_other w l u i h
  | boot plan => exact boot_keeps_settled plan u i w hs hm

/-- 这一步不把 `u` 对 `i` 的声明改成可以接多个提供方。 -/
def keepsSingle (u i : String) : Act → Prop
  | .activate x p _ _ => x = u → match p.uses i with | some (true, _) => False | _ => True
  | _ => True

theorem step_settled (w : World) (a : Act) (u i : String) (h : settledFor w u i) :
    settledFor (step w a) u i := by
  unfold step
  split
  · cases a with
    | activate x p how seen =>
      have go : ∀ (ms : List Mark) (v : World), settledFor v u i →
          settledFor (ms.foldl (fun w m => grant w ⟨m.user, x, m.iface⟩) v) u i := by
        intro ms
        induction ms with
        | nil => intro v hv; exact hv
        | cons m ms ih => intro v hv; exact ih _ (grant_settled v _ u i hv)
      exact go seen _ h
    | deactivate x r => exact h
    | damage x => exact h
    | page x on => exact h
    | confirm l => exact grant_settled w l u i h
    | revoke l =>
      obtain ⟨t, ht, e⟩ := h
      exact ⟨t, List.mem_append_left _ ht, e⟩
    | boot plan =>
      have go : ∀ (ps : List Link) (v : World), settledFor v u i →
          settledFor (ps.foldl (fun w l => if fresh w l then grant w l else w) v) u i := by
        intro ps
        induction ps with
        | nil => intro v hv; exact hv
        | cons l ps ih =>
          intro v hv
          rw [List.foldl_cons]
          apply ih
          split
          · exact grant_settled v l u i hv
          · exact hv
      exact go plan w h
  · exact h

theorem step_isMany_false (w : World) (a : Act) (u i : String)
    (hm : isMany w u i = false) (hk : keepsSingle u i a) :
    isMany (step w a) u i = false := by
  unfold step
  split
  · cases a with
    | activate x p how seen =>
      simp only [apply, isMany, grants_apps]
      by_cases e : u = x
      · subst e
        rw [setApp_same]
        have hp := hk rfl
        simp only [turnOn]
        cases hpu : p.uses i with
        | none => rfl
        | some ms =>
          obtain ⟨m, s⟩ := ms
          cases m
          · cases (w.apps u).uses i with
            | none => rfl
            | some o => simp only [Option.map_some]; split <;> rfl
          · simp [hpu] at hp
      · rw [setApp_other w x u _ e]; exact hm
    | deactivate x r =>
      simp only [apply, isMany]
      by_cases e : u = x
      · subst e; rw [setApp_same]; cases r
        · simpa [turnOff, isMany] using hm
        · simp [turnOff]
      · rw [setApp_other w x u _ e]; exact hm
    | damage x =>
      simp only [apply, isMany]
      by_cases e : u = x
      · subst e; rw [setApp_same]; simpa [broken, isMany] using hm
      · rw [setApp_other w x u _ e]; exact hm
    | page x on =>
      simp only [apply, isMany]
      by_cases e : u = x
      · subst e; rw [setApp_same]; simpa [paged, isMany] using hm
      · rw [setApp_other w x u _ e]; exact hm
    | confirm l => simpa [apply, isMany, grant_apps] using hm
    | revoke l => exact hm
    | boot plan => simpa [apply, isMany, boots_apps] using hm
  · exact hm

-- R-35. 只接一个提供方的接口，撤回默认接线之后，穿插任意次升级、停用、卸载重装和重启，
-- 只要用户不再自己决定且不改成接多个，计划里的另一款也不会自动补上来。
theorem revoked_default_stays_revoked_any (w : World) (l : Link) (hm : isMany w l.user l.iface = false)
    (h1 : ∀ c ∈ w.consents, c.user = l.user → c.iface = l.iface → c.provider = l.provider)
    (as : List Act) (hnd : ∀ a ∈ as, ¬decides l.user l.iface a)
    (hks : ∀ a ∈ as, keepsSingle l.user l.iface a) :
    pointsTo (run (step w (.revoke l)) as) l.user l.iface = [] := by
  have start : pointsTo (step w (.revoke l)) l.user l.iface = [] := by
    simp only [step, judge, ↓reduceIte, apply, pointsTo, revoked, List.filter_filter, List.filter_eq_nil_iff,
      replaced, Bool.not_true, Bool.false_or, Bool.and_eq_true, beq_iff_eq, Bool.not_eq_true', not_and]
    intro c hc e hr
    simp [e.1, e.2, h1 c hc e.1 e.2] at hr
  have key : ∀ (bs : List Act) (w' : World), (∀ a ∈ bs, ¬decides l.user l.iface a) →
      (∀ a ∈ bs, keepsSingle l.user l.iface a) → settledFor w' l.user l.iface →
      isMany w' l.user l.iface = false → pointsTo w' l.user l.iface = [] →
      pointsTo (run w' bs) l.user l.iface = [] := by
    intro bs
    induction bs with
    | nil => intro w' _ _ _ _ h; exact h
    | cons a bs ih =>
      intro w' hnd' hks' hs hm' hp
      simp only [run, List.foldl_cons]
      have ha : ¬decides l.user l.iface a := hnd' a List.mem_cons_self
      have hk : keepsSingle l.user l.iface a := hks' a List.mem_cons_self
      apply ih (step w' a) (fun b hb => hnd' b (List.mem_cons_of_mem _ hb))
        (fun b hb => hks' b (List.mem_cons_of_mem _ hb))
        (step_settled w' a _ _ hs) (step_isMany_false w' a _ _ hm' hk)
      rw [only_the_user_redirects w' a l.user l.iface ha hs hm', hp]
  exact key as _ hnd hks ⟨l, by simp [step, judge, apply, revoked], rfl, rfl⟩ hm start

-- R-35. 只接一个提供方的接口，撤回默认接线之后，再重启多少次，计划里的别的提供方也不会自动补上来。
theorem revoked_default_stays_revoked (w : World) (l : Link) (hm : isMany w l.user l.iface = false)
    (h1 : ∀ c ∈ w.consents, c.user = l.user → c.iface = l.iface → c.provider = l.provider)
    (plans : List (List Link)) :
    pointsTo (run (step w (.revoke l)) (plans.map Act.boot)) l.user l.iface = [] :=
  revoked_default_stays_revoked_any w l hm h1 (plans.map Act.boot)
    (by intro a ha; simp only [List.mem_map] at ha; obtain ⟨_, _, rfl⟩ := ha; simp [decides])
    (by intro a ha; simp only [List.mem_map] at ha; obtain ⟨_, _, rfl⟩ := ha; trivial)

/-- 用户自己又接上了 `l`：确认它，或确认了一次让它的提供方接替的安装。 -/
def reconnects (l : Link) : Act → Prop
  | .activate x _ _ seen => x = l.provider ∧ (⟨l.user, l.iface⟩ : Mark) ∈ seen
  | .confirm m => m = l
  | _ => False

/-- `l` 已经定过，现在没有它的同意。 -/
def dropped (w : World) (l : Link) : Prop :=
  l ∈ w.settled ∧ ∀ c ∈ w.consents, ¬(c.user = l.user ∧ c.provider = l.provider ∧ c.iface = l.iface)

theorem grant_dropped (w : World) (m l : Link) (hne : m ≠ l) (h : dropped w l) : dropped (grant w m) l := by
  unfold grant
  cases hm : mint w m with
  | none => exact h
  | some c =>
    obtain ⟨hu, hp, hi, _⟩ := mint_fields w m c hm
    refine ⟨List.mem_append_left _ h.1, ?_⟩
    intro d hd
    rcases List.mem_append.mp hd with hd | hd
    · exact h.2 d (List.mem_filter.mp hd).1
    · simp only [List.mem_singleton] at hd
      subst hd
      rintro ⟨e1, e2, e3⟩
      apply hne
      cases m; cases l
      simp_all

theorem step_dropped (w : World) (a : Act) (l : Link) (ha : ¬reconnects l a) (h : dropped w l) :
    dropped (step w a) l := by
  unfold step
  split
  · cases a with
    | activate x p how seen =>
      have key : ∀ (ms : List Mark) (v : World), (∀ m ∈ ms, (⟨m.user, x, m.iface⟩ : Link) ≠ l) → dropped v l →
          dropped (ms.foldl (fun w m => grant w ⟨m.user, x, m.iface⟩) v) l := by
        intro ms
        induction ms with
        | nil => intro v _ h; exact h
        | cons m ms ih =>
          intro v hn h
          exact ih _ (fun k hk => hn k (List.mem_cons_of_mem _ hk)) (grant_dropped v _ l (hn m List.mem_cons_self) h)
      refine key seen _ ?_ h
      intro m hm e
      subst e
      exact ha ⟨rfl, hm⟩
    | deactivate x r => exact h
    | damage x => exact h
    | page x on => exact h
    | confirm m => exact grant_dropped w m l (fun e => ha e) h
    | revoke m => exact ⟨List.mem_append_left _ h.1, fun c hc => h.2 c (List.mem_filter.mp hc).1⟩
    | boot plan =>
      have key : ∀ (ps : List Link) (v : World), dropped v l →
          dropped (ps.foldl (fun w m => if fresh w m then grant w m else w) v) l := by
        intro ps
        induction ps with
        | nil => intro v h; exact h
        | cons m ps ih =>
          intro v h
          apply ih
          show dropped (if fresh v m = true then grant v m else v) l
          split
          · rename_i hf
            refine grant_dropped v m l ?_ h
            rintro rfl
            simp only [fresh, Bool.not_eq_true', List.any_eq_false] at hf
            exact hf m h.1 (by simp)
          · exact h
      exact key plan w h
  · exact h

-- R-35. 撤回一条接线之后，不管这个接口能不能接多个，也不管再装卸、升级、重启多少次，
-- 计划里还有没有它，除非用户自己再接上，都没有它的同意。
theorem revoked_link_stays_revoked (as : List Act) (w : World) (l : Link) (h : ∀ a ∈ as, ¬reconnects l a) :
    ∀ c ∈ (run (step w (.revoke l)) as).consents,
      ¬(c.user = l.user ∧ c.provider = l.provider ∧ c.iface = l.iface) := by
  have start : dropped (step w (.revoke l)) l := by
    refine ⟨by simp [step, judge, apply, revoked], ?_⟩
    intro c hc
    simp only [step, judge, ↓reduceIte, apply, revoked, List.mem_filter, replaced] at hc
    rintro ⟨e1, e2, e3⟩
    simp [e1, e2, e3] at hc
  have key : ∀ (as : List Act) (v : World), (∀ a ∈ as, ¬reconnects l a) → dropped v l → dropped (run v as) l := by
    intro as
    induction as with
    | nil => intro v _ h; exact h
    | cons a as ih =>
      intro v hn h
      exact ih _ (fun b hb => hn b (List.mem_cons_of_mem _ hb)) (step_dropped v a l (hn a List.mem_cons_self) h)
  exact (key as _ h start).2

/-! ## 能不能用由两边当前这一代推出（D-73 第六点第 3 条、R-31） -/

-- 只看同意本身和两边当前的记录：别的应用、别的同意、历史怎样都不影响。
theorem status_is_local (w v : World) (c : Consent) (hu : w.apps c.user = v.apps c.user)
    (hp : w.apps c.provider = v.apps c.provider) : status w c = status v c := by
  simp [status, live, widened, hu, hp]

-- 能用，当且仅当同意没有作废、没有一项变宽、两边当前这一代都在运行。
theorem usable_iff (w : World) (c : Consent) :
    status w c = .usable ↔ live w c = true ∧ widened w c = false ∧
      up (w.apps c.user) = true ∧ up (w.apps c.provider) = true := by
  unfold status
  cases live w c <;> cases widened w c <;> cases up (w.apps c.user) <;> cases up (w.apps c.provider) <;> simp

-- 任一边停用、卸载、进入修复或关掉页面，这条接线立刻不能用。
theorem stopping_cuts (w : World) (c : Consent) (x : String) (f : App → App)
    (hf : ∀ a, up (f a) = false) (hx : x = c.user ∨ x = c.provider) :
    status (setApp w x f) c ≠ .usable := by
  rw [Ne, usable_iff]
  rintro ⟨_, _, hu, hp⟩
  rcases hx with e | e
  · rw [← e, setApp_same, hf] at hu; exact Bool.false_ne_true hu
  · rw [← e, setApp_same, hf] at hp; exact Bool.false_ne_true hp

theorem stops_are_down (a : App) (r : Bool) :
    up (turnOff r a) = false ∧ up (broken a) = false ∧ up (paged false a) = false := by
  simp [up, turnOff, broken, paged]

/-! ## 作废的同意不复活（R-33、D-8） -/

/-- 同意里记的修订不超过两边当前的修订。确认时相等，此后修订只增不减。 -/
def dated (w : World) (c : Consent) : Prop :=
  c.userAt ≤ (w.apps c.user).rev ∧ c.providerAt ≤ (w.apps c.provider).rev

/-- 一次只改自己记录的改写：修订不减，原来不算连续声明的，改写后仍不算。 -/
structure Honest (f : App → App) : Prop where
  rev_le : ∀ a, a.rev ≤ (f a).rev
  wanted_back : ∀ a c, c.userAt ≤ a.rev → wanted (f a) c = true → wanted a c = true
  offered_back : ∀ a c, c.providerAt ≤ a.rev → offered (f a) c = true → offered a c = true

theorem turnOn_honest (p : Pkg) : Honest (turnOn p) where
  rev_le a := by simp [turnOn]
  wanted_back a c hr h := by
    simp only [wanted, turnOn] at h ⊢
    cases hp : p.uses c.iface with
    | none => simp [hp] at h
    | some ms =>
      obtain ⟨m, s⟩ := ms
      cases hu : a.uses c.iface with
      | none => simp only [hp, hu, Option.map_some, decide_eq_true_eq] at h; omega
      | some o =>
        simp only [hp, hu, Option.map_some] at h
        by_cases e : o.many = true ∧ m = false
        · simp only [e, and_self, ↓reduceIte, decide_eq_true_eq] at h; omega
        · simpa [e] using h
  offered_back a c hr h := by
    simp only [offered, turnOn] at h ⊢
    cases hp : p.offers c.iface with
    | none => simp [hp] at h
    | some d =>
      cases ho : a.offers c.iface with
      | none => simp only [hp, ho, Option.map_some, Bool.and_eq_true, decide_eq_true_eq] at h; omega
      | some o =>
        simp only [hp, ho, Option.map_some] at h
        by_cases e : o.digest = d
        · simp only [e, ↓reduceIte] at h; simpa [e] using h
        · simp only [e, ↓reduceIte, Bool.and_eq_true, decide_eq_true_eq] at h; omega

theorem turnOff_honest (r : Bool) : Honest (turnOff r) where
  rev_le a := by simp [turnOff]
  wanted_back a c _ h := by cases r <;> simp_all [wanted, turnOff]
  offered_back a c _ h := by cases r <;> simp_all [offered, turnOff]

theorem broken_honest : Honest broken where
  rev_le a := by simp [broken]
  wanted_back _ _ _ h := h
  offered_back _ _ _ h := h

theorem paged_honest (on : Bool) : Honest (paged on) where
  rev_le _ := Nat.le_refl _
  wanted_back _ _ _ h := h
  offered_back _ _ _ h := h

theorem setApp_dated (w : World) (x : String) (f : App → App) (hf : Honest f) (c : Consent)
    (h : dated w c) : dated (setApp w x f) c := by
  constructor
  · by_cases e : c.user = x
    · simp only [setApp, e, ↓reduceIte]; exact Nat.le_trans (e ▸ h.1) (hf.rev_le _)
    · simpa [setApp, e] using h.1
  · by_cases e : c.provider = x
    · simp only [setApp, e, ↓reduceIte]; exact Nat.le_trans (e ▸ h.2) (hf.rev_le _)
    · simpa [setApp, e] using h.2

theorem setApp_live_back (w : World) (x : String) (f : App → App) (hf : Honest f) (c : Consent)
    (hd : dated w c) (h : live (setApp w x f) c = true) : live w c = true := by
  simp only [live, Bool.and_eq_true] at h ⊢
  constructor
  · by_cases e : c.user = x
    · have := h.1; simp only [setApp, e, ↓reduceIte] at this
      rw [e]; exact hf.wanted_back _ c (e ▸ hd.1) this
    · simpa [setApp, e] using h.1
  · by_cases e : c.provider = x
    · have := h.2; simp only [setApp, e, ↓reduceIte] at this
      rw [e]; exact hf.offered_back _ c (e ▸ hd.2) this
    · simpa [setApp, e] using h.2

/-- 每一步对两边记录的影响，都是至多一款应用的一次诚实改写。 -/
theorem step_apps (w : World) (a : Act) :
    (step w a).apps = w.apps ∨ ∃ x f, Honest f ∧ (step w a).apps = (setApp w x f).apps := by
  unfold step
  split
  · cases a with
    | activate x p how seen => exact Or.inr ⟨x, _, turnOn_honest p, grants_apps x seen _⟩
    | deactivate x r => exact Or.inr ⟨x, _, turnOff_honest r, rfl⟩
    | damage x => exact Or.inr ⟨x, _, broken_honest, rfl⟩
    | page x on => exact Or.inr ⟨x, _, paged_honest on, rfl⟩
    | confirm l => exact Or.inl (grant_apps w l)
    | revoke l => exact Or.inl rfl
    | boot plan => exact Or.inl (boots_apps plan w)
  · exact Or.inl rfl

theorem live_apps (w v : World) (c : Consent) (h : w.apps = v.apps) : live w c = live v c := by
  simp [live, h]

theorem dated_apps (w v : World) (c : Consent) (h : w.apps = v.apps) : dated w c ↔ dated v c := by
  simp [dated, h]

theorem step_dated (w : World) (a : Act) (c : Consent) (h : dated w c) : dated (step w a) c := by
  rcases step_apps w a with e | ⟨x, f, hf, e⟩
  · exact (dated_apps _ _ c e).mpr h
  · exact (dated_apps _ _ c e).mpr (setApp_dated w x f hf c h)

theorem step_live_back (w : World) (a : Act) (c : Consent) (hd : dated w c)
    (h : live (step w a) c = true) : live w c = true := by
  rcases step_apps w a with e | ⟨x, f, hf, e⟩
  · rw [← live_apps _ _ c e]; exact h
  · rw [live_apps _ _ c e] at h; exact setApp_live_back w x f hf c hd h

-- R-33. 一条同意一旦作废，此后任意多步、任意次序的安装、升级、卸载、重装、重启都不能让它再可用。
-- 用户重新确认得到的是另一条同意。
theorem void_is_forever (as : List Act) : ∀ (w : World) (c : Consent), dated w c → live w c = false →
    status (run w as) c = .void := by
  induction as with
  | nil => intro w c _ h; simp [run, status, h]
  | cons a as ih =>
    intro w c hd h
    apply ih (step w a) c (step_dated w a c hd)
    cases e : live (step w a) c
    · rfl
    · rw [step_live_back w a c hd e] at h; exact absurd h (by simp)

-- R-33. 任一边卸载，同意当场作废；和 `void_is_forever` 合起来就是重装不恢复（D-8）。
theorem uninstall_voids (w : World) (c : Consent) (x : String) (hx : x = c.user ∨ x = c.provider) :
    live (step w (.deactivate x true)) c = false := by
  simp only [step, judge, ↓reduceIte, apply, live]
  rcases hx with e | e
  · simp [← e, setApp, wanted, turnOff]
  · simp [← e, setApp, offered, turnOff]

-- R-33. 提供方换成不再开放这个接口、或结构变了的包，同意当场作废；这次升级本身不被接线拦下。
theorem withdrawal_voids (w : World) (c : Consent) (p : Pkg) (hp : p.offers c.iface ≠ some c.digest) :
    live (setApp w c.provider (turnOn p)) c = false := by
  simp only [live, Bool.and_eq_false_iff]
  right
  rw [setApp_same]
  simp only [offered, turnOn]
  cases h : p.offers c.iface with
  | none => simp
  | some d =>
    have hd : d ≠ c.digest := fun e => hp (by rw [h, e])
    cases ho : (w.apps c.provider).offers c.iface with
    | none => simp [hd]
    | some o => by_cases e : o.digest = d <;> simp [e, hd]

-- R-33. 使用方换成不再声明这个接口的包，或从可以接多个改成只接一个，同意当场作废。
theorem user_withdrawal_voids (w : World) (c : Consent) (p : Pkg) (hd : dated w c)
    (hp : p.uses c.iface = none ∨ (isMany w c.user c.iface = true ∧ ∃ s, p.uses c.iface = some (false, s))) :
    live (setApp w c.user (turnOn p)) c = false := by
  simp only [live, Bool.and_eq_false_iff]
  left
  rw [setApp_same]
  simp only [wanted, turnOn]
  rcases hp with hnone | ⟨hmany, s, hsome⟩
  · simp [hnone]
  · simp only [isMany] at hmany
    cases hu : (w.apps c.user).uses c.iface with
    | none => simp [hu] at hmany
    | some o =>
      simp only [hu] at hmany
      simp only [hsome, Option.map_some, hmany, and_self, ↓reduceIte, decide_eq_false_iff_not]
      have := hd.1
      omega

/-- R-33. 清理落盘的作废同意。 -/
def pruneVoid (w : World) : World := { w with consents := w.consents.filter (live w) }

theorem pruneVoid_keeps_status (w : World) (c : Consent) :
    status (pruneVoid w) c = status w c := by
  simp [pruneVoid, status, live, widened]

theorem pruneVoid_keeps_current (w : World) (u i : String) :
    current (pruneVoid w) u i = current w u i := by
  have h : ∀ (cs : List Consent),
      (cs.filter (live w)).find? (fun c => c.user == u && c.iface == i && live w c) =
      cs.find? (fun c => c.user == u && c.iface == i && live w c) := by
    intro cs
    induction cs with
    | nil => rfl
    | cons c cs ih =>
      cases hl : live w c
      · simp [hl, ih]
      · simp only [List.filter_cons, hl, ↓reduceIte, List.find?_cons, Bool.and_true]
        cases (c.user == u && c.iface == i) <;> simp [ih]
  unfold current
  have hlive : ∀ c, live (pruneVoid w) c = live w c := fun c => by simp [pruneVoid, live]
  simp only [hlive]
  simp only [pruneVoid, h]

-- R-34. 承接的不是现任就是使用方自己，不会替用户另选一款。
theorem answered_by_current_or_itself (w : World) (u i q : String) (h : answering w u i = some q) :
    q = u ∨ ∃ d, current w u i = some (q, d) := by
  unfold answering at h
  cases hc : current w u i with
  | none => simp [hc] at h
  | some o =>
    obtain ⟨p, d⟩ := o
    simp only [hc, Option.map_some, Option.some.injEq] at h
    split at h
    · exact .inl h.symm
    · exact .inr ⟨d, by rw [h]⟩

-- R-34、D-71 第二点. 接替的应用停用或需修复时，自己带着这一块的使用方用回自己的。
theorem own_part_answers_while_laid_off (w : World) (u i q : String) (d : Nat) (hc : current w u i = some (q, d))
    (hq : laidOff (w.apps q) = true) (ho : ((w.apps u).offers i).isSome = true) (hm : isMany w u i = false) :
    answering w u i = some u := by
  simp [answering, hc, hq, ho, hm]

-- R-34、D-71 第二点. 接替的应用卸载后，原来的同意当场作废，自己带着这一块的使用方用回自己的。
theorem own_part_answers_after_taker_uninstall (w : World) (u i q : String)
    (hne : q ≠ u) (ho : ((w.apps u).offers i).isSome = true)
    (h1 : ∀ c ∈ w.consents, c.user = u → c.iface = i → c.provider = q) :
    answering (step w (.deactivate q true)) u i = some u := by
  have hcur : current (step w (.deactivate q true)) u i =
      ((w.apps u).offers i).map fun o => (u, o.digest) := by
    unfold current
    have hnone : ((step w (.deactivate q true)).consents.find? fun c =>
        c.user == u && c.iface == i && live (step w (.deactivate q true)) c) = none := by
      rw [List.find?_eq_none]
      intro c hc
      simp only [Bool.and_eq_true, beq_iff_eq, not_and]
      intro ⟨hu, hi⟩
      have hq : c.provider = q := h1 c hc hu hi
      have hdead := uninstall_voids w c q (Or.inr hq.symm)
      simp [hdead]
    rw [hnone]
    simp [step, judge, apply, setApp, hne.symm]
  obtain ⟨o, hof⟩ := Option.isSome_iff_exists.mp ho
  unfold answering
  rw [hcur, hof]
  simp only [Option.map_some]
  split <;> rfl

-- R-34. 自己没带这一块的，提供方停用了也不改由别人承接。
theorem without_own_part_nobody_steps_in (w : World) (u i : String) (ho : (w.apps u).offers i = none) :
    answering w u i = (current w u i).map (·.1) := by
  simp [answering, ho]

-- R-34. 接替的应用重新启用，下一次调用又由它承接，不用再确认。
theorem current_answers_unless_laid_off (w : World) (u i q : String) (d : Nat) (hc : current w u i = some (q, d))
    (hq : laidOff (w.apps q) = false) : answering w u i = some q := by
  simp [answering, hc, hq]

theorem pruneVoid_keeps_answering (w : World) (u i : String) : answering (pruneVoid w) u i = answering w u i := by
  unfold answering
  rw [pruneVoid_keeps_current]
  rfl

theorem pruneVoid_keeps_taken (w : World) (x : String) (p : Pkg) (how : How) :
    taken (pruneVoid w) x p how = taken w x p how := by
  have htakes : ∀ u i, takes (pruneVoid w) x p u i = takes w x p u i := by
    intro u i
    unfold takes
    rw [pruneVoid_keeps_current]
    rfl
  unfold taken
  simp only [htakes]
  rfl

theorem pruneVoid_keeps_begin (w : World) (c : Consent) :
    begin (pruneVoid w) c = begin w c := by
  unfold begin
  rw [pruneVoid_keeps_status]
  by_cases hs : status w c = .usable
  · have hl : live w c = true := ((usable_iff w c).mp hs).1
    simp [hs, hl, pruneVoid]
  · simp [hs]

theorem pruneVoid_keeps_delivers (w : World) (k : Call) :
    delivers (pruneVoid w) k = delivers w k := by
  unfold delivers
  rw [pruneVoid_keeps_status]
  cases hs : (status w k.consent == .usable)
  · simp
  · have hl : live w k.consent = true := ((usable_iff w k.consent).mp (beq_iff_eq.mp hs)).1
    simp [hl, pruneVoid]

/-! ## 升级（R-32） -/

theorem within_iff (xs ys : List Nat) : within xs ys = true ↔ ∀ x ∈ xs, x ∈ ys := by
  simp [within]

-- R-32. 提供方换了公钥，或多要了一项当初没有的能力，这条接线不能用，开着页面也一样。
theorem wider_provider_stops (w : World) (c : Consent) (p : Pkg)
    (h : p.key ≠ c.providerKey ∨ ∃ n ∈ p.caps, n ∉ c.providerCaps) :
    ∀ on, status (setApp (setApp w c.provider (turnOn p)) c.provider (paged on)) c ≠ .usable := by
  intro on
  rw [Ne, usable_iff]
  rintro ⟨_, hw, _, _⟩
  simp only [widened, setApp_same, Bool.or_eq_false_iff, bne_eq_false_iff_eq, Bool.not_eq_false',
    within_iff] at hw
  obtain ⟨⟨⟨⟨_, hk⟩, _⟩, hc⟩, _⟩ := hw
  rcases h with h | ⟨n, hn, hnc⟩
  · exact h (by simpa [paged, turnOn] using hk)
  · exact hnc (hc n (by simpa [paged, turnOn] using hn))

-- R-32. 使用方换了公钥、多要了一项能力，或要用的范围多出一项，同样不能用。
theorem wider_user_stops (w : World) (c : Consent) (p : Pkg)
    (h : p.key ≠ c.userKey ∨ (∃ n ∈ p.caps, n ∉ c.userCaps) ∨
      ∃ m s, p.uses c.iface = some (m, s) ∧ ∃ n ∈ s, n ∉ c.scope) :
    ∀ on, status (setApp (setApp w c.user (turnOn p)) c.user (paged on)) c ≠ .usable := by
  intro on
  rw [Ne, usable_iff]
  rintro ⟨_, hw, _, _⟩
  simp only [widened, setApp_same, Bool.or_eq_false_iff, bne_eq_false_iff_eq, Bool.not_eq_false',
    within_iff] at hw
  obtain ⟨⟨⟨⟨hk, _⟩, hc⟩, _⟩, hs⟩ := hw
  rcases h with h | ⟨n, hn, hnc⟩ | ⟨m, s, hp, n, hn, hnc⟩
  · exact h (by simpa [paged, turnOn] using hk)
  · exact hnc (hc n (by simpa [paged, turnOn] using hn))
  · simp only [scopeHeld, paged, turnOn, hp, Option.map_some] at hs
    cases hu : (w.apps c.user).uses c.iface with
    | none =>
      simp only [hu, within_iff] at hs
      exact hnc (hs n hn)
    | some o =>
      simp only [hu] at hs
      by_cases e : o.many = true ∧ m = false
      · simp only [e, and_self, ↓reduceIte, within_iff] at hs
        exact hnc (hs n hn)
      · simp only [e, ↓reduceIte, within_iff] at hs
        exact hnc (hs n hn)

-- R-32. 提供方的新一代没有一项变宽、接口和结构没变，且使用方也没有变宽：打开页面后自动接上，不用重新确认。
-- 停用后再启用、需修复后恢复同一份包、以及提供方变宽后又回到同意过的范围（D-92 第五点）都是它的特例。
theorem unwidened_provider_resumes (w : World) (c : Consent) (p : Pkg) (hne : c.user ≠ c.provider)
    (hl : live w c = true) (hu : up (w.apps c.user) = true)
    (huk : (w.apps c.user).key = c.userKey)
    (huc : ∀ n ∈ (w.apps c.user).caps, n ∈ c.userCaps)
    (hus : scopeHeld (w.apps c.user) c = true)
    (hk : p.key = c.providerKey) (hc : ∀ n ∈ p.caps, n ∈ c.providerCaps)
    (ho : p.offers c.iface = some c.digest) :
    status (setApp (setApp w c.provider (turnOn p)) c.provider (paged true)) c = .usable := by
  rw [usable_iff]
  have hU : (setApp (setApp w c.provider (turnOn p)) c.provider (paged true)).apps c.user = w.apps c.user := by
    simp [setApp, hne]
  have hP : (setApp (setApp w c.provider (turnOn p)) c.provider (paged true)).apps c.provider =
      paged true (turnOn p (w.apps c.provider)) := by simp [setApp]
  simp only [live, Bool.and_eq_true] at hl
  refine ⟨?_, ?_, by rw [hU]; exact hu, by rw [hP]; simp [up, paged, turnOn]⟩
  · simp only [live, hU, hP, hl.1, Bool.true_and]
    have := hl.2
    simp only [offered] at this
    cases h : (w.apps c.provider).offers c.iface with
    | none => simp [h] at this
    | some o =>
      simp only [h, Bool.and_eq_true, beq_iff_eq, decide_eq_true_eq] at this
      simp [offered, paged, turnOn, ho, h, this.1, this.2]
  · simp only [widened, hU, hP, Bool.or_eq_false_iff, bne_eq_false_iff_eq, Bool.not_eq_false']
    exact ⟨⟨⟨⟨huk, by simpa [paged, turnOn] using hk⟩, (within_iff _ _).mpr huc⟩,
      by simpa [paged, turnOn, within_iff] using hc⟩, hus⟩

-- R-32. 使用方的新一代没有一项变宽、继续声明这个接口且未从多提供方收窄为单提供方，且提供方也没有变宽：
-- 打开页面后自动接上，不用重新确认；使用方变宽后又回到同意过的范围（D-92 第五点）也是它的特例。
theorem unwidened_user_resumes (w : World) (c : Consent) (p : Pkg) (hne : c.user ≠ c.provider)
    (hl : live w c = true) (hp : up (w.apps c.provider) = true)
    (hpk : (w.apps c.provider).key = c.providerKey)
    (hpc : ∀ n ∈ (w.apps c.provider).caps, n ∈ c.providerCaps)
    (hk : p.key = c.userKey) (hc : ∀ n ∈ p.caps, n ∈ c.userCaps)
    (m : Bool) (s : List Nat) (hu : p.uses c.iface = some (m, s))
    (hs : ∀ n ∈ s, n ∈ c.scope) (hm : ¬(isMany w c.user c.iface = true ∧ m = false)) :
    status (setApp (setApp w c.user (turnOn p)) c.user (paged true)) c = .usable := by
  rw [usable_iff]
  have hP : (setApp (setApp w c.user (turnOn p)) c.user (paged true)).apps c.provider = w.apps c.provider := by
    simp [setApp, hne.symm]
  have hU : (setApp (setApp w c.user (turnOn p)) c.user (paged true)).apps c.user =
      paged true (turnOn p (w.apps c.user)) := by simp [setApp]
  simp only [live, Bool.and_eq_true] at hl
  have hw := hl.1
  simp only [wanted] at hw
  cases h : (w.apps c.user).uses c.iface with
  | none => simp [h] at hw
  | some o =>
    simp only [h, decide_eq_true_eq] at hw
    have hnot : ¬(o.many = true ∧ m = false) := by simpa [isMany, h] using hm
    refine ⟨?_, ?_, by rw [hU]; simp [up, paged, turnOn], by rw [hP]; exact hp⟩
    · simp only [live, hU, hP, hl.2, Bool.and_true]
      simp [wanted, paged, turnOn, hu, h, hnot, hw]
    · simp only [widened, hU, hP, Bool.or_eq_false_iff, bne_eq_false_iff_eq, Bool.not_eq_false']
      refine ⟨⟨⟨⟨by simpa [paged, turnOn] using hk, hpk⟩,
        by simpa [paged, turnOn, within_iff] using hc⟩, (within_iff _ _).mpr hpc⟩, ?_⟩
      simpa [scopeHeld, paged, turnOn, hu, h, hnot, within_iff] using hs

/-! ## 只接一个的接口至多一条有效接线（R-30） -/

/-- 单一写入者一直守住的事实。 -/
structure Inv (w : World) : Prop where
  dated : ∀ c ∈ w.consents, dated w c
  serial : ∀ c ∈ w.consents, c.serial < w.next
  single : ∀ c ∈ w.consents, ∀ d ∈ w.consents, c.user = d.user → c.iface = d.iface →
    isMany w c.user c.iface = false → live w c = true → live w d = true → c = d

theorem grant_inv (w : World) (l : Link) (h : Inv w) : Inv (grant w l) := by
  unfold grant
  cases hm : mint w l with
  | none => exact h
  | some n =>
    obtain ⟨nu, np, ni, ns, nua, npa, _⟩ := mint_fields w l n hm
    refine ⟨?_, ?_, ?_⟩
    · intro c hc
      simp only [List.mem_append, List.mem_filter, List.mem_singleton] at hc
      rcases hc with ⟨hc, _⟩ | rfl
      · exact h.dated c hc
      · exact ⟨by rw [nua, nu]; exact Nat.le_refl _, by rw [npa, np]; exact Nat.le_refl _⟩
    · intro c hc
      simp only [List.mem_append, List.mem_filter, List.mem_singleton] at hc
      rcases hc with ⟨hc, _⟩ | rfl
      · exact Nat.lt_succ_of_lt (h.serial c hc)
      · rw [ns]; exact Nat.lt_succ_self _
    · intro c hc d hd hu hi hs hlc hld
      simp only [List.mem_append, List.mem_filter, List.mem_singleton, Bool.not_eq_true'] at hc hd
      have clash : ∀ e : Consent, replaced (isMany w l.user l.iface) l e = false → e.user = l.user →
          e.iface = l.iface → isMany w e.user e.iface = false → False := by
        intro e he e1 e2 e3
        rw [e1, e2] at e3
        simp [replaced, e1, e2, e3] at he
      rcases hc with ⟨hc, rc⟩ | rfl <;> rcases hd with ⟨hd, rd⟩ | rfl
      · exact h.single c hc d hd hu hi hs hlc hld
      · exact (clash c rc (hu.trans nu) (hi.trans ni) hs).elim
      · exact (clash d rd (hu.symm.trans nu) (hi.symm.trans ni) (by rw [← hu, ← hi]; exact hs)).elim
      · rfl

theorem grants_inv (x : String) (ms : List Mark) : ∀ w, Inv w →
    Inv (ms.foldl (fun w m => grant w ⟨m.user, x, m.iface⟩) w) := by
  induction ms with
  | nil => intro w h; exact h
  | cons m ms ih => intro w h; exact ih _ (grant_inv w _ h)

theorem boots_inv (plan : List Link) : ∀ w, Inv w →
    Inv (plan.foldl (fun w l => if fresh w l then grant w l else w) w) := by
  induction plan with
  | nil => intro w h; exact h
  | cons l ls ih =>
    intro w h
    rw [List.foldl_cons]
    apply ih
    split
    · exact grant_inv w l h
    · exact h

/-- 改写后只接一个、同意仍然有效，改写前也是只接一个。 -/
def KeepsMany (f : App → App) : Prop :=
  ∀ a c, c.userAt ≤ a.rev → wanted (f a) c = true →
    (∀ s, (f a).uses c.iface = some s → s.many = false) → ∀ s, a.uses c.iface = some s → s.many = false

theorem turnOn_keepsMany (p : Pkg) : KeepsMany (turnOn p) := by
  intro a c hr hw hs s hu
  simp only [wanted, turnOn] at hw hs
  cases hp : p.uses c.iface with
  | none => simp [hp] at hw
  | some ms =>
    obtain ⟨m, sc⟩ := ms
    simp only [hp, hu, Option.map_some] at hw hs
    by_cases e : s.many = true ∧ m = false
    · simp only [e, and_self, ↓reduceIte, decide_eq_true_eq] at hw; omega
    · have := hs ⟨m, sc, s.since⟩ (by simp [e])
      simp only at this
      cases hm : s.many
      · rfl
      · exact absurd ⟨hm, this⟩ e

theorem setApp_inv (w : World) (x : String) (f : App → App) (hf : Honest f) (hk : KeepsMany f)
    (h : Inv w) : Inv (setApp w x f) where
  dated c hc := setApp_dated w x f hf c (h.dated c hc)
  serial := h.serial
  single c hc d hd hu hi hs hlc hld := by
    apply h.single c hc d hd hu hi ?_ (setApp_live_back w x f hf c (h.dated c hc) hlc)
      (setApp_live_back w x f hf d (h.dated d hd) hld)
    by_cases e : c.user = x
    · simp only [live, Bool.and_eq_true, setApp, e, ↓reduceIte] at hlc
      have hs' : ∀ s, (f (w.apps x)).uses c.iface = some s → s.many = false := by
        intro s hsu
        simpa [isMany, setApp, e, hsu] using hs
      have := hk (w.apps x) c (e ▸ (h.dated c hc).1) hlc.1 hs'
      unfold isMany
      rw [e]
      cases hq : (w.apps x).uses c.iface with
      | none => rfl
      | some s => exact this s hq
    · simpa [isMany, setApp, e] using hs

-- R-30. 从守住这几条的状态出发，任意多步之后仍守住：只接一个的接口至多一条有效接线，
-- 每条同意的编号都不重用。
theorem step_inv (w : World) (a : Act) (h : Inv w) : Inv (step w a) := by
  unfold step
  split
  · cases a with
    | activate x p how seen =>
      exact grants_inv x seen _ (setApp_inv w x _ (turnOn_honest p) (turnOn_keepsMany p) h)
    | deactivate x r =>
      refine setApp_inv w x _ (turnOff_honest r) ?_ h
      intro a c _ hw hs s hu
      cases r
      · exact hs s (by simpa [turnOff] using hu)
      · simp [wanted, turnOff] at hw
    | damage x => exact setApp_inv w x _ broken_honest (fun _ _ _ _ hs => hs) h
    | page x on => exact setApp_inv w x _ (paged_honest on) (fun _ _ _ _ hs => hs) h
    | confirm l => exact grant_inv w l h
    | revoke l =>
      refine ⟨?_, ?_, ?_⟩
      · intro c hc; exact h.dated c (List.mem_filter.mp hc).1
      · intro c hc; exact h.serial c (List.mem_filter.mp hc).1
      · intro c hc d hd; exact h.single c (List.mem_filter.mp hc).1 d (List.mem_filter.mp hd).1
    | boot plan => exact boots_inv plan w h
  · exact h

theorem run_inv (as : List Act) : ∀ w, Inv w → Inv (run w as) := by
  induction as with
  | nil => intro w h; exact h
  | cons a as ih => intro w h; exact ih _ (step_inv w a h)

-- 没有任何同意的新档案满足它，所以从新档案出发的任何历史都满足它。
theorem fresh_profile_inv (w : World) (h : w.consents = []) : Inv w :=
  ⟨by simp [h], by simp [h], by simp [h]⟩

theorem pruneVoid_inv (w : World) (h : Inv w) : Inv (pruneVoid w) where
  dated c hc := h.dated c (List.mem_filter.mp hc).1
  serial c hc := h.serial c (List.mem_filter.mp hc).1
  single c hc d hd := h.single c (List.mem_filter.mp hc).1 d (List.mem_filter.mp hd).1

/-! ## 在途的调用（R-36） -/

-- R-36. 能交付的结果，必定是同一条同意、现在仍能用、两边还是受理时的那一代。
theorem delivered_is_current (w : World) (k : Call) (h : delivers w k = true) :
    k.consent ∈ w.consents ∧ status w k.consent = .usable ∧
      (w.apps k.consent.user).gen = k.userGen ∧ (w.apps k.consent.provider).gen = k.providerGen := by
  simpa [delivers, and_assoc] using h

/-- 受理时的那一代已经不在运行，或已经换代。 -/
def passed (a : App) (g : Nat) : Prop := g < a.gen ∨ (g ≤ a.gen ∧ a.st ≠ .active)

theorem step_passed (w : World) (a : Act) (x : String) (g : Nat) (h : passed (w.apps x) g) :
    passed ((step w a).apps x) g := by
  have on (y : String) (f : App → App) (hf : ∀ b, passed b g → passed (f b) g) :
      passed ((setApp w y f).apps x) g := by
    by_cases e : x = y
    · subst e; rw [setApp_same]; exact hf _ h
    · rw [setApp_other w y x f e]; exact h
  unfold step
  split
  · cases a with
    | activate y p how seen =>
      simp only [apply, grants_apps]
      refine on y _ fun b hb => Or.inl ?_
      simp only [turnOn]
      rcases hb with hb | ⟨hb, _⟩ <;> omega
    | deactivate y r =>
      refine on y _ fun b hb => ?_
      rcases hb with hb | ⟨hb, _⟩
      · exact Or.inl hb
      · exact Or.inr ⟨hb, by cases r <;> simp [turnOff]⟩
    | damage y =>
      refine on y _ fun b hb => ?_
      rcases hb with hb | ⟨hb, _⟩
      · exact Or.inl hb
      · exact Or.inr ⟨hb, by simp [broken]⟩
    | page y b => exact on y _ fun _ hb => hb
    | confirm l => simpa [apply, grant_apps] using h
    | revoke l => exact h
    | boot plan => simpa [apply, boots_apps] using h
  · exact h

theorem run_passed (as : List Act) (x : String) (g : Nat) : ∀ w, passed (w.apps x) g →
    passed ((run w as).apps x) g := by
  induction as with
  | nil => intro w h; exact h
  | cons a as ih => intro w h; exact ih _ (step_passed w a x g h)

theorem step_gen (w : World) (a : Act) (x : String) : (w.apps x).gen ≤ ((step w a).apps x).gen := by
  have on (y : String) (f : App → App) (hf : ∀ b, b.gen ≤ (f b).gen) :
      (w.apps x).gen ≤ ((setApp w y f).apps x).gen := by
    by_cases e : x = y
    · subst e; rw [setApp_same]; exact hf _
    · rw [setApp_other w y x f e]; exact Nat.le_refl _
  unfold step
  split
  · cases a with
    | activate y p how seen =>
      simp only [apply, grants_apps]
      exact on y _ fun b => by simp [turnOn]
    | deactivate y r => exact on y _ fun _ => Nat.le_refl _
    | damage y => exact on y _ fun _ => Nat.le_refl _
    | page y b => exact on y _ fun _ => Nat.le_refl _
    | confirm l => simp [apply, grant_apps]
    | revoke l => exact Nat.le_refl _
    | boot plan => simp [apply, boots_apps]
  · exact Nat.le_refl _

theorem run_gen (as : List Act) (x : String) : ∀ w, (w.apps x).gen ≤ ((run w as).apps x).gen := by
  induction as with
  | nil => intro w; exact Nat.le_refl _
  | cons a as ih => intro w; exact Nat.le_trans (step_gen w a x) (ih _)

-- R-34、D-93. 装成过一次以后，再过任意多步，恢复都不接替：停用、卸载、损坏、重启都不会让它重新算作没装过。
theorem installed_once_restores_quietly (w : World) (x : String) (p q : Pkg) (how : How) (as : List Act) :
    taken (run (step w (.activate x p how (taken w x p how))) as) x q .restore = [] := by
  have h : 0 < ((step w (.activate x p how (taken w x p how))).apps x).gen := by
    simp [step, judge, apply, grants_apps, setApp_same, turnOn]
  exact restore_takes_nothing _ x q (Nat.lt_of_lt_of_le h (run_gen as x _))

-- R-36. 任一边停用、卸载、升级或进入修复之后，受理在先的调用永远不再交付结果，
-- 重新启用、恢复、重新确认也一样。
theorem late_result_is_dropped (w : World) (as : List Act) (k : Call)
    (h : passed (w.apps k.consent.user) k.userGen ∨ passed (w.apps k.consent.provider) k.providerGen) :
    delivers (run w as) k = false := by
  cases hd : delivers (run w as) k
  · rfl
  · obtain ⟨_, hs, gu, gp⟩ := delivered_is_current _ _ hd
    rw [usable_iff] at hs
    obtain ⟨_, _, uu, upp⟩ := hs
    have clash : ∀ (x : String) (g : Nat), passed (w.apps x) g → ((run w as).apps x).gen = g →
        up ((run w as).apps x) = true → False := by
      intro x g hp hg hup
      simp only [up, Bool.and_eq_true, beq_iff_eq] at hup
      rcases run_passed as x g w hp with hl | ⟨_, hn⟩
      · omega
      · exact hn hup.1.1
    rcases h with h | h
    · exact (clash _ _ h gu uu).elim
    · exact (clash _ _ h gp upp).elim

theorem step_forgets (w : World) (a : Act) (c : Consent) (hn : c ∉ w.consents) (hs : c.serial < w.next) :
    c ∉ (step w a).consents ∧ c.serial < (step w a).next := by
  have one : ∀ (v : World) (l : Link), c ∉ v.consents → c.serial < v.next →
      c ∉ (grant v l).consents ∧ c.serial < (grant v l).next := by
    intro v l h1 h2
    unfold grant
    cases hm : mint v l with
    | none => exact ⟨h1, h2⟩
    | some n =>
      obtain ⟨_, _, _, ns, _⟩ := mint_fields v l n hm
      refine ⟨?_, Nat.lt_succ_of_lt h2⟩
      simp only [List.mem_append, List.mem_filter, List.mem_singleton, not_or]
      refine ⟨fun h => h1 h.1, fun e => ?_⟩
      rw [e, ns] at h2
      exact Nat.lt_irrefl _ h2
  unfold step
  split
  · cases a with
    | activate x p how seen =>
      simp only [apply]
      have : ∀ (ms : List Mark) (v : World), c ∉ v.consents → c.serial < v.next →
          c ∉ (ms.foldl (fun w m => grant w ⟨m.user, x, m.iface⟩) v).consents ∧
            c.serial < (ms.foldl (fun w m => grant w ⟨m.user, x, m.iface⟩) v).next := by
        intro ms
        induction ms with
        | nil => intro v h1 h2; exact ⟨h1, h2⟩
        | cons m ms ih => intro v h1 h2; exact ih _ (one v _ h1 h2).1 (one v _ h1 h2).2
      exact this seen _ hn hs
    | deactivate x r => exact ⟨hn, hs⟩
    | damage x => exact ⟨hn, hs⟩
    | page x on => exact ⟨hn, hs⟩
    | confirm l => exact one w l hn hs
    | revoke l => exact ⟨fun h => hn (List.mem_filter.mp h).1, hs⟩
    | boot plan =>
      simp only [apply]
      have : ∀ (ps : List Link) (v : World), c ∉ v.consents → c.serial < v.next →
          c ∉ (ps.foldl (fun w l => if fresh w l then grant w l else w) v).consents ∧
            c.serial < (ps.foldl (fun w l => if fresh w l then grant w l else w) v).next := by
        intro ps
        induction ps with
        | nil => intro v h1 h2; exact ⟨h1, h2⟩
        | cons l ps ih =>
          intro v h1 h2
          rw [List.foldl_cons]
          split
          · exact ih _ (one v l h1 h2).1 (one v l h1 h2).2
          · exact ih v h1 h2
      exact this plan w hn hs
  · exact ⟨hn, hs⟩

-- R-36. 撤回或换了提供方之后，经旧同意受理的调用不再交付；用户就同一对应用重新确认也不行。
theorem dropped_consent_never_delivers (as : List Act) : ∀ (w : World) (k : Call),
    k.consent ∉ w.consents → k.consent.serial < w.next → delivers (run w as) k = false := by
  induction as with
  | nil => intro w k h _; simp [run, delivers, h]
  | cons a as ih =>
    intro w k h1 h2
    obtain ⟨h1', h2'⟩ := step_forgets w a k.consent h1 h2
    exact ih (step w a) k h1' h2'

/-! ## 和依赖的分工（R-36、D-61 第三点） -/

-- 接线从不拦停用和卸载：拦不拦只看依赖（R-18）。
theorem wiring_never_blocks_stopping (w : World) (x : String) (r : Bool) :
    judge w (.deactivate x r) = .ok := rfl

-- 接线也不拦升级、启用和恢复，唯一会被退回的是接替清单已经变了的安装。
theorem wiring_only_refuses_stale_takeover (w : World) (x : String) (p : Pkg) (how : How) :
    judge w (.activate x p how (taken w x p how)) = .ok := by simp [judge]

/-! ## 反例：把作废写成第二次写入 -/

/-- 另一种写法：同意里不记修订，卸载时另外删掉同意。两次写入之间中断，同意就留了下来。 -/
def naiveLive (w : World) (c : Consent) : Bool :=
  ((w.apps c.user).uses c.iface).isSome &&
    (match (w.apps c.provider).offers c.iface with | some o => o.digest == c.digest | none => false)

def blank : App :=
  ⟨.absent, false, false, 0, 0, 0, [], fun _ => none, fun _ => none⟩

def reader : Pkg := ⟨1, [], fun _ => none, fun i => if i = "n" then some (false, [1]) else none, fun _ => false⟩
def notes : Pkg := ⟨2, [], fun i => if i = "n" then some 7 else none, fun _ => none, fun _ => false⟩

def wired : World :=
  run ⟨["r", "n"], ["n"], fun _ => blank, [], [], 0⟩
    [.activate "r" reader .install [], .activate "n" notes .install [], .page "r" true, .page "n" true,
     .confirm ⟨"r", "n", "n"⟩]

/-- 卸载后中断在删除同意之前，再重装同一份包。 -/
def reinstalled : World :=
  run wired [.deactivate "n" true, .activate "n" notes .reinstall [], .page "n" true]

-- D-8 的反例：只看声明在不在，重装之后旧同意又算有效；照 R-33 推出的作废不受中断影响。
theorem second_write_revives : (reinstalled.consents.map (naiveLive reinstalled) = [true]) ∧
    (wired.consents.map (status wired) = [.usable]) ∧
    (reinstalled.consents.map (status reinstalled) = [.void]) := by decide

/-! ## 调用方应用身份由宿主填入，不可伪造（R-36、#333） -/

/-- 跨应用接线派发通道：提供方页面或工作进程，两条路径由宿主以同一规则填入调用方身份。 -/
inductive Channel where
  | page | worker
  deriving DecidableEq, Repr

/-- 交给提供方的接线信封。`caller` 由 Longe 宿主按实际发起请求的应用身份填入。 -/
structure Dispatch where
  caller : String
  provider : String
  iface : String
  deriving DecidableEq, Repr

/-- R-36、#333. 经接线受理并派发给提供方的请求：
只有实际发起方 `requester` 与同意里的使用方 `c.user` 相同且接线当前可用时才受理；
无论调用方在输入中自报的 `claimedCaller` 是什么，也无论走页面还是工作进程通道，
交给提供方的 `caller` 永远由宿主填入为实际发起方 `requester`（即 `c.user`）。 -/
def dispatch (w : World) (c : Consent) (requester : String) (_claimedCaller : Option String) (_ch : Channel) :
    Option Dispatch :=
  if requester = c.user ∧ (begin w c).isSome then
    some ⟨requester, c.provider, c.iface⟩
  else none

-- R-36、#333. 交给提供方的调用方身份永远等于实际发起请求的应用身份，也等于同意里的使用方。
theorem dispatch_caller_is_requester (w : World) (c : Consent) (requester : String)
    (claimed : Option String) (ch : Channel) (d : Dispatch)
    (h : dispatch w c requester claimed ch = some d) :
    d.caller = requester ∧ d.caller = c.user ∧ d.provider = c.provider ∧ d.iface = c.iface := by
  unfold dispatch at h
  split at h
  · rename_i hcond
    simp only [Option.some.injEq] at h
    subst h
    exact ⟨rfl, hcond.1, rfl, rfl⟩
  · simp at h

-- R-36、#333. 调用方输入中自报任何身份都完全不影响派发结果，不能覆盖宿主填入的身份。
theorem dispatch_ignores_claimed_caller (w : World) (c : Consent) (requester : String)
    (claimed₁ claimed₂ : Option String) (ch : Channel) :
    dispatch w c requester claimed₁ ch = dispatch w c requester claimed₂ ch := rfl

-- R-36、#333. 页面与工作进程两条派发路径填出的调用方身份恒一致。
theorem dispatch_same_across_channels (w : World) (c : Consent) (requester : String)
    (claimed : Option String) :
    dispatch w c requester claimed .page = dispatch w c requester claimed .worker := rfl

-- R-36、#333. 实际发起方不是 `target` 时，无论自报什么身份，交给提供方的调用方永远不是 `target`（不能冒充他人）。
theorem dispatch_cannot_impersonate (w : World) (c : Consent) (requester target : String)
    (claimed : Option String) (ch : Channel) (d : Dispatch)
    (hne : requester ≠ target) (h : dispatch w c requester claimed ch = some d) :
    d.caller ≠ target := by
  have hc := (dispatch_caller_is_requester w c requester claimed ch d h).1
  rw [hc]
  exact hne

-- R-36、#333. 实际发起方与同意里的使用方不一致时，绝不受理派发。
theorem dispatch_rejects_wrong_requester (w : World) (c : Consent) (requester : String)
    (claimed : Option String) (ch : Channel) (hne : requester ≠ c.user) :
    dispatch w c requester claimed ch = none := by
  simp [dispatch, hne]

-- R-36、#333. 只有同意存在且当前可用时才会派发给提供方。
theorem dispatch_requires_usable (w : World) (c : Consent) (requester : String)
    (claimed : Option String) (ch : Channel) (d : Dispatch)
    (h : dispatch w c requester claimed ch = some d) :
    c ∈ w.consents ∧ status w c = .usable := by
  unfold dispatch at h
  split at h
  · rename_i hcond
    have hb := hcond.2
    unfold begin at hb
    split at hb
    · exact ‹c ∈ w.consents ∧ status w c = .usable›
    · simp at hb
  · simp at h

/-- 反例写法：若派发时采信调用方输入里自报的 `claimedCaller`，任意已接线应用都能冒充工作台或其他应用。 -/
def naiveDispatch (w : World) (c : Consent) (requester : String) (claimed : Option String) :
    Option Dispatch :=
  if requester = c.user ∧ (begin w c).isSome then
    some ⟨claimed.getD requester, c.provider, c.iface⟩
  else none

-- #333 反例：采信自报身份会让 `"r"` 冒充 `"workbench"`；宿主强制填入时，页面与工作进程两条路径交给提供方的永远是 `"r"`。
theorem claimed_caller_spoofs_naive :
    (wired.consents.map (fun c => (naiveDispatch wired c "r" (some "workbench")).map (·.caller)) = [some "workbench"]) ∧
    (wired.consents.map (fun c => (dispatch wired c "r" (some "workbench") .page).map (·.caller)) = [some "r"]) ∧
    (wired.consents.map (fun c => (dispatch wired c "r" (some "workbench") .worker).map (·.caller)) = [some "r"]) := by decide

end Formal.Wiring
