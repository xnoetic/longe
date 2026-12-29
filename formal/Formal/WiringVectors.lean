import Formal.Wiring
import Formal.AdmissionVectors

/-!
接线模型的向量。期望值都由 `Formal.Wiring` 算出，不手写，在 `formal/dotnet/Formal.Replay.Tests/WiringFormalVectorTests.cs` 与 `tests/Longe.Host.Tests/WiringScenarios.cs` 上回放。

* `status`：一条同意在两边各种记录下当前能不能用；
* `taken`：安装预检的接替清单；
* `answer`：一次调用由谁承接，没有人时是空的；
* `play`：从新档案起的一串动作，逐步的答复和最后每条同意的指向、编号与能不能用；
* `deliver`：受理一次调用之后再经过一串动作，结果还交不交付；
* `dispatch`：经页面与工作进程两条路径派发调用时，宿主填入的调用方身份与反冒充判定（#333）。

接替范围、只在安装时接替、页面未开、变宽后回到原范围和范围的含义照 D-92 算。
-/
namespace Formal.Wiring

open Formal.Admission (objJson)

def stName : St → String
  | .absent => "absent" | .active => "active" | .disabled => "disabled" | .repair => "repair"

def statusName : Status → String
  | .usable => "usable" | .stopped => "stopped" | .reconfirm => "reconfirm" | .void => "void"

def outName : Out → String
  | .ok => "OK" | .takeoverChanged => "TAKEOVER_CHANGED" | .notDeclared => "INTERFACE_NOT_DECLARED"

def howName : How → String
  | .install => "install" | .reinstall => "reinstall" | .upgrade => "upgrade"
  | .replace => "replace" | .enable => "enable" | .restore => "restore"

/-! ## 编码 -/

def notesRead : String := "dev.longe.notes.read@1"
def models : String := "dev.longe.workbench.models@1"
def interfaces : List String := [notesRead, models]

def offerJson (a : App) (i : String) : Option String :=
  (a.offers i).map fun o => objJson [("interface", strJson i), ("digest", natJson o.digest), ("since", natJson o.since)]

def useJson (a : App) (i : String) : Option String :=
  (a.uses i).map fun u => objJson [("interface", strJson i), ("many", boolJson u.many),
    ("scope", listJson natJson u.scope), ("since", natJson u.since)]

def appJson (id : String) (a : App) : String :=
  objJson [("id", strJson id), ("state", strJson (stName a.st)), ("pending", boolJson a.pending),
    ("serving", boolJson a.serving), ("generation", natJson a.gen), ("revision", natJson a.rev),
    ("key", natJson a.key), ("caps", listJson natJson a.caps),
    ("offers", listJson id' (interfaces.filterMap (offerJson a))),
    ("uses", listJson id' (interfaces.filterMap (useJson a)))]
where id' (s : String) : String := s

def consentJson (c : Consent) : String :=
  objJson [("user", strJson c.user), ("provider", strJson c.provider), ("interface", strJson c.iface),
    ("digest", natJson c.digest), ("scope", listJson natJson c.scope),
    ("userKey", natJson c.userKey), ("providerKey", natJson c.providerKey),
    ("userCaps", listJson natJson c.userCaps), ("providerCaps", listJson natJson c.providerCaps),
    ("userAt", natJson c.userAt), ("providerAt", natJson c.providerAt), ("serial", natJson c.serial)]

def linkJson (l : Link) : String :=
  objJson [("user", strJson l.user), ("provider", strJson l.provider), ("interface", strJson l.iface)]

def markJson (m : Mark) : String := objJson [("user", strJson m.user), ("interface", strJson m.iface)]

def pkgJson (p : Pkg) : String :=
  objJson [("key", natJson p.key), ("caps", listJson natJson p.caps),
    ("offers", listJson (fun s => s) (interfaces.filterMap fun i => (p.offers i).map fun d =>
      objJson [("interface", strJson i), ("digest", natJson d)])),
    ("uses", listJson (fun s => s) (interfaces.filterMap fun i => (p.uses i).map fun (m, s) =>
      objJson [("interface", strJson i), ("many", boolJson m), ("scope", listJson natJson s)])),
    ("supersedes", listJson strJson (interfaces.filter p.supersedes))]

def actJson : Act → String
  | .activate x p how seen => objJson [("act", strJson "activate"), ("app", strJson x),
      ("package", pkgJson p), ("how", strJson (howName how)), ("seen", listJson markJson seen)]
  | .deactivate x r => objJson [("act", strJson "deactivate"), ("app", strJson x), ("removed", boolJson r)]
  | .damage x => objJson [("act", strJson "damage"), ("app", strJson x)]
  | .page x on => objJson [("act", strJson "page"), ("app", strJson x), ("open", boolJson on)]
  | .confirm l => objJson [("act", strJson "confirm"), ("link", linkJson l)]
  | .revoke l => objJson [("act", strJson "revoke"), ("link", linkJson l)]
  | .boot plan => objJson [("act", strJson "boot"), ("plan", listJson linkJson plan)]

def worldFields (w : World) : List (String × String) :=
  [("apps", listJson (fun i => appJson i (w.apps i)) w.ids), ("consents", listJson consentJson w.consents)]

def markText (m : Mark) : String := m.user ++ ":" ++ m.iface

def consentText (w : World) (c : Consent) : String :=
  s!"{c.user}>{c.provider}:{c.iface}#{c.serial}={statusName (status w c)}"

/-! ## status：一条同意，两边各种记录 -/

def table (xs : List (String × α)) (i : String) : Option α := (xs.find? (·.1 == i)).map (·.2)

/-- 确认时两边都在第 3 修订，能力 1，范围 1、2。 -/
def agreed : Consent := ⟨"tasks", "notes", notesRead, 7, [1, 2], 11, 22, [1], [1], 3, 3, 0⟩

def tasksWith (st : St) (pending serving : Bool) (key : Nat) (caps : List Nat) (use : Option Use) : App :=
  ⟨st, pending, serving, 2, 5, key, caps, fun _ => none, fun i => if i == notesRead then use else none⟩

def notesWith (st : St) (pending serving : Bool) (key : Nat) (caps : List Nat) (offer : Option Offer) : App :=
  ⟨st, pending, serving, 2, 5, key, caps, fun i => if i == notesRead then offer else none, fun _ => none⟩

def users : List (String × App) :=
  let use : Option Use := some ⟨false, [1, 2], 1⟩
  [ ("running", tasksWith .active false true 11 [1] use),
    ("closed", tasksWith .active false false 11 [1] use),
    ("pending", tasksWith .active true true 11 [1] use),
    ("disabled", tasksWith .disabled false false 11 [1] use),
    ("repair", tasksWith .repair false false 11 [1] use),
    ("removed", tasksWith .absent false false 11 [1] none),
    ("undeclared", tasksWith .active false true 11 [1] none),
    ("redeclared", tasksWith .active false true 11 [1] (some ⟨false, [1, 2], 4⟩)),
    ("since-confirm", tasksWith .active false true 11 [1] (some ⟨false, [1, 2], 3⟩)),
    ("narrower", tasksWith .active false true 11 [] (some ⟨false, [2], 1⟩)),
    ("wider-scope", tasksWith .active false true 11 [1] (some ⟨false, [1, 2, 3], 1⟩)),
    ("wider-caps", tasksWith .active false true 11 [1, 2] use),
    ("rekeyed", tasksWith .active false true 12 [1] use) ]

def providers : List (String × App) :=
  let offer : Option Offer := some ⟨7, 1⟩
  [ ("running", notesWith .active false true 22 [1] offer),
    ("closed", notesWith .active false false 22 [1] offer),
    ("pending", notesWith .active true true 22 [1] offer),
    ("disabled", notesWith .disabled false false 22 [1] offer),
    ("repair", notesWith .repair false false 22 [1] offer),
    ("removed", notesWith .absent false false 22 [1] none),
    ("withdrawn", notesWith .active false true 22 [1] none),
    ("changed", notesWith .active false true 22 [1] (some ⟨8, 5⟩)),
    ("offered-again", notesWith .active false true 22 [1] (some ⟨7, 5⟩)),
    ("fewer-caps", notesWith .active false true 22 [] offer),
    ("wider-caps", notesWith .active false true 22 [1, 2] offer),
    ("wider-disabled", notesWith .disabled false false 22 [1, 2] offer),
    ("rekeyed", notesWith .active false true 23 [1] offer) ]

def statusVectors : List String :=
  users.flatMap fun (rn, r) => providers.map fun (pn, p) =>
    let w : World := ⟨["tasks", "notes"], interfaces,
      fun x => if x == "tasks" then r else if x == "notes" then p else blank, [agreed], [], 1⟩
    vec "status" s!"tasks-{rn}-notes-{pn}" (worldFields w) (strJson (statusName (status w agreed)))

/-! ## 动作串 -/

def pkg (key : Nat) (offers : List (String × Nat)) (uses : List (String × Bool × List Nat))
    (supersedes : List String) (caps : List Nat := [1]) : Pkg :=
  ⟨key, caps, table offers, table uses, supersedes.contains⟩

/-- 待办和读书笔记：各自只接一个笔记接口。 -/
def tasksPkg : Pkg := pkg 1 [] [(notesRead, false, [1])] []
/-- 随记：开放笔记接口。 -/
def notesPkg : Pkg := pkg 2 [(notesRead, 7)] [] []
/-- 便签：开放同一接口，标着接替。 -/
def memoPkg : Pkg := pkg 3 [(notesRead, 7)] [] [notesRead]
/-- 同接口、没标接替。 -/
def plainPkg : Pkg := pkg 3 [(notesRead, 7)] [] []
/-- 标着接替、结构不同。 -/
def otherShape : Pkg := pkg 3 [(notesRead, 8)] [] [notesRead]
/-- 可以同时接多个的使用方。 -/
def agentPkg : Pkg := pkg 4 [] [(notesRead, true, [1])] []
/-- 工作台：自己带着模型配置，也只接一个。 -/
def workbenchPkg : Pkg := pkg 5 [(models, 9)] [(models, false, [1])] []
/-- 接替模型配置的应用。 -/
def modelsPkg : Pkg := pkg 6 [(models, 9)] [] [models]
def writerPkg : Pkg := pkg 7 [] [(models, false, [1])] []

def names : List String := ["tasks", "reader", "agent", "notes", "memo", "workbench", "models", "writer"]

def empty : World := ⟨names, interfaces, fun _ => blank, [], [], 0⟩

/-- 一步：接替清单取当时预检算出来的那一份。 -/
abbrev Do := World → Act

def turn (how : How) (x : String) (p : Pkg) : Do := fun w => .activate x p how (taken w x p how)
/-- 第一次安装，或卸载后重装。 -/
def fromAbsent (w : World) (x : String) : How := if (w.apps x).rev == 0 then .install else .reinstall
def install (x : String) (p : Pkg) : Do := fun w => turn (fromAbsent w x) x p w
def upgrade : String → Pkg → Do := turn .upgrade
def enable : String → Pkg → Do := turn .enable
def restore : String → Pkg → Do := turn .restore
def on (x : String) : Do := fun _ => .page x true
def off (x : String) : Do := fun _ => .page x false
def stop (x : String) : Do := fun _ => .deactivate x false
def remove (x : String) : Do := fun _ => .deactivate x true
def damaged (x : String) : Do := fun _ => .damage x
def agree (u p i : String) : Do := fun _ => .confirm ⟨u, p, i⟩
def undo (u p i : String) : Do := fun _ => .revoke ⟨u, p, i⟩
def start (plan : List Link) : Do := fun _ => .boot plan
def stale (x : String) (p : Pkg) (seen : List Mark) : Do := fun w => .activate x p (fromAbsent w x) seen

def play (w : World) : List Do → World × List (Act × Out)
  | [] => (w, [])
  | d :: ds =>
    let a := d w
    let (v, rest) := play (step w a) ds
    (v, (a, judge w a) :: rest)

def playCase (name : String) (ds : List Do) : String :=
  let (w, log) := play empty ds
  vec "play" name [("actions", listJson (fun (a, _) => actJson a) log)]
    (strJson (String.intercalate "," (log.map fun (_, o) => outName o) ++ "|" ++
      String.intercalate "," (w.consents.map (consentText w))))

def pair : List Do := [install "tasks" tasksPkg, install "notes" notesPkg, on "tasks", on "notes"]
def joined : List Do := pair ++ [agree "tasks" "notes" notesRead]
def bundled : List Link := [⟨"writer", "workbench", models⟩]

def playVectors : List String :=
  [ -- 第一次接线
    playCase "install-alone-wires-nothing" pair,
    playCase "first-confirm" joined,
    playCase "confirm-undeclared-interface" (pair ++ [agree "tasks" "notes" models]),
    playCase "confirm-missing-provider" [install "tasks" tasksPkg, agree "tasks" "notes" notesRead],
    playCase "own-interface-needs-no-wiring" [install "workbench" workbenchPkg, agree "workbench" "workbench" models],
    playCase "confirm-again-replaces-serial" (joined ++ [agree "tasks" "notes" notesRead]),
    -- 停用、修复、关页面
    playCase "provider-disabled" (joined ++ [stop "notes"]),
    playCase "provider-enabled-again" (joined ++ [stop "notes", enable "notes" notesPkg, on "notes"]),
    playCase "provider-page-closed" (joined ++ [off "notes"]),
    playCase "user-disabled" (joined ++ [stop "tasks"]),
    playCase "provider-damaged" (joined ++ [damaged "notes"]),
    playCase "provider-restored" (joined ++ [damaged "notes", restore "notes" notesPkg, on "notes"]),
    -- 升级
    playCase "upgrade-same-claims" (joined ++ [upgrade "notes" notesPkg, on "notes"]),
    playCase "upgrade-provider-wider" (joined ++ [upgrade "notes" (pkg 2 [(notesRead, 7)] [] [] [1, 2]), on "notes"]),
    playCase "upgrade-provider-wider-then-confirm"
      (joined ++ [upgrade "notes" (pkg 2 [(notesRead, 7)] [] [] [1, 2]), on "notes", agree "tasks" "notes" notesRead]),
    playCase "upgrade-provider-wider-then-back"
      (joined ++ [upgrade "notes" (pkg 2 [(notesRead, 7)] [] [] [1, 2]), upgrade "notes" notesPkg, on "notes"]),
    playCase "upgrade-user-wider-scope" (joined ++ [upgrade "tasks" (pkg 1 [] [(notesRead, false, [1, 2])] []), on "tasks"]),
    playCase "upgrade-user-wider-scope-then-back"
      (joined ++ [upgrade "tasks" (pkg 1 [] [(notesRead, false, [1, 2])] []), upgrade "tasks" tasksPkg, on "tasks"]),
    playCase "upgrade-user-narrower-scope"
      [install "tasks" (pkg 1 [] [(notesRead, false, [1, 2])] []), install "notes" notesPkg, on "tasks", on "notes",
       agree "tasks" "notes" notesRead, upgrade "tasks" tasksPkg, on "tasks"],
    playCase "upgrade-user-wider-caps" (joined ++ [upgrade "tasks" (pkg 1 [] [(notesRead, false, [1])] [] [1, 2]), on "tasks"]),
    playCase "provider-rekeyed" (joined ++ [upgrade "notes" (pkg 9 [(notesRead, 7)] [] []), on "notes"]),
    playCase "user-rekeyed" (joined ++ [upgrade "tasks" (pkg 8 [] [(notesRead, false, [1])] []), on "tasks"]),
    -- 作废
    playCase "upgrade-withdraws-interface" (joined ++ [upgrade "notes" (pkg 2 [] [] []), on "notes"]),
    playCase "withdrawn-then-offered-again"
      (joined ++ [upgrade "notes" (pkg 2 [] [] []), upgrade "notes" notesPkg, on "notes"]),
    playCase "upgrade-user-drops-interface"
      (joined ++ [upgrade "tasks" (pkg 1 [] [] []), upgrade "tasks" tasksPkg, on "tasks"]),
    playCase "upgrade-changes-shape" (joined ++ [upgrade "notes" (pkg 2 [(notesRead, 8)] [] []), on "notes"]),
    playCase "provider-reinstalled" (joined ++ [remove "notes", install "notes" notesPkg, on "notes"]),
    playCase "user-reinstalled" (joined ++ [remove "tasks", install "tasks" tasksPkg, on "tasks"]),
    playCase "reinstalled-then-confirm"
      (joined ++ [remove "notes", install "notes" notesPkg, on "notes", agree "tasks" "notes" notesRead]),
    -- 接替
    playCase "install-plain-provider" (joined ++ [install "memo" plainPkg, on "memo"]),
    playCase "install-taking-over" (joined ++ [install "memo" memoPkg, on "memo"]),
    playCase "taken-over-then-back"
      (joined ++ [install "memo" memoPkg, on "memo", agree "tasks" "notes" notesRead]),
    playCase "back-then-upgrade-does-not-take"
      (joined ++ [install "memo" memoPkg, on "memo", agree "tasks" "notes" notesRead, upgrade "memo" memoPkg, on "memo"]),
    playCase "taken-over-then-taker-disabled" (joined ++ [install "memo" memoPkg, on "memo", stop "memo"]),
    -- D-93：第一次没装成的停在需修复，仍是第 0 代，再装算安装；装成过的，恢复不接替。
    playCase "first-install-failed" (joined ++ [damaged "memo"]),
    playCase "first-install-failed-then-again" (joined ++ [damaged "memo", restore "memo" memoPkg, on "memo"]),
    playCase "first-install-failed-then-removed"
      (joined ++ [damaged "memo", remove "memo", install "memo" memoPkg, on "memo"]),
    playCase "back-then-restore-does-not-take"
      (joined ++ [install "memo" memoPkg, on "memo", agree "tasks" "notes" notesRead, damaged "memo",
        restore "memo" memoPkg, on "memo"]),
    -- 预检时待办还没接线，清单是空的；提交前用户在另一扇窗口确认了接线。
    playCase "preview-went-stale" (joined ++ [stale "memo" memoPkg [], on "memo"]),
    playCase "several-users-taken-over"
      (joined ++ [install "reader" tasksPkg, on "reader", agree "reader" "notes" notesRead, install "memo" memoPkg, on "memo"]),
    playCase "built-in-taken-over"
      [install "workbench" workbenchPkg, on "workbench", install "models" modelsPkg, on "models"],
    playCase "built-in-after-taker-removed"
      [install "workbench" workbenchPkg, on "workbench", install "models" modelsPkg, on "models", remove "models"],
    -- 同时接多个
    playCase "many-keeps-both"
      [install "agent" agentPkg, install "notes" notesPkg, install "memo" plainPkg, on "agent", on "notes", on "memo",
       agree "agent" "notes" notesRead, agree "agent" "memo" notesRead],
    playCase "many-is-never-taken-over"
      [install "agent" agentPkg, install "notes" notesPkg, on "agent", on "notes", agree "agent" "notes" notesRead,
       install "memo" memoPkg, on "memo"],
    playCase "many-narrowed-to-one"
      [install "agent" agentPkg, install "notes" notesPkg, install "memo" plainPkg, on "notes", on "memo",
       agree "agent" "notes" notesRead, agree "agent" "memo" notesRead,
       upgrade "agent" (pkg 4 [] [(notesRead, false, [1])] []), on "agent"],
    playCase "many-revoke-one"
      [install "agent" agentPkg, install "notes" notesPkg, install "memo" plainPkg, on "agent", on "notes", on "memo",
       agree "agent" "notes" notesRead, agree "agent" "memo" notesRead, undo "agent" "notes" notesRead],
    -- 默认接线
    playCase "default-granted-once"
      [install "workbench" workbenchPkg, install "writer" writerPkg, on "workbench", on "writer", start bundled, start bundled],
    playCase "default-waits-for-both" [install "writer" writerPkg, start bundled],
    playCase "default-revoked-stays-revoked"
      [install "workbench" workbenchPkg, install "writer" writerPkg, start bundled,
       undo "writer" "workbench" models, start bundled, start bundled],
    playCase "default-not-restored-after-reinstall"
      [install "workbench" workbenchPkg, install "writer" writerPkg, on "writer", start bundled,
       remove "workbench", install "workbench" workbenchPkg, on "workbench", start bundled],
    playCase "default-keeps-user-choice"
      [install "workbench" workbenchPkg, install "writer" writerPkg, install "models" (pkg 6 [(models, 9)] [] []),
       on "writer", on "models", agree "writer" "models" models, start bundled] ]

/-! ## 接替清单 -/

def takenCase (name : String) (before : List Do) (x : String) (p : Pkg) (how : How := .install) : String :=
  let w := (play empty before).1
  vec "taken" name (worldFields w ++ [("app", strJson x), ("package", pkgJson p), ("how", strJson (howName how))])
    (strJson (String.intercalate "," ((taken w x p how).map markText)))

def takenVectors : List String :=
  -- 便签接替过，用户又把待办换回随记。
  let wiredBack := joined ++ [install "memo" memoPkg, agree "tasks" "notes" notesRead]
  let two := joined ++ [install "reader" tasksPkg, agree "reader" "notes" notesRead]
  let many := [install "agent" agentPkg, install "notes" notesPkg, agree "agent" "notes" notesRead]
  let own := [install "workbench" workbenchPkg]
  [ takenCase "declared" joined "memo" memoPkg,
    takenCase "undeclared" joined "memo" plainPkg,
    takenCase "other-shape" joined "memo" otherShape,
    takenCase "upgrade" wiredBack "memo" memoPkg .upgrade,
    takenCase "same-version" wiredBack "memo" memoPkg .replace,
    takenCase "enable" (wiredBack ++ [stop "memo"]) "memo" memoPkg .enable,
    takenCase "restore" (wiredBack ++ [damaged "memo"]) "memo" memoPkg .restore,
    takenCase "reinstall" (wiredBack ++ [remove "memo"]) "memo" memoPkg .reinstall,
    takenCase "first-install-failed" (joined ++ [damaged "memo"]) "memo" memoPkg .restore,
    takenCase "never-wired" pair "memo" memoPkg,
    takenCase "wiring-already-void" (joined ++ [remove "notes"]) "memo" memoPkg,
    takenCase "current-provider-disabled" (joined ++ [stop "notes"]) "memo" memoPkg,
    takenCase "user-disabled" (joined ++ [stop "tasks"]) "memo" memoPkg,
    takenCase "waiting-for-reconfirm" (joined ++ [upgrade "notes" (pkg 2 [(notesRead, 7)] [] [] [1, 2])]) "memo" memoPkg,
    takenCase "two-users" two "memo" memoPkg,
    takenCase "one-user-revoked" (two ++ [undo "tasks" "notes" notesRead]) "memo" memoPkg,
    takenCase "many-providers" many "memo" memoPkg,
    takenCase "built-in" own "models" modelsPkg,
    takenCase "built-in-and-client" (own ++ [install "writer" writerPkg, agree "writer" "workbench" models]) "models" modelsPkg,
    takenCase "second-taker" (own ++ [install "models" modelsPkg]) "memo" modelsPkg,
    takenCase "built-in-after-taker-removed" (own ++ [install "models" modelsPkg, remove "models"]) "memo" modelsPkg,
    takenCase "declares-but-does-not-offer" joined "memo" (pkg 3 [] [] [notesRead]) ]

/-! ## 由谁承接 -/

def answerCase (name : String) (before : List Do) (u i : String) : String :=
  let w := (play empty before).1
  vec "answer" name (worldFields w ++ [("user", strJson u), ("interface", strJson i)])
    (strJson ((answering w u i).getD ""))

def answerVectors : List String :=
  let own := [install "workbench" workbenchPkg, on "workbench"]
  let taken := own ++ [install "models" modelsPkg, on "models"]
  let wider := pkg 6 [(models, 9)] [] [models] [1, 2]
  [ answerCase "nobody-wired" pair "tasks" notesRead,
    answerCase "wired" joined "tasks" notesRead,
    answerCase "wired-provider-disabled" (joined ++ [stop "notes"]) "tasks" notesRead,
    answerCase "wired-provider-damaged" (joined ++ [damaged "notes"]) "tasks" notesRead,
    answerCase "wired-provider-removed" (joined ++ [remove "notes"]) "tasks" notesRead,
    answerCase "own-part" own "workbench" models,
    answerCase "own-part-taken-over" taken "workbench" models,
    answerCase "own-part-taker-page-closed" (taken ++ [off "models"]) "workbench" models,
    answerCase "own-part-taker-disabled" (taken ++ [stop "models"]) "workbench" models,
    answerCase "own-part-taker-damaged" (taken ++ [damaged "models"]) "workbench" models,
    answerCase "own-part-taker-removed" (taken ++ [remove "models"]) "workbench" models,
    answerCase "own-part-taker-enabled-again" (taken ++ [stop "models", enable "models" modelsPkg, on "models"]) "workbench" models,
    answerCase "own-part-taker-wider" (taken ++ [upgrade "models" wider, on "models"]) "workbench" models,
    answerCase "own-part-taker-wider-and-disabled" (taken ++ [upgrade "models" wider, stop "models"]) "workbench" models ]

/-! ## 结果交不交付 -/

def deliverCase (name : String) (after : List Do) : String :=
  let w := (play empty joined).1
  match w.consents with
  | c :: _ =>
    match begin w c with
    | some k =>
      let (v, log) := play w after
      vec "deliver" name (worldFields v ++ [("before", objJson (worldFields w)),
          ("call", objJson [("consent", consentJson k.consent),
            ("userGeneration", natJson k.userGen), ("providerGeneration", natJson k.providerGen)]),
          ("after", listJson (fun (a, _) => actJson a) log)])
        (boolJson (delivers v k))
    | none => vec "deliver" name [] (strJson "not-accepted")
  | [] => vec "deliver" name [] (strJson "no-consent")

def deliverVectors : List String :=
  [ deliverCase "nothing-happened" [],
    deliverCase "unrelated-install" [install "memo" plainPkg, on "memo"],
    deliverCase "provider-page-closed" [off "notes"],
    deliverCase "provider-disabled" [stop "notes"],
    deliverCase "user-disabled" [stop "tasks"],
    deliverCase "provider-disabled-and-back" [stop "notes", enable "notes" notesPkg, on "notes"],
    deliverCase "user-disabled-and-back" [stop "tasks", enable "tasks" tasksPkg, on "tasks"],
    deliverCase "provider-upgraded" [upgrade "notes" notesPkg, on "notes"],
    deliverCase "user-upgraded" [upgrade "tasks" tasksPkg, on "tasks"],
    deliverCase "provider-damaged" [damaged "notes"],
    deliverCase "user-damaged" [damaged "tasks"],
    deliverCase "provider-uninstalled" [remove "notes"],
    deliverCase "user-uninstalled" [remove "tasks"],
    deliverCase "provider-reinstalled-and-confirmed"
      [remove "notes", install "notes" notesPkg, on "notes", agree "tasks" "notes" notesRead],
    deliverCase "revoked" [undo "tasks" "notes" notesRead],
    deliverCase "revoked-and-confirmed-again" [undo "tasks" "notes" notesRead, agree "tasks" "notes" notesRead],
    deliverCase "taken-over" [install "memo" memoPkg, on "memo"],
    deliverCase "taken-over-and-back" [install "memo" memoPkg, on "memo", agree "tasks" "notes" notesRead] ]

/-! ## 调用方应用身份派发（R-36、#333） -/

def channelName : Channel → String
  | .page => "page" | .worker => "worker"

def dispatchText : Option Dispatch → String
  | some d => s!"{d.caller}>{d.provider}:{d.iface}"
  | none => ""

def dispatchCase (name : String) (before : List Do) (requester : String)
    (claimed : Option String) (ch : Channel) : String :=
  let w := (play empty before).1
  let c := match w.consents with
    | head :: _ => head
    | [] => agreed
  vec "dispatch" name (worldFields w ++ [
      ("consent", consentJson c),
      ("requester", strJson requester),
      ("claimedCaller", match claimed with | some s => strJson s | none => "null"),
      ("channel", strJson (channelName ch))])
    (strJson (dispatchText (dispatch w c requester claimed ch)))

def dispatchVectors : List String :=
  [ dispatchCase "page-honest" joined "tasks" none .page,
    dispatchCase "worker-honest" joined "tasks" none .worker,
    dispatchCase "page-spoofed-workbench" joined "tasks" (some "workbench") .page,
    dispatchCase "worker-spoofed-workbench" joined "tasks" (some "workbench") .worker,
    dispatchCase "page-spoofed-other" joined "tasks" (some "reader") .page,
    dispatchCase "worker-spoofed-other" joined "tasks" (some "reader") .worker,
    dispatchCase "wrong-requester-page" joined "memo" (some "tasks") .page,
    dispatchCase "wrong-requester-worker" joined "memo" (some "tasks") .worker,
    dispatchCase "revoked-consent" (joined ++ [undo "tasks" "notes" notesRead]) "tasks" none .worker,
    dispatchCase "stopped-provider" (joined ++ [stop "notes"]) "tasks" none .page,
    dispatchCase "widened-provider" (joined ++ [upgrade "notes" (pkg 2 [(notesRead, 7)] [] [] [1, 2]), on "notes"]) "tasks" none .worker ]

def vectorFile : VectorFile :=
  { fileName := "wiring-vectors.json"
    vectors := statusVectors ++ takenVectors ++ answerVectors ++ playVectors ++ deliverVectors ++ dispatchVectors }

end Formal.Wiring
