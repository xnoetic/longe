import Formal.ExternalPublish
import Formal.ExhaustiveDomain
import Formal.VectorKit

/-!
通用对外发布与受信确认模型（R-95～R-97、拾页 R-23～R-24、工作台 R-66）的确定性回放向量。
所有向量名均保持在 45 字符以内，避免 xUnit TRX 截断撞名。
-/
namespace Formal.ExternalPublish

instance : FiniteDomain Channel where
  all := [.ordinaryRequest, .agentTool, .typesetConsent, .trustedPublishUi]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain PublishAction where
  all := [.submitAndPublish, .publishOnly, .changeGroups, .withdraw]
  complete := by intro x; cases x <;> simp

def channelName : Channel → String
  | .ordinaryRequest => "ordinary_request"
  | .agentTool => "agent_tool"
  | .typesetConsent => "typeset_consent"
  | .trustedPublishUi => "trusted_publish_ui"

def channelShort : Channel → String
  | .ordinaryRequest => "req"
  | .agentTool => "agt"
  | .typesetConsent => "typ"
  | .trustedPublishUi => "ui"

def actionName : PublishAction → String
  | .submitAndPublish => "submit_and_publish"
  | .publishOnly => "publish_only"
  | .changeGroups => "change_groups"
  | .withdraw => "withdraw"

def actionShort : PublishAction → String
  | .submitAndPublish => "sub"
  | .publishOnly => "pub"
  | .changeGroups => "grp"
  | .withdraw => "wdr"

def ticketStateName : TicketState → String
  | .pending => "pending"
  | .confirmed => "confirmed"
  | .consumed => "consumed"
  | .invalidated => "invalidated"
  | .unknownOutcome => "unknown_outcome"
  | .settled => "settled"

def dropStageName : DropStage → String
  | .submit => "submit"
  | .publish => "publish"

def remoteFoundName : RemoteQueryResult → String
  | .alreadyLive => "already_live"
  | .inReview => "in_review"
  | .readyUnpublished => "ready_unpublished"
  | .notFound => "not_found"

def verdictName : SendVerdict → String
  | .allowSend _ => "allow_send"
  | .denyRequiresConfirmation => "deny_requires_confirmation"
  | .denyAppInactive => "deny_app_inactive"
  | .denyAccountNotReady => "deny_account_not_ready"
  | .denyPreflightFailed => "deny_preflight_failed"
  | .denyNoConfirmation => "deny_no_confirmation"
  | .denyNotConfirmed => "deny_not_confirmed"
  | .denyNoticeUnchecked => "deny_notice_unchecked"
  | .denyConfirmationInvalidated => "deny_confirmation_invalidated"
  | .denyConfirmationConsumed => "deny_confirmation_consumed"
  | .denyOutcomeUnknownMustQuery => "deny_outcome_unknown_must_query"
  | .denyDraftChangedReconfirm => "deny_draft_changed_reconfirm"
  | .denyBindingMismatch => "deny_binding_mismatch"
  | .denyAlreadySubmitted => "deny_already_submitted"

def outcomeName : StepOutcome → String
  | .opened tid => s!"opened:{tid}"
  | .ignored => "ignored"
  | .invalidated => "invalidated"
  | .confirmed => "confirmed"
  | .rejected v => "rejected:" ++ verdictName v
  | .sentStep1 b => s!"sent1:{actionShort b.action}:{b.digest}:{b.groups.length}"
  | .step1Done => "step1_done"
  | .sentStep2Publish b => s!"sent2:{b.digest}:{b.groups.length}"
  | .completed => "completed"
  | .markedUnknown st => "unknown:" ++ dropStageName st
  | .reconciled f => "reconciled:" ++ remoteFoundName f

def objJson (fields : List (String × String)) : String :=
  "{" ++ String.intercalate "," (fields.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def bindingJson (b : PublishBinding) : String :=
  objJson
    [("appId", natJson b.appId),
     ("manuscriptId", natJson b.manuscriptId),
     ("destinationId", natJson b.destinationId),
     ("accountId", natJson b.accountId),
     ("action", strJson (actionName b.action)),
     ("digest", natJson b.digest),
     ("groups", listJson natJson b.groups),
     ("noticeHash", natJson b.noticeHash)]

def ticketJson : Option PublishTicket → String
  | none => "null"
  | some t =>
    objJson
      [("ticketId", natJson t.ticketId),
       ("binding", bindingJson t.binding),
       ("noticeChecked", boolJson t.noticeChecked),
       ("state", strJson (ticketStateName t.state)),
       ("submitCount", natJson t.submitCount),
       ("publishCount", natJson t.publishCount),
       ("submitSucceeded", boolJson t.submitSucceeded),
       ("reconciled", boolJson t.reconciled)]

def baseBinding (act : PublishAction) : PublishBinding :=
  { appId := 1, manuscriptId := 10, destinationId := 1, accountId := 1,
    action := act, digest := 100, groups := [1, 2], noticeHash := 77 }

/-- 穷举 4 通道 × 4 动作 × 2 确认开关 = 32 条通道门禁矩阵。 -/
def channelMatrixVectors : List String :=
  exhaustiveVectors (α := (Channel × PublishAction) × Bool) fun ((ch, act), reqConf) =>
    let b := baseBinding act
    let t : PublishTicket := ⟨1, b, true, .confirmed, 0, 0, false, false⟩
    let v := admitConfirmedSend ch reqConf true true true (some t) b.digest b
    vec "admit"
      (s!"ch-{channelShort ch}-{actionShort act}-{if reqConf then "c" else "o"}")
      [("channel", strJson (channelName ch)),
       ("requiresConfirm", boolJson reqConf),
       ("preflightOk", "true"),
       ("appActive", "true"),
       ("accountReady", "true"),
       ("ticket", ticketJson (some t)),
       ("liveDigest", natJson b.digest),
       ("sendBinding", bindingJson b)]
      (strJson (verdictName v))

example : channelMatrixVectors.length = exhaustiveCard ((Channel × PublishAction) × Bool) :=
  exhaustiveVectors_length _

/-- 票据状态、须知、预检、实时摘要与绑定一致性矩阵。 -/
def guardCases : List (String × Bool × Bool × Bool × Option PublishTicket × Nat × PublishBinding) :=
  let b := baseBinding .submitAndPublish
  let okT : PublishTicket := ⟨1, b, true, .confirmed, 0, 0, false, false⟩
  let grpB := baseBinding .changeGroups
  let grpT : PublishTicket := ⟨2, grpB, true, .confirmed, 0, 0, false, false⟩
  let wdrB := baseBinding .withdraw
  let wdrT : PublishTicket := ⟨3, wdrB, true, .confirmed, 0, 0, false, false⟩
  [ ("no-ticket", true, true, true, none, 100, b),
    ("pending-ticket", true, true, true, some { okT with state := .pending }, 100, b),
    ("invalidated-ticket", true, true, true, some { okT with state := .invalidated }, 100, b),
    ("consumed-ticket", true, true, true, some { okT with state := .consumed, submitCount := 1 }, 100, b),
    ("settled-ticket", true, true, true, some { okT with state := .settled, submitCount := 1 }, 100, b),
    ("unknown-ticket", true, true, true, some { okT with state := .unknownOutcome, submitCount := 1 }, 100, b),
    ("notice-unchecked", true, true, true, some { okT with noticeChecked := false }, 100, b),
    ("app-inactive", true, false, true, some okT, 100, b),
    ("account-not-ready", true, true, false, some okT, 100, b),
    ("preflight-failed", false, true, true, some okT, 100, b),
    ("draft-changed-live", true, true, true, some okT, 101, b),
    ("digest-mismatch", true, true, true, some okT, 100, { b with digest := 101 }),
    ("groups-mismatch", true, true, true, some okT, 100, { b with groups := [1, 3] }),
    ("notice-hash-mismatch", true, true, true, some okT, 100, { b with noticeHash := 88 }),
    ("account-mismatch", true, true, true, some okT, 100, { b with accountId := 2 }),
    ("dest-mismatch", true, true, true, some okT, 100, { b with destinationId := 2 }),
    ("already-submitted", true, true, true, some { okT with submitCount := 1 }, 100, b),
    ("groups-action-ok", false, true, true, some grpT, 999, grpB),
    ("groups-action-mismatch", false, true, true, some grpT, 999, { grpB with groups := [2] }),
    ("withdraw-action-ok", false, true, true, some wdrT, 999, wdrB) ]

def guardVectors : List String :=
  guardCases.map fun (name, pf, act, acc, t, liveDig, sb) =>
    let v := admitConfirmedSend .trustedPublishUi true pf act acc t liveDig sb
    vec "admit" ("g-" ++ name)
      [("channel", strJson "trusted_publish_ui"),
       ("requiresConfirm", "true"),
       ("preflightOk", boolJson pf),
       ("appActive", boolJson act),
       ("accountReady", boolJson acc),
       ("ticket", ticketJson t),
       ("liveDigest", natJson liveDig),
       ("sendBinding", bindingJson sb)]
      (strJson (verdictName v))

def eventJson : PublishEvent → String
  | .openDialog tid b => objJson [("event", strJson "openDialog"), ("ticketId", natJson tid), ("binding", bindingJson b)]
  | .draftEdited d => objJson [("event", strJson "draftEdited"), ("newDigest", natJson d)]
  | .confirmDialog nc ld => objJson [("event", strJson "confirmDialog"), ("noticeChecked", boolJson nc), ("liveDigest", natJson ld)]
  | .cancelDialog => objJson [("event", strJson "cancelDialog")]
  | .executeStep1 ch pf act acc ld sb =>
    objJson [("event", strJson "executeStep1"), ("channel", strJson (channelName ch)),
      ("preflightOk", boolJson pf), ("appActive", boolJson act), ("accountReady", boolJson acc),
      ("liveDigest", natJson ld), ("sendBinding", bindingJson sb)]
  | .step1Succeeded => objJson [("event", strJson "step1Succeeded")]
  | .executeStep2Publish sb => objJson [("event", strJson "executeStep2Publish"), ("sendBinding", bindingJson sb)]
  | .step2Succeeded => objJson [("event", strJson "step2Succeeded")]
  | .networkDropped st => objJson [("event", strJson "networkDropped"), ("stage", strJson (dropStageName st))]
  | .autoRetryAttempt => objJson [("event", strJson "autoRetryAttempt")]
  | .queryRemote f => objJson [("event", strJson "queryRemote"), ("found", strJson (remoteFoundName f))]

def sequenceCases : List (String × Nat × List PublishEvent) :=
  let b := baseBinding .submitAndPublish
  let bPub := baseBinding .publishOnly
  let bGrp := baseBinding .changeGroups
  let bWdr := baseBinding .withdraw
  [ ("two-step-happy", 100,
      [.openDialog 1 b, .confirmDialog true 100,
       .executeStep1 .trustedPublishUi true true true 100 b,
       .step1Succeeded, .executeStep2Publish b, .step2Succeeded]),
    ("no-resend-after-consumed", 100,
      [.openDialog 1 b, .confirmDialog true 100,
       .executeStep1 .trustedPublishUi true true true 100 b,
       .executeStep1 .trustedPublishUi true true true 100 b]),
    ("edit-while-open-invalidates", 100,
      [.openDialog 1 b, .draftEdited 101,
       .confirmDialog true 101,
       .executeStep1 .trustedPublishUi true true true 101 b]),
    ("edit-after-confirm-keeps-send", 100,
      [.openDialog 1 b, .confirmDialog true 100,
       .draftEdited 101,
       .executeStep1 .trustedPublishUi true true true 100 b,
       .step1Succeeded, .executeStep2Publish b, .step2Succeeded]),
    ("notice-unchecked-blocks", 100,
      [.openDialog 1 b, .confirmDialog false 100,
       .executeStep1 .trustedPublishUi true true true 100 b]),
    ("step2-groups-tamper-blocked", 100,
      [.openDialog 1 b, .confirmDialog true 100,
       .executeStep1 .trustedPublishUi true true true 100 b,
       .step1Succeeded,
       .executeStep2Publish { b with groups := [99] },
       .executeStep2Publish b, .step2Succeeded]),
    ("drop-after-submit-no-retry", 100,
      [.openDialog 1 b, .confirmDialog true 100,
       .executeStep1 .trustedPublishUi true true true 100 b,
       .networkDropped .submit,
       .autoRetryAttempt,
       .executeStep1 .trustedPublishUi true true true 100 b,
       .openDialog 2 b,
       .queryRemote .readyUnpublished,
       .openDialog 2 bPub, .confirmDialog true 100,
       .executeStep1 .trustedPublishUi true true true 100 bPub,
       .step1Succeeded]),
    ("drop-after-publish-reconcile", 100,
      [.openDialog 1 b, .confirmDialog true 100,
       .executeStep1 .trustedPublishUi true true true 100 b,
       .step1Succeeded,
       .executeStep2Publish b,
       .networkDropped .publish,
       .autoRetryAttempt,
       .executeStep2Publish b,
       .queryRemote .alreadyLive]),
    ("drop-new-work-absent-reconfirm", 100,
      [.openDialog 1 b, .confirmDialog true 100,
       .executeStep1 .trustedPublishUi true true true 100 b,
       .networkDropped .submit,
       .queryRemote .notFound,
       .openDialog 2 b, .confirmDialog true 100,
       .executeStep1 .trustedPublishUi true true true 100 b,
       .step1Succeeded, .executeStep2Publish b, .step2Succeeded]),
    ("ordinary-and-agent-rejected", 100,
      [.openDialog 1 b, .confirmDialog true 100,
       .executeStep1 .ordinaryRequest true true true 100 b,
       .executeStep1 .agentTool true true true 100 b,
       .executeStep1 .typesetConsent true true true 100 b,
       .executeStep1 .trustedPublishUi true true true 100 b]),
    ("change-groups-and-withdraw", 100,
      [.openDialog 1 bGrp, .confirmDialog true 100,
       .executeStep1 .trustedPublishUi false true true 100 bGrp, .step1Succeeded,
       .openDialog 2 bWdr, .confirmDialog true 100,
       .executeStep1 .trustedPublishUi false true true 100 bWdr, .step1Succeeded]) ]

def sequenceVectors : List String :=
  sequenceCases.map fun (name, initDig, evs) =>
    let (fin, outs) := run ⟨none, initDig⟩ evs
    let counts := match fin.ticket with
      | none => "none"
      | some t => s!"{ticketStateName t.state}:{t.submitCount}:{t.publishCount}"
    vec "sequence" name
      [("initialDigest", natJson initDig), ("events", listJson eventJson evs)]
      (objJson [("outcomes", listJson (strJson ∘ outcomeName) outs), ("final", strJson counts)])

def freshnessVectors : List String :=
  [("same-digest", 100, 100), ("edited-after-publish", 100, 101)].map fun (name, p, c) =>
    vec "freshness" name
      [("publishedDigest", natJson p), ("currentDigest", natJson c)]
      (boolJson (publishedMatchesCurrent p c))

def vectorFile : VectorFile :=
  { fileName := "external-publish-vectors.json"
    vectors := channelMatrixVectors ++ guardVectors ++ sequenceVectors ++ freshnessVectors }

end Formal.ExternalPublish
