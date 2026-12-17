/-
# DurableTasks TimedWait — waiting{time} 一轮 flight 的检查点提交协议

## 1. Corresponding C# Files & Member Anchors
- `extensions/longe-plugin-durable-tasks/DurableTaskRunContext.cs`
  - `CommitSleepAsync`（160–201 行）：`SleepUntilAsync` 把 wakeAt 并入**本轮开始时持久化的**
    检查点（170–186 行合并进 `current` body），随后经 `CommitAsync` 提交 waiting{time}（193–197 行）。
  - `CommitAsync` 的认领栅栏（68–74 行）：`record.Claim is null || record.Claim.Generation != Generation`
    ⟹ `DurableTaskConflictException`——claim 世代栅栏先于 CAS 写（84–97 行）。
  - `ApplyWaiting`（249–272 行）：waiting{time} 检查点必须带 wakeAt 依据，
    否则 `waiting{time} checkpoint lacks a 'wakeAt' basis`（`task/no-progress`）。
- `extensions/longe-plugin-durable-tasks/DurableTaskEngine.cs`
  - `EnterWaiting`（56–68 行）：进入 waiting 即 `Claim = null`——认领在睡眠提交落盘时被释放。
- `extensions/longe-plugin-durable-tasks/DurableTaskScheduler.cs`
  - `RunFlightAsync` 的 claim fence（727–731 行）：flight 不再是记录的认领世代时直接放弃本轮。

## 2. Modeling Assumptions
- 一轮 flight = 调度器认领（claim 有效）→ 定义读持久化检查点、算出下一 body 与 wakeAt
  （分别由参数化函数 `f` / `g` 给出）→ 提交路径落盘。持久化检查点的 body 抽象为一个计数
  （`persisted : Nat`），wakeAt 抽象为 `Option Nat`；本模块不关心 body 的具体字段。
- 「旧写法」一轮 = 先 `SleepUntilAsync(wake)` 再返回 `Waiting(next)`：
  `commitSleep` 立即把 wakeAt 并入持久化检查点提交并释放认领（claimValid := false），
  随后返回值的提交 `commitReturn` 撞上认领栅栏 → conflict → 介质不变（返回值被丢弃）。
- 「新写法」一轮 = 直接返回 `Waiting(next, wakeAt = some wake)`：`commitReturn` 在认领有效时
  CAS 落盘 next 与 wakeAt。
- 认领在下一轮 flight 开始时恢复（`reclaim`）；等待期间没有别的写入者（owner 语义由
  durable-tasks 的其他模型覆盖）。

## 3. What Is Abstracted Away
- CAS 的 etag 细节、AbortRequested 栅栏、迁移/hold 路径、时钟墙钟值（wakeAt 用 Nat）。
- Waiting 的 children/signal 变体（本模块只建模 waiting{time}）。
- 提交失败重试（CAS race）：与 claim 栅栏正交。
-/

namespace LongeFormal.DurableTasks.TimedWait

/-- 运行时一轮 flight 的投影：持久化检查点（计数 + wakeAt 依据）与本 flight 认领是否有效。 -/
structure RtState where
  persisted : Nat
  wakeAt : Option Nat
  claimValid : Bool
  deriving Repr, DecidableEq

/-- 下一轮 flight 开始：调度器重新认领，claim 恢复有效。 -/
def reclaim (s : RtState) : RtState :=
  { s with claimValid := true }

/-- `SleepUntilAsync` 的提交（`CommitSleepAsync` + `EnterWaiting`）：
    wakeAt 并入本轮开始时的持久化检查点提交 waiting{time}，认领随之释放。 -/
def commitSleep (s : RtState) (wake : Nat) : RtState :=
  { persisted := s.persisted, wakeAt := some wake, claimValid := false }

/-- 定义返回的 `Waiting(next, wake)` 的提交路径（`CommitAsync`）：认领栅栏先于 CAS 写——
    认领有效才落盘 next 与 wake；认领失效则介质不变（返回值被丢弃）。 -/
def commitReturn (s : RtState) (next : Nat) (wake : Option Nat) : RtState :=
  if s.claimValid then
    { persisted := next, wakeAt := wake, claimValid := false }
  else
    s

/-- 旧写法一轮（先 `SleepUntilAsync` 再返回 `Waiting(next)`），
    body 步进与 wakeAt 计算分别由 `f` / `g` 参数化。 -/
def legacyRound (f g : Nat → Nat) (s : RtState) : RtState :=
  commitReturn (commitSleep (reclaim s) (g s.persisted)) (f s.persisted) none

/-- 新写法一轮（直接返回 `Waiting(next, wakeAt = some wake)`）。 -/
def fixedRound (f g : Nat → Nat) (s : RtState) : RtState :=
  commitReturn (reclaim s) (f s.persisted) (some (g s.persisted))

/-- 认领失效时返回值的提交被栅栏拦下：介质不变（`CommitAsync` 68–74 行的 conflict 路径）。 -/
theorem commitReturn_fenced (s : RtState) (next : Nat) (wake : Option Nat)
    (h : s.claimValid = false) : commitReturn s next wake = s := by
  simp [commitReturn, h]

/-- 认领有效时返回值的提交落盘：持久化 body 恰为返回的 next。 -/
theorem commitReturn_commits (s : RtState) (next : Nat) (wake : Option Nat)
    (h : s.claimValid = true) :
    commitReturn s next wake = { persisted := next, wakeAt := wake, claimValid := false } := by
  simp [commitReturn, h]

/-- `SleepUntilAsync` 不改变持久化计数（只并入 wakeAt）。 -/
theorem commitSleep_keeps_count (s : RtState) (wake : Nat) :
    (commitSleep s wake).persisted = s.persisted := rfl

/-- `SleepUntilAsync` 提交后认领被释放（`EnterWaiting` 的 `Claim = null`）。 -/
theorem commitSleep_clears_claim (s : RtState) (wake : Nat) :
    (commitSleep s wake).claimValid = false := rfl

/-- `SleepUntilAsync` 落盘的检查点带 wakeAt 依据。 -/
theorem commitSleep_writes_wakeAt (s : RtState) (wake : Nat) :
    (commitSleep s wake).wakeAt = some wake := rfl

/-- **旧写法**：一轮之后持久化的计数等于本轮开始时的值——返回的 `Waiting(next)` 没有落盘。 -/
theorem legacyRound_persisted_unchanged (f g : Nat → Nat) (s : RtState) :
    (legacyRound f g s).persisted = s.persisted := rfl

/-- **旧写法**：只要步进函数真的前进，返回的 next 就没有落盘（被 claim 栅栏丢弃）。 -/
theorem legacyRound_returned_dropped (f g : Nat → Nat) (s : RtState)
    (h : f s.persisted ≠ s.persisted) :
    (legacyRound f g s).persisted ≠ f s.persisted := by
  rw [legacyRound_persisted_unchanged]
  exact fun hh => h hh.symm

/-- **新写法**：一轮之后持久化的 body 恰为返回的 next。 -/
theorem fixedRound_persists_returned (f g : Nat → Nat) (s : RtState) :
    (fixedRound f g s).persisted = f s.persisted := rfl

/-- 旧写法落盘的 waiting{time} 检查点带 wakeAt 依据。 -/
theorem legacyRound_wakeAt_persisted (f g : Nat → Nat) (s : RtState) :
    (legacyRound f g s).wakeAt = some (g s.persisted) := rfl

/-- 新写法落盘的 waiting{time} 检查点带 wakeAt 依据。 -/
theorem fixedRound_wakeAt_persisted (f g : Nat → Nat) (s : RtState) :
    (fixedRound f g s).wakeAt = some (g s.persisted) := rfl

/-- 两种写法落盘的 waiting{time} 检查点都有 wakeAt——`lacks a 'wakeAt' basis` 不出现（旧写法）。 -/
theorem legacyRound_wakeAt_present (f g : Nat → Nat) (s : RtState) :
    (legacyRound f g s).wakeAt.isSome = true := rfl

/-- 两种写法落盘的 waiting{time} 检查点都有 wakeAt——`lacks a 'wakeAt' basis` 不出现（新写法）。 -/
theorem fixedRound_wakeAt_present (f g : Nat → Nat) (s : RtState) :
    (fixedRound f g s).wakeAt.isSome = true := rfl

/-- k 轮迭代。 -/
def flights (round : RtState → RtState) : Nat → RtState → RtState
  | 0, s => s
  | k + 1, s => flights round k (round s)

/-- **旧写法迭代 k 轮后持久化计数恒为初值**：退避/轮次等一切由计数驱动的进展全部停摆。 -/
theorem legacyFlights_persisted (f g : Nat → Nat) (s : RtState) :
    ∀ k, (flights (legacyRound f g) k s).persisted = s.persisted := by
  intro k
  induction k generalizing s with
  | zero => rfl
  | succ k ih =>
      simp only [flights]
      rw [ih (legacyRound f g s), legacyRound_persisted_unchanged]

/-- **新写法迭代 k 轮后持久化计数 = 初值 + k**（计数步进 `f = (· + 1)` 的特化）。 -/
theorem fixedFlights_succ_count (g : Nat → Nat) (s : RtState) :
    ∀ k, (flights (fixedRound (· + 1) g) k s).persisted = s.persisted + k := by
  intro k
  induction k generalizing s with
  | zero => rfl
  | succ k ih =>
      simp only [flights]
      rw [ih (fixedRound (· + 1) g s), fixedRound_persists_returned]
      omega

end LongeFormal.DurableTasks.TimedWait
