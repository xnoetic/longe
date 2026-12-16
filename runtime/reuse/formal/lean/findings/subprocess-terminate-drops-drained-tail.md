状态：fixed（随本 PR 落地；回归测试 `Longe.Subprocess.Local.Tests.LocalSubprocessTests.Terminate_after_command_exit_still_delivers_the_pipe_tail_once`）

# subprocess-terminate-drops-drained-tail —— 终止在读泵之前取消读取，主命令退出后的末段输出被丢弃（#1401 06.16）

## Severity
Medium（结果正确性：命令已退出、退出码已判定，但同组后代在 TERM 中冲刷的末段输出不进
`OutputCollector`，调用方看到的 stdout 缺一截；`SubprocessOutcome` 本身不受影响）

## Source location
- `src/Longe.Subprocess.Local/LocalSubprocessRuntime.cs`
  - `LocalSubprocessRuntime.LocalHandle.Terminate`（974–1049）：修复前在启动 escalation 之前
    同步执行 `_drainCancellation.Cancel()`；
  - `LocalSubprocessRuntime.LocalHandle.DriveAsync`（1091–1205）：读泵在 exit code 判定之后
    `await Task.WhenAll(drains)`，只把取消当成「不再等待」；
  - `LocalSubprocessRuntime.LocalHandle.EscalateAsync`（1371–1413）：唯一把进程组清空的路径。
- 语义要求来自 issue #1401 06.16「保留／回归」：终止升级只认领一次、按原限时策略排空，
  主进程已退出但输出管道仍有末段时，最终结果包含允许交付的末段。

## Defect
`Terminate()` 把「开始终止」和「放弃读泵」当成同一时刻。主命令退出后，同组后代仍持有
stdout 写端；它们在 `SIGTERM` 的 trap 里冲刷的末段属于原任务，但读泵的取消令牌在信号发出
之前已经被取消，`Stream.ReadAsync(buffer, cancellation)` 直接抛 `OperationCanceledException`，
末段留在内核管道缓冲里随句柄释放一起消失。反过来，如果在升级之前先取消，就永远拿不到
「升级让写端关闭 ⇒ 读泵读到 EOF」这个次序，末段必然丢失。

## Lean model / counterexample
`LongeFormal/Jobs/SubprocessFence.lean` 的 `DrainSettleState`（`tailPending` / `terminated` /
`drainCancelled` / `tailDelivered`）：
- `terminateDrainLegacy`：`terminated` 之前就 `drainCancelled := true`；
- `legacy_terminate_drops_pending_tail`（RED，`decide`）：
  `terminateDrainLegacy { tailPending := true, … }` 的 `tailDelivered = false`——修复前规则下，
  只要末段在终止时仍 pending，它就一定不会被交付。
- `settleDrainsOnTerminate`：先认领升级、读泵继续；升级清空进程组（`escalationEmptied`）且
  join 预算未用尽（`¬ budgetExpired`）时把 pending 末段交付；否则取消读泵。
- 回归（GREEN）：
  - `settleDrains_delivers_pending_tail`：`tailPending = true` 且尚未终止时，清空组后
    `tailDelivered = true`；
  - `settleDrainsOnTerminate_stops_the_pump`：终止后要么 `tailPending = false`（读完），要么
    `drainCancelled = true`——不会把句柄挂在残余或逃出组的写端上；
  - `settleDrainsOnTerminate_idempotent`：重复终止不再重新结算排空（与既有
    `terminateHandle_idempotent` 的「升级只认领一次」一致）。

## Reproduction
把主命令写成「打印 `head` 后立即退出」、同组后代「`trap` 里 `printf tail-on-term` 再继续
存活」，等主命令被回收后连续调用两次 `handle.Terminate()`：
- 修复前：`handle.Done` 的 `CollectedStdout.ReadFrom(0).Text == "head"`，末段缺席；
- 修复后：同一个句柄读到 `"headtail-on-term"`，TERM trap 只有一条记录（一次升级），
  且 `Closed` 归属观测到达时末段已经在收集器里。
测试用 `tests/Longe.Subprocess.Local.Tests/LocalSubprocessTests.cs` 的
`Terminate_after_command_exit_still_delivers_the_pipe_tail_once` 固定该时序。

## Fix
`Terminate()` 先认领 escalation（`EscalateAsync`）再交给 `SettleDrainsAsync`：
升级成功（组已空、写端全关）时在既有 `KillJoinTimeoutMs` join 预算内等读泵读到 EOF，
把已冲刷的末段交付给原任务；升级失败（组仍被占用）或预算用尽时才取消读泵。
`DriveAsync` 把两个读泵发布到 `_drainPumps` 供该收束等待，收尾仍由 `DriveAsync` 独占
（错误归属、清理顺序与 #539 的 best-effort 语义不变）。
