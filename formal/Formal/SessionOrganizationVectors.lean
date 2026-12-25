import Formal.SessionOrganization
import Formal.VectorKit
import Formal.ExhaustiveDomain

/-!
会话组与会话标签模型的向量（R-56、R-57、R-58，D-106）。期望值全部由 `Formal.SessionOrganization` 算出，不手写。

* `canAdd`：单项目不变量与损坏成员保护（穷举 `Option Ws × Bool × Option Ws` 共 18 格）；
* `reference`：`@` 同组跨未绑定/锚定项目双向摘录作用域（工作区与降级穷举 36 格 + 状态标志穷举 64 格）；
* `preferred`：收起态首选标签解析与确定性平局决胜；
* `flow`：多步状态机轨迹（含跨项目拒收、异项目绑定自动离组、写 `.events` 后崩溃再对账自愈、损坏成员保护、删标签与拆散无悬空引用、未发送意图转正与分叉隔离），在真实 C# `SessionOrganization` 引擎上回放对拍。
-/
namespace Formal.SessionOrganization

inductive Ws where
  | a | b
  deriving DecidableEq, Repr

instance : FiniteDomain Ws where
  all := [.a, .b]
  complete := by intro w; cases w <;> simp

def wsToId : Option Ws → Option WorkspaceId
  | none => none
  | some .a => some 1
  | some .b => some 2

def wsName : Option Ws → String
  | none => "none"
  | some .a => "wsA"
  | some .b => "wsB"

def wsJson : Option Ws → String
  | none => "null"
  | some .a => strJson "wsA"
  | some .b => strJson "wsB"

def wsIdName : Option WorkspaceId → String
  | none => "none"
  | some 1 => "wsA"
  | some 2 => "wsB"
  | some n => s!"ws{n}"

def addResultName : AddWorkspaceResult → String
  | .crossProject => "CROSS_PROJECT"
  | .allow next => "allow:" ++ wsIdName next

def canAddVectors : List String :=
  exhaustiveVectors (α := Option Ws × Bool × Option Ws) fun (anchored, hasBroken, cand) =>
    vec "canAdd" s!"{wsName anchored}-{if hasBroken then "broken" else "clean"}-{wsName cand}"
      [ ("anchored", wsJson anchored)
      , ("hasBroken", boolJson hasBroken)
      , ("candidate", wsJson cand) ]
      (strJson (addResultName (canAddWorkspace (wsToId anchored) hasBroken (wsToId cand))))

example : canAddVectors.length = exhaustiveCard (Option Ws × Bool × Option Ws) := exhaustiveVectors_length _

def refVec (name : String) (srcTut curTut srcArch srcRO curArch curRO : Bool)
    (srcWs curWs : Option Ws) (sameGroup orgBroken : Bool) : String :=
  vec "reference" name
    [ ("srcTutorial", boolJson srcTut)
    , ("curTutorial", boolJson curTut)
    , ("srcArchived", boolJson srcArch)
    , ("srcReadOnly", boolJson srcRO)
    , ("curArchived", boolJson curArch)
    , ("curReadOnly", boolJson curRO)
    , ("srcWorkspace", wsJson srcWs)
    , ("curWorkspace", wsJson curWs)
    , ("sameGroup", boolJson sameGroup)
    , ("orgBroken", boolJson orgBroken) ]
    (boolJson (canReference srcTut curTut srcArch srcRO curArch curRO (wsToId srcWs) (wsToId curWs) sameGroup orgBroken))

def referenceWsVectors : List String :=
  exhaustiveVectors (α := Option Ws × Option Ws × Bool × Bool) fun (srcWs, curWs, sameGroup, orgBroken) =>
    refVec s!"ws-{wsName srcWs}-{wsName curWs}-{if sameGroup then "same" else "diff"}-{if orgBroken then "broken" else "ok"}"
      false false false false false false srcWs curWs sameGroup orgBroken

example : referenceWsVectors.length = exhaustiveCard (Option Ws × Option Ws × Bool × Bool) := exhaustiveVectors_length _

def boolTag (b : Bool) (t f : String) : String := if b then t else f

def referenceStateVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool × Bool × Bool × Bool) fun (st, ct, sa, sr, ca, cr) =>
    refVec s!"state-{boolTag st "t" "n"}{boolTag ct "t" "n"}-{boolTag sa "a" "l"}{boolTag sr "r" "w"}-{boolTag ca "a" "l"}{boolTag cr "r" "w"}"
      st ct sa sr ca cr none (some .a) true false

example : referenceStateVectors.length = exhaustiveCard (Bool × Bool × Bool × Bool × Bool × Bool) := exhaustiveVectors_length _

def objJson (fields : List (String × String)) : String :=
  "{" ++ String.intercalate "," (fields.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def candJson (c : PreferredCandidate) : String :=
  objJson
    [ ("id", natJson c.id)
    , ("archived", boolJson c.archived)
    , ("broken", boolJson c.broken)
    , ("busy", boolJson c.busy)
    , ("pending", boolJson c.pending)
    , ("updated", natJson c.updated)
    , ("hasPreferredTag", boolJson c.hasPreferredTag)
    , ("visible", boolJson c.visible) ]

def preferredCases : List (String × Option TagId × List PreferredCandidate) :=
  [ ("pref-hits-single", some 1,
      [ { id := 1, updated := 100, hasPreferredTag := false }
      , { id := 2, updated := 50, hasPreferredTag := true } ])
  , ("pref-busy-beats-newer", some 1,
      [ { id := 1, updated := 200, hasPreferredTag := true }
      , { id := 2, updated := 100, busy := true, hasPreferredTag := true } ])
  , ("pref-pending-beats-newer", some 1,
      [ { id := 1, updated := 200, hasPreferredTag := true }
      , { id := 2, updated := 100, pending := true, hasPreferredTag := true } ])
  , ("pref-tiebreak-id-asc", some 1,
      [ { id := 3, updated := 100, hasPreferredTag := true }
      , { id := 1, updated := 100, hasPreferredTag := true }
      , { id := 2, updated := 100, hasPreferredTag := true } ])
  , ("pref-archived-falls-back-active", some 1,
      [ { id := 1, archived := true, updated := 300, hasPreferredTag := true }
      , { id := 2, updated := 80, hasPreferredTag := false }
      , { id := 3, updated := 120, hasPreferredTag := false } ])
  , ("pref-broken-falls-back-active", some 1,
      [ { id := 1, broken := true, updated := 300, hasPreferredTag := true }
      , { id := 2, updated := 90, hasPreferredTag := false } ])
  , ("no-pref-picks-urgent-then-updated", none,
      [ { id := 1, updated := 300 }
      , { id := 2, updated := 100, busy := true }
      , { id := 3, updated := 250 } ])
  , ("all-archived-visible-only", some 1,
      [ { id := 1, archived := true, updated := 100, visible := false, hasPreferredTag := true }
      , { id := 2, archived := true, updated := 200, visible := true }
      , { id := 3, archived := true, updated := 150, visible := true } ])
  , ("all-archived-hidden-returns-none", some 1,
      [ { id := 1, archived := true, updated := 100, visible := false }
      , { id := 2, broken := true, updated := 200, visible := true } ])
  , ("empty-group-returns-none", some 1, []) ]

def preferredVectors : List String :=
  preferredCases.map fun (name, pref, cands) =>
    vec "preferred" name
      [ ("preferredTagId", optJson natJson pref)
      , ("candidates", listJson candJson cands) ]
      (optJson natJson (resolvePreferred pref cands))

def optWsIdJson : Option WorkspaceId → String
  | none => "null"
  | some 1 => strJson "wsA"
  | some 2 => strJson "wsB"
  | some n => strJson s!"ws{n}"

def sessionInitJson (sid : SessionId) (s : SessionView) : String :=
  objJson
    [ ("id", natJson sid)
    , ("workspace", optWsIdJson s.workspace)
    , ("archived", boolJson s.archived)
    , ("tutorial", boolJson s.tutorial)
    , ("broken", boolJson s.broken)
    , ("blank", boolJson s.blank) ]

def eventJson : OrgEvent → String
  | .createTag tid => objJson [("do", strJson "createTag"), ("tagId", natJson tid)]
  | .deleteTag tid => objJson [("do", strJson "deleteTag"), ("tagId", natJson tid)]
  | .setSessionTags sid tids => objJson [("do", strJson "setSessionTags"), ("session", natJson sid), ("tags", listJson natJson tids)]
  | .setPendingIntent sid gid tids => objJson [("do", strJson "setPendingIntent"), ("session", natJson sid), ("group", optJson natJson gid), ("tags", listJson natJson tids)]
  | .createGroup gid sids pref => objJson [("do", strJson "createGroup"), ("group", natJson gid), ("sessions", listJson natJson sids), ("preferredTag", optJson natJson pref)]
  | .addToGroup gid sids => objJson [("do", strJson "addToGroup"), ("group", natJson gid), ("sessions", listJson natJson sids)]
  | .removeFromGroup sid => objJson [("do", strJson "removeFromGroup"), ("session", natJson sid)]
  | .disbandGroup gid => objJson [("do", strJson "disbandGroup"), ("group", natJson gid)]
  | .setPreferredTag gid tid => objJson [("do", strJson "setPreferredTag"), ("group", natJson gid), ("tagId", optJson natJson tid)]
  | .linkProject sid ws => objJson [("do", strJson "linkProject"), ("session", natJson sid), ("workspace", optWsIdJson (some ws))]
  | .linkProjectCrashBeforeOrg sid ws => objJson [("do", strJson "linkProjectCrashBeforeOrg"), ("session", natJson sid), ("workspace", optWsIdJson (some ws))]
  | .reconcile => objJson [("do", strJson "reconcile")]
  | .markBroken sid => objJson [("do", strJson "markBroken"), ("session", natJson sid)]
  | .markCatalogBroken => objJson [("do", strJson "markCatalogBroken")]
  | .submitPromote sid => objJson [("do", strJson "submitPromote"), ("session", natJson sid)]
  | .forkSession p c => objJson [("do", strJson "forkSession"), ("parent", natJson p), ("child", natJson c)]

def errName : OrgError → String
  | .readOnly => "READ_ONLY"
  | .badInput => "BAD_INPUT"
  | .conflict => "CONFLICT"
  | .crossProject => "CROSS_PROJECT"

def outName : OrgOut → String
  | .ok => "ok"
  | .err e => errName e

def sortNat : List Nat → List Nat
  | [] => []
  | x :: xs =>
    let sorted := sortNat xs
    let rec insert (v : Nat) : List Nat → List Nat
      | [] => [v]
      | y :: ys => if v ≤ y then v :: y :: ys else y :: insert v ys
    insert x sorted

def summaryOf (w : World) : String :=
  if w.catalog.broken then
    "end:broken=true|G=|T=|P="
  else
    let gIds := sortNat (w.catalog.groups.map (·.id))
    let gParts := gIds.filterMap fun gid =>
      (findGroup w.catalog.groups gid).map fun g =>
        let ms := sortNat (membersOf w.catalog gid)
        let msStr := String.intercalate "," (ms.map toString)
        let prefStr := match g.preferredTagId with | none => "-" | some t => toString t
        s!"g{g.id}:{wsIdName g.anchoredWorkspace}:{prefStr}:[{msStr}]"
    let sIds := sortNat (w.sessions.map (·.1))
    let tParts := sIds.filterMap fun sid =>
      let ts := sortNat (tagsOf w.catalog sid)
      if ts.isEmpty then none
      else some s!"s{sid}=[{String.intercalate "," (ts.map toString)}]"
    let pParts := sIds.filterMap fun sid =>
      (assocGet w.catalog.pendingIntents sid).map fun pi =>
        s!"p{sid}->g{pi.groupId}[{String.intercalate "," ((sortNat pi.tagIds).map toString)}]"
    s!"end:broken=false|G={String.intercalate ";" gParts}|T={String.intercalate ";" tParts}|P={String.intercalate ";" pParts}"

def traceFlow (w : World) : List OrgEvent → List String
  | [] => [summaryOf w]
  | e :: rest =>
    let (w', o) := step w e
    outName o :: traceFlow w' rest

def baseSessions : List (SessionId × SessionView) :=
  [ (1, { workspace := none, updated := 10 })
  , (2, { workspace := some 1, updated := 20 })
  , (3, { workspace := some 2, updated := 30 })
  , (4, { workspace := some 1, updated := 40 })
  , (5, { workspace := none, blank := true, updated := 50 })
  , (6, { workspace := some 1, blank := true, updated := 60 })
  , (7, { workspace := none, tutorial := true, updated := 70 })
  , (8, { workspace := some 1, archived := true, updated := 80 }) ]

def baseWorld : World := { sessions := baseSessions, catalog := {} }

def flows : List (String × List OrgEvent) :=
  [ ("group-unbound-plus-projA-reject-projB",
      [ .createTag 1, .createTag 2
      , .setSessionTags 1 [1], .setSessionTags 2 [2]
      , .createGroup 1 [1, 2] (some 2)
      , .addToGroup 1 [3]
      , .addToGroup 1 [4] ])
  , ("unbound-link-other-project-detaches-keeps-tags",
      [ .createTag 1
      , .setSessionTags 1 [1]
      , .createGroup 1 [1, 2] (some 1)
      , .linkProject 1 2 ])
  , ("unbound-link-same-project-stays",
      [ .createTag 1
      , .setSessionTags 1 [1]
      , .createGroup 1 [1, 2] (some 1)
      , .linkProject 1 1 ])
  , ("crash-after-link-reconcile-heals",
      [ .createTag 1
      , .setSessionTags 1 [1]
      , .createGroup 1 [1, 2] (some 1)
      , .linkProjectCrashBeforeOrg 1 2
      , .reconcile ])
  , ("broken-member-anchored-keeps-anchor",
      [ .createGroup 1 [1, 2] none
      , .markBroken 2
      , .addToGroup 1 [3]
      , .addToGroup 1 [4]
      , .removeFromGroup 4 ])
  , ("broken-member-unanchored-refuses-bound",
      [ .createGroup 1 [1] none
      , .markBroken 1
      , .addToGroup 1 [2] ])
  , ("remove-to-one-keeps-to-zero-disbands",
      [ .createTag 1
      , .createGroup 1 [1, 2] (some 1)
      , .setPendingIntent 5 (some 1) [1]
      , .removeFromGroup 2
      , .removeFromGroup 1 ])
  , ("disband-preserves-tags-clears-pending",
      [ .createTag 1, .createTag 2
      , .setSessionTags 1 [1], .setSessionTags 2 [2]
      , .createGroup 1 [1, 2] (some 2)
      , .setPendingIntent 5 (some 1) [1]
      , .disbandGroup 1 ])
  , ("delete-tag-cleans-all-refs",
      [ .createTag 1, .createTag 2
      , .setSessionTags 1 [1, 2]
      , .createGroup 1 [1, 2] (some 1)
      , .setPendingIntent 5 (some 1) [1, 2]
      , .deleteTag 1 ])
  , ("submit-promotes-pending-and-fork-inherits-group-no-tags",
      [ .createTag 1
      , .setSessionTags 2 [1]
      , .createGroup 1 [2] (some 1)
      , .setPendingIntent 6 (some 1) [1]
      , .submitPromote 6
      , .forkSession 2 9 ])
  , ("tutorial-and-archived-rejected",
      [ .createGroup 1 [7] none
      , .createGroup 1 [8] none
      , .createGroup 1 [2] none
      , .addToGroup 1 [7]
      , .addToGroup 1 [8] ])
  , ("catalog-broken-readonly-link-still-succeeds",
      [ .createTag 1
      , .createGroup 1 [1, 2] (some 1)
      , .markCatalogBroken
      , .createTag 2
      , .disbandGroup 1
      , .linkProject 1 2 ]) ]

def flowVectors : List String :=
  flows.map fun (name, es) =>
    vec "flow" name
      [ ("sessions", listJson (fun (sid, s) => sessionInitJson sid s) baseSessions)
      , ("events", listJson eventJson es) ]
      (listJson strJson (traceFlow baseWorld es))

def vectorFile : VectorFile :=
  { fileName := "session-organization-vectors.json"
    vectors := canAddVectors ++ referenceWsVectors ++ referenceStateVectors ++ preferredVectors ++ flowVectors }

end Formal.SessionOrganization
