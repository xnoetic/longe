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
  networkFormed、loopbackOk   → AppNetworkPolicy.NetworkFormed、Admission.LoopbackAllowed（R-77：清单 `network` 字段与开发者模式回环例外）
  networkWidened、updateNetwork → AppNetworkPolicy.IsWidened、Admission.UpdateNetwork（R-78：升级变宽重确认）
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

/-! ## 联网目的地（R-77、R-78） -/

def isAsciiLower (c : Char) : Bool := 'a' ≤ c && c ≤ 'z'
def isAsciiDigit (c : Char) : Bool := '0' ≤ c && c ≤ '9'
def toLowerAscii (c : Char) : Char :=
  if 'A' ≤ c && c ≤ 'Z' then Char.ofNat (c.toNat + 32) else c
def isAsciiHex (c : Char) : Bool :=
  isAsciiDigit c || ('a' ≤ c && c ≤ 'f') || ('A' ≤ c && c ≤ 'F')

/-- R-77：目的地编号，1 至 64 位小写字母、数字、`-` 或 `_`，首尾为字母或数字。 -/
def validDestId (s : String) : Bool :=
  !s.isEmpty && decide (s.length ≤ 64) &&
  (isAsciiLower s.front || isAsciiDigit s.front) &&
  (isAsciiLower s.back || isAsciiDigit s.back) &&
  s.all (fun c => isAsciiLower c || isAsciiDigit c || c == '-' || c == '_')

def isHostLabel (s : String) : Bool :=
  !s.isEmpty && decide (s.length ≤ 63) && s.front != '-' && s.back != '-' &&
  s.all (fun c => isAsciiLower c || isAsciiDigit c || c == '-')

/-- R-77：规范 HTTPS 域名来源，不含通配、IP 字面量、用户信息、非默认端口、路径、查询与片段。 -/
def validHttpsOrigin (s : String) : Bool :=
  if !s.startsWith "https://" then false
  else
    let host := s.drop 8
    let labels := host.splitOn "."
    !host.isEmpty && decide (host.length ≤ 253) &&
    decide (2 ≤ labels.length) && labels.all isHostLabel &&
    match labels.getLast? with
    | some last => !(last.all isAsciiDigit) && last != "localhost"
    | none => false

def validPort (s : String) : Bool :=
  match parseNum s with
  | some n => decide (1 ≤ n && n ≤ 65535)
  | none => false

def loopbackAuthority (auth : String) : Bool :=
  if auth.startsWith "127.0.0.1:" then validPort (auth.drop 10)
  else if auth.startsWith "localhost:" then validPort (auth.drop 10)
  else if auth.startsWith "[::1]:" then validPort (auth.drop 6)
  else false

/-- R-77：开发者模式给假服务用的回环来源（带显式端口）。 -/
def isLoopbackOrigin (s : String) : Bool :=
  if s.startsWith "http://" then loopbackAuthority (s.drop 7)
  else if s.startsWith "https://" then loopbackAuthority (s.drop 8)
  else false

def validOrigin (s : String) : Bool := validHttpsOrigin s || isLoopbackOrigin s

def isForbiddenEscape (a b : Char) : Bool :=
  let lb := toLowerAscii b
  (a == '2' && (lb == 'f' || lb == 'e')) || (a == '5' && lb == 'c') || (a == '0' && b == '0')

def safePathChars : List Char → Bool
  | [] => true
  | '%' :: a :: b :: rest => isAsciiHex a && isAsciiHex b && !isForbiddenEscape a b && safePathChars rest
  | '%' :: _ => false
  | c :: rest =>
    c != '\\' && c != '?' && c != '#' && decide (0x21 ≤ c.toNat && c.toNat ≤ 0x7e) && safePathChars rest

def hasDoubleSlash : List Char → Bool
  | '/' :: '/' :: _ => true
  | _ :: rest => hasDoubleSlash rest
  | [] => false

/-- R-77、R-79：规范路径校验，拒绝 `..`、`.`、`//`、`\`、`%2f`/`%2F`、`%5c`/`%5C`、`%2e`/`%2E`、`%00`、`?`、`#` 与空白控制字符。 -/
def validPath (maxLen : Nat) (s : String) : Bool :=
  !s.isEmpty && decide (s.length ≤ maxLen) && s.front == '/' &&
  !hasDoubleSlash s.toList && safePathChars s.toList &&
  ((s.drop 1).splitOn "/").all (fun seg => seg != "." && seg != "..")

/-- R-77、R-78、R-79：按段边界核对路径前缀覆盖。 -/
def pathCovers (pref target : String) : Bool :=
  if pref == "/" then target.startsWith "/"
  else if pref.endsWith "/" then target.startsWith pref
  else target == pref || target.startsWith (pref ++ "/")

def allowedMethods : List String := ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD"]

/-- R-95：目的地中标为「要确认」的一条 `(path, methods)` 规则。 -/
structure ConfirmRule where
  path : String
  methods : List String
  deriving DecidableEq, Repr

def validConfirmSegment (seg : String) : Bool :=
  seg == "*" || (!seg.isEmpty && seg != "." && seg != ".." && !seg.contains '*')

/-- R-95：要确认的路径模式，允许单段通配 `*`，其余遵循与 `validPath` 相同的安全字符约束。 -/
def validConfirmPath (s : String) : Bool :=
  !s.isEmpty && decide (s.length ≤ 256) && s.front == '/' &&
  !hasDoubleSlash s.toList && safePathChars s.toList &&
  let body := s.drop 1
  let trimmed := if body.endsWith "/" then body.dropRight 1 else body
  trimmed.isEmpty || (trimmed.splitOn "/").all validConfirmSegment

def confirmSegs (s : String) : List String :=
  let body := s.drop 1
  let trimmed := if body.endsWith "/" then body.dropRight 1 else body
  if trimmed.isEmpty then [] else trimmed.splitOn "/"

def segsMatchPrefix : List String → List String → Bool
  | [], _ => true
  | _ :: _, [] => false
  | p :: ps, t :: ts => (p == "*" || p == t) && segsMatchPrefix ps ts

/-- R-95：按段边界核对路径模式匹配，模式中 `*` 匹配任意单个非空路径段。 -/
def confirmPathMatches (pattern target : String) : Bool :=
  segsMatchPrefix (confirmSegs pattern) (confirmSegs target)

def validConfirmRule (destPaths destMethods : List String) (r : ConfirmRule) : Bool :=
  validConfirmPath r.path &&
  !r.methods.isEmpty && decide r.methods.Nodup && r.methods.all (destMethods.contains ·) &&
  destPaths.any (fun dp => confirmPathMatches dp r.path)

def validConfirmNotice (ns : List String) : Bool :=
  decide (ns.length ≤ 8) && ns.all (fun s => !s.isEmpty && decide (s.length ≤ 200) &&
    !s.any (fun c => c.toNat < 0x20 || c.toNat == 0x7f))

def confirmRuleCoveredBy (oldR newR : ConfirmRule) : Bool :=
  oldR.methods.all (newR.methods.contains ·) && confirmPathMatches newR.path oldR.path

/-- R-77、R-95：清单 `network` 里的一项目的地声明，含可选 `requiresConfirmation` 与 `confirmNotice`。 -/
structure NetworkDest where
  id : String
  origin : String
  paths : List String
  methods : List String
  requiresConfirmation : List ConfirmRule := []
  confirmNotice : List String := []
  deriving DecidableEq, Repr

/-- R-95：判断目标路径与方法是否命中该目的地的「要确认」规则。 -/
def destRequiresConfirmation (d : NetworkDest) (path method : String) : Bool :=
  d.requiresConfirmation.any fun r =>
    r.methods.contains method && confirmPathMatches r.path path

def validDest (d : NetworkDest) : Bool :=
  validDestId d.id && validOrigin d.origin &&
  !d.paths.isEmpty && decide (d.paths.length ≤ 32) && decide d.paths.Nodup && d.paths.all (validPath 256) &&
  !d.methods.isEmpty && decide d.methods.Nodup && d.methods.all (allowedMethods.contains ·) &&
  decide (d.requiresConfirmation.length ≤ 16) &&
  decide (d.requiresConfirmation.map (·.path)).Nodup &&
  d.requiresConfirmation.all (validConfirmRule d.paths d.methods) &&
  validConfirmNotice d.confirmNotice

def networkFormed (ns : List NetworkDest) : Bool :=
  decide (ns.length ≤ 32) && decide (ns.map (·.id)).Nodup && ns.all validDest

/-- R-78、R-95：候选目的地完全被现版同一目的地覆盖（同一编号与来源、路径/方法未放宽，且现版任一要确认规则未被删去或收窄）。 -/
def destCoveredBy (oldD newD : NetworkDest) : Bool :=
  oldD.id == newD.id && oldD.origin == newD.origin &&
  newD.paths.all (fun np => oldD.paths.any (fun op => pathCovers op np)) &&
  newD.methods.all (oldD.methods.contains ·) &&
  oldD.requiresConfirmation.all (fun or => newD.requiresConfirmation.any (fun nr => confirmRuleCoveredBy or nr))

/-- R-78：升级后是否扩大了联网范围（新增目的地、换来源、放宽路径前缀或新增方法）。 -/
def networkWidened (current candidate : List NetworkDest) : Bool :=
  !(candidate.all fun newD => current.any fun oldD => destCoveredBy oldD newD)

/-! ## 远端账户槽位（R-82，D-118、D-119） -/

def isVisibleAsciiNoSpace (c : Char) : Bool := decide (0x21 ≤ c.toNat && c.toNat ≤ 0x7e)

/-- R-82、D-119：必填 `clientId`，1 至 128 个不含空白的可见 ASCII 字符。 -/
def validClientId (s : String) : Bool :=
  !s.isEmpty && decide (s.length ≤ 128) && s.all isVisibleAsciiNoSpace

/-- R-82：单条权限范围 `scope`，1 至 128 个不含空白的可见 ASCII 字符。 -/
def validScope (s : String) : Bool :=
  !s.isEmpty && decide (s.length ≤ 128) && s.all isVisibleAsciiNoSpace

/-- R-82：规范化后的清单 `accounts` 槽位声明（省略 `issuer`/`audience` 时均规范化为 `destination.origin`）。 -/
structure AccountSlot where
  id : String
  issuer : String
  clientId : String
  destination : String
  audience : String
  scopes : List String
  paths : List String
  methods : List String
  deriving DecidableEq, Repr

def validAccountSlot (net : List NetworkDest) (a : AccountSlot) : Bool :=
  validDestId a.id && validOrigin a.issuer && validClientId a.clientId &&
  !a.scopes.isEmpty && decide (a.scopes.length ≤ 32) && decide a.scopes.Nodup && a.scopes.all validScope &&
  !a.paths.isEmpty && decide (a.paths.length ≤ 32) && decide a.paths.Nodup && a.paths.all (validPath 256) &&
  !a.methods.isEmpty && decide a.methods.Nodup && a.methods.all (allowedMethods.contains ·) &&
  match net.find? (fun d => d.id == a.destination) with
  | none => false
  | some dest =>
    a.audience == dest.origin &&
    a.paths.all (fun p => dest.paths.any (fun dp => pathCovers dp p)) &&
    a.methods.all (dest.methods.contains ·)

def accountsFormed (net : List NetworkDest) (accs : List AccountSlot) : Bool :=
  decide (accs.length ≤ 16) && decide (accs.map (·.id)).Nodup && accs.all (validAccountSlot net)

/-- R-82、D-119：候选账户槽位完全被现版同一槽位覆盖（同一 id/issuer/clientId/destination/audience，且范围/路径/方法均未放宽）。 -/
def accountCoveredBy (oldA newA : AccountSlot) : Bool :=
  oldA.id == newA.id && oldA.issuer == newA.issuer && oldA.clientId == newA.clientId &&
  oldA.destination == newA.destination && oldA.audience == newA.audience &&
  newA.scopes.all (oldA.scopes.contains ·) &&
  newA.paths.all (fun np => oldA.paths.any (fun op => pathCovers op np)) &&
  newA.methods.all (oldA.methods.contains ·)

/-- R-82、D-119：升级或同版本重装是否改动或扩大了账户槽位（含变更 `clientId`、`issuer`、`destination`、`audience` 或放宽范围/路径/方法）。 -/
def accountsWidened (current candidate : List AccountSlot) : Bool :=
  !(candidate.all fun newA => current.any fun oldA => accountCoveredBy oldA newA)

/-- 签名验证的结果：随附的信任根、本机开发密钥、都不是。 -/
inductive Signer where
  | bundled | localKey | unknown
  deriving DecidableEq, Repr

/-- 本机 Longe 的事实（R-11）：开发者模式、登记的试验接口、支持的契约版本、登记的 `longe.` 接口、
开发者模式逐个允许的回环来源。不看其他应用。 -/
structure HostFacts where
  mode : Bool
  registered : List String
  contracts : List Contract
  interfaces : List String := []
  loopbackOrigins : List String := []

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
  /-- R-77. 清单 `network` 声明的目的地列表。 -/
  network : List NetworkDest := []
  /-- R-82. 清单 `accounts` 声明的远端账户槽位列表（规范化后）。 -/
  accounts : List AccountSlot := []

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
  | permission | experimental | worker | networkLoopback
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
  | .networkLoopback => "NETWORK_LOOPBACK_NOT_ALLOWED"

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

/-- R-77、R-82。回环来源只允许本机开发密钥包在开发者模式打开且该来源已逐个允许时通过。 -/
def loopbackOriginOk (h : HostFacts) (signer : Signer) (origin : String) : Bool :=
  !isLoopbackOrigin origin || (h.mode && signer == .localKey && h.loopbackOrigins.contains origin)

/-- R-77、R-82。联网目的地与账户槽位身份提供方的回环来源均须满足回环例外约束。 -/
def loopbackOk (h : HostFacts) (p : Facts) : Bool :=
  p.network.all (fun d => loopbackOriginOk h p.signer d.origin) &&
  p.accounts.all (fun a => loopbackOriginOk h p.signer a.issuer)

/-- 各字段写法都对，含三个接口字段（R-29）、`network` 字段（R-77）与 `accounts` 字段（R-82）。 -/
def written (p : Facts) : Bool :=
  p.fields && formed p && networkFormed p.network && accountsFormed p.network p.accounts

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

/-- R-11：依次检查外层、签名、中段、试验接口、工作进程与回环目的地，答复第一项不过的原因。 -/
def inspect (h : HostFacts) (p : Facts) : Verdict :=
  if !p.envelope then .reject .badPackage
  else if !trusted h p.signer then .reject .badSignature
  else match formalCheck h.contracts h.interfaces p with
    | .reject r => .reject r
    | .accept c =>
      if !experimentalOk h p.experimental then .reject .experimental
      else if !workerOk p then .reject .worker
      else if loopbackOk h p then .accept c else .reject .networkLoopback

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

/-- R-78：带联网变宽重确认的升级或同版本重装判定。联网范围变宽且未显式重确认时答复 `NETWORK_RECONFIRM`，旧版本不变。 -/
def updateNetwork (h : HostFacts) (current : Contract) (curNet : List NetworkDest)
    (p : Facts) (networkReconfirmed : Bool) : UpdateVerdict :=
  match update h current p with
  | .reject code => .reject code
  | .accept c =>
    if networkWidened curNet p.network && !networkReconfirmed then .reject "NETWORK_RECONFIRM"
    else .accept c

/-- R-82、D-119：带账户槽位变更/变宽重确认的升级或同版本重装判定。改动任一槽位（含 `clientId`）或放宽范围且未显式重确认时答复 `ACCOUNT_RECONFIRM`。 -/
def updateAccounts (h : HostFacts) (current : Contract) (curNet : List NetworkDest)
    (curAccs : List AccountSlot) (p : Facts) (networkReconfirmed accountReconfirmed : Bool) : UpdateVerdict :=
  match updateNetwork h current curNet p networkReconfirmed with
  | .reject code => .reject code
  | .accept c =>
    if accountsWidened curAccs p.accounts && !accountReconfirmed then .reject "ACCOUNT_RECONFIRM"
    else .accept c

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
      experimentalOk h p.experimental = true ∧ workerOk p = true ∧ loopbackOk h p = true := by
  unfold inspect
  cases he : p.envelope <;> simp
  cases ht : trusted h p.signer <;> simp
  cases hm : formalCheck h.contracts h.interfaces p with
  | reject r => simp
  | accept c' =>
    cases hx : experimentalOk h p.experimental <;> cases hw : workerOk p <;> cases hl : loopbackOk h p <;> simp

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
  obtain ⟨he, ht, hm, hx, hw, hl⟩ := (accepted_iff _ p c).mp e
  apply (accepted_iff _ p c).mpr
  refine ⟨he, ?_, hm, ?_, hw, ?_⟩
  · cases hs : p.signer <;> simp_all [trusted]
  · simp_all [experimentalOk]
  · simp only [loopbackOk, loopbackOriginOk, Bool.and_eq_true, List.all_eq_true] at hl ⊢
    constructor
    · intro d hd
      have := hl.1 d hd
      cases hlb : isLoopbackOrigin d.origin <;> simp_all
    · intro a ha
      have := hl.2 a ha
      cases hlb : isLoopbackOrigin a.issuer <;> simp_all

-- R-22. 模式关闭时因其他原因被拒的包，打开后仍以同一原因被拒：只放宽受信签名者和试验接口
-- （第三项同版本重装在 DeveloperMode 里；回环例外只给本机开发密钥，模式关闭时先被签名拒绝）。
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
        · have hxt : experimentalOk { h with mode := true } p.experimental = true := by
            simp_all [experimentalOk]
          have hlb : loopbackOk { h with mode := true } p = loopbackOk { h with mode := false } p := by
            have hne : (Signer.bundled == Signer.localKey) = false := rfl
            simp [loopbackOk, loopbackOriginOk, hsg, hne]
          simp [hxt, workerOk, hsg, hlb]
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
  refine ⟨hf.1.1.2, ?_, ?_⟩
  · intro i hi
    have := hf.1.1.2
    simp only [formed, Bool.and_eq_true, List.all_eq_true] at this
    simpa using this.2 i hi
  · intro i hi hr
    have := ha.2
    simp only [known, List.all_eq_true] at this
    simpa [hr] using this i hi

-- R-29. 封闭准入不放宽：去掉三个接口字段后不能准入的包，写上它们也不能准入，推出的契约版本也不变。
theorem interfaces_relax_nothing (h : HostFacts) (p : Facts) (c : Contract) (e : inspect h p = .accept c) :
    inspect h { p with provides := [], consumes := [], supersedes := [] } = .accept c := by
  obtain ⟨he, ht, hm, hx, hw, hl⟩ := (accepted_iff h p c).mp e
  obtain ⟨hd, ho, ⟨r, hr, hf, hs⟩, ha⟩ := (formalCheck_accept _ _ p c).mp hm
  simp only [written, permitted, Bool.and_eq_true] at hf ha
  refine (accepted_iff h _ c).mpr ⟨he, ht, (formalCheck_accept _ _ _ c).mpr ⟨hd, ho, ⟨r, hr, ?_, hs⟩, ?_⟩, hx, hw, hl⟩
  · simp [written, formed, hf.1.1.1, hf.1.2, hf.2]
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
  · rintro ⟨he, ht, hm, hx, hk, hl⟩
    exact ⟨⟨he, ht, hm, hx, rfl, hl⟩, by simpa [workerOk, hw] using hk⟩
  · rintro ⟨⟨he, ht, hm, hx, -, hl⟩, hs⟩
    exact ⟨he, ht, hm, hx, by simp [workerOk, hs], hl⟩

-- R-37. 带工作进程的包能不能准入，与开发者模式是否打开无关。没有列试验接口时才这样说，那一项另由 R-22 管。
theorem worker_ignores_mode (h : HostFacts) (a b : Bool) (p : Facts) (c : Contract) (hw : p.worker = true)
    (hx : p.experimental = []) (e : inspect { h with mode := a } p = .accept c) :
    inspect { h with mode := b } p = .accept c := by
  obtain ⟨he, _, hm, _, hk, hl⟩ := (accepted_iff _ p c).mp e
  have hs : p.signer = .bundled := by simpa [workerOk, hw] using hk
  exact (accepted_iff _ p c).mpr ⟨he, by simp [trusted, hs], hm, by simp [experimentalOk, hx], hk, by simpa [loopbackOk, loopbackOriginOk, hs] using hl⟩

-- R-37. 不带工作进程的包，判定和原来一样。
theorem without_worker_unchanged (h : HostFacts) (p : Facts) (hw : p.worker = false) :
    inspect h p = match (if !p.envelope then Verdict.reject .badPackage
      else if !trusted h p.signer then .reject .badSignature else formalCheck h.contracts h.interfaces p) with
      | .reject r => .reject r
      | .accept c => if !experimentalOk h p.experimental then .reject .experimental
          else if loopbackOk h p then .accept c else .reject .networkLoopback := by
  unfold inspect
  cases he : p.envelope <;> simp
  cases ht : trusted h p.signer <;> simp
  cases hm : formalCheck h.contracts h.interfaces p with
  | reject r => simp
  | accept c => cases hx : experimentalOk h p.experimental <;> cases hl : loopbackOk h p <;> simp [workerOk, hw]

-- R-24、R-37. 打包不会签出带工作进程的包。
theorem pack_never_worker (h : HostFacts) (who : Actor) (folder : Facts) (c : Contract) (hw : folder.worker = true) :
    pack h who folder ≠ .signed c := by
  intro e
  have hk := ((accepted_iff h _ c).mp (packed_passes_install h who folder c e)).2.2.2.2.1
  simp [workerOk, signedBy, hw] at hk

theorem pack_rejects_what_install_rejects (h : HostFacts) (folder : Facts) (r : Reason)
    (hm : h.mode = true) (e : inspect h (signedBy folder) = .reject r) :
    pack h .owner folder = .rejected r := by
  simp [pack, hm, e]

-- R-77. 准入的包，清单 `network` 字段写法必然规范。
theorem accepted_network_formed (h : HostFacts) (p : Facts) (c : Contract) (e : inspect h p = .accept c) :
    networkFormed p.network = true := by
  obtain ⟨_, _, ⟨_, _, hf, _⟩, _⟩ := (formalCheck_accept _ _ p c).mp ((accepted_iff h p c).mp e).2.2.1
  simp only [written, Bool.and_eq_true] at hf
  exact hf.1.2

-- R-77. 随附信任根签名的包声明任何回环目的地，无论开发者模式和白名单怎样，一律不准入。
theorem bundled_never_loopback (h : HostFacts) (p : Facts) (c : Contract) (d : NetworkDest)
    (hs : p.signer = .bundled) (hd : d ∈ p.network) (hlb : isLoopbackOrigin d.origin = true) :
    inspect h p ≠ .accept c := by
  intro e
  have hl := ((accepted_iff h p c).mp e).2.2.2.2.2
  simp only [loopbackOk, loopbackOriginOk, Bool.and_eq_true, List.all_eq_true] at hl
  have hcheck := hl.1 d hd
  simp [hlb, hs] at hcheck

-- R-77. 回环目的地能准入，必须同时满足开发者模式打开、本机开发密钥签名且来源在逐个允许清单里。
theorem loopback_requires_dev_local_allowlist (h : HostFacts) (p : Facts) (c : Contract) (d : NetworkDest)
    (e : inspect h p = .accept c) (hd : d ∈ p.network) (hlb : isLoopbackOrigin d.origin = true) :
    h.mode = true ∧ p.signer = .localKey ∧ d.origin ∈ h.loopbackOrigins := by
  have hl := ((accepted_iff h p c).mp e).2.2.2.2.2
  simp only [loopbackOk, loopbackOriginOk, Bool.and_eq_true, List.all_eq_true] at hl
  have hcheck := hl.1 d hd
  simp only [hlb, Bool.not_true, Bool.false_or, Bool.and_eq_true, beq_iff_eq, List.contains_eq_mem, decide_eq_true_eq] at hcheck
  exact ⟨hcheck.1.1, hcheck.1.2, hcheck.2⟩

-- R-78. 升级时联网范围变宽且未经显式重确认，一律答复 `NETWORK_RECONFIRM`，绝不生效。
theorem widened_network_requires_reconfirm (h : HostFacts) (current : Contract) (curNet : List NetworkDest)
    (p : Facts) (c : Contract) (hw : networkWidened curNet p.network = true) :
    updateNetwork h current curNet p false ≠ .accept c := by
  unfold updateNetwork
  cases hu : update h current p with
  | reject _ => simp
  | accept _ => simp [hw]

-- R-78. 未变宽（保持或收窄）时，升级不需要额外联网重确认，与原 `update` 判定一致。
theorem unwidened_network_no_reconfirm (h : HostFacts) (current : Contract) (curNet : List NetworkDest)
    (p : Facts) (hw : networkWidened curNet p.network = false) :
    updateNetwork h current curNet p false = update h current p := by
  unfold updateNetwork
  cases update h current p <;> simp [hw]

-- R-78. 候选新增一个现版不存在的 `(id, origin)` 目的地，必判定为变宽。
theorem added_dest_is_widened (curNet candNet : List NetworkDest) (d : NetworkDest)
    (hd : d ∈ candNet) (hnone : ∀ oldD ∈ curNet, oldD.id ≠ d.id ∨ oldD.origin ≠ d.origin) :
    networkWidened curNet candNet = true := by
  unfold networkWidened
  cases hall : candNet.all (fun newD => curNet.any (fun oldD => destCoveredBy oldD newD))
  · rfl
  · exfalso
    have hcov := (List.all_eq_true.mp hall) d hd
    obtain ⟨oldD, hold, hmatch⟩ := List.any_eq_true.mp hcov
    simp only [destCoveredBy, Bool.and_eq_true, beq_iff_eq] at hmatch
    cases hnone oldD hold with
    | inl hid => exact hid hmatch.1.1.1.1
    | inr horig => exact horig hmatch.1.1.1.2

-- R-78. 候选对某目的地放宽了方法（加入现版不存在的方法），必判定为变宽。
theorem added_method_is_widened (curNet candNet : List NetworkDest) (d : NetworkDest) (m : String)
    (hd : d ∈ candNet) (hm : m ∈ d.methods)
    (hnone : ∀ oldD ∈ curNet, oldD.id = d.id → oldD.origin = d.origin → m ∉ oldD.methods) :
    networkWidened curNet candNet = true := by
  unfold networkWidened
  cases hall : candNet.all (fun newD => curNet.any (fun oldD => destCoveredBy oldD newD))
  · rfl
  · exfalso
    have hcov := (List.all_eq_true.mp hall) d hd
    obtain ⟨oldD, hold, hmatch⟩ := List.any_eq_true.mp hcov
    simp only [destCoveredBy, Bool.and_eq_true, beq_iff_eq] at hmatch
    have hmem : m ∈ oldD.methods := by
      have hm' := (List.all_eq_true.mp hmatch.1.2) m hm
      simpa [List.contains_eq_mem] using hm'
    exact hnone oldD hold hmatch.1.1.1.1 hmatch.1.1.1.2 hmem

-- R-78. 候选对某目的地放宽了路径前缀（现版同目的地无任一前缀覆盖它），必判定为变宽。
theorem widened_path_is_widened (curNet candNet : List NetworkDest) (d : NetworkDest) (np : String)
    (hd : d ∈ candNet) (hnp : np ∈ d.paths)
    (hnone : ∀ oldD ∈ curNet, oldD.id = d.id → oldD.origin = d.origin → ∀ op ∈ oldD.paths, pathCovers op np = false) :
    networkWidened curNet candNet = true := by
  unfold networkWidened
  cases hall : candNet.all (fun newD => curNet.any (fun oldD => destCoveredBy oldD newD))
  · rfl
  · exfalso
    have hcov := (List.all_eq_true.mp hall) d hd
    obtain ⟨oldD, hold, hmatch⟩ := List.any_eq_true.mp hcov
    simp only [destCoveredBy, Bool.and_eq_true, beq_iff_eq] at hmatch
    have hp := (List.all_eq_true.mp hmatch.1.1.2) np hnp
    obtain ⟨op, hop, hpc⟩ := List.any_eq_true.mp hp
    have hf := hnone oldD hold hmatch.1.1.1.1 hmatch.1.1.1.2 op hop
    simp [hf] at hpc

-- R-95. 准入的包中，每项目的地的 `requiresConfirmation` 规则均合法且落在声明路径与方法子集内。
theorem accepted_confirm_rules_valid (h : HostFacts) (p : Facts) (c : Contract) (d : NetworkDest) (r : ConfirmRule)
    (e : inspect h p = .accept c) (hd : d ∈ p.network) (hr : r ∈ d.requiresConfirmation) :
    validConfirmRule d.paths d.methods r = true ∧ validConfirmNotice d.confirmNotice = true := by
  have hnet := accepted_network_formed h p c e
  simp only [networkFormed, Bool.and_eq_true, List.all_eq_true] at hnet
  have hdok := hnet.2 d hd
  simp only [validDest, Bool.and_eq_true, List.all_eq_true] at hdok
  exact ⟨hdok.1.2 r hr, hdok.2⟩

-- R-95. 升级删去或收窄现版任一 `requiresConfirmation` 规则，必判定为联网范围变宽并要求重确认。
theorem weakened_confirm_rule_is_widened (curNet candNet : List NetworkDest) (d : NetworkDest)
    (hd : d ∈ candNet)
    (hweak : ∀ oldD ∈ curNet, oldD.id = d.id → oldD.origin = d.origin →
      ∃ or ∈ oldD.requiresConfirmation, ∀ nr ∈ d.requiresConfirmation, confirmRuleCoveredBy or nr = false) :
    networkWidened curNet candNet = true := by
  unfold networkWidened
  cases hall : candNet.all (fun newD => curNet.any (fun oldD => destCoveredBy oldD newD))
  · rfl
  · exfalso
    have hcov := (List.all_eq_true.mp hall) d hd
    obtain ⟨oldD, hold, hmatch⟩ := List.any_eq_true.mp hcov
    simp only [destCoveredBy, Bool.and_eq_true, beq_iff_eq] at hmatch
    obtain ⟨or, hor, huncov⟩ := hweak oldD hold hmatch.1.1.1.1 hmatch.1.1.1.2
    have hok := (List.all_eq_true.mp hmatch.2) or hor
    obtain ⟨nr, hnr, hcr⟩ := List.any_eq_true.mp hok
    have hf := huncov nr hnr
    simp [hf] at hcr

-- R-82. 准入的包，清单 `accounts` 字段写法必然规范。
theorem accepted_accounts_formed (h : HostFacts) (p : Facts) (c : Contract) (e : inspect h p = .accept c) :
    accountsFormed p.network p.accounts = true := by
  obtain ⟨_, _, ⟨_, _, hf, _⟩, _⟩ := (formalCheck_accept _ _ p c).mp ((accepted_iff h p c).mp e).2.2.1
  simp only [written, Bool.and_eq_true] at hf
  exact hf.2

-- R-82. 准入的包中，每个账户槽位的受众必然等于所引用联网目的地的来源。
theorem accepted_account_audience_matches_dest (h : HostFacts) (p : Facts) (c : Contract) (a : AccountSlot)
    (e : inspect h p = .accept c) (ha : a ∈ p.accounts) :
    ∃ d ∈ p.network, d.id = a.destination ∧ a.audience = d.origin := by
  have hform := accepted_accounts_formed h p c e
  simp only [accountsFormed, Bool.and_eq_true, List.all_eq_true] at hform
  have hvalid := hform.2 a ha
  unfold validAccountSlot at hvalid
  simp only [Bool.and_eq_true] at hvalid
  have hmatch := hvalid.2
  cases hf : p.network.find? (fun d => d.id == a.destination) with
  | none => simp [hf] at hmatch
  | some dest =>
    simp only [hf, Bool.and_eq_true, beq_iff_eq] at hmatch
    have hmem := List.mem_of_find?_eq_some hf
    have hid : dest.id = a.destination := by
      have := List.find?_some hf
      simpa using this
    exact ⟨dest, hmem, hid, hmatch.1.1⟩

-- R-82. 随附信任根签名的包在账户槽位声明回环身份提供方，无论开发者模式和白名单怎样，一律不准入。
theorem bundled_never_account_loopback (h : HostFacts) (p : Facts) (c : Contract) (a : AccountSlot)
    (hs : p.signer = .bundled) (ha : a ∈ p.accounts) (hlb : isLoopbackOrigin a.issuer = true) :
    inspect h p ≠ .accept c := by
  intro e
  have hl := ((accepted_iff h p c).mp e).2.2.2.2.2
  simp only [loopbackOk, loopbackOriginOk, Bool.and_eq_true, List.all_eq_true] at hl
  have hcheck := hl.2 a ha
  simp [hlb, hs] at hcheck

-- R-82. 账户槽位回环身份提供方能准入，必须同时满足开发者模式开、本机开发密钥签名且来源在逐个允许清单里。
theorem account_loopback_requires_dev_local_allowlist (h : HostFacts) (p : Facts) (c : Contract) (a : AccountSlot)
    (e : inspect h p = .accept c) (ha : a ∈ p.accounts) (hlb : isLoopbackOrigin a.issuer = true) :
    h.mode = true ∧ p.signer = .localKey ∧ a.issuer ∈ h.loopbackOrigins := by
  have hl := ((accepted_iff h p c).mp e).2.2.2.2.2
  simp only [loopbackOk, loopbackOriginOk, Bool.and_eq_true, List.all_eq_true] at hl
  have hcheck := hl.2 a ha
  simp only [hlb, Bool.not_true, Bool.false_or, Bool.and_eq_true, beq_iff_eq, List.contains_eq_mem, decide_eq_true_eq] at hcheck
  exact ⟨hcheck.1.1, hcheck.1.2, hcheck.2⟩

-- R-82、D-119. 升级时账户范围变宽或变更 `clientId` 且未经显式重确认，一律答复 `ACCOUNT_RECONFIRM`，绝不生效。
theorem widened_accounts_requires_reconfirm (h : HostFacts) (current : Contract) (curNet : List NetworkDest)
    (curAccs : List AccountSlot) (p : Facts) (c : Contract) (netReconf : Bool)
    (hw : accountsWidened curAccs p.accounts = true) :
    updateAccounts h current curNet curAccs p netReconf false ≠ .accept c := by
  unfold updateAccounts
  cases updateNetwork h current curNet p netReconf with
  | reject _ => simp
  | accept _ => simp [hw]

-- R-82. 账户槽位未变宽时，升级不需要额外账户重确认，与 `updateNetwork` 判定一致。
theorem unwidened_accounts_no_reconfirm (h : HostFacts) (current : Contract) (curNet : List NetworkDest)
    (curAccs : List AccountSlot) (p : Facts) (netReconf : Bool)
    (hw : accountsWidened curAccs p.accounts = false) :
    updateAccounts h current curNet curAccs p netReconf false = updateNetwork h current curNet p netReconf := by
  unfold updateAccounts
  cases updateNetwork h current curNet p netReconf <;> simp [hw]

-- R-82、D-119. 升级改动 `clientId`（现版同槽位编号下不存在相同 `clientId`），必判定为账户范围变宽。
theorem changed_clientId_is_widened (curAccs candAccs : List AccountSlot) (a : AccountSlot)
    (ha : a ∈ candAccs) (hnone : ∀ oldA ∈ curAccs, oldA.id = a.id → oldA.clientId ≠ a.clientId) :
    accountsWidened curAccs candAccs = true := by
  unfold accountsWidened
  cases hall : candAccs.all (fun newA => curAccs.any (fun oldA => accountCoveredBy oldA newA))
  · rfl
  · exfalso
    have hcov := (List.all_eq_true.mp hall) a ha
    obtain ⟨oldA, hold, hmatch⟩ := List.any_eq_true.mp hcov
    simp only [accountCoveredBy, Bool.and_eq_true, beq_iff_eq] at hmatch
    exact hnone oldA hold hmatch.1.1.1.1.1.1.1 hmatch.1.1.1.1.1.2

-- R-82. 候选对某槽位新增现版未包含的权限范围 `scope`，必判定为变宽。
theorem added_account_scope_is_widened (curAccs candAccs : List AccountSlot) (a : AccountSlot) (sc : String)
    (ha : a ∈ candAccs) (hsc : sc ∈ a.scopes)
    (hnone : ∀ oldA ∈ curAccs, oldA.id = a.id → oldA.issuer = a.issuer → oldA.clientId = a.clientId → sc ∉ oldA.scopes) :
    accountsWidened curAccs candAccs = true := by
  unfold accountsWidened
  cases hall : candAccs.all (fun newA => curAccs.any (fun oldA => accountCoveredBy oldA newA))
  · rfl
  · exfalso
    have hcov := (List.all_eq_true.mp hall) a ha
    obtain ⟨oldA, hold, hmatch⟩ := List.any_eq_true.mp hcov
    simp only [accountCoveredBy, Bool.and_eq_true, beq_iff_eq] at hmatch
    have hmem : sc ∈ oldA.scopes := by
      have hs' := (List.all_eq_true.mp hmatch.1.1.2) sc hsc
      simpa [List.contains_eq_mem] using hs'
    exact hnone oldA hold hmatch.1.1.1.1.1.1.1 hmatch.1.1.1.1.1.1.2 hmatch.1.1.1.1.1.2 hmem

end Formal.Admission
