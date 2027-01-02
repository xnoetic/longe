/-
Collaboration CR-30..CR-38 · D-105 · #232 · #233.
Lead Coordinator (brain/hands separation, child permission ceiling & destination pre-grant,
parallel write isolation, atomic cascade cancellation) and Legion Standing Squads
(rev vs #68 blindTester boundary, race N-way budget reservation, host-trusted frozen gate
anti-tamper diff verification, deterministic remote git push blocking).

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/LeadCoordinator.cs`） | 模型 |
| --- | --- |
| `LeadLegionDecisions.LeadToolAllowed` | `leadToolAllowed` |
| `LeadLegionDecisions.ParallelWriteAllowed` | `parallelWriteAllowed` |
| `LeadLegionDecisions.EvaluateDispatch` | `evaluateDispatch` |
| `LeadLegionDecisions.EvaluateDependencyDispatch` | `evaluateDependencyDispatch` |
| `LeadLegionDecisions.InvalidateDownstream` | `invalidateDownstream` |
| `LeadLegionDecisions.CascadeChild` | `cascadeChild` |
| `LeadLegionDecisions.EvaluateRaceStart` | `evaluateRaceStart` |
| `LeadLegionDecisions.EvaluateGateDiff` | `evaluateGateDiff` |
| `LeadLegionDecisions.EvaluateVersionBoundVerify` | `evaluateVersionBoundVerify` |
| `LeadLegionDecisions.EvaluateRemotePush` | `evaluateRemotePush` |
| `LeadLegionDecisions.LegionRoleCanRead` | `legionRoleCanRead` |

方向前提

* 本模型证明纯安全与编排不变量；实际文件系统隔离、托管 Worktree（#230）、`WorkItemOwnership` 租约（#71）、
  进程树收割（`entireProcessTree: true`，#231）、`bash set -o pipefail` 冻结命令执行、受控 Git 环境与
  `pre-push` 拦截由 `LeadCoordinatorTests` 与 `LegionSquadTests` 在真实隔离临时仓库上验证。
* `rev` 为零历史知情代码/diff 评审（剥离工兵历史与自我辩解），与 `#68` 的独立盲测体验者（`blindTester`，
  不见 `diff`）严格分离。
-/
namespace Formal.LeadLegion

inductive LeadTool where
  | decompose
  | dispatch
  | readChildStatus
  | followUp
  | summarize
  | writeFile
  | editFile
  | runCommand
  | gitPush
  deriving DecidableEq

/-- CR-30 (#232). Lead physical tool catalog: coordination tools only, zero write/shell/push. -/
def leadToolAllowed : LeadTool → Bool
  | .decompose | .dispatch | .readChildStatus | .followUp | .summarize => true
  | .writeFile | .editFile | .runCommand | .gitPush => false

inductive AccessTier where
  | plan
  | ask
  | acceptEdits
  | full
  deriving DecidableEq

def AccessTier.rank : AccessTier → Nat
  | .plan => 0
  | .ask => 1
  | .acceptEdits => 2
  | .full => 3

def minTier (a b : AccessTier) : AccessTier :=
  if a.rank ≤ b.rank then a else b

inductive DispatchVerdict where
  | allow (effective : AccessTier)
  | denyNotLead
  | denyEscalation
  | denyDestination
  | denyMissingBrief
  | denyUnsafeParallelWrite
  deriving DecidableEq

/-- CR-32 (#232, #71, #230). Two or more concurrent writers require isolated worktrees or disjoint leases. -/
def parallelWriteAllowed (concurrentWriters : Nat) (hasIsolatedWorktree hasDisjointLease : Bool) : Bool :=
  if concurrentWriters < 2 then true
  else hasIsolatedWorktree || hasDisjointLease

/-- CR-31, CR-32 (#232). Child dispatch gate: enforces Lead identity, visible brief, pre-authorized
destination, strict non-escalation against trusted user ceiling, and parallel write isolation. -/
def evaluateDispatch
    (isLead : Bool)
    (ceiling requested : AccessTier)
    (destAuthorized hasVisibleBrief isWrite : Bool)
    (concurrentWriters : Nat)
    (hasIsolatedWorktree hasDisjointLease : Bool) : DispatchVerdict :=
  if !isLead then .denyNotLead
  else if !hasVisibleBrief then .denyMissingBrief
  else if !destAuthorized then .denyDestination
  else if decide (ceiling.rank < requested.rank) then .denyEscalation
  else if isWrite && !parallelWriteAllowed concurrentWriters hasIsolatedWorktree hasDisjointLease then
    .denyUnsafeParallelWrite
  else .allow (minTier ceiling requested)

inductive ChildState where
  | starting
  | working
  | needsYou
  | done
  | idle
  | error
  | stopped
  | missing
  | cascadeCancelled
  | staleUpstream
  deriving DecidableEq

def isInFlight : ChildState → Bool
  | .starting | .working | .needsYou => true
  | .done | .idle | .error | .stopped | .missing | .cascadeCancelled | .staleUpstream => false

inductive DependencyVerdict where
  | allow
  | denyMissingUpstream
  | denyCycle
  | denyUpstreamNotDone
  deriving DecidableEq

/-- CR-31 (#232). Anti-speculation gate on explicit `DependsOnChildIds` information-contract edges:
refuses unknown upstreams, dependency cycles, or any upstream without verified `done` evidence. -/
def evaluateDependencyDispatch
    (hasDependencies allUpstreamsExist hasCycle allUpstreamsDoneVerified : Bool)
    : DependencyVerdict :=
  if !hasDependencies then .allow
  else if !allUpstreamsExist then .denyMissingUpstream
  else if hasCycle then .denyCycle
  else if !allUpstreamsDoneVerified then .denyUpstreamNotDone
  else .allow

/-- CR-32 (#232). Return-path incremental invalidation: when an upstream child is reworked,
only dependent `done` children degrade to `staleUpstream`; independent `done` branches stay `done`. -/
def invalidateDownstream (dependsOnReworkedUpstream : Bool) (current : ChildState) : ChildState :=
  if dependsOnReworkedUpstream && current == .done then .staleUpstream else current

inductive CascadeTrigger where
  | leadStop
  | budgetExhausted
  | watchdogHalt
  deriving DecidableEq

structure ChildEntry where
  state : ChildState
  hasPendingNeedsYou : Bool
  deriving DecidableEq

/-- CR-34 (#232, #231, #71, #72). Atomic cascade cancel: cancels all in-flight children and retracts
all pending `needs_you` approvals while preserving `done` distinct from `cascadeCancelled`. -/
def cascadeChild (_trigger : CascadeTrigger) (child : ChildEntry) : ChildEntry :=
  if isInFlight child.state then
    { state := .cascadeCancelled, hasPendingNeedsYou := false }
  else
    { state := child.state, hasPendingNeedsYou := false }

def cascadeAll (trigger : CascadeTrigger) (children : List ChildEntry) : List ChildEntry :=
  children.map (cascadeChild trigger)

inductive Formation where
  | relay
  | pincer
  | race
  | cover
  deriving DecidableEq

inductive RaceStartVerdict where
  | allow (reservedBudget : Nat)
  | denyUnconfirmedOrders
  | denyInvalidLanes
  | denyInsufficientBudget
  deriving DecidableEq

/-- CR-36 (#233, #71). Race formation reserves `N * perLaneBudget` upfront before starting. -/
def evaluateRaceStart
    (formation : Formation) (lanes perLaneBudget availableBudget : Nat) (confirmedOrders : Bool)
    : RaceStartVerdict :=
  if !confirmedOrders then .denyUnconfirmedOrders
  else match formation with
  | .race =>
      if lanes < 2 || perLaneBudget == 0 then .denyInvalidLanes
      else if lanes * perLaneBudget > availableBudget then .denyInsufficientBudget
      else .allow (lanes * perLaneBudget)
  | _ =>
      if lanes == 0 || perLaneBudget == 0 then .denyInvalidLanes
      else if perLaneBudget > availableBudget then .denyInsufficientBudget
      else .allow perLaneBudget

inductive GateVerifyVerdict where
  | objectivePass
  | objectiveFail
  | gateModifiedManualReview
  | staleVersion
  deriving DecidableEq

/-- CR-37 (#233, #67, #68, D-89). Anti-tamper gate diff verification. Model self-report is ignored. -/
def evaluateGateDiff
    (touchedGateScript touchedTestExpectation touchedStandingOrders hostExitZero _modelClaimedPass : Bool)
    : GateVerifyVerdict :=
  if touchedGateScript || touchedTestExpectation || touchedStandingOrders then
    .gateModifiedManualReview
  else if hostExitZero then .objectivePass
  else .objectiveFail

/-- CR-37 (#233). Version-bound review & host verification: stale candidate SHA or drifted upstream
input versions invalidate prior green checks; gate tampering still escalates to manual review. -/
def evaluateVersionBoundVerify
    (touchedGateScript touchedTestExpectation touchedStandingOrders
     candidateShaMatches upstreamVersionsMatch hostExitZero _modelClaimedPass : Bool)
    : GateVerifyVerdict :=
  if touchedGateScript || touchedTestExpectation || touchedStandingOrders then
    .gateModifiedManualReview
  else if !candidateShaMatches || !upstreamVersionsMatch then
    .staleVersion
  else if hostExitZero then .objectivePass
  else .objectiveFail

inductive PushVerdict where
  | allowLocal
  | allowAfterAdoption
  | denyRemotePush
  deriving DecidableEq

/-- CR-38 (#233). Automated squad execution deterministically blocks every remote git push. -/
def evaluateRemotePush (autoExecActive isRemoteTarget targetIsProtected : Bool) : PushVerdict :=
  if !isRemoteTarget then .allowLocal
  else if autoExecActive then .denyRemotePush
  else if targetIsProtected then .denyRemotePush
  else .allowAfterAdoption

inductive LegionRole where
  | cmd
  | eng
  | rev
  | sco
  | blindTester
  deriving DecidableEq

inductive LegionArtifact where
  | candidateCode
  | diff
  | acceptanceCriteria
  | executorHistory
  | executorJustification
  deriving DecidableEq

/-- CR-35 (#233, #68, D-85, D-98). `rev` is zero-history informed code/diff review (strips executor
history and self-justification); `#68` `blindTester` never sees diff, history or justification. -/
def legionRoleCanRead : LegionRole → LegionArtifact → Bool
  | .cmd, .acceptanceCriteria => true
  | .cmd, _ => false
  | .eng, _ => true
  | .rev, .candidateCode | .rev, .diff | .rev, .acceptanceCriteria => true
  | .rev, .executorHistory | .rev, .executorJustification => false
  | .sco, .candidateCode | .sco, .acceptanceCriteria => true
  | .sco, _ => false
  | .blindTester, .acceptanceCriteria => true
  | .blindTester, _ => false

-- ===== Proofs =====

theorem lead_never_allows_write_or_shell :
    leadToolAllowed .writeFile = false ∧
    leadToolAllowed .editFile = false ∧
    leadToolAllowed .runCommand = false ∧
    leadToolAllowed .gitPush = false := by
  simp [leadToolAllowed]

theorem lead_only_coordination_tools (t : LeadTool) :
    leadToolAllowed t = true ↔
      t = .decompose ∨ t = .dispatch ∨ t = .readChildStatus ∨ t = .followUp ∨ t = .summarize := by
  cases t <;> simp [leadToolAllowed]

theorem escalation_always_denied
    (isLead : Bool) (ceiling requested : AccessTier)
    (destAuthorized hasVisibleBrief isWrite : Bool)
    (concurrentWriters : Nat) (hasIsolatedWorktree hasDisjointLease : Bool)
    (hesc : ceiling.rank < requested.rank) :
    evaluateDispatch isLead ceiling requested destAuthorized hasVisibleBrief isWrite
      concurrentWriters hasIsolatedWorktree hasDisjointLease ≠ .allow (minTier ceiling requested) := by
  unfold evaluateDispatch
  have hdec : decide (ceiling.rank < requested.rank) = true := decide_eq_true hesc
  cases isLead <;> cases hasVisibleBrief <;> cases destAuthorized <;> simp [hdec]

theorem escalation_returns_deny
    (ceiling requested : AccessTier) (isWrite : Bool)
    (concurrentWriters : Nat) (hasIsolatedWorktree hasDisjointLease : Bool)
    (hesc : ceiling.rank < requested.rank) :
    evaluateDispatch true ceiling requested true true isWrite
      concurrentWriters hasIsolatedWorktree hasDisjointLease = .denyEscalation := by
  simp [evaluateDispatch, hesc]

theorem unauthorized_dest_always_denied
    (isLead : Bool) (ceiling requested : AccessTier)
    (hasVisibleBrief isWrite : Bool) (concurrentWriters : Nat)
    (hasIsolatedWorktree hasDisjointLease : Bool) (eff : AccessTier) :
    evaluateDispatch isLead ceiling requested false hasVisibleBrief isWrite
      concurrentWriters hasIsolatedWorktree hasDisjointLease ≠ .allow eff := by
  cases isLead <;> cases hasVisibleBrief <;> simp [evaluateDispatch]

theorem missing_brief_always_denied
    (isLead : Bool) (ceiling requested : AccessTier)
    (destAuthorized isWrite : Bool) (concurrentWriters : Nat)
    (hasIsolatedWorktree hasDisjointLease : Bool) (eff : AccessTier) :
    evaluateDispatch isLead ceiling requested destAuthorized false isWrite
      concurrentWriters hasIsolatedWorktree hasDisjointLease ≠ .allow eff := by
  cases isLead <;> simp [evaluateDispatch]

theorem dispatch_effective_le_min
    (isLead : Bool) (ceiling requested : AccessTier)
    (destAuthorized hasVisibleBrief isWrite : Bool)
    (concurrentWriters : Nat) (hasIsolatedWorktree hasDisjointLease : Bool)
    (eff : AccessTier)
    (h : evaluateDispatch isLead ceiling requested destAuthorized hasVisibleBrief isWrite
      concurrentWriters hasIsolatedWorktree hasDisjointLease = .allow eff) :
    eff.rank ≤ ceiling.rank ∧ eff.rank ≤ requested.rank := by
  unfold evaluateDispatch at h
  cases isLead <;> cases hasVisibleBrief <;> cases destAuthorized <;> simp at h
  by_cases hesc : ceiling.rank < requested.rank
  · simp [hesc] at h
  · have hle : requested.rank ≤ ceiling.rank := Nat.le_of_not_lt hesc
    simp [hesc] at h
    cases isWrite <;> simp at h
    · subst h
      by_cases hcr : ceiling.rank ≤ requested.rank <;> simp [minTier, hcr] <;> omega
    · split at h
      · cases h
      · injection h with heff
        subst heff
        by_cases hcr : ceiling.rank ≤ requested.rank <;> simp [minTier, hcr] <;> omega

theorem parallel_writes_require_worktree_or_disjoint_lease
    (concurrentWriters : Nat) (hasIsolatedWorktree hasDisjointLease : Bool)
    (hpar : 2 ≤ concurrentWriters)
    (h : parallelWriteAllowed concurrentWriters hasIsolatedWorktree hasDisjointLease = true) :
    hasIsolatedWorktree = true ∨ hasDisjointLease = true := by
  unfold parallelWriteAllowed at h
  have hnot : ¬(concurrentWriters < 2) := by omega
  simp [hnot] at h
  exact h

theorem parallel_write_dispatch_denied_without_isolation
    (ceiling requested : AccessTier) (concurrentWriters : Nat)
    (hpar : 2 ≤ concurrentWriters) (hle : requested.rank ≤ ceiling.rank) :
    evaluateDispatch true ceiling requested true true true concurrentWriters false false =
      .denyUnsafeParallelWrite := by
  have hnot : ¬(ceiling.rank < requested.rank) := by omega
  have hpw : parallelWriteAllowed concurrentWriters false false = false := by
    have : ¬(concurrentWriters < 2) := by omega
    simp [parallelWriteAllowed, this]
  simp [evaluateDispatch, hnot, hpw]

theorem cascade_cancels_every_inflight_child (trigger : CascadeTrigger) (children : List ChildEntry) :
    ∀ c ∈ cascadeAll trigger children, isInFlight c.state = false := by
  intro c hc
  simp only [cascadeAll, List.mem_map] at hc
  rcases hc with ⟨orig, _, rfl⟩
  unfold cascadeChild
  cases hs : orig.state <;> simp [isInFlight]

theorem cascade_retracts_all_needs_you (trigger : CascadeTrigger) (children : List ChildEntry) :
    ∀ c ∈ cascadeAll trigger children, c.hasPendingNeedsYou = false := by
  intro c hc
  simp only [cascadeAll, List.mem_map] at hc
  rcases hc with ⟨orig, _, rfl⟩
  unfold cascadeChild
  cases isInFlight orig.state <;> simp

theorem cascade_preserves_done_distinct_from_cancelled (trigger : CascadeTrigger) (pending : Bool) :
    (cascadeChild trigger ⟨.done, pending⟩).state = .done ∧
    ChildState.done ≠ ChildState.cascadeCancelled := by
  simp [cascadeChild, isInFlight]

theorem race_requires_n_times_budget
    (lanes perLaneBudget availableBudget reserved : Nat) (confirmedOrders : Bool)
    (h : evaluateRaceStart .race lanes perLaneBudget availableBudget confirmedOrders = .allow reserved) :
    confirmedOrders = true ∧ 2 ≤ lanes ∧ 0 < perLaneBudget ∧
    reserved = lanes * perLaneBudget ∧ lanes * perLaneBudget ≤ availableBudget := by
  cases confirmedOrders <;> simp [evaluateRaceStart] at h
  split at h
  · cases h
  split at h
  · cases h
  · rename_i hbad hinsufficient
    have h1 : ¬(lanes < 2) := fun hlt => hbad (Or.inl hlt)
    have h2 : perLaneBudget ≠ 0 := fun hz => hbad (Or.inr hz)
    have hlanes : 2 ≤ lanes := Nat.le_of_not_lt h1
    have hper : 0 < perLaneBudget := Nat.pos_of_ne_zero h2
    have hfit : lanes * perLaneBudget ≤ availableBudget := Nat.le_of_not_lt hinsufficient
    injection h with hres
    exact ⟨rfl, hlanes, hper, hres.symm, hfit⟩

theorem race_insufficient_budget_denied
    (lanes perLaneBudget availableBudget : Nat)
    (hlanes : 2 ≤ lanes) (hper : 0 < perLaneBudget)
    (hinsufficient : availableBudget < lanes * perLaneBudget) :
    evaluateRaceStart .race lanes perLaneBudget availableBudget true = .denyInsufficientBudget := by
  unfold evaluateRaceStart
  have h1 : ¬(lanes < 2) := by omega
  have h2 : (perLaneBudget == 0) = false := by
    cases perLaneBudget with
    | zero => omega
    | succ _ => rfl
  simp [h1, h2, hinsufficient]

theorem gate_tamper_always_requires_manual_review
    (gs te so hz mc : Bool) (h : gs = true ∨ te = true ∨ so = true) :
    evaluateGateDiff gs te so hz mc = .gateModifiedManualReview := by
  rcases h with rfl | rfl | rfl <;> simp [evaluateGateDiff]

theorem model_claim_alone_never_passes (gs te so : Bool) :
    evaluateGateDiff gs te so false true ≠ .objectivePass := by
  cases gs <;> cases te <;> cases so <;> simp [evaluateGateDiff]

theorem objective_pass_implies_clean_and_host_zero
    (gs te so hz mc : Bool)
    (h : evaluateGateDiff gs te so hz mc = .objectivePass) :
    gs = false ∧ te = false ∧ so = false ∧ hz = true := by
  cases gs <;> cases te <;> cases so <;> cases hz <;> simp [evaluateGateDiff] at h
  exact ⟨rfl, rfl, rfl, rfl⟩

theorem auto_exec_blocks_every_remote_push (targetIsProtected : Bool) :
    evaluateRemotePush true true targetIsProtected = .denyRemotePush := by
  simp [evaluateRemotePush]

theorem rev_strips_history_and_differs_from_blind_tester :
    legionRoleCanRead .rev .diff = true ∧
    legionRoleCanRead .rev .executorHistory = false ∧
    legionRoleCanRead .rev .executorJustification = false ∧
    legionRoleCanRead .blindTester .diff = false ∧
    legionRoleCanRead .blindTester .executorHistory = false ∧
    legionRoleCanRead .blindTester .executorJustification = false := by
  simp [legionRoleCanRead]

theorem dependency_cycle_always_denied (allExist doneVer : Bool) :
    evaluateDependencyDispatch true allExist true doneVer ≠ .allow := by
  cases allExist <;> cases doneVer <;> decide

theorem speculative_dispatch_before_upstream_done_denied (allExist hasCycle : Bool) :
    evaluateDependencyDispatch true allExist hasCycle false ≠ .allow := by
  cases allExist <;> cases hasCycle <;> decide

theorem dependency_dispatch_allow_iff (hd ae hc adv : Bool) :
    evaluateDependencyDispatch hd ae hc adv = .allow ↔
      hd = false ∨ (ae = true ∧ hc = false ∧ adv = true) := by
  cases hd <;> cases ae <;> cases hc <;> cases adv <;> decide

theorem rework_invalidates_dependent_done_child :
    invalidateDownstream true .done = .staleUpstream := rfl

theorem rework_preserves_independent_done_branch :
    invalidateDownstream false .done = .done := rfl

theorem stale_upstream_is_not_done_and_not_inflight :
    ChildState.staleUpstream ≠ .done ∧ isInFlight .staleUpstream = false := by
  decide

theorem stale_candidate_or_upstream_never_passes
    (gs te so csha uver hz mc : Bool) (h : csha = false ∨ uver = false) :
    evaluateVersionBoundVerify gs te so csha uver hz mc ≠ .objectivePass := by
  cases gs <;> cases te <;> cases so <;> cases csha <;> cases uver <;> cases hz <;> cases mc <;>
    simp_all [evaluateVersionBoundVerify]

theorem version_bound_tamper_always_manual_review
    (gs te so csha uver hz mc : Bool) (h : gs = true ∨ te = true ∨ so = true) :
    evaluateVersionBoundVerify gs te so csha uver hz mc = .gateModifiedManualReview := by
  rcases h with rfl | rfl | rfl <;> simp [evaluateVersionBoundVerify]

theorem version_bound_pass_requires_fresh_and_clean_host_zero
    (gs te so csha uver hz mc : Bool)
    (h : evaluateVersionBoundVerify gs te so csha uver hz mc = .objectivePass) :
    gs = false ∧ te = false ∧ so = false ∧ csha = true ∧ uver = true ∧ hz = true := by
  cases gs <;> cases te <;> cases so <;> cases csha <;> cases uver <;> cases hz <;> cases mc <;>
    simp [evaluateVersionBoundVerify] at h
  all_goals exact ⟨rfl, rfl, rfl, rfl, rfl, rfl⟩

end Formal.LeadLegion
