# durable-tasks 卸载顺序：租约与存储释放在依赖插件拆卸之前（#994）

关联：#994（本报告）、#653（jobs-durable 计划的 Task 0）。

## 发现

修复前（733b7bb9b）`DurableTasksPlugin.Apply` 的注册顺序是：

1. `context.Provide`×4（IDurableTasks/IDurableTaskRegistry/registry/scheduler，L98–102）；
2. `context.Inject`（ISessionDurableAdmission 子作用域，L105–107）；
3. `context.Effect`（scheduler/store dispose，L110–115）；
4. `scheduler.Start()`（L117）。

`Provide` 本身也是挂在 scope 上的 disposer（`Context.Provide` L253 起经
`Scope.RegisterEffect(() => registration.DisposeAsync())`）。`EffectScope.DisposeCoreAsync`
（`src/Cordis/EffectScope.cs` L704 起）的回收顺序是：先逆序回收子作用域
（L762–766），再逆序执行自身 disposer（L797 起）。所以修复前卸载时，自身
disposer 里 `Effect` 最先执行：`scheduler.DisposeAsync()`（L1127 起）排空在飞执行、
于 L1171 释放 `scheduler.lock` 内核租约，再关 tombstones/tasks 存储。之后
`Provide` 才回收——`Registry.RemoveRegistrationAsync`（L749 起）此时才移除服务、
停用依赖插件并等待其清理（L817 `ConvergeAsync`）。

后果有两条：

- 依赖插件（webhook-durable、jobs-durable）的 disposer 里调用 `IDurableTasks`，
  碰到的是已关闭的存储（`StorageDomain` 各路径 `ThrowIfDisposed` →
  `ObjectDisposedException`）；
- 多个宿主共用同一 home 时，租约在依赖插件拆完之前就被释放，另一个宿主能在
  这个窗口里拿到主调度。

注意：整树（root Context）回收复演不出这个缺陷——root 按子 scope 逆序回收，
后挂载的依赖插件先于 durable-tasks scope 被回收，其 disposer 看到的永远是
「一切就绪」。缺陷路径是「durable-tasks 单独卸载（如 HMR）→ 服务移除 → 激活图
停用依赖插件」，测试必须只卸载插件句柄并以 `[Inject(typeof(IDurableTasks))]`
的依赖插件复现。

## 修复

把释放 scheduler 与存储的 `Effect` 注册到 `Provide`/`Inject` 之前
（L102–105），`Provide`×4 在 L109–113，`Inject` 在 L116–120，`scheduler.Start()`
留在最后（L121）。LIFO 下回收顺序变为：先回收 admission 子作用域，再移除
服务、等依赖插件拆完，最后才排空调度器、释放租约、关闭存储。

## 回归证据

测试（`tests/Longe.PluginExtensions.Tests/DurableTasksTests.cs`，均修复前 RED、
修复后 GREEN）：

- `Dependent_disposer_can_call_IDurableTasks`：依赖插件 disposer 里对活跃任务
  调 `AbortAsync`（CAS 写路径触存储）；修复前抛 `ObjectDisposedException`
  （StorageDomain 已关闭），修复后成功。
- `Dependent_disposer_cannot_acquire_scheduler_lease`：依赖插件拆卸期间尝试夺取
  同 home 的 `scheduler.lock`；修复前取得到（租约已释放），修复后
  `LocalPathLeaseException`。
- `Second_host_stays_passive_during_unload_window_then_takes_over`：第二宿主
  （独立 Context、同 home、LeaseRetryMs=100）在卸载窗口内（依赖插件 disposer
  被闸门阻塞）保持 passive，放行并完成卸载后才接管主调度；修复前窗口内即转正。

形式化（`LongeFormal/DurableTasks/UnloadOrder.lean`）：

- 修复前反例：`#eval reclaimTrace orderBefore`（四次拆卸全部观察到
  releasedState）+ `before_dependent_teardown_unhealthy`（decide）。
- 回归定理：`dependent_teardown_healthy_iff_resource_first`——对任意自身
  disposer 注册序，依赖插件拆卸时观察到「存储开着且租约仍被持有」当且仅当
  resourceDispose 注册在所有 provideService 之前；`resource_registered_first_iff`
  给出「resourceDispose 前缀 ++ provideService 后缀」的注册序刻画。
- 第二宿主：`second_host_cannot_acquire_during_dependent_teardown`——主定理的
  直接推论，修复位置下依赖插件拆卸期间另一宿主拿不到租约。
- 修复后实例：`after_dependent_teardown_healthy`（decide）。

## C# 锚点

- `extensions/longe-plugin-durable-tasks/DurableTasksPlugin.cs` `Apply`
  （Effect/Provide/Inject 注册顺序；修复前锚 733b7bb9b L98–117）。
- `src/Cordis/EffectScope.cs` `DisposeCoreAsync`（L704 起；子作用域逆序回收
  L762–766、自身 disposer 逆序执行 L797 起——LIFO 实现点）。
- `src/Cordis/Context.cs` `Provide`（L253 起——Provide 即 scope disposer）。
- `src/Cordis/Registry.cs` `RemoveRegistrationAsync`（L749 起）与
  `ConvergeAsync`（L817——服务移除驱动依赖插件停用并等待清理）。
- `extensions/longe-plugin-durable-tasks/DurableTaskScheduler.cs` `DisposeAsync`
  （L1127 起；L1171 释放内核租约）。
- `src/Longe.LocalStorage/OwnerOnlyPath.cs` `OpenExclusiveLease`（L1747 起——
  内核锁，活持有者不失租）。

## 状态

已修复（#994）。模型：`LongeFormal/DurableTasks/UnloadOrder.lean`；
锚点：`anchors/DurableTasks/UnloadOrder.yaml`。
