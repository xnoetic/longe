import Formal.WorkerLifecycle
import Formal.ExhaustiveDomain
import Formal.VectorKit

/-!
Worker R-9, R-11, D-90 Q1 停用可恢复与离职不可恢复单调禁行模型向量清单
(`worker-lifecycle-vectors.json`)。
覆盖 `lifecycle_step`、`dispatch`、`late_callback`、`routine_check`、`lifecycle_sequence`。
-/
namespace Formal.WorkerLifecycle

instance : FiniteDomain AccountStatus where
  all := [.active, .suspended, .offboarded]
  complete := by intro s; cases s <;> simp

instance : FiniteDomain LifecycleAction where
  all := [.suspend, .restore, .offboard]
  complete := by intro a; cases a <;> simp

instance : FiniteDomain RuntimeOp where
  all := [.newTurn, .toolRead, .toolWrite, .modelCall, .approveCard, .routineDispatch]
  complete := by intro o; cases o <;> simp

instance : FiniteDomain RoutineCheckStatus where
  all := [.confirmedActive, .confirmedInactive, .unreachableOrError]
  complete := by intro s; cases s <;> simp

/-- Representative auth generation values for step transition replay. -/
inductive GenSample where
  | g0 | g1 | g5
  deriving DecidableEq

instance : FiniteDomain GenSample where
  all := [.g0, .g1, .g5]
  complete := by intro g; cases g <;> simp

def genNat : GenSample → Nat
  | .g0 => 0 | .g1 => 1 | .g5 => 5

/-- Representative `(currentAuthGen, tokenOrCallbackGen)` pairs covering match, stale, and future. -/
inductive GenPair where
  | matchZero
  | staleZeroVsOne
  | matchOne
  | futureTwoVsOne
  | staleOneVsTwo
  | matchTwo
  deriving DecidableEq

instance : FiniteDomain GenPair where
  all := [.matchZero, .staleZeroVsOne, .matchOne, .futureTwoVsOne, .staleOneVsTwo, .matchTwo]
  complete := by intro p; cases p <;> simp

def genPairVals : GenPair → Nat × Nat
  | .matchZero => (0, 0)
  | .staleZeroVsOne => (1, 0)
  | .matchOne => (1, 1)
  | .futureTwoVsOne => (1, 2)
  | .staleOneVsTwo => (2, 1)
  | .matchTwo => (2, 2)

def genPairName : GenPair → String
  | .matchZero => "cur0_tok0"
  | .staleZeroVsOne => "cur1_tok0"
  | .matchOne => "cur1_tok1"
  | .futureTwoVsOne => "cur1_tok2"
  | .staleOneVsTwo => "cur2_tok1"
  | .matchTwo => "cur2_tok2"

def statusName : AccountStatus → String
  | .active => "active"
  | .suspended => "suspended"
  | .offboarded => "offboarded"

def actionName : LifecycleAction → String
  | .suspend => "suspend"
  | .restore => "restore"
  | .offboard => "offboard"

def runtimeOpName : RuntimeOp → String
  | .newTurn => "new_turn"
  | .toolRead => "tool_read"
  | .toolWrite => "tool_write"
  | .modelCall => "model_call"
  | .approveCard => "approve_card"
  | .routineDispatch => "routine_dispatch"

def lateOutcomeName : LateCallbackOutcome → String
  | .continueTurn => "continue_turn"
  | .auditOnly => "audit_only"

def routineCheckName : RoutineCheckStatus → String
  | .confirmedActive => "confirmed_active"
  | .confirmedInactive => "confirmed_inactive"
  | .unreachableOrError => "unreachable_or_error"

def routineDecisionName : RoutineDecision → String
  | .run => "run"
  | .disableAndStop => "disable_and_stop"
  | .skipFailClosedPreserveData => "skip_fail_closed_preserve_data"

def recordJson (r : AccountRecord) : String :=
  "{" ++ String.intercalate ","
    [("\"status\":" ++ strJson (statusName r.status)),
     ("\"authGen\":" ++ natJson r.authGen),
     ("\"dataRetained\":" ++ boolJson r.dataRetained)] ++ "}"

def lifecycleStepVectors : List String :=
  exhaustiveVectors (α := (AccountStatus × GenSample) × (Bool × LifecycleAction)) fun
    ((st, g), (ret, act)) =>
      let r : AccountRecord := ⟨st, genNat g, ret⟩
      let next := stepAccount r act
      vec "lifecycle_step"
        (String.intercalate "-" [statusName st, natJson (genNat g), boolJson ret, actionName act])
        [("status", strJson (statusName st)),
         ("authGen", natJson (genNat g)),
         ("dataRetained", boolJson ret),
         ("action", strJson (actionName act))]
        (recordJson next)

example : lifecycleStepVectors.length = exhaustiveCard ((AccountStatus × GenSample) × (Bool × LifecycleAction)) :=
  exhaustiveVectors_length _

def dispatchVectors : List String :=
  exhaustiveVectors (α := AccountStatus × GenPair × RuntimeOp) fun (st, gp, op) =>
    let (curGen, tokGen) := genPairVals gp
    let retained := st != .offboarded
    let r : AccountRecord := ⟨st, curGen, retained⟩
    vec "dispatch"
      (String.intercalate "-" [statusName st, genPairName gp, runtimeOpName op])
      [("status", strJson (statusName st)),
       ("authGen", natJson curGen),
       ("dataRetained", boolJson retained),
       ("tokenGen", natJson tokGen),
       ("runtimeOp", strJson (runtimeOpName op))]
      (boolJson (canDispatch r tokGen op))

example : dispatchVectors.length = exhaustiveCard (AccountStatus × GenPair × RuntimeOp) :=
  exhaustiveVectors_length _

def lateCallbackVectors : List String :=
  exhaustiveVectors (α := AccountStatus × GenPair) fun (st, gp) =>
    let (curGen, cbGen) := genPairVals gp
    let retained := st != .offboarded
    let r : AccountRecord := ⟨st, curGen, retained⟩
    vec "late_callback"
      (String.intercalate "-" [statusName st, genPairName gp])
      [("status", strJson (statusName st)),
       ("authGen", natJson curGen),
       ("dataRetained", boolJson retained),
       ("callbackGen", natJson cbGen)]
      (strJson (lateOutcomeName (handleLateWriteCallback r cbGen)))

example : lateCallbackVectors.length = exhaustiveCard (AccountStatus × GenPair) :=
  exhaustiveVectors_length _

def routineCheckVectors : List String :=
  exhaustiveVectors (α := RoutineCheckStatus) fun s =>
    vec "routine_check" (routineCheckName s)
      [("checkStatus", strJson (routineCheckName s))]
      (strJson (routineDecisionName (evaluateRoutineCheck s)))

example : routineCheckVectors.length = exhaustiveCard RoutineCheckStatus :=
  exhaustiveVectors_length _

def sequenceSamples : List (String × AccountRecord × List LifecycleAction) :=
  [ ("empty-active", ⟨.active, 1, true⟩, []),
    ("suspend-then-restore", ⟨.active, 1, true⟩, [.suspend, .restore]),
    ("two-suspend-restore-cycles", ⟨.active, 1, true⟩, [.suspend, .restore, .suspend, .restore]),
    ("double-suspend-then-restore", ⟨.active, 1, true⟩, [.suspend, .suspend, .restore]),
    ("suspend-double-restore", ⟨.active, 1, true⟩, [.suspend, .restore, .restore]),
    ("restore-active-noop", ⟨.active, 2, true⟩, [.restore]),
    ("active-offboard-restore-irreversible", ⟨.active, 1, true⟩, [.offboard, .restore]),
    ("active-offboard-suspend-restore", ⟨.active, 1, true⟩, [.offboard, .suspend, .restore]),
    ("active-suspend-offboard-restore", ⟨.active, 1, true⟩, [.suspend, .offboard, .restore]),
    ("active-suspend-restore-offboard-restore", ⟨.active, 3, true⟩, [.suspend, .restore, .offboard, .restore]),
    ("suspended-offboard-restore", ⟨.suspended, 2, true⟩, [.offboard, .restore]),
    ("offboarded-restore-noop", ⟨.offboarded, 4, false⟩, [.restore]),
    ("offboarded-suspend-noop", ⟨.offboarded, 4, false⟩, [.suspend]),
    ("offboarded-double-offboard", ⟨.offboarded, 4, false⟩, [.offboard, .offboard]),
    ("offboarded-restore-suspend-restore", ⟨.offboarded, 4, false⟩, [.restore, .suspend, .restore]),
    ("active-zero-gen-suspend-restore", ⟨.active, 0, true⟩, [.suspend, .restore]),
    ("active-no-data-suspend-restore", ⟨.active, 2, false⟩, [.suspend, .restore]),
    ("three-cycles-then-offboard", ⟨.active, 1, true⟩, [.suspend, .restore, .suspend, .restore, .suspend, .restore, .offboard, .restore]) ]

def lifecycleSequenceVectors : List String :=
  sequenceSamples.map fun (name, init, acts) =>
    vec "lifecycle_sequence" name
      [("initialStatus", strJson (statusName init.status)),
       ("initialAuthGen", natJson init.authGen),
       ("initialDataRetained", boolJson init.dataRetained),
       ("actions", listJson (fun a => strJson (actionName a)) acts)]
      (recordJson (runLifecycle init acts))

def vectorFile : VectorFile :=
  { fileName := "worker-lifecycle-vectors.json"
    vectors := lifecycleStepVectors ++ dispatchVectors ++ lateCallbackVectors ++
      routineCheckVectors ++ lifecycleSequenceVectors }

end Formal.WorkerLifecycle
