import Formal.ManuscriptTypeset
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.ManuscriptTypeset

instance : FiniteDomain Initiator where
  all := [.user, .agent]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain ActionKind where
  all := [.typeset, .publish]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain StagedFileKind where
  all := [.regularInPrivateDir, .outsidePrivateDir, .pathTraversal, .symlink, .hardlink, .specialOrMissing]
  complete := by intro x; cases x <;> simp

def initiatorName : Initiator → String
  | .user => "user"
  | .agent => "agent"

def actionKindName : ActionKind → String
  | .typeset => "typeset"
  | .publish => "publish"

def fileKindName : StagedFileKind → String
  | .regularInPrivateDir => "regular_in_private_dir"
  | .outsidePrivateDir => "outside_private_dir"
  | .pathTraversal => "path_traversal"
  | .symlink => "symlink"
  | .hardlink => "hardlink"
  | .specialOrMissing => "special_or_missing"

def fileVerdictName : StagedFileVerdict → String
  | .admitFile => "admit_file"
  | .rejectOutside => "reject_outside"
  | .rejectTraversal => "reject_traversal"
  | .rejectSymlink => "reject_symlink"
  | .rejectHardlink => "reject_hardlink"
  | .rejectMissing => "reject_missing"
  | .rejectDigestMismatch => "reject_digest_mismatch"
  | .rejectSizeLimit => "reject_size_limit"

def typesetVerdictName : TypesetVerdict → String
  | .allow => "allow"
  | .denyPublishNotAllowed => "deny_publish_not_allowed"
  | .denyAppInactive => "deny_app_inactive"
  | .denyAccountNotSignedIn => "deny_account_not_signed_in"
  | .denyAccountSlotNotConsented => "deny_account_slot_not_consented"
  | .denyConsentMissingOrMismatch => "deny_consent_missing_or_mismatch"
  | .denyAgentWriteGrantMissing => "deny_agent_write_grant_missing"
  | .denyTurnLimitExceeded => "deny_turn_limit_exceeded"
  | .denyRateLimited => "deny_rate_limited"
  | .denyFileInvalid => "deny_file_invalid"
  | .denyDigestMismatch => "deny_digest_mismatch"
  | .denySizeLimit => "deny_size_limit"

def staleStatusName : StaleStatus → String
  | .fresh => "fresh"
  | .stale => "stale"

/-- Compact finite domain for consent cases covering none, exact match, revoked,
and each single-field mismatch (manuscript, destination, account). -/
inductive ConsentCase where
  | missing
  | matched
  | revoked
  | otherManuscript
  | otherDestination
  | otherAccount
  deriving DecidableEq

instance : FiniteDomain ConsentCase where
  all := [.missing, .matched, .revoked, .otherManuscript, .otherDestination, .otherAccount]
  complete := by intro x; cases x <;> simp

def consentCaseName : ConsentCase → String
  | .missing => "missing"
  | .matched => "matched"
  | .revoked => "revoked"
  | .otherManuscript => "other_manuscript"
  | .otherDestination => "other_destination"
  | .otherAccount => "other_account"

def targetBinding : ConsentBinding := ⟨1, 1, 1⟩

def consentForCase : ConsentCase → Option ConsentRecord
  | .missing => none
  | .matched => some ⟨⟨1, 1, 1⟩, .typesetOnly, false⟩
  | .revoked => some (revokeConsent ⟨⟨1, 1, 1⟩, .typesetOnly, false⟩)
  | .otherManuscript => some ⟨⟨2, 1, 1⟩, .typesetOnly, false⟩
  | .otherDestination => some ⟨⟨1, 2, 1⟩, .typesetOnly, false⟩
  | .otherAccount => some ⟨⟨1, 1, 2⟩, .typesetOnly, false⟩

def consentJson : Option ConsentRecord → String
  | none => "null"
  | some c =>
      "{\"manuscriptId\":" ++ toString c.binding.manuscriptId ++
      ",\"destinationId\":" ++ toString c.binding.destinationId ++
      ",\"accountId\":" ++ toString c.binding.accountId ++
      ",\"revoked\":" ++ boolJson c.revoked ++ "}"

def consentVectors : List String :=
  exhaustiveVectors (α := ConsentCase) fun cc =>
    let recOpt := consentForCase cc
    vec "consentMatches"
      (consentCaseName cc)
      [("consent", consentJson recOpt),
       ("targetManuscriptId", toString targetBinding.manuscriptId),
       ("targetDestinationId", toString targetBinding.destinationId),
       ("targetAccountId", toString targetBinding.accountId)]
      (boolJson (consentMatches recOpt targetBinding))

example : consentVectors.length = exhaustiveCard ConsentCase :=
  exhaustiveVectors_length _

def stagedFileVectors : List String :=
  exhaustiveVectors (α := (StagedFileKind × Bool) × Bool) fun ((fk, digOk), szOk) =>
    vec "validateStagedFile"
      (String.intercalate "-" [fileKindName fk, boolJson digOk, boolJson szOk])
      [("fileKind", strJson (fileKindName fk)),
       ("digestMatches", boolJson digOk),
       ("withinSize", boolJson szOk)]
      (strJson (fileVerdictName (validateStagedFile fk digOk szOk)))

example : stagedFileVectors.length = exhaustiveCard ((StagedFileKind × Bool) × Bool) :=
  exhaustiveVectors_length _

def freshnessVectors : List String :=
  exhaustiveVectors (α := Bool) fun matched =>
    vec "resultFreshness"
      (boolJson matched)
      [("digestMatches", boolJson matched)]
      (strJson (staleStatusName (resultFreshness matched)))

example : freshnessVectors.length = exhaustiveCard Bool :=
  exhaustiveVectors_length _

/-- Boundary turn counts around the 20-call limit: 0, 19, 20, 21. -/
inductive TurnCountCase where
  | zero
  | nineteen
  | twenty
  | twentyOne
  deriving DecidableEq

instance : FiniteDomain TurnCountCase where
  all := [.zero, .nineteen, .twenty, .twentyOne]
  complete := by intro x; cases x <;> simp

def turnCountValue : TurnCountCase → Nat
  | .zero => 0
  | .nineteen => 19
  | .twenty => 20
  | .twentyOne => 21

/-- Focused matrix exercising action × initiator × consent × writeGrant × turnCount boundaries (all other gates healthy). -/
def admitAuthVectors : List String :=
  exhaustiveVectors (α := ((ActionKind × Initiator) × (ConsentCase × Bool)) × TurnCountCase) fun
    (((act, init), (cc, wg)), tc) =>
      let recOpt := consentForCase cc
      let count := turnCountValue tc
      let verdict := admitAction act init true true true recOpt targetBinding wg count true .regularInPrivateDir true true
      vec "admitAction"
        ("auth-" ++ String.intercalate "-" [actionKindName act, initiatorName init, consentCaseName cc, boolJson wg, toString count])
        [("action", strJson (actionKindName act)),
         ("initiator", strJson (initiatorName init)),
         ("appActive", "true"),
         ("accountSignedIn", "true"),
         ("accountSlotConsented", "true"),
         ("consent", consentJson recOpt),
         ("targetManuscriptId", toString targetBinding.manuscriptId),
         ("targetDestinationId", toString targetBinding.destinationId),
         ("targetAccountId", toString targetBinding.accountId),
         ("agentHasWriteGrant", boolJson wg),
         ("turnTypesetCount", toString count),
         ("withinRateLimit", "true"),
         ("fileKind", strJson (fileKindName .regularInPrivateDir)),
         ("fileDigestMatches", "true"),
         ("fileWithinSize", "true")]
        ("{\"verdict\":" ++ strJson (typesetVerdictName verdict) ++
         ",\"outboundSent\":" ++ boolJson (outboundRequestsSent verdict) ++ "}")

example : admitAuthVectors.length = exhaustiveCard (((ActionKind × Initiator) × (ConsentCase × Bool)) × TurnCountCase) :=
  exhaustiveVectors_length _

/-- Focused matrix exercising file-safety, app-state, account-state & rate-limit gates for both user & agent. -/
def admitFileAndEnvVectors : List String :=
  exhaustiveVectors (α := ((Initiator × StagedFileKind) × (Bool × Bool)) × Bool) fun
    (((init, fk), (digOk, szOk)), withinRate) =>
      let recOpt := consentForCase .matched
      let verdict := admitAction .typeset init true true true recOpt targetBinding true 0 withinRate fk digOk szOk
      vec "admitAction"
        ("file-" ++ String.intercalate "-" [initiatorName init, fileKindName fk, boolJson digOk, boolJson szOk, boolJson withinRate])
        [("action", strJson "typeset"),
         ("initiator", strJson (initiatorName init)),
         ("appActive", "true"),
         ("accountSignedIn", "true"),
         ("accountSlotConsented", "true"),
         ("consent", consentJson recOpt),
         ("targetManuscriptId", toString targetBinding.manuscriptId),
         ("targetDestinationId", toString targetBinding.destinationId),
         ("targetAccountId", toString targetBinding.accountId),
         ("agentHasWriteGrant", "true"),
         ("turnTypesetCount", "0"),
         ("withinRateLimit", boolJson withinRate),
         ("fileKind", strJson (fileKindName fk)),
         ("fileDigestMatches", boolJson digOk),
         ("fileWithinSize", boolJson szOk)]
        ("{\"verdict\":" ++ strJson (typesetVerdictName verdict) ++
         ",\"outboundSent\":" ++ boolJson (outboundRequestsSent verdict) ++ "}")

example : admitFileAndEnvVectors.length = exhaustiveCard (((Initiator × StagedFileKind) × (Bool × Bool)) × Bool) :=
  exhaustiveVectors_length _

/-- Exhaustive appActive × accountSignedIn × accountSlotConsented matrix. -/
def admitAccountVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × Bool) fun ((appOn, signedIn), slotOk) =>
    let recOpt := consentForCase .matched
    let verdict := admitAction .typeset .agent appOn signedIn slotOk recOpt targetBinding true 0 true .regularInPrivateDir true true
    vec "admitAction"
      ("acct-" ++ String.intercalate "-" [boolJson appOn, boolJson signedIn, boolJson slotOk])
      [("action", strJson "typeset"),
       ("initiator", strJson "agent"),
       ("appActive", boolJson appOn),
       ("accountSignedIn", boolJson signedIn),
       ("accountSlotConsented", boolJson slotOk),
       ("consent", consentJson recOpt),
       ("targetManuscriptId", toString targetBinding.manuscriptId),
       ("targetDestinationId", toString targetBinding.destinationId),
       ("targetAccountId", toString targetBinding.accountId),
       ("agentHasWriteGrant", "true"),
       ("turnTypesetCount", "0"),
       ("withinRateLimit", "true"),
       ("fileKind", strJson (fileKindName .regularInPrivateDir)),
       ("fileDigestMatches", "true"),
       ("fileWithinSize", "true")]
      ("{\"verdict\":" ++ strJson (typesetVerdictName verdict) ++
       ",\"outboundSent\":" ++ boolJson (outboundRequestsSent verdict) ++ "}")

example : admitAccountVectors.length = exhaustiveCard ((Bool × Bool) × Bool) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "manuscript-typeset-vectors.json"
    vectors := consentVectors ++ stagedFileVectors ++ freshnessVectors ++
      admitAuthVectors ++ admitFileAndEnvVectors ++ admitAccountVectors }

end Formal.ManuscriptTypeset
