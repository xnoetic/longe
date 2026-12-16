# DT-006 「completing 拒绝新子任务登记」的父状态检查非原子——旧读通过、提交时父已 completing/terminal

> **状态：fixed（提交 fe51e96a，测试 `Child_create_racing_parent_settle_rolls_back`）**

- **严重度**：中低。破坏 `Parent_waits_children`/`Completing_rejects_new_child_registration`
  钉住的契约：completing 之后登记的子任务存在，父却可能已按空子集结算——
  产生「父已 terminal 但仍有活跃子任务」的孤儿。
- **Lean**：`LongeFormal/DurableTasks/Idempotency.lean`
  - `late_child_under_completing`、`late_child_after_terminal`（合法迹上的可达性），
    对照 `fresh_read_blocks_late_child`（提交时重读则不可达——证明缺陷在 TOCTOU）。

## 缺陷位置与机制

`extensions/longe-plugin-durable-tasks/DurableTaskService.cs` `CreateAsync`
（行 57-75）：

```csharp
if (options.ParentId is { } parentId)
{
    parent = await _backend.GetAsync(id(p)) ...            // read 1：父状态
    if (parent?.Value.State is DurableTaskStateKind.Completing
        or DurableTaskStateKind.Terminal) → 拒绝
}
...
await _backend.CreateAsync(record, ...)                    // write：child 创建
```

读父状态与子任务创建之间隔着完整的一次存储往返，**没有 CAS 关联**：子记录的
etag/Revision 与父记录完全独立。父侧 `AdjudicateCompletingAsync`（Scheduler
行 528-547）读「当下」子任务集 → 全部终态才结算——它自己没问题；但子任务
的**登记决策**基于旧读：

交错时间线（`late_child_after_terminal`）：

1. 父 running；子侧 `CreateAsync` 读父 → running → guard 通过。
2. 父完成收尾 → `EnterCompleting` CAS（此时无子任务记录）。
3. `AdjudicateCompletingAsync` 读子集 → 空 → `Settle(completed)` → 父 terminal。
4. 子侧 `CreateAsync` 落盘 → **父已 terminal 的活跃子任务存在**。

`Completing_rejects_new_child_registration` 只测了 transition 之后的登记，
不覆盖窗口内并发。

## Lean 反例

```
legalTrace s0 [.enterCompleting, .settle, .childCreate "running"] = true
run    s0 [...] = { parent := "terminal", child := true }
```

`childCreate "running"` 的 guard 作用于第 0 步的真实读数（`running ∈ seen`），
但提交落在 settle 之后。同一 trace 在「提交时重读父状态」的模型里不合法
（`legalTraceFresh = false`）。

## 建议修复

- 廉价兜底：`AdjudicateCompletingAsync` 在结算前对「最后读到的子集为空」再多一次
  查询-或-延迟一拍，缩小但不消除窗口；
- 根治：子任务登记的「父非 completing/terminal」断言须与父结算的「子集为空」断言
  落在同一个原子单元（如父记录 etag 上的条件写，或子记录创建携带父 etag/Revision
  见证）。当前两段各自 CAS，任何关联断言都无法线性化。
