# NV-010 Approve/Pause/Cancel 先写回执再写状态：状态写失败后回执已成功，重放永远补不上动作

> **状态：fixed（`src/Longe.Novel.Production.Local/NovelProductionService.StateTransactions.cs` + 三个方法体替换，测试 `NovelBatchStateActionTests`）**

- **严重度**：高。`PauseBatchAsync`/`CancelBatchAsync` 在“回执已写、状态未写”窗口崩溃时，同一 requestId 重放
  会直接返回旧状态（仍 Running），后续也不会完成 durable abort，旧执行世代可能继续跑并计费。
- **Lean**：`LongeFormal/Novel/StateTransitionAtomicity.lean`
  - 反例：`split_write_loses_action`（回执成功、状态未应用）
  - 回归：`atomic_write_keeps_both`、`failed_transaction_leaves_nothing`、
    `replay_never_rewrites_state`、`conflict_never_rewrites_state`、
    `replay_aborts_always_frozen`、`replay_targets_independent_of_current`、
    `abort_never_targets_new_generation`

## 缺陷机制（修复前）

三个方法都是：`RecordOperationAsync(...)` → `SetStateAsync(...)`（两次独立 `AppendRecordsAsync`）。
第二次 I/O 失败时：
1. 回执已在盘上，`FindOperationAsync` 命中，重放直接 `return batch`（旧状态）；
2. 状态从未推进，durable abort 也没做（旧实现 abort 还在事务之前）；
3. 于是“暂停/取消”永久失效，且重试被当成幂等成功。

## 修复

新增 partial helper（`NovelProductionService.StateTransactions.cs`）：

- `ApplyStateOperationAsync`：把 **回执 + `batch-state` CAS 放进同一个 core 事务**；回执写进既有的
  `production.operation` 记录（不新增第二个 requestId 命名空间），并冻结动作发生时的任务 id 清单。事务冲突时不重试、不接管新一代：
  同 requestId 同载荷 → 只返回原回执；异载荷 → `novel/request-conflict`；
  状态与并发赢家不一致 → `novel/invalid-state`/`novel/stale-revision`，绝不覆盖新世代。
- `ApplyPendingAbortsAsync(taskIds, …)`：状态 fence 持久之后，只对**回执冻结的**任务补 abort；
  成功路径与重放路径共用，因此“回执+状态已提交、abort 未做”的崩溃可被同 requestId 重试补齐。
  重放**始终**补发这份冻结清单（不因批次已被 Resume 推进就降级成空列表）——旧动作只清理
  它当时冻结的那批任务，新世代任务不在清单里，因此不会被误杀；模型与实现现在一致。
- **不再新增第二个 requestId 命名空间**：回执写进既有 `production.operation` 的同一 RecordId，
  保留通用 `RequestId/Operation/Fingerprint/TaskId(=null)` 字段并追加 `TaskIds`（冻结清单）。
  Start/Resume 的 `FindOperation` 读同一记录时会看到占用（同 kind CreateOnly 保证跨类并发只有一个赢家）；
  helper 自己读取时先校验 `Operation` 与指纹，只对匹配的状态动作解析冻结清单，
  通用回执（无 `TaskIds`）按“不是本动作”拒绝，不做迁移。
- **exact 状态绑定（含 ABA）**：三个入口先 `ReadStateForActionAsync` 读一次权威 batch-state 记录，
  把 `ObservedState(Record, State, Revision)` 一直带到 helper；helper **不再自己重取修订**，
  而是用入口那一次的 `record.Revision` 做 CAS。只比较枚举挡不住
  `Running A → Pause → Resume B → Running B`（枚举仍是 Running，但修订已 +2）：
  现在旧 Cancel/Pause 的 CAS 必然失败（`novel/stale-revision`），不会拿 B 的修订去取消/暂停 B。
  入口与物化之间若状态枚举明显不同，`RequireObservedState` 先快速拒绝。
- **Proposed 首写只创建**：状态记录缺失时写 `CreateOnly: true`，不再出现“期望修订为空 + 非 only-create”的盲写，
  并发首写只有一个赢家。
- Approve/Pause/Cancel 三个方法只换成“查回执 → 单事务 → 用冻结清单收尾”，不动
  Start/Resume/Resolve 与任务创建恢复逻辑；本 feature 未发布，因此不迁移旧格式回执、
  也不在重放时补写状态。

## 证据

- 故障注入单测（`NovelBatchStateActionTests`，自带 store 包装器，不改 worker11 的测试基建）：
  ① 组合事务整体失败一次 → 回执与状态都未写，重试同 requestId 重新执行并同时落地；
  ② Pause 成功后作者 Resume（新世代 B）→ 重放旧 Pause：状态仍 Running、**不** abort B；
  ③ Cancel 重放只重复 abort 冻结的旧任务 id；④ Start→Pause 与 Pause→Start 同 requestId 均
  `novel/request-conflict`；⑤ 并发 Pause/Cancel 用同一个 requestId 时只有一个赢家（回执唯一、
  状态只迁移一次）；⑥ 确定性 ABA：入口读到 A 之后插入 Pause+Resume B，旧的
  Cancel/Pause 立即冲突、不动 B、不 abort B；随后新 requestId 对 B 正常工作。
- 既有 79 项批次测试保持全绿（共 83 项）；Lean strict anchors PASS。

## 补充：冻结任务在 durable store 里不存在（验证缺口，生产代码无缺陷）

> **状态：verified（生产代码未改动；补齐测试替身契约、回归用例与形式化模型）**

- **场景**：冻结清单取自动作发生时批次的 batch-task 记录（active + 各次 resume claim），可以含 durable
  store 里不存在的 id。典型是 Resume 崩溃窗：claim、`Paused→Running`、active 换代与回执已同事务落盘，
  durable `CreateAsync` 失败或进程退出，任务没建出来；终态任务超过留存窗口被回收也是同一情形。
  `IDurableTasks.AbortAsync`（`src/Longe.DurableTasks/IDurableTasks.cs`）契约对不存在的记录抛
  `KeyNotFoundException`，实现见 `extensions/longe-plugin-durable-tasks/DurableTaskService.cs` 的 `AbortAsync`。
- **生产代码（正确）**：`ApplyPendingAbortsAsync`（`src/Longe.Novel.Production.Local/NovelProductionService.StateTransactions.cs`）
  逐个 abort 冻结 id，只 `catch (KeyNotFoundException)` 并继续下一个，其它异常照常上抛。状态 fence 在任何 abort
  之前已持久，`NovelBatchEngine` 只推进 `Running` 批次，所以缺失的任务没有需要阻止的执行世代。
- **缺口**：测试替身 `RecordingDurableTasks.AbortAsync`（`tests/Longe.Novel.Production.Tests/DurableTaskHarness.cs`）
  只记录调用、对未知 id 从不抛异常，与契约不一致：删掉生产代码里的 catch，没有任何测试失败；Lean 也没有建模这条规则。
- **修复前规则的反例**（`LongeFormal/Novel/StateTransitionAtomicity.lean`，没有 catch 的 `strictAbortTail`）：
  - `strict_missing_task_fails_after_fence`：崩溃窗形状（任务 0 存在，冻结清单 `[1, 1]` 里的任务 1 从未创建）。
    回执与状态已经提交，动作却报失败，第二个冻结 id 也没有处理；只要任务仍不存在，同 requestId 重放会在同一个 id 上再次失败。
  - `strict_missing_task_skips_later_frozen`：缺失 id 之后的冻结任务即使仍存在也收不到 abort（只完成一半）。
  - `strict_outcome_depends_on_presence`：同一回执、没有 I/O 故障，只因任务是否存在，动作对外结果就不同。
  - `strict_any_missing_frozen_task_fails_action`：一般化。冻结清单里只要有一个缺失 id（例如更早世代的终态任务已被回收），
    每次 Pause/Cancel 都会在 fence 提交之后向调用方报失败。
- **现行规则的定理**（`skippingAbortTail`）：
  - `missing_tasks_do_not_change_action_outcome`：两个 store 只在“哪些任务存在”上不同，动作结果完全一致。
  - `missing_tasks_never_fail_action`：没有其它 I/O 故障时，动作报告成功、fence 已提交，冻结清单里每个 id 都发了 abort。
  - `missing_task_aborts_only_frozen`、`missing_task_aborts_never_target_new_generation`：只 abort 冻结 id，新世代任务不受影响。
  - `only_transport_failure_fails_action`：catch 只针对“任务不存在”，其它异常仍让动作失败，调用方可用同一 requestId 重试。
  - `crash_window_action_commits_and_skips_missing`：C# 回归用例的形状。
- **回归用例**（`tests/Longe.Novel.Production.Tests/NovelBatchTests.cs`）：
  `Batch_PauseAfterResumeClaimWithoutDurableTask_CommitsAndSkipsMissingAbort`、
  `Batch_CancelAfterResumeClaimWithoutDurableTask_CommitsAndSkipsMissingAbort`。替身改为先照常记录调用，
  再对不存在的 id 以 `KeyNotFoundException` 失败；用例断言动作成功、状态为 Paused/Cancelled、回执落盘且冻结了缺失 id、
  abort 恰好按冻结清单逐个发出、没有补建任务。
- **RED→GREEN**：临时去掉 catch 后，只有这两条新用例失败
  （`System.Collections.Generic.KeyNotFoundException : durable task 'novel-batch-e2b89c8d8031f850' does not exist`，
  栈顶 `ApplyPendingAbortsAsync`，调用方分别是 `PauseBatchAsync` 与 `CancelBatchAsync`），其余 109 条通过；
  恢复生产代码后 111 条全绿。
- **锚点**：`anchors/Novel/StateTransitionAtomicity.yaml` 的 `ApplyPendingAbortsAsync` 认领全部新定理，
  `PauseBatchAsync`/`CancelBatchAsync` 认领动作层结论；新增 `IDurableTasks.AbortAsync`（契约）与
  `DurableTaskService.AbortAsync`（实现）两条锚点，实现若改变缺失记录的异常类型会以哈希漂移暴露。
