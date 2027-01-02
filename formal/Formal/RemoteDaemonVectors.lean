import Formal.RemoteDaemon
import Formal.VectorKit
import Formal.ExhaustiveDomain

/-!
M18 个人远程守护进程与直连工作台模型的确定性向量。
所有期望结果均由 `Formal.RemoteDaemon` 计算产出，绝不手写期望值。
-/
namespace Formal.RemoteDaemon

instance : FiniteDomain DeviceRole where
  all := [.viewer, .operator]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain AccessMode where
  all := [.plan, .ask, .acceptEdits, .full]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain ApprovalKind where
  all :=
    [ .fileWrite, .fileCreate, .command, .projectPlan, .projectPlanAmend,
      .networkOnce, .networkSession, .resourceWrite, .liupei, .taskBoard ]
  complete := by intro x; cases x <;> simp

def callerName : CallerKind → String
  | .localUi => "localUi"
  | .localCliAdmin => "localCliAdmin"
  | .localLg => "localLg"
  | .remoteDirect => "remoteDirect"

def roleName : DeviceRole → String
  | .viewer => "viewer"
  | .operator => "operator"

def modeName : AccessMode → String
  | .plan => "plan"
  | .ask => "ask"
  | .acceptEdits => "acceptEdits"
  | .full => "full"

def optModeName : Option AccessMode → String
  | none => "missing"
  | some m => modeName m

def slotStateName : PairingSlotState → String
  | .pending => "pending"
  | .handshaking => "handshaking"
  | .awaitingConfirm => "awaitingConfirm"
  | .completed => "completed"
  | .cancelled => "cancelled"
  | .expired => "expired"
  | .failedClosed => "failedClosed"

def finishOutcomeName : PairingFinishOutcome → String
  | .completed id => "completed:" ++ id
  | .awaitingConfirm => "awaitingConfirm"
  | .rejected => "rejected"
  | .failedClosed => "failedClosed"

def capName : Capability → String
  | .readHost => "readHost"
  | .readProjects => "readProjects"
  | .readWorkbench => "readWorkbench"
  | .streamEvents => "streamEvents"
  | .createSession => "createSession"
  | .mutateSession => "mutateSession"
  | .submitTurn => "submitTurn"
  | .steerTurn => "steerTurn"
  | .stopTurn => "stopTurn"
  | .answerInterview => "answerInterview"
  | .routeModel => "routeModel"
  | .changeAccess => "changeAccess"
  | .approveDecision => "approveDecision"
  | .rejectDecision => "rejectDecision"
  | .terminalHub => "terminalHub"
  | .editModelKey => "editModelKey"
  | .addFolderGrant => "addFolderGrant"
  | .appInstall => "appInstall"
  | .appUninstall => "appUninstall"
  | .developerPack => "developerPack"
  | .remoteSettingsAdmin => "remoteSettingsAdmin"

def kindName : ApprovalKind → String
  | .fileWrite => "fileWrite"
  | .fileCreate => "fileCreate"
  | .command => "command"
  | .projectPlan => "projectPlan"
  | .projectPlanAmend => "projectPlanAmend"
  | .networkOnce => "networkOnce"
  | .networkSession => "networkSession"
  | .resourceWrite => "resourceWrite"
  | .liupei => "liupei"
  | .taskBoard => "taskBoard"

def authDecisionName : AuthDecision → String
  | .allow => "allow"
  | .allowClamped m => "allowClamped:" ++ modeName m
  | .allowConfirmed => "allowConfirmed"
  | .denyDisabled => "denyDisabled"
  | .denyRevoked => "denyRevoked"
  | .denyStaleSession => "denyStaleSession"
  | .denyRole => "denyRole"
  | .denyWorkspace => "denyWorkspace"
  | .denyContent => "denyContent"
  | .denyCapability => "denyCapability"
  | .denySandboxRelax => "denySandboxRelax"
  | .denyExecutorRestricted => "denyExecutorRestricted"
  | .denyNeedsConfirmation => "denyNeedsConfirmation"
  | .denyStaleDecision => "denyStaleDecision"

def devStateName : DeviceState → String
  | .active => "active"
  | .revoked => "revoked"

def decisionStateName : DecisionState → String
  | .pending => "pending"
  | .approved dev g => s!"approved:{dev}:{g}"
  | .rejected dev g => s!"rejected:{dev}:{g}"
  | .superseded => "superseded"

def turnStateName : RemoteTurnState → String
  | .localOnly => "localOnly"
  | .clamped _ _ cap _ => "clamped:" ++ modeName cap
  | .released seq => s!"released:{seq}"

def objJson (fields : List (String × String)) : String :=
  "{" ++ String.intercalate "," (fields.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def devJson (d : DeviceRecord) : String :=
  objJson
    [ ("deviceId", strJson d.deviceId)
    , ("gen", natJson d.gen)
    , ("role", strJson (roleName d.role))
    , ("maxMode", strJson (optModeName d.maxMode))
    , ("workspaceAllowed", boolJson d.workspaceAllowed)
    , ("state", strJson (devStateName d.state)) ]

-- 1. 有效档位钳制与缺失上限向量
def turnModeVectors : List String :=
  exhaustiveVectors (α := AccessMode × Option AccessMode) fun (stored, capOpt) =>
    let clamped := applyRemoteInstr .localOnly "dev-1" 1 capOpt 10
    let eff := effectiveTurnMode stored clamped
    vec "effectiveTurnMode" s!"stored={modeName stored}-cap={optModeName capOpt}"
      [("storedMode", strJson (modeName stored)), ("cap", strJson (optModeName capOpt))]
      (strJson (modeName eff))

-- 多设备先后介入取最严上限 + 放开后远端再插话重新钳制
def multiDeviceClampVectors : List String :=
  let cases : List (String × AccessMode × Option AccessMode × Option AccessMode) :=
    [ ("full-then-ask", .full, some .full, some .ask)
    , ("ask-then-full", .full, some .ask, some .full)
    , ("acceptEdits-then-missing", .full, some .acceptEdits, none)
    , ("full-then-acceptEdits", .full, some .full, some .acceptEdits) ]
  cases.map fun (name, stored, c1, c2) =>
    let t1 := applyRemoteInstr .localOnly "dev-a" 1 c1 10
    let t2 := applyRemoteInstr t1 "dev-b" 1 c2 12
    vec "multiDeviceClamp" name
      [("storedMode", strJson (modeName stored)), ("cap1", strJson (optModeName c1)), ("cap2", strJson (optModeName c2))]
      (strJson (modeName (effectiveTurnMode stored t2)))

-- 2. 本机改档放开向量（含原本已是 full 不自动放行、同档重选放行、seq 过期、来源已吊销、plan 收紧）
def localModeVectors : List String :=
  let scenarios : List (String × RemoteTurnState × AccessMode × AccessMode × Nat × Nat × Nat × Bool) :=
    [ ("release-clamped-to-full", .clamped "dev-1" 1 .ask 10, .ask, .full, 11, 10, 10, false)
    , ("reselect-same-full-releases", .clamped "dev-1" 1 .ask 10, .full, .full, 11, 10, 10, false)
    , ("same-seq-not-later", .clamped "dev-1" 1 .ask 10, .full, .full, 10, 10, 10, false)
    , ("stale-seq-new-remote-instr", .clamped "dev-1" 1 .ask 12, .full, .full, 13, 10, 12, false)
    , ("revoked-source-never-releases", .clamped "dev-1" 1 .ask 10, .ask, .full, 11, 10, 10, true)
    , ("local-plan-tightens", .clamped "dev-1" 1 .ask 10, .full, .plan, 11, 10, 10, false)
    , ("local-ask-no-release", .clamped "dev-1" 1 .ask 10, .full, .ask, 11, 10, 10, false)
    , ("release-acceptEdits", .clamped "dev-1" 1 .ask 10, .ask, .acceptEdits, 12, 10, 10, false) ]
  scenarios.map fun (name, turn, stored, target, actSeq, expSeq, latSeq, rev) =>
    let res := applyLocalMode turn stored target actSeq expSeq latSeq rev
    vec "localModeChange" name
      [ ("turnState", strJson (turnStateName turn))
      , ("remoteSeq", natJson (match turn with | .clamped _ _ _ s => s | _ => 0))
      , ("storedMode", strJson (modeName stored))
      , ("targetMode", strJson (modeName target))
      , ("actionSeq", natJson actSeq)
      , ("expectedSeq", natJson expSeq)
      , ("latestRemoteSeq", natJson latSeq)
      , ("sourceRevoked", boolJson rev) ]
      (objJson
        [ ("nextTurn", strJson (turnStateName res.nextTurn))
        , ("nextStored", strJson (modeName res.nextStored))
        , ("releasedPending", boolJson res.releasedPending)
        , ("stale", boolJson res.stale) ])

-- 3. 远端改档向量（含缺确认、超上限、缺失上限、viewer、seq 过期）
def remoteModeVectors : List String :=
  exhaustiveVectors (α := DeviceRole × Option AccessMode × AccessMode × Bool × Bool) fun (role, capOpt, target, conf, seqOk) =>
    vec "remoteModeChange"
      s!"{roleName role}-cap={optModeName capOpt}-to={modeName target}-c={conf}-s={seqOk}"
      [ ("role", strJson (roleName role))
      , ("cap", strJson (optModeName capOpt))
      , ("target", strJson (modeName target))
      , ("confirmed", boolJson conf)
      , ("seqMatch", boolJson seqOk) ]
      (strJson (authDecisionName (applyRemoteMode role capOpt target conf seqOk)))

-- 4. 远端审批种类与沙箱放宽/转后台/夹带 mode/revise 向量
def approveKindVectors : List String :=
  let caps : List (Option AccessMode) := [none, some .ask, some .acceptEdits, some .full]
  let kinds : List ApprovalKind :=
    [.fileWrite, .fileCreate, .command, .projectPlan, .projectPlanAmend, .networkOnce,
     .networkSession, .resourceWrite, .liupei, .taskBoard]
  let baseCases :=
    caps.flatMap fun cap =>
      kinds.flatMap fun k =>
        [true, false].map fun approve =>
          let pm : Option AccessMode := if k == .projectPlan then some .ask else none
          let res := approveKindCheck .operator cap approve k pm none false false false true
          vec "approveKind" s!"op-cap={optModeName cap}-app={approve}-{kindName k}"
            [ ("role", strJson "operator"), ("cap", strJson (optModeName cap)), ("approve", boolJson approve)
            , ("kind", strJson (kindName k)), ("planExecMode", strJson (optModeName pm)), ("carryMode", strJson "missing")
            , ("sandboxRelax", boolJson false), ("continueInBackground", boolJson false)
            , ("revise", boolJson false), ("confirmed", boolJson true) ]
            (strJson (authDecisionName res))
  let edgeSpecs : List (String × DeviceRole × Option AccessMode × Bool × ApprovalKind × Option AccessMode × Option AccessMode × Bool × Bool × Bool × Bool) :=
    [ ("viewer-approve-command", .viewer, some .full, true, .command, none, none, false, false, false, true)
    , ("viewer-reject-command", .viewer, some .full, false, .command, none, none, false, false, false, true)
    , ("sandbox-relax-full", .operator, some .full, true, .command, none, none, true, false, false, true)
    , ("sandbox-relax-acceptEdits", .operator, some .acceptEdits, true, .command, none, none, true, false, false, true)
    , ("sandbox-relax-ask", .operator, some .ask, true, .command, none, none, true, false, false, true)
    , ("sandbox-relax-missing", .operator, none, true, .command, none, none, true, false, false, true)
    , ("bg-full", .operator, some .full, true, .command, none, none, false, true, false, true)
    , ("bg-acceptEdits", .operator, some .acceptEdits, true, .command, none, none, false, true, false, true)
    , ("carry-full-cap-full-confirmed", .operator, some .full, true, .command, none, some .full, false, false, false, true)
    , ("carry-full-cap-full-unconfirmed", .operator, some .full, true, .command, none, some .full, false, false, false, false)
    , ("carry-full-cap-ask", .operator, some .ask, true, .command, none, some .full, false, false, false, true)
    , ("carry-mode-on-networkOnce", .operator, some .full, true, .networkOnce, none, some .ask, false, false, false, true)
    , ("plan-exec-exceeds-cap", .operator, some .ask, true, .projectPlan, some .full, none, false, false, false, true)
    , ("plan-exec-missing", .operator, some .full, true, .projectPlan, none, none, false, false, false, true)
    , ("revise-forbidden", .operator, some .full, true, .fileWrite, none, none, false, false, true, true) ]
  let edgeCases := edgeSpecs.map fun (name, r, cap, app, k, pm, cm, sr, bg, rev, conf) =>
    let res := approveKindCheck r cap app k pm cm sr bg rev conf
    vec "approveKind" name
      [ ("role", strJson (roleName r)), ("cap", strJson (optModeName cap)), ("approve", boolJson app)
      , ("kind", strJson (kindName k)), ("planExecMode", strJson (optModeName pm)), ("carryMode", strJson (optModeName cm))
      , ("sandboxRelax", boolJson sr), ("continueInBackground", boolJson bg)
      , ("revise", boolJson rev), ("confirmed", boolJson conf) ]
      (strJson (authDecisionName res))
  baseCases ++ edgeCases

-- 5. 配对槽位向量（含无效 helloMac 洪泛、3 次失败熔断、finish 幂等重发与异字节拒绝、--confirm）
def pairingVectors : List String :=
  let s0 : PairingSlot := ⟨.pending, 0, false, none, none, 0⟩
  let sFlood := pairingHello (pairingHello s0 false) false
  let sHs := pairingHello sFlood true
  let (sFail1, oFail1) := pairingFinish sHs false true true "d1" "dev-1"
  let (sFail2, oFail2) := pairingFinish sFail1 true false true "d1" "dev-1"
  let (sFail3, oFail3) := pairingFinish sFail2 false false true "d1" "dev-1"
  let (sDone, oDone) := pairingFinish sHs true true true "d-ok" "dev-ok"
  let (sReplaySame, oReplaySame) := pairingFinish sDone true true true "d-ok" "dev-new"
  let (sReplayDiff, oReplayDiff) := pairingFinish sDone true true true "d-other" "dev-new"
  let sConf0 : PairingSlot := ⟨.handshaking, 0, true, none, none, 0⟩
  let (sAwait, oAwait) := pairingFinish sConf0 true true true "d-c" "dev-c"
  let (sAwaitReplay, oAwaitReplay) := pairingFinish sAwait true true true "d-c" "dev-c"
  let (sConfDone, oConfDone) := pairingOwnerConfirm sAwait true true
  let (sConfCancel, oConfCancel) := pairingOwnerConfirm sAwait false true
  let rows : List (String × PairingSlot × String) :=
    [ ("unauth-hello-flood", sFlood, "noop")
    , ("valid-hello", sHs, "handshaking")
    , ("fail-1", sFail1, finishOutcomeName oFail1)
    , ("fail-2", sFail2, finishOutcomeName oFail2)
    , ("fail-3-closed", sFail3, finishOutcomeName oFail3)
    , ("finish-ok", sDone, finishOutcomeName oDone)
    , ("finish-idempotent-replay", sReplaySame, finishOutcomeName oReplaySame)
    , ("finish-diff-digest-rejected", sReplayDiff, finishOutcomeName oReplayDiff)
    , ("confirm-await", sAwait, finishOutcomeName oAwait)
    , ("confirm-await-replay", sAwaitReplay, finishOutcomeName oAwaitReplay)
    , ("confirm-approved", sConfDone, finishOutcomeName oConfDone)
    , ("confirm-rejected", sConfCancel, finishOutcomeName oConfCancel) ]
  rows.map fun (name, st, outcome) =>
    vec "pairingTrace" name
      [("case", strJson name)]
      (objJson
        [ ("state", strJson (slotStateName st.state))
        , ("failCount", natJson st.failCount)
        , ("createdCount", natJson st.createdCount)
        , ("outcome", strJson outcome) ])

-- 6. 挑战池单次消费与过期向量
def challengeVectors : List String :=
  let pool0 : List ChallengeEntry := [⟨"c-1", "dev-1", 1, 100, .openChallenge⟩]
  let (pool1, ok1) := consumeChallenge pool0 "c-1" 50
  let (_, okReplay) := consumeChallenge pool1 "c-1" 51
  let (_, okExpired) := consumeChallenge pool0 "c-1" 100
  let (_, okMissing) := consumeChallenge pool0 "c-9" 50
  [ vec "challenge" "first-consume" [("case", strJson "first-consume")] (boolJson ok1)
  , vec "challenge" "replay-denied" [("case", strJson "replay-denied")] (boolJson okReplay)
  , vec "challenge" "expired-denied" [("case", strJson "expired-denied")] (boolJson okExpired)
  , vec "challenge" "missing-denied" [("case", strJson "missing-denied")] (boolJson okMissing) ]

-- 7. 单一授权门与吊销/改代次/双角色/高危能力向量
def authorizeVectors : List String :=
  let devOp : DeviceRecord := ⟨"dev-op", 1, .operator, some .full, true, .active⟩
  let devView : DeviceRecord := ⟨"dev-vw", 1, .viewer, some .ask, true, .active⟩
  let devWsDeny : DeviceRecord := ⟨"dev-ws", 1, .operator, some .full, false, .active⟩
  let baseDevs : List DeviceRecord := [devOp, devView, devWsDeny]
  let updatedDevs := updateDevice baseDevs "dev-op" .viewer (some .ask) true
  let revokedOp := revokeDevice baseDevs "dev-op"
  let emergDevs := emergencyDisconnect baseDevs
  let cases : List (String × AuthRequest) :=
    [ ("disabled", ⟨false, false, .remoteDirect, .readHost, false, false, .ask, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("storage-paused", ⟨true, true, .remoteDirect, .readHost, false, false, .ask, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("forbidden-terminal", ⟨true, false, .remoteDirect, .terminalHub, false, false, .full, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("forbidden-model-key", ⟨true, false, .remoteDirect, .editModelKey, false, false, .full, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("forbidden-folder", ⟨true, false, .remoteDirect, .addFolderGrant, false, false, .full, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("forbidden-install", ⟨true, false, .remoteDirect, .appInstall, false, false, .full, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("forbidden-pack", ⟨true, false, .remoteDirect, .developerPack, false, false, .full, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("forbidden-admin", ⟨true, false, .remoteDirect, .remoteSettingsAdmin, false, false, .full, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("lg-admin-denied", ⟨true, false, .localLg, .remoteSettingsAdmin, false, false, .full, .localOnly, ⟨"dev-op", 1, false⟩, baseDevs⟩)
    , ("cli-admin-allowed", ⟨true, false, .localCliAdmin, .remoteSettingsAdmin, false, false, .full, .localOnly, ⟨"dev-op", 1, false⟩, baseDevs⟩)
    , ("viewer-read-ok", ⟨true, false, .remoteDirect, .readWorkbench, false, false, .full, .localOnly, ⟨"dev-vw", 1, true⟩, baseDevs⟩)
    , ("viewer-submit-denied", ⟨true, false, .remoteDirect, .submitTurn, false, false, .full, .localOnly, ⟨"dev-vw", 1, true⟩, baseDevs⟩)
    , ("viewer-stop-denied", ⟨true, false, .remoteDirect, .stopTurn, false, false, .full, .localOnly, ⟨"dev-vw", 1, true⟩, baseDevs⟩)
    , ("viewer-approve-denied", ⟨true, false, .remoteDirect, .approveDecision, false, false, .full, .localOnly, ⟨"dev-vw", 1, true⟩, baseDevs⟩)
    , ("workspace-forbidden", ⟨true, false, .remoteDirect, .readWorkbench, false, false, .ask, .localOnly, ⟨"dev-ws", 1, true⟩, baseDevs⟩)
    , ("content-forbidden", ⟨true, false, .remoteDirect, .readWorkbench, true, false, .ask, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("executor-restricted-write", ⟨true, false, .remoteDirect, .submitTurn, false, true, .ask, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("executor-restricted-read", ⟨true, false, .remoteDirect, .readWorkbench, false, true, .ask, .localOnly, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("clamped-full-to-ask", ⟨true, false, .remoteDirect, .submitTurn, false, false, .full, .clamped "dev-op" 1 .ask 5, ⟨"dev-op", 1, true⟩, baseDevs⟩)
    , ("updated-old-gen-stale", ⟨true, false, .remoteDirect, .readWorkbench, false, false, .ask, .localOnly, ⟨"dev-op", 1, true⟩, updatedDevs⟩)
    , ("updated-new-gen-viewer-read", ⟨true, false, .remoteDirect, .readWorkbench, false, false, .ask, .localOnly, ⟨"dev-op", 2, true⟩, updatedDevs⟩)
    , ("updated-new-gen-viewer-write", ⟨true, false, .remoteDirect, .submitTurn, false, false, .ask, .localOnly, ⟨"dev-op", 2, true⟩, updatedDevs⟩)
    , ("revoked-target-denied", ⟨true, false, .remoteDirect, .readWorkbench, false, false, .ask, .localOnly, ⟨"dev-op", 1, true⟩, revokedOp⟩)
    , ("revoked-other-unaffected", ⟨true, false, .remoteDirect, .readWorkbench, false, false, .ask, .localOnly, ⟨"dev-vw", 1, true⟩, revokedOp⟩)
    , ("emergency-all-revoked", ⟨true, false, .remoteDirect, .readWorkbench, false, false, .ask, .localOnly, ⟨"dev-vw", 1, true⟩, emergDevs⟩) ]
  cases.map fun (name, req) =>
    vec "authorize" name
      [ ("enabled", boolJson req.enabled)
      , ("storagePaused", boolJson req.storagePaused)
      , ("caller", strJson (callerName req.caller))
      , ("cap", strJson (capName req.cap))
      , ("contentRestricted", boolJson req.contentRestricted)
      , ("executorRestricted", boolJson req.executorRestricted)
      , ("storedMode", strJson (modeName req.storedMode))
      , ("turnState", strJson (turnStateName req.turnState))
      , ("sessionDeviceId", strJson req.session.deviceId)
      , ("sessionGen", natJson req.session.sessionGen)
      , ("sessionActive", boolJson req.session.active)
      , ("devices", listJson devJson req.devices) ]
      (strJson (authDecisionName (authorize req)))

-- 8. 双设备并发审批 CAS 向量
def decisionCasVectors : List String :=
  let (s1, w1) := resolveDecision .pending true true true "dev-a" 1
  let (s2, w2) := resolveDecision s1 true true true "dev-b" 1
  let (sBadHash, wBadHash) := resolveDecision .pending true false true "dev-a" 1
  let (sDead, wDead) := resolveDecision .pending true true false "dev-a" 1
  let (sSup, wSup) := resolveDecision .superseded true true true "dev-a" 1
  [ vec "decisionCas" "first-wins" [("cur", strJson "pending"), ("approve", boolJson true), ("bindingMatch", boolJson true), ("live", boolJson true), ("deviceId", strJson "dev-a"), ("gen", natJson 1)]
      (objJson [("state", strJson (decisionStateName s1)), ("won", boolJson w1)])
  , vec "decisionCas" "second-loses" [("cur", strJson (decisionStateName s1)), ("approve", boolJson true), ("bindingMatch", boolJson true), ("live", boolJson true), ("deviceId", strJson "dev-b"), ("gen", natJson 1)]
      (objJson [("state", strJson (decisionStateName s2)), ("won", boolJson w2)])
  , vec "decisionCas" "bad-hash-denied" [("cur", strJson "pending"), ("approve", boolJson true), ("bindingMatch", boolJson false), ("live", boolJson true), ("deviceId", strJson "dev-a"), ("gen", natJson 1)]
      (objJson [("state", strJson (decisionStateName sBadHash)), ("won", boolJson wBadHash)])
  , vec "decisionCas" "revoked-device-denied" [("cur", strJson "pending"), ("approve", boolJson true), ("bindingMatch", boolJson true), ("live", boolJson false), ("deviceId", strJson "dev-a"), ("gen", natJson 1)]
      (objJson [("state", strJson (decisionStateName sDead)), ("won", boolJson wDead)])
  , vec "decisionCas" "superseded-denied" [("cur", strJson "superseded"), ("approve", boolJson true), ("bindingMatch", boolJson true), ("live", boolJson true), ("deviceId", strJson "dev-a"), ("gen", natJson 1)]
      (objJson [("state", strJson (decisionStateName sSup)), ("won", boolJson wSup)]) ]

def vectorFile : VectorFile :=
  { fileName := "remote-daemon-vectors.json"
    vectors :=
      turnModeVectors ++
      multiDeviceClampVectors ++
      localModeVectors ++
      remoteModeVectors ++
      approveKindVectors ++
      pairingVectors ++
      challengeVectors ++
      authorizeVectors ++
      decisionCasVectors }

end Formal.RemoteDaemon
