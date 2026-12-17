# NV-004 空证据集/无报告的自报验证即可清账（全称空集绕过核对）

> **状态：fixed（src/Longe.Novel.Review.Local，测试 `Verification_MaliciousPassedClaimWithoutEvidenceNeverClearsLedger`）**

- **严重度**：高。`EvidenceRevisions` 为空时 `All(...)` 恒真，账项被自动判定「证据一致」。
- **Lean**：`LongeFormal/Novel/ContinuityLedger.lean`
  - 回归定理：`empty_evidence_never_clears`、`stale_target_never_clears`、
    `snapshot_mismatch_never_clears`、`synchronized_after_new_revision_downgrades`

## 缺陷位置与机制（旧版）

`src/Longe.Novel.Review.Local/NovelContinuityService.cs`：
- 旧 `RecordVerificationAsync` 的判定是
  `record.Passed && record.TargetRevisionVerified == current && evidence.All(match)`。
- `evidence` 为空列表时 `All` 为真；调用方（任何 worker/工具）只要写
  `Passed=true` 且不带证据，就能把账项标成 `Synchronized`。
- 也没有 `ReviewReportId` 概念：无法核对「是否真的审过、审的是不是这个修订」。

## 后果时间线

1. 恶意/错误的修稿 worker 直接调用验证接口，`Passed: true`、`EvidenceRevisions: []`。
2. 账项转 `Synchronized`，`ChangeSet` 可能因此关闭。
3. 导出审定门看到「全部已同步」，生成「审定成稿」。

## 修复

- `VerificationRecord` 增加 `ReviewReportId`；清账必须同时满足：
  证据非空、目标修订 == 当前修订、每条证据修订与当前快照一致、绑定报告真实存在、
  报告覆盖目标文档且其固定快照修订匹配、报告无未解决 Critical/Major
  `verifiable-conflict`、报告无 unknown 覆盖。
- 不满足时账项保持 `NeedsVerification`（`VerificationId` 置空），`Reason` 记录拒绝原因。
- 读路径 `IsLiveAsync` 对既有 `Synchronized`/`Waived` 做同样的活性判定，
  证据变化后立即如实降级（不用等下一次分析）。

## 证据

- 测试：`tests/Longe.Novel.Review.Tests/NovelReviewTests.cs`
  - `Verification_MaliciousPassedClaimWithoutEvidenceNeverClearsLedger`
  - `Verification_RealReportAndFreshEvidenceClearLedger_ThenStaleEvidenceReopens`
- Lean：`empty_evidence_never_clears`、`stale_target_never_clears`、
  `uncovered_report_never_clears`、`blocking_finding_never_clears`。
