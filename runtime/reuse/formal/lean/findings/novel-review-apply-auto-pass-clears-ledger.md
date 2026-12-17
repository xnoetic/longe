# NV-001 修订应用成功即自动 `Passed:true` 清账（提交≠语义同步）

> **状态：fixed（src/Longe.Novel.Review.Local，测试 `Proposal_MajorImpactRequiresHumanGate_AndModelCannotHideBehindNone` 与 `Verification_MaliciousPassedClaimWithoutEvidenceNeverClearsLedger`）**

- **严重度**：高。检查者/修稿者自述成功即可把账项标成 `Synchronized`，与「独立复核后才清账」的合同直接冲突。
- **Lean**：`LongeFormal/Novel/ContinuityLedger.lean`
  - 回归定理：`patch_apply_not_synchronized`、`waiver_is_not_verification`
  - 反例面：旧实现里 `ApplyAsync` 提交成功后对每个改动文档调用
    `RecordVerificationAsync(Passed: true)`；模型上等价于
    `afterPatchApply it).state = .synchronized`（被 `patch_apply_not_synchronized` 否证）。

## 缺陷位置与机制（旧版）

`src/Longe.Novel.Review.Local/NovelRevisionProposalService.cs`：
- `ApplyAsync` 在 `CommitAsync` 返回 `Committed` 后，遍历
  `Receipt.DocumentRevisions` 为每个文档构造 `VerificationRecord(Passed: true)` 并写账。
- 该验证记录不绑定任何审校报告，`EvidenceRevisions` 由回执自身拼出（自证），
  于是 `NovelContinuityService.RecordVerificationAsync` 的
  「目标修订 == 当前修订 ∧ 证据匹配」条件恒成立 → 直接转 `Synchronized`。

## 后果时间线

1. 修稿 worker 提交补丁成功（可能只改了措辞，也可能改坏语义）。
2. 账项立刻 `Synchronized`，总编简报/导出审定门显示「已同步」。
3. 该文档从未被任何独立审校覆盖 → 导出可带「全书无矛盾」标识。

## 修复

- `ApplyAsync` 不再写任何验证记录；账项保持 `NeedsVerification`（由读路径 `IsLiveAsync`
  与 `RevalidateAsync` 维持），只能由 `RecordVerificationAsync` 凭
  **真实审校报告 + 非空证据 + 目标新修订** 清账。
- 报告必须 `ScannedDocumentIds` 覆盖目标文档、`InputSnapshot` 修订匹配、
  无未解决 Critical/Major `verifiable-conflict`、无 unknown 覆盖。

## 证据

- 测试：`tests/Longe.Novel.Review.Tests/NovelReviewTests.cs`
  - `Proposal_MajorImpactRequiresHumanGate_AndModelCannotHideBehindNone`（提交成功但账号项未被清账）
  - `Verification_MaliciousPassedClaimWithoutEvidenceNeverClearsLedger`（直接报 success 被拒）
- Lean：`patch_apply_not_synchronized`、`empty_evidence_never_clears`、
  `uncovered_report_never_clears`、`blocking_finding_never_clears`。
