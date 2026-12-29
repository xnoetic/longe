# 001 - 持锁进入异步释放与 ContinueWith 回调竞争引发终端与宿主死锁

日期：2026-12-21 | 来源：PR #193 / 8e0d1f47 | 模块：Host / Terminal | 相关规则：Host R-7、Host R-8、Workbench R-23

## 现象

在关闭终端视图与释放 `TerminalHub` 并发发生时，`DisposeAsync` 可能永久挂起无法返回，导致宿主停机或测试进程超时卡死。同类锁内同步调用异步释放的模式也存在于 `SuggestionSocket`、`StorageHealth`、`ApplicationCenter` 与 `HostRuntime`。

## 原因

- `TerminalHub.DisposeAsync` 在持有 `lock(gate)` 的同步临界区内直接调用 `DisposeCoreAsync`，随后在 `while (true)` 循环里等待某个由 `ContinueWith` 回调从 `discarding` 集合移除的任务结束。
- 该 `ContinueWith` 回调本身需要再次获取同一把 `lock(gate)` 才能把任务从 `discarding` 移除；外层未释放锁时回调永远进不去，形成自旋死锁。
- 此前常规测试按顺序先关窗口再销毁中心，未覆盖 `CloseAsync` 与 `DisposeAsync` 并发交错的窗口。

## 修法

提交 `8e0d1f47`（合入 PR #193）统一改造异步释放路径：

- 在 `TerminalHub` 中改为在 `lock(gate)` 内仅登记状态与 `TaskCompletionSource`、取出待排空任务快照并立刻释放锁；在锁外启动 `DisposeCoreAsync`，用单次 `Task.WhenAll` 收口排空。
- 同步将 `SuggestionSocket`、`StorageHealth`、`ApplicationCenter`、`HostRuntime` 全部统一为「锁内登记 TCS、锁外执行异步释放」，根除锁内同步进入 `async` 释放的同类隐患。

## 防再犯

- 回归测试：`tests/Longe.Host.Tests/StateMachineTests.cs` 中的 `TerminalHub_ConcurrentCloseAndDisposeDrainsWithoutDeadlock`（连续 3 轮并发执行 `CloseAsync` 与 `DisposeAsync`，并在 15 秒上限内断言排空完成）。
- 该测试由本机门禁 `host-tests` 常规执行，恢复锁内等待 `ContinueWith` 即稳定超时变红。
