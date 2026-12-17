/-
# LongeFormal.DurableTasks.LeaseSignal —— 调度器取到主控租约时走领域事件、不走错误通道（2026-11-28）

## 对应 C# 源
- `extensions/longe-plugin-durable-tasks/DurableTaskScheduler.cs`
  - `TryAcquireLease`：`OwnerOnlyPath.OpenExclusiveLease` 成功后发
    `EmitEvent("durable-tasks/lease-acquired")`；另一 owner 持锁（`LocalPathLeaseException` /
    `IOException`）时走 `ReportPassive`。修复前这里是 `EmitDiagnostic("durable-tasks/lease-acquired", null)`。
  - `ReportPassive`：每 `PassiveReportEveryRounds` 轮经 `EmitDiagnostic("durable-tasks/passive", …)`
    在错误通道上报一次「租约被别人持有」。
  - `EmitEvent`：`_events.EmitContained(eventName)`，一条不带载荷的领域事件。
  - `EmitDiagnostic`：`_events.EmitContained("internal/error", failure, label)`，即 Cordis 的错误通道
    （`LifecycleEvents.Error`）。修复前它接受空的 `failure` 并拿 `InvalidOperationException(label)` 顶替。
- `src/Longe.Expedition.Sensors/ExpeditionSensorsPlugin.cs` `Apply`：注入 durable-tasks 后同时监听
  领域事件 `durable-tasks/lease-acquired` 与错误通道上标签为 `durable-tasks/lease-acquired` 的通知，
  任一到达就按主控身份重新对账哨兵的定时任务。

## 建模假设
- 调度器一轮取租约只有两种结果：取到（`acquired`），或被别人持有（`contended`，带一个布尔量表示
  这一轮是否轮到上报）。路径不可信（`LocalPathSecurityException`）直接抛出、fail closed，不在本模型里。
- 总线上的通知抽象成两种：领域事件「取到租约」，或错误通道上带标签的一条。错误通道的观察者
  （宿主日志、健康检查等）按条数计：只要有一条，这次运行就不是「无错误」。
- 哨兵插件对每条「取到租约」的通知（两种通道都认）触发一次对账。

## 抽象掉了什么
- `EmitContained` 的异常包容、监听器的异步执行与对账的内部门锁；
- 上报节奏的轮数计数（`_passiveRounds`）只保留「这一轮是否上报」；
- 租约的内核锁语义与释放（见 `LongeFormal.DurableTasks.UnloadOrder`）。
-/

namespace LongeFormal.DurableTasks.LeaseSignal

/-- 调度器一轮取租约的结果。 -/
inductive Attempt where
  /-- `OpenExclusiveLease` 成功，本进程成为主控。 -/
  | acquired
  /-- 另一 owner 持锁，保持被动；`reportDue` 表示这一轮轮到上报。 -/
  | contended (reportDue : Bool)
  deriving DecidableEq, Repr

/-- 错误通道通知的标签。 -/
inductive ErrorLabel where
  | leaseAcquired
  | passive
  deriving DecidableEq, Repr

/-- 总线上的一条通知。 -/
inductive Signal where
  /-- 领域事件 `durable-tasks/lease-acquired`。 -/
  | leaseAcquired
  /-- `internal/error`，带标签。 -/
  | error (label : ErrorLabel)
  deriving DecidableEq, Repr

/-- 修复前：取到租约也发在错误通道上（空失败被换成一个以标签为消息的异常）。 -/
def emitLegacy : Attempt → List Signal
  | .acquired => [.error .leaseAcquired]
  | .contended true => [.error .passive]
  | .contended false => []

/-- 修复后：取到租约发领域事件；被动上报不变。 -/
def emit : Attempt → List Signal
  | .acquired => [.leaseAcquired]
  | .contended true => [.error .passive]
  | .contended false => []

/-- 一串轮次按某条规则发出的全部通知。 -/
def emitAll (rule : Attempt → List Signal) : List Attempt → List Signal
  | [] => []
  | a :: rest => rule a ++ emitAll rule rest

/-- 是不是错误通道上的通知。 -/
def isError : Signal → Bool
  | .error _ => true
  | .leaseAcquired => false

/-- 错误通道观察者看到的条数。 -/
def errorCount : List Signal → Nat
  | [] => 0
  | s :: rest => (if isError s then 1 else 0) + errorCount rest

/-- 哨兵插件是否把这条通知当作「取到租约」（两种通道都认）。 -/
def triggersReconcile : Signal → Bool
  | .leaseAcquired => true
  | .error .leaseAcquired => true
  | .error .passive => false

/-- 哨兵插件触发对账的次数。 -/
def reconcileCount : List Signal → Nat
  | [] => 0
  | s :: rest => (if triggersReconcile s then 1 else 0) + reconcileCount rest

/-- 这一轮是不是取到了租约。 -/
def isAcquired : Attempt → Bool
  | .acquired => true
  | .contended _ => false

/-- 这一轮是不是一次被动上报。 -/
def isPassiveReport : Attempt → Bool
  | .contended true => true
  | _ => false

/-- 一串轮次里取到租约的次数。 -/
def acquisitions : List Attempt → Nat
  | [] => 0
  | a :: rest => (if isAcquired a then 1 else 0) + acquisitions rest

/-- 一串轮次里被动上报的次数。 -/
def passiveReports : List Attempt → Nat
  | [] => 0
  | a :: rest => (if isPassiveReport a then 1 else 0) + passiveReports rest

-- ============================================================
-- §1 修复前的反例
-- ============================================================

/-- 反例：最健康的启动（唯一的宿主、第一轮就取到租约）在错误通道上留下一条通知。 -/
theorem legacy_reports_a_successful_acquisition_as_an_error :
    errorCount (emitAll emitLegacy [.acquired]) = 1 := by
  decide

/-- 修复前每取到一次租约，错误通道上就多一条：错误条数 = 被动上报数 + 取到租约的次数。 -/
theorem legacy_adds_one_error_per_acquisition (trace : List Attempt) :
    errorCount (emitAll emitLegacy trace) = passiveReports trace + acquisitions trace := by
  induction trace with
  | nil => simp [emitAll, errorCount, passiveReports, acquisitions]
  | cons a rest ih =>
    cases a with
    | acquired =>
      simp [emitAll, emitLegacy, errorCount, isError, passiveReports, acquisitions,
        isPassiveReport, isAcquired, ih] <;> omega
    | contended reportDue =>
      cases reportDue <;>
        simp [emitAll, emitLegacy, errorCount, isError, passiveReports, acquisitions,
          isPassiveReport, isAcquired, ih] <;> omega

-- ============================================================
-- §2 修复后的性质
-- ============================================================

/-- 取到租约不在错误通道上留下任何通知。 -/
theorem acquisition_raises_no_error :
    errorCount (emit .acquired) = 0 := by
  decide

/-- 回归：同一个健康启动，修复后错误通道是空的。 -/
theorem healthy_single_owner_start_is_error_free :
    errorCount (emitAll emit [.acquired]) = 0 := by
  decide

/-- 任意一串轮次：错误通道上只剩被动上报，取到租约的轮次一条也不贡献。 -/
theorem errors_count_only_passive_reports (trace : List Attempt) :
    errorCount (emitAll emit trace) = passiveReports trace := by
  induction trace with
  | nil => simp [emitAll, errorCount, passiveReports]
  | cons a rest ih =>
    cases a with
    | acquired =>
      simp [emitAll, emit, errorCount, isError, passiveReports, isPassiveReport, ih]
    | contended reportDue =>
      cases reportDue <;>
        simp [emitAll, emit, errorCount, isError, passiveReports, isPassiveReport, ih]

/-- 被动上报的行为没有变：没取到租约的轮次，两条规则发出的通知逐条相同。 -/
theorem contention_reporting_is_unchanged (reportDue : Bool) :
    emit (.contended reportDue) = emitLegacy (.contended reportDue) := by
  cases reportDue <;> rfl

/-- 哨兵的对账没有丢：每取到一次租约恰好触发一次对账，被动轮次不触发。 -/
theorem every_acquisition_triggers_exactly_one_reconcile (trace : List Attempt) :
    reconcileCount (emitAll emit trace) = acquisitions trace := by
  induction trace with
  | nil => simp [emitAll, reconcileCount, acquisitions]
  | cons a rest ih =>
    cases a with
    | acquired =>
      simp [emitAll, emit, reconcileCount, triggersReconcile, acquisitions, isAcquired, ih]
    | contended reportDue =>
      cases reportDue <;>
        simp [emitAll, emit, reconcileCount, triggersReconcile, acquisitions, isAcquired, ih]

/-- 版本错位时也不丢：宿主的哨兵插件仍认旧通道，所以搭配旧版 durable-tasks 包时对账次数相同。 -/
theorem reconcile_count_is_the_same_under_both_rules (trace : List Attempt) :
    reconcileCount (emitAll emitLegacy trace) = reconcileCount (emitAll emit trace) := by
  induction trace with
  | nil => simp [emitAll]
  | cons a rest ih =>
    cases a with
    | acquired =>
      simp [emitAll, emit, emitLegacy, reconcileCount, triggersReconcile, ih]
    | contended reportDue =>
      cases reportDue <;>
        simp [emitAll, emit, emitLegacy, reconcileCount, triggersReconcile, ih]

end LongeFormal.DurableTasks.LeaseSignal
