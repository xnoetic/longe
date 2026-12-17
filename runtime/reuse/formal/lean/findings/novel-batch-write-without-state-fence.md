# NV-003 暂停/取消后迟到执行仍能写正文（缺同事务写入 fence）

> **状态：fixed（src/Longe.Novel.Production.Local，测试 `Batch_PausedDuringGeneration_DoesNotWriteChapter` / `Batch_SupersededTaskAfterResume_CannotWrite`）**

- **严重度**：高。作者点「暂停」后，正在跑的模型结果仍会落到正文，破坏「取消阻止新提交」的合同。
- **Lean**：`LongeFormal/Novel/ProductionBasic.lean`
  - 回归定理：`paused_cannot_write`、`cancelled_cannot_write`、`blocked_cannot_write`、
    `terminal_absorbs`、`write_requires_owner`

## 缺陷位置与机制（旧版）

`src/Longe.Novel.Production.Local/NovelBatchEngine.cs`：
- `RunApplyAsync` 只在调用模型**前**读一次批次状态；模型返回后直接
  `CommitAsync` 写 `volume-outline` / `chapter-000N`，没有把批次状态纳入同一事务。
- 批次状态是 append-only 多条记录（`batchId:state:NNNNNNNN`），服务端与引擎各自
  「数条数 + 1」分配序号，存在竞态；终态（Completed/Cancelled）之后仍可能追加
  `Running` 记录。
- 执行权只以 durable 任务存在与否表达，Resume 新建任务后旧代任务仍可继续写。

## 后果时间线

1. 章纲模型调用进行中。
2. 作者 `PauseBatchAsync` / `CancelBatchAsync` 成功（状态记录写入）。
3. 模型返回，引擎按旧快照提交 → 正文章节被写入/覆盖。
4. 批次状态显示 Paused/Cancelled，但稿件已经被推进；取消没有阻止新提交。

## 修复

- 批次状态收敛为**单条** `production.batch-state` 记录，写操作一律
  `ExpectedRevision` CAS；终态不可逆（服务与引擎都拒绝从 Completed/Cancelled 迁移）。
- 文档提交把该状态记录的 CAS 写入**同一个 core 事务**（`NovelCommitRequest.Records`）：
  暂停先赢 → 提交 conflict；提交先赢 → 暂停方必须重新 CAS。
- 引擎仅在 `Running` 且 `active-task` 记录指向本任务时允许写；Resume 通过
  active-task 记录的翻代 CAS 产生唯一新代，旧代任务被 fence 拒绝。
- commit 标记与文档修订同事务（`production.commit-receipt`），恢复时据此判定
  「已提交、未记进度」，不依赖 requestId 重放。

## 证据

- 测试：`Batch_PausedDuringGeneration_DoesNotWriteChapter`（暂停后重新认领不落盘）、
  `Batch_SupersededTaskAfterResume_CannotWrite`、
  `Batch_CommitThenProgressCrash_RecoversWithoutDuplicateRevision`、
  `Batch_ConcurrentStart_ProducesOneTaskAndOneExecution`。
- Lean：`paused_cannot_write`、`terminal_absorbs`、`write_requires_owner`、`markDone_idempotent`。
