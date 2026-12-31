/-
Host R-99 · D-122 · #380.
宿主任务看板「催一次、问一次」与全局系统通知预算模型：
- 四种期限写法（仅日期 / 带钟点 / 剩余不足两天 / 建卡已过期）确定性计算催点与问点
- 每个期限至多催一次、问一次；改期才重算；时钟回拨绝不重复催问
- 建卡时已过期：不催、直接进清单、不弹通知
- 过期从不触发模型请求，也不自动开工、自动改期或自动作废
- 「待验收」卡过期不另发单独处置问询，合并进待验收汇总项
- 系统通知每日上限 3 次，同刻合并，催和问优先于呈报，夜间 22:00–09:00 暂存；
  用户自己点发送的审批通知随时弹（10 分钟去重、不占 3 次预算）

实现到模型的映射表

| 实现（`host/Longe.Core/ReminderEngine.cs` & `NotificationCenter.cs`） | 模型 |
| --- | --- |
| `ReminderPolicyDecisions.ScheduleTimes` | `scheduleTimes` |
| `ReminderPolicyDecisions.StepReminder` | `stepReminder` |
| `NotificationPolicyDecisions.Evaluate` | `evalNotification` |
-/
namespace Formal.ReminderPolicy

inductive DeadlineKind where
  | dateOnly
  | dateTime
  | shortWindow
  | alreadyExpired
  deriving DecidableEq, Repr

inductive CardColumnLite where
  | todo | doing | review | done | voided
  deriving DecidableEq, Repr

structure ReminderState where
  column : CardColumnLite
  deadlineKey : Nat
  remindAt : Option Nat
  askAt : Nat
  remindedKey : Option Nat
  askedKey : Option Nat
  dailyAsk : Bool
  lastDailyAskDay : Option Nat
  deriving DecidableEq, Repr

structure ReminderStepOut where
  state : ReminderState
  emittedRemind : Bool
  emittedAsk : Bool
  suppressNotification : Bool
  callsModel : Bool
  autoDispatches : Bool
  autoVoids : Bool
  deriving DecidableEq, Repr

/-- R-99. 四种期限的催点与问点计算（时间单位：分钟戳，9:00 与 24h=1440m）。 -/
def scheduleTimes (kind : DeadlineKind) (createdAt dueAt dayBefore9am dayAfter9am : Nat) : Option Nat × Nat :=
  match kind with
  | .alreadyExpired => (none, createdAt)
  | .dateOnly => (some dayBefore9am, dayAfter9am)
  | .dateTime =>
      let remind := if dueAt > 1440 then dueAt - 1440 else createdAt
      (some remind, dueAt)
  | .shortWindow =>
      let span := if dueAt > createdAt then dueAt - createdAt else 0
      (some (createdAt + span / 2), dueAt)

/-- R-99. 推进一次期限检查（纯规则，零模型调用，绝不自动派发或作废）。 -/
def stepReminder (s : ReminderState) (now : Nat) (todayDay : Nat) (createdAlreadyExpired : Bool) : ReminderStepOut :=
  match s.column with
  | .done | .voided | .review =>
      ⟨s, false, false, false, false, false, false⟩
  | .todo | .doing =>
      let alreadyAsked := s.askedKey == some s.deadlineKey
      let alreadyReminded := s.remindedKey == some s.deadlineKey
      if now >= s.askAt then
        if !alreadyAsked then
          ⟨{ s with askedKey := some s.deadlineKey, lastDailyAskDay := if s.dailyAsk then some todayDay else s.lastDailyAskDay },
           false, true, createdAlreadyExpired, false, false, false⟩
        else if s.dailyAsk && s.lastDailyAskDay != some todayDay then
          ⟨{ s with lastDailyAskDay := some todayDay },
           false, true, false, false, false, false⟩
        else
          ⟨s, false, false, false, false, false, false⟩
      else
        match s.remindAt with
        | some rAt =>
            if now >= rAt && !alreadyReminded && !alreadyAsked then
              ⟨{ s with remindedKey := some s.deadlineKey },
               true, false, false, false, false, false⟩
            else
              ⟨s, false, false, false, false, false, false⟩
        | none =>
            ⟨s, false, false, false, false, false, false⟩

/-- 改期：更新期限键与催问时刻，重新开始计数。 -/
def reschedule (s : ReminderState) (newKey : Nat) (newRemind : Option Nat) (newAsk : Nat) : ReminderState :=
  { s with deadlineKey := newKey, remindAt := newRemind, askAt := newAsk }

-- ===== 系统通知预算模型 =====

inductive NotificationKind where
  | userSendApproval
  | autoDispatchApproval
  | remind
  | ask
  | proposal
  deriving DecidableEq, Repr

structure NotificationEnv where
  enabled : Bool
  showTitles : Bool
  quietHours : Bool           -- 22:00 - 09:00
  dailyBudgetUsed : Nat       -- 已用次数（上限 3）
  sinceLastUserSendMin : Nat  -- 距离上次用户主动发送审批弹出的分钟数
  hasHigherPriorityQueued : Bool
  deriving DecidableEq, Repr

inductive NotificationDecision where
  | emitImmediate (consumesBudget : Bool) (includeTitle : Bool)
  | deferToMorning
  | inboxOnly
  deriving DecidableEq, Repr

def dailyNotificationCap : Nat := 3

/-- R-99. 系统通知决策。 -/
def evalNotification (kind : NotificationKind) (env : NotificationEnv) : NotificationDecision :=
  if !env.enabled then .inboxOnly
  else match kind with
  | .userSendApproval =>
      if env.sinceLastUserSendMin < 10 then .inboxOnly
      else .emitImmediate false env.showTitles
  | .remind | .ask | .autoDispatchApproval =>
      if env.quietHours then .deferToMorning
      else if env.dailyBudgetUsed < dailyNotificationCap then .emitImmediate true env.showTitles
      else .inboxOnly
  | .proposal =>
      if env.quietHours then .deferToMorning
      else if env.hasHigherPriorityQueued && env.dailyBudgetUsed + 1 >= dailyNotificationCap then .inboxOnly
      else if env.dailyBudgetUsed < dailyNotificationCap then .emitImmediate true env.showTitles
      else .inboxOnly

-- ===== Proofs =====

theorem expired_at_create_has_no_remind (createdAt dueAt b9 a9 : Nat) :
    (scheduleTimes .alreadyExpired createdAt dueAt b9 a9).1 = none := rfl

theorem step_reminder_never_calls_model_or_autodispatches (s : ReminderState) (now day : Nat) (ce : Bool) :
    let r := stepReminder s now day ce
    r.callsModel = false ∧ r.autoDispatches = false ∧ r.autoVoids = false := by
  cases hc : s.column <;> simp [stepReminder, hc]
  all_goals
    by_cases h1 : s.askAt ≤ now
    · simp only [h1, ↓reduceIte]
      by_cases ha : s.askedKey = some s.deadlineKey
      · simp only [ha, ↓reduceIte]
        by_cases hd : s.dailyAsk = true ∧ ¬s.lastDailyAskDay = some day <;> simp [hd]
      · simp [ha]
    · simp only [h1, ↓reduceIte]
      cases hr : s.remindAt with
      | none => simp
      | some rAt =>
          simp only
          by_cases h2 : (rAt ≤ now ∧ ¬s.remindedKey = some s.deadlineKey) ∧ ¬s.askedKey = some s.deadlineKey <;> simp [h2]

theorem review_done_voided_never_emit (s : ReminderState) (now day : Nat) (ce : Bool)
    (hcol : s.column = .review ∨ s.column = .done ∨ s.column = .voided) :
    let r := stepReminder s now day ce
    r.emittedRemind = false ∧ r.emittedAsk = false := by
  rcases hcol with h | h | h <;> simp [stepReminder, h]

theorem reminded_once_never_reminds_again_same_deadline
    (s : ReminderState) (now1 now2 day1 day2 : Nat) (ce1 ce2 : Bool)
    (hrem : (stepReminder s now1 day1 ce1).emittedRemind = true) :
    (stepReminder (stepReminder s now1 day1 ce1).state now2 day2 ce2).emittedRemind = false := by
  have hst : (stepReminder s now1 day1 ce1).state.remindedKey = some (stepReminder s now1 day1 ce1).state.deadlineKey := by
    cases hc : s.column <;> simp [stepReminder, hc] at hrem ⊢
    all_goals
      by_cases h1 : s.askAt ≤ now1
      · simp only [h1, ↓reduceIte] at hrem
        by_cases ha : s.askedKey = some s.deadlineKey
        · simp only [ha, ↓reduceIte] at hrem
          by_cases hd : s.dailyAsk = true ∧ ¬s.lastDailyAskDay = some day1 <;> simp [hd] at hrem
        · simp [ha] at hrem
      · simp only [h1, ↓reduceIte] at hrem ⊢
        cases hr : s.remindAt with
        | none => simp [hr] at hrem
        | some rAt =>
            simp only [hr] at hrem ⊢
            by_cases h2 : (rAt ≤ now1 ∧ ¬s.remindedKey = some s.deadlineKey) ∧ ¬s.askedKey = some s.deadlineKey
            · simp [h2]
            · simp [h2] at hrem
  generalize hs' : (stepReminder s now1 day1 ce1).state = s' at hst ⊢
  cases hc' : s'.column <;> simp [stepReminder, hc', hst]
  all_goals
    by_cases h2 : s'.askAt ≤ now2
    · simp only [h2, ↓reduceIte]
      by_cases ha : s'.askedKey = some s'.deadlineKey
      · simp only [ha, ↓reduceIte]
        by_cases hd : s'.dailyAsk = true ∧ ¬s'.lastDailyAskDay = some day2 <;> simp [hd]
      · simp [ha]
    · simp only [h2, ↓reduceIte]
      cases hr' : s'.remindAt <;> simp

theorem asked_once_without_daily_never_asks_again_same_deadline
    (s : ReminderState) (now1 now2 day1 day2 : Nat) (ce1 ce2 : Bool)
    (hnodaily : s.dailyAsk = false)
    (hask : (stepReminder s now1 day1 ce1).emittedAsk = true) :
    (stepReminder (stepReminder s now1 day1 ce1).state now2 day2 ce2).emittedAsk = false := by
  cases hc : s.column <;> simp [stepReminder, hc, hnodaily] at hask ⊢
  all_goals
    by_cases h1 : now1 ≥ s.askAt
    · simp only [h1, ↓reduceIte] at hask ⊢
      by_cases ha : s.askedKey = some s.deadlineKey
      · simp [ha] at hask
      · simp only [ha, ↓reduceIte]
        by_cases h2 : now2 ≥ s.askAt
        · simp [h2]
        · simp only [h2, ↓reduceIte]
          cases hr : s.remindAt
          · rfl
          · simp
    · simp only [h1, ↓reduceIte] at hask
      cases hr : s.remindAt
      · simp [hr] at hask
      · simp only [hr] at hask
        split at hask <;> simp at hask

theorem disabled_notifications_always_inbox_only (k : NotificationKind) (env : NotificationEnv)
    (hdis : env.enabled = false) :
    evalNotification k env = .inboxOnly := by
  simp [evalNotification, hdis]

theorem budget_exhausted_blocks_budgeted_notifications (k : NotificationKind) (env : NotificationEnv)
    (hnon : k ≠ .userSendApproval) (hcap : env.dailyBudgetUsed ≥ dailyNotificationCap) :
    ∀ inc, evalNotification k env ≠ .emitImmediate true inc := by
  intro inc
  unfold dailyNotificationCap at hcap
  have hnotlt : ¬ (env.dailyBudgetUsed < 3) := by omega
  cases k <;> simp [evalNotification, dailyNotificationCap] at hnon ⊢
  all_goals
    cases he : env.enabled
    · simp
    · cases hq : env.quietHours
      · simp [hnotlt]
        try (split <;> simp [hnotlt])
      · simp

theorem quiet_hours_defers_budgeted_notifications (k : NotificationKind) (env : NotificationEnv)
    (hen : env.enabled = true) (hq : env.quietHours = true) (hnon : k ≠ .userSendApproval) :
    evalNotification k env = .deferToMorning := by
  cases k <;> simp [evalNotification, hen, hq] at hnon ⊢

theorem user_send_bypasses_quiet_hours_and_budget (env : NotificationEnv)
    (hen : env.enabled = true) (hcool : env.sinceLastUserSendMin ≥ 10) :
    evalNotification .userSendApproval env = .emitImmediate false env.showTitles := by
  have hnotlt : ¬ (env.sinceLastUserSendMin < 10) := by omega
  simp [evalNotification, hen, hnotlt]

theorem default_hides_titles (k : NotificationKind) (env : NotificationEnv)
    (hno : env.showTitles = false) (cb : Bool) :
    evalNotification k env ≠ .emitImmediate cb true := by
  cases k <;> cases he : env.enabled <;> simp [evalNotification, he, hno]
  · split <;> simp
  · cases hq : env.quietHours <;> simp
    split <;> simp
  · cases hq : env.quietHours <;> simp
    split <;> simp
  · cases hq : env.quietHours <;> simp
    split <;> simp
  · cases hq : env.quietHours <;> simp
    split
    · simp
    · split <;> simp

theorem urgent_beats_proposal_on_last_slot (env : NotificationEnv)
    (hen : env.enabled = true) (hq : env.quietHours = false)
    (hlast : env.dailyBudgetUsed = 2) (hurg : env.hasHigherPriorityQueued = true) :
    evalNotification .proposal env = .inboxOnly ∧
    evalNotification .remind env = .emitImmediate true env.showTitles := by
  simp [evalNotification, dailyNotificationCap, hen, hq, hlast, hurg]

end Formal.ReminderPolicy
