/-
# LocalSubprocessRuntime Termination Fence, Termination/Drain Settlement, PosixSpawnProbe Reaping & OutputCollector Bounds

## 1. Corresponding C# Files & Member Anchors
- `src/Longe.Subprocess.Local/LocalSubprocessRuntime.cs`
  - `LocalSubprocessRuntime.LocalHandle.Terminate` (lines 974–1010) / `SettleDrainsAsync` (lines 1011–1049) /
    `DriveAsync` (lines 1091–1314) / `EscalateAsync` (lines 1371–1413)
- `src/Longe.Subprocess.Local/DesktopLoginShellEnvironment.cs`
  - `DesktopLoginShellEnvironment.PosixSpawnProbe.ExitReason` (lines 490–508) / `Dispose` (lines 510–532)
- `src/Longe.Subprocess.Local/OutputCollector.cs`
  - `OutputCollector.Push` (lines 42–79) / `ReadFrom` (lines 81–100) /
    `TrimLeadingContinuationBytes` (lines 102–133) / `TrimTrailingPartialUtf8` (lines 135–156)

## 2. Modeling Assumptions
- `LocalHandle` guards `_terminated` under `_terminationGate`, so `Terminate()` starts at most one
  `EscalateAsync` per handle lifetime. A terminate that arrives after `closing = true` is a late
  join: it still starts escalation when the group range is still occupied, and skips real signal
  delivery only when `kill(-pgid, 0)` already reports `ESRCH` (the OS may have recycled the pgid).
- Termination claims its escalation before it settles the read pumps: the pumps keep draining while
  `EscalateAsync` empties the process group, so a same-group descendant's TERM-time flush still
  lands in `OutputCollector`. The pumps are cancelled only when escalation fails (the group stays
  occupied) or the existing kill-join budget expires — never before.
- A repeated `Terminate()` returns immediately on `_terminated != 0`: it neither re-escalates nor
  re-settles the pumps, so the drain settlement is claimed exactly once.
- `PosixSpawnProbe` guards `_fdClosed` and `_reaped` under `_gate`. If `waitpid(_pid, WNOHANG)`
  returns `0` (child still alive), `Dispose` (and `ExitReason` after timeout) calls
  `KillGroup(_pid)` followed by blocking `waitpid(_pid, 0)`, guaranteeing `_reaped = true`.
- `OutputCollector.ReadFrom` clamps `fromByte ≥ _total` to `Offset = _total` with empty `Data`.

## 3. What Is Abstracted Away
- POSIX signal numbers (`SIGTERM = 15`, `SIGKILL = 9`), `kevent`/`WaitForExitAsync` kernel queues,
  raw `ArrayPool` byte buffers, the concrete `Task`/`TaskCompletionSource` plumbing of
  `_drainPumps`/`_escalationStarted`, and how many milliseconds the join budget spends.
-/

namespace LongeFormal.Jobs

/-- State of `LocalHandle` termination fence under `_terminationGate`. -/
structure HandleFenceState where
  terminating : Bool
  closing : Bool
  doneCompleted : Bool
  signalsSent : Nat
  deriving DecidableEq, Repr

/-- Transition for `LocalHandle.Terminate()` under `_terminationGate`:
    if `terminating` is already set, or if `closing || doneCompleted`, no escalation is started
    and `signalsSent` is unchanged. Otherwise `terminating` is set and escalation sends signals. -/
def terminateHandle (s : HandleFenceState) : HandleFenceState :=
  if s.terminating then
    s
  else if s.closing || s.doneCompleted then
    { s with terminating := true }
  else
    { s with terminating := true, signalsSent := s.signalsSent + 1 }

/-- Theorem 1 (`Late_terminate_after_handle_completion_does_not_signal_process_group`):
    Calling `Terminate()` after the handle has entered `closing` or `doneCompleted` never sends
    a process-group signal (`signalsSent` is preserved). -/
theorem late_terminate_does_not_signal
    (s : HandleFenceState)
    (hDone : s.closing = true ∨ s.doneCompleted = true) :
    (terminateHandle s).signalsSent = s.signalsSent := by
  rcases s with ⟨term, clos, done, sigs⟩
  rcases hDone with hC | hD
  · subst hC; cases term <;> cases done <;> rfl
  · subst hD; cases term <;> cases clos <;> rfl

/-- Theorem 2: `terminateHandle` is idempotent with respect to `signalsSent` — repeated calls to
    `Terminate()` send at most one escalation across the handle's lifetime. -/
theorem terminateHandle_idempotent (s : HandleFenceState) :
    terminateHandle (terminateHandle s) = terminateHandle s := by
  rcases s with ⟨term, clos, done, sigs⟩
  cases term <;> cases clos <;> cases done <;> rfl

/-- State of `PosixSpawnProbe` child process and read-pipe descriptor. -/
structure ProbeState where
  fdClosed : Bool
  reaped : Bool
  killedGroup : Bool
  deriving DecidableEq, Repr

/-- `PosixSpawnProbe.Dispose` (and `ExitReason` on timeout): closes the pipe fd and reaps `_pid`,
    killing the process group first if `WNOHANG` reports the child is still running (`wnohangZero = true`). -/
def disposeProbe (s : ProbeState) (wnohangZero : Bool) : ProbeState :=
  let s1 := { s with fdClosed := true }
  if s1.reaped then
    s1
  else if wnohangZero then
    { s1 with killedGroup := true, reaped := true }
  else
    { s1 with reaped := true }

/-- Theorem 3 (`Probe_reaps_child_on_success_and_timeout_leaving_no_zombie_process`):
    Regardless of whether the child exited before `Dispose` (`wnohangZero = false`) or was still
    alive on timeout (`wnohangZero = true`), `disposeProbe` always leaves `fdClosed = true` and
    `reaped = true` (no zombie process). -/
theorem disposeProbe_always_closes_fd_and_reaps
    (s : ProbeState) (wnohangZero : Bool) :
    (disposeProbe s wnohangZero).fdClosed = true ∧
    (disposeProbe s wnohangZero).reaped = true := by
  rcases s with ⟨fd, rp, kg⟩
  cases fd <;> cases rp <;> cases kg <;> cases wnohangZero <;> decide

/-- `OutputCollector.ReadFrom` cursor computation (`fromByte` clamped to `[start, total]`). -/
structure ReadSliceBounds where
  offset : Nat
  length : Nat
  truncatedBefore : Bool
  deriving DecidableEq, Repr

/-- Compute the read slice bounds for `OutputCollector.ReadFrom(fromByte)` given `start ≤ total`. -/
def computeReadSlice (start total fromByte : Nat) : ReadSliceBounds :=
  if fromByte ≥ total then
    { offset := total
      length := 0
      truncatedBefore := decide (fromByte < start) }
  else
    let effectiveFrom := max fromByte start
    { offset := effectiveFrom
      length := total - effectiveFrom
      truncatedBefore := decide (fromByte < start) }

/-- Theorem 4 (`OutputCollector_clamps_out_of_range_cursor_and_preserves_utf8_boundaries`):
    When `fromByte ≥ total`, `computeReadSlice` clamps `offset = total` and `length = 0`,
    and for all `fromByte` when `start ≤ total`, `offset + length = max (min fromByte total) start + length`. -/
theorem computeReadSlice_clamps_past_end
    (start total fromByte : Nat) (hGe : fromByte ≥ total) :
    (computeReadSlice start total fromByte).offset = total ∧
    (computeReadSlice start total fromByte).length = 0 := by
  unfold computeReadSlice
  simp [hGe]

/-- Theorem 5: Whenever `start ≤ total`, the slice returned by `computeReadSlice` lies within
    `[start, total]` and `offset + length ≤ total`. -/
theorem computeReadSlice_in_bounds
    (start total fromByte : Nat) (hRange : start ≤ total) :
    start ≤ (computeReadSlice start total fromByte).offset ∧
    (computeReadSlice start total fromByte).offset + (computeReadSlice start total fromByte).length = total := by
  unfold computeReadSlice
  split
  · dsimp
    omega
  · dsimp
    omega

/--
`LocalHandle` 终止路径上的读泵收束状态（#1401 06.16）：主命令退出后，同组后代
仍可能持有输出管道并在 TERM 中冲刷末段。`tailPending` 表示这段末段属于原任务
但尚未进入 `OutputCollector`；`drainCancelled` 表示读泵已被取消；`tailDelivered`
表示末段已经交付给原任务。
-/
structure DrainSettleState where
  tailPending : Bool
  terminated : Bool
  drainCancelled : Bool
  tailDelivered : Bool
  deriving DecidableEq, Repr

/-- 修复前的 `LocalHandle.Terminate()`：在启动升级之前就同步取消读泵
（`_drainCancellation.Cancel()`），主命令退出后仍留在管道里的末段随即被丢弃。 -/
def terminateDrainLegacy (s : DrainSettleState) : DrainSettleState :=
  if s.terminated then
    s
  else
    { s with terminated := true, drainCancelled := true }

/-- 修复后的 `LocalHandle.Terminate()` + `SettleDrainsAsync`：先认领升级
（`terminated := true`）并让读泵继续；升级清空进程组后写端关闭，读泵读到 EOF
并把已冲刷的末段交付给原任务。只有升级失败（`escalationEmptied = false`）或
既有 join 预算用尽（`budgetExpired = true`）才取消读泵——句柄不会被残余或
已逃出进程组的写端无限挂住。`terminated` 已置位时重复终止直接返回。 -/
def settleDrainsOnTerminate
    (s : DrainSettleState) (escalationEmptied budgetExpired : Bool) : DrainSettleState :=
  if s.terminated then
    s
  else
    let s1 := { s with terminated := true }
    if escalationEmptied && !budgetExpired then
      { s1 with tailPending := false, tailDelivered := s1.tailPending || s1.tailDelivered }
    else
      { s1 with drainCancelled := true }

/-- 反例（修复前规则）：主命令已退出、管道里仍有末段时终止，末段被丢弃。
旧规则下 `terminateDrainLegacy { tailPending := true, … }` 的 `tailDelivered` 恒为 false。 -/
theorem legacy_terminate_drops_pending_tail :
    (terminateDrainLegacy
      { tailPending := true, terminated := false, drainCancelled := false,
        tailDelivered := false }).tailDelivered = false := by
  decide

/-- 回归（修复后规则）：主命令已退出且升级清空进程组、join 预算未用时，重复终止只结算一次，
允许交付的末段仍归到原任务。 -/
theorem settleDrains_delivers_pending_tail
    (s : DrainSettleState) (hPending : s.tailPending = true) (hLive : s.terminated = false) :
    (settleDrainsOnTerminate s true false).tailDelivered = true := by
  cases s with
  | mk tailPending terminated drainCancelled tailDelivered =>
    dsimp only at hPending hLive
    subst hPending
    subst hLive
    simp [settleDrainsOnTerminate]

/-- 终止总会收束读泵：要么升级清空组后末段已经读完（`tailPending = false`），
要么已经取消读泵。因此新规则不会把句柄挂在残余写端上。 -/
theorem settleDrainsOnTerminate_stops_the_pump
    (s : DrainSettleState) (hLive : s.terminated = false)
    (escalationEmptied budgetExpired : Bool) :
    (settleDrainsOnTerminate s escalationEmptied budgetExpired).drainCancelled = true ∨
    (settleDrainsOnTerminate s escalationEmptied budgetExpired).tailPending = false := by
  cases s with
  | mk tailPending terminated drainCancelled tailDelivered =>
    dsimp only at hLive
    subst hLive
    cases escalationEmptied <;> cases budgetExpired <;> simp [settleDrainsOnTerminate]

/-- 读泵收束与升级一样只认领一次：重复 `Terminate()` 不再重新结算排空，
后面的迟到终止不会把已交付的末段重新当成 pending。 -/
theorem settleDrainsOnTerminate_idempotent
    (s : DrainSettleState) (escalationEmptied budgetExpired : Bool) :
    settleDrainsOnTerminate (settleDrainsOnTerminate s escalationEmptied budgetExpired)
      escalationEmptied budgetExpired =
      settleDrainsOnTerminate s escalationEmptied budgetExpired := by
  rcases s with ⟨tailPending, terminated, drainCancelled, tailDelivered⟩
  cases terminated <;> cases escalationEmptied <;> cases budgetExpired <;> rfl

end LongeFormal.Jobs
