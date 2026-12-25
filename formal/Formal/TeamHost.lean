/-
Team M13 R-1..R-5 · R-7 · R-8 · R-10 · R-11 · R-12 · D-104 (Candidate A).
Formal model for the one-way team host, strict draft-vs-submit isolation,
unmaterialized local URI rejection, revoked member zero read/write,
zero reverse-RPC protocol direction, invite single-use redemption, and CAS slot revision.

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent.Core/Team/TeamHostPolicy.cs`，依据 `semantics/team/03-rules.md`） | 模型 |
| --- | --- |
| R-1 / R-2 / R-4 草稿与提交隔离 + D-104 候选 A（`TeamHostPolicy.CheckAction`） | `checkAction` |
| R-3 指针物化与隐私剥离裁决（`TeamHostPolicy.CheckReference`） | `checkReference` |
| R-7 一次性邀请码兑换状态转移（`TeamHostPolicy.CheckInviteRedeem`） | `checkInviteRedeem` |
| R-8 / R-12 成员认证、撤权与组织者策略裁决（`TeamHostPolicy.CheckMemberAccess`） | `checkMemberAccess` |
| R-5 单向协议方向裁决（`TeamHostPolicy.CheckProtocolCommand`） | `checkProtocolCommand` |
| R-10 团队事件零自动触发本机回合（`TeamHostPolicy.TeamEventTriggersLocalTurn`） | `checkTeamEventTriggersLocalTurn` |
| R-11 多写者槽位乐观并发与他人修订裁决（`TeamHostPolicy.CheckSlotRevision`） | `checkSlotRevision` |

方向前提

* 本模型假定团队主机认证层已完成 `SHA-256` 常量时间令牌哈希校验并解析出不可伪造主体；客户端自报的 `authorMemberId`、时间戳或来源标签绝不进入本裁决。
* 物化摘录的白名单字段剥离（本机绝对路径、`sessionId`/`memoryId`、敏感水位标签）由 `TeamSnippetMaterializer` 执行并通过单测 A-2 验证；模型侧将剥离结果抽象为 `Materialization`。
* HTTP 监听端口零反向连接与本机双实例抓包/磁盘持久化审计由 `TeamHostTests`（A-5）实测验证。
-/
namespace Formal.TeamHost

/-- R-1, R-2, R-4. Closed set of member-side and host-side draft/submit actions. -/
inductive LocalAction where
  | saveDraft
  | localChatTurn
  | selectSnippet
  | previewDraft
  | discardDraft
  | explicitSubmit
  | publicMentionSubmit
  | agentAutoSubmit
  deriving DecidableEq

/-- R-4, R-8, R-12. Closed set of actor roles. -/
inductive ActorKind where
  | member
  | organizer
  | teamAgent
  deriving DecidableEq

/-- R-1, R-2, R-4. Routing decision for a local or submit action. -/
inductive DraftDecision where
  | stayLocal
  | privateDisabled
  | outboundExplicitSubmit
  | outboundPublicMention
  | denyAgentSubmit
  deriving DecidableEq

/-- R-1, R-2 (D-104 Candidate A), R-4.
Private draft actions stay local with zero outbound traffic.
When `hasLocalModel = false`, `localChatTurn` is strictly disabled (Candidate A).
`teamAgent` and `agentAutoSubmit` can never emit a member submission. -/
def checkAction
    (action : LocalAction)
    (actor : ActorKind)
    (hasLocalModel : Bool)
    (humanConfirmed : Bool) : DraftDecision :=
  match action with
  | .saveDraft | .selectSnippet | .previewDraft | .discardDraft => .stayLocal
  | .localChatTurn => if hasLocalModel then .stayLocal else .privateDisabled
  | .agentAutoSubmit => .denyAgentSubmit
  | .explicitSubmit =>
    match actor with
    | .teamAgent => .denyAgentSubmit
    | .member | .organizer => if humanConfirmed then .outboundExplicitSubmit else .stayLocal
  | .publicMentionSubmit =>
    match actor with
    | .teamAgent => .denyAgentSubmit
    | .member | .organizer => if humanConfirmed then .outboundPublicMention else .stayLocal

/-- Whether a routing decision writes to the team host. -/
def writesToHost : DraftDecision → Bool
  | .outboundExplicitSubmit | .outboundPublicMention => true
  | .stayLocal | .privateDisabled | .denyAgentSubmit => false

/-- Host feed entry count transition induced by a routing decision. -/
def applyActionToHost (hostCount : Nat) (decision : DraftDecision) : Nat :=
  if writesToHost decision then hostCount + 1 else hostCount

/-- R-1 (Property 1): Draft-only actions never write to the team host and never alter host count. -/
theorem draft_never_writes_to_host
    (action : LocalAction) (actor : ActorKind) (hasLocalModel humanConfirmed : Bool)
    (hostCount : Nat)
    (hDraft : action = .saveDraft ∨ action = .selectSnippet ∨ action = .previewDraft ∨ action = .discardDraft) :
    writesToHost (checkAction action actor hasLocalModel humanConfirmed) = false ∧
    applyActionToHost hostCount (checkAction action actor hasLocalModel humanConfirmed) = hostCount := by
  rcases hDraft with rfl | rfl | rfl | rfl <;>
    simp [checkAction, writesToHost, applyActionToHost]

/-- R-2 (D-104 Candidate A): Members without a local model have local private chat disabled. -/
theorem no_local_model_disables_private_chat
    (actor : ActorKind) (humanConfirmed : Bool) :
    checkAction .localChatTurn actor false humanConfirmed = .privateDisabled := by
  simp [checkAction]

/-- R-4: The team agent can never submit on behalf of a member or auto-submit. -/
theorem agent_never_submits_as_human
    (action : LocalAction) (hasLocalModel humanConfirmed : Bool) :
    writesToHost (checkAction action .teamAgent hasLocalModel humanConfirmed) = false := by
  cases action <;> cases hasLocalModel <;> simp [checkAction, writesToHost]

/-- R-1, R-2, R-4: Exact characterization of every write entering the team host. -/
theorem host_write_iff_human_confirmed_submit
    (action : LocalAction) (actor : ActorKind) (hasLocalModel humanConfirmed : Bool) :
    writesToHost (checkAction action actor hasLocalModel humanConfirmed) = true ↔
      (action = .explicitSubmit ∨ action = .publicMentionSubmit) ∧
      actor ≠ .teamAgent ∧
      humanConfirmed = true := by
  cases action <;> cases actor <;> cases hasLocalModel <;> cases humanConfirmed <;>
    simp [checkAction, writesToHost]

/-- R-2 (D-104 Candidate A): Without a local model, only a human-confirmed explicit or public
mention submit can ever reach the team host. -/
theorem no_local_model_only_public_submit_writes
    (action : LocalAction) (actor : ActorKind) (humanConfirmed : Bool)
    (hWrite : writesToHost (checkAction action actor false humanConfirmed) = true) :
    (action = .explicitSubmit ∨ action = .publicMentionSubmit) ∧
      actor ≠ .teamAgent ∧
      humanConfirmed = true :=
  (host_write_iff_human_confirmed_submit action actor false humanConfirmed).mp hWrite

/-- R-3. Coarse origin class of a `longe://` URI referenced inside a submission. -/
inductive RefOrigin where
  | hostObject
  | localFile
  | localSession
  | localMemory
  | localUnknown
  deriving DecidableEq

/-- R-3. Client materialization and metadata-sanitization state of a local reference. -/
inductive Materialization where
  | unmaterialized
  | materializedSanitized
  | materializedUnsanitized
  deriving DecidableEq

/-- R-3. Host acceptance decision for a submitted reference. -/
inductive SubmitRefDecision where
  | allowHostRef
  | allowExcerptMemberLabeled
  | rejectUnmaterialized
  | rejectUnsanitizedMetadata
  deriving DecidableEq

/-- R-3. Host reference gate: host objects pass as-is; any local object must be materialized
and stripped of private metadata, and receives the honest member-excerpt label. -/
def checkReference (origin : RefOrigin) (mat : Materialization) : SubmitRefDecision :=
  match origin with
  | .hostObject => .allowHostRef
  | .localFile | .localSession | .localMemory | .localUnknown =>
    match mat with
    | .unmaterialized => .rejectUnmaterialized
    | .materializedUnsanitized => .rejectUnsanitizedMetadata
    | .materializedSanitized => .allowExcerptMemberLabeled

def refAccepted : SubmitRefDecision → Bool
  | .allowHostRef | .allowExcerptMemberLabeled => true
  | .rejectUnmaterialized | .rejectUnsanitizedMetadata => false

def requiresHonestExcerptLabel : SubmitRefDecision → Bool
  | .allowExcerptMemberLabeled => true
  | _ => false

/-- R-3 (Property 2): Unmaterialized local URIs are deterministically rejected. -/
theorem unmaterialized_local_uri_rejected
    (origin : RefOrigin) (hLocal : origin ≠ .hostObject) :
    checkReference origin .unmaterialized = .rejectUnmaterialized := by
  cases origin <;> simp_all [checkReference]

/-- R-3: Local excerpts carrying unsanitized private metadata are deterministically rejected. -/
theorem unsanitized_local_excerpt_rejected
    (origin : RefOrigin) (hLocal : origin ≠ .hostObject) :
    checkReference origin .materializedUnsanitized = .rejectUnsanitizedMetadata := by
  cases origin <;> simp_all [checkReference]

/-- R-3: Every accepted local reference is sanitized and carries the honest excerpt label. -/
theorem accepted_local_ref_is_sanitized_and_labeled
    (origin : RefOrigin) (mat : Materialization)
    (hLocal : origin ≠ .hostObject)
    (hAcc : refAccepted (checkReference origin mat) = true) :
    mat = .materializedSanitized ∧
      checkReference origin mat = .allowExcerptMemberLabeled ∧
      requiresHonestExcerptLabel (checkReference origin mat) = true := by
  cases origin <;> cases mat <;> simp_all [checkReference, refAccepted, requiresHonestExcerptLabel]

/-- R-8. Server-side member lifecycle status. -/
inductive MemberStatus where
  | active
  | revoked
  | unknown
  deriving DecidableEq

/-- R-8, R-12. Closed set of team host API operations. -/
inductive TeamOp where
  | readFeed
  | readObject
  | submitMessage
  | reviseSlot
  | managePolicy
  | issueInvite
  | revokeMember
  deriving DecidableEq

/-- R-8, R-12. Authorization outcome for a team host request. -/
inductive AuthDecision where
  | allow
  | denyUnauthorized
  | denyForbidden
  deriving DecidableEq

def isOrganizerOnlyOp : TeamOp → Bool
  | .managePolicy | .issueInvite | .revokeMember => true
  | .readFeed | .readObject | .submitMessage | .reviseSlot => false

/-- R-8, R-12. Member token validation, revocation enforcement, and organizer-only policy gate. -/
def checkMemberAccess
    (status : MemberStatus)
    (tokenHashMatches : Bool)
    (tokenGen currentGen : Nat)
    (actor : ActorKind)
    (op : TeamOp) : AuthDecision :=
  if status ≠ .active then .denyUnauthorized
  else if !tokenHashMatches then .denyUnauthorized
  else if tokenGen ≠ currentGen then .denyUnauthorized
  else
    match actor with
    | .teamAgent =>
      match op with
      | .readFeed | .readObject => .allow
      | .submitMessage | .reviseSlot | .managePolicy | .issueInvite | .revokeMember => .denyForbidden
    | .member =>
      if isOrganizerOnlyOp op then .denyForbidden else .allow
    | .organizer => .allow

/-- R-8 (Property 3): Revoked member tokens have zero read and zero write access. -/
theorem revoked_member_denied_all
    (tokenHashMatches : Bool) (tokenGen currentGen : Nat) (actor : ActorKind) (op : TeamOp) :
    checkMemberAccess .revoked tokenHashMatches tokenGen currentGen actor op = .denyUnauthorized := by
  simp [checkMemberAccess]

/-- R-8: Unknown member identifiers have zero read and zero write access. -/
theorem unknown_member_denied_all
    (tokenHashMatches : Bool) (tokenGen currentGen : Nat) (actor : ActorKind) (op : TeamOp) :
    checkMemberAccess .unknown tokenHashMatches tokenGen currentGen actor op = .denyUnauthorized := by
  simp [checkMemberAccess]

/-- R-8: Invalid token hashes are unconditionally rejected across all operations. -/
theorem bad_token_hash_denied_all
    (status : MemberStatus) (tokenGen currentGen : Nat) (actor : ActorKind) (op : TeamOp) :
    checkMemberAccess status false tokenGen currentGen actor op = .denyUnauthorized := by
  cases status <;> simp [checkMemberAccess]

/-- R-8: Stale or mismatched auth generation tokens are unconditionally rejected. -/
theorem stale_token_gen_denied_all
    (status : MemberStatus) (tokenHashMatches : Bool) (tokenGen currentGen : Nat)
    (actor : ActorKind) (op : TeamOp) (hNe : tokenGen ≠ currentGen) :
    checkMemberAccess status tokenHashMatches tokenGen currentGen actor op = .denyUnauthorized := by
  cases status <;> cases tokenHashMatches <;> simp [checkMemberAccess, hNe]

/-- R-12: Non-organizers (members and teamAgent) can never manage policy, issue invites, or revoke. -/
theorem non_organizer_cannot_manage_policy
    (status : MemberStatus) (tokenHashMatches : Bool) (tokenGen currentGen : Nat)
    (actor : ActorKind) (op : TeamOp)
    (hNotOrg : actor ≠ .organizer)
    (hOrgOp : isOrganizerOnlyOp op = true) :
    checkMemberAccess status tokenHashMatches tokenGen currentGen actor op ≠ .allow := by
  by_cases hEq : tokenGen = currentGen <;>
    cases status <;> cases tokenHashMatches <;> cases actor <;> cases op <;>
    simp_all [checkMemberAccess, isOrganizerOnlyOp]

/-- R-4, R-12: The team agent can never submit, revise slots, or invoke organizer operations. -/
theorem team_agent_cannot_write_or_manage
    (status : MemberStatus) (tokenHashMatches : Bool) (tokenGen currentGen : Nat)
    (op : TeamOp) (hNotReadFeed : op ≠ .readFeed) (hNotReadObj : op ≠ .readObject) :
    checkMemberAccess status tokenHashMatches tokenGen currentGen .teamAgent op ≠ .allow := by
  by_cases hEq : tokenGen = currentGen <;>
    cases status <;> cases tokenHashMatches <;> cases op <;> simp_all [checkMemberAccess]

/-- R-5. Network initiation direction between member device and team host. -/
inductive ProtocolDirection where
  | memberToHost
  | hostToMember
  deriving DecidableEq

/-- R-5. Closed set of protocol commands considered at the team host boundary. -/
inductive HostCommand where
  | redeemInvite
  | serveFeed
  | serveObject
  | acceptSubmit
  | acceptRevise
  | updatePolicy
  | manageMembers
  | readMemberThread
  | readMemberFile
  | invokeMemberTool
  | triggerMemberTurn
  | pullMemberMemory
  | connectMemberPort
  deriving DecidableEq

def commandDirection : HostCommand → ProtocolDirection
  | .redeemInvite | .serveFeed | .serveObject | .acceptSubmit
  | .acceptRevise | .updatePolicy | .manageMembers => .memberToHost
  | .readMemberThread | .readMemberFile | .invokeMemberTool
  | .triggerMemberTurn | .pullMemberMemory | .connectMemberPort => .hostToMember

inductive ProtocolDecision where
  | allowMemberInitiated
  | denyReverseCall
  deriving DecidableEq

/-- R-5. Protocol direction gate rejecting every host-to-member reverse call. -/
def checkProtocolCommand (cmd : HostCommand) : ProtocolDecision :=
  match commandDirection cmd with
  | .memberToHost => .allowMemberInitiated
  | .hostToMember => .denyReverseCall

/-- R-5 (Property 4): Every reverse-RPC / callback command is deterministically rejected. -/
theorem reverse_command_always_denied
    (cmd : HostCommand) (hRev : commandDirection cmd = .hostToMember) :
    checkProtocolCommand cmd = .denyReverseCall := by
  simp [checkProtocolCommand, hRev]

/-- R-5 (Property 4): Every allowed protocol command strictly flows member-to-host. -/
theorem allowed_command_is_member_to_host
    (cmd : HostCommand) (hAllow : checkProtocolCommand cmd = .allowMemberInitiated) :
    commandDirection cmd = .memberToHost := by
  cases h : commandDirection cmd <;> simp_all [checkProtocolCommand]

/-- R-10. Whether an incoming event is permitted to launch a local Agent turn or local tool. -/
def checkTeamEventTriggersLocalTurn
    (isTeamEvent : Bool) (_hasPromptInjection : Bool) (isManualLocalClick : Bool) : Bool :=
  !isTeamEvent && isManualLocalClick

/-- R-10: No team event (even carrying prompt-injection payloads) ever triggers a local turn. -/
theorem team_event_never_triggers_local_turn
    (hasPromptInjection isManualLocalClick : Bool) :
    checkTeamEventTriggersLocalTurn true hasPromptInjection isManualLocalClick = false := by
  simp [checkTeamEventTriggersLocalTurn]

/-- R-7. Stored lifecycle state of a one-time invite code. -/
inductive InviteState where
  | unused
  | redeemed
  | expired
  | unknown
  deriving DecidableEq

/-- R-7. Redemption outcome for an invite attempt. -/
inductive InviteDecision where
  | issuedToken
  | rejectBadCode
  | rejectExpired
  | rejectReused
  | rejectRateLimited
  | rejectLockedOut
  deriving DecidableEq

/-- R-7. Atomic single-use invite redemption transition with lockout and rate limiting. -/
def checkInviteRedeem
    (state : InviteState) (rateLimited lockedOut : Bool) : InviteDecision × InviteState :=
  if lockedOut then (.rejectLockedOut, state)
  else if rateLimited then (.rejectRateLimited, state)
  else
    match state with
    | .unknown => (.rejectBadCode, .unknown)
    | .expired => (.rejectExpired, .expired)
    | .redeemed => (.rejectReused, .redeemed)
    | .unused => (.issuedToken, .redeemed)

/-- R-7: Redeeming succeeds iff the invite is unused, unexpired, unthrottled, and unlocked. -/
theorem redeem_succeeds_only_when_fresh_and_unthrottled
    (state : InviteState) (rateLimited lockedOut : Bool) :
    (checkInviteRedeem state rateLimited lockedOut).1 = .issuedToken ↔
      state = .unused ∧ rateLimited = false ∧ lockedOut = false := by
  cases state <;> cases rateLimited <;> cases lockedOut <;> simp [checkInviteRedeem]

/-- R-7: A successful redemption atomically consumes the invite so it cannot be redeemed again. -/
theorem redeem_transitions_to_redeemed
    (state : InviteState) (rateLimited lockedOut : Bool)
    (hOk : (checkInviteRedeem state rateLimited lockedOut).1 = .issuedToken) :
    (checkInviteRedeem state rateLimited lockedOut).2 = .redeemed := by
  have ⟨hS, hR, hL⟩ := (redeem_succeeds_only_when_fresh_and_unthrottled state rateLimited lockedOut).mp hOk
  simp [hS, hR, hL, checkInviteRedeem]

/-- R-7: An already-redeemed invite never issues a second token under any throttle state. -/
theorem redeemed_never_issues_again
    (rateLimited lockedOut : Bool) :
    (checkInviteRedeem .redeemed rateLimited lockedOut).1 ≠ .issuedToken := by
  cases rateLimited <;> cases lockedOut <;> simp [checkInviteRedeem]

/-- R-11. Optimistic concurrency control decision for multi-writer slot revision. -/
inductive CasDecision where
  | accepted
  | conflict
  | forbiddenOtherAuthor
  deriving DecidableEq

/-- R-11. Slot revision gate requiring author permission and exact `expectedSlotVersion`. -/
def checkSlotRevision
    (expectedVersion currentVersion : Nat)
    (isSameAuthor allowOtherRevision : Bool) : CasDecision × Nat :=
  if !isSameAuthor && !allowOtherRevision then (.forbiddenOtherAuthor, currentVersion)
  else if expectedVersion ≠ currentVersion then (.conflict, currentVersion)
  else (.accepted, currentVersion + 1)

/-- R-11: A stale or mismatched `expectedSlotVersion` never overwrites the current slot version. -/
theorem cas_mismatch_never_overwrites
    (expectedVersion currentVersion : Nat) (isSameAuthor allowOtherRevision : Bool)
    (hMismatch : expectedVersion ≠ currentVersion) :
    (checkSlotRevision expectedVersion currentVersion isSameAuthor allowOtherRevision).2 = currentVersion ∧
    (checkSlotRevision expectedVersion currentVersion isSameAuthor allowOtherRevision).1 ≠ .accepted := by
  cases isSameAuthor <;> cases allowOtherRevision <;> simp [checkSlotRevision, hMismatch]

/-- R-11: Revising another member's slot is rejected when the organizer policy disables it. -/
theorem other_author_denied_when_policy_off
    (expectedVersion currentVersion : Nat) :
    (checkSlotRevision expectedVersion currentVersion false false).1 = .forbiddenOtherAuthor ∧
    (checkSlotRevision expectedVersion currentVersion false false).2 = currentVersion := by
  simp [checkSlotRevision]

/-- R-11: An accepted revision strictly increments the slot version by 1. -/
theorem cas_accept_increments_version
    (expectedVersion currentVersion : Nat) (isSameAuthor allowOtherRevision : Bool)
    (hAcc : (checkSlotRevision expectedVersion currentVersion isSameAuthor allowOtherRevision).1 = .accepted) :
    (checkSlotRevision expectedVersion currentVersion isSameAuthor allowOtherRevision).2 = currentVersion + 1 := by
  cases isSameAuthor <;> cases allowOtherRevision <;> by_cases hEq : expectedVersion = currentVersion <;>
    simp_all [checkSlotRevision]

end Formal.TeamHost
