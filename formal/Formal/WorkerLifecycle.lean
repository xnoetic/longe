/-
Worker R-9 · R-11 · D-88 · D-90 (Q1). Account lifecycle state machine separating reversible
suspension (`suspended`) from irreversible offboarding (`offboarded`), monotonic auth-generation
bumping on restore so pre-suspend tokens/cards/callbacks stay rejected, audit-only settlement of
late write callbacks (`Decisions.Step` `Unknown`), and R-11 three-state fail-closed routine check.

实现到模型的映射表

| 实现（规划中 `Longe.Worker` 账号生命周期与例行核验模块，依据 `semantics/worker/03-rules.md`） | 模型 |
| --- | --- |
| R-9 / D-90 Q1 停用、恢复与离职状态转移（`WorkerLifecycleDecisions.StepAccount`） | `stepAccount` |
| R-9 全量运行时操作派发门禁（`WorkerLifecycleDecisions.CanDispatch`） | `canDispatch` |
| R-9 §3 已发出写入迟到回调裁决（`WorkerLifecycleDecisions.HandleLateWriteCallback`） | `handleLateWriteCallback` |
| R-11 例行三态在职复核裁决（`WorkerLifecycleDecisions.EvaluateRoutineCheck`） | `evaluateRoutineCheck` |

方向前提

* 模型假定账号状态更新与主体代次检查在持久化层串行提交，且并发读/写/确认卡/例行派发前均读取最新 `AccountRecord`。
* 永久离职触发的个人 BYOK 密钥、个人 MCP 凭据与运行缓存物理销毁，以及清理回执单列所有 `Issuing` / `Unknown` 写操作（工具名、对象引用、幂等键）由集成测试（A-13a、A-13b）覆盖。
* 例行核验返回 `unreachableOrError` 时的窗口内重试、过窗提示员工与管理员告警（且不计入连续失败自动暂停），由例行调度器集成测试（A-16）覆盖。
-/
namespace Formal.WorkerLifecycle

/-- Worker R-9, D-90 Q1. Account operational status. -/
inductive AccountStatus where
  | active
  | suspended
  | offboarded
  deriving DecidableEq

/-- Worker R-9. Persistent account record tracking status, monotonic auth generation,
and whether user sessions/memory/config are retained. -/
structure AccountRecord where
  status : AccountStatus
  authGen : Nat
  dataRetained : Bool
  deriving DecidableEq

/-- Worker R-9, D-90 Q1. Administrative lifecycle actions on an account. -/
inductive LifecycleAction where
  | suspend
  | restore
  | offboard
  deriving DecidableEq

/-- Worker R-9, D-90 Q1. Account lifecycle transition function:
- `suspend`: active -> suspended, preserving `dataRetained` and `authGen` (no-op if already suspended or offboarded);
- `restore`: suspended -> active with `authGen + 1`, preserving `dataRetained` (no-op if active or offboarded);
- `offboard`: irreversible transition to `offboarded` with `authGen + 1` and `dataRetained = false`. -/
def stepAccount (r : AccountRecord) : LifecycleAction → AccountRecord
  | .suspend =>
    if r.status = .active then { r with status := .suspended } else r
  | .restore =>
    if r.status = .suspended then { r with status := .active, authGen := r.authGen + 1 } else r
  | .offboard =>
    { status := .offboarded, authGen := r.authGen + 1, dataRetained := false }

/-- Apply an arbitrary sequence of administrative lifecycle actions. -/
def runLifecycle (r : AccountRecord) (actions : List LifecycleAction) : AccountRecord :=
  actions.foldl stepAccount r

/-- Worker R-9. Closed set of runtime operations gated by account status and auth generation. -/
inductive RuntimeOp where
  | newTurn
  | toolRead
  | toolWrite
  | modelCall
  | approveCard
  | routineDispatch
  deriving DecidableEq

/-- Worker R-9. Every runtime dispatch requires an active account AND exact current auth generation. -/
def canDispatch (r : AccountRecord) (tokenGen : Nat) (_op : RuntimeOp) : Bool :=
  decide (r.status = .active ∧ tokenGen = r.authGen)

/-- Worker R-9 §3. Disposition of a late callback from an already-issued write operation. -/
inductive LateCallbackOutcome where
  | continueTurn
  | auditOnly
  deriving DecidableEq

/-- Worker R-9 §3. Late write callbacks continue the turn iff the account is active and
the callback's auth generation matches the current generation; otherwise record final audit only. -/
def handleLateWriteCallback (r : AccountRecord) (callbackGen : Nat) : LateCallbackOutcome :=
  if r.status = .active ∧ callbackGen = r.authGen then .continueTurn else .auditOnly

/-- Worker R-11. Three-state result of real-time employment/account verification before a routine run. -/
inductive RoutineCheckStatus where
  | confirmedActive
  | confirmedInactive
  | unreachableOrError
  deriving DecidableEq

/-- Worker R-11. Routine scheduler action for each verification outcome. -/
inductive RoutineDecision where
  | run
  | disableAndStop
  | skipFailClosedPreserveData
  deriving DecidableEq

/-- Worker R-11. Fail-closed three-state routine check decision:
- `confirmedActive`: proceed with single-use routine credential exchange;
- `confirmedInactive`: disable routine and apply R-9 suspend/offboard stop;
- `unreachableOrError`: skip this run with zero reads/model calls while preserving all user data. -/
def evaluateRoutineCheck : RoutineCheckStatus → RoutineDecision
  | .confirmedActive => .run
  | .confirmedInactive => .disableAndStop
  | .unreachableOrError => .skipFailClosedPreserveData

/-- Worker R-9 §1. Suspended accounts block every runtime dispatch regardless of token generation. -/
theorem suspended_blocks_all_dispatch
    (r : AccountRecord) (tokenGen : Nat) (op : RuntimeOp)
    (h : r.status = .suspended) :
    canDispatch r tokenGen op = false := by
  simp [canDispatch, h]

/-- Worker R-9 §2. Offboarded accounts block every runtime dispatch regardless of token generation. -/
theorem offboarded_blocks_all_dispatch
    (r : AccountRecord) (tokenGen : Nat) (op : RuntimeOp)
    (h : r.status = .offboarded) :
    canDispatch r tokenGen op = false := by
  simp [canDispatch, h]

/-- Worker R-9 §2, D-90 Q1. Offboarded state with data cleared is strictly irreversible
under any sequence of lifecycle actions (including `restore` and `suspend`). -/
theorem offboarded_is_irreversible
    (r : AccountRecord) (actions : List LifecycleAction)
    (hStat : r.status = .offboarded)
    (hData : r.dataRetained = false) :
    (runLifecycle r actions).status = .offboarded ∧
    (runLifecycle r actions).dataRetained = false := by
  induction actions generalizing r with
  | nil =>
    exact ⟨hStat, hData⟩
  | cons a rest ih =>
    simp only [runLifecycle, List.foldl_cons]
    apply ih
    · cases a <;> simp [stepAccount, hStat]
    · cases a <;> simp [stepAccount, hStat, hData]

/-- Worker R-9 §2, D-90 Q1. Once `.offboard` executes from any state, the account stays
offboarded with `dataRetained = false` after any subsequent lifecycle sequence. -/
theorem after_offboard_stays_offboarded
    (r : AccountRecord) (actions : List LifecycleAction) :
    (runLifecycle (stepAccount r .offboard) actions).status = .offboarded ∧
    (runLifecycle (stepAccount r .offboard) actions).dataRetained = false := by
  exact offboarded_is_irreversible (stepAccount r .offboard) actions rfl rfl

/-- Worker R-9. Auth generation never decreases across any single lifecycle action. -/
theorem auth_gen_step_monotone (r : AccountRecord) (action : LifecycleAction) :
    r.authGen ≤ (stepAccount r action).authGen := by
  cases action with
  | suspend =>
    by_cases h : r.status = .active <;> simp [stepAccount, h]
  | restore =>
    by_cases h : r.status = .suspended <;> simp [stepAccount, h]
  | offboard =>
    simp [stepAccount]

/-- Worker R-9. Auth generation never decreases across any sequence of lifecycle actions. -/
theorem auth_gen_run_monotone (r : AccountRecord) (actions : List LifecycleAction) :
    r.authGen ≤ (runLifecycle r actions).authGen := by
  induction actions generalizing r with
  | nil => exact Nat.le_refl _
  | cons a rest ih =>
    simp only [runLifecycle, List.foldl_cons]
    exact Nat.le_trans (auth_gen_step_monotone r a) (ih (stepAccount r a))

/-- Worker R-9 §1, D-90 Q1. Suspending an active account enters `.suspended` and preserves `dataRetained`. -/
theorem suspend_preserves_data (r : AccountRecord) (hActive : r.status = .active) :
    (stepAccount r .suspend).status = .suspended ∧
    (stepAccount r .suspend).dataRetained = r.dataRetained := by
  simp [stepAccount, hActive]

/-- Worker R-9 §1, D-90 Q1. Restoring a suspended account returns to `.active`, preserves
`dataRetained`, and strictly increments `authGen` by 1. -/
theorem restore_strictly_increments_gen (r : AccountRecord) (hSusp : r.status = .suspended) :
    (stepAccount r .restore).status = .active ∧
    (stepAccount r .restore).authGen = r.authGen + 1 ∧
    (stepAccount r .restore).dataRetained = r.dataRetained := by
  simp [stepAccount, hSusp]

/-- Worker R-9 §1, D-90 Q1. Any token or confirmation card from before (or at) suspension
(`tokenGen ≤ r.authGen`) remains rejected after `suspend` then `restore` — and across any
further lifecycle actions thereafter. -/
theorem pre_suspend_tokens_remain_rejected_after_restore
    (r : AccountRecord) (moreActions : List LifecycleAction)
    (tokenGen : Nat) (op : RuntimeOp)
    (hActive : r.status = .active)
    (hOld : tokenGen ≤ r.authGen) :
    canDispatch (runLifecycle (stepAccount (stepAccount r .suspend) .restore) moreActions) tokenGen op = false := by
  have hRestored : (stepAccount (stepAccount r .suspend) .restore).authGen = r.authGen + 1 := by
    simp [stepAccount, hActive]
  have hMono : r.authGen + 1 ≤ (runLifecycle (stepAccount (stepAccount r .suspend) .restore) moreActions).authGen := by
    rw [← hRestored]
    exact auth_gen_run_monotone _ moreActions
  simp only [canDispatch, decide_eq_false_iff_not]
  omega

/-- Worker R-9 §3. Any late write callback arriving while an account is suspended or offboarded
is strictly audit-only and never continues the turn. -/
theorem suspended_or_offboarded_late_callback_is_audit_only
    (r : AccountRecord) (callbackGen : Nat)
    (h : r.status = .suspended ∨ r.status = .offboarded) :
    handleLateWriteCallback r callbackGen = .auditOnly := by
  cases h with
  | inl hS => simp [handleLateWriteCallback, hS]
  | inr hO => simp [handleLateWriteCallback, hO]

/-- Worker R-9 §1 & §3. Even after an account is restored from suspension (and through any
subsequent lifecycle actions), any late write callback from pre-suspend generation remains audit-only. -/
theorem pre_suspend_late_callback_remains_audit_only_after_restore
    (r : AccountRecord) (moreActions : List LifecycleAction) (callbackGen : Nat)
    (hActive : r.status = .active)
    (hOld : callbackGen ≤ r.authGen) :
    handleLateWriteCallback (runLifecycle (stepAccount (stepAccount r .suspend) .restore) moreActions) callbackGen =
      .auditOnly := by
  have hRestored : (stepAccount (stepAccount r .suspend) .restore).authGen = r.authGen + 1 := by
    simp [stepAccount, hActive]
  have hMono : r.authGen + 1 ≤ (runLifecycle (stepAccount (stepAccount r .suspend) .restore) moreActions).authGen := by
    rw [← hRestored]
    exact auth_gen_run_monotone _ moreActions
  have hNe : callbackGen ≠ (runLifecycle (stepAccount (stepAccount r .suspend) .restore) moreActions).authGen := by
    omega
  simp [handleLateWriteCallback, hNe]

/-- Worker R-11. Unreachable/error status checks never run the routine and never trigger
account disable/offboard data destruction; they fail closed while preserving data. -/
theorem routine_unreachable_never_runs_and_preserves_data :
    evaluateRoutineCheck .unreachableOrError = .skipFailClosedPreserveData ∧
    evaluateRoutineCheck .unreachableOrError ≠ .run ∧
    evaluateRoutineCheck .unreachableOrError ≠ .disableAndStop := by
  simp [evaluateRoutineCheck]

/-- Worker R-11. Routine execution is permitted iff the real-time check confirmed `.confirmedActive`. -/
theorem routine_only_runs_when_confirmed_active (status : RoutineCheckStatus) :
    evaluateRoutineCheck status = .run ↔ status = .confirmedActive := by
  cases status <;> simp [evaluateRoutineCheck]

end Formal.WorkerLifecycle
