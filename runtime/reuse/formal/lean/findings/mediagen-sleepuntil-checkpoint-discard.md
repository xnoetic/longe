# MG-001 SleepUntilAsync 提交旧检查点导致推迟计数器永不前进（#993）

> **状态：Fixed（随 #732 一起落地）**
> 修复：`WaitAsync`/`DeferForProviderUnavailableAsync`/`DeferForBudgetAsync`
> 不再调用 `SleepUntilAsync`，把 `wakeAt` 写进返回的检查点 body。

- **严重度**：高。所有依赖「检查点计数器 + 定时唤醒」的推迟在旧规则下
  第一次推迟后计数器就冻结——`MaxPollAttempts` 永不触发，job 可以无限期
  停在 poll/推迟循环；`unmountedStreak`/`budgetStreak` 恒为 1，指数退避
  实际退化为固定间隔。
- **Lean**：`LongeFormal/MediaBudget/JobSettlement.lean` §3（实例化共享模块
  `LongeFormal.DurableTasks.TimedWait` 的一轮 flight 提交协议）
  - 提交协议回归：`legacy_attempt_stuck` / `legacy_streak_stuck`（由
    `TimedWait.legacyFlights_persisted` 实例化：旧写法任意 k 轮后落盘计数
    恒为初值）、`fixed_attempt_counts` / `fixed_streak_counts`（由
    `TimedWait.fixedFlights_succ_count` 实例化：新写法 k 轮后 = k）。
  - `MaxPollAttempts`：`fixed_poll_fails_at_max`（修正后 attempt 从 0 起
    第 max+1 轮必 Failed）、`legacy_poll_never_fails`（旧写法 max ≥ 1 时
    任意轮数都不 Failed）。
  - 间隔公式：`nextDelay_mono` / `nextProvDelay_mono`（单调不减）、
    `nextDelay_capped` / `nextProvDelay_capped`（封顶）；
    `fixed_poll_interval` / `fixed_defer_interval`（修正后第 k 次落盘间隔 =
    `NextDelay(k)` / `NextProviderUnavailableDelay(k)`）；
    `legacy_poll_interval_stuck` / `legacy_defer_interval_stuck`（旧写法
    恒为首档）；默认序列 `decide`：2,4,8,16,30,30,30,30 秒（poll）与
    5,10,20,40,80,160,300,300 秒（推迟），与 C# 测试期望一致。
  - 推迟互清（`DeferredCheckpoint` 语义）：`deferUnmounted_clears_budget` /
    `deferBudget_clears_unmounted` / `defers_preserve_attempt`。
  - `decide` 最小反例：attempt 从 0 起、上限 3，旧写法 10 轮后
    `persisted = 0 ∧ failed = false`；同一初态新写法 10 轮后
    `persisted = 3 ∧ failed = true`。

## 缺陷位置与机制

`extensions/longe-plugin-media-gen-jobs/MediaGenJobDefinition.cs`：

- `WaitAsync`（行 568-604）：计算 `attempt = ReadAttempt(检查点)+1` 后构造
  `Waiting(poll 检查点)`。旧代码在返回前先调 `context.SleepUntilAsync(wakeAt)`。
- `DeferForProviderUnavailableAsync`（行 455-479）与 `DeferForBudgetAsync`
  （行 775-792）：同构，推迟 streak 记进检查点 body，旧代码同样先
  `SleepUntilAsync`。

`extensions/longe-plugin-durable-tasks/DurableTaskRunContext.cs`
`CommitSleepAsync`（行 160-199）：

- 读出**当前持久化记录**，把 `wakeAt` 合并进**当时的检查点 body**，
  然后经 `CommitAsync` 提交 `Waiting(旧检查点)`——这次提交持有当时有效
  的 claim，**成功落盘并清空 claim**。
- 定义随后 `return` 的 `DurableTaskStepResult.Waiting(新检查点)`（带
  `attempt+1` / `streak+1`）再进 `CommitAsync` 时 claim 已失效，被栅栏
  **静默丢弃**——新检查点 body 里的计数器从未写入持久化记录。

## 后果时间线

1. durable 调度唤醒 job、重新 claim，定义一拍算出 `attempt+1` 与 wakeAt。
2. `SleepUntilAsync` 立即在**旧 body**（attempt = 原值）上提交
   `waiting{time}` 成功，claim 清空。
3. 定义返回 `Waiting(attempt+1)` 的提交被丢弃。
4. 下一轮唤醒再读持久化 body：attempt 仍是原值 → `attempt` 恒为 1
   （`ReadAttempt` 返回持久化值 +1），`MaxPollAttempts` 判定
   `attempt > max` 永假，job 永不因查询上限失败。
5. `unmountedStreak`/`budgetStreak` 同理恒为 1：退避间隔永远是
   `NextProviderUnavailableDelay(1)`。

## Lean 反例

```
-- legacyRound（TimedWait：SleepUntilAsync 在旧检查点上提交并清空认领，
-- 返回的新检查点被认领栅栏丢弃），attempt 从 0 起、上限 3，10 轮后：
{ persisted := 0, wakeAt := none, claimValid := true }
  ⇒ persisted = 0 ∧ failed = false   （MaxPollAttempts 永不触发）
-- fixedRound（wakeAt 写进返回检查点），同一初态 10 轮后：
  ⇒ persisted = 3 ∧ failed = true    （上限 3 在第 4 轮触发 Done(Faulted)）
```

## 修复

`WaitAsync`/`DeferForProviderUnavailableAsync`/`DeferForBudgetAsync` 三种推迟
路径统一走 `DeferredCheckpoint`/新 `PollBody`——`wakeAt`（UTC "O" 格式）与
计数器写进返回的检查点 body，调度器经 `DurableTaskTransitions.DeclaredWakeAt`
读取；全文件 `grep SleepUntilAsync` 为空。回归测试：
`MediaGenJobDefinitionTests`/`MediaGenJobBudgetTests` 的 fake context
`SleepUntilAsync` 改为抛异常 + `MediaGenJobSchedulerTests` 真实调度器用例
（attempt 多轮推进至 `MaxPollAttempts`）。

关联 issue：#993（SleepUntilAsync 后返回的新检查点被丢弃）。
