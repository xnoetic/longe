/-
Longe Host · M4 清单准入：R-11～R-15、R-22、R-24、R-29、R-37 的单包判定。先于实现写成，照语义包写。

实现到模型的映射表（实现名在 `host/Longe.Core/Admission.cs`）：
  Ver、Ver.lt                → ContractVersion、ContractVersion.CompareTo
  parseVer、parseRange        → VersionRange.Parse 的语法部分
  contractRange、depRange     → VersionRange.ParseContract、VersionRange.ParseDependency
  Range.has                  → VersionRange.Contains
  select                     → Admission.Select（本机契约版本登记表上取范围内的那一项）
  allowed                    → Admission.Allowed（契约版本的封闭能力集合）
  listed                     → Admission.Listed（不支持的声明按固定次序列出）
  interfaceName、reserved     → Interfaces.Named、Interfaces.Reserved（接口名的写法，`longe.` 前缀）
  formed、known               → Admission.Formed、Admission.Known（三个接口字段的写法，本机登记过的接口）
  trusted、experimentalOk     → Admission.Trusted、Admission.ExperimentalAllowed
  workerOk                   → Admission.WorkerAllowed（R-37：带工作进程的只能由 Longe 签名）
  inspect                    → Admission.Inspect（预检、提交、试运行、启动复核、启用、随附目录和打包共用）
  sameData、update            → Admission.SameData、Admission.Update（升级、恢复不改数据版本）
  reinstall                  → Admission.Reinstall（卸载后重装，D-74 第二点）
  pack                       → Admission.Pack（受信界面打包与调试版 `lg pack`）

方向前提（模型成立靠这些，不在模型里的路径另行测试）：
  * 外层信封、签名校验、JSON 严格解析、六类声明的识别和过时字段的识别在实现里按字节做；
    这里只取它们的结果：`envelope`、`signer`、`declarations`、`outdated`、`fields`。
    `fields` 含字段集合、重复、类型、依赖写法（R-16）和不能依赖自己，都答复 BAD_PACKAGE。
    三个接口字段里除接口名以外的写法（结构、范围、只接一个还是可以接多个）也算在 `fields` 里。
    `worker` 字段的写法（R-37）同样算在 `fields` 里，这里只取写了没有。程序归档本身在随附目录里核对。
  * 版本三段各不超过九位十进制数字，与清单 `version` 字段现有的整数上限一致；更长的写法按字段不符拒绝。
  * 本机支持的契约版本登记表每个主版本至多一项，且形如 X.0.0（`selection_unique` 的前提）。
  * 应用的能力在 1.0.0 下取原 api 1 的读写集合，在 2.0.0 下取原 api 2 的版本化服务集合（R-14 末句）。
  * 零写入（拒绝时不建目录、不留回执）、入口一致（各入口调用同一个 `inspect`）、
    两个打包入口共用同一把本机开发密钥，在实现的集成测试里核对。
-/
namespace Formal.Admission

/-- 三段版本号，逐段按数值比较（R-14）。 -/
structure Ver where
  major : Nat
  minor : Nat
  patch : Nat
  deriving DecidableEq, Repr

def Ver.lt (a b : Ver) : Bool :=
  decide (a.major < b.major) ||
    (decide (a.major = b.major) &&
      (decide (a.minor < b.minor) || (decide (a.minor = b.minor) && decide (a.patch < b.patch))))

/-- 下一个主版本 `X+1.0.0`。 -/
def Ver.nextMajor (v : Ver) : Ver := ⟨v.major + 1, 0, 0⟩

def Ver.render (v : Ver) : String := s!"{v.major}.{v.minor}.{v.patch}"

/-- `>=下界 <上界`：下界 ≤ v < 上界。 -/
structure Range where
  lo : Ver
  hi : Ver
  deriving DecidableEq, Repr

def Range.has (r : Range) (v : Ver) : Bool := !(v.lt r.lo) && v.lt r.hi

/-- R-14：契约版本范围有上界、下界小于上界，且不跨主版本。 -/
def Range.contractShape (r : Range) : Bool := r.lo.lt r.hi && !(r.lo.nextMajor.lt r.hi)

/-- R-16：依赖的版本范围有上界、下界小于上界，可以跨主版本。 -/
def Range.depShape (r : Range) : Bool := r.lo.lt r.hi

def Range.render (r : Range) : String := s!">={r.lo.render} <{r.hi.render}"

/-- 一段：非空、只含 ASCII 数字、不超过九位、没有前导零。 -/
def parseNum (s : String) : Option Nat :=
  if s.isEmpty || s.length > 9 || !(s.all Char.isDigit) || (s.length > 1 && s.front == '0') then none
  else s.toNat?

def parseVer (s : String) : Option Ver :=
  match s.splitOn "." with
  | [a, b, c] =>
    match parseNum a, parseNum b, parseNum c with
    | some x, some y, some z => some ⟨x, y, z⟩
    | _, _, _ => none
  | _ => none

/-- 只认 `>=下界 <上界`，中间一个空格。只写下界、多段比较、`^`、`~` 都解析不出。 -/
def parseRange (s : String) : Option Range :=
  match s.splitOn " " with
  | [l, h] =>
    if l.startsWith ">=" && h.startsWith "<" then
      match parseVer (l.drop 2), parseVer (h.drop 1) with
      | some lo, some hi => some ⟨lo, hi⟩
      | _, _ => none
    else none
  | _ => none

def contractRange (s : String) : Option Range := (parseRange s).filter Range.contractShape

def depRange (s : String) : Option Range := (parseRange s).filter Range.depShape

/-- 本机支持的一个契约版本和由它推出的数据版本。 -/
structure Contract where
  version : Ver
  data : Nat
  deriving DecidableEq, Repr

/-- R-14：现有两组登记为 1.0.0（原 api 1、data 1）和 2.0.0（原 api 2、data 2）。 -/
def registry : List Contract := [⟨⟨1, 0, 0⟩, 1⟩, ⟨⟨2, 0, 0⟩, 2⟩]

/-- 范围内的本机支持契约版本。 -/
def select (contracts : List Contract) (r : Range) : Option Contract :=
  contracts.find? fun c => r.has c.version

def serviceNames : List String := ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"]

/-- R-14：能力只能取该契约版本的封闭集合，不重复。 -/
def allowed (v : Ver) (caps : List String) : Bool :=
  caps.eraseDups.length == caps.length &&
  if v = ⟨1, 0, 0⟩ then
    decide (caps.length ≤ 2) && caps.all (fun c => c == "data.read" || c == "data.write")
  else if v = ⟨2, 0, 0⟩ then
    decide (0 < caps.length) && decide (caps.length ≤ 5) && caps.contains "sessions@1" &&
      caps.all (serviceNames.contains ·) &&
      (!caps.contains "documents@1" || (caps.contains "materials@1" && caps.contains "agent@1")) &&
      (!caps.contains "models@1" || caps.contains "agent@1")
  else false

/-- R-12：六类不支持的声明，次序固定。 -/
inductive Decl where
  | patches | replaces | assembly | sensors | blueprints | themes
  deriving DecidableEq, Repr

def declOrder : List Decl := [.patches, .replaces, .assembly, .sensors, .blueprints, .themes]

def Decl.name : Decl → String
  | .patches => "patches"
  | .replaces => "replaces"
  | .assembly => "assembly"
  | .sensors => "sensorPresets"
  | .blueprints => "blueprintTemplates"
  | .themes => "themes"

/-- 答复里逐项列出包里出现的声明，按固定次序，不重复。 -/
def listed (present : List Decl) : List Decl := declOrder.filter (present.contains ·)

/-- 接口名里的一段：非空，只含小写字母、数字和连字符，首尾不是连字符。与包 ID 的一段写法相同。 -/
def label (s : String) : Bool :=
  !s.isEmpty && s.front != '-' && s.back != '-' && s.all fun c => c.isLower || c.isDigit || c == '-'

/-- R-29。`<前缀>.<名字>@<主版本>`。前缀是起名的应用的包 ID（至少两段）或 `longe`，
主版本是不带前导零的正整数。 -/
def interfaceName (s : String) : Bool :=
  decide (s.length ≤ 160) &&
  match s.splitOn "@" with
  | [path, major] =>
    let labels := path.splitOn "."
    labels.all label &&
      (decide (3 ≤ labels.length) || (labels.length == 2 && labels.head? == some "longe")) &&
      (match parseNum major with | some n => decide (0 < n) | none => false)
  | _ => false

/-- R-29。`longe.` 开头的接口由 Longe 起名，只认本机登记过的。 -/
def reserved (s : String) : Bool := s.startsWith "longe."

/-- 签名验证的结果：随附的信任根、本机开发密钥、都不是。 -/
inductive Signer where
  | bundled | localKey | unknown
  deriving DecidableEq, Repr

/-- 本机 Longe 的事实（R-11）：开发者模式、登记的试验接口、支持的契约版本、登记的 `longe.` 接口。
不看其他应用。 -/
structure HostFacts where
  mode : Bool
  registered : List String
  contracts : List Contract
  interfaces : List String := []

/-- 从包字节得出的事实。 -/
structure Facts where
  envelope : Bool
  signer : Signer
  declarations : List Decl
  outdated : Bool
  fields : Bool
  contract : String
  capabilities : List String
  experimental : List String
  provides : List String := []
  consumes : List String := []
  supersedes : List String := []
  /-- R-37. 清单写了 `worker`，也就是带工作进程。 -/
  worker : Bool := false

/-- R-29。三个接口字段的写法：接口名都对，同一字段里不重复，接替的只能是自己开放的。 -/
def formed (p : Facts) : Bool :=
  p.provides.all interfaceName && p.consumes.all interfaceName && p.supersedes.all interfaceName &&
  decide p.provides.Nodup && decide p.consumes.Nodup && decide p.supersedes.Nodup &&
  p.supersedes.all (p.provides.contains ·)

/-- R-29。写到的 `longe.` 接口都登记过。接替的都在开放的里面，不用另查。 -/
def known (interfaces : List String) (p : Facts) : Bool :=
  (p.provides ++ p.consumes).all fun i => !reserved i || interfaces.contains i

inductive Reason where
  | badPackage | badSignature | unsupported (kinds : List Decl) | outdated | incompatible
  | permission | experimental | worker
  deriving DecidableEq, Repr

def Reason.code : Reason → String
  | .badPackage => "BAD_PACKAGE"
  | .badSignature => "BAD_SIGNATURE"
  | .unsupported _ => "UNSUPPORTED_DECLARATION"
  | .outdated => "OUTDATED_MANIFEST"
  | .incompatible => "INCOMPATIBLE"
  | .permission => "UNSUPPORTED_PERMISSION"
  | .experimental => "UNSUPPORTED_PERMISSION"
  | .worker => "WORKER_NOT_ALLOWED"

inductive Verdict where
  | accept (c : Contract)
  | reject (r : Reason)
  deriving DecidableEq, Repr

/-- R-22：本机开发密钥只在开发者模式打开时受信。 -/
def trusted (h : HostFacts) : Signer → Bool
  | .bundled => true
  | .localKey => h.mode
  | .unknown => false

/-- R-22：`experimental` 只在开发者模式打开时可以列登记过的试验接口。 -/
def experimentalOk (h : HostFacts) (xs : List String) : Bool :=
  xs.isEmpty || (h.mode && xs.all (h.registered.contains ·))

/-- R-37。带工作进程的包，签名者必须是随附目录的信任根。不看开发者模式。 -/
def workerOk (p : Facts) : Bool := !p.worker || p.signer == .bundled

/-- 各字段写法都对，含三个接口字段（R-29）。 -/
def written (p : Facts) : Bool := p.fields && formed p

/-- 能力在契约版本的封闭集合里，写到的 `longe.` 接口都登记过。 -/
def permitted (v : Ver) (interfaces : List String) (p : Facts) : Bool :=
  allowed v p.capabilities && known interfaces p

/-- R-11 的中段：不支持的声明、写法、契约版本范围、字段、能力和接口。不看开发者模式，也不看试验接口。 -/
def formalCheck (contracts : List Contract) (interfaces : List String) (p : Facts) : Verdict :=
  if !p.declarations.isEmpty then .reject (.unsupported (listed p.declarations))
  else if p.outdated then .reject .outdated
  else match contractRange p.contract with
    | none => .reject .badPackage
    | some r =>
      if !written p then .reject .badPackage
      else match select contracts r with
        | none => .reject .incompatible
        | some c => if permitted c.version interfaces p then .accept c else .reject .permission

/-- R-11：依次检查外层、签名、中段、试验接口和工作进程，答复第一项不过的原因。 -/
def inspect (h : HostFacts) (p : Facts) : Verdict :=
  if !p.envelope then .reject .badPackage
  else if !trusted h p.signer then .reject .badSignature
  else match formalCheck h.contracts h.interfaces p with
    | .reject r => .reject r
    | .accept c =>
      if !experimentalOk h p.experimental then .reject .experimental
      else if workerOk p then .accept c else .reject .worker

/-- R-15：升级或恢复前后由契约版本推出的数据版本相同。 -/
def sameData (current candidate : Contract) : Bool := current.data == candidate.data

inductive UpdateVerdict where
  | accept (c : Contract)
  | reject (code : String)
  deriving DecidableEq, Repr

/-- 升级或恢复：候选包先过准入，再比数据版本。 -/
def update (h : HostFacts) (current : Contract) (p : Facts) : UpdateVerdict :=
  match inspect h p with
  | .reject r => .reject r.code
  | .accept c => if sameData current c then .accept c else .reject "DATA_VERSION_CHANGED"

/-- R-15、D-74 第二点：卸载后重装。`retained` 是留下的内容的数据版本：卸载时记下的，或能从留下的
记录确定的（实现里认的是卸载前在用的那份包的摘要）；确定不了为 `none`。`saved` 说明保存过内容。
数据版本已知时和升级一样必须相同；不知道又保存过内容时按不相同处理；没有保存过内容的不受限制。 -/
def reinstall (h : HostFacts) (retained : Option Nat) (saved : Bool) (p : Facts) : UpdateVerdict :=
  match inspect h p with
  | .reject r => .reject r.code
  | .accept c =>
    match retained with
    | some d => if d == c.data then .accept c else .reject "DATA_VERSION_CHANGED"
    | none => if saved then .reject "DATA_VERSION_CHANGED" else .accept c

/-- 能发起打包的只有应用管理里的本机用户。 -/
inductive Actor where
  | owner | agent | executor | appPage
  deriving DecidableEq, Repr

inductive PackResult where
  | signed (c : Contract)
  | rejected (r : Reason)
  | refused
  deriving DecidableEq, Repr

/-- 打包签出的包：外层是 Longe 安装包，签名者是本机开发密钥。 -/
def signedBy (folder : Facts) : Facts := { folder with envelope := true, signer := .localKey }

/-- R-24：模式打开时由本机用户发起，按同一判定，签名者视为本机开发密钥；不过就不签。 -/
def pack (h : HostFacts) (who : Actor) (folder : Facts) : PackResult :=
  if who != .owner || !h.mode then .refused
  else match inspect h (signedBy folder) with
    | .accept c => .signed c
    | .reject r => .rejected r

/-! ## 性质 -/

/-- 中段通过当且仅当它的各项都通过。 -/
theorem formalCheck_accept (contracts : List Contract) (interfaces : List String) (p : Facts) (c : Contract) :
    formalCheck contracts interfaces p = .accept c ↔
      p.declarations = [] ∧ p.outdated = false ∧
      (∃ r, contractRange p.contract = some r ∧ written p = true ∧ select contracts r = some c) ∧
      permitted c.version interfaces p = true := by
  unfold formalCheck
  constructor
  · intro e
    cases hd : p.declarations with
    | cons _ _ => simp [hd] at e
    | nil =>
      cases ho : p.outdated <;> simp [hd, ho] at e
      cases hr : contractRange p.contract with
      | none => simp [hr] at e
      | some r =>
        cases hf : written p <;> simp [hr, hf] at e
        cases hs : select contracts r with
        | none => simp [hs] at e
        | some c' =>
          cases ha : permitted c'.version interfaces p <;> simp [hs, ha] at e
          subst e
          exact ⟨rfl, rfl, ⟨r, rfl, rfl, hs⟩, ha⟩
  · rintro ⟨hd, ho, ⟨r, hr, hf, hs⟩, ha⟩
    simp [hd, ho, hr, hf, hs, ha]

-- R-11. 准入当且仅当各项都通过。
theorem accepted_iff (h : HostFacts) (p : Facts) (c : Contract) :
    inspect h p = .accept c ↔
      p.envelope = true ∧ trusted h p.signer = true ∧ formalCheck h.contracts h.interfaces p = .accept c ∧
      experimentalOk h p.experimental = true ∧ workerOk p = true := by
  unfold inspect
  cases he : p.envelope <;> simp
  cases ht : trusted h p.signer <;> simp
  cases hm : formalCheck h.contracts h.interfaces p with
  | reject r => simp
  | accept c' =>
    cases hx : experimentalOk h p.experimental <;> cases hw : workerOk p <;> simp

-- R-12. 签名可信、含不支持声明的包，不论还有什么问题，都答复不支持的声明，逐项列出。
theorem declarations_dominate (h : HostFacts) (p : Facts)
    (he : p.envelope = true) (ht : trusted h p.signer = true) (hd : p.declarations ≠ []) :
    inspect h p = .reject (.unsupported (listed p.declarations)) := by
  have hm : formalCheck h.contracts h.interfaces p = .reject (.unsupported (listed p.declarations)) := by
    unfold formalCheck
    cases hds : p.declarations with
    | nil => exact absurd hds hd
    | cons _ _ => simp
  simp [inspect, he, ht, hm]

-- R-12. 含任一类声明的包，在任何开发者模式状态下都不能准入。
theorem declarations_never_accepted (h : HostFacts) (p : Facts) (c : Contract)
    (hd : p.declarations ≠ []) : inspect h p ≠ .accept c := by
  intro e
  exact hd ((formalCheck_accept _ _ p c).mp ((accepted_iff h p c).mp e).2.2.1).1

-- R-12. 答复列出的恰好是包里出现的那几类，按固定次序。
theorem listed_exact (present : List Decl) (k : Decl) : k ∈ listed present ↔ k ∈ present := by
  unfold listed
  cases k <;> simp [declOrder, List.mem_filter]

theorem listed_in_order (present : List Decl) : (listed present).Sublist declOrder :=
  List.filter_sublist

/-- 中段与开发者模式、登记的试验接口都无关。 -/
theorem formalCheck_ignores_mode (h : HostFacts) (m : Bool) (xs : List String) (p : Facts) :
    formalCheck { h with mode := m, registered := xs }.contracts { h with mode := m, registered := xs }.interfaces p =
      formalCheck h.contracts h.interfaces p := rfl

-- R-22. 开发者模式只放宽，不收紧：模式关闭时准入的包，打开后照样准入，推出同一契约版本。
theorem mode_monotone (h : HostFacts) (p : Facts) (c : Contract)
    (e : inspect { h with mode := false } p = .accept c) :
    inspect { h with mode := true } p = .accept c := by
  obtain ⟨he, ht, hm, hx, hw⟩ := (accepted_iff _ p c).mp e
  apply (accepted_iff _ p c).mpr
  refine ⟨he, ?_, hm, ?_, hw⟩
  · cases hs : p.signer <;> simp_all [trusted]
  · simp_all [experimentalOk]

-- R-22. 模式关闭时因其他原因被拒的包，打开后仍以同一原因被拒：只放宽受信签名者和试验接口
-- （第三项同版本重装在 DeveloperMode 里）。
theorem mode_relaxes_only_signer_and_experimental (h : HostFacts) (p : Facts) (r : Reason)
    (e : inspect { h with mode := false } p = .reject r)
    (hs : r ≠ .badSignature) (hx : r ≠ .experimental) :
    inspect { h with mode := true } p = .reject r := by
  revert e
  unfold inspect
  cases he : p.envelope
  · simp
  · cases hsg : p.signer
    all_goals
      simp only [trusted, Bool.not_true, Bool.not_false, Bool.false_eq_true, ↓reduceIte]
    · cases hm : formalCheck h.contracts h.interfaces p with
      | reject r' => simp
      | accept c =>
        simp only
        cases hxo : experimentalOk { h with mode := false } p.experimental
        · simp; intro e; exact absurd e.symm hx
        · have : experimentalOk { h with mode := true } p.experimental = true := by
            simp_all [experimentalOk]
          simp [this, workerOk, hsg]
    · intro e; simp at e; exact absurd e.symm hs
    · intro e; exact e

-- R-22. 模式关闭时本机开发密钥签的包不受信，答复 BAD_SIGNATURE，不往下解析。
theorem closed_mode_rejects_local_key (h : HostFacts) (p : Facts)
    (he : p.envelope = true) (hs : p.signer = .localKey) :
    inspect { h with mode := false } p = .reject .badSignature := by
  simp [inspect, he, hs, trusted]

-- R-22、R-23. 模式关闭时准入的包既不靠本机开发密钥，也不列试验接口：
-- 这样启用的应用都不是靠开发者模式安装的。
theorem closed_mode_accepts_only_formal (h : HostFacts) (p : Facts) (c : Contract)
    (hm : h.mode = false) (e : inspect h p = .accept c) :
    p.signer ≠ .localKey ∧ p.experimental = [] := by
  obtain ⟨_, ht, _, hx, _⟩ := (accepted_iff h p c).mp e
  constructor
  · intro hs; simp [hs, trusted, hm] at ht
  · simp [experimentalOk, hm] at hx; exact hx

-- R-29. 准入的包，三个接口字段写法都对，接替的都是自己开放的，写到的 `longe.` 接口都登记过。
theorem accepted_interfaces (h : HostFacts) (p : Facts) (c : Contract) (e : inspect h p = .accept c) :
    formed p = true ∧ (∀ i ∈ p.supersedes, i ∈ p.provides) ∧
      ∀ i ∈ p.provides ++ p.consumes, reserved i = true → i ∈ h.interfaces := by
  obtain ⟨_, _, ⟨r, _, hf, _⟩, ha⟩ := (formalCheck_accept _ _ p c).mp ((accepted_iff h p c).mp e).2.2.1
  simp only [written, permitted, Bool.and_eq_true] at hf ha
  refine ⟨hf.2, ?_, ?_⟩
  · intro i hi
    have := hf.2
    simp only [formed, Bool.and_eq_true, List.all_eq_true] at this
    simpa using this.2 i hi
  · intro i hi hr
    have := ha.2
    simp only [known, List.all_eq_true] at this
    simpa [hr] using this i hi

-- R-29. 封闭准入不放宽：去掉三个接口字段后不能准入的包，写上它们也不能准入，推出的契约版本也不变。
theorem interfaces_relax_nothing (h : HostFacts) (p : Facts) (c : Contract) (e : inspect h p = .accept c) :
    inspect h { p with provides := [], consumes := [], supersedes := [] } = .accept c := by
  obtain ⟨he, ht, hm, hx⟩ := (accepted_iff h p c).mp e
  obtain ⟨hd, ho, ⟨r, hr, hf, hs⟩, ha⟩ := (formalCheck_accept _ _ p c).mp hm
  simp only [written, permitted, Bool.and_eq_true] at hf ha
  refine (accepted_iff h _ c).mpr ⟨he, ht, (formalCheck_accept _ _ _ c).mpr ⟨hd, ho, ⟨r, hr, ?_, hs⟩, ?_⟩, hx⟩
  · simp [written, formed, hf.1]
  · simp [permitted, known, ha.1]

/-- 两个版本都在范围里时主版本相同。 -/
theorem lt_major_le (a b : Ver) (e : a.lt b = true) : a.major ≤ b.major := by
  simp [Ver.lt] at e
  omega

-- R-14. 契约版本范围不跨主版本：范围里的版本与下界同一主版本。
theorem contract_range_one_major (r : Range) (v : Ver)
    (hr : r.contractShape = true) (hv : r.has v = true) : v.major = r.lo.major := by
  simp only [Range.contractShape, Range.has, Bool.and_eq_true, Bool.not_eq_true'] at hr hv
  obtain ⟨_, hnext⟩ := hr
  obtain ⟨hlo, hhi⟩ := hv
  simp [Ver.lt, Ver.nextMajor] at hnext hlo hhi
  omega

-- R-14. 落在范围内的支持版本至多一个：登记表每个主版本至多一项时，推出的接口和数据版本唯一。
theorem selection_unique (contracts : List Contract) (r : Range) (a b : Contract)
    (unique : ∀ x ∈ contracts, ∀ y ∈ contracts, x.version.major = y.version.major → x = y)
    (hr : r.contractShape = true) (ha : a ∈ contracts) (hb : b ∈ contracts)
    (ina : r.has a.version = true) (inb : r.has b.version = true) : a = b :=
  unique a ha b hb ((contract_range_one_major r _ hr ina).trans (contract_range_one_major r _ hr inb).symm)

-- R-14. 跨主版本的范围不被接受。
theorem crossing_range_rejected (r : Range) (h : r.lo.nextMajor.lt r.hi = true) :
    r.contractShape = false := by
  simp [Range.contractShape, h]

-- R-15. 升级或恢复生效时，在用版本推出的数据版本与之前相同。
theorem update_keeps_data (h : HostFacts) (current : Contract) (p : Facts) (c : Contract)
    (e : update h current p = .accept c) : c.data = current.data := by
  unfold update at e
  cases hi : inspect h p with
  | reject r => simp [hi] at e
  | accept c' =>
    cases hs : sameData current c'
    · simp [hi, hs] at e
    · simp [hi, hs] at e
      subst e
      simp [sameData] at hs
      exact hs.symm

-- R-15、D-74 第二点。卸载后重装生效时，在用版本推出的数据版本与记下的相同。
theorem reinstall_keeps_data (h : HostFacts) (d : Nat) (saved : Bool) (p : Facts) (c : Contract)
    (e : reinstall h (some d) saved p = .accept c) : c.data = d := by
  unfold reinstall at e
  cases hi : inspect h p with
  | reject r => simp [hi] at e
  | accept c' =>
    by_cases hd : d = c'.data
    · simp [hi, hd] at e
      subst e
      exact hd.symm
    · simp [hi, hd] at e

-- R-15、D-74 第二点。数据版本不明又保存过内容时，重装不生效。
theorem reinstall_unknown_saved_refused (h : HostFacts) (p : Facts) (c : Contract) :
    reinstall h none true p ≠ .accept c := by
  unfold reinstall
  cases inspect h p <;> simp

-- R-15、D-74 第二点。数据版本已知时，卸载后重装与升级的判定相同。
theorem reinstall_known_is_update (h : HostFacts) (current : Contract) (saved : Bool) (p : Facts) :
    reinstall h (some current.data) saved p = update h current p := by
  unfold reinstall update sameData
  cases inspect h p with
  | reject r => rfl
  | accept c => by_cases hd : current.data = c.data <;> simp [hd]

-- R-24. 签出的包都能通过安装时的同一判定，推出同一契约版本。
theorem packed_passes_install (h : HostFacts) (who : Actor) (folder : Facts) (c : Contract)
    (e : pack h who folder = .signed c) : inspect h (signedBy folder) = .accept c := by
  unfold pack at e
  cases hw : (who != .owner || !h.mode) <;> simp_all
  cases hi : inspect h (signedBy folder) <;> simp_all

-- R-24. 没有本机用户在模式打开时发起，不会签出任何包；判定不过也不签。
theorem pack_needs_owner_and_mode (h : HostFacts) (who : Actor) (folder : Facts) (c : Contract)
    (e : pack h who folder = .signed c) : who = .owner ∧ h.mode = true := by
  unfold pack at e
  cases hw : who <;> cases hm : h.mode <;> simp_all

-- R-37. 带工作进程的包能准入，当且仅当其余各项都过，而且签名者是随附目录的信任根。
theorem worker_accepted_iff (h : HostFacts) (p : Facts) (c : Contract) (hw : p.worker = true) :
    inspect h p = .accept c ↔ inspect h { p with worker := false } = .accept c ∧ p.signer = .bundled := by
  rw [accepted_iff, accepted_iff]
  constructor
  · rintro ⟨he, ht, hm, hx, hk⟩
    exact ⟨⟨he, ht, hm, hx, rfl⟩, by simpa [workerOk, hw] using hk⟩
  · rintro ⟨⟨he, ht, hm, hx, -⟩, hs⟩
    exact ⟨he, ht, hm, hx, by simp [workerOk, hs]⟩

-- R-37. 带工作进程的包能不能准入，与开发者模式是否打开无关。没有列试验接口时才这样说，那一项另由 R-22 管。
theorem worker_ignores_mode (h : HostFacts) (a b : Bool) (p : Facts) (c : Contract) (hw : p.worker = true)
    (hx : p.experimental = []) (e : inspect { h with mode := a } p = .accept c) :
    inspect { h with mode := b } p = .accept c := by
  obtain ⟨he, _, hm, _, hk⟩ := (accepted_iff _ p c).mp e
  have hs : p.signer = .bundled := by simpa [workerOk, hw] using hk
  exact (accepted_iff _ p c).mpr ⟨he, by simp [trusted, hs], hm, by simp [experimentalOk, hx], hk⟩

-- R-37. 不带工作进程的包，判定和原来一样。
theorem without_worker_unchanged (h : HostFacts) (p : Facts) (hw : p.worker = false) :
    inspect h p = match (if !p.envelope then Verdict.reject .badPackage
      else if !trusted h p.signer then .reject .badSignature else formalCheck h.contracts h.interfaces p) with
      | .reject r => .reject r
      | .accept c => if experimentalOk h p.experimental then .accept c else .reject .experimental := by
  unfold inspect
  cases he : p.envelope <;> simp
  cases ht : trusted h p.signer <;> simp
  cases hm : formalCheck h.contracts h.interfaces p with
  | reject r => simp
  | accept c => cases hx : experimentalOk h p.experimental <;> simp [workerOk, hw]

-- R-24、R-37. 打包不会签出带工作进程的包。
theorem pack_never_worker (h : HostFacts) (who : Actor) (folder : Facts) (c : Contract) (hw : folder.worker = true) :
    pack h who folder ≠ .signed c := by
  intro e
  have hk := ((accepted_iff h _ c).mp (packed_passes_install h who folder c e)).2.2.2.2
  simp [workerOk, signedBy, hw] at hk

theorem pack_rejects_what_install_rejects (h : HostFacts) (folder : Facts) (r : Reason)
    (hm : h.mode = true) (e : inspect h (signedBy folder) = .reject r) :
    pack h .owner folder = .rejected r := by
  simp [pack, hm, e]

end Formal.Admission
