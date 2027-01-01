import Formal.TaskBoard
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.TaskBoard

instance : FiniteDomain Column where
  all := [.todo, .doing, .review, .done]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain TurnEnd where
  all := [.completed, .failed, .stopped, .interrupted, .declined, .stepLimit, .budgetLimit]
  complete := by intro x; cases x <;> simp

def colName : Column → String
  | .todo => "todo" | .doing => "doing" | .review => "review" | .done => "done"

def turnEndName : TurnEnd → String
  | .completed => "completed"
  | .failed => "failed"
  | .stopped => "stopped"
  | .interrupted => "interrupted"
  | .declined => "declined"
  | .stepLimit => "step_limit"
  | .budgetLimit => "budget_limit"

def opName : CardOp → String
  | .startDispatch => "start_dispatch"
  | .confirmStarted => "confirm_started"
  | .abortStartFailed => "abort_start_failed"
  | .turnEnded k => s!"turn_ended:{turnEndName k}"
  | .debounceTick => "debounce_tick"
  | .setBlocked => "set_blocked"
  | .clearBlocked => "clear_blocked"
  | .humanFollowUp => "human_follow_up"
  | .humanMove t => s!"human_move:{colName t}"
  | .agentMove t => s!"agent_move:{colName t}"

def outcomeName : StepOutcome → String
  | .applied => "applied"
  | .rejectedStale => "rejected_stale"
  | .rejectedRoleDenied => "rejected_role_denied"
  | .rejectedAlreadyDispatched => "rejected_already_dispatched"
  | .rejectedPreauth => "rejected_preauth"
  | .rejectedQuota => "rejected_quota"
  | .rejectedInvalidTransition => "rejected_invalid_transition"
  | .casAborted => "cas_aborted"

def optNatStr : Option Nat → String
  | none => "none"
  | some n => toString n

def encodeResult (r : StepResult) : String :=
  s!"{outcomeName r.outcome}/{colName r.card.column}/{r.card.revision}/{boolJson r.card.dispatching}/{boolJson r.card.hasActiveSession}/{optNatStr r.card.pendingReviewSeq}/{boolJson r.card.needsYou}/{boolJson r.card.anomaly}/{boolJson r.card.errorReceipt}/{boolJson r.triggersAutoFill}"

def encodeStepVec (name : String) (s : CardState) (op : CardOp) (env : DispatchEnv) : String :=
  let r := stepCard s op env
  vec "stepCard" name
    [("column", strJson (colName s.column)),
     ("revision", natJson s.revision),
     ("dispatching", boolJson s.dispatching),
     ("hasActiveSession", boolJson s.hasActiveSession),
     ("pendingReviewSeq", optNatStr s.pendingReviewSeq |> fun x => if x == "none" then "null" else x),
     ("needsYou", boolJson s.needsYou),
     ("anomaly", boolJson s.anomaly),
     ("errorReceipt", boolJson s.errorReceipt),
     ("cardOp", strJson (opName op)),
     ("preauthorized", boolJson env.preauthorized),
     ("silentFullAccess", boolJson env.silentFullAccess),
     ("autoFill", boolJson env.autoFill),
     ("doingCount", natJson env.doingCount),
     ("effectiveParallel", natJson env.effectiveParallel),
     ("expectedRev", natJson env.expectedRev),
     ("sessionHeadSeq", natJson env.sessionHeadSeq),
     ("turnRunning", boolJson env.turnRunning)]
    (strJson (encodeResult r))

def todoIdle : CardState := ⟨.todo, 1, false, false, none, false, false, false⟩
def doingDispatching : CardState := ⟨.doing, 2, true, false, none, false, false, false⟩
def doingActive : CardState := ⟨.doing, 3, false, true, none, false, false, false⟩
def doingPending : CardState := ⟨.doing, 4, false, true, some 10, false, false, false⟩
def doingBlocked : CardState := ⟨.doing, 5, false, true, none, true, false, false⟩
def reviewCard : CardState := ⟨.review, 6, false, true, none, false, false, false⟩
def doneCard : CardState := ⟨.done, 7, false, true, none, false, false, false⟩

def baseEnv (rev : Nat) : DispatchEnv :=
  ⟨true, false, false, 0, 2, rev, 10, false⟩

def stepVectors : List String :=
  let cases : List (String × CardState × CardOp × DispatchEnv) :=
    [ ("dispatch-ok", todoIdle, .startDispatch, baseEnv 1),
      ("dispatch-stale", todoIdle, .startDispatch, baseEnv 0),
      ("dispatch-no-preauth", todoIdle, .startDispatch, { baseEnv 1 with preauthorized := false }),
      ("dispatch-silent-full", todoIdle, .startDispatch, { baseEnv 1 with silentFullAccess := true }),
      ("dispatch-manual-quota-full", todoIdle, .startDispatch, { baseEnv 1 with doingCount := 1, effectiveParallel := 1 }),
      ("dispatch-autofill-quota-full", todoIdle, .startDispatch, { baseEnv 1 with autoFill := true, doingCount := 2, effectiveParallel := 2 }),
      ("dispatch-autofill-quota-ok", todoIdle, .startDispatch, { baseEnv 1 with autoFill := true, doingCount := 1, effectiveParallel := 2 }),
      ("dispatch-dup-dispatching", doingDispatching, .startDispatch, baseEnv 2),
      ("dispatch-dup-active", doingActive, .startDispatch, baseEnv 3),
      ("dispatch-dup-todo-flag", { todoIdle with hasActiveSession := true }, .startDispatch, baseEnv 1),
      ("dispatch-from-review", reviewCard, .startDispatch, baseEnv 6),
      ("confirm-started-ok", doingDispatching, .confirmStarted, baseEnv 2),
      ("confirm-started-dup", doingActive, .confirmStarted, baseEnv 3),
      ("confirm-started-todo", todoIdle, .confirmStarted, baseEnv 1),
      ("abort-start-ok", doingDispatching, .abortStartFailed, baseEnv 2),
      ("abort-start-active", doingActive, .abortStartFailed, baseEnv 3),
      ("turn-end-completed", doingActive, .turnEnded .completed, { baseEnv 3 with sessionHeadSeq := 12 }),
      ("turn-end-failed", doingActive, .turnEnded .failed, { baseEnv 3 with sessionHeadSeq := 12 }),
      ("turn-end-stopped", doingActive, .turnEnded .stopped, { baseEnv 3 with sessionHeadSeq := 12 }),
      ("turn-end-interrupted", doingActive, .turnEnded .interrupted, { baseEnv 3 with sessionHeadSeq := 12 }),
      ("turn-end-declined", doingActive, .turnEnded .declined, { baseEnv 3 with sessionHeadSeq := 12 }),
      ("turn-end-step-limit", doingActive, .turnEnded .stepLimit, { baseEnv 3 with sessionHeadSeq := 12 }),
      ("turn-end-budget-limit", doingActive, .turnEnded .budgetLimit, { baseEnv 3 with sessionHeadSeq := 12 }),
      ("turn-end-dispatching", doingDispatching, .turnEnded .completed, { baseEnv 2 with sessionHeadSeq := 12 }),
      ("turn-end-in-review", reviewCard, .turnEnded .completed, { baseEnv 6 with sessionHeadSeq := 12 }),
      ("debounce-cas-ok", doingPending, .debounceTick, { baseEnv 4 with sessionHeadSeq := 10, turnRunning := false }),
      ("debounce-cas-seq-bump", doingPending, .debounceTick, { baseEnv 4 with sessionHeadSeq := 11, turnRunning := false }),
      ("debounce-cas-running", doingPending, .debounceTick, { baseEnv 4 with sessionHeadSeq := 10, turnRunning := true }),
      ("debounce-cas-both-mismatch", doingPending, .debounceTick, { baseEnv 4 with sessionHeadSeq := 11, turnRunning := true }),
      ("debounce-no-pending", doingActive, .debounceTick, { baseEnv 3 with sessionHeadSeq := 10, turnRunning := false }),
      ("debounce-in-review", reviewCard, .debounceTick, { baseEnv 6 with sessionHeadSeq := 10, turnRunning := false }),
      ("set-blocked-ok", doingActive, .setBlocked, baseEnv 3),
      ("set-blocked-clears-pending", doingPending, .setBlocked, baseEnv 4),
      ("set-blocked-todo", todoIdle, .setBlocked, baseEnv 1),
      ("clear-blocked-ok", doingBlocked, .clearBlocked, baseEnv 5),
      ("clear-blocked-not-blocked", doingActive, .clearBlocked, baseEnv 3),
      ("followup-review-rework-over-quota", reviewCard, .humanFollowUp, { baseEnv 6 with doingCount := 3, effectiveParallel := 2 }),
      ("followup-review-stale", reviewCard, .humanFollowUp, baseEnv 5),
      ("followup-doing-cancels-debounce", doingPending, .humanFollowUp, baseEnv 4),
      ("followup-todo-invalid", todoIdle, .humanFollowUp, baseEnv 1),
      ("human-move-doing-to-todo", doingActive, .humanMove .todo, baseEnv 3),
      ("human-move-review-to-todo", reviewCard, .humanMove .todo, baseEnv 6),
      ("human-move-sessionless-review", { reviewCard with hasActiveSession := false }, .humanMove .doing, baseEnv 6),
      ("human-move-review-to-doing", reviewCard, .humanMove .doing, { baseEnv 6 with doingCount := 2, effectiveParallel := 2 }),
      ("human-move-review-to-done", reviewCard, .humanMove .done, baseEnv 6),
      ("human-move-doing-to-done-ok", doingActive, .humanMove .done, baseEnv 3),
      ("human-move-doing-to-done-dispatching", doingDispatching, .humanMove .done, baseEnv 2),
      ("human-move-todo-to-done", todoIdle, .humanMove .done, baseEnv 1),
      ("human-move-todo-to-doing-refused", todoIdle, .humanMove .doing, baseEnv 1),
      ("human-move-done-to-todo", doneCard, .humanMove .todo, baseEnv 7),
      ("human-move-done-to-review", doneCard, .humanMove .review, baseEnv 7),
      ("human-move-done-to-doing-refused", doneCard, .humanMove .doing, baseEnv 7),
      ("human-move-same-col", reviewCard, .humanMove .review, baseEnv 6),
      ("human-move-stale", reviewCard, .humanMove .done, baseEnv 5),
      ("agent-move-todo-to-done", todoIdle, .agentMove .done, baseEnv 1),
      ("agent-move-doing-to-done", doingActive, .agentMove .done, baseEnv 3),
      ("agent-move-review-to-done", reviewCard, .agentMove .done, baseEnv 6),
      ("agent-move-doing-to-todo", doingActive, .agentMove .todo, baseEnv 3),
      ("agent-move-doing-to-review", doingActive, .agentMove .review, baseEnv 3),
      ("agent-move-todo-to-doing", todoIdle, .agentMove .doing, baseEnv 1) ]
  cases.map fun (n, s, op, env) => encodeStepVec n s op env

def abnormalVectors : List String :=
  exhaustiveVectors (α := TurnEnd) fun k =>
    vec "isAbnormalTurnEnd" (turnEndName k)
      [("endKind", strJson (turnEndName k))]
      (boolJson (isAbnormalTurnEnd k))

-- Restrict Nat domain explicitly by listing 0..3 for effectiveParallel.
def parallelCases : List String :=
  [0, 1, 2, 3].flatMap fun req =>
    [false, true].flatMap fun isGit =>
      [false, true].flatMap fun canWt =>
        [false, true].map fun isWrite =>
          vec "effectiveParallel"
            s!"{req}-{boolJson isGit}-{boolJson canWt}-{boolJson isWrite}"
            [("requested", natJson req), ("isGitRepo", boolJson isGit),
             ("canCreateWorktree", boolJson canWt), ("isWriteTask", boolJson isWrite)]
            (natJson (effectiveParallel req isGit canWt isWrite))

def ownerName : CardOwner → String
  | .user => "user" | .agent => "agent" | .external => "external"

def ownedStepVectors : List String :=
  let cases : List (String × CardOwner × CardState × CardOp × DispatchEnv × Bool) :=
    [ ("user-start-denied", .user, todoIdle, .startDispatch, baseEnv 1, true),
      ("external-start-denied", .external, todoIdle, .startDispatch, baseEnv 1, true),
      ("user-move-todo-to-doing-ok", .user, todoIdle, .humanMove .doing, baseEnv 1, true),
      ("external-move-todo-to-doing-ok", .external, todoIdle, .humanMove .doing, baseEnv 1, true),
      ("user-move-doing-to-done-ok", .user, { todoIdle with column := .doing, revision := 2 }, .humanMove .done, baseEnv 2, true),
      ("agent-project-mismatch-denied", .agent, todoIdle, .startDispatch, baseEnv 1, false),
      ("agent-project-match-ok", .agent, todoIdle, .startDispatch, baseEnv 1, true),
      ("agent-todo-to-doing-still-must-dispatch", .agent, todoIdle, .humanMove .doing, baseEnv 1, true) ]
  cases.map fun (n, ow, s, op, env, pm) =>
    let r := stepOwnedCard ⟨ow, s⟩ op ⟨env, pm⟩
    vec "stepOwnedCard" n
      [("owner", strJson (ownerName ow)),
       ("column", strJson (colName s.column)),
       ("revision", natJson s.revision),
       ("dispatching", boolJson s.dispatching),
       ("hasActiveSession", boolJson s.hasActiveSession),
       ("pendingReviewSeq", optNatStr s.pendingReviewSeq |> fun x => if x == "none" then "null" else x),
       ("needsYou", boolJson s.needsYou),
       ("anomaly", boolJson s.anomaly),
       ("errorReceipt", boolJson s.errorReceipt),
       ("cardOp", strJson (opName op)),
       ("preauthorized", boolJson env.preauthorized),
       ("silentFullAccess", boolJson env.silentFullAccess),
       ("autoFill", boolJson env.autoFill),
       ("doingCount", natJson env.doingCount),
       ("effectiveParallel", natJson env.effectiveParallel),
       ("expectedRev", natJson env.expectedRev),
       ("sessionHeadSeq", natJson env.sessionHeadSeq),
       ("turnRunning", boolJson env.turnRunning),
       ("projectMatches", boolJson pm)]
      (strJson (encodeResult r))

def siblingTitleVectors : List String :=
  let owners : List CardOwner := [.user, .agent, .external]
  let cols : List Column := [.todo, .doing, .review, .done]
  owners.flatMap fun ow =>
    cols.map fun c =>
      vec "includeSiblingTitle" s!"{ownerName ow}-{colName c}"
        [("owner", strJson (ownerName ow)), ("column", strJson (colName c))]
        (boolJson (includeSiblingTitle ow c))

def vectorFile : VectorFile :=
  { fileName := "taskboard-vectors.json"
    vectors := stepVectors ++ parallelCases ++ abnormalVectors ++ ownedStepVectors ++ siblingTitleVectors }

end Formal.TaskBoard
