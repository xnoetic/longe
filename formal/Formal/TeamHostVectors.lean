import Formal.TeamHost
import Formal.ExhaustiveDomain
import Formal.VectorKit

/-!
M13 团队主机模型向量清单 (`team-host-vectors.json`)。
期望值全部由 `Formal.TeamHost` 算出，覆盖 `action_gate`、`reference_gate`、
`member_access`、`protocol_command`、`event_trigger`、`invite_redeem` 与 `slot_revision`。
-/
namespace Formal.TeamHost

instance : FiniteDomain LocalAction where
  all := [.saveDraft, .localChatTurn, .selectSnippet, .previewDraft, .discardDraft,
          .explicitSubmit, .publicMentionSubmit, .agentAutoSubmit]
  complete := by intro a; cases a <;> simp

instance : FiniteDomain ActorKind where
  all := [.member, .organizer, .teamAgent]
  complete := by intro a; cases a <;> simp

instance : FiniteDomain RefOrigin where
  all := [.hostObject, .localFile, .localSession, .localMemory, .localUnknown]
  complete := by intro o; cases o <;> simp

instance : FiniteDomain Materialization where
  all := [.unmaterialized, .materializedSanitized, .materializedUnsanitized]
  complete := by intro m; cases m <;> simp

instance : FiniteDomain MemberStatus where
  all := [.active, .revoked, .unknown]
  complete := by intro s; cases s <;> simp

instance : FiniteDomain TeamOp where
  all := [.readFeed, .readObject, .submitMessage, .reviseSlot, .managePolicy, .issueInvite, .revokeMember]
  complete := by intro o; cases o <;> simp

instance : FiniteDomain HostCommand where
  all := [.redeemInvite, .serveFeed, .serveObject, .acceptSubmit, .acceptRevise, .updatePolicy, .manageMembers,
          .readMemberThread, .readMemberFile, .invokeMemberTool, .triggerMemberTurn, .pullMemberMemory, .connectMemberPort]
  complete := by intro c; cases c <;> simp

instance : FiniteDomain InviteState where
  all := [.unused, .redeemed, .expired, .unknown]
  complete := by intro s; cases s <;> simp

inductive GenPair where
  | matching
  | stale
  deriving DecidableEq

instance : FiniteDomain GenPair where
  all := [.matching, .stale]
  complete := by intro g; cases g <;> simp

def genPairValues : GenPair → Nat × Nat
  | .matching => (2, 2)
  | .stale => (1, 2)

inductive VersionPair where
  | match1
  | stale0of1
  | future2of1
  deriving DecidableEq

instance : FiniteDomain VersionPair where
  all := [.match1, .stale0of1, .future2of1]
  complete := by intro v; cases v <;> simp

def versionPairValues : VersionPair → Nat × Nat
  | .match1 => (1, 1)
  | .stale0of1 => (0, 1)
  | .future2of1 => (2, 1)

def localActionName : LocalAction → String
  | .saveDraft => "save_draft"
  | .localChatTurn => "local_chat_turn"
  | .selectSnippet => "select_snippet"
  | .previewDraft => "preview_draft"
  | .discardDraft => "discard_draft"
  | .explicitSubmit => "explicit_submit"
  | .publicMentionSubmit => "public_mention_submit"
  | .agentAutoSubmit => "agent_auto_submit"

def actorKindName : ActorKind → String
  | .member => "member"
  | .organizer => "organizer"
  | .teamAgent => "team_agent"

def draftDecisionName : DraftDecision → String
  | .stayLocal => "stay_local"
  | .privateDisabled => "private_disabled"
  | .outboundExplicitSubmit => "outbound_explicit_submit"
  | .outboundPublicMention => "outbound_public_mention"
  | .denyAgentSubmit => "deny_agent_submit"

def refOriginName : RefOrigin → String
  | .hostObject => "host_object"
  | .localFile => "local_file"
  | .localSession => "local_session"
  | .localMemory => "local_memory"
  | .localUnknown => "local_unknown"

def materializationName : Materialization → String
  | .unmaterialized => "unmaterialized"
  | .materializedSanitized => "materialized_sanitized"
  | .materializedUnsanitized => "materialized_unsanitized"

def submitRefDecisionName : SubmitRefDecision → String
  | .allowHostRef => "allow_host_ref"
  | .allowExcerptMemberLabeled => "allow_excerpt_member_labeled"
  | .rejectUnmaterialized => "reject_unmaterialized"
  | .rejectUnsanitizedMetadata => "reject_unsanitized_metadata"

def memberStatusName : MemberStatus → String
  | .active => "active"
  | .revoked => "revoked"
  | .unknown => "unknown"

def teamOpName : TeamOp → String
  | .readFeed => "read_feed"
  | .readObject => "read_object"
  | .submitMessage => "submit_message"
  | .reviseSlot => "revise_slot"
  | .managePolicy => "manage_policy"
  | .issueInvite => "issue_invite"
  | .revokeMember => "revoke_member"

def authDecisionName : AuthDecision → String
  | .allow => "allow"
  | .denyUnauthorized => "deny_unauthorized"
  | .denyForbidden => "deny_forbidden"

def hostCommandName : HostCommand → String
  | .redeemInvite => "redeem_invite"
  | .serveFeed => "serve_feed"
  | .serveObject => "serve_object"
  | .acceptSubmit => "accept_submit"
  | .acceptRevise => "accept_revise"
  | .updatePolicy => "update_policy"
  | .manageMembers => "manage_members"
  | .readMemberThread => "read_member_thread"
  | .readMemberFile => "read_member_file"
  | .invokeMemberTool => "invoke_member_tool"
  | .triggerMemberTurn => "trigger_member_turn"
  | .pullMemberMemory => "pull_member_memory"
  | .connectMemberPort => "connect_member_port"

def protocolDecisionName : ProtocolDecision → String
  | .allowMemberInitiated => "allow_member_initiated"
  | .denyReverseCall => "deny_reverse_call"

def inviteStateName : InviteState → String
  | .unused => "unused"
  | .redeemed => "redeemed"
  | .expired => "expired"
  | .unknown => "unknown"

def inviteDecisionName : InviteDecision → String
  | .issuedToken => "issued_token"
  | .rejectBadCode => "reject_bad_code"
  | .rejectExpired => "reject_expired"
  | .rejectReused => "reject_reused"
  | .rejectRateLimited => "reject_rate_limited"
  | .rejectLockedOut => "reject_locked_out"

def casDecisionName : CasDecision → String
  | .accepted => "accepted"
  | .conflict => "conflict"
  | .forbiddenOtherAuthor => "forbidden_other_author"

def actionGateVectors : List String :=
  exhaustiveVectors (α := LocalAction × ActorKind × Bool × Bool) fun (action, actor, hasModel, confirmed) =>
    let dec := checkAction action actor hasModel confirmed
    vec "action_gate"
      (String.intercalate "-" [localActionName action, actorKindName actor, boolJson hasModel, boolJson confirmed])
      [("action", strJson (localActionName action)),
       ("actor", strJson (actorKindName actor)),
       ("hasLocalModel", boolJson hasModel),
       ("humanConfirmed", boolJson confirmed)]
      (strJson (draftDecisionName dec))

example : actionGateVectors.length = exhaustiveCard (LocalAction × ActorKind × Bool × Bool) :=
  exhaustiveVectors_length _

def referenceGateVectors : List String :=
  exhaustiveVectors (α := RefOrigin × Materialization) fun (origin, mat) =>
    let dec := checkReference origin mat
    vec "reference_gate"
      (String.intercalate "-" [refOriginName origin, materializationName mat])
      [("origin", strJson (refOriginName origin)),
       ("materialization", strJson (materializationName mat))]
      (strJson (submitRefDecisionName dec))

example : referenceGateVectors.length = exhaustiveCard (RefOrigin × Materialization) :=
  exhaustiveVectors_length _

def memberAccessVectors : List String :=
  exhaustiveVectors (α := MemberStatus × Bool × GenPair × ActorKind × TeamOp) fun (status, hashOk, genPair, actor, op) =>
    let (tokGen, curGen) := genPairValues genPair
    let dec := checkMemberAccess status hashOk tokGen curGen actor op
    vec "member_access"
      (String.intercalate "-" [memberStatusName status, boolJson hashOk, natJson tokGen, natJson curGen, actorKindName actor, teamOpName op])
      [("status", strJson (memberStatusName status)),
       ("tokenHashMatches", boolJson hashOk),
       ("tokenGen", natJson tokGen),
       ("currentGen", natJson curGen),
       ("actor", strJson (actorKindName actor)),
       ("teamOp", strJson (teamOpName op))]
      (strJson (authDecisionName dec))

example : memberAccessVectors.length = exhaustiveCard (MemberStatus × Bool × GenPair × ActorKind × TeamOp) :=
  exhaustiveVectors_length _

def protocolCommandVectors : List String :=
  exhaustiveVectors (α := HostCommand) fun cmd =>
    vec "protocol_command"
      (hostCommandName cmd)
      [("command", strJson (hostCommandName cmd))]
      (strJson (protocolDecisionName (checkProtocolCommand cmd)))

example : protocolCommandVectors.length = exhaustiveCard HostCommand :=
  exhaustiveVectors_length _

def eventTriggerVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool) fun (isTeam, hasInj, isManual) =>
    vec "event_trigger"
      (String.intercalate "-" [boolJson isTeam, boolJson hasInj, boolJson isManual])
      [("isTeamEvent", boolJson isTeam),
       ("hasPromptInjection", boolJson hasInj),
       ("isManualLocalClick", boolJson isManual)]
      (boolJson (checkTeamEventTriggersLocalTurn isTeam hasInj isManual))

example : eventTriggerVectors.length = exhaustiveCard (Bool × Bool × Bool) :=
  exhaustiveVectors_length _

def inviteRedeemVectors : List String :=
  exhaustiveVectors (α := InviteState × Bool × Bool) fun (state, limited, locked) =>
    let (dec, nextState) := checkInviteRedeem state limited locked
    vec "invite_redeem"
      (String.intercalate "-" [inviteStateName state, boolJson limited, boolJson locked])
      [("state", strJson (inviteStateName state)),
       ("rateLimited", boolJson limited),
       ("lockedOut", boolJson locked)]
      (strJson (inviteDecisionName dec ++ ":" ++ inviteStateName nextState))

example : inviteRedeemVectors.length = exhaustiveCard (InviteState × Bool × Bool) :=
  exhaustiveVectors_length _

def slotRevisionVectors : List String :=
  exhaustiveVectors (α := VersionPair × Bool × Bool) fun (vp, sameAuthor, allowOther) =>
    let (expV, curV) := versionPairValues vp
    let (dec, nextV) := checkSlotRevision expV curV sameAuthor allowOther
    vec "slot_revision"
      (String.intercalate "-" [natJson expV, natJson curV, boolJson sameAuthor, boolJson allowOther])
      [("expectedVersion", natJson expV),
       ("currentVersion", natJson curV),
       ("isSameAuthor", boolJson sameAuthor),
       ("allowOtherRevision", boolJson allowOther)]
      (strJson (casDecisionName dec ++ ":" ++ natJson nextV))

example : slotRevisionVectors.length = exhaustiveCard (VersionPair × Bool × Bool) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "team-host-vectors.json"
    vectors := actionGateVectors ++ referenceGateVectors ++ memberAccessVectors ++
      protocolCommandVectors ++ eventTriggerVectors ++ inviteRedeemVectors ++ slotRevisionVectors }

end Formal.TeamHost
