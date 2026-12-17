# canvas-run：宽限过后同 RunId 重跑会提交永远回挂不上的付费 job；回挂退避永远停在 base

- **状态**：Fixed（代码修正、回归测试与 Lean 回归定理同一提交落地 main，随 #738 #739 #740 前置）
- **C# 位置**：`extensions/longe-plugin-canvas-run/CanvasRunner.cs`（`RunGenerateAsync` 提交前检查）；`extensions/longe-plugin-canvas-run/CanvasAttachRunDefinition.cs`（`WaitAsync`）
- **Lean 模型**：`formal/lean/LongeFormal/Canvas/RunAttach.lean`

## Defect

**缺陷一（回挂不上的付费 job）**。修复前 `CanvasRunner.RunGenerateAsync` 的提交前检查只把「撤销」
（`AbortRequested || Outcome == Cancelled`）算作回挂任务不可用。但回挂任务在宽限过后是以
`not-submitted` **正常完成**（`DurableTaskOutcome.Completed`）的，不在撤销之列。于是：

1. `RunAsync` 记下 run 意图并创建回挂任务后，进程在提交前崩溃（或首次提交抛非冲突异常）；
2. 宽限（缺省 10 分钟）内无人重试，回挂任务以 `not-submitted` 结束，job 位永远留空；
3. 之后用户用**同一个 RunId** 重跑：appendRun 幂等跳过、回挂任务幂等返回既有终态任务、
   `GetAsync` 查不到 job、撤销检查不命中 → **`SubmitAsync` 照常提交付费 job**；
4. 这个 job 的产物永远回挂不上画布（回挂任务已终态），只在 MediaGen catalog 里留一笔账。

**缺陷二（退避停摆）**。修复前 `CanvasAttachRunDefinition.WaitAsync` 先
`await ctx.SleepUntilAsync(wakeAt)` 再返回携带新 attempt 的检查点。`SleepUntilAsync` 的语义
（`DurableTaskRunContext.CommitSleepAsync`）是**立即在旧检查点上提交 `waiting{time}` 并释放认领**，
随后返回的新检查点因认领已失效被运行时静默丢弃——持久化的 attempt 永远停在 0，
每次返回的 attempt 恒为 1，回挂退避永远停在 base（5 秒），永远不会到 60 秒封顶。
与 `longe-plugin-media-gen-jobs` 的 `MediaGenJobDefinition.cs`（431/537 行）是同一类缺陷
（后者由 #993 跟踪，随 #732 修复，复用同一个 `TimedWait` 模块）。

## Lean model

单 RunId 世界投影（`World`：时钟、run 记录落盘时刻、回挂任务状态、job 状态、
**在飞提交** `inflight = some (检查时刻, 检查时刻的宽限截止)`、画布产物节点数），
原子步骤转移系统（`step`：appendRun / createTask / submitCheck / submitLand / submitCrash /
abortTask / jobSettle / poll / advance），任意两步之间可崩溃，同一提交前检查分别按
`Rule.legacy`（修复前）与 `Rule.fixed`（修复后）参数化。

提交被拆成「检查通过（submitCheck）→ job 可读（submitLand）」两阶段，中间允许崩溃
（submitCrash）。`Cfg.latency` 是「检查通过 → job 可读」的时延上界假设，模型化为
在飞期间时钟不得越过 `检查时刻 + latency`。安全主定理的前提 `latency ≤ margin`
（SubmitMargin 的存在理由）在 `necessity_margin_lt_latency` 中被证明是必要的。

退避部分复用通用模块 `LongeFormal.DurableTasks.TimedWait`（waiting{time} 一轮 flight 的
提交协议：`SleepUntilAsync` 立即提交 round 开始时的检查点 + wakeAt 并清空认领，
返回步的提交被代际栅栏丢弃），画布回挂以 `attemptStep = (·+1)`、
`wakeFor n = NextDelay(n+1)` 实例化。

## Reproduction

`cfg0`（宽限 600、余量 120、时延上界 1、退避 5/60）下，执行迹
`[appendRun, createTask, advance 600, poll, appendRun, createTask, submitCheck, submitLand]`：

- 修复前规则：`legacy_counterexample_violates`（`by decide`）与
  `legacy_counterexample_check_accepted` —— 终点 `violates = true`（`#eval` 输出 `true`），
  即付费 job 存在且回挂任务已以 `not-submitted` 结束；
- 修复后规则：`fixed_rule_blocks_counterexample` / `fixed_counterexample_check_rejected`
  —— 同一迹的检查被拒绝（`run-expired`），`#eval` 输出 `false`；
  `fixed_rule_allows_rerun_within_margin` 证明宽限内留足余量的重跑仍可提交落地
  （不误伤正常重试）；`crash_then_rerun_lands_job` 证明检查后崩溃（job 未写成）再重跑
  仍可正常落地（新规则不撤销任务，重试有路）。

**margin 的必要性**：`cfgBad`（margin = 0 < 1 = latency）下，执行迹
`[appendRun, createTask, advance 599, submitCheck, advance 1, poll, submitLand]`
（检查在截止前一刻通过 → 时延窗口内时钟越过截止 → poll 判 not-submitted → job 落地）
在 `Rule.fixed` 下仍违反安全性：`necessity_margin_lt_latency`（`by decide`，`#eval` 输出
`true`）；同一条迹在 `cfg0`（latency ≤ margin）下被检查余量挡住：
`margin_sufficient_blocks_same_trace`（`#eval` 输出 `false`）。

退避缺陷（TimedWait 实例化）：`legacy_backoff_stuck`（k 轮 flight 后持久化 attempt 恒 0）、
`legacy_wait_interval_stuck`（每轮 wakeAt 间隔恒为 `min(base·2^0, max)`），对照
`fixed_backoff_progresses`（k 轮后持久化 attempt = k）、`fixed_wait_interval`
（第 k+1 轮 wakeAt 间隔恰为 `min(base·2^k, max)`）；`decide` 例子给出具体序列
`[5,10,20,40,60,60]` 对照修复前 `[5,5,5,5,5,5]`。

## Suggested fix（已按此修复）

1. 提交前检查改为 `CanvasAttachRunDefinition.CanStillAcceptSubmission`：job 不存在时要求回挂任务
   非终态、未撤销、且距宽限截止还有 `SubmitMargin`（新插件配置 `SubmitMarginSeconds`，缺省 120 秒，
   须 `0 < margin < grace`）以上的余量；不满足抛 `canvas/operation-id-conflict`
   （details.reason `run-expired`），须换新 RunId。同时删除提交失败后的撤销逻辑
   （撤销与并发同 RunId 提交竞态，且撤销后重试无路）。
2. `WaitAsync` 不再调 `SleepUntilAsync`，把 attempt 与 wakeAt（"O" 格式）写进**返回的**检查点
   （对照 `WebhookDurableDefinition`），runtime 接受返回检查点后退避正常前进。
3. 附带修复：`ICanvasRunner` 改为回挂定义注册完成后才在子 scope `Provide`
   （消除「runner 可见但 kind 未注册」窗口）。

安全主定理：`fixed_trace_safe` / `fixed_world_always_safe` —— 在显式前提
`cfg.latency ≤ cfg.margin`（检查到落地的时延上界不超过提交余量）下，修复后规则从初始世界
出发的任意执行迹（任意交错、任意崩溃重跑）始终保持 Safe（先记意图再花钱 ∧
无 not-submitted 结局对应付费 job）；归纳不变式 `Inv` 含在飞良序（时钟未越过
检查时刻 + latency、检查时刻留有 margin 余量）与 not-submitted 终态干净（无在飞、无付费 job）。
回归测试：`CanvasRunRunTests`（run-expired 三态）、`CanvasAttachRunTests`
（FailOnSleep 门 + 检查点 wakeAt 断言）、`CanvasAttachRunIntegrationTests`
（真实 durable-tasks 调度器下 attempt 增长）。
