import Formal.DeveloperMode
import Formal.DependenciesVectors

/-!
开发者模式模型的向量。期望值都由 `Formal.DeveloperMode` 算出，不手写。

* `switch`：打开、关闭开发者模式。期望值写成「结果|模式|各应用状态」；
* `version`：升级、同版本重装或版本冲突；
* `relies`：一个包是否靠开发者模式安装；
* `boot`：启动时从没有、写着开或关、读不出来的记录推出的模式。
-/
namespace Formal.DeveloperMode

open Formal.Admission Formal.Dependencies

def whoName : Who → String
  | .owner => "owner"
  | .agent => "agent"
  | .executor => "executor"
  | .appPage => "appPage"

def reqName : Req → String
  | .turnOn => "on"
  | .turnOff => "off"

def outName : Out → String
  | .done => "done"
  | .refused => "refused"
  | .pending ids => "PENDING:" ++ joined ids

def app (id : String) (st : St) (pending dev : Bool) (deps : List String) : App :=
  ⟨id, st, pending, ver 1 0 0, deps.map fun t => ⟨t, oneTwo⟩, dev⟩

def worlds : List (String × World) :=
  [ ("no-dev", [app "a" .active false false [], app "b" .disabled false false []]),
    ("dev-active", [app "a" .active false true [], app "b" .active false false [],
      app "c" .active false false ["b"]]),
    ("dev-pending", [app "a" .active true true [], app "b" .active false true []]),
    ("dev-mixed", [app "a" .repair false true [], app "b" .disabled false true [],
      app "c" .active false true ["a"], app "d" .active false false []]) ]

def switchVectors : List String :=
  worlds.flatMap fun (wn, w) =>
    [false, true].flatMap fun mode =>
      [Who.owner, .agent, .executor, .appPage].flatMap fun who =>
        [false, true].flatMap fun c =>
          [Req.turnOn, .turnOff].map fun r =>
            let (m', out) := switch ⟨mode, w⟩ who c r
            let name := s!"{wn}-{if mode then "on" else "off"}-{whoName who}-{if c then "confirmed" else "unconfirmed"}-{reqName r}"
            vec "switch" name [("mode", boolJson mode), ("who", strJson (whoName who)), ("confirmed", boolJson c),
                ("request", strJson (reqName r)), ("world", worldJson w)]
              (strJson s!"{outName out}|mode={m'.mode}|{joined (m'.world.map stateText)}")

def stepName : VersionStep → String
  | .upgrade => "upgrade"
  | .replace => "replace"
  | .conflict => "VERSION_CONFLICT"

def versionPairs : List (Ver × Ver) :=
  [(ver 1 0 0, ver 1 0 1), (ver 1 0 0, ver 1 0 0), (ver 1 2 0, ver 1 1 9), (ver 1 0 0, ver 2 0 0),
   (ver 1 9 9, ver 1 10 0)]

def versionVectors : List String :=
  [false, true].flatMap fun mode =>
    versionPairs.flatMap fun (cur, cand) =>
      [false, true].map fun same =>
        vec "version" s!"{if mode then "on" else "off"}-{cur.render}-{cand.render}-{if same then "same" else "other"}"
          [("mode", boolJson mode), ("current", strJson cur.render), ("candidate", strJson cand.render),
           ("sameDigest", boolJson same)]
          (strJson (stepName (versionGate mode cur cand same)))

def reliesVectors : List String :=
  [Signer.bundled, .localKey, .unknown].flatMap fun s =>
    [[], ["longe.preview"]].map fun xs =>
      let p : Facts := { baseline with signer := s, experimental := xs }
      vec "relies" s!"{signerName s}-{if xs.isEmpty then "formal" else "experimental"}"
        [("signer", strJson (signerName s)), ("experimental", listJson strJson xs)] (boolJson (reliesOnMode p))

def storedCases : List (String × Stored) :=
  [("missing", .missing), ("on", .written true), ("off", .written false), ("unreadable", .unreadable)]

def bootVectors : List String :=
  storedCases.map fun (n, s) => vec "boot" n [("stored", strJson n)] (boolJson (boot s))

def vectorFile : VectorFile :=
  { fileName := "developer-mode-vectors.json"
    vectors := switchVectors ++ versionVectors ++ reliesVectors ++ bootVectors }

end Formal.DeveloperMode
