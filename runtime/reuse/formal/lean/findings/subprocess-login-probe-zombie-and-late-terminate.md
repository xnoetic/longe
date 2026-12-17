状态：fixed（测试 PosixSpawnProbe_reaps_child_when_disposed_after_timeout、Terminate_after_natural_exit_does_not_mark_Signaled_or_spawn_escalation、OutputCollector_ReadFrom_beyond_total_and_utf8_multibyte_boundaries_do_not_corrupt）

# subprocess-login-probe-zombie-and-late-terminate —— 登录 Shell `posix_spawn` 探针超时产生僵尸进程、自然退出后迟到 `Terminate` 伪造 `Signaled` 状态，以及 `OutputCollector` 越界与多字节 UTF-8 截断

## Severity
High（`PosixSpawnProbe` 超时或异常释放时只发送信号未调用阻塞 `waitpid`，导致宿主进程树累积僵尸子进程；已自然退出的子进程句柄在后续被调用 `Terminate()` 时将 `_terminated` 置为 `true` 并启动后台 `SIGKILL` 升级任务；`OutputCollector.ReadFrom` 传入 `fromByte > _total` 时因无符号下溢抛出 `ArgumentOutOfRangeException` 且在多字节 UTF-8 字符边界处产生 U+FFFD 乱码）

## C# location
- `src/Longe.Subprocess.Local/DesktopLoginShellEnvironment.cs` — `PosixSpawnProbe`（243-348）：
  `Dispose()` 仅在 `!_exited` 时调用 `KillGroup()`，从未调用 `waitpid(_pid, ...)` 回收子进程；`ExitReason()` 在首次非阻塞 `waitpid(WNOHANG)` 返回 `0` 时调用 `KillGroup()`，但未等待子进程终止并回收。
- `src/Longe.Subprocess.Local/LocalSubprocessRuntime.cs` — `LocalHandle.Terminate` / `EscalateAsync` / `CompleteAsync`（252-336）：
  `Terminate()` 未检查 `_closing || _done.Task.IsCompleted` 即设置 `_terminated = true` 并启动 `EscalateAsync`。
- `src/Longe.Subprocess.Local/OutputCollector.cs` — `TrimHead` / `ReadFrom` / `Spill`（41-196）：
  `ReadFrom` 计算 `(int)(_total - clamped)` 时只对下界做 `Math.Max(fromByte, dropped)`，未对上界 `_total` 夹紧；`TrimHead` 与 `ReadFrom` 在任意字节偏移处切片，截断跨边界 UTF-8 序列；`Spill` 打开 `FileStream` 写入后未显式 `Flush()`。

## Defect
1. **登录 Shell 探针僵尸进程泄漏（Zombie Process Leak）**：
   `DesktopLoginShellEnvironment` 通过 `posix_spawn` 启动登录 shell 探针时，若探针超时或读取管道提前结束，`PosixSpawnProbe.Dispose()` 只向进程组发送 `SIGKILL` 而不执行 `waitpid` 回收内核进程表项，导致探针子进程长期停留在 `Z`（zombie）状态。
2. **自然退出后调用 `Terminate()` 的迟到信号竞态**：
   当子进程已进入 `CompleteAsync`（`_closing = true`）或 `_done.Task.IsCompleted == true` 时，迟到的 `Terminate()` 调用仍将 `_terminated` 置为 `true` 并启动 `EscalateAsync` 后台任务。若 `Terminate()` 恰好插入在进程退出与 `CompleteAsync` 读取 `_terminated` 之间，会把原本正常退出的进程误判为 `Signaled = true`。
3. **`OutputCollector` 游标越界与 UTF-8 多字节截断**：
   - 当调用方传入 `fromByte >= _total` 时，`clamped = Math.Max(fromByte, dropped)` 大于 `_total`，导致 `take = (int)(_total - clamped)` 为负数，`Slice` 抛出 `ArgumentOutOfRangeException`。
   - 当环形缓冲区发生头部裁剪（`TrimHead`）或增量拉取（`ReadFrom`）且切点落在多字节 UTF-8 字符的续字节（`10xxxxxx`）或末尾不完整领头字节上时，`Encoding.UTF8.GetString` 会解码出替补字符 `\uFFFD`。

## Lean model / counterexample
`LongeFormal/Jobs/SubprocessFence.lean`：
- `disposeProbe_always_reaps` 与 `exitReasonProbe_always_reaps`：证明对任意 `PosixProbeState`，经修复的 `disposeProbe` 与 `exitReasonProbe` 均保证 `reaped = true`（无僵尸进程残留）。
- `late_terminate_after_closing_is_noop`：证明当 `s.closing = true ∨ s.completed = true` 时，`terminateHandle s = s`，既不翻转 `terminated` 也不启动 `escalationSpawned`。
- `clampReadCursor_in_bounds`：证明经双端夹紧的读取游标对任意 `fromByte`（含 `fromByte > total`）恒满足 `dropped ≤ clamped ≤ total` 且 `when fromByte ≥ total` 时读取长度为 `0`。

## Reproduction
见回归测试：
- `Longe.Subprocess.Local.Tests.DesktopLoginShellEnvironmentTests.PosixSpawnProbe_reaps_child_when_disposed_after_timeout`
- `Longe.Subprocess.Local.Tests.LocalSubprocessTests.Terminate_after_natural_exit_does_not_mark_Signaled_or_spawn_escalation`
- `Longe.Subprocess.Local.Tests.LocalSubprocessTests.OutputCollector_ReadFrom_beyond_total_and_utf8_multibyte_boundaries_do_not_corrupt`

## Suggested fix
1. 在 `PosixSpawnProbe` 中新增幂等的 `ReapChild(killIfRunning)` 辅助方法，先以 `waitpid(_pid, ..., WNOHANG)` 探测，若未退出且需强杀则调用 `KillGroup()` 并循环阻塞 `waitpid(_pid, ..., 0)`（处理 `EINTR`）直至回收；在 `ExitReason()` 与 `Dispose()` 中统一调用。
2. 在 `LocalHandle.Terminate()` 的 `_terminationGate` 锁内先检查 `if (_closing || _done.Task.IsCompleted) return;`，避免在进程退出后污染 `_terminated` 或启动 `EscalateAsync`。
3. 在 `OutputCollector.ReadFrom` 中对 `fromByte >= _total` 提前返回空切片；在 `TrimHead` 与 `ReadFrom` 中对齐 UTF-8 字符边界（跳过头部孤立续字节并在 `ReadFrom` 中暂存尾部未闭合领头字节至下次读取）；在 `Spill` 写入后调用 `_spill.Flush()`。
