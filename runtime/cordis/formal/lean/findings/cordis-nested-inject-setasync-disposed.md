# Finding: 父插件与嵌套 `Inject` 子作用域注入同一服务时，`SetAsync` 更新该服务触发 `ObjectDisposedException`（#1002）

- **状态**：已修复
- **关联 Issue**：#1002
- **形式化模型**：`formal/lean/LongeFormal/Cordis/Activation.lean`
- **C# 源码锚点**：
  - `src/Cordis/Registry.cs`：`SetOwnedAsync`、`PrepareSatisfiedPluginsLocked`、`HasAncestorScope`
  - `src/Cordis/PluginHandle.cs`：`Activate`、`ApplySafely`、`ReconcileAsync`

## 1. 缺陷根因

当父插件 `P`（声明 `Inject = [S]`）在激活期内通过 `ctx.Inject([S, ...], ...)` 或 `ctx.Plugin(...)`（或经 `ctx.Fork()` 子作用域）挂载同样依赖服务 `S` 的子插件 `C` 时：

1. `P` 与 `C` 同时处于 `Registry._active`（或 `_failed`）集合中，且 `handle.Inject.Contains(S)` 均为 `true`。
2. 调用 `SetAsync<S>(newValue)` 时，修复前的 `Registry.SetOwnedAsync` 对 `_active.Concat(_failed)` 中所有 `Inject.Contains(S)` 的 handle 无差别发起 `PrepareReconcile(active: true, restart: true)`，并在 `ConvergeAsync` 中并发等待 `P` 与 `C` 重启。
3. `P` 重启时先卸载其旧 activation scope（即 `C._parent.Scope`），将其状态置为 `Unloading`（`IsDisposed == true`）并按 LIFO 触发 `C.DisposeAsync()`；与此同时，`C` 的 `ReconcileAsync(restart: true)` 在停用旧 activation 后尝试在同一 `C` handle 上重新调用 `Activate` → `ApplySafely` → `_parent.Fork(...)`。
4. 由于 `C._parent.Scope` 已处于卸载状态，`_parent.Fork(...)` 内的 `Scope.TryAddChild` 返回 `false` 并抛出 `ObjectDisposedException: Cannot access a disposed object. Object name: 'Cordis.Context'`，被包装为 `PluginApplyException` 导致 `SetAsync<S>` 的 `ConvergeAsync` 抛出 `AggregateException`（"Service '...' failed to converge after update."）。

## 2. 最小反例（Lean 4）

在 `formal/lean/LongeFormal/Cordis/Activation.lean` 中：

- `issue1002_counterexample_nested_inject_throws_disposed`：父 fiber `1`（`parentScope = 0, activationScope = some 10, inject = [1]`）与子 fiber `2`（`parentScope = 10, activationScope = some 20, inject = [1, 2]`）同时处于运行态；更新服务 `1` 时，修复前 `setOwnedCandidatesBuggy` 同时调度 `[1, 2]`，子 fiber `2` 因父激活作用域 `10` 卸载而落入 `.objectDisposedOnParentFork`。

## 3. 修复与回归定理

1. **`Registry.SetOwnedAsync` 祖先去重**：收集本次将重启的候选 handle 的 `ActivationScope` 集合 `restartingScopes`；若某候选 handle 的 `ParentScope`（沿 `RuntimeParent` 向上）落入 `restartingScopes`（或 `ParentScope.IsDisposed` 已为真），则跳过直接重启该子 handle——父插件重启会先完整回收旧 activation scope 下的子插件，再在新 activation scope 中重新执行父插件 `ApplyAsync` 挂载新子插件。
2. **`PluginHandle` 父作用域生命周期守卫**：`Activate` 与 `ReconcileAsync` 在 `_parent.Scope.IsDisposed` 为真时不再启动新激活；若 `ApplySafely` 在进入后、`_parent.Fork` 尚未生成子 scope 前与父 scope 卸载竞态撞上 `ObjectDisposedException`（`Cordis.Context`），按预期取消（`expectedCancellation = true`）安静收敛，不误报为 `PluginApplyException`。
3. **回归定理**：
   - `issue1002_fixed_converges_without_disposed`
   - `setOwnedRestartTargetsFixed_excludes_descendants`
   - `simulateScheduledRestart_guarded_never_throws_disposed`

## 2026-10-26 成员锚点补齐（#1002 / #1028 / #1032）

新增独立 `Cordis.PluginHandle.Activate`、`ReconcileAsync`、`ApplySafely` 成员锚点，
将 `simulateScheduledRestart_guarded_never_throws_disposed` 从 Registry 的间接认领
移到三处实际保护成员；三元哈希由源码同步器生成。

布尔 `guardParentDisposed` 将入口提前跳过、清理后跳过、Fork 阶段 exact Context
`ObjectDisposedException` 且 handle/parent 已退休的预期取消分类合并为 `.ok`。
它只证明该类父退休失败不作为插件 apply 故障传播，不证明 Fork 内绝不抛出异常，
不吞任意插件异常。假定清理成功，desired-generation 调度、清理失败及完成活性
仍由运行时测试负责。本次未改生产代码。
