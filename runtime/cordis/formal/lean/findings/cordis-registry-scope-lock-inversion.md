# Cordis：Registry._gate / _stateGate 内读取 scope 状态与 scope 链锁内 publish 构成锁序倒置

状态：fixed（#1076）

## 缺陷

Cordis 核心三族锁存在相反的嵌套方向：

- **允许方向（边 1）**：`EffectScope.TryRunWhileHierarchyActive` 先按 root→leaf 取整条祖先链的
  `EffectScope._gate`，再在最内层执行 action；`Registry.PreparePublicationBatchCommit` 与
  `EffectScope.RegisterEffect` 的 `publish()`（`Context.Provide` → `Registry.Provide`）都在链锁内取
  `Registry._gate`。
- **倒置（边 2/3）**：`Registry.SetOwnedAsync` 与 `Registry.PrepareSatisfiedPluginsLocked` 在
  `lock (_gate)` 内求值 `handle.ParentScope.IsDisposed`，`PluginHandle.Activate` 在 `lock (_stateGate)`
  内读 `_parent.Scope.IsDisposed`；旧 `EffectScope.State` getter 自己 `lock (_gate)`。

死锁剧本：线程 A（`ctx.SetAsync` 更新服务）持 `Registry._gate`，等 candidate 父 scope P 的锁；
线程 B（P 子树 apply 完成走发布批次，或在 P 上注册 effect 并 publish 服务）持 root→P 链锁，
等 `Registry._gate`。互等，进程挂死。

## 反例（Lean）

`LongeFormal/Cordis/LockOrder.lean`：

- `legacy_table_has_inversion` / `legacy_inversions_all_violate`：修复前的「持有→获取」边表中，
  三条 scope 状态读取边违反键序（`decide`）。
- `legacy_two_thread_deadlock`：线程 A `{held = [registry], waiting = scope P}` 与线程 B
  `{held = [root, scope P], waiting = registry}` 在等待图中构成长度 2 的环；
  `legacy_threadA_undisciplined` 指出 A 正是被删除的倒置边。

## 修复

- 全局锁序规约成文：`EffectScope` 链锁（root→leaf）→ `Registry._gate` → `PluginHandle._stateGate`
  → 叶子锁（`src/Cordis/LockOrder.cs` XML doc、仓库根 `AGENTS.md`「Cordis 核心纪律」第 6 条）。
- `EffectScope._state` 改为 `volatile`，写入仍只在 `_gate` 内单调推进；`State`/`IsDisposed` 无锁读。
  `Registry._gate` 与 `_stateGate` 内因此不再取任何 scope 锁。旧实现读完即释放 scope 锁，读到的本就是快照，
  语义不变；需要与 unloading 原子互斥的注册仍走 `TryRunWhileHierarchyActive` 的锁链复核。
- DEBUG 构建持锁检测：`LockOrder.Enter` 以 `[ThreadStatic]` 持锁栈断言等级单调（重入与 scope 同族放行），
  `Registry`、`EffectScope`、`PluginHandle._stateGate` 的全部 `lock` 体首行登记；违例抛
  `InvalidOperationException`，单线程测试即可暴露倒置边。

## 回归

- Lean：`fixed_table_disciplined`（修复后边表全部严格递增）、`waitPath_key_lt`、`no_wait_cycle`
  （任意多个守规线程的等待图无环）、`fixed_table_no_wait_cycle`。
- xUnit：`tests/Cordis.Tests/LockOrderTests.cs`——DEBUG 检测器正反例、服务更新/挂起依赖激活在
  检测器下通过、`Registry_update_cannot_deadlock_against_a_held_scope_chain`（B 持 P 链锁并在锁内取
  `Registry._gate`，A 并发 `SetAsync`；旧实现互等超时，修复后两者完成）。

## C# 源码锚点

- `src/Cordis/EffectScope.cs`：`EffectScope.State`、`_state`、`TryRunWhileHierarchyActive`
- `src/Cordis/Registry.cs`：`SetOwnedAsync`、`PrepareSatisfiedPluginsLocked`、`PreparePublicationBatchCommit`
- `src/Cordis/PluginHandle.cs`：`Activate`、`PrepareReconcile`
- `src/Cordis/LockOrder.cs`：`LockRank`、`LockOrder.Enter`
