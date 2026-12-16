状态：fixed（回归 `tests/Longe.Novel.Production.Tests/NovelBatchTests.cs` 的 `Resolve_*` 七条与两条并发 Resume 用例；Lean `LongeFormal.Novel.OutcomeResolution`）

# novel-outcome-resolution-transaction —— 结果未知裁决：核对完成后仍卡住、换结果不被拒、半成功与并发覆盖

## Severity
High（作者按提示核对外部调用结果后仍无法继续创作；同 requestId 换真实结果被静默忽略；裁决记录写失败仍推进状态 = 伪成功；
并发 Pause/Cancel 的赢家可能被一次迟到的裁决覆盖。）

## 源码位置
- `src/Longe.Novel.Production.Local/NovelProductionService.cs`
  - `ResolveUnknownOutcomeAsync`：外部调用结果未知（`outcome-unknown`）后的人工裁决。拒绝路径保留原始
  `ScopeDenied` 失败码（不再降级成 `novel/stale-revision`；测试 `Resolve_ScopeDeniedKeepsItsOwnFailureCode`）。
    修复前：`AppendRecordsAsync`（裁决记录）返回值被忽略；`RecordOperationAsync` 成功后才 `SetStateAsync`，
    三步分开写；成功也把状态写成 `Paused + OutcomeUnknown("resolved …; ready to resume")`；
    `resolveDetail` 只含 `memoKey + 处置种类 + adoption.MemoKey`，**不含** `adoption.ResultJson`。
  - `ResumeBatchAsync`：**修复前**用 `previousTaskId`（现读 active-task）+ 一份新读的 state revision 做 CAS、
    不复核记录 body，并发输家会新建第二个执行世代；**最终实现**改为「暂停状态记录 revision 作世代键 +
    claim/state/active/回执同一事务原子发布 + 权威 active 记录给冻结身份」（细节见末节，此处保留的是基线描述）。
- `web/packages/longe/client-novel/src/client/WorkflowPanel.tsx`
  - 作者可见后果：只有 `state === 'paused' && holdReason == null` 才渲染「继续创作」，
    旧实现核对完仍是 `outcomeUnknown` ⇒ 只剩「取消批次」。

## Defect
1. **核对完成后仍挂起**：成功裁决写 `Paused + outcomeUnknown`，UI 的 resume 条件永不成立。
2. **换结果不被拒**：幂等指纹不含 adopt 的 `ResultJson`，同 requestId 换一份真实结果被当成同一次裁决。
3. **伪成功**：裁决记录 `AppendRecordsAsync` 失败被忽略，操作回执与状态照写。
4. **半成功卡死**：操作回执已落盘、状态写入失败 ⇒ 重放命中操作回执直接返回，批次永久停在 blocked。
5. **并发赢家可被覆盖**：状态写入没有与裁决/回执同事务，也没有以「当前裁决仍待处置」为前提的 CAS。

## 修复
裁决记录 + 操作回执 + 批次状态（`ExpectedRevision` CAS）在**同一个 core 事务**里写；成功写 `Paused` 且
`HoldReason = null`（pending unknown call 因裁决记录存在而自动清空）；事务失败时只有「同 requestId 同载荷已被
并发请求提交」才算幂等成功，否则显式失败且不推进状态；幂等指纹改为对 `{memoKey, action, adoptedResult}` 的
规范哈希，覆盖完整 adopt 载荷。

## Lean 模型 / 反例
`LongeFormal/Novel/OutcomeResolution.lean`（`Batch` / `Step` / `fingerprint` / `Store` / `oldResolve` / `newResolve` / `applyIfCurrent`）：
- `old_partial_write_survives_crash`（RED）：状态写失败后裁决记录与操作回执仍在（半成功）。
- `old_replay_never_resumes`（RED）：重放看到操作回执直接返回，批次永久 blocked（作者核对完也继续不了）。
- `old_success_still_holds`（RED）：即使状态写成功，`canResume = false`（hold 仍是 outcome-unknown）。
- `old_fingerprint_ignores_adoption`（RED）：旧指纹（只含 memoKey + 处置种类）对两份不同的 adopt 结果相同 ⇒ 换结果不被拒。
- `new_success_allows_resume` / `new_success_clears_hold`（GREEN）：成功裁决 ⇒ Paused 且无 hold。
- `new_failure_is_noop`（GREEN）：事务失败存储完全不变（无伪成功）。
- `new_replay_is_read_only` / `new_replay_stays_resolved`（GREEN）：成功后的重放走只读 `replay`（不再调用裁决写入），
  之后仍是 Paused（不会退回 blocked）。
- `new_fingerprint_distinguishes_results` / `new_fingerprint_distinguishes_memo` / `fingerprint_injective`（GREEN）：
  指纹是 `(memoKey, 完整处置载荷)` 的结构对（与实现里对 `{memoKey, action, adoptedResult}` 做规范哈希同构），
  对 memoKey 与 adopt 结果都单射，完整 payload 可区分。
- `cas_protects_concurrent_winner` / `cas_applies_when_expected`（GREEN）：状态 CAS 只在状态仍是期望值时生效，
  并发 Pause/Cancel 的赢家不会被覆盖。

## 追加修复（Lead 二次审查）

### A. CAS 基准必须用「用于 CAS 的那份记录」复核
修复前：先用 `RequireBatchAsync` 的旧视图校验（Blocked/outcomeUnknown），再 `GetRecordAsync(BatchState)` 取
CAS 用的 revision。若 Cancel/Pause 恰好落在两次读之间，就会拿到**赢家的新 revision** 并把 `Paused/无 hold`
写上去，覆盖赢家（CAS 基线与赢家一致，所以 CAS 不会失败）。
修复后：对这份 exact `stateRecord.BodyJson` 复核 `Blocked + outcomeUnknown`，并在写入前再读一次批次视图，
要求 `Blocked + outcomeUnknown + PendingUnknownCall.MemoKey == memoKey`（边界一致）；任一不符即
`novel/invalid-state` 且不写入。
反例/回归（Lean）：`stale_validation_rejected`、`unchanged_validation_applies`、
`ignoring_cas_overwrites_winner`；测试：`Resolve_StateRecordChangedBetweenValidationAndCas_DoesNotOverwriteWinner`
（用 `BeforeGetRecord` 在**第二次** BatchState 读之前跑真实 `CancelBatchAsync`，覆盖「旧 Blocked → 赢家 → CAS 读新状态」窗口）。

### B. 不保留“修复旧 hold”的重放规则（未发布 feature 不背格式兼容）
修复前：重放已应用的裁决时会把 `Paused + outcomeUnknown` 直接改写成无 hold。首 tag 前不存在需要迁移的旧数据，
而这条规则会误伤**后来新出现**的未知调用（裁决 A → 继续 → 新未知 B → 重放 A 把 B 的 hold 清掉）。
修复后：重放只读当前批次，不写任何状态（不存在任何“修复旧 hold”的迁移分支）。
反例/回归（Lean）：`replay_read_only`、`repair_hides_pending_unknown`、`repair_unblocks_blocked_batch`；
测试：`Resolve_ReplayAfterNewerUnknownCall_DoesNotClearNewerHold`（并把状态强制成 `Paused + outcomeUnknown`
以覆盖旧实现的形状；重放后 hold、pending memoKey、状态记录 revision 都不变）。
RED 证据：恢复「直接写状态的修复重放」后该用例失败（`Expected: OutcomeUnknown / Actual: null`）；
去掉 CAS 复核后竞态用例失败（`Assert.Throws() Failure: No exception was thrown`）。

## 回归测试（真实 core）
（共 7 条 `Resolve_*`：首轮 5 条 + CAS 复核与只读重放 2 条。）
- `Resolve_SuccessClearsHoldAndPendingCall_SoAuthorCanResume`：Paused + `HoldReason == null` + `PendingUnknownCall == null`，
  再用另一个 requestId 核对会被判 invalid-state（不再是 outcome-unknown 待决项）。
- `Resolve_SameRequestIdWithDifferentAdoptionResult_IsRejected`：换结果 / 换处置都返回 `novel/request-conflict`。
- `Resolve_SameRequestReplay_ReturnsOriginalResultWithoutDoubleWrite`：重放返回 Paused，裁决记录与操作回执各只有一条。
- `Resolve_StateCasLosesToConcurrentPause_DoesNotAdvanceOrClaimSuccess`：注入并发 Pause 赢家 ⇒ 裁决报错、裁决记录未落盘、
  赢家的 `Paused/user-request` 保持不变。
- `Resolve_RecordWriteFailure_ReportsFailureAndStaysRetryable`：裁决记录写入失败 ⇒ 抛错且仍是 Blocked/outcome-unknown，
  故障消失后同 requestId 重试一次成功并进入可继续状态。

（修复前规则下首轮五条里有三条会失败，已作 RED 验证：`HoldReason` 未清空、换结果未拒、半成功；
第二轮两条也各自做过 RED：去掉 CAS 复核 ⇒ 竞态用例失败；恢复“修复 hold”的重放 ⇒ 新 hold 被清掉。）

## 追加修复（并发 Resume 是真实竞态，不是抖动）

`Batch_ConcurrentResume_SingleWinnerForOnePauseEpoch` 的偶发失败经复查是**真实竞态**：
- `ResumeBatchAsync` 用“现读 active-task”作 `previousTaskId`（`LoadActiveTaskIdAsync`），并用
  一份**新读**的 BatchState revision 做 claim 的 CAS，且不复核该记录 body。
- 窗口：输家的 `RequireBatch` 读到 `Paused`；赢家跑完 Resume（claim + 把 active 换成自己的新任务 + 建 durable task）；
  输家之后才读 active ⇒ `previousTaskId` 变成赢家的任务 ⇒ `ResumeClaimId(batchId, winnerTask)` 首次出现，
  `CreateOnly` 成功，状态 CAS 也因为读的是 Running 的新 revision 而“成功” ⇒ **第二个执行世代**。
- 根因证据：把修复回退后，当时的确定性竞态用例断言 `createsBefore + 1`、实际得到 `createsBefore + 2`
  （失败信息 `Expected: 2 / Actual: 3`），即同一次暂停真的建了两个 durable task。该用例没有以原名落地；
  现存的确定性回归是 `Batch_ConcurrentResume_WinnerClaimsInsideLoserWindow_SingleGeneration`（赢家在输家
  窗口内跑完整次 Resume，断言只出现一个任务 id），回退 claim 键时的失败见本节末尾的 RED 证据。
- 修复（只改 `ResumeBatchAsync`）：claim 键改为**exact paused 状态记录的 revision**（`stateRecord.Revision`）——
  同一次暂停上的并发恢复读到同一个键（`CreateOnly` 只有一个赢家），每次 pause/resume 又得到新 revision（正常递进）；
  不能用 active-task 现读（会被赢家改掉），也不能用 `TaskIds` 顺序（来自字典序查询）。
  claim 事务同时用同一个 revision 做 `ExpectedRevision` CAS；claim 前用这份 stateRecord body 复核仍是 `Paused`，
  终态直接 `invalid-state`（不写回执、不返回旧任务），`Running` 则从**同一世代**的 claim 记录取任务并幂等补建。
- 崩溃窗口（claim/state/active 已落、`CreateAsync` 失败或进程退出）：claim/active 记录里冻结了预生成 TaskId、创建
  requestId 与**创建时的调用域/actor**；重试用这份冻结身份幂等补建同一个 durable 任务（同 TaskId + 同 requestId + 同 input），
  既不重复世代，也不返回不存在的任务，且不会被后来调用者的 actor 换成“另一个 input”。
- 原子发布：claim 记录 + `Paused → Running` 状态 + active 换代在**同一个 core 事务**里写（状态用暂停记录 revision、
  active 用 active 记录 revision 做 CAS），赢家身份一次发布到位，不存在「Running 已落、active 未换」的中间态。
- 世代身份的权威来源是 **active 记录里持久化的 claimKey/input**，不再用「当前 stateRevision - 1」反推：
  引擎每写一次 inflight/正文都会重写 Running 状态并递增 revision，反推会失效。
- 入口修订绑定（ABA）：`ResumeBatchAsync` 用 `ReadStateForActionAsync` 在**入口**固定权威状态记录与其
  revision（`ObservedState`），CAS 只对这一代；窗口里出现 Resume(y)+Pause(p2) 时**不重读新 Pause**，
  而是 `novel/stale-revision`（既不建世代、不改状态/active、也不写回执）。同世代赢家 claim 只有在
  “当前仍 Running 且 active 的 claimKey 属于该世代”时才复用，否则同样按 stale-revision 返回。
- 回执占用也进同一事务：Approve/Pause/Cancel/Resume 共用一个 `Operation` 记录命名空间（同 RecordId），
  Resume 在自己的 claim 事务里 `CreateOnly` 占住自己的 requestId，别的动作不能在这之间把这个 requestId 占走。
- 回执早于 durable 实建（claim 已发布、`CreateAsync` 失败/进程退出）时，重放**先按冻结身份幂等补建**
  再返回 id，绝不把回执里的 id 直接交出去。
- `RecordOperationAsync` 只有**确实读回同指纹回执**才算成功；读不到（null / 别的载荷）一律把原始
  Conflict/ScopeDenied 抛出去，不再“读失败当成功”继续推进状态。
- 通用 Fingerprint 含 `caller.Actor`（身份绑定，不弱化）：同一 requestId 换 actor 重放 ⇒ `request-conflict`；
  「后来可信 actor 补建仍用原 input」用**另一个 requestId** 对已 Running 的同世代发恢复来验证——
  它自己的回执记自己的 actor，但 durable 创建沿用原 claim 的 TaskId/requestId/input。
- 回归（确定性，均在 `tests/Longe.Novel.Production.Tests/NovelBatchTests.cs`）：
  `Batch_RunningEpochIdentityComesFromActiveRecord_NotFromStateRevisionMath`（引擎重写 Running 后同轮 Resume 仍
  取回同一任务；迟到旧恢复不改 active）、`Batch_ResumeDurableCreateFailsAfterClaim_RestartCompletesSameTaskWithoutNewGeneration`
  （崩溃窗→重建 service→同 requestId 幂等补建同一任务，另一 requestId 也不产生第二世代）、
  `Batch_ResumeReplayBindsActorInFingerprint_ButCreationUsesFrozenIdentity`（换 actor 同 requestId ⇒ RequestConflict；
  另一 requestId 对已 Running 同世代恢复 ⇒ 回执记自己的 actor、创建沿用冻结身份）、
  `Batch_ResumeClaimsOperationReceiptAtomically_SoPauseCannotStealTheRequestId`（回执与 claim 同事务占用）、
  `Batch_ResumeReplayWithReceiptButNoDurableTask_EnsuresBeforeReturning`（回执早于实建⇒先 Ensure 再返回）、
  `Batch_ConcurrentResume_SingleWinnerForOnePauseEpoch`（原有）、
  `Batch_ConcurrentResume_WinnerClaimsInsideLoserWindow_SingleGeneration`、
  `Batch_ThreePauseResumeCycles_EachGetsItsOwnEpochAndTask`（三代递进各自新任务）、
  `Batch_ResumeAba_LateResumeCannotOverwriteNewerPause`（入口读 Paused 后插入 Resume(y)+Pause(p2) ⇒
  旧 Resume 报 stale-revision，p2 的 Paused/修订/active/世代数都不变，新请求可正常恢复）、
  `Batch_ResumeLosesToCancelBetweenValidationAndClaim_NoReceiptNoGeneration`（取消赢家不被覆盖、无回执）。
  RED 证据：把 claim 键换回「现读 active」⇒ 两个并发用例失败（多一个执行世代 / Unavailable）；
  Running 分支只返回 claim id 不补建 ⇒ 崩溃窗用例失败（`Assert.Contains` 在空集合上失败）；
  从 resume 事务里去掉 active 换代 ⇒ `Batch_RunningEpochIdentity…` 失败；用 `stateRevision - 1` 反推 claim ⇒
  同一用例报 `no claim at revision-1`（引擎重写 Running 后反推必失效）；去掉事务里的 Operation 回执占用 ⇒
  同 requestId 的 Pause 会偷走回执；重放直接返回回执 TaskId ⇒ 崩溃窗用例 `Collection: []`；
  `RecordOperationAsync` 读失败当成功 ⇒ 「No exception was thrown」；Running 路径改用当前调用者
  requestId/input ⇒ `Expected: resume-frozen / Actual: resume-other`；把 CAS 基准换回“稍后重读的状态记录”
  ⇒ `Batch_ResumeAba_…` 报「No exception was thrown」（旧 Resume 覆盖 p2 且建了新世代）。
- Lean：`LongeFormal/Novel/ResumeEpoch.lean`（暂停世代 = 权威 Paused 状态记录 revision；claim+state+active+回执
  同事务原子发布，各自 CAS；Running 身份只取自 active 记录、不按 revision 反推；冻结创建身份与 actor 绑定；
  回执早于实建必须先 Ensure 再返回；§5 已按实现重写为“Running 身份取自权威 active 记录”，§12 新增入口修订绑定
  的 ABA 反例与回归），锚点 `anchors/Novel/ResumeEpoch.yaml` **33 条 claims**（12 节）全部对应真实 theorem；
  `sync-formal-anchors` 共 211 manifests。
