# durable-tasks 调度/列表/等待逐条重读全部任务记录（性能发现 sfind-6bcf955a / sfind-8a4b70de）

- 日期：2026-11-27
- 来源：代码扫描性能发现 `sfind-6bcf955a54c94917ab84aea922ef0263`（high）、`sfind-8a4b70ded46c45f886ed18b7cb94b48f`（medium）
- 模型：`formal/lean/LongeFormal/DurableTasks/SettledCache.lean`（新增）
- 状态：第一版已合并（#1353，TTL 鸿沟）；解码复用返工（本分支）

## 1. 缺陷

`DurableTaskScheduler.ScanCycleAsync` 每 `PollIntervalMs`（750ms）列键后对每个键做一次 owner-only 安全打开、
SHA-256 etag、envelope 解析与记录解码；`ReadNonBackgroundChildrenAsync` 在每个 abort/completing/abort-join 记录上
再全量读一次；`SweepTombstonesAsync` 每轮读全部 tombstone。终态记录按 `OutcomeRetentionDays`（30 天）留存，
因此空闲期成本 = O(留存历史)/750ms。`DurableTaskService.ListAsync`/`OutcomesAsync` 每请求同样逐条读取（管理页 5s 轮询），
`WaitAsync` 每 120ms 读一次。

最小反例（旧规则）：`SettledCache.old_rule_idle_reads_all`——三条全是终态的空闲介质，每轮仍读 3 次；
新规则 `new_rule_idle_reads_none` 为 0。

## 2. 修复与回归定理

第一版（#1353，已合并）只缓存终态记录/tombstone 并以 TTL（30s）封顶，另一进程在两次列键之间同键删除重建时
全量枚举会在 TTL 内返回陈旧视图（`ttl_rule_stale_counterexample`），且主控 `WaitAsync` 兜底放宽到 1s——均改变了
跨进程可见性语义。曾评估的 stat 修订令牌（身份+长度+mtime+ctime+2s racy 余量）同样不可证明：inode 复用
（`inodeOnly_reuse_counterexample`）、同粒度格重建（`sameTick_token_collision`）与时钟回拨
（`clockRollback_token_collision`）都会让令牌相同而内容不同；也绕过了读取路径上的目录链/owner-only 复核。未采用。

采用方案：**每次权威读取，原文相同才复用解码结果**。

- `StorageDomain.ReadDecodedRecordAsync`：每次经 backend `ReadAsync`（owner-only、路径链、symlink/reparse、内容
  完整性、schema version 校验全部照常），payload 原文、etag、version 与上次逐字节相同才返回上次解码值。
  `readDecoded_eq_direct`：条目有效时结果与「读后直接解码」逐一相同；`fillDecoded_valid`：任意交错下不变量保持。
  不依赖任何时间、身份或修订假设。
- 收益只计解码：空闲时解码次数 N → 0（`unchanged_decodes_none`）；**介质 I/O 次数与修复前相同**。
  同键删除重建必然重新解码（`recreated_redecodes`）。
- GC：删除前按 etag 复核，`gcGuarded_*`；旧写法反例 `gcOld_deletes_recreated_live`。
- WaitAsync：先登记后读（`wake_not_lost`），兜底保持 120ms；本进程写入即时唤醒。

## 3. 假设与鸿沟

- codec 与 decoded 校验对同一原文确定（durable-tasks 使用源生成 JSON codec，无 `ValidateDecoded`）。
- finding 描述中的逐条安全打开 + 哈希 I/O 未减少：任务记录没有可证明的跨进程单调版本或变更日志可作缓存键。

## 4. C# 源码锚点

- `src/Longe.Storage/StorageDomain.cs`：`ReadDecodedRecordAsync`。
- `extensions/longe-plugin-durable-tasks/DurableTaskStore.cs`：`ReadAllAsync`、`ReadAllTombstonesAsync`、`ReadCachedAsync`、
  `ReadTaskCachedAsync`、`Prune`、`InvalidateTask`、`ObserveTaskChangeAsync`。
- `extensions/longe-plugin-durable-tasks/DurableTaskScheduler.cs`、`DurableTaskService.cs`。

## 5. 测试

- `tests/Longe.Storage.Tests/StorageDomainTypedCasTests.cs`：`Decoded_read_reuses_value_only_while_payload_and_etag_are_unchanged`。
- `tests/Longe.PluginExtensions.Tests/DurableTasksRecordCacheTests.cs`：`Idle_scans_still_read_every_record_and_match_direct_reads`、
  `Cross_process_changes_to_cached_records_are_visible_immediately`（rewrite/delete/recreate）、
  `Same_key_recreated_by_another_host_is_visible_and_scheduled_immediately`（taskId/requestId）、
  `Disabled_cache_reads_every_record_per_list`、`Wait_returns_on_settle_without_waiting_for_the_fallback_poll`。
