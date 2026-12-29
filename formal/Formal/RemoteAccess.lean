/-
Longe Host · M13 个人桌面远端接入：R-73 至 R-76（D-104，#247）。
先于实现写成，照语义包写。只用标准公理，零 `sorry`，零 `native_decide`。

实现到模型的映射表（实现名在 `host/Longe.Core/RemoteAccess.cs`）：
  CallerKind         → RemoteCallerKind
  AccessMode         → RemoteAccessMode
  Capability         → RemoteCapability
  Decision           → RemoteDecision
  isForbiddenRemote  → RemoteAccessPolicy.IsForbiddenForRemote
  effectiveMode      → RemoteAccessPolicy.EffectiveMode
  deviceLive         → RemoteAccessPolicy.IsDeviceLive
  authorize          → RemoteAccessPolicy.Authorize
  revokeDevice       → RemoteAccessPolicy.RevokeDevice
  emergencyDisconnect → RemoteAccessPolicy.EmergencyDisconnect

方向前提：
  * 调用源区分由 Host 认证与隧道入口保证：只有 `LocalServer` 回环且校验通过的 `ui`/`lg` 请求
    被认作 `localUi`/`localLg`；经外连 `relayE2E/v1` 隧道进入的请求一律显式标记为 `remoteTunnel`。
  * `LocalServer` 对非 `127.0.0.1` 的 `Host`/`Origin` 拒收、绑定 `n_r` 的实时断开与持久化原子性
    在 `RemoteAccessIntegrationTests` 中端到端验证。
-/
namespace Formal.RemoteAccess

inductive CallerKind where
  | localUi | localLg | remoteTunnel
  deriving DecidableEq, Repr

inductive AccessMode where
  | readOnly | ask | autoEdit | fullAccess
  deriving DecidableEq, Repr

inductive Capability where
  | readState
  | readSessions
  | sendMessage
  | approveConfirmedCard
  | terminalHub
  | developerPack
  | appInstall
  | appUninstall
  | editModelKey
  | addFolderGrant
  | remoteSettingsAdmin
  deriving DecidableEq, Repr

inductive Decision where
  | allow
  | allowConfirmed
  | denyDisabled
  | denyRevoked
  | denyCapability
  | denyModeEscalation
  | denyNeedsConfirmation
  deriving DecidableEq, Repr

structure DeviceRecord where
  deviceId : String
  gen : Nat
  revoked : Bool
  deriving DecidableEq, Repr

structure TunnelSession where
  deviceId : String
  sessionGen : Nat
  active : Bool
  deriving DecidableEq, Repr

structure AuthRequest where
  enabled : Bool
  caller : CallerKind
  cap : Capability
  requestedMode : AccessMode
  hasSideEffect : Bool
  cardConfirmed : Bool
  targetVersionMatch : Bool
  payloadHashMatch : Bool
  session : TunnelSession
  devices : List DeviceRecord
  deriving DecidableEq, Repr

/-- R-74：远端会话确定性禁用的高危能力上界（对应 HTTP 403 REMOTE_CAPABILITY_FORBIDDEN）。 -/
def isForbiddenRemote : Capability → Bool
  | .terminalHub => true
  | .developerPack => true
  | .appInstall => true
  | .appUninstall => true
  | .editModelKey => true
  | .addFolderGrant => true
  | .remoteSettingsAdmin => true
  | .readState => false
  | .readSessions => false
  | .sendMessage => false
  | .approveConfirmedCard => false

/-- R-75：远端会话的有效访问档位上限锁定为 `ask`，禁止自动进入 `fullAccess`。 -/
def effectiveMode (caller : CallerKind) (requested : AccessMode) : AccessMode :=
  match caller, requested with
  | .remoteTunnel, .fullAccess => .ask
  | .remoteTunnel, .autoEdit => .ask
  | _, m => m

/-- R-76：活跃隧道对应的设备记录必须存在、未吊销、代次严格相等且会话仍活跃。 -/
def deviceLive (devices : List DeviceRecord) (s : TunnelSession) : Bool :=
  s.active && devices.any fun d => d.deviceId == s.deviceId && !d.revoked && d.gen == s.sessionGen

def isAllowed : Decision → Bool
  | .allow => true
  | .allowConfirmed => true
  | _ => false

/-- R-73..R-76：个人桌面远端接入纯授权判定。本地调用源保持原有宿主鉴权，不受远端开关影响。 -/
def authorize (req : AuthRequest) : Decision :=
  match req.caller with
  | .localUi => .allow
  | .localLg => .allow
  | .remoteTunnel =>
    if !req.enabled then .denyDisabled
    else if !deviceLive req.devices req.session then .denyRevoked
    else if isForbiddenRemote req.cap then .denyCapability
    else if req.requestedMode == .fullAccess then .denyModeEscalation
    else if req.hasSideEffect then
      if req.cardConfirmed && req.targetVersionMatch && req.payloadHashMatch then .allowConfirmed
      else .denyNeedsConfirmation
    else .allow

/-- R-76：单设备一键吊销，标记 `revoked := true` 并严格递增配对代次 `gen`。 -/
def revokeOne (targetId : String) (d : DeviceRecord) : DeviceRecord :=
  if d.deviceId == targetId then { d with revoked := true, gen := d.gen + 1 } else d

def revokeDevice (devices : List DeviceRecord) (targetId : String) : List DeviceRecord :=
  devices.map (revokeOne targetId)

/-- R-76：全局紧急断开，吊销全部设备并严格递增每个设备的代次。 -/
def emergencyDisconnect (devices : List DeviceRecord) : List DeviceRecord :=
  devices.map fun d => { d with revoked := true, gen := d.gen + 1 }

/-! ## 定理 -/

-- R-73. 远端接入开关关闭时，任意 `remoteTunnel` 请求均被拒收。
theorem disabled_remote_always_denied (req : AuthRequest)
    (hc : req.caller = .remoteTunnel) (hd : req.enabled = false) :
    authorize req = .denyDisabled := by
  simp [authorize, hc, hd]

-- R-74. 任意高危能力在 `remoteTunnel` 下永远不会被放行。
theorem remote_forbidden_caps_never_allowed (req : AuthRequest)
    (hc : req.caller = .remoteTunnel) (hf : isForbiddenRemote req.cap = true) :
    isAllowed (authorize req) = false := by
  unfold authorize
  rw [hc]
  by_cases he : req.enabled = false
  · simp [he, isAllowed]
  · have he' : req.enabled = true := by cases h : req.enabled <;> simp_all
    by_cases hl : deviceLive req.devices req.session = false
    · simp [he', hl, isAllowed]
    · have hl' : deviceLive req.devices req.session = true := by cases h : deviceLive req.devices req.session <;> simp_all
      simp [he', hl', hf, isAllowed]

-- R-74. 任意被放行的 `remoteTunnel` 请求，能力必然在收窄上界之内（单调不扩权）。
theorem remote_never_exceeds_ceiling (req : AuthRequest)
    (hc : req.caller = .remoteTunnel) (ha : isAllowed (authorize req) = true) :
    isForbiddenRemote req.cap = false := by
  cases hf : isForbiddenRemote req.cap
  · rfl
  · have := remote_forbidden_caps_never_allowed req hc hf
    rw [ha] at this
    exact absurd this (by decide)

-- R-75. 远端会话有效访问档位永远不进入 `fullAccess`。
theorem remote_never_full_access (m : AccessMode) :
    effectiveMode .remoteTunnel m ≠ .fullAccess := by
  cases m <;> decide

-- R-75. 远端请求显式要求 `fullAccess` 时永远不被放行。
theorem remote_full_access_request_never_allowed (req : AuthRequest)
    (hc : req.caller = .remoteTunnel) (hm : req.requestedMode = .fullAccess) :
    isAllowed (authorize req) = false := by
  unfold authorize
  rw [hc]
  cases req.enabled <;> cases deviceLive req.devices req.session <;> cases isForbiddenRemote req.cap <;>
    simp [hm, isAllowed]

-- R-75. 远端有副作用请求唯有携带已确认且绑定目标版本与载荷哈希的确认卡才可放行。
theorem remote_side_effect_requires_bound_confirmation (req : AuthRequest)
    (hc : req.caller = .remoteTunnel) (hs : req.hasSideEffect = true)
    (ha : isAllowed (authorize req) = true) :
    req.cardConfirmed = true ∧ req.targetVersionMatch = true ∧ req.payloadHashMatch = true := by
  unfold authorize at ha
  rw [hc] at ha
  cases he : req.enabled <;> cases hl : deviceLive req.devices req.session <;>
    cases hf : isForbiddenRemote req.cap <;> cases hm : req.requestedMode <;>
    simp [he, hl, hf, hm, hs, isAllowed] at ha
  · cases h1 : req.cardConfirmed <;> cases h2 : req.targetVersionMatch <;> cases h3 : req.payloadHashMatch <;>
      simp [h1, h2, h3] at ha
    exact ⟨rfl, rfl, rfl⟩
  · cases h1 : req.cardConfirmed <;> cases h2 : req.targetVersionMatch <;> cases h3 : req.payloadHashMatch <;>
      simp [h1, h2, h3] at ha
    exact ⟨rfl, rfl, rfl⟩
  · cases h1 : req.cardConfirmed <;> cases h2 : req.targetVersionMatch <;> cases h3 : req.payloadHashMatch <;>
      simp [h1, h2, h3] at ha
    exact ⟨rfl, rfl, rfl⟩

-- R-76. 吊销目标设备后，目标设备的任意会话代次均不再存活。
theorem revoked_device_not_live (devices : List DeviceRecord) (targetId : String) (s : TunnelSession)
    (ht : s.deviceId = targetId) :
    deviceLive (revokeDevice devices targetId) s = false := by
  unfold deviceLive revokeDevice
  cases s.active
  · rfl
  · simp only [Bool.true_and, List.any_map, Function.comp, List.any_eq_false]
    intro d _
    unfold revokeOne
    by_cases hid : d.deviceId = targetId
    · simp [hid, ht]
    · simp [hid, ht]

-- R-76. 吊销设备后，开关开启时目标设备的活跃隧道与在途请求即刻拒收。
theorem revoked_device_always_denied (req : AuthRequest) (targetId : String)
    (hc : req.caller = .remoteTunnel) (he : req.enabled = true)
    (ht : req.session.deviceId = targetId) :
    authorize { req with devices := revokeDevice req.devices targetId } = .denyRevoked := by
  simp [authorize, hc, he, revoked_device_not_live req.devices targetId req.session ht]

-- R-76. 全局紧急断开后，没有任何远端会话保持存活。
theorem emergency_disconnect_kills_all_sessions (devices : List DeviceRecord) (s : TunnelSession) :
    deviceLive (emergencyDisconnect devices) s = false := by
  unfold deviceLive emergencyDisconnect
  cases s.active
  · rfl
  · simp [List.any_map, Function.comp]

-- R-76. 全局紧急断开后，开关开启时任何 `remoteTunnel` 请求均返回 `denyRevoked`。
theorem emergency_disconnect_denies_all_remote (req : AuthRequest)
    (hc : req.caller = .remoteTunnel) (he : req.enabled = true) :
    authorize { req with devices := emergencyDisconnect req.devices } = .denyRevoked := by
  simp [authorize, hc, he, emergency_disconnect_kills_all_sessions]

-- R-76. 单设备吊销严格递增目标代次，且保持其他设备原封不动。
theorem revoke_one_monotone_and_isolated (targetId : String) (d : DeviceRecord) :
    (d.deviceId = targetId → (revokeOne targetId d).gen = d.gen + 1 ∧ (revokeOne targetId d).revoked = true) ∧
    (d.deviceId ≠ targetId → revokeOne targetId d = d) := by
  constructor
  · intro h; simp [revokeOne, h]
  · intro h; simp [revokeOne, h]

-- R-76. 最后一次握手检查与取消、紧急断开和重新开启按主机登记顺序串行。
def ticketCurrent (enabled held : Bool) (now expires expected current : Nat) : Bool :=
  enabled && held && decide (now < expires) && expected == current

theorem expired_ticket_closed (enabled held : Bool) (now expires expected current : Nat)
    (late : expires ≤ now) : ticketCurrent enabled held now expires expected current = false := by
  simp [ticketCurrent, Nat.not_lt.mpr late]

theorem old_ticket_closed_after_reenable (now expires expected current : Nat)
    (changed : expected ≠ current) : ticketCurrent true true now expires expected current = false := by
  simp [ticketCurrent, changed]

-- R-75. 只有同设备、同代次、同动作、仍有效且未消费的本机确认才可传入 authorize。
def boundCard (approved fresh sameDevice sameGen sameAction spent : Bool) : Bool :=
  approved && fresh && sameDevice && sameGen && sameAction && !spent

theorem wrong_action_or_spent (approved fresh sameDevice sameGen : Bool) :
    boundCard approved fresh sameDevice sameGen false false = false ∧
    boundCard approved fresh sameDevice sameGen true true = false := by
  simp [boundCard]

end Formal.RemoteAccess
