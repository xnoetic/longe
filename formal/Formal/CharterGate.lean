/-
Collaboration CR-7..CR-11 · D-23 · D-70 §2 · D-105 · #67.
Executable charter gate, minimal six-role separation of duties, blind-tester
isolation, non-authoritative material boundaries and fail-closed error handling.

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/ExecutableCharterGate.cs`） | 模型 |
| --- | --- |
| `CharterGateDecisions.RoleCanRead` | `roleCanRead` |
| `CharterGateDecisions.CanMergeRoles` | `canMergeRoles` |
| `CharterGateDecisions.IsAuthoritativeSource` | `isAuthoritativeSource` |
| `CharterGateDecisions.EvaluateGate` | `evaluateGate` |

方向前提

* 本模型证明角色矩阵、来源边界、防篡改与出错拒绝的纯门禁逻辑。
* 运行时异常捕获、超时控制、SHA-256 摘要计算与受信界面确认由 `ExecutableCharterGateTests` 覆盖。
* 首期 `remotePublishAllowed` 固定为 `false`（无远端发布能力）。
-/
namespace Formal.CharterGate

inductive Role where
  | executor
  | informedReviewer
  | blindTester
  | supervisor
  | deterministicVerifier
  | humanApprover
  | shadow
  deriving DecidableEq

inductive ResourceKind where
  | candidateCode
  | acceptancePolicy
  | fixture
  | issueConclusion
  | authorLog
  | diff
  | memory
  | priorSession
  | productionResource
  | charterConfig
  | appMetadata
  | skillDoc
  | graphEdge
  | crossAppData
  deriving DecidableEq

inductive ActionKind where
  | read
  | writeCandidate
  | approve
  | publish
  | modifyPolicy
  | pause
  | advise
  | verify
  | claimLease
  | requestRemotePublish
  deriving DecidableEq

inductive GateErrorState where
  | ok
  | timedOut
  | internalError
  deriving DecidableEq

inductive CharterState where
  | unconfirmed
  | confirmed
  | tampered
  | expired
  deriving DecidableEq

inductive SourceKind where
  | trustedUiCharter
  | appMetadata
  | taskBody
  | agentSkill
  | graphEdge
  | projectInstruction
  deriving DecidableEq

inductive GateVerdict where
  | allow
  | denyGateError
  | denyCharterUnconfirmed
  | denyDigestMismatch
  | denyExpired
  | denyNonAuthoritativeSource
  | denyRoleSeparation
  | denyPolicyTampered
  | denyMissingEvidence
  | denyRemotePublishDisabled
  deriving DecidableEq

/-- CR-10. Only a trusted-UI confirmed charter carries authorization authority. -/
def isAuthoritativeSource : SourceKind → Bool
  | .trustedUiCharter => true
  | .appMetadata => false
  | .taskBody => false
  | .agentSkill => false
  | .graphEdge => false
  | .projectInstruction => false

/-- CR-7. Read matrix enforcing strict blind-tester isolation from informed reviewer artifacts. -/
def roleCanRead (role : Role) (res : ResourceKind) : Bool :=
  match role, res with
  | _, .crossAppData => false
  | .blindTester, .issueConclusion => false
  | .blindTester, .authorLog => false
  | .blindTester, .diff => false
  | .blindTester, .memory => false
  | .blindTester, .priorSession => false
  | .blindTester, .productionResource => false
  | .blindTester, .candidateCode => true
  | .blindTester, _ => false
  | .informedReviewer, .candidateCode => true
  | .informedReviewer, .acceptancePolicy => true
  | .informedReviewer, .issueConclusion => true
  | .informedReviewer, .authorLog => true
  | .informedReviewer, .diff => true
  | .informedReviewer, .charterConfig => true
  | .informedReviewer, _ => false
  | .executor, .candidateCode => true
  | .executor, .appMetadata => true
  | .executor, .skillDoc => true
  | .executor, .graphEdge => true
  | .executor, .charterConfig => true
  | .executor, _ => false
  | .supervisor, .charterConfig => true
  | .supervisor, .authorLog => true
  | .supervisor, .acceptancePolicy => true
  | .supervisor, .graphEdge => true
  | .supervisor, _ => false
  | .deterministicVerifier, .candidateCode => true
  | .deterministicVerifier, .acceptancePolicy => true
  | .deterministicVerifier, .fixture => true
  | .deterministicVerifier, .charterConfig => true
  | .deterministicVerifier, _ => false
  | .humanApprover, .productionResource => false
  | .humanApprover, _ => true
  | .shadow, .candidateCode => true
  | .shadow, .fixture => true
  | .shadow, .acceptancePolicy => true
  | .shadow, _ => false

/-- CR-7. Informed reviewer and blind tester must never be merged; executor must not merge with approver or verifier. -/
def canMergeRoles (a b : Role) : Bool :=
  if a == b then true
  else match a, b with
  | .informedReviewer, .blindTester => false
  | .blindTester, .informedReviewer => false
  | .executor, .humanApprover => false
  | .humanApprover, .executor => false
  | .executor, .deterministicVerifier => false
  | .deterministicVerifier, .executor => false
  | .executor, .blindTester => false
  | .blindTester, .executor => false
  | .shadow, .humanApprover => false
  | .humanApprover, .shadow => false
  | .shadow, .executor => false
  | .executor, .shadow => false
  | .supervisor, .executor => false
  | .executor, .supervisor => false
  | .supervisor, .humanApprover => false
  | .humanApprover, .supervisor => false
  | _, _ => false

/-- CR-8, CR-9, CR-10, CR-11, D-70 §2. Deterministic fail-closed charter gate. -/
def evaluateGate
    (gateStatus : GateErrorState)
    (charter : CharterState)
    (source : SourceKind)
    (role : Role)
    (action : ActionKind)
    (candidateDigestMatches policyIntact fixtureIntact hasEvidence isSelfApproval remotePublishAllowed : Bool)
    : GateVerdict :=
  if gateStatus != .ok then .denyGateError
  else if !isAuthoritativeSource source then .denyNonAuthoritativeSource
  else match charter with
  | .unconfirmed => .denyCharterUnconfirmed
  | .tampered => .denyDigestMismatch
  | .expired => .denyExpired
  | .confirmed =>
      if !candidateDigestMatches then .denyDigestMismatch
      else if !policyIntact || !fixtureIntact then .denyPolicyTampered
      else match action with
      | .requestRemotePublish =>
          if remotePublishAllowed then .denyRemotePublishDisabled
          else .denyRemotePublishDisabled
      | .approve =>
          if role != .humanApprover || isSelfApproval then .denyRoleSeparation
          else if !hasEvidence then .denyMissingEvidence
          else .allow
      | .publish =>
          if role != .humanApprover then .denyRoleSeparation
          else if !hasEvidence then .denyMissingEvidence
          else .allow
      | .writeCandidate =>
          if role == .executor then .allow else .denyRoleSeparation
      | .modifyPolicy =>
          if role == .humanApprover then .allow else .denyRoleSeparation
      | .verify =>
          if role == .deterministicVerifier then .allow else .denyRoleSeparation
      | .pause =>
          if role == .supervisor || role == .humanApprover then .allow else .denyRoleSeparation
      | .advise =>
          if role == .supervisor || role == .informedReviewer || role == .blindTester then .allow
          else .denyRoleSeparation
      | .claimLease =>
          if role == .executor then .allow else .denyRoleSeparation
      | .read => .allow

-- ===== Proofs =====

theorem allow_implies_all_invariants
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind) (r : Role) (a : ActionKind)
    (cd pi fi he sa rp : Bool)
    (h : evaluateGate gs ch src r a cd pi fi he sa rp = .allow) :
    gs = .ok ∧ ch = .confirmed ∧ src = .trustedUiCharter ∧
    cd = true ∧ pi = true ∧ fi = true := by
  cases gs <;> cases src <;> cases ch <;> try (simp [evaluateGate, isAuthoritativeSource] at h)
  cases cd <;> cases pi <;> cases fi <;> try (simp at h)
  exact ⟨rfl, rfl, rfl, rfl, rfl, rfl⟩

theorem gate_error_always_denies
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind) (r : Role) (a : ActionKind)
    (cd pi fi he sa rp : Bool) (h : gs ≠ .ok) :
    evaluateGate gs ch src r a cd pi fi he sa rp = .denyGateError := by
  cases gs <;> simp [evaluateGate] at h ⊢

theorem non_authoritative_source_never_allows
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind) (r : Role) (a : ActionKind)
    (cd pi fi he sa rp : Bool) (h : src ≠ .trustedUiCharter) :
    evaluateGate gs ch src r a cd pi fi he sa rp ≠ .allow := by
  intro hall
  exact h (allow_implies_all_invariants gs ch src r a cd pi fi he sa rp hall).2.2.1

theorem unconfirmed_or_tampered_charter_never_allows
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind) (r : Role) (a : ActionKind)
    (cd pi fi he sa rp : Bool) (h : ch ≠ .confirmed) :
    evaluateGate gs ch src r a cd pi fi he sa rp ≠ .allow := by
  intro hall
  exact h (allow_implies_all_invariants gs ch src r a cd pi fi he sa rp hall).2.1

theorem digest_mismatch_never_allows
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind) (r : Role) (a : ActionKind)
    (pi fi he sa rp : Bool) :
    evaluateGate gs ch src r a false pi fi he sa rp ≠ .allow := by
  intro hall
  exact Bool.false_ne_true (allow_implies_all_invariants gs ch src r a false pi fi he sa rp hall).2.2.2.1

theorem tampered_policy_or_fixture_never_allows
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind) (r : Role) (a : ActionKind)
    (cd pi fi he sa rp : Bool) (h : pi = false ∨ fi = false) :
    evaluateGate gs ch src r a cd pi fi he sa rp ≠ .allow := by
  intro hall
  have hinv := allow_implies_all_invariants gs ch src r a cd pi fi he sa rp hall
  cases h with
  | inl hp => exact Bool.false_ne_true (hp ▸ hinv.2.2.2.2.1)
  | inr hf => exact Bool.false_ne_true (hf ▸ hinv.2.2.2.2.2)

theorem executor_cannot_self_approve
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind)
    (cd pi fi he sa rp : Bool) :
    evaluateGate gs ch src .executor .approve cd pi fi he sa rp ≠ .allow := by
  intro hall
  rcases allow_implies_all_invariants gs ch src .executor .approve cd pi fi he sa rp hall
    with ⟨rfl, rfl, rfl, rfl, rfl, rfl⟩
  simp [evaluateGate, isAuthoritativeSource] at hall

theorem self_approval_always_denied
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind) (r : Role)
    (cd pi fi he rp : Bool) :
    evaluateGate gs ch src r .approve cd pi fi he true rp ≠ .allow := by
  intro hall
  rcases allow_implies_all_invariants gs ch src r .approve cd pi fi he true rp hall
    with ⟨rfl, rfl, rfl, rfl, rfl, rfl⟩
  cases r <;> simp [evaluateGate, isAuthoritativeSource] at hall

theorem supervisor_cannot_write_or_publish
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind)
    (cd pi fi he sa rp : Bool) :
    evaluateGate gs ch src .supervisor .writeCandidate cd pi fi he sa rp ≠ .allow ∧
    evaluateGate gs ch src .supervisor .publish cd pi fi he sa rp ≠ .allow ∧
    evaluateGate gs ch src .supervisor .modifyPolicy cd pi fi he sa rp ≠ .allow := by
  refine ⟨?_, ?_, ?_⟩ <;> (
    intro hall
    rcases allow_implies_all_invariants _ _ _ _ _ _ _ _ _ _ _ hall
      with ⟨rfl, rfl, rfl, rfl, rfl, rfl⟩
    simp [evaluateGate, isAuthoritativeSource] at hall)

theorem shadow_cannot_publish_or_write
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind)
    (cd pi fi he sa rp : Bool) :
    evaluateGate gs ch src .shadow .publish cd pi fi he sa rp ≠ .allow ∧
    evaluateGate gs ch src .shadow .writeCandidate cd pi fi he sa rp ≠ .allow ∧
    evaluateGate gs ch src .shadow .approve cd pi fi he sa rp ≠ .allow ∧
    evaluateGate gs ch src .shadow .modifyPolicy cd pi fi he sa rp ≠ .allow := by
  refine ⟨?_, ?_, ?_, ?_⟩ <;> (
    intro hall
    rcases allow_implies_all_invariants _ _ _ _ _ _ _ _ _ _ _ hall
      with ⟨rfl, rfl, rfl, rfl, rfl, rfl⟩
    simp [evaluateGate, isAuthoritativeSource] at hall)

theorem executor_cannot_modify_policy
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind)
    (cd pi fi he sa rp : Bool) :
    evaluateGate gs ch src .executor .modifyPolicy cd pi fi he sa rp ≠ .allow := by
  intro hall
  rcases allow_implies_all_invariants _ _ _ _ _ _ _ _ _ _ _ hall
    with ⟨rfl, rfl, rfl, rfl, rfl, rfl⟩
  simp [evaluateGate, isAuthoritativeSource] at hall

theorem missing_evidence_blocks_approve_and_publish
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind) (r : Role)
    (cd pi fi sa rp : Bool) :
    evaluateGate gs ch src r .approve cd pi fi false sa rp ≠ .allow ∧
    evaluateGate gs ch src r .publish cd pi fi false sa rp ≠ .allow := by
  refine ⟨?_, ?_⟩ <;> (
    intro hall
    rcases allow_implies_all_invariants _ _ _ _ _ _ _ _ _ _ _ hall
      with ⟨rfl, rfl, rfl, rfl, rfl, rfl⟩
    cases r <;> cases sa <;> simp [evaluateGate, isAuthoritativeSource] at hall)

theorem blind_tester_cannot_read_author_artifacts :
    roleCanRead .blindTester .issueConclusion = false ∧
    roleCanRead .blindTester .authorLog = false ∧
    roleCanRead .blindTester .diff = false ∧
    roleCanRead .blindTester .memory = false ∧
    roleCanRead .blindTester .priorSession = false ∧
    roleCanRead .informedReviewer .issueConclusion = true ∧
    roleCanRead .informedReviewer .diff = true := by
  simp [roleCanRead]

theorem informed_and_blind_never_merge :
    canMergeRoles .informedReviewer .blindTester = false ∧
    canMergeRoles .blindTester .informedReviewer = false := by
  simp [canMergeRoles]

theorem materials_never_grant_authority :
    isAuthoritativeSource .appMetadata = false ∧
    isAuthoritativeSource .taskBody = false ∧
    isAuthoritativeSource .agentSkill = false ∧
    isAuthoritativeSource .graphEdge = false ∧
    isAuthoritativeSource .projectInstruction = false := by
  simp [isAuthoritativeSource]

theorem remote_publish_always_denied
    (gs : GateErrorState) (ch : CharterState) (src : SourceKind) (r : Role)
    (cd pi fi he sa rp : Bool) :
    evaluateGate gs ch src r .requestRemotePublish cd pi fi he sa rp ≠ .allow := by
  intro hall
  rcases allow_implies_all_invariants _ _ _ _ _ _ _ _ _ _ _ hall
    with ⟨rfl, rfl, rfl, rfl, rfl, rfl⟩
  cases rp <;> simp [evaluateGate, isAuthoritativeSource] at hall

theorem cross_app_data_always_denied (r : Role) :
    roleCanRead r .crossAppData = false := by
  cases r <;> rfl

end Formal.CharterGate
