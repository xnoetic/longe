状态：fixed（回归测试 `Longe.Novel.Production.Tests.NovelBatchTests.Batch_InitNoRemainingUnits_*`；`dotnet test tests/Longe.Novel.Production.Tests` 109/109 全绿）

# novel-batch-init-completion-fence —— Init「无剩余单元」收尾无守卫：覆盖暂停、取消时谎报完成

关联 issue：#1049

## Severity
Low（窗口很窄，需要“最后一章简报收尾时被暂停 → 作者 Resume → 新一代 Init 在回读 Running 与写 Completed 之间再被暂停/取消”；但违反既定收尾规则，并且会谎报任务结果）

## C# location
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - `RunInitAsync`「无剩余单元」分支（`FindNextUnit(...) is null`）：修复前无条件
    `SetStateAsync(Completed)`（不带 `expectedCurrent`），随后无条件 `Done(Completed)`。
  - 对照 `RunBriefStepAsync` 最后一章收尾：`SetStateAsync(Completed, expectedCurrent: Running)` →
    `LoadAsync` 回读 → 回读不是 Completed 就 `Incomplete($"batch not completed: …")`。
  - `SetStateAsync`：`expectedCurrent` 为空时只受 `BatchStateMachine.CanTransition` 约束；
    `CanTransition(Paused, Completed)` 为真，`CanTransition(Cancelled, Completed)` 为假（终态不可逆，静默返回）。

可达路径：最后一章简报收尾时被暂停 → 批次停在 Paused 且所有单元已完成 → 作者 Resume →
新任务进 `RunInitAsync` → `FindNextUnit` 为 null。

## 反例（最小）
修复前规则 `legacyFinishNoRemaining b := (transition b .completed, true)`：
1. 在 `RunInitAsync` 回读到 Running 之后、写 Completed 之前，作者并发暂停 ⇒ 写入时批次是 Paused，
   `CanTransition(Paused, Completed)` 为真 ⇒ **暂停被覆盖成 Completed**。
   `example : (legacyFinishNoRemaining { initial 1 with state := .paused }).1.state = .completed := by decide`
2. 同一窗口并发取消 ⇒ 批次停在 Cancelled（写入被静默拒绝），但任务仍返回 `Done(Completed)` ⇒ **谎报完成**。
   `example : state = .cancelled ∧ report = true := by decide`

## 原因
Init 的无剩余单元收尾没有沿用 `RunBriefStepAsync` 收尾的“Running 期望状态守卫 + 回读”规则：
状态写入不带 `expectedCurrent: Running`，且完成结果不看写入后的真实状态。

## 修复
`RunInitAsync` 的无剩余单元分支改成与简报收尾完全同一规则：
`SetStateAsync(..., Completed, expectedCurrent: Running)` → `LoadAsync` 回读 →
回读不是 Completed 则 `Incomplete($"batch not completed: {state}")`，否则 `Done(Completed)`。

## Lean 模型 / 回归定理
`LongeFormal/Novel/ProductionBasic.lean`（「无剩余单元时的收尾」一节）
- `legacyFinishNoRemaining`（修复前）/ `finishAfter` + `finishNoRemaining`（修复后，复用 `guardedTransition`）；
  文件内 `example … := by decide` 给出修复前最小反例与修复后同一现场的结论；
- `finish_nonrunning_unchanged`：非 Running 时守卫写入不改动批次；
- `finish_paused_keeps_pause`：Paused 保持 Paused 且不报告完成；
- `finish_cancelled_keeps_cancel`：Cancelled 保持 Cancelled 且不报告完成；
- `finish_report_sound`：报告完成蕴含批次确为 Completed；
- `finish_running_completes`：Running 时收尾成 Completed 并报告完成。

## 抽象边界
“回读到 Running 与写 Completed 之间的交错”不枚举时序，而以**写入时批次的实际状态 `b`** 参数化，
定理对任意 `b` 全称量化；`SetStateAsync` 的修订 CAS 重试环、`LoadAsync` 的具体读取与 `Incomplete` 的
DeadLetter 载荷文本不建模（只保留“是否报告 Completed”这一维）。

## C# 回归测试
`tests/Longe.Novel.Production.Tests/NovelBatchTests.cs`（用 `InterceptingNovelStore` 在 Completed 写入前确定性注入作者操作）：
- `Batch_InitNoRemainingUnits_PauseBeforeCompletedWrite_KeepsPausedAndReportsIncomplete`
  （含：随后作者 Resume，新一代 Init 正常收尾成 Completed）；
- `Batch_InitNoRemainingUnits_CancelBeforeCompletedWrite_StaysCancelledAndReportsIncomplete`。
未修复代码上两条均失败（暂停被覆盖成 Completed；取消时任务仍 `Done(Completed)`），修复后通过。
