import Formal.EventCatalog
import Formal.VectorKit

namespace Formal.EventCatalog

def eventKindName : EventKind → String
  | .turnCompleted => "turn.completed"
  | .turnWaiting => "turn.waiting"
  | .projectFilesChanged => "project.files_changed"
  | .checkCompleted => "check.completed"
  | .appObjectChanged => "app.object_changed"
  | .publishCompleted => "publish.completed"
  | .taskboardChanged => "taskboard.changed"
  | .wakeScheduled => "wake.scheduled"

def proposalOutcomeName : ProposalOutcome → String
  | .accepted => "accepted"
  | .rejectedInvalid => "rejected_invalid"
  | .rejectedDuplicate => "rejected_duplicate"
  | .rejectedLoopLimitWithAlert => "rejected_loop_limit_with_alert"

def deliverVectors : List String :=
  let fullConsent : SubscriptionConsent :=
    ⟨true, false, false, [.turnCompleted, .projectFilesChanged, .taskboardChanged, .wakeScheduled], [99]⟩
  let cases : List (String × SubscriptionConsent × EventEnvelope) :=
    [ ("deliver-ok", fullConsent, ⟨1, .turnCompleted, some 1, false, 0⟩),
      ("deliver-no-project", fullConsent, ⟨2, .wakeScheduled, none, false, 0⟩),
      ("blocked-revoked", { fullConsent with revoked := true }, ⟨3, .turnCompleted, some 1, false, 0⟩),
      ("blocked-inactive", { fullConsent with appActive := false }, ⟨4, .turnCompleted, some 1, false, 0⟩),
      ("blocked-incognito", fullConsent, ⟨5, .turnCompleted, some 1, true, 0⟩),
      ("blocked-reconfirm", { fullConsent with needsReconfirm := true }, ⟨6, .turnCompleted, some 1, false, 0⟩),
      ("blocked-unconsented-kind", fullConsent, ⟨7, .publishCompleted, some 1, false, 0⟩),
      ("blocked-excluded-project", fullConsent, ⟨8, .projectFilesChanged, some 99, false, 0⟩) ]
  cases.map fun (n, c, e) =>
    vec "canDeliver" n
      [("appActive", boolJson c.appActive), ("revoked", boolJson c.revoked),
       ("needsReconfirm", boolJson c.needsReconfirm),
       ("consentedKinds", listJson (fun k => strJson (eventKindName k)) c.consentedKinds),
       ("excludedProjects", listJson natJson c.excludedProjects),
       ("kind", strJson (eventKindName e.kind)),
       ("projectId", optJson natJson e.projectId),
       ("isIncognito", boolJson e.isIncognito)]
      (boolJson (canDeliver c e))

def dedupVectors : List String :=
  let cases : List (String × List Nat × Nat) :=
    [ ("first-seen", [1, 2], 3),
      ("duplicate-seen", [1, 2, 3], 2),
      ("empty-seen", [], 42) ]
  cases.map fun (n, seen, id) =>
    let r := acceptEventId seen id
    vec "acceptEventId" n
      [("seenIds", listJson natJson seen), ("eventId", natJson id)]
      (boolJson r.1)

def proposalVectors : List String :=
  let valid : ProposalCandidate := ⟨true, 20, 2, true, 500, 60, 7, true, false, 0⟩
  let cases : List (String × ProposalCandidate) :=
    [ ("valid-round-0", valid),
      ("valid-round-2", { valid with originRound := 2 }),
      ("reject-round-3-loop", { valid with originRound := 3 }),
      ("reject-round-4-loop", { valid with originRound := 4 }),
      ("reject-missing-key", { valid with hasIdentityKey := false }),
      ("reject-empty-title", { valid with titleLen := 0 }),
      ("reject-overlong-title", { valid with titleLen := 81 }),
      ("reject-no-evidence", { valid with evidenceCount := 0 }),
      ("reject-too-many-evidence", { valid with evidenceCount := 9 }),
      ("reject-unseen-pointer", { valid with allPointersAuthorized := false }),
      ("reject-overlong-draft", { valid with draftLen := 4001 }),
      ("reject-empty-consequence", { valid with consequenceLen := 0 }),
      ("reject-overlong-consequence", { valid with consequenceLen := 201 }),
      ("reject-zero-expiry", { valid with expiryDays := 0 }),
      ("reject-over-30d-expiry", { valid with expiryDays := 31 }),
      ("reject-invalid-destination", { valid with validDestination := false }),
      ("reject-duplicate-key", { valid with alreadyRejectedSameKey := true }) ]
  cases.map fun (n, p) =>
    vec "validateProposal" n
      [("hasIdentityKey", boolJson p.hasIdentityKey), ("titleLen", natJson p.titleLen),
       ("evidenceCount", natJson p.evidenceCount), ("allPointersAuthorized", boolJson p.allPointersAuthorized),
       ("draftLen", natJson p.draftLen), ("consequenceLen", natJson p.consequenceLen),
       ("expiryDays", natJson p.expiryDays), ("validDestination", boolJson p.validDestination),
       ("alreadyRejectedSameKey", boolJson p.alreadyRejectedSameKey), ("originRound", natJson p.originRound)]
      (strJson (proposalOutcomeName (validateProposal p)))

def silenceVectors : List String :=
  let cases : List (String × RuleSilenceState) :=
    [ ("first-reject", ⟨0, false⟩),
      ("second-reject-mutes", ⟨1, false⟩),
      ("already-muted", ⟨2, true⟩) ]
  cases.map fun (n, st) =>
    let r := recordRejection st
    vec "recordRejection" n
      [("consecutiveRejects", natJson st.consecutiveRejects), ("muted", boolJson st.muted)]
      (strJson s!"{r.consecutiveRejects}/{boolJson r.muted}")

def vectorFile : VectorFile :=
  { fileName := "event-catalog-vectors.json"
    vectors := deliverVectors ++ dedupVectors ++ proposalVectors ++ silenceVectors }

end Formal.EventCatalog
