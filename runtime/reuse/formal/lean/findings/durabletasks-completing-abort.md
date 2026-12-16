# DT-001 completing 状态下 AbortRequested 被永久吞掉（不级联、不结算、死等）

> **状态：fixed（提交 baed154a，测试 `Abort_during_completing_cascades_and_settles_cancelled`）**

- **严重度**：高。用户可观察的「取消无效」：取消接口返回成功，任务却永远停在 completing。
- **Lean**：`LongeFormal/DurableTasks/StateMachine.lean`
  - 反例定理：`completing_abort_swallowed`、`completing_abort_preserves_outcome`
  - `#eval` 输出：`completing+abort+活跃子任务 ⇒ Act.none`；对照 `pending+abort 同条件 ⇒ Act.abortJoin`。

## 缺陷位置与机制

`extensions/longe-plugin-durable-tasks/DurableTaskScheduler.cs`：

- `AdjudicateAsync`（行 305-327）按 State 分派，`Completing` 分支直接进
  `AdjudicateCompletingAsync`（行 528-547）——该方法**从头到尾不读
  `record.AbortRequested`**，只看非后台子任务是否全终态，然后按已存 `Outcome` 结算。
- 对照其它状态：`pending`/`waiting` 的 abort 走 `AdjudicateAbortAsync`（行 550-617，
  级联取消子任务→abort-join→结算 cancelled）；`running` 的 abort 在 flight loop
  （行 722-725）走 `RunAbortSettlementAsync`。唯独 completing 无任何 abort 路径。
- `DurableTaskService.AbortAsync`（`DurableTaskService.cs` 行 172-190）对 completing
  记录照样成功写 `AbortRequested=true` + `SignalAbort`（flight 已结束，signal 是
  no-op）。调用方看到「取消已受理」。

## 后果时间线

1. 父任务 `Done/Completing` 已提交 → `completing{outcome}`，等子树终态。
2. 用户调 `AbortAsync`/`HostedDispatchService.CancelAsync` → `AbortRequested=true` 落盘。
3. **没有任何路径级联取消子任务**——正在跑的子任务照常运行（一个 `waiting{time}`
   远未来唤醒或 `waiting{signal}` 的子任务可以永远活着）。
4. 即便子任务全终态，`AdjudicateCompletingAsync` 直接按既有 Outcome 结算——
   任务的最终 outcome 是 committed outcome 而非 `cancelled`，`AbortRequested`
   标志成为死写。
5. 若子任务永不终态 → 任务永远停 `completing`：`WaitAsync` 超时返回非终态、
   `CancelAsync` 返回视图看起来取消成功、对外永远「在结算中」。

## Lean 反例

```
#eval adjudicate { state := completing, abort := true, outcome := some completed }
                 { hasActiveChildren := true, childrenAllTerminal := false, .. }
-- Act.none（本轮不写，且任意多轮同结果——abort 无限期搁置）

对照 pending：
#eval adjudicate { state := pending, abort := true } { hasActiveChildren := true, .. }
-- Act.abortJoin（级联+join 收尾）
```

## xunit 复现草稿（tests/Longe.PluginExtensions.Tests/DurableTasksTests.cs 风格）

```csharp
[Fact]
public async Task Abort_during_completing_cascades_and_settles()
{
    using var temp = new TempDir();
    await using var host = await MountAsync(temp, pollMs: 120);
    await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
    // 一个先建「永不终态的子任务」再返回 Completing 的父定义：
    //   子任务定义为 SleepUntil(far future) 后 Done 的两段式。
    await host.Registry.RegisterAsync(host.Context,
        new CompletingParentWithHeldChildDefinition(host.Tasks));
    var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
    {
        Kind = "completing-held-parent", Input = JsonSerializer.SerializeToElement(new { }),
        Producer = "test",
    });
    await SpinAsync(async () =>
        (await host.Tasks.GetAsync(created.Id))?.State == DurableTaskStateKind.Completing);

    await host.Tasks.AbortAsync(created.Id, "user-cancel");

    var settled = await WaitTerminalAsync(host, created.Id, 30_000);
    Assert.Equal(DurableTaskOutcome.Cancelled, settled.Outcome);   // 当前会超时失败：停在 completing
}
```

## 建议修复

`AdjudicateCompletingAsync` 开头与 waiting 一致：先 `if (record.AbortRequested)` 走
`AdjudicateAbortAsync`（级联活跃非后台子任务→abort-join→结算 cancelled；abort-join
路径已存在于 waiting 分支，复用即可），再考虑正常结算。
