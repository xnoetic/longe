/-!
Longe Host · M15-12 通用对外发布与受信确认门禁（R-95～R-97、拾页 R-23～R-24、工作台 R-66，#340）。

核心待证性质（全部零 `sorry`，仅依赖 Lean 三条标准公理）：
1. 没有用户受信确认，标了「要确认」的请求永远发不出去，包括经普通 `request`、Agent 工具与试排同意；
2. 确认时的摘要、分组、须知摘要与目标绑定和实际发出去的永远一致；确认界面开着期间书稿改动任一字导致摘要变化即作废并要求重新确认；
3. 一次确认最多产生一次提交与一次上架；网络中断/结果不明时绝不自动重发，在只读查询远端状态前任何写操作均被拒绝；确认后改稿不撤回已确认发布，且能正确标明「发布的不是当前稿」。

实现到模型的映射表（实现在 `host/Longe.Core/ExternalPublishPolicy.cs`）：
  admitConfirmedSend        → ExternalPublishPolicy.AdmitConfirmedSend
  step / run                → ExternalPublishPolicy.Step / Run
  publishedMatchesCurrent   → ExternalPublishPolicy.PublishedMatchesCurrent
-/
namespace Formal.ExternalPublish

/-- 请求进入宿主的通道：普通 `window.Longe.request`、Agent 工具、试排同意，或宿主受信发布界面。 -/
inductive Channel where
  | ordinaryRequest
  | agentTool
  | typesetConsent
  | trustedPublishUi
  deriving DecidableEq, Repr

/-- 受确认保护的对外发布动作。 -/
inductive PublishAction where
  | submitAndPublish
  | publishOnly
  | changeGroups
  | withdraw
  deriving DecidableEq, Repr

/-- 确认时锁定的全部业务绑定：应用、书稿、目的地、账户、动作、书稿/版本摘要、拟发分组与须知摘要。 -/
structure PublishBinding where
  appId : Nat
  manuscriptId : Nat
  destinationId : Nat
  accountId : Nat
  action : PublishAction
  digest : Nat
  groups : List Nat
  noticeHash : Nat
  deriving DecidableEq, Repr

/-- 确认票据生命周期状态。 -/
inductive TicketState where
  | pending
  | confirmed
  | consumed
  | invalidated
  | unknownOutcome
  | settled
  deriving DecidableEq, Repr

/-- 网络中断所处的阶段。 -/
inductive DropStage where
  | submit
  | publish
  deriving DecidableEq, Repr

/-- 结果不明后向远端只读查询到的权威结果。 -/
inductive RemoteQueryResult where
  | alreadyLive
  | inReview
  | readyUnpublished
  | notFound
  deriving DecidableEq, Repr

/-- 单次受信确认票据。 -/
structure PublishTicket where
  ticketId : Nat
  binding : PublishBinding
  noticeChecked : Bool
  state : TicketState
  submitCount : Nat
  publishCount : Nat
  submitSucceeded : Bool
  reconciled : Bool
  deriving DecidableEq, Repr

/-- 发包准入判定结果。 -/
inductive SendVerdict where
  | allowSend (binding : PublishBinding)
  | denyRequiresConfirmation
  | denyAppInactive
  | denyAccountNotReady
  | denyPreflightFailed
  | denyNoConfirmation
  | denyNotConfirmed
  | denyNoticeUnchecked
  | denyConfirmationInvalidated
  | denyConfirmationConsumed
  | denyOutcomeUnknownMustQuery
  | denyDraftChangedReconfirm
  | denyBindingMismatch
  | denyAlreadySubmitted
  deriving DecidableEq, Repr

/-- 动作是否要求实时核对当前书稿摘要与预检通过。 -/
def actionChecksDraftDigest : PublishAction → Bool
  | .submitAndPublish => true
  | .publishOnly => true
  | .changeGroups => false
  | .withdraw => false

/-- R-95、R-96、R-97、工作台 R-66：受确认路径发包前的统一纯门禁。 -/
def admitConfirmedSend
    (channel : Channel)
    (requiresConfirm : Bool)
    (preflightOk : Bool)
    (appActive : Bool)
    (accountReady : Bool)
    (ticket : Option PublishTicket)
    (liveDigest : Nat)
    (sendBinding : PublishBinding) : SendVerdict :=
  if !requiresConfirm then
    match channel with
    | .agentTool => .denyRequiresConfirmation
    | _ =>
      if !appActive then .denyAppInactive
      else .allowSend sendBinding
  else if channel != .trustedPublishUi then
    .denyRequiresConfirmation
  else if !appActive then
    .denyAppInactive
  else if !accountReady then
    .denyAccountNotReady
  else if actionChecksDraftDigest sendBinding.action && !preflightOk then
    .denyPreflightFailed
  else
    match ticket with
    | none => .denyNoConfirmation
    | some t =>
      match t.state with
      | .unknownOutcome => .denyOutcomeUnknownMustQuery
      | .invalidated => .denyConfirmationInvalidated
      | .consumed | .settled => .denyConfirmationConsumed
      | .pending => .denyNotConfirmed
      | .confirmed =>
        if !t.noticeChecked then .denyNoticeUnchecked
        else if actionChecksDraftDigest t.binding.action && t.binding.digest != liveDigest then
          .denyDraftChangedReconfirm
        else if t.binding != sendBinding then
          .denyBindingMismatch
        else if t.binding.action == .publishOnly && t.publishCount ≥ 1 then
          .denyAlreadySubmitted
        else if t.binding.action != .publishOnly && t.submitCount ≥ 1 then
          .denyAlreadySubmitted
        else
          .allowSend sendBinding

/-- 状态机事件。 -/
inductive PublishEvent where
  | openDialog (ticketId : Nat) (binding : PublishBinding)
  | draftEdited (newDigest : Nat)
  | confirmDialog (noticeChecked : Bool) (liveDigest : Nat)
  | cancelDialog
  | executeStep1 (channel : Channel) (preflightOk appActive accountReady : Bool) (liveDigest : Nat) (sendBinding : PublishBinding)
  | step1Succeeded
  | executeStep2Publish (sendBinding : PublishBinding)
  | step2Succeeded
  | networkDropped (stage : DropStage)
  | autoRetryAttempt
  | queryRemote (found : RemoteQueryResult)
  deriving DecidableEq, Repr

/-- 单步可观测结果。 -/
inductive StepOutcome where
  | opened (ticketId : Nat)
  | ignored
  | invalidated
  | confirmed
  | rejected (verdict : SendVerdict)
  | sentStep1 (binding : PublishBinding)
  | step1Done
  | sentStep2Publish (binding : PublishBinding)
  | completed
  | markedUnknown (stage : DropStage)
  | reconciled (found : RemoteQueryResult)
  deriving DecidableEq, Repr

/-- 状态机状态：当前确认票据（可选）与当前书稿实时摘要。 -/
structure MachineState where
  ticket : Option PublishTicket
  currentDigest : Nat
  deriving DecidableEq, Repr

/-- 核心状态迁移（R-96、R-97）。 -/
def step (s : MachineState) (ev : PublishEvent) : MachineState × StepOutcome :=
  match ev with
  | .openDialog tid binding =>
    match s.ticket with
    | some t =>
      if t.state == .unknownOutcome then (s, .rejected .denyOutcomeUnknownMustQuery)
      else
        let fresh : PublishTicket :=
          { ticketId := tid, binding := binding, noticeChecked := false, state := .pending,
            submitCount := 0, publishCount := 0, submitSucceeded := false, reconciled := false }
        ({ s with ticket := some fresh }, .opened tid)
    | none =>
      let fresh : PublishTicket :=
        { ticketId := tid, binding := binding, noticeChecked := false, state := .pending,
          submitCount := 0, publishCount := 0, submitSucceeded := false, reconciled := false }
      ({ s with ticket := some fresh }, .opened tid)

  | .draftEdited newDigest =>
    let s1 := { s with currentDigest := newDigest }
    match s.ticket with
    | some t =>
      if t.state == .pending && actionChecksDraftDigest t.binding.action && newDigest != t.binding.digest then
        ({ s1 with ticket := some { t with state := .invalidated } }, .invalidated)
      else
        (s1, .ignored)
    | none => (s1, .ignored)

  | .confirmDialog noticeChecked liveDigest =>
    match s.ticket with
    | none => (s, .rejected .denyNoConfirmation)
    | some t =>
      match t.state with
      | .unknownOutcome => (s, .rejected .denyOutcomeUnknownMustQuery)
      | .invalidated => (s, .rejected .denyConfirmationInvalidated)
      | .consumed | .settled => (s, .rejected .denyConfirmationConsumed)
      | .confirmed => (s, .rejected .denyConfirmationConsumed)
      | .pending =>
        if !noticeChecked then
          (s, .rejected .denyNoticeUnchecked)
        else if actionChecksDraftDigest t.binding.action &&
            (liveDigest != t.binding.digest || s.currentDigest != t.binding.digest) then
          ({ s with ticket := some { t with state := .invalidated } }, .rejected .denyDraftChangedReconfirm)
        else
          ({ s with ticket := some { t with noticeChecked := true, state := .confirmed } }, .confirmed)

  | .cancelDialog =>
    match s.ticket with
    | some t =>
      if t.state == .pending || t.state == .confirmed then
        ({ s with ticket := some { t with state := .invalidated } }, .invalidated)
      else
        (s, .ignored)
    | none => (s, .ignored)

  | .executeStep1 channel preflightOk appActive accountReady liveDigest sendBinding =>
    match admitConfirmedSend channel true preflightOk appActive accountReady s.ticket liveDigest sendBinding with
    | .allowSend b =>
      match s.ticket with
      | none => (s, .rejected .denyNoConfirmation)
      | some t =>
        let nextT :=
          if t.binding.action == .publishOnly then
            { t with state := .consumed, publishCount := t.publishCount + 1 }
          else
            { t with state := .consumed, submitCount := t.submitCount + 1 }
        ({ s with ticket := some nextT }, .sentStep1 b)
    | v =>
      match s.ticket with
      | some t =>
        if v == .denyDraftChangedReconfirm && (t.state == .pending || t.state == .confirmed) then
          ({ s with ticket := some { t with state := .invalidated } }, .rejected v)
        else
          (s, .rejected v)
      | none => (s, .rejected v)

  | .step1Succeeded =>
    match s.ticket with
    | some t =>
      if t.state == .consumed && !t.submitSucceeded && t.binding.action == .submitAndPublish then
        ({ s with ticket := some { t with submitSucceeded := true } }, .step1Done)
      else if t.state == .consumed && t.binding.action != .submitAndPublish then
        ({ s with ticket := some { t with state := .settled } }, .completed)
      else
        (s, .ignored)
    | none => (s, .ignored)

  | .executeStep2Publish sendBinding =>
    match s.ticket with
    | none => (s, .rejected .denyNoConfirmation)
    | some t =>
      if t.state == .unknownOutcome then (s, .rejected .denyOutcomeUnknownMustQuery)
      else if t.state != .consumed || !t.submitSucceeded || t.binding.action != .submitAndPublish then
        (s, .rejected .denyNotConfirmed)
      else if t.publishCount ≥ 1 then
        (s, .rejected .denyAlreadySubmitted)
      else if t.binding != sendBinding then
        (s, .rejected .denyBindingMismatch)
      else
        let nextT := { t with publishCount := t.publishCount + 1 }
        ({ s with ticket := some nextT }, .sentStep2Publish sendBinding)

  | .step2Succeeded =>
    match s.ticket with
    | some t =>
      if t.state == .consumed && t.publishCount == 1 then
        ({ s with ticket := some { t with state := .settled } }, .completed)
      else
        (s, .ignored)
    | none => (s, .ignored)

  | .networkDropped stage =>
    match s.ticket with
    | some t =>
      if t.state == .consumed then
        ({ s with ticket := some { t with state := .unknownOutcome, reconciled := false } }, .markedUnknown stage)
      else
        (s, .ignored)
    | none => (s, .ignored)

  | .autoRetryAttempt =>
    -- R-97：任何情况下绝不自动重试或重发。
    match s.ticket with
    | some t =>
      if t.state == .unknownOutcome then (s, .rejected .denyOutcomeUnknownMustQuery)
      else (s, .rejected .denyConfirmationConsumed)
    | none => (s, .rejected .denyNoConfirmation)

  | .queryRemote found =>
    match s.ticket with
    | some t =>
      if t.state == .unknownOutcome then
        ({ s with ticket := some { t with state := .settled, reconciled := true } }, .reconciled found)
      else
        (s, .ignored)
    | none => (s, .ignored)

def run (s : MachineState) (evs : List PublishEvent) : MachineState × List StepOutcome :=
  evs.foldl (fun (acc, outs) ev =>
    let (next, out) := step acc ev
    (next, outs ++ [out])) (s, [])

/-- R-24：已发布稿摘要与当前书稿摘要不一致时标明「发布的不是当前稿」。 -/
def publishedMatchesCurrent (publishedDigest currentDigest : Nat) : Bool :=
  publishedDigest == currentDigest

/-- 核心状态不变量：单张确认票据至多产生一次提交与一次上架，且待确认态计数必为 0。 -/
def wellFormed (s : MachineState) : Prop :=
  match s.ticket with
  | none => True
  | some t =>
    t.submitCount ≤ 1 ∧ t.publishCount ≤ 1 ∧
    ((t.state = .pending ∨ t.state = .confirmed) → t.submitCount = 0 ∧ t.publishCount = 0)

/-! ## 性质证明 -/

-- 性质 1a（R-95）：普通 `window.Longe.request` 永远发不出标了「要确认」的请求。
theorem ordinary_request_never_sends_confirmed
    (preflightOk appActive accountReady : Bool) (ticket : Option PublishTicket)
    (liveDigest : Nat) (b out : PublishBinding) :
    admitConfirmedSend .ordinaryRequest true preflightOk appActive accountReady ticket liveDigest b ≠ .allowSend out := by
  simp [admitConfirmedSend]

-- 性质 1b（工作台 R-66、M15-13）：Agent 工具永远发不出标了「要确认」的请求（即便不标也拒绝）。
theorem agent_tool_never_sends
    (requiresConfirm preflightOk appActive accountReady : Bool) (ticket : Option PublishTicket)
    (liveDigest : Nat) (b out : PublishBinding) :
    admitConfirmedSend .agentTool requiresConfirm preflightOk appActive accountReady ticket liveDigest b ≠ .allowSend out := by
  cases requiresConfirm <;> simp [admitConfirmedSend]

-- 性质 1c（R-94、M15-13）：试排同意永远发不出标了「要确认」的发布请求。
theorem typeset_consent_never_sends_confirmed
    (preflightOk appActive accountReady : Bool) (ticket : Option PublishTicket)
    (liveDigest : Nat) (b out : PublishBinding) :
    admitConfirmedSend .typesetConsent true preflightOk appActive accountReady ticket liveDigest b ≠ .allowSend out := by
  simp [admitConfirmedSend]

-- 性质 1d（R-96）：没有确认票据、尚未点确认、未勾须知或已作废/已消费时，永远发不出去。
theorem no_confirmation_never_sends
    (ch : Channel) (preflightOk appActive accountReady : Bool)
    (liveDigest : Nat) (b out : PublishBinding) :
    admitConfirmedSend ch true preflightOk appActive accountReady none liveDigest b ≠ .allowSend out := by
  unfold admitConfirmedSend
  cases ch <;> cases appActive <;> cases accountReady <;> cases actionChecksDraftDigest b.action <;> cases preflightOk <;> simp

theorem unconfirmed_pending_never_sends
    (ch : Channel) (preflightOk appActive accountReady : Bool)
    (t : PublishTicket) (hp : t.state = .pending)
    (liveDigest : Nat) (b out : PublishBinding) :
    admitConfirmedSend ch true preflightOk appActive accountReady (some t) liveDigest b ≠ .allowSend out := by
  unfold admitConfirmedSend
  cases ch <;> cases appActive <;> cases accountReady <;> cases actionChecksDraftDigest b.action <;> cases preflightOk <;> simp [hp]

theorem unchecked_notice_never_sends
    (ch : Channel) (preflightOk appActive accountReady : Bool)
    (t : PublishTicket) (hn : t.noticeChecked = false)
    (liveDigest : Nat) (b out : PublishBinding) :
    admitConfirmedSend ch true preflightOk appActive accountReady (some t) liveDigest b ≠ .allowSend out := by
  unfold admitConfirmedSend
  cases ch <;> cases appActive <;> cases accountReady <;> cases actionChecksDraftDigest b.action <;> cases preflightOk <;> cases hs : t.state <;> simp [hs, hn]

-- 性质 2a（R-96）：只要放行发送，必来自受信发布界面、持已确认且勾选须知的票据，
-- 且发出去的摘要、分组、须知与目的地/账户绑定与确认时完全一致。
theorem allow_implies_exact_confirmed_binding
    (ch : Channel) (preflightOk appActive accountReady : Bool)
    (ticket : Option PublishTicket) (liveDigest : Nat) (b out : PublishBinding)
    (h : admitConfirmedSend ch true preflightOk appActive accountReady ticket liveDigest b = .allowSend out) :
    ch = .trustedPublishUi ∧
    ∃ t, ticket = some t ∧
      t.state = .confirmed ∧
      t.noticeChecked = true ∧
      t.binding = b ∧
      out = b ∧
      t.binding.digest = out.digest ∧
      t.binding.groups = out.groups ∧
      t.binding.noticeHash = out.noticeHash ∧
      (actionChecksDraftDigest b.action = true → out.digest = liveDigest) := by
  unfold admitConfirmedSend at h
  cases hch : ch <;> simp [hch] at h
  cases hap : appActive <;> simp [hap] at h
  cases hac : accountReady <;> simp [hac] at h
  split at h
  · simp at h
  · cases ticket with
    | none => simp at h
    | some t =>
      cases hst : t.state <;> simp [hst] at h
      cases hnc : t.noticeChecked <;> simp [hnc] at h
      split at h
      · simp at h
      · rename_i hdig
        split at h
        · rename_i hbeq
          split at h
          · simp at h
          · split at h
            · simp at h
            · injection h with hout
              subst hout
              refine ⟨rfl, t, rfl, hst, hnc, hbeq, rfl, congrArg PublishBinding.digest hbeq,
                congrArg PublishBinding.groups hbeq, congrArg PublishBinding.noticeHash hbeq, ?_⟩
              intro hact
              rw [hbeq] at hdig
              simp only [hact, not_and, Decidable.not_not] at hdig
              exact hdig trivial
        · simp at h

-- 性质 2b（R-96）：确认界面开着时书稿改任一字导致摘要变化，立即作废本次确认，此后无法确认也无法发送。
theorem edit_while_open_invalidates_confirmation
    (s : MachineState) (t : PublishTicket) (newDigest : Nat)
    (ht : s.ticket = some t) (hp : t.state = .pending)
    (hact : actionChecksDraftDigest t.binding.action = true)
    (hdiff : newDigest ≠ t.binding.digest) :
    let (s1, out) := step s (.draftEdited newDigest)
    out = .invalidated ∧
    (∃ t1, s1.ticket = some t1 ∧ t1.state = .invalidated) ∧
    (step s1 (.confirmDialog true newDigest)).2 = .rejected .denyConfirmationInvalidated := by
  have hne : (newDigest != t.binding.digest) = true := bne_iff_ne.mpr hdiff
  simp [step, ht, hp, hact, hne]

-- 性质 2c（R-96）：点确认时若实时摘要已与确认界面不一致，拒绝确认并作废票据。
theorem confirm_with_changed_digest_rejects_and_invalidates
    (s : MachineState) (t : PublishTicket) (liveDigest : Nat)
    (ht : s.ticket = some t) (hp : t.state = .pending)
    (hact : actionChecksDraftDigest t.binding.action = true)
    (hdiff : liveDigest ≠ t.binding.digest) :
    let (s1, out) := step s (.confirmDialog true liveDigest)
    out = .rejected .denyDraftChangedReconfirm ∧
    ∃ t1, s1.ticket = some t1 ∧ t1.state = .invalidated := by
  have hne : (liveDigest != t.binding.digest) = true := bne_iff_ne.mpr hdiff
  simp [step, ht, hp, hact, hne]

-- 性质 2d（R-96）：两步发布的第二步上架发出的摘要与分组必然严格等于确认时绑定的摘要与分组。
theorem step2_publish_matches_confirmed_digest_and_groups
    (s : MachineState) (t : PublishTicket) (b out : PublishBinding)
    (ht : s.ticket = some t)
    (h : (step s (.executeStep2Publish b)).2 = .sentStep2Publish out) :
    out = t.binding ∧ out.digest = t.binding.digest ∧ out.groups = t.binding.groups := by
  unfold step at h
  simp only [ht] at h
  split at h
  · simp at h
  · split at h
    · simp at h
    · split at h
      · simp at h
      · split at h
        · simp at h
        · simp at h
          have heq : t.binding = b := by
            rename_i hneq
            simpa using hneq
          subst h
          exact ⟨heq.symm, congrArg PublishBinding.digest heq.symm, congrArg PublishBinding.groups heq.symm⟩

-- 性质 3a（R-96）：不变量保持——任意事件序列下，一次确认至多产生一次提交（submitCount ≤ 1）与一次上架（publishCount ≤ 1）。
theorem step_preserves_wellFormed (s : MachineState) (ev : PublishEvent) (hwf : wellFormed s) :
    wellFormed (step s ev).1 := by
  cases ev with
  | openDialog tid binding =>
    cases ht : s.ticket with
    | none => simp [step, wellFormed, ht]
    | some t =>
      simp only [step, ht]
      split
      · exact hwf
      · simp [wellFormed]
  | draftEdited newDigest =>
    cases ht : s.ticket with
    | none => simp [step, wellFormed, ht]
    | some t =>
      simp only [wellFormed, ht] at hwf
      simp only [step, ht]
      split
      · simp [wellFormed, hwf.1, hwf.2.1]
      · exact hwf
  | confirmDialog noticeChecked liveDigest =>
    cases ht : s.ticket with
    | none => simp [step, wellFormed, ht]
    | some t =>
      simp only [wellFormed, ht] at hwf
      simp only [step, ht]
      cases hst : t.state
      · simp only
        split
        · simpa [wellFormed, ht] using hwf
        · split
          · simp [wellFormed, hwf.1, hwf.2.1]
          · simp [wellFormed, hwf.2.2 (Or.inl hst)]
      · simpa [wellFormed, ht] using hwf
      · simpa [wellFormed, ht] using hwf
      · simpa [wellFormed, ht] using hwf
      · simpa [wellFormed, ht] using hwf
      · simpa [wellFormed, ht] using hwf
  | cancelDialog =>
    cases ht : s.ticket with
    | none => simp [step, wellFormed, ht]
    | some t =>
      simp only [wellFormed, ht] at hwf
      simp only [step, ht]
      split
      · simp [wellFormed, hwf.1, hwf.2.1]
      · simpa [wellFormed, ht] using hwf
  | executeStep1 channel preflightOk appActive accountReady liveDigest sendBinding =>
    simp only [step]
    cases had : admitConfirmedSend channel true preflightOk appActive accountReady s.ticket liveDigest sendBinding with
    | allowSend b =>
      have ⟨_, t, ht, hconf, _, _, _, _, _, _, _⟩ :=
        allow_implies_exact_confirmed_binding channel preflightOk appActive accountReady s.ticket liveDigest sendBinding b had
      simp only [wellFormed, ht] at hwf
      have hzero := hwf.2.2 (Or.inr hconf)
      simp only [ht]
      split <;> simp [wellFormed, hzero.1, hzero.2]
    | denyRequiresConfirmation | denyAppInactive | denyAccountNotReady | denyPreflightFailed
      | denyNoConfirmation | denyNotConfirmed | denyNoticeUnchecked | denyConfirmationInvalidated
      | denyConfirmationConsumed | denyOutcomeUnknownMustQuery | denyDraftChangedReconfirm
      | denyBindingMismatch | denyAlreadySubmitted =>
      cases ht : s.ticket with
      | none => simp [wellFormed, ht]
      | some t =>
        simp only [wellFormed, ht] at hwf
        simp only
        split
        · simp [wellFormed, hwf.1, hwf.2.1]
        · simpa [wellFormed, ht] using hwf
  | step1Succeeded =>
    cases ht : s.ticket with
    | none => simp [step, wellFormed, ht]
    | some t =>
      simp only [wellFormed, ht] at hwf
      simp only [step, ht]
      split
      · rename_i hcond
        simp only [Bool.and_eq_true, beq_iff_eq] at hcond
        simp [wellFormed, hwf.1, hwf.2.1, hcond.1.1]
      · split
        · simp [wellFormed, hwf.1, hwf.2.1]
        · simpa [wellFormed, ht] using hwf
  | executeStep2Publish sendBinding =>
    cases ht : s.ticket with
    | none => simp [step, wellFormed, ht]
    | some t =>
      simp only [wellFormed, ht] at hwf
      simp only [step, ht]
      split
      · simpa [wellFormed, ht] using hwf
      · split
        · simpa [wellFormed, ht] using hwf
        · split
          · simpa [wellFormed, ht] using hwf
          · split
            · simpa [wellFormed, ht] using hwf
            · rename_i _ hnc hge _
              have hst : t.state = .consumed := by
                simp only [Bool.or_eq_true, bne_iff_ne, ne_eq, not_or, Decidable.not_not] at hnc
                exact hnc.1.1
              have hle : t.publishCount + 1 ≤ 1 := by omega
              simp [wellFormed, hwf.1, hle, hst]
  | step2Succeeded =>
    cases ht : s.ticket with
    | none => simp [step, wellFormed, ht]
    | some t =>
      simp only [wellFormed, ht] at hwf
      simp only [step, ht]
      split
      · simp [wellFormed, hwf.1, hwf.2.1]
      · simpa [wellFormed, ht] using hwf
  | networkDropped stage =>
    cases ht : s.ticket with
    | none => simp [step, wellFormed, ht]
    | some t =>
      simp only [wellFormed, ht] at hwf
      simp only [step, ht]
      split
      · simp [wellFormed, hwf.1, hwf.2.1]
      · simpa [wellFormed, ht] using hwf
  | autoRetryAttempt =>
    cases ht : s.ticket with
    | none => simp [step, wellFormed, ht]
    | some t =>
      simp only [step, ht]
      split <;> exact hwf
  | queryRemote found =>
    cases ht : s.ticket with
    | none => simp [step, wellFormed, ht]
    | some t =>
      simp only [wellFormed, ht] at hwf
      simp only [step, ht]
      split
      · simp [wellFormed, hwf.1, hwf.2.1]
      · simpa [wellFormed, ht] using hwf

theorem run_preserves_wellFormed (s : MachineState) (evs : List PublishEvent) (hwf : wellFormed s) :
    wellFormed (run s evs).1 := by
  unfold run
  suffices h : ∀ (acc : MachineState) (outs : List StepOutcome), wellFormed acc →
      wellFormed (evs.foldl (fun (a, os) ev => let (n, o) := step a ev; (n, os ++ [o])) (acc, outs)).1 from
    h s [] hwf
  induction evs with
  | nil => intro acc _ ha; exact ha
  | cons ev rest ih =>
    intro acc outs ha
    exact ih (step acc ev).1 (outs ++ [(step acc ev).2]) (step_preserves_wellFormed acc ev ha)

-- 性质 3b（R-96）：已消费的确认票据永远不能再发起第二次提交。
theorem consumed_ticket_never_resubmits
    (ch : Channel) (preflightOk appActive accountReady : Bool)
    (t : PublishTicket) (hc : t.state = .consumed)
    (liveDigest : Nat) (b out : PublishBinding) :
    admitConfirmedSend ch true preflightOk appActive accountReady (some t) liveDigest b ≠ .allowSend out := by
  unfold admitConfirmedSend
  cases ch <;> cases appActive <;> cases accountReady <;> cases actionChecksDraftDigest b.action <;> cases preflightOk <;> simp [hc]

-- 性质 3c（R-97）：网络中断进入结果不明态后，自动重试、重新提交、补上架与新开确认一律被拒绝，必须先查询远端状态。
theorem unknown_outcome_blocks_all_sends
    (s : MachineState) (t : PublishTicket) (ht : s.ticket = some t) (hu : t.state = .unknownOutcome)
    (ch : Channel) (preflightOk appActive accountReady : Bool) (liveDigest : Nat) (b : PublishBinding) (tid : Nat) :
    (step s .autoRetryAttempt).2 = .rejected .denyOutcomeUnknownMustQuery ∧
    (step s (.executeStep2Publish b)).2 = .rejected .denyOutcomeUnknownMustQuery ∧
    (step s (.openDialog tid b)).2 = .rejected .denyOutcomeUnknownMustQuery ∧
    (∀ out, admitConfirmedSend ch true preflightOk appActive accountReady s.ticket liveDigest b ≠ .allowSend out) := by
  refine ⟨by simp [step, ht, hu], by simp [step, ht, hu], by simp [step, ht, hu], ?_⟩
  intro out
  unfold admitConfirmedSend
  cases ch <;> cases appActive <;> cases accountReady <;> cases actionChecksDraftDigest b.action <;> cases preflightOk <;> simp [ht, hu]

-- 性质 3d（R-97）：只读查询远端状态绝不增加提交或上架计数，且将结果不明转为已核对终态。
theorem query_remote_is_readonly_and_settles
    (s : MachineState) (t : PublishTicket) (ht : s.ticket = some t) (hu : t.state = .unknownOutcome)
    (found : RemoteQueryResult) :
    let (s1, out) := step s (.queryRemote found)
    out = .reconciled found ∧
    ∃ t1, s1.ticket = some t1 ∧
      t1.state = .settled ∧
      t1.reconciled = true ∧
      t1.submitCount = t.submitCount ∧
      t1.publishCount = t.publishCount := by
  simp [step, ht, hu]

-- 性质 3e（拾页 R-24）：发布以后书稿又改字时，不撤销已确认/已消费的发布，且准确标明「发布的不是当前稿」。
theorem edit_after_confirm_preserves_ticket_and_marks_not_current
    (s : MachineState) (t : PublishTicket) (newDigest : Nat)
    (ht : s.ticket = some t) (hnotPending : t.state ≠ .pending)
    (hdiff : newDigest ≠ t.binding.digest) :
    (step s (.draftEdited newDigest)).1.ticket = some t ∧
    publishedMatchesCurrent t.binding.digest newDigest = false := by
  have hne : (t.state == .pending) = false := beq_false_of_ne hnotPending
  have hdig : (t.binding.digest == newDigest) = false := beq_false_of_ne (Ne.symm hdiff)
  simp [step, ht, hne, publishedMatchesCurrent, hdig]

end Formal.ExternalPublish
