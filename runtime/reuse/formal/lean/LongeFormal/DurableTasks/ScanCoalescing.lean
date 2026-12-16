/-
# DurableTasks ScanCoalescing — 全量枚举/等待读的请求合并

性能发现 sfind-6bcf955a54c94917ab84aea922ef0263 / sfind-8a4b70ded46c45f886ed18b7cb94b48f 的剩余 I/O：
并发的列表/终态查询、调度扫描与同 id 等待各自发起一轮完整读取。

## 1. Corresponding C# Files & Member Anchors
- `extensions/longe-plugin-durable-tasks/ReadCoalescer.cs`：`ReadAsync`——无在途轮次立即开新轮（`assignStart none`），
  有在途轮次则排入其后的下一轮（`assignStart (some _)`），绝不加入已开始的轮次；`RunAsync` 在本轮结束后才启动下一轮。
- `extensions/longe-plugin-durable-tasks/DurableTaskStore.cs`：`ReadAllAsync` / `ReadAllTombstonesAsync` / `ReadForWaitAsync`。
- `extensions/longe-plugin-durable-tasks/DurableTaskService.cs`：`WaitAsync`。

## 2. Modeling Assumptions
- 时刻为自然数；一轮读取在其开始时刻之后发起，介质读取看到开始时刻之前已提交的全部写入（读取路径本身不变）。
- 下一轮开始时刻不早于在途轮次结束时刻。

## 3. What Is Abstracted Away
- 取消、失败、释放的传播（由 C# 单元测试覆盖）；轮次内多键读取的非原子性（与不合并时相同）。
-/
namespace LongeFormal.DurableTasks.ScanCoalescing

/-- 调用方在时刻 `a` 到达；`running = some (s, e)` 为在途轮次的开始/结束时刻。返回所加入轮次的开始时刻。 -/
def assignStart (running : Option (Nat × Nat)) (a : Nat) : Nat :=
  match running with
  | none => a
  | some (_, e) => max a e

/-- **到达后才开始**：任何调用方加入的轮次都不早于它的到达时刻。 -/
theorem assigned_round_starts_after_arrival (running : Option (Nat × Nat)) (a : Nat) :
    a ≤ assignStart running a := by
  cases running with
  | none => exact Nat.le_refl a
  | some p => exact Nat.le_max_left a p.2

/-- **不漏写**：到达前已提交（时刻 `w < a`）的写入一定早于所加入轮次的开始，因而被该轮读到。 -/
theorem prior_write_visible (running : Option (Nat × Nat)) (a w : Nat) (hw : w < a) :
    w < assignStart running a :=
  Nat.lt_of_lt_of_le hw (assigned_round_starts_after_arrival running a)

/-- **一批重叠请求共享一轮**：在途轮次 `[s, e)` 期间到达的调用方都加入开始于 `e` 的同一轮；连同在途轮次至多两轮。 -/
theorem overlapping_batch_shares_next_round (s e a : Nat) (ha : a < e) :
    assignStart (some (s, e)) a = e :=
  Nat.max_eq_right (Nat.le_of_lt ha)

/-- 加入已开始轮次的规则（被拒绝）。 -/
def joinRunningStart (running : Option (Nat × Nat)) (a : Nat) : Nat :=
  match running with
  | none => a
  | some (s, _) => s

/-- **反例**：轮次在 t=1 开始，另一进程在 t=2 提交写入，调用方 t=3 到达——加入在途轮次会漏掉到达前已提交的写入。 -/
theorem join_running_misses_prior_write :
    ¬ (2 < joinRunningStart (some (1, 5)) 3) ∧ 2 < assignStart (some (1, 5)) 3 := by decide

end LongeFormal.DurableTasks.ScanCoalescing
