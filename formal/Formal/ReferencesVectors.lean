import Formal.VectorKit
import Formal.References

/-!
`Formal.References` 的确定性向量清单。期望值全部由模型计算，不在测试中手写。
在 `formal/dotnet/Formal.Replay.Tests/ReferencesFormalVectorTests.cs` 上逐条回放。
-/
namespace Formal.References

open Formal
open Formal.WorkerTaint

def sensName : SensLevel → String
  | .l0Public => "public"
  | .l1Internal => "internal"
  | .l2Confidential => "confidential"
  | .l3Secret => "secret"

def kindName : RefKind → String
  | .session => "session"
  | .message => "message"
  | .file => "file"
  | .project => "project"
  | .memory => "memory"
  | .rearview => "rearview"
  | .app => "app"
  | .ext => "ext"

def wiringName : WiringAuth → String
  | .active => "active"
  | .revoked => "revoked"
  | .staleGen => "staleGen"
  | .unconfirmed => "unconfirmed"

def runName : ProviderRun → String
  | .running => "running"
  | .pageClosed => "pageClosed"
  | .workerDown => "workerDown"

def outcomeJson : ResolveOutcome → String
  | .missing => "{\"status\":\"missing\",\"code\":\"(MISSING)\"}"
  | .providerStopped => "{\"status\":\"providerStopped\",\"code\":\"PROVIDER_STOPPED\"}"
  | .card lvl pub =>
    "{\"status\":\"card\",\"code\":\"OK\",\"level\":" ++ strJson (sensName lvl) ++
    ",\"publicOnly\":" ++ boolJson pub ++ "}"

def ctxFields (c : AccessCtx) : List (String × String) :=
  [ ("callerProject", natJson c.callerProject),
    ("callerSession", natJson c.callerSession),
    ("callerIncognito", boolJson c.callerIncognito),
    ("modelMaxSens", strJson (sensName c.modelMaxSens)),
    ("sessionWatermark", strJson (sensName c.sessionWatermark)),
    ("hasResourceGrant", boolJson c.hasResourceGrant),
    ("wiring", strJson (wiringName c.wiring)),
    ("providerRun", strJson (runName c.providerRun)),
    ("isPageOnlyProvider", boolJson c.isPageOnlyProvider) ]

def objFields (o : TargetObj) : List (String × String) :=
  [ ("existsObj", boolJson o.existsObj),
    ("kind", strJson (kindName o.kind)),
    ("targetProject", natJson o.targetProject),
    ("targetSession", natJson o.targetSession),
    ("targetIncognito", boolJson o.targetIncognito),
    ("sensitivity", strJson (sensName o.sensitivity)),
    ("hasLocalCorrelation", boolJson o.hasLocalCorrelation) ]

def objJson (o : TargetObj) : String :=
  "{" ++ String.intercalate "," ((objFields o).map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def slotEvJson (e : JournalSlotEvent) : String :=
  "{\"seq\":" ++ natJson e.seq ++
  ",\"sessionId\":" ++ natJson e.sessionId ++
  ",\"slotId\":" ++ natJson e.slotId ++
  ",\"isRetryOrAttemptFailed\":" ++ boolJson e.isRetryOrAttemptFailed ++
  ",\"isCompacted\":" ++ boolJson e.isCompacted ++ "}"

def allSens : List SensLevel := [.l0Public, .l1Internal, .l2Confidential, .l3Secret]
def allKinds : List RefKind := [.session, .message, .file, .project, .memory, .rearview, .app, .ext]
def allWirings : List WiringAuth := [.active, .revoked, .staleGen, .unconfirmed]
def allRuns : List ProviderRun := [.running, .pageClosed, .workerDown]

def resolveVectors : List String :=
  -- 1. Authorization & wiring matrix (4 × 2 × 3 × 2 × 2 = 96)
  (allWirings.flatMap fun w =>
    [true, false].flatMap fun g =>
      allRuns.flatMap fun r =>
        [true, false].flatMap fun pageOnly =>
          [true, false].map fun ex =>
            let ctx : AccessCtx := ⟨1, 10, false, .l2Confidential, .l0Public, g, w, r, pageOnly⟩
            let obj : TargetObj := ⟨ex, .ext, 1, 10, false, .l1Internal, false⟩
            let name := s!"auth_{wiringName w}_g{g}_{runName r}_p{pageOnly}_e{ex}"
            vec "resolve" name (ctxFields ctx ++ objFields obj) (outcomeJson (resolveRef ctx obj))) ++
  -- 2. Kind × callerIncognito × targetIncognito × sameProject × sameSession (8 × 2 × 2 × 2 × 2 = 128)
  (allKinds.flatMap fun k =>
    [false, true].flatMap fun ci =>
      [false, true].flatMap fun ti =>
        [1, 2].flatMap fun proj =>
          [10, 20].map fun sess =>
            let ctx : AccessCtx := ⟨1, 10, ci, .l2Confidential, .l0Public, true, .active, .running, true⟩
            let obj : TargetObj := ⟨true, k, proj, sess, ti, .l1Internal, k == .rearview⟩
            let name := s!"scope_{kindName k}_ci{ci}_ti{ti}_p{proj}_s{sess}"
            vec "resolve" name (ctxFields ctx ++ objFields obj) (outcomeJson (resolveRef ctx obj))) ++
  -- 3. Sensitivity watermark ceiling matrix (4 × 4 × 2 = 32)
  (allSens.flatMap fun maxS =>
    allSens.flatMap fun objS =>
      [ProviderRun.running, ProviderRun.pageClosed].map fun r =>
        let ctx : AccessCtx := ⟨1, 10, false, maxS, .l0Public, true, .active, r, true⟩
        let obj : TargetObj := ⟨true, .memory, 1, 10, false, objS, false⟩
        let name := s!"sens_{sensName maxS}_{sensName objS}_{runName r}"
        vec "resolve" name (ctxFields ctx ++ objFields obj) (outcomeJson (resolveRef ctx obj)))

def replayVectors : List String :=
  let oPub : TargetObj := ⟨true, .ext, 1, 10, false, .l0Public, false⟩
  let oInt : TargetObj := ⟨true, .memory, 1, 10, false, .l1Internal, false⟩
  let oConf : TargetObj := ⟨true, .memory, 1, 10, false, .l2Confidential, false⟩
  let oSec : TargetObj := ⟨true, .file, 1, 10, false, .l3Secret, false⟩
  let oRear : TargetObj := ⟨true, .rearview, 2, 20, false, .l0Public, true⟩
  let oCross : TargetObj := ⟨true, .memory, 2, 20, false, .l0Public, false⟩
  let refsList : List TargetObj := [oPub, oInt, oConf, oSec, oRear, oCross]
  -- 4 × 3 × 2 = 24
  allSens.flatMap fun maxS =>
    [WiringAuth.active, WiringAuth.revoked, WiringAuth.staleGen].flatMap fun w =>
      [ProviderRun.running, ProviderRun.pageClosed].map fun r =>
        let ctx : AccessCtx := ⟨1, 10, false, maxS, .l0Public, true, w, r, true⟩
        let (outs, wm) := replayRefs ctx refsList
        let expected := "{\"outcomes\":" ++ listJson outcomeJson outs ++
          ",\"watermark\":" ++ strJson (sensName wm) ++ "}"
        let name := s!"replay_{sensName maxS}_{wiringName w}_{runName r}"
        vec "replay" name (ctxFields ctx ++ [("refs", listJson objJson refsList)]) expected

def slotVectors : List String :=
  let base : List JournalSlotEvent :=
    [ ⟨1, 100, 1, false, false⟩,
      ⟨2, 100, 2, true, false⟩,
      ⟨3, 100, 2, false, true⟩,
      ⟨4, 200, 2, false, false⟩,
      ⟨5, 100, 3, false, false⟩ ]
  -- 3 × 4 = 12
  [100, 200, 300].flatMap fun sess =>
    [1, 2, 3, 4].map fun slot =>
      let expected := optJson slotEvJson (resolveSlot sess slot base)
      vec "slot" s!"slot_s{sess}_t{slot}"
        [("targetSession", natJson sess), ("targetSlot", natJson slot),
         ("events", listJson slotEvJson base)] expected

def vectorFile : VectorFile :=
  { fileName := "references-vectors.json",
    vectors := resolveVectors ++ replayVectors ++ slotVectors }

end Formal.References
