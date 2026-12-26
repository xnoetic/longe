import Formal.RemoteAccess
import Formal.VectorKit
import Formal.ExhaustiveDomain

/-!
个人桌面远端接入模型的穷尽向量。期望值都由 `Formal.RemoteAccess` 算出，不手写。
-/
namespace Formal.RemoteAccess

instance : FiniteDomain CallerKind where
  all := [.localUi, .localLg, .remoteTunnel]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain AccessMode where
  all := [.readOnly, .ask, .autoEdit, .fullAccess]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain Capability where
  all :=
    [ .readState, .readSessions, .sendMessage, .approveConfirmedCard,
      .terminalHub, .developerPack, .appInstall, .appUninstall,
      .editModelKey, .addFolderGrant, .remoteSettingsAdmin ]
  complete := by intro x; cases x <;> simp

def callerName : CallerKind → String
  | .localUi => "localUi"
  | .localLg => "localLg"
  | .remoteTunnel => "remoteTunnel"

def modeName : AccessMode → String
  | .readOnly => "readOnly"
  | .ask => "ask"
  | .autoEdit => "autoEdit"
  | .fullAccess => "fullAccess"

def capName : Capability → String
  | .readState => "readState"
  | .readSessions => "readSessions"
  | .sendMessage => "sendMessage"
  | .approveConfirmedCard => "approveConfirmedCard"
  | .terminalHub => "terminalHub"
  | .developerPack => "developerPack"
  | .appInstall => "appInstall"
  | .appUninstall => "appUninstall"
  | .editModelKey => "editModelKey"
  | .addFolderGrant => "addFolderGrant"
  | .remoteSettingsAdmin => "remoteSettingsAdmin"

def decisionName : Decision → String
  | .allow => "allow"
  | .allowConfirmed => "allowConfirmed"
  | .denyDisabled => "denyDisabled"
  | .denyRevoked => "denyRevoked"
  | .denyCapability => "denyCapability"
  | .denyModeEscalation => "denyModeEscalation"
  | .denyNeedsConfirmation => "denyNeedsConfirmation"

def devJson (d : DeviceRecord) : String :=
  "{\"deviceId\":" ++ strJson d.deviceId ++ ",\"gen\":" ++ natJson d.gen ++ ",\"revoked\":" ++ boolJson d.revoked ++ "}"

def modeVectors : List String :=
  exhaustiveVectors (α := CallerKind × AccessMode) fun (c, m) =>
    vec "effectiveMode" s!"{callerName c}-{modeName m}"
      [("caller", strJson (callerName c)), ("requestedMode", strJson (modeName m))]
      (strJson (modeName (effectiveMode c m)))

example : modeVectors.length = exhaustiveCard (CallerKind × AccessMode) := exhaustiveVectors_length _

def forbiddenVectors : List String :=
  exhaustiveVectors (α := Capability) fun cap =>
    vec "forbidden" (capName cap) [("cap", strJson (capName cap))] (boolJson (isForbiddenRemote cap))

example : forbiddenVectors.length = exhaustiveCard Capability := exhaustiveVectors_length _

def deviceScenarios : List (String × List DeviceRecord × TunnelSession) :=
  [ ("live", [⟨"dev-1", 1, false⟩, ⟨"dev-2", 2, false⟩], ⟨"dev-1", 1, true⟩),
    ("revoked", [⟨"dev-1", 2, true⟩, ⟨"dev-2", 2, false⟩], ⟨"dev-1", 1, true⟩),
    ("staleGen", [⟨"dev-1", 2, false⟩], ⟨"dev-1", 1, true⟩),
    ("inactive", [⟨"dev-1", 1, false⟩], ⟨"dev-1", 1, false⟩),
    ("missing", [⟨"dev-2", 1, false⟩], ⟨"dev-1", 1, true⟩),
    ("afterRevoke", revokeDevice [⟨"dev-1", 1, false⟩, ⟨"dev-2", 2, false⟩] "dev-1", ⟨"dev-1", 1, true⟩),
    ("otherAfterRevoke", revokeDevice [⟨"dev-1", 1, false⟩, ⟨"dev-2", 2, false⟩] "dev-1", ⟨"dev-2", 2, true⟩),
    ("afterEmergency", emergencyDisconnect [⟨"dev-1", 1, false⟩, ⟨"dev-2", 2, false⟩], ⟨"dev-2", 2, true⟩) ]

def authorizeVectors : List String :=
  deviceScenarios.flatMap fun (sn, devs, sess) =>
    [false, true].flatMap fun en =>
      [Capability.readState, .sendMessage, .terminalHub, .developerPack, .appInstall, .appUninstall, .editModelKey, .addFolderGrant, .remoteSettingsAdmin].flatMap fun cap =>
        [AccessMode.ask, .fullAccess].map fun rm =>
          let req : AuthRequest := ⟨en, .remoteTunnel, cap, rm, false, false, false, false, sess, devs⟩
          let name := s!"{sn}-en={en}-{capName cap}-{modeName rm}"
          vec "authorize" name
            [("enabled", boolJson en), ("caller", strJson "remoteTunnel"), ("cap", strJson (capName cap)),
             ("requestedMode", strJson (modeName rm)), ("hasSideEffect", boolJson false),
             ("cardConfirmed", boolJson false), ("targetVersionMatch", boolJson false), ("payloadHashMatch", boolJson false),
             ("sessionDeviceId", strJson sess.deviceId), ("sessionGen", natJson sess.sessionGen), ("sessionActive", boolJson sess.active),
             ("devices", listJson devJson devs)]
            (strJson (decisionName (authorize req)))

def confirmationVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool × Bool) fun (hs, cc, tv, ph) =>
    let devs : List DeviceRecord := [⟨"dev-1", 1, false⟩]
    let sess : TunnelSession := ⟨"dev-1", 1, true⟩
    let req : AuthRequest := ⟨true, .remoteTunnel, .approveConfirmedCard, .ask, hs, cc, tv, ph, sess, devs⟩
    let name := s!"hs={hs}-cc={cc}-tv={tv}-ph={ph}"
    vec "authorize" name
      [("enabled", boolJson true), ("caller", strJson "remoteTunnel"), ("cap", strJson "approveConfirmedCard"),
       ("requestedMode", strJson "ask"), ("hasSideEffect", boolJson hs),
       ("cardConfirmed", boolJson cc), ("targetVersionMatch", boolJson tv), ("payloadHashMatch", boolJson ph),
       ("sessionDeviceId", strJson sess.deviceId), ("sessionGen", natJson sess.sessionGen), ("sessionActive", boolJson sess.active),
       ("devices", listJson devJson devs)]
      (strJson (decisionName (authorize req)))

example : confirmationVectors.length = exhaustiveCard (Bool × Bool × Bool × Bool) := exhaustiveVectors_length _

def localCallerVectors : List String :=
  [CallerKind.localUi, .localLg].flatMap fun c =>
    [Capability.terminalHub, .developerPack, .editModelKey].map fun cap =>
      let req : AuthRequest := ⟨false, c, cap, .fullAccess, true, false, false, false, ⟨"dev-1", 1, false⟩, []⟩
      vec "authorize" s!"{callerName c}-{capName cap}"
        [("enabled", boolJson false), ("caller", strJson (callerName c)), ("cap", strJson (capName cap)),
         ("requestedMode", strJson "fullAccess"), ("hasSideEffect", boolJson true),
         ("cardConfirmed", boolJson false), ("targetVersionMatch", boolJson false), ("payloadHashMatch", boolJson false),
         ("sessionDeviceId", strJson "dev-1"), ("sessionGen", natJson 1), ("sessionActive", boolJson false),
         ("devices", "[]")]
        (strJson (decisionName (authorize req)))

def vectorFile : VectorFile :=
  { fileName := "remote-access-vectors.json"
    vectors := modeVectors ++ forbiddenVectors ++ authorizeVectors ++ confirmationVectors ++ localCallerVectors }

end Formal.RemoteAccess
