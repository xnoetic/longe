import Formal.ReminderPolicy
import Formal.VectorKit

namespace Formal.ReminderPolicy

def deadlineKindName : DeadlineKind → String
  | .dateOnly => "date_only"
  | .dateTime => "date_time"
  | .shortWindow => "short_window"
  | .alreadyExpired => "already_expired"

def colLiteName : CardColumnLite → String
  | .todo => "todo" | .doing => "doing" | .review => "review" | .done => "done" | .voided => "voided"

def notifKindName : NotificationKind → String
  | .userSendApproval => "user_send_approval"
  | .autoDispatchApproval => "auto_dispatch_approval"
  | .remind => "remind"
  | .ask => "ask"
  | .proposal => "proposal"

def notifDecisionStr : NotificationDecision → String
  | .emitImmediate c t => s!"emit:{boolJson c}:{boolJson t}"
  | .deferToMorning => "defer_to_morning"
  | .inboxOnly => "inbox_only"

def scheduleVectors : List String :=
  let cases : List (String × DeadlineKind × Nat × Nat × Nat × Nat) :=
    [ ("date-only", .dateOnly, 1000, 5000, 3540, 6420),
      ("date-time-normal", .dateTime, 1000, 5000, 0, 0),
      ("date-time-small", .dateTime, 100, 500, 0, 0),
      ("short-window-36h", .shortWindow, 1000, 3160, 0, 0),
      ("already-expired", .alreadyExpired, 5000, 4000, 0, 0) ]
  cases.map fun (n, k, c, d, b9, a9) =>
    let (r, a) := scheduleTimes k c d b9 a9
    vec "scheduleTimes" n
      [("kind", strJson (deadlineKindName k)), ("createdAt", natJson c), ("dueAt", natJson d),
       ("dayBefore9am", natJson b9), ("dayAfter9am", natJson a9)]
      (strJson s!"{optJson natJson r}/{a}")

def stepVectors : List String :=
  let sBase : ReminderState := ⟨.todo, 1, some 2000, 3000, none, none, false, none⟩
  let sReminded : ReminderState := { sBase with remindedKey := some 1 }
  let sAsked : ReminderState := { sBase with askedKey := some 1 }
  let sDaily : ReminderState := { sBase with askedKey := some 1, dailyAsk := true, lastDailyAskDay := some 10 }
  let sRescheduled : ReminderState := { sAsked with deadlineKey := 2, remindAt := some 4000, askAt := 5000 }
  let cases : List (String × ReminderState × Nat × Nat × Bool) :=
    [ ("before-remind", sBase, 1500, 10, false),
      ("at-remind", sBase, 2000, 10, false),
      ("after-remind-no-dup", sReminded, 2500, 10, false),
      ("clock-rollback-after-remind", sReminded, 2000, 10, false),
      ("at-ask", sReminded, 3000, 11, false),
      ("sleep-past-remind-direct-ask", sBase, 3500, 11, false),
      ("after-ask-no-dup", sAsked, 4000, 12, false),
      ("created-already-expired-silent", { sBase with remindAt := none, askAt := 1000 }, 1000, 10, true),
      ("daily-ask-same-day-noop", sDaily, 3500, 10, false),
      ("daily-ask-next-day-emits", sDaily, 4500, 11, false),
      ("daily-ask-turned-off-stops", { sDaily with dailyAsk := false }, 4500, 11, false),
      ("rescheduled-reminds-again", sRescheduled, 4000, 13, false),
      ("review-overdue-no-ask", { sBase with column := .review }, 4000, 12, false),
      ("done-overdue-no-ask", { sBase with column := .done }, 4000, 12, false),
      ("voided-overdue-no-ask", { sBase with column := .voided }, 4000, 12, false) ]
  cases.map fun (n, st, now, day, ce) =>
    let r := stepReminder st now day ce
    vec "stepReminder" n
      [("column", strJson (colLiteName st.column)), ("deadlineKey", natJson st.deadlineKey),
       ("remindAt", optJson natJson st.remindAt), ("askAt", natJson st.askAt),
       ("remindedKey", optJson natJson st.remindedKey), ("askedKey", optJson natJson st.askedKey),
       ("dailyAsk", boolJson st.dailyAsk), ("lastDailyAskDay", optJson natJson st.lastDailyAskDay),
       ("now", natJson now), ("todayDay", natJson day), ("createdAlreadyExpired", boolJson ce)]
      (strJson s!"{boolJson r.emittedRemind}/{boolJson r.emittedAsk}/{boolJson r.suppressNotification}/{boolJson r.callsModel}/{boolJson r.autoDispatches}/{boolJson r.autoVoids}")

def notifVectors : List String :=
  let cases : List (String × NotificationKind × NotificationEnv) :=
    [ ("disabled-remind", .remind, ⟨false, false, false, 0, 20, false⟩),
      ("remind-day-budget-ok", .remind, ⟨true, false, false, 0, 20, false⟩),
      ("remind-day-show-titles", .remind, ⟨true, true, false, 1, 20, false⟩),
      ("remind-budget-exhausted", .remind, ⟨true, false, false, 3, 20, false⟩),
      ("remind-quiet-hours", .remind, ⟨true, false, true, 0, 20, false⟩),
      ("auto-dispatch-quiet-hours", .autoDispatchApproval, ⟨true, false, true, 0, 20, false⟩),
      ("user-send-quiet-hours-immediate", .userSendApproval, ⟨true, false, true, 3, 15, false⟩),
      ("user-send-within-10m-dedup", .userSendApproval, ⟨true, false, false, 0, 5, false⟩),
      ("proposal-yields-to-urgent-last-slot", .proposal, ⟨true, false, false, 2, 20, true⟩),
      ("proposal-allowed-no-urgent", .proposal, ⟨true, false, false, 2, 20, false⟩),
      ("proposal-quiet-hours", .proposal, ⟨true, false, true, 0, 20, false⟩),
      ("ask-day-last-slot", .ask, ⟨true, false, false, 2, 20, true⟩) ]
  cases.map fun (n, k, env) =>
    vec "evalNotification" n
      [("kind", strJson (notifKindName k)), ("enabled", boolJson env.enabled),
       ("showTitles", boolJson env.showTitles), ("quietHours", boolJson env.quietHours),
       ("dailyBudgetUsed", natJson env.dailyBudgetUsed),
       ("sinceLastUserSendMin", natJson env.sinceLastUserSendMin),
       ("hasHigherPriorityQueued", boolJson env.hasHigherPriorityQueued)]
      (strJson (notifDecisionStr (evalNotification k env)))

def vectorFile : VectorFile :=
  { fileName := "reminder-policy-vectors.json"
    vectors := scheduleVectors ++ stepVectors ++ notifVectors }

end Formal.ReminderPolicy
