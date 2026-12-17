# durable-tasks 并发全量枚举/等待读各自重读（性能发现 sfind-6bcf955a / sfind-8a4b70de 剩余 I/O）

- 日期：2026-11-30
- 来源：代码扫描性能发现 `sfind-6bcf955a54c94917ab84aea922ef0263`、`sfind-8a4b70ded46c45f886ed18b7cb94b48f`
- 模型：`formal/lean/LongeFormal/DurableTasks/ScanCoalescing.lean`（新增）
- 状态：并发部分已修复（本分支）；空闲单调用方的逐条读取在现有 backend 契约下不可消除（见 §3）

## 1. 缺陷

`DurableTaskService.ListAsync` / `OutcomesAsync`、调度扫描与子任务读取各自调用 `DurableTaskStore.ReadAllAsync`，
并发时每个调用方各付一轮「列键 + 逐条安全打开 + SHA-256 + 解码」；同一 id 的多个 `WaitAsync` 每 120ms 各读一次。

## 2. 修复与回归定理

`ReadCoalescer.ReadAsync`：调用方只加入在其到达之后才开始的轮次（`assigned_round_starts_after_arrival`），
因此到达前已提交的写入一定可见（`prior_write_visible`）；在途轮次期间到达的一批请求共享紧随其后的一轮
（`overlapping_batch_shares_next_round`，连同在途轮次至多两轮——只对这一批重叠请求成立，持续到达者按批次轮转）。
被拒绝的「加入在途轮次」规则会漏掉到达前已提交的写入（`join_running_misses_prior_write`）。

取消：轮次不绑定调用方令牌，单个调用方取消只结束它自己的等待。失败：原样传给该轮全部调用方。
释放：先停止接收（之后的调用抛 `ObjectDisposedException`），在途与排队轮次照常完成；`DurableTaskStore.DisposeAsync` 等全部轮次结束才返回，
插件拆卸在其后才释放 domain，轮次不会在 domain/backend 释放后继续访问（唯一调用方已取消的孤儿轮次同样被等待）。

隔离：同轮结果对每个调用方复制列表，`DurableTaskRecord.Memos`（codec 解码为可变 `Dictionary`）冻结为每调用方独立的
`FrozenDictionary`；其余字段均为不可变值，tombstone 无集合字段。

## 3. 假设与鸿沟

- 调用方全部取消后轮次仍读完，且 `DurableTaskStore.DisposeAsync` 不取消轮次。drain 等待每个活跃键（任务全量枚举、
  tombstone 全量枚举、每个等待中的任务 id）的当前轮次加释放前已接收的至多一个下一轮，两轮串行；两轮的调用方都可能
  已全部取消，故每键至多两轮孤儿轮次，等待中的 id 无全局数量上限。全量枚举逐键串行 `ReadAsync`；JSON backend 的 10s
  只是取得进程内 writer-interval 信号量之后的 `.writer` lease 重试上限，信号量等待与持锁 I/O 无截止时间；其他 backend
  取决于自身读取契约。drain 等待所有已接收轮次完成，停机延迟取决于实际读取，无全局硬上界。调用方取消仍只结束其自身等待。
- 收益只在并发时出现：同一批（在一轮在途期间重叠到达的）N 个全量枚举或同 id 等待读，连同在途轮次至多 2 轮；
  首个调用方立即开轮、其后到达者进入下一轮，因此同 id 的 K 个等待者也是「至多 2 轮」而不是 1 轮，且各等待者
  按自己的 120ms 节拍循环，跨轮询周期没有固定上界。空闲单调用方的 I/O 不变。
- 本分支基于 main，main 的 `ScanAllAsync` 仍含 #1353 的终态 TTL 缓存；合并只改变「谁共享哪一轮」，
  每一轮的可见性等于 `ScanAllAsync` 本身。跨进程可见性的完整保证依赖 #1465（移除 TTL）先合入；
  集成测试以 `recordCacheTtlMs: 0` 验证合并本身。

## 4. C# 源码锚点

- `extensions/longe-plugin-durable-tasks/ReadCoalescer.cs`：`ReadAsync`、`RunAsync`。
- `extensions/longe-plugin-durable-tasks/DurableTaskStore.cs`：`ReadAllAsync`、`ReadAllTombstonesAsync`、`ReadForWaitAsync`。

## 5. 测试

- `tests/Longe.PluginExtensions.Tests/DurableTasksReadCoalescerTests.cs`：`Arrivals_during_a_round_join_the_next_round_never_the_running_one`、
  `Distinct_keys_never_share_a_round`、`Failure_reaches_every_caller_of_that_round_and_no_other`、
  `Caller_cancellation_ends_only_its_own_wait`、`Dispose_stops_accepting_and_waits_for_running_and_queued_rounds`、
  `Dispose_waits_for_rounds_whose_callers_all_cancelled`、
  `List_arriving_during_a_scan_joins_the_next_round_and_sees_prior_writes`（rewrite/delete/recreate/error）、
  `Host_teardown_waits_for_orphaned_and_queued_scan_rounds_before_releasing_storage`、`Coalesced_callers_receive_isolated_memos`。
  集成测试的「外部写者」是同进程内不经本宿主 hub 的独立 backend 实例，不是真实的跨 OS 进程。
