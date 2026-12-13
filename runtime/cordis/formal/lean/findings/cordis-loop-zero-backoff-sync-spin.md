# cordis-loop-zero-backoff-sync-spin — 零退避 + 同步失败 body 让 `Context.Loop()` 永不返回

状态：fixed（本分支 formal/gap-a；`ScopeLoop.RunAsync` 的重试等待改为 `ConfigureAwaitOptions.ForceYielding`）

## Severity
Medium（调用线程永久挂起；通常就是插件 `Apply` 线程，activation 永不完成）

## C# location
- `src/Cordis/Loop.cs` `ScopeLoop.Start`：`context.Effect(StopAsync, ...)` 之后 `_ = RunAsync();`——
  `RunAsync` 的同步前缀在 `Loop()` 调用线程上执行。
- `src/Cordis/Loop.cs` `ScopeLoop.RunAsync` 修复前：
  ```csharp
  await body(_stop.Token).ConfigureAwait(false);          // 已 faulted 的 ValueTask：内联继续
  ...
  await Task.Delay(delay, _stop.Token).ConfigureAwait(false); // delay == 0：已完成任务，内联继续
  delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, ...)); // 0 * 2 == 0
  ```
- `LoopOptionValidation.ValidateAndClamp` 接受 `InitialDelay = 0` / `MaxDelay = 0`（非负即合法），
  `MaxRetries` 缺省为不限。

## Defect
body 同步失败（返回已 faulted 的 `ValueTask`，或 async 方法在首个真实 await 前抛出）且退避为 0
时，每次重试的 `Task.Delay(TimeSpan.Zero)` 同步完成、退避永远是 0（指数退避的不动点），于是
`RunAsync` 在调用线程上无限同步自旋：`Loop()` 永不返回，调用方拿不到 handle，插件 `Apply`
不结束；只有其它线程卸载 scope（取消 token）才能解开。

## Lean model / counterexample
`LongeFormal/Cordis/Loop.lean`：
- `syncRun .legacy` 计数 `Loop()` 返回前同步执行的 body 次数；
  `legacy_zero_backoff_never_returns`：`syncRun .legacy zeroOpts n r 0 = n` 对任意燃料 `n` 成立
  （`example … 50 … = 50 := by decide` 给出具体实例）。
- `nextDelay_zero_fixpoint`：零退避在退避更新下不变，不能指望退避增长打破自旋。
- 修复后规则 `forceYield_sync_prefix_le_one`：同步前缀至多一次 body。
- 对照 `legacy_positive_delay_prefix_le_one`：正退避不受影响。

## Fix
`await Task.Delay(delay, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding)`：每次重试
至少让出到线程池（不捕获同步上下文），已取消的 token 仍在让出后抛 OCE 并按 stop 路径结束。
正退避的行为不变（本就异步完成）。

## Regression test
`tests/Cordis.Tests/ContextLoopTests.cs`
`Loop_zero_backoff_sync_failure_does_not_block_caller`（修复前 5s 超时失败，修复后通过）。
