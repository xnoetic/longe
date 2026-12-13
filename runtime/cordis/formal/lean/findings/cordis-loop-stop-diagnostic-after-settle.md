# cordis-loop-stop-diagnostic-after-settle — loop 已 settle 后 stop 的 cleanup fault 不发 `internal/error`

状态：fixed（本分支 formal/gap-a；`ScopeLoop` 构造期捕获 root 共享 `EventService`）

## Severity
Low（诊断可见性：调用方仍拿到 fault，但监督者收不到对应 incident）

## C# location
- `src/Cordis/Loop.cs` `ILoopHandle.StopAsync` 契约：取消回调 fault“排空后以同一终态抛给所有
  调用方（同时另发一条 `internal/error` 诊断）”。
- `ScopeLoop.Settle`：`_context = null;`（#579 GC 修复，释放 owner/agent 引用）。
- `ScopeLoop.DrainAsync` 修复前：入口 `var context = _context;`，收尾
  `if (fault is not null && context is not null) context.Events.EmitContained(...)`。

## Defect
body 把 token 注册泄漏到 body 之外（或注册未及时摘除）且先正常返回：`Settle` 清空 `_context`；
随后 `StopAsync` → `CancelAsync` 执行该回调并 fault。`_stopped` 正确地以 fault 完成，但
`context is null` 使诊断被静默丢弃，违反契约，supervisor 看不到这次 cleanup failure。

## Lean model / counterexample
`LongeFormal/Cordis/Loop.lean`：
- `legacy_settled_stop_fault_unreported`（`decide`）：迹 `[bodyDone, stopCall, drainEnd true]`
  在 `DiagRule.legacy` 下 `stopOutcome = some true` 而 `diagnostics = 0`；
  对照 `example`：`[stopCall, bodyDone, drainEnd true]` 下有一条诊断——缺陷依赖 settle 顺序。
- 修复后 `stop_fault_always_reported`：任意迹上 fault 终态 ⇔ 恰好一条诊断；
  `stop_outcome_sticky`、`drains_le_one` 保证所有调用方共享同一终态、drain 只启动一次。

## Fix
`ScopeLoop` 新增 `private readonly EventService _events = context.Events;`（root 共享总线，
不持有 fork context，`Settled_loop_does_not_retain_body_captures` 仍通过），`DrainAsync` 改用它发诊断。

## Regression test
`tests/Cordis.Tests/ContextLoopTests.cs`
`StopAsync_after_settle_still_emits_cancel_fault_diagnostic`（修复前等待诊断超时，修复后通过）。
