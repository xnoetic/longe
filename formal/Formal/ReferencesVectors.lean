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
  | .note => "note"
  | .dengxia => "dengxia"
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
def allKinds : List RefKind := [.session, .message, .file, .project, .memory, .rearview, .app, .note, .dengxia, .ext]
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
  -- 2. Kind × callerIncognito × targetIncognito × sameProject × sameSession (9 × 2 × 2 × 2 × 2 = 144)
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

def spanJson (sp : ReferenceSpan) : String :=
  "{\"start\":" ++ natJson sp.startPos ++ ",\"end\":" ++ natJson sp.endPos ++ "}"

def parsedPointerJson : Except String ParsedPointer → String
  | .error err =>
    "{\"ok\":false,\"error\":" ++ strJson err ++ "}"
  | .ok p =>
    "{\"ok\":true,\"kind\":" ++ strJson p.kind ++
    ",\"id\":" ++ strJson p.id ++
    ",\"slotId\":" ++ optJson strJson p.slotId ++
    ",\"itemId\":" ++ optJson strJson p.itemId ++
    ",\"span\":" ++ optJson spanJson p.span ++ "}"

def parseVectors : List String :=
  let cases : List (String × Bool × String) :=
    [ -- 原有 note 向量不变
      ("note_book_only", true, "longe://note/n-101"),
      ("note_book_item", true, "longe://note/bk_valley_alpha001/nt_valley_a_0001"),
      ("note_item_range", true, "longe://note/bk_a/nt:1-2"),
      ("note_item_range_empty", true, "longe://note/bk_a/nt:2-2"),
      ("note_book_colon_stays_literal", true, "longe://note/bk_a:1-2"),
      ("note_item_traversal", true, "longe://note/bk_valley_alpha001/.."),
      ("note_four_segments", true, "longe://note/bk_a/nt_1/extra"),
      ("note_unregistered", false, "longe://note/bk_a/nt_1"),
      -- 合法 dengxia 单卷与段范围（含早冒号按最后冒号切开）
      ("dengxia_volume", true, "longe://dengxia/suwen/v1"),
      ("dengxia_volume_dots_dashes", true, "longe://dengxia/book_a.1/ch-02_part"),
      ("dengxia_span_from_zero", true, "longe://dengxia/suwen/v1:0-10"),
      ("dengxia_span_mid", true, "longe://dengxia/suwen/suwen-02:12-345"),
      ("dengxia_span_last_colon", true, "longe://dengxia/book1/vol:part1:5-20"),
      ("dengxia_unregistered", false, "longe://dengxia/suwen/v1"),
      -- 非法 dengxia：起止颠倒、相等、缺一头、负数、非数字、前导零、多段、缺卷号、路径穿越、禁用字符
      ("dengxia_reversed", true, "longe://dengxia/suwen/v1:20-10"),
      ("dengxia_equal_empty_span", true, "longe://dengxia/suwen/v1:10-10"),
      ("dengxia_zero_zero", true, "longe://dengxia/suwen/v1:0-0"),
      ("dengxia_missing_end_dash", true, "longe://dengxia/suwen/v1:10-"),
      ("dengxia_missing_end_nodash", true, "longe://dengxia/suwen/v1:10"),
      ("dengxia_missing_start", true, "longe://dengxia/suwen/v1:-10"),
      ("dengxia_empty_range", true, "longe://dengxia/suwen/v1:"),
      ("dengxia_negative_start", true, "longe://dengxia/suwen/v1:-1-10"),
      ("dengxia_negative_end", true, "longe://dengxia/suwen/v1:1--10"),
      ("dengxia_non_numeric_start", true, "longe://dengxia/suwen/v1:a-10"),
      ("dengxia_non_numeric_end", true, "longe://dengxia/suwen/v1:0-b"),
      ("dengxia_decimal_span", true, "longe://dengxia/suwen/v1:1.2-3"),
      ("dengxia_leading_zero_start", true, "longe://dengxia/suwen/v1:01-10"),
      ("dengxia_leading_zero_end", true, "longe://dengxia/suwen/v1:0-05"),
      ("dengxia_multi_dash", true, "longe://dengxia/suwen/v1:1-5-9"),
      ("dengxia_multi_range_comma", true, "longe://dengxia/suwen/v1:1-5,7-9"),
      ("dengxia_missing_volume_before_colon", true, "longe://dengxia/suwen/:0-10"),
      ("dengxia_dot_volume_before_colon", true, "longe://dengxia/suwen/.:0-10"),
      ("dengxia_dotdot_volume_before_colon", true, "longe://dengxia/suwen/..:0-10"),
      ("dengxia_missing_volume_segment", true, "longe://dengxia/suwen"),
      ("dengxia_extra_segment", true, "longe://dengxia/suwen/v1/extra"),
      ("dengxia_hash_forbidden", true, "longe://dengxia/suwen/v1#0-10"),
      ("dengxia_query_forbidden", true, "longe://dengxia/suwen/v1?span=0-10"),
      ("dengxia_percent_forbidden", true, "longe://dengxia/suwen/v1%3A0-10"),
      ("dengxia_book_traversal", true, "longe://dengxia/../v1"),
      ("dengxia_volume_traversal", true, "longe://dengxia/suwen/..") ]
  cases.map fun (name, useExt, raw) =>
    let rules := if useExt then standardKindRules else builtinKindRules
    vec "parse_uri" name
      [("useExtensions", boolJson useExt), ("raw", strJson raw)]
      (parsedPointerJson (parsePointerUri rules raw))

def ownerVectors : List String :=
  let fp1 := "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  let fp2 := "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
  let dxBind : Option KindOwnerBinding := some ⟨"ai.dengxia.reader", fp1⟩
  let emptyBind : Option KindOwnerBinding := some ⟨"ai.dengxia.reader", ""⟩
  let cases : List (String × Option KindOwnerBinding × ProviderIdentity × RefKind × ProviderRun × Bool) :=
    [ ("dengxia_exact_match_running", dxBind, ⟨"ai.dengxia.reader", fp1⟩, .dengxia, .running, true),
      ("dengxia_exact_match_closed", dxBind, ⟨"ai.dengxia.reader", fp1⟩, .dengxia, .pageClosed, true),
      ("dengxia_spoof_same_pkg_other_fp", dxBind, ⟨"ai.dengxia.reader", fp2⟩, .dengxia, .running, true),
      ("dengxia_spoof_other_pkg_same_fp", dxBind, ⟨"dev.fake.dengxia", fp1⟩, .dengxia, .running, true),
      ("dengxia_spoof_both_wrong", dxBind, ⟨"dev.fake.dengxia", fp2⟩, .dengxia, .running, true),
      ("dengxia_spoof_closed_indistinguishable", dxBind, ⟨"dev.fake.dengxia", fp1⟩, .dengxia, .pageClosed, true),
      ("dengxia_spoof_missing_indistinguishable", dxBind, ⟨"dev.fake.dengxia", fp1⟩, .dengxia, .running, false),
      ("dengxia_unregistered_fp_fail_closed", emptyBind, ⟨"ai.dengxia.reader", fp1⟩, .dengxia, .running, true),
      ("dengxia_unregistered_fp_empty_provider", emptyBind, ⟨"ai.dengxia.reader", ""⟩, .dengxia, .running, true),
      ("note_unbound_any_provider_ok", none, ⟨"ai.longe.shiye", fp2⟩, .note, .running, true) ]
  cases.map fun (name, binding, prov, kind, runState, ex) =>
    let ctx : AccessCtx := ⟨1, 10, false, .l2Confidential, .l0Public, true, .active, runState, true⟩
    let obj : TargetObj := ⟨ex, kind, 1, 10, false, .l1Internal, false⟩
    let bindJson := match binding with
      | none => "null"
      | some b => "{\"packageId\":" ++ strJson b.packageId ++ ",\"publisherFingerprint\":" ++ strJson b.publisherFingerprint ++ "}"
    vec "owner" name
      ([("binding", bindJson),
        ("providerPackageId", strJson prov.packageId),
        ("providerFingerprint", strJson prov.publisherFingerprint)] ++ ctxFields ctx ++ objFields obj)
      (outcomeJson (resolveOwnedRef binding prov ctx obj))

def vectorFile : VectorFile :=
  { fileName := "references-vectors.json",
    vectors := resolveVectors ++ replayVectors ++ slotVectors ++ parseVectors ++ ownerVectors }

end Formal.References
