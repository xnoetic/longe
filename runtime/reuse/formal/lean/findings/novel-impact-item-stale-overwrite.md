状态：fixed（回归测试 `Longe.Novel.Review.Tests.NovelItemCasTests.*`；`dotnet test tests/Longe.Novel.Review.Tests` 56/56 全绿，Export 33/33、Web 62/62、Production 109/109 同样全绿）

# novel-impact-item-stale-overwrite —— 账项读改写 CAS 只覆盖“重读 → 写入”一瞬：中途他人提交被旧内容静默覆盖

关联 issue：#1050

## Severity
Medium（静默丢失作者决策；旧豁免指纹按旧证据计算，看上去仍然有效，可能盖住作者没看过的新证据；无崩溃、无数据损坏，修订历史仍在）

## C# location
- `src/Longe.Novel.Review.Local/NovelContinuityService.cs`
  - `UpdateItemAsync`（修复前）：写入前**重新读一次** ImpactItem 记录，用这次读到的 `record.Revision` 作
    `expectedRevision`，写入的却是调用方**更早**读到并修改过的 `ImpactItem`。CAS 只覆盖“重读 → 写入”，
    不覆盖“调用方读 → 改 → 写”的整个窗口。
  - 走这条路径的调用方：`RecordVerificationAsync`（先 append 验证记录，再更新账项）、`DeferAsync`、
    `WaiveAsync`（先 append `{impactItemId}:waive` createOnly 豁免记录，再更新账项）、`PlanRepairAsync`
    （PatchReady 提升）、`RevalidateAsync`（只由 `AnalyzeImpactAsync` 调用；降级为 NeedsVerification）。
  - 读取来源：`RequireItemAsync`、公开的 `GetItemsAsync`、`RevalidateAsync` 内的查询，三者都把记录
    materialize 成 `ImpactItem`，修订号在这一步丢失。
  - 对照：同文件聚合重扫（`AnalyzeImpactAsync` 里的 `ItemChange`）用的是本次读到的修订
    （`ExpectedRevision: existing.Record.Revision`）。

## 可达路径
1. 作者 `WaiveAsync` 与一条被拒的 `RecordVerificationAsync` 并发：验证先读到账项，作者的豁免随后提交；
   验证再“重读”新修订并写入 NeedsVerification，作者的豁免被静默改回。
2. 重扫给账项写入新证据（修订 r+1）时，一次基于旧内容（r）的豁免把旧证据写回。豁免指纹按旧证据计算，
   看上去仍然有效，作者没看过的新证据被豁免盖住。
3. `RevalidateAsync` 读到已豁免账项后，别的写入者先提交（如 `DeferAsync`）；revalidate 重读修订照样写入降级内容。
4. 朴素修法（只把 CAS 改成读到的修订，仍先单独 append 豁免/验证记录再 CAS 账项）会在冲突时留下孤儿记录：
   固定 id `{impactItemId}:waive` + createOnly 使作者之后再也豁免不了。

## 反例（最小）
`LongeFormal/Novel/ContinuityLedger.lean`「账项读改写的 CAS（#1050）」一节，修复前规则
`legacyUpdate cur b := (casCommit cur b, true)`（写入时修订作期望修订，恒成功）：
- 读到修订 1（证据指纹 10），重扫提交修订 2（证据 20），旧内容（已豁免 + 证据 10）照样写入成功，新证据 20 丢失：
  `example : (legacyUpdate (casCommit ⟨1, ⟨.needsEdit, 10⟩⟩ ⟨.needsEdit, 20⟩) ⟨.waived, 10⟩).1.body = ⟨.waived, 10⟩ := by decide`
- 验证 vs 豁免：作者豁免先提交，验证的账项写入把豁免改回 `needsVerification`（`example … := by decide`）。
- revalidate vs 延期：延期被降级内容覆盖（`example … := by decide`）。
- 朴素修法 `splitAppend`：冲突后附带记录仍落盘，且重试因槽位已占用必失败（两个 `example`）。

## 原因
`UpdateItemAsync` 内部重读记录并取重读到的修订做 CAS，读到的修订没有从读取点一路带到写入点；
附带记录（豁免/验证）与账项更新又是两次独立提交，无法在冲突时一起回滚。

## 修复
- `RequireItemAsync` 返回 `(ImpactItem Item, long Revision)`；新增私有 `ReadItemsWithRevisionAsync`
  （`GetItemsAsync` 复用它，签名不变；`PlanRepairAsync` 用它取回 item 与 revision）。
- `UpdateItemAsync(…, long expectedRevision, …)` 不再内部重读；`ItemUpdateChange(item, expectedRevision)` 构造账项更新变更。
- `WaiveAsync`：豁免记录（createOnly，指纹按读到的证据计算）+ 账项更新（ExpectedRevision = 读到的修订）放进**同一次**
  `AppendRecordsAsync`（`AppendManyOrThrowAsync`，requestId 用调用方传入的 `requestId`）。
- `RecordVerificationAsync`：先 `EvaluateVerificationAsync`（只用内存中的 record），再把验证记录（createOnly）+ 账项更新同一次提交。
- `DeferAsync` / `PlanRepairAsync`：CAS 用读到的修订；冲突抛 `NovelException`（store 的冲突码，通常 `StaleRevision`），不覆盖。
- `RevalidateAsync`：CAS 用自己读到的修订；遇 `StaleRevision` 跳过该账项（较新的写入者为准，下一次 revalidate 会按新状态再核对），
  其他错误照常抛出，不让一次分析因此失败。

## Lean 模型 / 回归定理
`LongeFormal/Novel/ContinuityLedger.lean`（末节「账项读改写的 CAS（#1050）」）
- 修复前/后：`legacyUpdate` / `casUpdate`；`legacyWaive` / `splitAppend`（朴素修法）/ `atomicAppend`（修复后）；
- `legacy_update_always_succeeds`：修复前读与写之间发生什么都恒成功（缺陷面）；
- `cas_ok_iff`：成功当且仅当读后未被他人提交；
- `cas_conflict_keeps_winner`：冲突时赢家内容原样保留；
- `cas_fails_after_any_commit`（借 `casCommits_rev`）：读之后有任何提交（任意条数/内容），旧写必失败；
- `cas_fresh_read_succeeds`：无并发（新鲜读）更新成功；
- `atomic_ok_iff` / `atomic_conflict_noop`：附带记录 + 账项更新同一事务，冲突时账与附带记录槽位整体不变；
- `atomic_no_orphan` / `atomic_side_iff_item_updated`：豁免/验证记录写入当且仅当账项更新成功（无孤儿记录）；
- `atomic_retry_after_conflict_succeeds`：冲突后换新鲜读重试成功（槽位仍空闲）；
- `atomic_waive_fingerprint_is_current`：成功的豁免其指纹正是写入时账项的当前证据；
- `revalidate_conflict_skips` / `revalidate_fresh_downgrades`：revalidate 冲突时跳过且账项不变，无冲突照常降级。

## 抽象边界
- 记录建模为“修订号 + 内容（状态 + 证据指纹 `Nat`）”；理由、提案 id 等其余字段不建模；
- 并发不枚举时序，而以“读之后的提交序列”参数化（`casCommits`），定理对任意序列全称量化；
- `atomic_waive_fingerprint_is_current` 用 store 不变式“同一修订对应同一份内容”（`hcoh`）作定理前提，
  未新增 `assumption`/axiom；
- requestId 去重回执、outbox 与 `TryCloseAsync` 不建模（`side` 只表示本次要写的附带记录槽位）。

## C# 回归测试
`tests/Longe.Novel.Review.Tests/NovelItemCasTests.cs`（用测试专用 `ItemRaceStore` 在第一次命中的记录追加前确定性注入真实并发写入者）：
- `Verification_ConcurrentAuthorWaive_VerificationFailsWithConflictAndLeavesNoOrphanRecord`（T1）；
- `Waive_ConcurrentRescanWritesNewEvidence_WaiveFailsWithoutOrphanWaiver_RetryFingerprintsCurrentEvidence`（T2，重扫写入新证据；
  含换新 requestId 重试成功且豁免指纹等于当前证据）；
- `Revalidate_ConcurrentWriterWins_RevalidateSkipsAndAnalyzeImpactDoesNotFail`（T3）；
- `Waive_WithoutConcurrency_CommitsWaiverAndItemTogether`（无并发基线，修复前后均通过）。

红 → 绿：未修复代码上前三条失败——
- T1：`Assert.Throws() Failure: No exception was thrown / Expected: typeof(Longe.Novel.Core.NovelException)`
  （验证静默成功，作者的豁免被改回）；
- T2：同一断言信息（豁免静默成功，重扫写入的新证据被旧内容盖住）；
- T3：`NovelException : continuity record rejected: continuity.impact-item/…--chapter-0001: 附属记录修订已变化`
  （revalidate 的冲突冒泡成 `AnalyzeImpactAsync` 失败）。
修复后四条全部通过。
