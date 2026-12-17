# NV-002 同 requestId 的 in-flight 幂等回放被当作第二次执行权（并发双调用模型）

> **状态：fixed（src/Longe.Novel.Production.Local，测试 `GenerateConcepts_TwoConcurrentServices_OnlyOneCallsTheModel` / `ProposeVariant_TwoConcurrentServices_OnlyOneCallsTheModel`）**

- **严重度**：高。两个并发/两个宿主可同时对同一 requestId 发起外部付费调用。
- **Lean**：`LongeFormal/Novel/ProductionBasic.lean`
  - 回归定理：`claim_single_owner`、`claim_first_wins`（同一 claim 记录只有一个 owner）

## 缺陷位置与机制（旧版）

`src/Longe.Novel.Production.Local/NovelPlanningService.cs`：
- 旧实现先 `GetRecord(inflight)` 判空，再 `AppendRecordsAsync(requestId: $"inflight:{requestId}", CreateOnly: true)`。
- core 的幂等键是 `requestId + payload hash`：两个并发请求读到「无 in-flight」后
  用**同一个 requestId、同一载荷**追加，第二次得到 `Committed{Replayed}`，
  旧代码把它当成「我赢得了执行权」，于是两边都调用了模型。
- 同一缺陷也在 `NovelBatchEngine.EnterInFlightAsync`（N07 步骤 claim）上存在。

## 后果时间线

1. 两个 `NovelPlanningService` 实例（或两个宿主进程）同时收到同一开书请求。
2. 双方都读到 `inflight = null`，都追加同一 requestId 的 in-flight 记录。
3. core 对同载荷返回幂等回放 → 双方都返回 Committed → 双方都调用 provider。
4. 双重计费，且两个结果都可能被当作权威写入（后者覆盖/冲突）。

## 修复

- 稳定记录 id（`inflight:{batchId}:{memoKey}`）+ `CreateOnly` 作 CAS，
  但**每次尝试用独立 nonce 的 append requestId**：并发落败方得到 `Conflict`，
  不再把幂等回放当执行权；落败方读取权威 claim，按载荷是否一致返回
  `novel/outcome-unknown`（同载荷）或 `novel/request-conflict`（异载荷），绝不第二次调用。
- N07 每个章节步骤同规则（`EnterInFlightAsync` 的 claim append 带 nonce）。

## 证据

- 测试用 `InterceptingNovelStore.BeforeGetRecord` 做 barrier，让两个独立服务实例
  都先观察到「无 in-flight」，再并发 append；断言模型只被调用一次。
- Lean：`claim_single_owner`、`claim_first_wins`。
