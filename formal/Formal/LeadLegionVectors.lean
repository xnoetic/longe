import Formal.LeadLegion
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.LeadLegion

instance : FiniteDomain LeadTool where
  all := [.decompose, .dispatch, .readChildStatus, .followUp, .summarize,
          .writeFile, .editFile, .runCommand, .gitPush]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain AccessTier where
  all := [.plan, .ask, .acceptEdits, .full]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain ChildState where
  all := [.starting, .working, .needsYou, .done, .idle, .error, .stopped, .missing, .cascadeCancelled, .staleUpstream]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain CascadeTrigger where
  all := [.leadStop, .budgetExhausted, .watchdogHalt]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain Formation where
  all := [.relay, .pincer, .race, .cover]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain LegionRole where
  all := [.cmd, .eng, .rev, .sco, .blindTester]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain LegionArtifact where
  all := [.candidateCode, .diff, .acceptanceCriteria, .executorHistory, .executorJustification]
  complete := by intro x; cases x <;> simp

def leadToolName : LeadTool → String
  | .decompose => "decompose"
  | .dispatch => "dispatch"
  | .readChildStatus => "read_child_status"
  | .followUp => "follow_up"
  | .summarize => "summarize"
  | .writeFile => "write_file"
  | .editFile => "edit_file"
  | .runCommand => "run_command"
  | .gitPush => "git_push"

def accessTierName : AccessTier → String
  | .plan => "plan" | .ask => "ask" | .acceptEdits => "acceptEdits" | .full => "full"

def dispatchVerdictName : DispatchVerdict → String
  | .allow eff => "allow:" ++ accessTierName eff
  | .denyNotLead => "deny_not_lead"
  | .denyEscalation => "deny_escalation"
  | .denyDestination => "deny_destination"
  | .denyMissingBrief => "deny_missing_brief"
  | .denyUnsafeParallelWrite => "deny_unsafe_parallel_write"

def childStateName : ChildState → String
  | .starting => "starting"
  | .working => "working"
  | .needsYou => "needs_you"
  | .done => "done"
  | .idle => "idle"
  | .error => "error"
  | .stopped => "stopped"
  | .missing => "missing"
  | .cascadeCancelled => "cascade_cancelled"
  | .staleUpstream => "stale_upstream"

def dependencyVerdictName : DependencyVerdict → String
  | .allow => "allow"
  | .denyMissingUpstream => "deny_missing_upstream"
  | .denyCycle => "deny_cycle"
  | .denyUpstreamNotDone => "deny_upstream_not_done"

def triggerName : CascadeTrigger → String
  | .leadStop => "lead_stop"
  | .budgetExhausted => "budget_exhausted"
  | .watchdogHalt => "watchdog_halt"

def formationName : Formation → String
  | .relay => "relay" | .pincer => "pincer" | .race => "race" | .cover => "cover"

def raceStartName : RaceStartVerdict → String
  | .allow r => "allow:" ++ toString r
  | .denyUnconfirmedOrders => "deny_unconfirmed_orders"
  | .denyInvalidLanes => "deny_invalid_lanes"
  | .denyInsufficientBudget => "deny_insufficient_budget"

def gateVerifyName : GateVerifyVerdict → String
  | .objectivePass => "objective_pass"
  | .objectiveFail => "objective_fail"
  | .gateModifiedManualReview => "gate_modified_manual_review"
  | .staleVersion => "stale_version"

def pushVerdictName : PushVerdict → String
  | .allowLocal => "allow_local"
  | .allowAfterAdoption => "allow_after_adoption"
  | .denyRemotePush => "deny_remote_push"

def roleName : LegionRole → String
  | .cmd => "cmd" | .eng => "eng" | .rev => "rev" | .sco => "sco" | .blindTester => "blind_tester"

def artifactName : LegionArtifact → String
  | .candidateCode => "candidate_code"
  | .diff => "diff"
  | .acceptanceCriteria => "acceptance_criteria"
  | .executorHistory => "executor_history"
  | .executorJustification => "executor_justification"

def leadToolVectors : List String :=
  exhaustiveVectors (α := LeadTool) fun t =>
    vec "leadToolAllowed" (leadToolName t)
      [("tool", strJson (leadToolName t))]
      (boolJson (leadToolAllowed t))

example : leadToolVectors.length = exhaustiveCard LeadTool := exhaustiveVectors_length _

def parallelWriteVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × Bool) fun ((par, wt), lease) =>
    let cw := if par then 2 else 1
    vec "parallelWriteAllowed" s!"cw{cw}-{wt}-{lease}"
      [("concurrentWriters", natJson cw), ("hasIsolatedWorktree", boolJson wt),
       ("hasDisjointLease", boolJson lease)]
      (boolJson (parallelWriteAllowed cw wt lease))

example : parallelWriteVectors.length = exhaustiveCard ((Bool × Bool) × Bool) :=
  exhaustiveVectors_length _

def dispatchVectors : List String :=
  let core : List String :=
    exhaustiveVectors (α := (AccessTier × AccessTier) × (Bool × Bool)) fun ((ceil, req), (wt, lease)) =>
      let cw := 2
      vec "evaluateDispatch" s!"{accessTierName ceil}-{accessTierName req}-wt{wt}-l{lease}"
        [("isLead", boolJson true), ("ceiling", strJson (accessTierName ceil)),
         ("requested", strJson (accessTierName req)), ("destAuthorized", boolJson true),
         ("hasVisibleBrief", boolJson true), ("isWrite", boolJson true),
         ("concurrentWriters", natJson cw), ("hasIsolatedWorktree", boolJson wt),
         ("hasDisjointLease", boolJson lease)]
        (strJson (dispatchVerdictName (evaluateDispatch true ceil req true true true cw wt lease)))
  let guards : List (Bool × AccessTier × AccessTier × Bool × Bool × Bool × Nat × Bool × Bool) :=
    [ (false, .full, .plan, true, true, false, 1, false, false),
      (true, .full, .plan, true, false, false, 1, false, false),
      (true, .full, .plan, false, true, false, 1, false, false),
      (true, .acceptEdits, .full, true, true, false, 1, false, false),
      (true, .ask, .ask, true, true, true, 1, false, false),
      (true, .plan, .plan, true, true, true, 2, false, false),
      (true, .plan, .ask, true, true, false, 1, false, false),
      (true, .ask, .plan, true, true, false, 1, false, false) ]
  let guardVecs : List String :=
    guards.zipIdx.map fun ((il, c, r, da, hb, iw, cw, wt, l), idx) =>
      vec "evaluateDispatch" s!"guard-{idx}"
        [("isLead", boolJson il), ("ceiling", strJson (accessTierName c)),
         ("requested", strJson (accessTierName r)), ("destAuthorized", boolJson da),
         ("hasVisibleBrief", boolJson hb), ("isWrite", boolJson iw),
         ("concurrentWriters", natJson cw), ("hasIsolatedWorktree", boolJson wt),
         ("hasDisjointLease", boolJson l)]
        (strJson (dispatchVerdictName (evaluateDispatch il c r da hb iw cw wt l)))
  core ++ guardVecs

def cascadeVectors : List String :=
  exhaustiveVectors (α := (CascadeTrigger × ChildState) × Bool) fun ((tr, st), pending) =>
    let res := cascadeChild tr ⟨st, pending⟩
    vec "cascadeChild" s!"{triggerName tr}-{childStateName st}-{pending}"
      [("trigger", strJson (triggerName tr)), ("state", strJson (childStateName st)),
       ("hasPendingNeedsYou", boolJson pending)]
      (strJson (childStateName res.state ++ ":" ++ boolJson res.hasPendingNeedsYou))

example : cascadeVectors.length = exhaustiveCard ((CascadeTrigger × ChildState) × Bool) :=
  exhaustiveVectors_length _

def raceStartVectors : List String :=
  let cases : List (Formation × Nat × Nat × Nat × Bool) :=
    [ (.race, 3, 100, 300, true),
      (.race, 3, 100, 299, true),
      (.race, 2, 50, 100, true),
      (.race, 2, 50, 99, true),
      (.race, 1, 100, 500, true),
      (.race, 3, 0, 500, true),
      (.race, 3, 100, 500, false),
      (.relay, 1, 100, 100, true),
      (.relay, 1, 100, 99, true),
      (.pincer, 2, 100, 100, true),
      (.cover, 1, 100, 100, true),
      (.cover, 0, 100, 100, true),
      (.pincer, 2, 100, 500, false) ]
  cases.zipIdx.map fun ((f, l, p, a, c), idx) =>
    vec "evaluateRaceStart" s!"case-{idx}"
      [("formation", strJson (formationName f)), ("lanes", natJson l),
       ("perLaneBudget", natJson p), ("availableBudget", natJson a),
       ("confirmedOrders", boolJson c)]
      (strJson (raceStartName (evaluateRaceStart f l p a c)))

def gateDiffVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × Bool) fun (((gs, te), (so, hz)), mc) =>
    vec "evaluateGateDiff" s!"{gs}-{te}-{so}-{hz}-{mc}"
      [("touchedGateScript", boolJson gs), ("touchedTestExpectation", boolJson te),
       ("touchedStandingOrders", boolJson so), ("hostExitZero", boolJson hz),
       ("modelClaimedPass", boolJson mc)]
      (strJson (gateVerifyName (evaluateGateDiff gs te so hz mc)))

example : gateDiffVectors.length = exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × Bool) :=
  exhaustiveVectors_length _

def pushVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × Bool) fun ((ae, rem), prot) =>
    vec "evaluateRemotePush" s!"{ae}-{rem}-{prot}"
      [("autoExecActive", boolJson ae), ("isRemoteTarget", boolJson rem),
       ("targetIsProtected", boolJson prot)]
      (strJson (pushVerdictName (evaluateRemotePush ae rem prot)))

example : pushVectors.length = exhaustiveCard ((Bool × Bool) × Bool) :=
  exhaustiveVectors_length _

def roleReadVectors : List String :=
  exhaustiveVectors (α := LegionRole × LegionArtifact) fun (r, a) =>
    vec "legionRoleCanRead" s!"{roleName r}-{artifactName a}"
      [("role", strJson (roleName r)), ("artifact", strJson (artifactName a))]
      (boolJson (legionRoleCanRead r a))

example : roleReadVectors.length = exhaustiveCard (LegionRole × LegionArtifact) :=
  exhaustiveVectors_length _

def dependencyDispatchVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × (Bool × Bool)) fun ((hd, ae), (hc, adv)) =>
    vec "evaluateDependencyDispatch" s!"{hd}-{ae}-{hc}-{adv}"
      [("hasDependencies", boolJson hd), ("allUpstreamsExist", boolJson ae),
       ("hasCycle", boolJson hc), ("allUpstreamsDoneVerified", boolJson adv)]
      (strJson (dependencyVerdictName (evaluateDependencyDispatch hd ae hc adv)))

example : dependencyDispatchVectors.length = exhaustiveCard ((Bool × Bool) × (Bool × Bool)) :=
  exhaustiveVectors_length _

def invalidateDownstreamVectors : List String :=
  exhaustiveVectors (α := Bool × ChildState) fun (dep, st) =>
    vec "invalidateDownstream" s!"{dep}-{childStateName st}"
      [("dependsOnReworkedUpstream", boolJson dep), ("state", strJson (childStateName st))]
      (strJson (childStateName (invalidateDownstream dep st)))

example : invalidateDownstreamVectors.length = exhaustiveCard (Bool × ChildState) :=
  exhaustiveVectors_length _

def versionBoundVerifyVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × Bool))
    fun (((gs, te), (so, csha)), ((uver, hz), mc)) =>
      vec "evaluateVersionBoundVerify" s!"{gs}-{te}-{so}-{csha}-{uver}-{hz}-{mc}"
        [("touchedGateScript", boolJson gs), ("touchedTestExpectation", boolJson te),
         ("touchedStandingOrders", boolJson so), ("candidateShaMatches", boolJson csha),
         ("upstreamVersionsMatch", boolJson uver), ("hostExitZero", boolJson hz),
         ("modelClaimedPass", boolJson mc)]
        (strJson (gateVerifyName (evaluateVersionBoundVerify gs te so csha uver hz mc)))

example : versionBoundVerifyVectors.length =
    exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × Bool)) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "lead-legion-vectors.json"
    vectors := leadToolVectors ++ parallelWriteVectors ++ dispatchVectors ++
      dependencyDispatchVectors ++ invalidateDownstreamVectors ++
      cascadeVectors ++ raceStartVectors ++ gateDiffVectors ++
      versionBoundVerifyVectors ++ pushVectors ++ roleReadVectors }

end Formal.LeadLegion
