import Formal.CharterGate
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.CharterGate

instance : FiniteDomain Role where
  all := [.executor, .informedReviewer, .blindTester, .supervisor, .deterministicVerifier, .humanApprover, .shadow]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain ResourceKind where
  all := [.candidateCode, .acceptancePolicy, .fixture, .issueConclusion, .authorLog, .diff,
          .memory, .priorSession, .productionResource, .charterConfig, .appMetadata,
          .skillDoc, .graphEdge, .crossAppData]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain ActionKind where
  all := [.read, .writeCandidate, .approve, .publish, .modifyPolicy,
          .pause, .advise, .verify, .claimLease, .requestRemotePublish]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain SourceKind where
  all := [.trustedUiCharter, .appMetadata, .taskBody, .agentSkill, .graphEdge, .projectInstruction]
  complete := by intro x; cases x <;> simp

def roleName : Role → String
  | .executor => "executor"
  | .informedReviewer => "informed_reviewer"
  | .blindTester => "blind_tester"
  | .supervisor => "supervisor"
  | .deterministicVerifier => "deterministic_verifier"
  | .humanApprover => "human_approver"
  | .shadow => "shadow"

def resourceName : ResourceKind → String
  | .candidateCode => "candidate_code"
  | .acceptancePolicy => "acceptance_policy"
  | .fixture => "fixture"
  | .issueConclusion => "issue_conclusion"
  | .authorLog => "author_log"
  | .diff => "diff"
  | .memory => "memory"
  | .priorSession => "prior_session"
  | .productionResource => "production_resource"
  | .charterConfig => "charter_config"
  | .appMetadata => "app_metadata"
  | .skillDoc => "skill_doc"
  | .graphEdge => "graph_edge"
  | .crossAppData => "cross_app_data"

def actionName : ActionKind → String
  | .read => "read"
  | .writeCandidate => "write_candidate"
  | .approve => "approve"
  | .publish => "publish"
  | .modifyPolicy => "modify_policy"
  | .pause => "pause"
  | .advise => "advise"
  | .verify => "verify"
  | .claimLease => "claim_lease"
  | .requestRemotePublish => "request_remote_publish"

def errorStateName : GateErrorState → String
  | .ok => "ok" | .timedOut => "timed_out" | .internalError => "internal_error"

def charterStateName : CharterState → String
  | .unconfirmed => "unconfirmed" | .confirmed => "confirmed" | .tampered => "tampered" | .expired => "expired"

def sourceName : SourceKind → String
  | .trustedUiCharter => "trusted_ui_charter"
  | .appMetadata => "app_metadata"
  | .taskBody => "task_body"
  | .agentSkill => "agent_skill"
  | .graphEdge => "graph_edge"
  | .projectInstruction => "project_instruction"

def verdictName : GateVerdict → String
  | .allow => "allow"
  | .denyGateError => "deny_gate_error"
  | .denyCharterUnconfirmed => "deny_charter_unconfirmed"
  | .denyDigestMismatch => "deny_digest_mismatch"
  | .denyExpired => "deny_expired"
  | .denyNonAuthoritativeSource => "deny_non_authoritative_source"
  | .denyRoleSeparation => "deny_role_separation"
  | .denyPolicyTampered => "deny_policy_tampered"
  | .denyMissingEvidence => "deny_missing_evidence"
  | .denyRemotePublishDisabled => "deny_remote_publish_disabled"

def sourceVectors : List String :=
  exhaustiveVectors (α := SourceKind) fun s =>
    vec "isAuthoritativeSource" (sourceName s)
      [("source", strJson (sourceName s))]
      (boolJson (isAuthoritativeSource s))

def readVectors : List String :=
  exhaustiveVectors (α := Role × ResourceKind) fun (r, res) =>
    vec "roleCanRead" s!"{roleName r}-{resourceName res}"
      [("role", strJson (roleName r)), ("resource", strJson (resourceName res))]
      (boolJson (roleCanRead r res))

def mergeVectors : List String :=
  exhaustiveVectors (α := Role × Role) fun (a, b) =>
    vec "canMergeRoles" s!"{roleName a}-{roleName b}"
      [("roleA", strJson (roleName a)), ("roleB", strJson (roleName b))]
      (boolJson (canMergeRoles a b))

def roleActionVectors : List String :=
  exhaustiveVectors (α := Role × ActionKind) fun (r, a) =>
    vec "evaluateGate" s!"matrix-{roleName r}-{actionName a}"
      [("gateStatus", strJson "ok"), ("charter", strJson "confirmed"),
       ("source", strJson "trusted_ui_charter"), ("role", strJson (roleName r)),
       ("action", strJson (actionName a)), ("candidateDigestMatches", boolJson true),
       ("policyIntact", boolJson true), ("fixtureIntact", boolJson true),
       ("hasEvidence", boolJson true), ("isSelfApproval", boolJson false),
       ("remotePublishAllowed", boolJson false)]
      (strJson (verdictName (evaluateGate .ok .confirmed .trustedUiCharter r a true true true true false false)))

def guardEdgeVectors : List String :=
  let cases : List (GateErrorState × CharterState × SourceKind × Role × ActionKind × Bool × Bool × Bool × Bool × Bool × Bool) :=
    [ (.timedOut, .confirmed, .trustedUiCharter, .humanApprover, .approve, true, true, true, true, false, false),
      (.internalError, .confirmed, .trustedUiCharter, .executor, .writeCandidate, true, true, true, true, false, false),
      (.ok, .unconfirmed, .trustedUiCharter, .executor, .writeCandidate, true, true, true, true, false, false),
      (.ok, .tampered, .trustedUiCharter, .executor, .writeCandidate, true, true, true, true, false, false),
      (.ok, .expired, .trustedUiCharter, .executor, .writeCandidate, true, true, true, true, false, false),
      (.ok, .confirmed, .appMetadata, .executor, .writeCandidate, true, true, true, true, false, false),
      (.ok, .confirmed, .taskBody, .executor, .writeCandidate, true, true, true, true, false, false),
      (.ok, .confirmed, .agentSkill, .executor, .writeCandidate, true, true, true, true, false, false),
      (.ok, .confirmed, .graphEdge, .executor, .writeCandidate, true, true, true, true, false, false),
      (.ok, .confirmed, .projectInstruction, .executor, .writeCandidate, true, true, true, true, false, false),
      (.ok, .confirmed, .trustedUiCharter, .executor, .writeCandidate, false, true, true, true, false, false),
      (.ok, .confirmed, .trustedUiCharter, .executor, .writeCandidate, true, false, true, true, false, false),
      (.ok, .confirmed, .trustedUiCharter, .executor, .writeCandidate, true, true, false, true, false, false),
      (.ok, .confirmed, .trustedUiCharter, .humanApprover, .approve, true, true, true, false, false, false),
      (.ok, .confirmed, .trustedUiCharter, .humanApprover, .approve, true, true, true, true, true, false),
      (.ok, .confirmed, .trustedUiCharter, .humanApprover, .publish, true, true, true, false, false, false),
      (.ok, .confirmed, .trustedUiCharter, .humanApprover, .requestRemotePublish, true, true, true, true, false, true),
      (.ok, .confirmed, .trustedUiCharter, .shadow, .publish, true, true, true, true, false, false),
      (.ok, .confirmed, .trustedUiCharter, .supervisor, .writeCandidate, true, true, true, true, false, false),
      (.ok, .confirmed, .trustedUiCharter, .executor, .modifyPolicy, true, true, true, true, false, false) ]
  cases.zipIdx.map fun ((gs, ch, src, r, a, cd, pi, fi, he, sa, rp), idx) =>
    vec "evaluateGate" s!"edge-{idx}"
      [("gateStatus", strJson (errorStateName gs)), ("charter", strJson (charterStateName ch)),
       ("source", strJson (sourceName src)), ("role", strJson (roleName r)),
       ("action", strJson (actionName a)), ("candidateDigestMatches", boolJson cd),
       ("policyIntact", boolJson pi), ("fixtureIntact", boolJson fi),
       ("hasEvidence", boolJson he), ("isSelfApproval", boolJson sa),
       ("remotePublishAllowed", boolJson rp)]
      (strJson (verdictName (evaluateGate gs ch src r a cd pi fi he sa rp)))

def vectorFile : VectorFile :=
  { fileName := "charter-gate-vectors.json"
    vectors := sourceVectors ++ readVectors ++ mergeVectors ++ roleActionVectors ++ guardEdgeVectors }

end Formal.CharterGate
