import Formal.WaitingInbox
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.WaitingInbox

def callerName : CallerKind → String
  | .trustedUi => "trusted_ui"
  | .desktopQuit => "desktop_quit"
  | .sandboxApp => "sandbox_app"
  | .workbenchPage => "workbench_page"
  | .remoteTunnel => "remote_tunnel"

def kindName : ItemSourceKind → String
  | .sessionQuestion => "session_question"
  | .sessionApproval => "session_approval"
  | .resourceWriteDiff => "resource_write_diff"
  | .sessionExpired => "session_expired"
  | .boardAnomaly => "board_anomaly"
  | .boardReviewGroup => "board_review_group"
  | .boardOverdueAsk => "board_overdue_ask"
  | .appPendingOp => "app_pending_op"
  | .wiringReconfirm => "wiring_reconfirm"
  | .publishUnknown => "publish_unknown"
  | .appProposal => "app_proposal"
  | .proposalLoopAlert => "proposal_loop_alert"

def canReadVectors : List String :=
  let all : List CallerKind := [.trustedUi, .desktopQuit, .sandboxApp, .workbenchPage, .remoteTunnel]
  all.map fun c =>
    vec "canRead" (callerName c)
      [("caller", strJson (callerName c))]
      (boolJson (canRead c))

def dedupVectors : List String :=
  let cases : List (String × ItemSourceKind × Bool) :=
    [ ("session-question", .sessionQuestion, false),
      ("session-approval", .sessionApproval, false),
      ("diff-card", .resourceWriteDiff, false),
      ("expired-session", .sessionExpired, false),
      ("board-anomaly-standalone", .boardAnomaly, false),
      ("board-anomaly-dup-session", .boardAnomaly, true),
      ("board-review-collapsed", .boardReviewGroup, false),
      ("board-overdue-ask", .boardOverdueAsk, false),
      ("app-pending", .appPendingOp, false),
      ("wiring-reconfirm", .wiringReconfirm, false),
      ("publish-unknown", .publishUnknown, false),
      ("app-proposal", .appProposal, false),
      ("proposal-loop-alert", .proposalLoopAlert, false) ]
  cases.map fun (n, k, hm) =>
    let item : RawItem := ⟨1, k, some 10, hm, none, 100, false, false⟩
    vec "includeRawItem" n
      [("kind", strJson (kindName k)), ("hasMatchingSessionWait", boolJson hm)]
      (boolJson (includeRawItem item))

def rankVectors : List String :=
  let expEarly : RawItem := ⟨1, .sessionApproval, some 1, false, some 200, 50, false, false⟩
  let expLate  : RawItem := ⟨2, .sessionQuestion, some 2, false, some 500, 10, false, false⟩
  let normalOld : RawItem := ⟨3, .resourceWriteDiff, some 3, false, none, 20, false, false⟩
  let normalNew : RawItem := ⟨4, .wiringReconfirm, none, false, none, 80, false, false⟩
  let askItem   : RawItem := ⟨5, .boardOverdueAsk, none, false, none, 5, true, false⟩
  let askWithExp : RawItem := ⟨6, .boardOverdueAsk, none, false, some 100, 5, true, false⟩
  let pairs : List (String × RawItem × RawItem) :=
    [ ("exp-before-normal", expEarly, normalOld),
      ("normal-after-exp", normalOld, expEarly),
      ("exp-earlier-first", expEarly, expLate),
      ("exp-later-second", expLate, expEarly),
      ("normal-older-first", normalOld, normalNew),
      ("normal-before-unanswered-ask", normalNew, askItem),
      ("exp-before-unanswered-ask", expLate, askWithExp),
      ("unanswered-ask-after-normal", askItem, normalOld) ]
  pairs.map fun (n, a, b) =>
    vec "rankBefore" n
      [("aId", natJson a.id), ("aExpiresAt", optJson natJson a.expiresAt),
       ("aWaitingSince", natJson a.waitingSince), ("aUnansweredAsk", boolJson a.isUnansweredAsk),
       ("bId", natJson b.id), ("bExpiresAt", optJson natJson b.expiresAt),
       ("bWaitingSince", natJson b.waitingSince), ("bUnansweredAsk", boolJson b.isUnansweredAsk)]
      (boolJson (rankBefore a b))

def reviewSummaryVectors : List String :=
  [0, 1, 5, 30].map fun n =>
    vec "reviewSummaryCount" s!"review-{n}"
      [("count", natJson n)]
      (optJson natJson (reviewSummaryCount n))

def vectorFile : VectorFile :=
  { fileName := "waiting-inbox-vectors.json"
    vectors := canReadVectors ++ dedupVectors ++ rankVectors ++ reviewSummaryVectors }

end Formal.WaitingInbox
