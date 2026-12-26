import Formal.Admission
import Formal.VectorKit

/-!
准入模型的向量。期望值都由 `Formal.Admission` 算出，不手写。

* `range`：契约版本范围和依赖版本范围的写法（R-14、R-16）；
* `select`：本机支持的契约版本登记表上取范围内的那一项，含以后不再支持某个版本的登记表；
* `caps`：契约版本的封闭能力集合；
* `interface`：接口名的写法和 `longe.` 前缀（R-29）；
* `inspect`：完整的单包判定，依次覆盖每一项拒绝、它们之间的次序、开发者模式的放宽，以及带工作进程的包（R-37）；
* `update`：升级、恢复不改数据版本（R-15）；
* `pack`：打包的发起者、开关和同一判定（R-24）。
-/
namespace Formal.Admission

def objJson (fields : List (String × String)) : String :=
  "{" ++ String.intercalate "," (fields.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def strs (xs : List String) : String := listJson strJson xs

def contractText (c : Contract) : String := s!"{c.version.render}/{c.data}"

def contractsJson (cs : List Contract) : String := strs (cs.map contractText)

def signerName : Signer → String
  | .bundled => "bundled"
  | .localKey => "local"
  | .unknown => "unknown"

def declNames (ds : List Decl) : List String := ds.map Decl.name

def reasonText : Reason → String
  | .unsupported kinds => "UNSUPPORTED_DECLARATION:" ++ String.intercalate "," (declNames kinds)
  | r => r.code

def verdictText : Verdict → String
  | .accept c => "accept:" ++ c.version.render
  | .reject r => reasonText r

def rangeText : Option Range → String
  | some r => r.render
  | none => "invalid"

/-! ## 写法 -/

def rangeSamples : List String :=
  [ ">=1.0.0 <2.0.0", ">=1.2.3 <2.0.0", ">=2.0.0 <3.0.0", ">=0.0.0 <0.0.1", ">=1.0.0 <1.0.1",
    ">=1.2.3 <2.0.1", ">=1.0.0 <3.0.0", ">=1.0.0 <1.0.0", ">=2.0.0 <1.0.0", ">=1.0.1 <1.0.0",
    ">=1.0.0", "<2.0.0", "^1.0.0", "~1.2.0", "1.0.0", "", ">=1.0.0 <2.0.0 <3.0.0",
    ">=1.0.0  <2.0.0", " >=1.0.0 <2.0.0", ">=1.0.0 <2.0.0 ", ">=1.0.0\t<2.0.0", "<2.0.0 >=1.0.0",
    ">=01.0.0 <2.0.0", ">=1.00.0 <2.0.0", ">=1.0.0 <2.0.00", ">=1.0 <2.0.0", ">=1.0.0.0 <2.0.0",
    ">=-1.0.0 <2.0.0", ">=1.0.0 <=2.0.0", "> =1.0.0 <2.0.0", ">=1.0.0-beta <2.0.0",
    ">=1.0.0 <2.0.0+build", ">=1.0.0 <2.0.0-rc.1", ">=１.0.0 <2.0.0", ">=1.0.0 <2.x.0",
    ">=999999999.0.0 <999999999.1.0", ">=1000000000.0.0 <1000000001.0.0", ">=1.0.0 <2.0.0x",
    ">=a.0.0 <2.0.0", ">=1..0 <2.0.0" ]

def rangeVectors : List String :=
  rangeSamples.zipIdx.flatMap fun (text, i) =>
    [ vec "range" s!"contract-{i}" [("text", strJson text), ("kind", strJson "contract")]
        (strJson (rangeText (contractRange text))),
      vec "range" s!"dependency-{i}" [("text", strJson text), ("kind", strJson "dependency")]
        (strJson (rangeText (depRange text))) ]

/-! ## 契约版本 -/

/-- 以后的 Longe 不再支持 1.0.0 时的登记表，用来核对启动复核同样不过（R-14 末句）。 -/
def withoutFirst : List Contract := [⟨⟨2, 0, 0⟩, 2⟩]

/-- 假设的登记表：1.0.0 与 2.0.0 推出同一数据版本，用来核对 R-15 比的是数据版本，不是主版本。 -/
def sharedData : List Contract := [⟨⟨1, 0, 0⟩, 1⟩, ⟨⟨2, 0, 0⟩, 1⟩]

def registries : List (String × List Contract) :=
  [("current", registry), ("without-1", withoutFirst), ("shared-data", sharedData)]

def selectSamples : List String :=
  [">=1.0.0 <2.0.0", ">=1.0.0 <1.5.0", ">=0.9.0 <1.0.1", ">=0.1.0 <1.0.0", ">=2.0.0 <3.0.0",
   ">=2.0.0 <2.0.1", ">=2.0.1 <3.0.0", ">=3.0.0 <4.0.0", ">=0.0.0 <0.0.1"]

def selectVectors : List String :=
  registries.flatMap fun (rname, cs) =>
    selectSamples.zipIdx.map fun (text, i) =>
      let out := match contractRange text with
        | some r => match select cs r with
          | some c => c.version.render
          | none => "none"
        | none => "invalid"
      vec "select" s!"{rname}-{i}" [("text", strJson text), ("contracts", contractsJson cs)] (strJson out)

/-! ## 能力 -/

def subsets {α : Type} : List α → List (List α)
  | [] => [[]]
  | x :: xs => let rest := subsets xs; rest ++ rest.map (x :: ·)

def capSamples (v : Ver) : List (List String) :=
  if v = ⟨1, 0, 0⟩ then
    subsets ["data.read", "data.write"] ++
      [["data.read", "data.read"], ["sessions@1"], ["data.read", "data.write", "data.read"], ["data.delete"]]
  else
    subsets serviceNames ++
      [["sessions@1", "sessions@1"], ["sessions@1", "data.read"], ["sessions@1", "agent@2"],
       ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1", "agent@1"]]

def capVersions : List Ver := [⟨1, 0, 0⟩, ⟨2, 0, 0⟩, ⟨3, 0, 0⟩]

def capVectors : List String :=
  capVersions.flatMap fun v =>
    (capSamples v).zipIdx.map fun (caps, i) =>
      vec "caps" s!"{v.render}-{i}" [("version", strJson v.render), ("capabilities", strs caps)]
        (boolJson (allowed v caps))

/-! ## 接口名（R-29） -/

def interfaceSamples : List String :=
  [ "dev.longe.notes.read@1", "dev.longe.notes.read@12", "a.b.c@1", "dev.longe.notes-2.read-all@1",
    "longe.files@1", "longe.models.catalog@1", "longe-x.notes.read@1", "longer.notes.read@1",
    "notes.read@1", "read@1", "longe@1", "dev.longe.notes.read", "dev.longe.notes.read@", "@1", "",
    "dev.longe.notes.read@0", "dev.longe.notes.read@01", "dev.longe.notes.read@-1", "dev.longe.notes.read@1.0",
    "dev.longe.notes.read@v1", "dev.longe.notes.read@1@2", "dev.longe.notes.read@1000000000",
    "Dev.longe.notes.read@1", "dev..notes.read@1", ".dev.notes.read@1", "dev.notes.read.@1", "dev.-notes.read@1",
    "dev.notes-.read@1", "dev.notes_x.read@1", "dev.longe.笔记@1", "dev.longe.notes.read @1", " dev.longe.notes.read@1",
    "".pushn 'a' 152 ++ ".bcd.e@1", "".pushn 'a' 153 ++ ".bcd.e@1" ]

def interfaceVectors : List String :=
  interfaceSamples.zipIdx.map fun (text, i) =>
    vec "interface" s!"name-{i}" [("text", strJson text)]
      (strJson (if !interfaceName text then "invalid" else if reserved text then "reserved" else "named"))

/-! ## 单包判定 -/

def factsJson (h : HostFacts) (p : Facts) : List (String × String) :=
  [("envelope", boolJson p.envelope), ("signer", strJson (signerName p.signer)),
   ("declarations", strs (declNames p.declarations)), ("outdated", boolJson p.outdated),
   ("fields", boolJson p.fields), ("contract", strJson p.contract),
   ("capabilities", strs p.capabilities), ("experimental", strs p.experimental),
   ("provides", strs p.provides), ("consumes", strs p.consumes), ("supersedes", strs p.supersedes),
   ("worker", boolJson p.worker),
   ("mode", boolJson h.mode), ("registered", strs h.registered), ("contracts", contractsJson h.contracts),
   ("interfaces", strs h.interfaces)]

def baseline : Facts :=
  { envelope := true, signer := .bundled, declarations := [], outdated := false, fields := true,
    contract := ">=1.0.0 <2.0.0", capabilities := ["data.read", "data.write"], experimental := [] }

def v2 : Facts :=
  { baseline with contract := ">=2.0.0 <3.0.0", capabilities := ["sessions@1", "agent@1"] }

/-- 内容变体：每一项拒绝，以及几项同时不过时的次序。 -/
def contentVariants : List (String × Facts) :=
  [ ("ok-1", baseline), ("ok-2", v2),
    ("assembly", { baseline with declarations := [.assembly] }),
    ("declarations-order", { baseline with declarations := [.themes, .assembly, .patches], outdated := true }),
    ("declarations-before-fields",
      { v2 with declarations := [.sensors, .replaces, .blueprints], fields := false, contract := "^1.0.0" }),
    ("outdated", { baseline with outdated := true }),
    ("outdated-before-range", { baseline with outdated := true, contract := ">=3.0.0 <4.0.0" }),
    ("fields", { baseline with fields := false }),
    ("contract-syntax", { baseline with contract := ">=1.0.0" }),
    ("contract-crossing", { baseline with contract := ">=1.0.0 <3.0.0" }),
    ("incompatible", { baseline with contract := ">=3.0.0 <4.0.0" }),
    ("syntax-before-incompatible", { baseline with contract := ">=3.0.0 <4.0.0", fields := false }),
    ("caps-1", { baseline with capabilities := ["sessions@1"] }),
    ("caps-2", { v2 with capabilities := ["agent@1"] }),
    ("incompatible-before-caps", { baseline with contract := ">=3.0.0 <4.0.0", capabilities := ["x"] }) ]

/-- 三个接口字段（R-29），连同本机登记过的 `longe.` 接口。 -/
def interfaceVariants : List (String × List String × Facts) :=
  let read := "dev.longe.notes.read@1"
  let files := "longe.files@1"
  [ ("provides", [], { baseline with provides := [read] }),
    ("consumes", [], { baseline with consumes := [read] }),
    ("supersedes", [], { baseline with provides := [read], supersedes := [read] }),
    ("both-sides", [], { baseline with provides := [read], consumes := [read, "dev.longe.notes.read@2"] }),
    ("supersedes-not-provided", [], { baseline with provides := ["dev.longe.notes.read@2"], supersedes := [read] }),
    ("supersedes-only-consumed", [], { baseline with consumes := [read], supersedes := [read] }),
    ("provides-twice", [], { baseline with provides := [read, read] }),
    ("consumes-twice", [], { baseline with consumes := [read, read] }),
    ("supersedes-twice", [], { baseline with provides := [read], supersedes := [read, read] }),
    ("bad-name", [], { baseline with provides := ["notes.read@1"] }),
    ("bad-name-consumed", [], { baseline with consumes := ["dev.longe.notes.read"] }),
    ("reserved-provided", [], { baseline with provides := [files] }),
    ("reserved-consumed", [], { baseline with consumes := [files] }),
    ("reserved-superseded", [], { baseline with provides := [files], supersedes := [files] }),
    ("reserved-registered", [files], { baseline with consumes := [files] }),
    ("reserved-other-major", [files], { baseline with consumes := ["longe.files@2"] }),
    ("bad-name-before-reserved", [], { baseline with provides := ["notes.read@1"], consumes := [files] }),
    ("incompatible-before-reserved", [], { baseline with contract := ">=3.0.0 <4.0.0", consumes := [files] }),
    ("replaces-before-interfaces", [], { baseline with declarations := [.replaces], provides := ["notes.read@1"] }) ]

/-- 带工作进程的包（R-37）还会有的别的问题。 -/
def workerVariants : List (String × Facts) :=
  [ ("ok", { baseline with provides := ["dev.longe.meeting.read@1"] }), ("fields", { baseline with fields := false }),
    ("assembly", { baseline with declarations := [.assembly] }), ("caps", { baseline with capabilities := ["sessions@1"] }),
    ("incompatible", { baseline with contract := ">=3.0.0 <4.0.0" }),
    ("experimental", { baseline with experimental := ["longe.preview"] }),
    ("experimental-unregistered", { baseline with experimental := ["longe.other"] }) ]

/-- 签名者、开发者模式和试验接口的组合。 -/
def trustContexts : List (String × Signer × Bool × List String × List String) :=
  [Signer.bundled, Signer.localKey, Signer.unknown].flatMap fun s =>
    [false, true].flatMap fun m =>
      [("none", [], []), ("unregistered", ["longe.preview"], []),
       ("registered", ["longe.preview"], ["longe.preview"])].map fun (xname, xs, reg) =>
        (s!"{signerName s}-{if m then "on" else "off"}-{xname}", s, m, xs, reg)

def inspectVectors : List String :=
  let main := trustContexts.flatMap fun (tname, s, m, xs, reg) =>
    contentVariants.map fun (cname, p) =>
      let h : HostFacts := { mode := m, registered := reg, contracts := registry }
      let q : Facts := { p with signer := s, experimental := xs }
      vec "inspect" s!"{tname}-{cname}" (factsJson h q) (strJson (verdictText (inspect h q)))
  let envelope := [Signer.bundled, Signer.localKey, Signer.unknown].flatMap fun s =>
    [false, true].map fun m =>
      let h : HostFacts := { mode := m, registered := [], contracts := registry }
      let q : Facts := { baseline with envelope := false, signer := s, declarations := [.assembly] }
      vec "inspect" s!"envelope-{signerName s}-{if m then "on" else "off"}" (factsJson h q)
        (strJson (verdictText (inspect h q)))
  let dropped := [("ok-1", baseline), ("ok-2", v2)].map fun (cname, p) =>
    let h : HostFacts := { mode := false, registered := [], contracts := withoutFirst }
    vec "inspect" s!"without-1-{cname}" (factsJson h p) (strJson (verdictText (inspect h p)))
  -- R-29。开发者模式不放宽接口声明：两种开关答复相同。
  let interfaces := [false, true].flatMap fun m => interfaceVariants.map fun (cname, known, p) =>
    let h : HostFacts := { mode := m, registered := [], contracts := registry, interfaces := known }
    vec "inspect" s!"interface-{if m then "on" else "off"}-{cname}" (factsJson h p) (strJson (verdictText (inspect h p)))
  -- R-37。带工作进程的包：每种签名者、两种开关，连同别的问题同时出现时先答复哪一项。
  let workers := [Signer.bundled, Signer.localKey, Signer.unknown].flatMap fun s => [false, true].flatMap fun m =>
    workerVariants.map fun (cname, p) =>
      let h : HostFacts := { mode := m, registered := ["longe.preview"], contracts := registry }
      let q : Facts := { p with signer := s, worker := true }
      vec "inspect" s!"worker-{signerName s}-{if m then "on" else "off"}-{cname}" (factsJson h q)
        (strJson (verdictText (inspect h q)))
  main ++ envelope ++ dropped ++ interfaces ++ workers

/-! ## 升级与恢复 -/

def updateText : UpdateVerdict → String
  | .accept c => "accept:" ++ c.version.render
  | .reject code => code

def updateVectors : List String :=
  let cases : List (String × List Contract × Contract × Facts) :=
    [ ("1-to-1", registry, ⟨⟨1, 0, 0⟩, 1⟩, baseline),
      ("1-to-2", registry, ⟨⟨1, 0, 0⟩, 1⟩, v2),
      ("2-to-1", registry, ⟨⟨2, 0, 0⟩, 2⟩, baseline),
      ("2-to-2", registry, ⟨⟨2, 0, 0⟩, 2⟩, v2),
      ("2-to-rejected", registry, ⟨⟨2, 0, 0⟩, 2⟩, { v2 with outdated := true }),
      ("shared-1-to-2", sharedData, ⟨⟨1, 0, 0⟩, 1⟩, v2),
      ("shared-2-to-1", sharedData, ⟨⟨2, 0, 0⟩, 1⟩, baseline) ]
  cases.map fun (name, cs, cur, p) =>
    let h : HostFacts := { mode := false, registered := [], contracts := cs }
    vec "update" name (("current", strJson (contractText cur)) :: factsJson h p)
      (strJson (updateText (update h cur p)))

/-! ## 卸载后重装 -/

def reinstallVectors : List String :=
  let retained : List (String × Option Nat) := [("1", some 1), ("2", some 2), ("unknown", none)]
  let packages : List (String × Facts) :=
    [("ok-1", baseline), ("ok-2", v2), ("outdated", { baseline with outdated := true })]
  retained.flatMap fun (rname, r) =>
    [false, true].flatMap fun saved =>
      packages.map fun (pname, p) =>
        let h : HostFacts := { mode := false, registered := [], contracts := registry }
        vec "reinstall" s!"{rname}-{if saved then "saved" else "empty"}-{pname}"
          (("retained", match r with | some d => toString d | none => "null") ::
            ("saved", if saved then "true" else "false") :: factsJson h p)
          (strJson (updateText (reinstall h r saved p)))

/-! ## 打包 -/

def actorName : Actor → String
  | .owner => "owner"
  | .agent => "agent"
  | .executor => "executor"
  | .appPage => "appPage"

def packText : PackResult → String
  | .signed c => "signed:" ++ c.version.render
  | .rejected r => "rejected:" ++ reasonText r
  | .refused => "refused"

def folders : List (String × Facts) :=
  [ ("ok-1", baseline), ("ok-2", v2),
    ("declarations", { baseline with declarations := [.themes, .assembly] }),
    ("outdated", { baseline with outdated := true }),
    ("experimental-registered", { baseline with experimental := ["longe.preview"] }),
    ("experimental-unregistered", { baseline with experimental := ["longe.other"] }),
    ("worker", { baseline with worker := true }) ]

def packVectors : List String :=
  [Actor.owner, Actor.agent, Actor.executor, Actor.appPage].flatMap fun who =>
    [false, true].flatMap fun m =>
      folders.map fun (fname, f) =>
        let h : HostFacts := { mode := m, registered := ["longe.preview"], contracts := registry }
        -- 文件夹里还没有签名；`signer` 记作 unknown，由打包换成本机开发密钥。
        let input : Facts := { f with signer := .unknown, envelope := false }
        let fields := (factsJson h input).filter fun kv => kv.1 != "envelope" && kv.1 != "signer"
        vec "pack" s!"{actorName who}-{if m then "on" else "off"}-{fname}"
          (("who", strJson (actorName who)) :: fields) (strJson (packText (pack h who input)))

def vectorFile : VectorFile :=
  { fileName := "admission-vectors.json"
    vectors := rangeVectors ++ selectVectors ++ capVectors ++ interfaceVectors ++ inspectVectors ++ updateVectors ++ reinstallVectors ++
      packVectors }

end Formal.Admission
