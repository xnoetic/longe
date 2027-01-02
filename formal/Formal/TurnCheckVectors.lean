import Formal.TurnCheck
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.TurnCheck

instance : FiniteDomain ShellWrap where
  all := [.clean, .orElse, .semicolon, .unguardedPipe, .background, .narrowedArgs]
  complete := by intro w; cases w <;> simp

def kindName : StatusKind → String
  | .outOfScopeHit => "out_of_scope_hit"
  | .postWriteFailed => "post_write_failed"
  | .commandFailed => "command_failed"
  | .unverifiedAfterWrite => "unverified_after_write"
  | .planVerifyMissing => "plan_verify_missing"
  | .postWriteZero => "post_write_zero"
  | .commandZero => "command_zero"
  | .readOnly => "read_only"

def toneName : StatusTone → String
  | .danger => "danger"
  | .warning => "warning"
  | .neutral => "neutral"
  | .none => "none"

def wrapName : ShellWrap → String
  | .clean => "clean"
  | .orElse => "or_else"
  | .semicolon => "semicolon"
  | .unguardedPipe => "unguarded_pipe"
  | .background => "background"
  | .narrowedArgs => "narrowed_args"

def classifyVectors : List String :=
  exhaustiveVectors (α := (((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × Bool))) fun
    (((hw, oos), (pwf, hpwc)), ((mpv, acf), hac)) =>
      let (k, t) := classify hw oos pwf hpwc mpv acf hac
      vec "classify"
        (String.intercalate "-" ([hw, oos, pwf, hpwc, mpv, acf, hac].map boolJson))
        [("hasWrites", boolJson hw), ("outOfScopeHit", boolJson oos),
         ("postWriteFailed", boolJson pwf), ("hasPostWriteCmd", boolJson hpwc),
         ("missingPlanVerify", boolJson mpv), ("anyCmdFailed", boolJson acf),
         ("hasAnyCmd", boolJson hac)]
        (strJson (kindName k ++ "/" ++ toneName t))

example : classifyVectors.length = exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × Bool)) :=
  exhaustiveVectors_length _

def verifyVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × (Bool × ShellWrap)) fun
    ((hw, alw), (ez, w)) =>
      vec "verifySatisfied"
        (String.intercalate "-" [boolJson hw, boolJson alw, boolJson ez, wrapName w])
        [("hasWrites", boolJson hw), ("afterLastWrite", boolJson alw),
         ("exitZero", boolJson ez), ("wrap", strJson (wrapName w))]
        (boolJson (verifySatisfied hw alw ez w))

example : verifyVectors.length = exhaustiveCard ((Bool × Bool) × (Bool × ShellWrap)) :=
  exhaustiveVectors_length _

def cleanShellVectors : List String :=
  exhaustiveVectors (α := ShellWrap) fun w =>
    vec "isCleanShell" (wrapName w)
      [("wrap", strJson (wrapName w))]
      (boolJson (isCleanShell w))

example : cleanShellVectors.length = exhaustiveCard ShellWrap :=
  exhaustiveVectors_length _

def workOrderVectors : List String :=
  [0, 1, 2].flatMap fun orders =>
    exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool))) fun
      (((p, m), (f, d)), ((s, pl), (e, n))) =>
        vec "workOrder"
          (String.intercalate "-" ([p, m, f].map boolJson ++ [toString orders] ++ [d, s, pl, e, n].map boolJson))
          [("hasActivePlan", boolJson p), ("missingVerify", boolJson m), ("postWriteFailed", boolJson f),
           ("orders", natJson orders), ("denied", boolJson d), ("stopped", boolJson s),
           ("planMode", boolJson pl), ("exhausted", boolJson e), ("noSandbox", boolJson n)]
          (boolJson (workOrder p m f orders d s pl e n))

def vectorFile : VectorFile :=
  { fileName := "turn-check-vectors.json"
    vectors := classifyVectors ++ verifyVectors ++ cleanShellVectors ++ workOrderVectors }

end Formal.TurnCheck
