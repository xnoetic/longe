/-
Host R-100, R-101 · D-122 · #381.
事件目录（EventCatalog）与呈报防转圈模型：
- 撤回同意、未同意种类、排除项目或无痕会话：一件事件也不送
- 升级新增事件种类未重新确认前：新增种类不送
- 同一 eventId 重复投递幂等（不丢、重的同号）
- 呈报四项必填缺任一样、长度越界、落点非法或引用未见指针：一律拒收（且不透露指针存在性）
- 同一原呈报引出的事件最多再报两轮，第三轮拒收并在清单留一条告警
- 同一规则连续两次不准自动降静默（不弹通知、只进清单）
- 事件和呈报永不直接授予模型调用或写入权限

实现到模型的映射表

| 实现（`host/Longe.Core/EventCatalogCenter.cs` & `ProposalCenter.cs`） | 模型 |
| --- | --- |
| `EventCatalogDecisions.CanDeliver` | `canDeliver` |
| `EventCatalogDecisions.DeduplicateDelivery` | `acceptEventId` |
| `ProposalDecisions.Validate` | `validateProposal` |
| `ProposalDecisions.RecordRejection` | `recordRejection` |
-/
namespace Formal.EventCatalog

inductive EventKind where
  | turnCompleted
  | turnWaiting
  | projectFilesChanged
  | checkCompleted
  | appObjectChanged
  | publishCompleted
  | taskboardChanged
  | wakeScheduled
  deriving DecidableEq, Repr

structure SubscriptionConsent where
  appActive : Bool
  revoked : Bool
  needsReconfirm : Bool
  consentedKinds : List EventKind
  excludedProjects : List Nat
  deriving DecidableEq

structure EventEnvelope where
  eventId : Nat
  kind : EventKind
  projectId : Option Nat
  isIncognito : Bool
  originRound : Nat
  deriving DecidableEq

/-- R-100. 判定一条事件能否投递给该应用。 -/
def canDeliver (c : SubscriptionConsent) (e : EventEnvelope) : Bool :=
  if !c.appActive || c.revoked || e.isIncognito then false
  else if c.needsReconfirm then false
  else if !c.consentedKinds.contains e.kind then false
  else match e.projectId with
  | some pid => !c.excludedProjects.contains pid
  | none => true

/-- R-100. 接收端/投递端按 eventId 认重（同号只受理一次）。 -/
def acceptEventId (seenIds : List Nat) (eventId : Nat) : Bool × List Nat :=
  if seenIds.contains eventId then (false, seenIds)
  else (true, eventId :: seenIds)

-- ===== 呈报校验与两轮防转圈 =====

inductive ProposalDestination where
  | createBoardCard
  | openNewSession
  | startColdReview
  | startHostVerify
  | openPointer
  deriving DecidableEq, Repr

structure ProposalCandidate where
  hasIdentityKey : Bool
  titleLen : Nat
  evidenceCount : Nat
  allPointersAuthorized : Bool
  draftLen : Nat
  consequenceLen : Nat
  expiryDays : Nat
  validDestination : Bool
  alreadyRejectedSameKey : Bool
  originRound : Nat           -- 0 = 原始，1 = 第1轮衍生，2 = 第2轮衍生，>=3 = 第3轮拒收
  deriving DecidableEq, Repr

inductive ProposalOutcome where
  | accepted
  | rejectedInvalid
  | rejectedDuplicate
  | rejectedLoopLimitWithAlert
  deriving DecidableEq, Repr

/-- R-101. 呈报校验：缺任一样/超界/越权指针拒收（统一返回 rejectedInvalid，不泄露存在性）；第三轮拒收并留告警。 -/
def validateProposal (p : ProposalCandidate) : ProposalOutcome :=
  if p.originRound >= 3 then .rejectedLoopLimitWithAlert
  else if !p.hasIdentityKey then .rejectedInvalid
  else if p.titleLen == 0 || p.titleLen > 80 then .rejectedInvalid
  else if p.evidenceCount == 0 || p.evidenceCount > 8 then .rejectedInvalid
  else if !p.allPointersAuthorized then .rejectedInvalid
  else if p.draftLen > 4000 then .rejectedInvalid
  else if p.consequenceLen == 0 || p.consequenceLen > 200 then .rejectedInvalid
  else if p.expiryDays == 0 || p.expiryDays > 30 then .rejectedInvalid
  else if !p.validDestination then .rejectedInvalid
  else if p.alreadyRejectedSameKey then .rejectedDuplicate
  else .accepted

/-- R-101. 同一规则连续两次不准降为静默（仅进清单不弹通知）。 -/
structure RuleSilenceState where
  consecutiveRejects : Nat
  muted : Bool
  deriving DecidableEq, Repr

def recordRejection (st : RuleSilenceState) : RuleSilenceState :=
  let next := st.consecutiveRejects + 1
  { consecutiveRejects := next, muted := st.muted || decide (next >= 2) }

def unmuteRule (st : RuleSilenceState) : RuleSilenceState :=
  { st with consecutiveRejects := 0, muted := false }

/-- R-100 / R-101. 事件与呈报绝不授予模型调用或写入权限。 -/
def authorizesModelCall (_e : EventEnvelope) : Bool := false
def proposalTextGrantsApproval (_textContainsApproved : Bool) : Bool := false

-- ===== Proofs =====

theorem revoked_delivers_nothing (c : SubscriptionConsent) (e : EventEnvelope)
    (hrev : c.revoked = true) :
    canDeliver c e = false := by
  simp [canDeliver, hrev]

theorem inactive_app_delivers_nothing (c : SubscriptionConsent) (e : EventEnvelope)
    (hin : c.appActive = false) :
    canDeliver c e = false := by
  simp [canDeliver, hin]

theorem incognito_never_emitted (c : SubscriptionConsent) (e : EventEnvelope)
    (hinc : e.isIncognito = true) :
    canDeliver c e = false := by
  simp [canDeliver, hinc]

theorem reconfirm_blocks_delivery (c : SubscriptionConsent) (e : EventEnvelope)
    (hrec : c.needsReconfirm = true) :
    canDeliver c e = false := by
  cases ha : c.appActive <;> cases hr : c.revoked <;> cases hi : e.isIncognito <;>
    simp [canDeliver, ha, hr, hi, hrec]

theorem unconsented_kind_blocked (c : SubscriptionConsent) (e : EventEnvelope)
    (hno : c.consentedKinds.contains e.kind = false) :
    canDeliver c e = false := by
  have hmem : e.kind ∉ c.consentedKinds := by simpa using hno
  unfold canDeliver
  cases ha : c.appActive <;> cases hr : c.revoked <;> cases hi : e.isIncognito <;>
    cases hrec : c.needsReconfirm <;> simp [hmem]

theorem excluded_project_never_emitted (c : SubscriptionConsent) (e : EventEnvelope) (pid : Nat)
    (hp : e.projectId = some pid) (hex : c.excludedProjects.contains pid = true) :
    canDeliver c e = false := by
  have hmem : pid ∈ c.excludedProjects := by simpa using hex
  unfold canDeliver
  cases ha : c.appActive <;> cases hr : c.revoked <;> cases hi : e.isIncognito <;>
    cases hrec : c.needsReconfirm <;> simp [hp, hmem]

theorem duplicate_event_id_idempotent (seen : List Nat) (id : Nat) :
    let r1 := acceptEventId seen id
    let r2 := acceptEventId r1.2 id
    r2.1 = false := by
  unfold acceptEventId
  by_cases h : id ∈ seen
  · simp [h]
  · simp [h]

theorem third_round_loop_rejected_with_alert (p : ProposalCandidate)
    (hround : p.originRound >= 3) :
    validateProposal p = .rejectedLoopLimitWithAlert := by
  simp [validateProposal, hround]

theorem missing_title_rejected (p : ProposalCandidate)
    (hr : p.originRound < 3) (ht : p.titleLen = 0) :
    validateProposal p = .rejectedInvalid := by
  have hge : ¬ (p.originRound >= 3) := by omega
  cases hid : p.hasIdentityKey <;> simp [validateProposal, hge, hid, ht]

theorem missing_evidence_rejected (p : ProposalCandidate)
    (hr : p.originRound < 3) (he : p.evidenceCount = 0) :
    validateProposal p = .rejectedInvalid := by
  have hge : ¬ (p.originRound >= 3) := by omega
  cases hid : p.hasIdentityKey <;> simp only [validateProposal, hge, hid, ↓reduceIte]
  · rfl
  · by_cases ht : (p.titleLen == 0 || p.titleLen > 80) = true <;> simp [ht, he]

theorem unseen_pointer_rejected_without_oracle (p : ProposalCandidate)
    (hr : p.originRound < 3) (hunseen : p.allPointersAuthorized = false) :
    validateProposal p = .rejectedInvalid := by
  have hge : ¬ (p.originRound >= 3) := by omega
  cases hid : p.hasIdentityKey <;> simp only [validateProposal, hge, hid, ↓reduceIte]
  · rfl
  · by_cases ht : (p.titleLen == 0 || p.titleLen > 80) = true
    · simp [ht]
    · by_cases he : (p.evidenceCount == 0 || p.evidenceCount > 8) = true
      · simp [ht, he]
      · simp [ht, he, hunseen]

theorem missing_consequence_rejected (p : ProposalCandidate)
    (hr : p.originRound < 3) (hc : p.consequenceLen = 0) :
    validateProposal p = .rejectedInvalid := by
  have hge : ¬ (p.originRound >= 3) := by omega
  cases hid : p.hasIdentityKey <;> simp only [validateProposal, hge, hid, ↓reduceIte]
  · rfl
  · by_cases ht : (p.titleLen == 0 || p.titleLen > 80) = true; · simp [ht]
    by_cases he : (p.evidenceCount == 0 || p.evidenceCount > 8) = true; · simp [ht, he]
    cases hp : p.allPointersAuthorized; · simp [ht, he]
    by_cases hd : p.draftLen > 4000; · simp [ht, he, hd]
    simp [ht, he, hd, hc]

theorem two_rejections_mute_rule (st : RuleSilenceState) :
    (recordRejection (recordRejection st)).muted = true := by
  have h : st.consecutiveRejects + 1 + 1 ≥ 2 := by omega
  simp [recordRejection, h]

theorem event_and_proposal_never_authorize_model_or_approval (e : EventEnvelope) (b : Bool) :
    authorizesModelCall e = false ∧ proposalTextGrantsApproval b = false := by
  exact ⟨rfl, rfl⟩

end Formal.EventCatalog
