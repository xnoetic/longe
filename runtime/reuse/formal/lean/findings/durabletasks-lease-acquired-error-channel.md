# durable-tasks 调度器把「取到主控租约」发在错误通道上

日期：2026-11-28。状态：**已修**（生产改走领域事件 + xUnit 回归 + 模型）。

## 现象与根因（读源码）

`extensions/longe-plugin-durable-tasks/DurableTaskScheduler.cs` 的 `TryAcquireLease` 在
`OwnerOnlyPath.OpenExclusiveLease` 成功之后调用 `EmitDiagnostic("durable-tasks/lease-acquired", null)`。
`EmitDiagnostic` 的实现是 `_events.EmitContained("internal/error", failure ?? new InvalidOperationException(label), label)`：
空失败被换成一个以标签为消息的异常，发在 Cordis 的错误通道（`LifecycleEvents.Error`）上。

取到租约是调度器的正常生命周期转换：只有一个宿主、第一轮就取到租约的最健康启动，也会在错误通道上
留下一条通知，被宿主日志与健康观察者当成一次内部错误。

`src/Longe.Expedition.Sensors/ExpeditionSensorsPlugin.cs` 的 `Apply` 依赖这条通知在成为主控后重新对账
哨兵的定时任务，所以不能简单删掉；它已经同时监听领域事件 `durable-tasks/lease-acquired` 与错误通道上
同名标签的通知。

## 修复

- `TryAcquireLease` 改为 `EmitEvent("durable-tasks/lease-acquired")`（`_events.EmitContained(eventName)`，
  不带载荷的领域事件）；
- `EmitDiagnostic(string, Exception)` 不再接受空失败，错误通道上只剩真实失败与被动上报；
- 哨兵插件两条监听都保留：宿主搭配旧版 durable-tasks 包（`plugin-package-v1` 交付，版本可以错位）
  时照样对账。

## 回归

- xUnit：
  - `tests/Longe.PluginExtensions.Tests/DurableTasksTests.cs`
    `Acquiring_scheduler_lease_emits_domain_event_without_internal_error`（取到租约后收到领域事件、
    `IsPrimary` 为真、错误通道上没有任何通知）；
  - `tests/Longe.Expedition.Sensors.Tests/SensorSchedulingAndPresetsTests.cs`
    `Plugin_ReconcilesOnLeaseAcquiredDomainEvent_WhenInitiallyPassive`（起初被动，领域事件到达后完成对账）；
    原有的错误通道用例保留，覆盖版本错位。
- 模型（`formal/lean/LongeFormal/DurableTasks/LeaseSignal.lean`）：
  - 反例（旧规则 `emitLegacy`）：`legacy_reports_a_successful_acquisition_as_an_error`（`decide`：
    一轮取到租约，错误条数为 1）；`legacy_adds_one_error_per_acquisition`（任意一串轮次，错误条数 =
    被动上报数 + 取到租约的次数）；
  - 新性质：`acquisition_raises_no_error`、`healthy_single_owner_start_is_error_free`、
    `errors_count_only_passive_reports`（错误通道上只剩被动上报）、
    `contention_reporting_is_unchanged`（没取到租约的轮次行为不变）、
    `every_acquisition_triggers_exactly_one_reconcile`（每取到一次恰好对账一次）、
    `reconcile_count_is_the_same_under_both_rules`（搭配旧版包时对账次数相同）。
  - 锚点：`anchors/DurableTasks/LeaseSignal.yaml`（`TryAcquireLease`、`ReportPassive`、`EmitEvent`、
    `EmitDiagnostic`、`ExpeditionSensorsPlugin.Apply`，均 `mapped`）。

## 建模假设与边界

一轮取租约抽象成「取到 / 被别人持有（是否轮到上报）」；路径不可信时抛出、fail closed，不在模型里。
错误通道的观察者按条数计，不建模具体哪个观察者据此告警。被动上报（`durable-tasks/passive`）仍发在
错误通道上，本次没有改它。
