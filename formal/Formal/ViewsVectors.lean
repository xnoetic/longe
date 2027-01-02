import Formal.Views
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.Views

instance : FiniteDomain ViewPhase where
  all := [.pending, .active, .closed, .revoked]
  complete := by intro p; cases p <;> simp

instance : FiniteDomain ViewAction where
  all := [.attach, .close, .revoke, .deliver]
  complete := by intro a; cases a <;> simp

instance : FiniteDomain LayoutEntryKind where
  all := [.known, .unknown, .forbiddenField]
  complete := by intro k; cases k <;> simp

instance : FiniteDomain AppStatus where
  all := [.active, .absent, .disabled, .removed, .repair]
  complete := by intro s; cases s <;> simp

instance : FiniteDomain WorkspaceStatus where
  all := [.valid, .missing, .revoked]
  complete := by intro s; cases s <;> simp

instance : FiniteDomain TerminalState where
  all := [.none, .running, .exited]
  complete := by intro s; cases s <;> simp

instance : FiniteDomain LeaveTrigger where
  all := [.closeView, .closeLastWindow, .pressEsc, .reopen]
  complete := by intro t; cases t <;> simp

def phaseName : ViewPhase → String
  | .pending => "pending"
  | .active  => "active"
  | .closed  => "closed"
  | .revoked => "revoked"

def actionName : ViewAction → String
  | .attach  => "attach"
  | .close   => "close"
  | .revoke  => "revoke"
  | .deliver => "deliver"

def outcomeName : ViewOutcome → String
  | .accepted          => "accepted"
  | .alreadyActive     => "alreadyActive"
  | .deniedNotAttached => "deniedNotAttached"
  | .deniedClosed      => "deniedClosed"
  | .deniedRevoked     => "deniedRevoked"
  | .staleRevoked      => "staleRevoked"

def entryKindName : LayoutEntryKind → String
  | .known          => "known"
  | .unknown        => "unknown"
  | .forbiddenField => "forbiddenField"

def appStatusName : AppStatus → String
  | .active   => "active"
  | .absent   => "absent"
  | .disabled => "disabled"
  | .removed  => "removed"
  | .repair   => "repair"

def workspaceStatusName : WorkspaceStatus → String
  | .valid   => "valid"
  | .missing => "missing"
  | .revoked => "revoked"

def restoreOutcomeName : RestoreOutcome → String
  | .restore          => "restore"
  | .skipUnknown      => "skipUnknown"
  | .dropForbidden    => "dropForbidden"
  | .dropToManagement => "dropToManagement"
  | .fallbackFocus    => "fallbackFocus"

def terminalStateName : TerminalState → String
  | .none    => "none"
  | .running => "running"
  | .exited  => "exited"

def terminalRestoreName : TerminalRestore → String
  | .hidden     => "hidden"
  | .allowNew   => "allowNew"
  | .reconnect  => "reconnect"
  | .showExited => "showExited"

def leaveTriggerName : LeaveTrigger → String
  | .closeView       => "closeView"
  | .closeLastWindow => "closeLastWindow"
  | .pressEsc        => "pressEsc"
  | .reopen          => "reopen"

def leaveEffectName : LeaveEffect → String
  | .unsubscribeOnly         => "unsubscribeOnly"
  | .listAndAllowDirectLeave => "listAndAllowDirectLeave"
  | .noSideEffect            => "noSideEffect"

def stepVectors : List String :=
  exhaustiveVectors (α := ViewPhase × ViewAction × Bool) fun (p, a, gm) =>
    let (next, out) := step p a gm
    let name := phaseName p ++ "-" ++ actionName a ++ "-" ++ boolJson gm
    vec "step" name
      [("phase", strJson (phaseName p)),
       ("action", strJson (actionName a)),
       ("genMatch", boolJson gm)]
      (strJson (phaseName next ++ "/" ++ outcomeName out))

def restoreLayoutVectors : List String :=
  exhaustiveVectors (α := LayoutEntryKind × AppStatus × WorkspaceStatus × Bool) fun (ek, app, ws, fl) =>
    let out := restoreLayout ek app ws fl
    let name := entryKindName ek ++ "-" ++ appStatusName app ++ "-" ++ workspaceStatusName ws ++ "-" ++ boolJson fl
    vec "restoreLayout" name
      [("entry", strJson (entryKindName ek)),
       ("app", strJson (appStatusName app)),
       ("workspace", strJson (workspaceStatusName ws)),
       ("focusLive", boolJson fl)]
      (strJson (restoreOutcomeName out))

def restoreTerminalVectors : List String :=
  exhaustiveVectors (α := Bool × TerminalState) fun (auth, st) =>
    let out := restoreTerminal auth st
    let name := boolJson auth ++ "-" ++ terminalStateName st
    vec "restoreTerminal" name
      [("authorized", boolJson auth),
       ("state", strJson (terminalStateName st))]
      (strJson (terminalRestoreName out))

def leaveEffectVectors : List String :=
  exhaustiveVectors (α := LeaveTrigger) fun trig =>
    let out := leaveEffect trig
    vec "leaveEffect" (leaveTriggerName trig)
      [("trigger", strJson (leaveTriggerName trig))]
      (strJson (leaveEffectName out))

example : stepVectors.length = exhaustiveCard (ViewPhase × ViewAction × Bool) :=
  exhaustiveVectors_length _

example : restoreLayoutVectors.length = exhaustiveCard (LayoutEntryKind × AppStatus × WorkspaceStatus × Bool) :=
  exhaustiveVectors_length _

example : restoreTerminalVectors.length = exhaustiveCard (Bool × TerminalState) :=
  exhaustiveVectors_length _

example : leaveEffectVectors.length = exhaustiveCard LeaveTrigger :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "views-vectors.json"
    vectors := stepVectors ++ restoreLayoutVectors ++ restoreTerminalVectors ++ leaveEffectVectors }

end Formal.Views
