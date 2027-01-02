/-
Longe Host & Workbench · M18 个人远程守护进程与直连工作台：
宿主 R-105 至 R-110、工作台 R-73 至 R-75（D-141，#422、#424）。
先于实现写成，照语义包写。只用标准公理，零 `sorry`，零 `native_decide`。

保持 `Formal.RemoteAccess`（M13 R-73..R-76）独立零退化。

实现到模型的映射表（实现位于 `host/Longe.Core/RemoteDaemonPolicy.cs`）：
  DeviceRole          → RemoteDeviceRole
  AccessMode          → RemoteDaemonAccessMode
  PairingSlotState    → RemotePairingSlotState
  DeviceState         → RemoteDeviceLedgerState
  RemoteTurnState     → RemoteTurnState
  DecisionState       → RemoteDecisionState
  Capability          → RemoteDaemonCapability
  ApprovalKind        → RemoteApprovalKind
  AuthDecision        → RemoteDaemonDecision
  normalizeCap        → RemoteDaemonPolicy.NormalizeCap
  effectiveTurnMode   → RemoteDaemonPolicy.EffectiveTurnMode
  applyRemoteInstr    → RemoteDaemonPolicy.ApplyRemoteInstruction
  applyLocalMode      → RemoteDaemonPolicy.ApplyLocalModeChange
  applyRemoteMode     → RemoteDaemonPolicy.ApplyRemoteModeChange
  approveKindCheck    → RemoteDaemonPolicy.CheckApproveKind
  authorize           → RemoteDaemonPolicy.Authorize
  resolveDecision     → RemoteDaemonPolicy.ResolveDecision
  pairingHello        → RemoteDaemonPolicy.PairingHello
  pairingFinish       → RemoteDaemonPolicy.PairingFinish
  pairingOwnerConfirm → RemoteDaemonPolicy.PairingOwnerConfirm
  pairingCancel       → RemoteDaemonPolicy.PairingCancel
  pairingExpire       → RemoteDaemonPolicy.PairingExpire
  updateDevice        → RemoteDaemonPolicy.UpdateDevice
  revokeDevice        → RemoteDaemonPolicy.RevokeDevice
  emergencyDisconnect → RemoteDaemonPolicy.EmergencyDisconnect
  consumeChallenge    → RemoteDaemonPolicy.ConsumeChallenge
-/
namespace Formal.RemoteDaemon

inductive CallerKind where
  | localUi
  | localCliAdmin
  | localLg
  | remoteDirect
  deriving DecidableEq, Repr

inductive DeviceRole where
  | viewer
  | operator
  deriving DecidableEq, Repr

inductive AccessMode where
  | plan
  | ask
  | acceptEdits
  | full
  deriving DecidableEq, Repr

def modeRank : AccessMode → Nat
  | .plan => 0
  | .ask => 1
  | .acceptEdits => 2
  | .full => 3

def modeLe (a b : AccessMode) : Bool :=
  decide (modeRank a ≤ modeRank b)

def modeMin (a b : AccessMode) : AccessMode :=
  if modeRank a ≤ modeRank b then a else b

/-- D-141：设备档位上限缺省或非法值一律按 `ask` 处理。 -/
def normalizeCap : Option AccessMode → AccessMode
  | none => .ask
  | some .plan => .ask
  | some .ask => .ask
  | some .acceptEdits => .acceptEdits
  | some .full => .full

-- ============================================================================
-- 1. 配对槽位状态机（R-106）
-- ============================================================================

inductive PairingSlotState where
  | pending
  | handshaking
  | awaitingConfirm
  | completed
  | cancelled
  | expired
  | failedClosed
  deriving DecidableEq, Repr

def isPairingTerminal : PairingSlotState → Bool
  | .completed => true
  | .cancelled => true
  | .expired => true
  | .failedClosed => true
  | _ => false

structure PairingSlot where
  state : PairingSlotState
  failCount : Nat
  requireConfirm : Bool
  finishDigest : Option String
  deviceId : Option String
  createdCount : Nat
  deriving DecidableEq, Repr

def pairingHello (slot : PairingSlot) (helloMacValid : Bool) : PairingSlot :=
  if !helloMacValid then
    slot
  else
    match slot.state with
    | .pending => { slot with state := .handshaking }
    | .handshaking => slot
    | _ => slot

inductive PairingFinishOutcome where
  | completed (deviceId : String)
  | awaitingConfirm
  | rejected
  | failedClosed
  deriving DecidableEq, Repr

def pairingFinish (slot : PairingSlot) (confirmValid popSigValid persisted : Bool)
    (digest deviceId : String) : PairingSlot × PairingFinishOutcome :=
  match slot.state with
  | .handshaking =>
    if !confirmValid || !popSigValid then
      let nf := slot.failCount + 1
      if nf ≥ 3 then
        ({ slot with state := .failedClosed, failCount := nf }, .failedClosed)
      else
        ({ slot with failCount := nf }, .rejected)
    else if slot.requireConfirm then
      ({ slot with state := .awaitingConfirm, finishDigest := some digest, deviceId := some deviceId },
        .awaitingConfirm)
    else if persisted then
      ({ slot with
          state := .completed
          finishDigest := some digest
          deviceId := some deviceId
          createdCount := slot.createdCount + 1 },
        .completed deviceId)
    else
      (slot, .rejected)
  | .awaitingConfirm =>
    if slot.finishDigest == some digest then
      (slot, .awaitingConfirm)
    else
      (slot, .rejected)
  | .completed =>
    if slot.finishDigest == some digest then
      match slot.deviceId with
      | some id => (slot, .completed id)
      | none => (slot, .rejected)
    else
      (slot, .rejected)
  | _ => (slot, .rejected)

def pairingOwnerConfirm (slot : PairingSlot) (approved persisted : Bool) : PairingSlot × PairingFinishOutcome :=
  match slot.state with
  | .awaitingConfirm =>
    if !approved then
      ({ slot with state := .cancelled }, .rejected)
    else if persisted then
      match slot.deviceId with
      | some id =>
        ({ slot with state := .completed, createdCount := slot.createdCount + 1 }, .completed id)
      | none => ({ slot with state := .failedClosed }, .failedClosed)
    else
      (slot, .rejected)
  | _ => (slot, .rejected)

def pairingCancel (slot : PairingSlot) : PairingSlot :=
  if isPairingTerminal slot.state then slot else { slot with state := .cancelled }

def pairingExpire (slot : PairingSlot) : PairingSlot :=
  if isPairingTerminal slot.state then slot else { slot with state := .expired }

-- ============================================================================
-- 2. 设备账本状态机（R-107）
-- ============================================================================

inductive DeviceState where
  | active
  | revoked
  deriving DecidableEq, Repr

structure DeviceRecord where
  deviceId : String
  gen : Nat
  role : DeviceRole
  maxMode : Option AccessMode
  workspaceAllowed : Bool
  state : DeviceState
  deriving DecidableEq, Repr

structure RemoteSession where
  deviceId : String
  sessionGen : Nat
  active : Bool
  deriving DecidableEq, Repr

def deviceLive (devices : List DeviceRecord) (s : RemoteSession) : Bool :=
  s.active && devices.any fun d =>
    d.deviceId == s.deviceId && d.state == .active && d.gen == s.sessionGen

def updateOne (targetId : String) (newRole : DeviceRole) (newCap : Option AccessMode)
    (newWsAllowed : Bool) (d : DeviceRecord) : DeviceRecord :=
  if d.deviceId == targetId && d.state == .active then
    { d with gen := d.gen + 1, role := newRole, maxMode := newCap, workspaceAllowed := newWsAllowed }
  else d

def updateDevice (devices : List DeviceRecord) (targetId : String) (newRole : DeviceRole)
    (newCap : Option AccessMode) (newWsAllowed : Bool) : List DeviceRecord :=
  devices.map (updateOne targetId newRole newCap newWsAllowed)

def revokeOne (targetId : String) (d : DeviceRecord) : DeviceRecord :=
  if d.deviceId == targetId then
    { d with state := .revoked, gen := d.gen + 1 }
  else d

def revokeDevice (devices : List DeviceRecord) (targetId : String) : List DeviceRecord :=
  devices.map (revokeOne targetId)

def emergencyDisconnect (devices : List DeviceRecord) : List DeviceRecord :=
  devices.map fun d => { d with state := .revoked, gen := d.gen + 1 }

-- ============================================================================
-- 3. 单次挑战池（R-107）
-- ============================================================================

inductive ChallengeState where
  | openChallenge
  | consumed
  | expired
  deriving DecidableEq, Repr

structure ChallengeEntry where
  challengeId : String
  deviceId : String
  sessionGen : Nat
  expiresAt : Nat
  state : ChallengeState
  deriving DecidableEq, Repr

def consumeChallenge (pool : List ChallengeEntry) (cid : String) (now : Nat) :
    List ChallengeEntry × Bool :=
  match pool with
  | [] => ([], false)
  | e :: rest =>
    if e.challengeId == cid then
      if e.state == .openChallenge && decide (now < e.expiresAt) then
        ({ e with state := .consumed } :: rest, true)
      else
        (e :: rest, false)
    else
      let (rest', ok) := consumeChallenge rest cid now
      (e :: rest', ok)

-- ============================================================================
-- 4. 远端回合状态、授权门与绑定审批 CAS（R-108、工作台 R-73..R-75）
-- ============================================================================

inductive RemoteTurnState where
  | localOnly
  | clamped (deviceId : String) (gen : Nat) (cap : AccessMode) (seq : Nat)
  | released (accessSeq : Nat)
  deriving DecidableEq, Repr

inductive Capability where
  | readHost
  | readProjects
  | readWorkbench
  | streamEvents
  | createSession
  | mutateSession
  | submitTurn
  | steerTurn
  | stopTurn
  | answerInterview
  | routeModel
  | changeAccess
  | approveDecision
  | rejectDecision
  | terminalHub
  | editModelKey
  | addFolderGrant
  | appInstall
  | appUninstall
  | developerPack
  | remoteSettingsAdmin
  deriving DecidableEq, Repr

def isForbiddenHostCap : Capability → Bool
  | .terminalHub => true
  | .editModelKey => true
  | .addFolderGrant => true
  | .appInstall => true
  | .appUninstall => true
  | .developerPack => true
  | .remoteSettingsAdmin => true
  | _ => false

def isMutatingCap : Capability → Bool
  | .createSession => true
  | .mutateSession => true
  | .submitTurn => true
  | .steerTurn => true
  | .stopTurn => true
  | .answerInterview => true
  | .routeModel => true
  | .changeAccess => true
  | .approveDecision => true
  | .rejectDecision => true
  | _ => false

inductive ApprovalKind where
  | fileWrite
  | fileCreate
  | command
  | projectPlan
  | projectPlanAmend
  | networkOnce
  | networkSession
  | resourceWrite
  | liupei
  | taskBoard
  deriving DecidableEq, Repr

def isAllowedRemoteApproveKind : ApprovalKind → Bool
  | .fileWrite => true
  | .fileCreate => true
  | .command => true
  | .projectPlan => true
  | .projectPlanAmend => true
  | .networkOnce => true
  | .networkSession => false
  | .resourceWrite => false
  | .liupei => false
  | .taskBoard => false

inductive AuthDecision where
  | allow
  | allowClamped (effectiveMode : AccessMode)
  | allowConfirmed
  | denyDisabled
  | denyRevoked
  | denyStaleSession
  | denyRole
  | denyWorkspace
  | denyContent
  | denyCapability
  | denySandboxRelax
  | denyExecutorRestricted
  | denyNeedsConfirmation
  | denyStaleDecision
  deriving DecidableEq, Repr

def isDecisionAllowed : AuthDecision → Bool
  | .allow => true
  | .allowClamped _ => true
  | .allowConfirmed => true
  | _ => false

/-- R-74：计算回合当前有效档位；`Clamped` 恒为 `min(stored, normalizeCap(cap))`。 -/
def effectiveTurnMode (stored : AccessMode) : RemoteTurnState → AccessMode
  | .localOnly => stored
  | .clamped _ _ cap _ => modeMin stored (normalizeCap (some cap))
  | .released _ => stored

/-- R-74：远端指令（`submit`/`steer`/`answer`/计划批准）使回合进入或维持 `Clamped`，多设备取最严上限。 -/
def applyRemoteInstr (turn : RemoteTurnState) (deviceId : String) (gen : Nat)
    (capOpt : Option AccessMode) (seq : Nat) : RemoteTurnState :=
  let nextCap := normalizeCap capOpt
  match turn with
  | .clamped _ _ prevCap _ =>
    .clamped deviceId gen (modeMin (normalizeCap (some prevCap)) nextCap) seq
  | .localOnly => .clamped deviceId gen nextCap seq
  | .released _ => .clamped deviceId gen nextCap seq

structure LocalModeChangeResult where
  nextTurn : RemoteTurnState
  nextStored : AccessMode
  releasedPending : Bool
  stale : Bool
  deriving DecidableEq, Repr

/-- R-74（Q8）：本机改档；只有远端指令之后的本机改档且来源设备未被吊销才能进入 `Released`。 -/
def applyLocalMode (turn : RemoteTurnState) (stored target : AccessMode)
    (actionSeq expectedSeq latestRemoteSeq : Nat) (sourceDeviceRevoked : Bool) : LocalModeChangeResult :=
  if expectedSeq ≠ latestRemoteSeq then
    { nextTurn := turn, nextStored := stored, releasedPending := false, stale := true }
  else if target == .plan then
    { nextTurn := turn, nextStored := .plan, releasedPending := false, stale := false }
  else if target == .ask then
    { nextTurn := turn, nextStored := .ask, releasedPending := false, stale := false }
  else
    match turn with
    | .clamped _ _ _ rseq =>
      if decide (rseq < actionSeq) && !sourceDeviceRevoked then
        { nextTurn := .released actionSeq, nextStored := target, releasedPending := true, stale := false }
      else
        { nextTurn := turn, nextStored := target, releasedPending := false, stale := false }
    | .localOnly =>
      { nextTurn := .localOnly, nextStored := target, releasedPending := true, stale := false }
    | .released _ =>
      { nextTurn := turn, nextStored := target, releasedPending := true, stale := false }

/-- R-74：远端改档检查（升到 `acceptEdits`/`full` 须 `confirmed`、`seqMatch` 且不超过设备上限）。 -/
def applyRemoteMode (role : DeviceRole) (capOpt : Option AccessMode) (target : AccessMode)
    (confirmed seqMatch : Bool) : AuthDecision :=
  match role with
  | .viewer => .denyRole
  | .operator =>
    let cap := normalizeCap capOpt
    match target with
    | .plan => .allow
    | .ask => .allow
    | .acceptEdits | .full =>
      if !modeLe target cap then .denyCapability
      else if !confirmed then .denyNeedsConfirmation
      else if !seqMatch then .denyStaleDecision
      else .allowConfirmed

/-- R-75：远端结构化审批种类、附带升档、沙箱放宽与转后台检查。 -/
def approveKindCheck (role : DeviceRole) (capOpt : Option AccessMode) (approve : Bool)
    (kind : ApprovalKind) (planExecMode carryMode : Option AccessMode)
    (sandboxRelax continueInBackground revise confirmed : Bool) : AuthDecision :=
  match role with
  | .viewer => .denyRole
  | .operator =>
    if !approve then
      .allowConfirmed
    else if revise then
      .denyCapability
    else if !isAllowedRemoteApproveKind kind then
      .denyCapability
    else
      let cap := normalizeCap capOpt
      if sandboxRelax && cap != .full then .denySandboxRelax
      else if continueInBackground && cap != .full then .denyCapability
      else
        match kind with
        | .projectPlan =>
          match planExecMode with
          | none => .denyNeedsConfirmation
          | some m =>
            if !modeLe m cap then .denyCapability
            else if carryMode.isSome then .denyCapability
            else .allowConfirmed
        | .fileWrite | .fileCreate | .command =>
          match carryMode with
          | none => .allowConfirmed
          | some m =>
            if !modeLe m cap then .denyCapability
            else if (m == .acceptEdits || m == .full) && !confirmed then .denyNeedsConfirmation
            else .allowConfirmed
        | _ =>
          if carryMode.isSome then .denyCapability else .allowConfirmed

inductive DecisionState where
  | pending
  | approved (byDevice : String) (gen : Nat)
  | rejected (byDevice : String) (gen : Nat)
  | superseded
  deriving DecidableEq, Repr

/-- R-75：待审卡原子 CAS；仅前态为 `pending` 且设备存活、绑定匹配时首写者胜出执行一次。 -/
def resolveDecision (cur : DecisionState) (approve bindingMatch live : Bool)
    (deviceId : String) (gen : Nat) : DecisionState × Bool :=
  match cur with
  | .pending =>
    if !live || !bindingMatch then
      (.pending, false)
    else if approve then
      (.approved deviceId gen, true)
    else
      (.rejected deviceId gen, true)
  | other => (other, false)

structure AuthRequest where
  enabled : Bool
  storagePaused : Bool
  caller : CallerKind
  cap : Capability
  contentRestricted : Bool
  executorRestricted : Bool
  storedMode : AccessMode
  turnState : RemoteTurnState
  session : RemoteSession
  devices : List DeviceRecord
  deriving DecidableEq, Repr

def findDevice (devices : List DeviceRecord) (id : String) : Option DeviceRecord :=
  devices.find? fun d => d.deviceId == id

/-- R-105..R-109、工作台 R-73..R-75：单一授权门函数。 -/
def authorize (req : AuthRequest) : AuthDecision :=
  match req.caller with
  | .localUi => .allow
  | .localCliAdmin => .allow
  | .localLg =>
    if req.cap == .remoteSettingsAdmin then .denyCapability else .allow
  | .remoteDirect =>
    if !req.enabled || req.storagePaused then .denyDisabled
    else if isForbiddenHostCap req.cap then .denyCapability
    else
      match findDevice req.devices req.session.deviceId with
      | none => .denyRevoked
      | some d =>
        if d.state == .revoked then .denyRevoked
        else if !req.session.active || d.gen != req.session.sessionGen then .denyStaleSession
        else if !d.workspaceAllowed then .denyWorkspace
        else if req.contentRestricted then .denyContent
        else if d.role == .viewer && isMutatingCap req.cap then .denyRole
        else if req.executorRestricted && isMutatingCap req.cap && req.cap != .stopTurn then .denyExecutorRestricted
        else
          let eff := effectiveTurnMode req.storedMode req.turnState
          match req.turnState with
          | .clamped _ _ _ _ => .allowClamped eff
          | _ => .allow

-- ============================================================================
-- 5. 核心不变量定理（19 条，零 sorry，零 native_decide，仅标准公理）
-- ============================================================================

-- T1 (R-73): viewer 角色下任意写、控、改档、审批操作恒被拒。
theorem viewer_never_mutates (req : AuthRequest) (d : DeviceRecord)
    (hc : req.caller = .remoteDirect)
    (hfind : findDevice req.devices req.session.deviceId = some d)
    (hrole : d.role = .viewer)
    (hmut : isMutatingCap req.cap = true) :
    isDecisionAllowed (authorize req) = false := by
  unfold authorize
  rw [hc]
  cases req.enabled <;> cases req.storagePaused <;> cases isForbiddenHostCap req.cap
  all_goals simp [hfind, hrole, hmut, isDecisionAllowed]
  by_cases hgen : d.gen = req.session.sessionGen
  · cases d.state <;> cases req.session.active <;> cases d.workspaceAllowed <;> cases req.contentRestricted <;>
      simp [hgen]
  · cases d.state <;> cases req.session.active <;> cases d.workspaceAllowed <;> cases req.contentRestricted <;>
      simp [hgen]

-- T2 (R-106): 不知道配对码（helloMac 不合法）的 hello 既不改变槽位状态也不增加失败次数。
theorem unauthenticated_hello_is_inert (slot : PairingSlot) :
    pairingHello slot false = slot := by
  rfl

-- T3 (R-74): Clamped 状态下有效档位恒 <= stored 且恒 <= normalizeCap(cap)；
-- 且 cap 低于 full 时有效档位永不为 full。
theorem clamped_mode_bounded (stored cap : AccessMode) (dev : String) (gen seq : Nat) :
    modeRank (effectiveTurnMode stored (.clamped dev gen cap seq)) ≤ modeRank stored ∧
    modeRank (effectiveTurnMode stored (.clamped dev gen cap seq)) ≤ modeRank (normalizeCap (some cap)) ∧
    (normalizeCap (some cap) ≠ .full → effectiveTurnMode stored (.clamped dev gen cap seq) ≠ .full) := by
  cases stored <;> cases cap <;> simp [effectiveTurnMode, normalizeCap, modeMin, modeRank]

-- T4 (D-141): 账本缺失 maxMode 时按 ask 计算上限，绝不放行 full 或 acceptEdits。
theorem missing_max_mode_defaults_to_ask :
    normalizeCap none = .ask ∧ modeLe .acceptEdits (normalizeCap none) = false ∧ modeLe .full (normalizeCap none) = false := by
  decide

-- T5 (R-74, Q8): 从 Clamped 出发，只有日志序号严格晚于最近远端指令的本机改档（且序号未过期、来源设备未吊销）
-- 才能进入 Released；存储档位原本已是 full 或 actionSeq ≤ rseq 均不能放开。
theorem release_requires_later_local_action (dev : String) (gen seq : Nat) (cap stored target : AccessMode)
    (actionSeq expectedSeq latestRemoteSeq : Nat) (revoked : Bool)
    (hrel : (applyLocalMode (.clamped dev gen cap seq) stored target actionSeq expectedSeq latestRemoteSeq revoked).nextTurn
      = .released actionSeq) :
    expectedSeq = latestRemoteSeq ∧ seq < actionSeq ∧ revoked = false ∧
    (target = .acceptEdits ∨ target = .full) := by
  unfold applyLocalMode at hrel
  by_cases hseq : expectedSeq = latestRemoteSeq
  · simp [hseq] at hrel
    cases target with
    | plan => simp at hrel
    | ask => simp at hrel
    | acceptEdits =>
      simp at hrel
      by_cases hlt : seq < actionSeq
      · cases revoked
        · exact ⟨hseq, hlt, rfl, Or.inl rfl⟩
        · simp [hlt] at hrel
      · simp [hlt] at hrel
    | full =>
      simp at hrel
      by_cases hlt : seq < actionSeq
      · cases revoked
        · exact ⟨hseq, hlt, rfl, Or.inr rfl⟩
        · simp [hlt] at hrel
      · simp [hlt] at hrel
  · simp [hseq] at hrel

-- T6 (R-74, Q1): 远端升到 acceptEdits 或 full 须带确认、序号匹配且不超过设备上限，否则恒拒。
theorem remote_raise_bounded (role : DeviceRole) (capOpt : Option AccessMode) (target : AccessMode)
    (confirmed seqMatch : Bool)
    (hhigh : target = .acceptEdits ∨ target = .full)
    (ha : isDecisionAllowed (applyRemoteMode role capOpt target confirmed seqMatch) = true) :
    role = .operator ∧ modeLe target (normalizeCap capOpt) = true ∧ confirmed = true ∧ seqMatch = true := by
  cases role with
  | viewer => simp [applyRemoteMode, isDecisionAllowed] at ha
  | operator =>
    rcases hhigh with rfl | rfl
    · unfold applyRemoteMode at ha
      cases hle : modeLe .acceptEdits (normalizeCap capOpt) <;> cases confirmed <;> cases seqMatch <;>
        simp [hle, isDecisionAllowed] at ha
      exact ⟨rfl, rfl, rfl, rfl⟩
    · unfold applyRemoteMode at ha
      cases hle : modeLe .full (normalizeCap capOpt) <;> cases confirmed <;> cases seqMatch <;>
        simp [hle, isDecisionAllowed] at ha
      exact ⟨rfl, rfl, rfl, rfl⟩

-- T7 (R-74, Q8): 满足条件的本机改档（acceptEdits/full）合法放开，进入 Released 并放行新档位覆盖的待审项。
theorem local_release_takes_effect (dev : String) (gen rseq : Nat) (cap stored target : AccessMode)
    (actionSeq : Nat) (hhigh : target = .acceptEdits ∨ target = .full) (hlt : rseq < actionSeq) :
    let res := applyLocalMode (.clamped dev gen cap rseq) stored target actionSeq rseq rseq false
    res.nextTurn = .released actionSeq ∧ res.nextStored = target ∧ res.releasedPending = true ∧ res.stale = false := by
  rcases hhigh with rfl | rfl <;> simp [applyLocalMode, hlt]

-- T8 (R-74): 本机改为 plan 恒立即收紧，绝不放行待审项。
theorem local_plan_always_tightens (turn : RemoteTurnState) (stored : AccessMode)
    (actionSeq seq : Nat) (revoked : Bool) :
    let res := applyLocalMode turn stored .plan actionSeq seq seq revoked
    res.nextStored = .plan ∧ res.releasedPending = false ∧ res.stale = false := by
  simp [applyLocalMode]

-- T9 (R-74): Released 之后任一远端指令必然重新进入 Clamped。
theorem remote_instruction_reclamps (accessSeq : Nat) (dev : String) (gen seq : Nat)
    (capOpt : Option AccessMode) :
    applyRemoteInstr (.released accessSeq) dev gen capOpt seq =
      .clamped dev gen (normalizeCap capOpt) seq := by
  rfl

-- T10 (R-75): 远端批准只可能作用于封闭种类表；禁行种类恒拒；sandboxRelax/continueInBackground 仅限 full 上限；
-- projectPlan 必带不超上限的执行档位；revise 恒拒。
theorem remote_approve_kinds_closed (role : DeviceRole) (capOpt : Option AccessMode)
    (kind : ApprovalKind) (planExecMode carryMode : Option AccessMode)
    (sandboxRelax continueInBackground revise confirmed : Bool)
    (ha : isDecisionAllowed (approveKindCheck role capOpt true kind planExecMode carryMode
      sandboxRelax continueInBackground revise confirmed) = true) :
    role = .operator ∧
    revise = false ∧
    isAllowedRemoteApproveKind kind = true ∧
    (sandboxRelax = true → normalizeCap capOpt = .full) ∧
    (continueInBackground = true → normalizeCap capOpt = .full) := by
  cases role with
  | viewer => simp [approveKindCheck, isDecisionAllowed] at ha
  | operator =>
    cases revise with
    | true => simp [approveKindCheck, isDecisionAllowed] at ha
    | false =>
      cases hk : isAllowedRemoteApproveKind kind with
      | false => simp [approveKindCheck, hk, isDecisionAllowed] at ha
      | true =>
        refine ⟨rfl, rfl, rfl, ?_, ?_⟩
        · intro hsr
          cases hcap : normalizeCap capOpt <;>
            simp [approveKindCheck, hk, hsr, hcap, isDecisionAllowed] at ha ⊢
        · intro hbg
          cases hcap : normalizeCap capOpt <;> cases sandboxRelax <;>
            simp [approveKindCheck, hk, hbg, hcap, isDecisionAllowed] at ha ⊢

-- T11 (R-75): 远端操作设备可拒绝任意待审项（包括禁行批准种类），避免任务卡死。
theorem remote_reject_allows_all_kinds (capOpt : Option AccessMode) (kind : ApprovalKind)
    (planExecMode carryMode : Option AccessMode) (sr bg rev conf : Bool) :
    approveKindCheck .operator capOpt false kind planExecMode carryMode sr bg rev conf = .allowConfirmed := by
  rfl

-- T12 (R-108): 高危宿主管理能力对所有远端角色恒被拒。
theorem forbidden_host_caps_never_allowed (req : AuthRequest)
    (hc : req.caller = .remoteDirect) (hf : isForbiddenHostCap req.cap = true) :
    isDecisionAllowed (authorize req) = false := by
  unfold authorize
  rw [hc]
  cases req.enabled <;> cases req.storagePaused <;> simp [hf, isDecisionAllowed]

-- T13 (R-106): 已完成配对槽位再次调用 finish（无论同摘要重放或异摘要）绝不新建第二台设备，且终态不可重开。
theorem pairing_single_use (slot : PairingSlot) (hdone : isPairingTerminal slot.state = true)
    (cv pv ps : Bool) (digest devId : String) :
    (pairingFinish slot cv pv ps digest devId).1.createdCount = slot.createdCount ∧
    (pairingFinish slot cv pv ps digest devId).1.state = slot.state := by
  cases hs : slot.state <;> simp [isPairingTerminal, hs] at hdone
  · unfold pairingFinish
    simp only [hs]
    by_cases hd : slot.finishDigest = some digest
    · cases slot.deviceId <;> simp [hd, hs]
    · simp [hd, hs]
  · simp [pairingFinish, hs]
  · simp [pairingFinish, hs]
  · simp [pairingFinish, hs]

-- T14 (R-107): 同一挑战号核销成功后，再次核销恒失败（单次原子消费）。
theorem challenge_single_use (pool : List ChallengeEntry) (cid : String) (now1 now2 : Nat)
    (h : (consumeChallenge pool cid now1).2 = true) :
    (consumeChallenge (consumeChallenge pool cid now1).1 cid now2).2 = false := by
  induction pool with
  | nil =>
    simp [consumeChallenge] at h
  | cons e rest ih =>
    by_cases heq : e.challengeId = cid
    · unfold consumeChallenge at h ⊢
      simp [heq] at h ⊢
      by_cases hopen : e.state = .openChallenge ∧ now1 < e.expiresAt
      · simp [hopen, consumeChallenge, heq]
      · simp [hopen] at h
    · have h1 : consumeChallenge (e :: rest) cid now1 =
          (e :: (consumeChallenge rest cid now1).1, (consumeChallenge rest cid now1).2) := by
        simp [consumeChallenge, heq]
      rw [h1] at h ⊢
      simp [consumeChallenge, heq]
      exact ih h

-- T15 (R-106, R-107): 合并定理——配对槽位终态不可再生设备，且已核销挑战永不重放。
theorem pairing_and_challenge_single_use (slot : PairingSlot) (hdone : isPairingTerminal slot.state = true)
    (cv pv ps : Bool) (digest devId : String)
    (pool : List ChallengeEntry) (cid : String) (now1 now2 : Nat)
    (hok : (consumeChallenge pool cid now1).2 = true) :
    (pairingFinish slot cv pv ps digest devId).1.createdCount = slot.createdCount ∧
    (consumeChallenge (consumeChallenge pool cid now1).1 cid now2).2 = false :=
  ⟨(pairing_single_use slot hdone cv pv ps digest devId).1,
   challenge_single_use pool cid now1 now2 hok⟩

-- T16 (R-107): 吊销目标设备后，目标设备的任意 <= oldGen 会话恒不存活，且非目标设备原封不动。
theorem revoke_isolates_target_and_cuts_old_gen (devices : List DeviceRecord) (targetId : String)
    (s : RemoteSession) (other : DeviceRecord)
    (ht : s.deviceId = targetId) (hother : other.deviceId ≠ targetId) :
    deviceLive (revokeDevice devices targetId) s = false ∧
    revokeOne targetId other = other := by
  constructor
  · unfold deviceLive revokeDevice
    cases s.active
    · rfl
    · simp only [Bool.true_and, List.any_map, Function.comp, List.any_eq_false]
      intro d _
      unfold revokeOne
      by_cases hid : d.deviceId = targetId
      · simp [hid, ht]
      · simp [hid, ht]
  · unfold revokeOne
    simp [hother]

-- T17 (R-107): 已吊销设备经过 updateOne 绝不会转回 active（禁止 Revoked → Active）。
theorem revoked_device_never_reactivates (targetId : String) (r : DeviceRole)
    (cap : Option AccessMode) (ws : Bool) (d : DeviceRecord) (hrev : d.state = .revoked) :
    (updateOne targetId r cap ws d).state = .revoked := by
  unfold updateOne
  simp [hrev]

-- T18 (R-74, R-107): 来源设备已吊销时，后续本机改档绝不会把其待审项放行。
theorem revoked_source_not_released_by_local_change (dev : String) (gen rseq : Nat)
    (cap stored target : AccessMode) (actionSeq expectedSeq latestRemoteSeq : Nat) :
    (applyLocalMode (.clamped dev gen cap rseq) stored target actionSeq expectedSeq latestRemoteSeq true).releasedPending = false := by
  unfold applyLocalMode
  by_cases hseq : expectedSeq = latestRemoteSeq
  · cases target <;> simp [hseq]
  · simp [hseq]

-- T19 (R-75): 同一待审 decisionId 在双设备并发提交下，至多一个写者胜出；
-- 绑定不匹配或设备不存活永不胜出。
theorem bound_approval_at_most_once (cur : DecisionState)
    (approve1 bind1 live1 : Bool) (dev1 : String) (gen1 : Nat)
    (approve2 bind2 live2 : Bool) (dev2 : String) (gen2 : Nat) :
    let (s1, won1) := resolveDecision cur approve1 bind1 live1 dev1 gen1
    let (_, won2) := resolveDecision s1 approve2 bind2 live2 dev2 gen2
    (won1 = true → bind1 = true ∧ live1 = true ∧ won2 = false) := by
  cases cur with
  | pending =>
    cases bind1 <;> cases live1 <;> cases approve1 <;>
      simp [resolveDecision]
  | approved _ _ => simp [resolveDecision]
  | rejected _ _ => simp [resolveDecision]
  | superseded => simp [resolveDecision]

end Formal.RemoteDaemon
