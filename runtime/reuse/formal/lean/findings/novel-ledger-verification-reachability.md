状态：fixed（issue [#1050](https://github.com/xnoetic/longe/issues/1050) 清账闭环、场景 [#1055](https://github.com/xnoetic/longe/issues/1055) 第 5 项；回归测试 `Longe.Novel.Review.Tests.NovelLedgerVerificationTests`、`Longe.Novel.Web.Tests.NovelRepairApprovalTests`、`Longe.Novel.Tools.Tests.NovelAgentAuthorityTests`、浏览器 lane `tests/Longe.WebHost.Browser.Tests/novel-repair-approval-flow.test.mjs`；形式化 `LongeFormal/Novel/ContinuityLedger.lean` 末节）

# novel-ledger-verification —— 清账不可到达，且“未覆盖”会伪装成“已覆盖”

## Severity
High（半个交付面失效，另两处给出错误的“已覆盖 / 已查无冲突”结论）：
- 可达性：`IContinuityService.RecordVerificationAsync` 是唯一能把账项清成 `Synchronized` 的入口，
  但修复前没有任何 HTTP 路由、也没有 agent 工具调用它——"修稿 → 独立复核 → 账本按 revision 清项
  → 改动集关闭" 这条路在经典入口与 Agent 两条消费者上都走不完，账本只能靠延后/豁免收场，
  改动集永远停在未同步。
- 证据：`EvaluateVerificationAsync` 只要求报告覆盖**目标文档**。审校只分类 `request.ScopeDocumentIds`
  里的文档，范围外的文档既不算 scanned 也不算 unscanned，因此一份“只读了目标章节”的报告
  仍然 `CoverageComplete == true`，可以从一条证据来源是 `volume-outline` 的语义账项上清账——
  报告根本没看过被改的设定。
- 覆盖：`SemanticCoverageComplete` 原本只排除 `Unscanned`。语义扫描没跑、模型输出没解析、
  自动聚合还在 pending、候选无法判定时，账项都记为 `Uncovered`，于是一份“一次模型调用都没成功”
  的计划照样声称语义覆盖完整，作者据此批准修稿。

## Source location
- `src/Longe.Novel.Review/ContinuityContracts.cs`
  - `IContinuityService.RecordVerificationAsync`（约 311 行，修复前唯一的清账写入）。
  - 新增 `IContinuityService.VerifyFromReviewAsync`：入参只有
    `requestId / caller / bookId / branchId / impactItemId / reviewReportId`，
    验证记录全部由服务端从持久化报告推导，调用方不能自报 `passed` / `targetRevision` / `evidenceRevisions`。
- `src/Longe.Novel.Review.Local/NovelContinuityService.cs`
  - `RecordVerificationAsync` → `ApplyVerificationAsync`（账项 CAS + 验证记录 + 意图记录同一次追加）；
    清账成功时把账项 `BaselineRevision` 钉到已验证修订（K1 修复 4）：不推进基线，
    `IsLiveAsync` 的 `TargetRevisionVerified == item.BaselineRevision` 永远不成立；
  - 新增 `VerifyFromReviewAsync`：读 `review.report`（`NovelReviewService.TryReadReport`），
    目标修订取 `report.InputSnapshot.DocumentRevisions[targetDocumentId]`，证据取 `report.ReadSet`
    按文档去重后取 `MaxBy(Revision)`、按文档序排序；`verification-intent:{requestId}` 记录指纹，
    同 requestId 不同载荷抛 `novel/request-conflict`；
  - `EvaluateVerificationAsync`（K1 修复 1）：在 `review-report-snapshot-mismatch` 之后新增
    “每条证据来源都必须被这份报告读过”的判定，否则
    `review-report-missing-evidence:<documentId>`；
  - 新增 `IsCoverageGapReason` / 收窄 `IsScanGapReason`（K1 修复 2）：
    覆盖缺口 = `semantic-scan-unavailable | semantic-scan-not-run | semantic-output-unparsed |
    auto-aggregate-semantic-pending | semantic-candidate-unverifiable`；
    `semantic-scan-no-match` 仍算“查过”，因此不算缺口、仍可重新扫描升级；
  - `SemanticCoverageComplete`（`PlanRepairAsync`）改成
    “无 `Unscanned`，且没有 `Uncovered` 且原因是覆盖缺口的账项”；
  - `ParseSemanticCitations` → `(Citations, Unverifiable)`（K1 修复 3）：
    引用文档在快照内但块号不存在/为空 → 该文档进 `Unverifiable`；文档不在快照内仍被忽略；
  - `PlanAnalyzedItems`：`Uncovered` 的 reason 优先取扫描失败原因，其次
    `semantic-candidate-unverifiable`，最后才是 `semantic-scan-no-match`。
- `src/Longe.Novel.Web/NovelWorkflowRoutes.cs`
  - `HandleWorkflowAsync` 新增 `case "impact-verify"`（`ImpactVerifyCommand`）：四个字段
    `RequireText` + `SameBranch` 后调 `VerifyFromReviewAsync`。请求体走
    `NovelWebRoutes.JsonOptions`（`UnmappedMemberHandling.Disallow`），自报 `passed` 等未映射字段
    → `JsonException` → 400 `novel/invalid-request`。
- `src/Longe.Novel.Tools/NovelWorkflowTools.cs`
  - `RegisterWorkflow` 新增 `novel_record_verification`，参数只有 5 个 id；
    `waive` 仍是 Human-only（agent 没有豁免工具）。
- `web/packages/longe/client-novel/src/client/RepairPanel.tsx`
  - 新增“复核并清账”：先按“账项目标 + 它的证据来源文档”取快照跑一轮 `/review`，
    再用返回的 `reportId` 调 `/impact-verify`；请求体只带 id，面板不自报通过。
    拒绝原因翻成中文（`review-report-missing-evidence` / `stale-target` /
    `review-report-open-finding` / `stale-evidence`）。

## Defect

### A. 清账没有消费者（可达性）

修复前写入者 `RecordVerificationAsync` 只被 `NovelRevisionProposalService` 之类内部路径引用，
路由表里没有 `impact-*` 之外的验证入口，工具表里也没有任何 `*_verification`。也就是说：

```
分析账项 → 修稿 → 独立复核（有 /review） → 清账（无入口） → 改动集关闭
```

最后两步之间断了。作者只能“延后”或“豁免”，而两者都不是验证：延后会把账项留在欠账里，
豁免只是放过冲突项且需要理由。这与 #1050 步骤 3 的“账本按 revision 清项”目标直接冲突。

### B. 报告可以没读过证据来源

`ReviewReport.CoverageComplete` 只描述**本次范围**：`NovelReviewService.ReviewAsync` 从
`request.ScopeDocumentIds ∩ snapshot` 生成 `scanned` / `readSet`，范围外文档不做任何分类。
`EvaluateVerificationAsync` 修复前只查 `report.ScannedDocumentIds.Contains(item.TargetDocumentId)`、
快照与目标修订一致、无未解决高影响发现。于是一条 `semantic-candidate` 账项
（证据来源 = `volume-outline`，目标 = `chapter-0002`）可以被一份“范围只有 `chapter-0002`”的报告清掉。
`VerificationRecord.EvidenceRevisions` 来自调用方，面板若只填目标文档同样无感。

修复后每条证据来源都必须出现在 `report.ScannedDocumentIds` 或 `report.ReadSet` 里，
且报告快照里该文档的修订等于当前修订，否则 `review-report-missing-evidence:<documentId>`。

### C. “没跑成”被算成“已覆盖”

`SemanticCoverageComplete` 修复前的定义等价于“没有 `Unscanned` 账项”。但 `Unscanned` 只在
分析压根没进行时出现；扫描跑过但失败（模型不可用、输出不是 JSON、聚合未完成）都会被记成
`Uncovered` 并带上一个失败 reason。结果是：一次模型都没成功调用的计划，
`RepairPlan.SemanticCoverageComplete == true`，作者会把它当作“语义覆盖已确认”去批准。

修复后 `Uncovered` 只有在 reason 是 `semantic-scan-no-match` 时才计入覆盖；
覆盖缺口会拉低 `SemanticCoverageComplete`，`RescanAsync` 也据此把缺口语义账项重新排队。

### D. 伪造引用被说成“查过没命中”

`ParseSemanticCitations` 修复前对“文档在快照内但块号不存在”的引用返回 `null`（丢弃），
该文档随后落到 `semantic-scan-no-match`。模型编造块号因此与“真的查过、确实没有冲突”同义，
面板无法区分，重新扫描也不会重试。修复后这类文档进 `Unverifiable`，账项 reason 为
`semantic-candidate-unverifiable`（覆盖缺口 → 可重新扫描升级）。

### E. 清过的账项立刻又变成“待复核”

`IsLiveAsync`（读路径）与 `RevalidateAsync`（写入路径）对 `Synchronized` 账项都要求
`VerificationRecord.TargetRevisionVerified == item.BaselineRevision`。基线是**建账时**的修订，
修稿一旦推进目标文档，清账后的账项读出来就是
`NeedsVerification / evidence-changed-recheck-required`——账本按 revision 清项在“真的修过”的
账项上永远不成立，`/changes` 也永远不会把改动集移出未清清单。浏览器现场（
`novel-repair-approval-flow.test.mjs`）先复现了这一点：界面提示“已同步”，下一次读取又回到待复核。

修复：`ApplyVerificationAsync` 在清账成功时把 `BaselineRevision` 推进到 `TargetRevisionVerified`
（“钉在已验证修订上”）。钉住不等于永久放行：目标文档再前进一次，`IsLiveAsync` 立刻判定失效并降级。

## Counterexample（形式化）

`formal/lean/LongeFormal/Novel/ContinuityLedger.lean` 末节「按复核报告清账」。四个反例都用
`by decide` / `by simp` 在**修复前规则**下判定，随后给出修复后规则下的回归定理：

| 反例（修复前成立） | 回归定理（修复后） |
|---|---|
| `legacy_clearing_unreachable`（任意长度旧动作序列都到不了 `Synchronized`，归纳证明） | `fixed_clearing_reaches_synchronized`（一条序列就到）、`clearing_requires_a_consumer`（没有入口就到不了） |
| `legacy_partial_report_clears : clearsLegacyEvidence ⟨2,false,true⟩ ⟨needsVerification,2,2⟩ = true` | `fixed_partial_report_does_not_clear = false`、`fixed_full_report_clears = true` |
| `legacy_unrun_scan_claims_complete : coverageCompleteLegacy [(uncovered, notRun)] = true` | `fixed_unrun_scan_is_incomplete = false`、`fixed_no_match_counts_as_covered = true`、`unscanned_never_complete` |
| `legacy_forged_citation_masquerades_as_no_match`（与快照外文档同 reason） | `fixed_forged_citation_is_not_no_match`、`fixed_forged_citation_is_a_coverage_gap` |
| `legacy_cleared_repaired_item_is_not_live`（清账后 live 判定仍为 false） | `fixed_cleared_repaired_item_is_live`、`pinned_clear_downgrades_after_further_revision` |
| `legacy_waive_repaired_item_is_not_live`（豁免后 live 判定仍为 false） | `fixed_waive_repaired_item_is_live`、`pinned_waiver_downgrades_after_further_revision` |
| `old_model_baseline_gate_diverged`（**建模失真**：旧模型多出的基线前提，实现从来没有过） | `stale_baseline_does_not_block_clearing` |
| `legacy_waive_pins_the_revision_the_author_never_saw`（作者看到 r3、目标已到 r4，旧规则把 r4 一起豁免） | `stale_waiver_is_rejected`、`stale_waiver_leaves_the_item_unchanged`、`fixed_waive_repaired_item_is_live` |
| `carried_self_report_is_rejected` / `forged_self_report_does_not_clear`（夹带自报字段的请求 400 拒绝） | `accepted_requests_clear_identically`（合规请求的结论只由报告与账项决定） |

合成回归：`clearing_requires_reachable_evidence_and_coverage`
（一条动作序列就能到 `Synchronized` ∧ 报告读过证据 ∧ 覆盖完整且缺口不被当成完整）。

## Evidence（可复现）

修复前（`git stash push` 暂存 4 个 `src/` 文件后跑 `scripts/run-tests.sh Longe.Novel.Review.Tests`）：

```
失败: 3，通过: 91，总计: 94
RepairPlan_SemanticCoverageCompleteIsFalseWhenTheScanNeverRan
  Assert.False() Failure / Expected: False / Actual: True
Verification_ReportThatNeverReadTheEvidenceSourceCannotClearLedger
  Assert.NotEqual() Failure: Values are equal / Expected: Not Synchronized / Actual: Synchronized
RepairPlan_ForgedCandidateIsReportedAsUnverifiableNotAsNoMatch
  Assert.Equal() Failure: Strings differ
```

基线修复（只回退 `BaselineRevision` 那一行，其余 K1 修复保留）：

```
ClearingARepairedItemPinsTheLedgerToTheVerifiedRevision
  Assert.Equal() Failure: Values differ / Expected: Synchronized / Actual: NeedsVerification
```

豁免同类缺陷（只回退 `WaiveAsync` 的基线推进）：

```
WaivingARepairedItemPinsTheWaiverToTheCurrentRevision
  chapter-0001 豁免后应保持已豁免，实际是 NeedsVerification（evidence-changed-recheck-required）
```

豁免的并发缺口（只回退“豁免必须带回作者看到的修订”那一段，第二轮的“钉当前修订”保留）：

```
WaivingWithAStaleTargetRevisionIsRejectedAndLeavesTheLedgerAlone
  Assert.Throws() Failure: No exception was thrown
  Expected: typeof(Longe.Novel.Core.NovelException)
```

即：作者读到账项之后目标被推到 r2，旧规则仍然直接豁免成功，把作者没看过的 r2 一起放过。

修复后：`Longe.Novel.Review.Tests` 98/98、`Longe.Novel.Web.Tests` 70/70、
`Longe.Novel.Tools.Tests` 22/22、`client-novel` vitest 166/166、
浏览器 lane `novel-repair-approval-flow.test.mjs` 全流程通过。

### F. 豁免“修过的账项”立刻又变回待复核

`IsLiveAsync` 的 Waived 分支要求 `snapshot.DocumentRevisions[target] == item.BaselineRevision`，
而 `WaiveAsync` 只改状态、不推进基线。作者对一条“修稿已经推进过目标”的账项豁免后，读路径立刻把它
降级成 `NeedsVerification / evidence-changed-recheck-required`，改动集永远关不掉（和 E 同一类缺陷，
只是走的是豁免这条路）。

修复（第一轮）：`WaiveAsync` 在写豁免的同一事务里把 `BaselineRevision` 推进到**当前快照里的目标修订**，
豁免指纹按钉住后的账项计算（指纹含基线，否则读路径立刻判“证据变了”）。钉住不等于永久屏蔽：
目标文档再前进一次，豁免立刻失效。

### H. 豁免会把作者没看过的修订一并豁免（并发缺口，修复 F 引入）

F 的写法钉的是“**写豁免那一刻**快照里的目标修订”，而请求体里没有“作者看到的是哪一版”。
账项的 CAS 只护账项本身，护不住目标文档：作者看着冲突项时，后台批次或别的会话把目标从 r3 推到 r4，
作者点“豁免”就把 r4 也一起豁免了——他没有看过 r4 的改动。

反例（Lean，第二轮规则）：`legacy_waive_pins_the_revision_the_author_never_saw`
——作者看到 r3、目标已是 r4，旧规则把基线钉到 4，`liveWaived` 为真，r4 的改动被静默放过。

修复：`IContinuityService.WaiveAsync` 增加必填参数 `expectedTargetRevision`（作者看到的目标修订）。
与服务端当前快照不一致 → `novel/stale-revision`（409），**不写豁免记录、不改账项**；一致才钉在该修订上。
`impact-waive` 路由缺这个字段 → 400（延期不需要，按动作分别校验）；`RepairPanel` 在读冲突项的同时读一次快照，
为每条账项带回它的目标修订，409 时提示“目标稿件刚被修改，请刷新核对后再豁免”，**不自动重试**
（自动用最新修订重发等于替作者豁免没看过的改动）。回归定理：`stale_waiver_is_rejected`、
`stale_waiver_leaves_the_item_unchanged`、`fixed_waive_repaired_item_is_live`。

### I. 面板把“点击那一刻”的快照当成“作者看到的修订”（修复 H 没堵住的残余）

H 的第一版让步在于**面板取修订的时机**：`waiveConflicts` 是在点“豁免”那一刻才 `GET /snapshot`，
于是“读到冲突项之后、点豁免之前目标被改”的窗口里，面板读到的是新修订 r4 并原样发出，服务端校验通过，
r4 照样被豁免——H 想堵的窗口恰好没堵住，只是把“服务端替作者猜”换成了“面板替作者猜”。

反例（Lean，本轮）：`passing_the_click_time_revision_is_the_legacy_rule`
——`waiveWith it.currentRev it = some (waivePinned it)`：调用方把“当前修订”当成“作者看到的修订”传进来时，
修订校验恒等成立，语义退化成第二轮旧规则。服务端无法从参数里分辨它取自哪一刻，所以**取的时刻由调用方负责**。

修复：修订与账项**同一次刷新读出**——`/impact-items` 与 `/snapshot` 并列取，存进
`RepairPanel.targetRevisions`；点豁免发的是这份展示时读到的修订，刷新会把账项与修订一起重读；
409 后提示刷新，不复用该 requestId 的旧载荷。

组件测试反例（红，`repair.spec.tsx`，只把面板改回“点击时读快照”）：
```
AssertionError: expected { …(5) } to match object { impactItemId: 'item-a', …(1) }
- Expected
+ Received
  {
-   "expectedTargetRevision": 2,
+   "expectedTargetRevision": 3,
    "impactItemId": "item-a",
  }
```
修后同文件 167 项全绿（加载时快照 r2 → 之后变 r3 → 点豁免请求体仍带 2；409 只发一次并显示刷新提示）。

### G. 模型里的两处失真（评审发现）

- `clears` 多了一条实现里从来没有的前提 `v.targetRev == it.baselineRev`：`EvaluateVerificationAsync`
  只比较“目标修订 == 当前快照修订”，基线不参与。修稿推进过目标的账项因此被模型判成“永远清不了账”。
  已改成只比当前修订，并补 `old_model_baseline_gate_diverged` / `stale_baseline_does_not_block_clearing`
  一对（前者只证明“旧模型 ≠ 实现”，**不是**修复前的代码反例）。
- 可达性的两条定理原本是常量比较（`reachable consumersBefore = false` / `reachable consumersAfter = true`
  直接 `decide` 定义），等于只在读定义。已改成状态机：`LegacyAction` 逐条列修复前的账项动作与转移函数，
  `legacy_clearing_unreachable` 对**动作序列归纳**证明从任意“未同步”起点都到不了 `Synchronized`；
  修复后加上 `Action.verifyFromReview`（仍要求确有消费者入口），给出到达序列
  （`fixed_clearing_reaches_synchronized`）与“没有入口就到不了”（`clearing_requires_a_consumer`）。
  动作集只收会写账项状态的动作（`repair-approve` 只改范围授权、`review` 只产报告、`proposal` 只出草稿，
  都不在列）；生产代码里 `Synchronized` 只有 `ApplyVerificationAsync` 一处写入，这是归纳前提的生产侧依据。
- 自报字段原本按“参数忽略”建模（`deriveWithSelfReport` 直接丢掉参数，定理是 `rfl`），什么也没证明。
  已改成请求体 + 路由解析：`ClaimRequest` 带 `claimed*` 字段，`parseClaimRequest` 按
  `UnmappedMemberHandling.Disallow` 把夹带自报字段的请求判成 `none`（400），
  `carried_self_report_is_rejected` 证明一律被拒；`accepted_requests_clear_identically`
  证明被接受的请求其清账结论只由报告与账项决定。
- `pinned_clear_downgrades_after_further_revision` 原本用 `liveSynchronized (...) 4` 表达“目标再前进”，
  实际传的是“被验证修订 = 4”，并没有让目标前进。已改成把清账后账项的 `currentRev` 推到 4、
  被验证修订仍是 3 再判 live。

## 回放消费归因（第四轮取证：那条“多出来的模型调用”到底存不存在）

第四轮修掉清账超时时，先给车道尾部留了余量。余量能压住抖动，但掩盖了原因：车道里显式的
`/impact`、`/review` 次数是固定的，为什么有的运行会多消费一条回放应答？本节的取证结论是
**没有多出来**——消费次数是确定的，且没有“同一输入修订被重复扫描/复核”的路径。

做法：临时在 `ReplayLlm.GenerateAsyncStreaming` 的取队列处、`NovelContinuityService`（语义扫描）与
`NovelReviewService`（审校）调用模型前各加一行 `K1P` 探针（路由、剩余条数、提示词开头、requestId、
改动集、改动文档@修订、快照修订、审校 scope），跑 1 次正常运行 + 3 次**并行**（同一台机器跑三份宿主，
制造真实负载）后逐条对齐；探针已还原（`git diff src/Longe.Llm` 为空）。

四次运行的归因表（完全一致，9 次 routed 消费 + 1 次默认路由对话）：

| # | 操作 | 触发 | 输入 |
|---|---|---|---|
| — | 对话正文 | 首轮聊天 | 默认路由 `replay/replay-model`（独立队列） |
| 1 | 语义扫描 | `POST /impact`（`requestId=repair-impact`） | `character-shen@2`，快照 `chapter-0001@1` |
| 2 | 审校 | `POST /review`（`repair-recheck`，kinds=默认三项，max=1） | scope `chapter-0001`，快照 `@2/@2` |
| 3 | 审校 | 面板“复核并清账” chapter-0001 → `/review`（kinds=空，max=2） | scope `chapter-0001` |
| 4 | 审校 | 面板“复核并清账” character-shen → `/review` | scope `character-shen` |
| 5 | 语义扫描 | `POST /impact`（豁免轮，`repair-impact-waive`） | `character-shen@3` |
| 6 | 语义扫描 | `POST /impact`（延期轮，`repair-impact-defer`） | `character-shen@4` |
| 7 | 语义扫描 | `POST /impact`（未知覆盖轮，`repair-impact-unknown`） | `character-shen@5` |
| 8 | 语义扫描 | `POST /impact`（覆盖判定轮，`coverage-impact`，吃 ghost 候选） | `character-shen@2`，快照 `chapter-0001@1` |
| 9 | 审校 | 缺证据用例 → `/review`（`coverage-recheck-narrow`，max=1） | scope `chapter-0001` |

判定与依据：

- 每一次 routed 消费都能对上前一条 `K1P scan` / `K1P review` 探针，没有“没有来源的调用”；
  四次运行编号与输入一一对应，**没有重复 input**（同一 changeSet / 同一文档修订没有被扫两遍）。
- 保存、批准、清账、豁免、延期都不会触发后台模型调用：`AnalyzeImpactAsync` 里的
  `RevalidateAsync` 只把受影响的旧账项降级，不调模型；面板 `refresh()` 只有 GET。
- 两个入口各只有**一处** `model.GenerateAsync`，且都在**已落盘的 claim**（`claim:{requestId}` /
  `claim:{reportId}`）之后：同一 requestId 的并发或崩溃重放会先撞 claim，注释与代码都明确
  “本次绝不调用模型”，所以“同一输入被重复计费”在当前实现里不可达；出错的调用把 claim 落成
  unknown 并禁止自动重调。
- 面板 `verifyPending` 的签名含整份快照：两次点击之间快照变了会换新的 review requestId 再调一次——
  那时**输入不同**（新修订），属于合理的新调用，不是重复计费。
- 因此“多消费一条”的最可能来源不是多一次调用，而是**位置**：回放队列按位置取，车道每次加步骤
  都要重算条数。第四轮把尾部改成留余量正是针对这个脆弱点；余量保留，并已把本条写入车道注释。

未解：第四轮之前那次清账超时（等“已同步：chapter-0001”失败）没能复现（本轮 5 次 + 4 次取证共 9 次运行
全部通过），机制仍未坐实。现在等待失败会把面板提示与最近 `/review`、`/impact-verify` 应答写进
`clearing-diagnostics.json`，下一次复现即可定位。

## Residual

- `NovelReviewService.ReviewAsync` 仍只分类请求范围：越界的“未覆盖”上报依赖调用方把证据来源
  放进范围（面板已这么做），服务端只在清账时拒绝没读过的证据来源。
- 清账入口要求同分支，跨分支的账项仍需作者先切分支处理。
- `WaiveAsync` 保持 Human-only；Agent 只能清账、不能豁免，避免模型用豁免绕过欠账。
- （已修）`WaiveAsync` 不推进基线：见缺陷 F，已与清账一起修掉；`IsLiveAsync` 的两条分支
  现在都按“钉住的目标修订”判定。
- 豁免语义变更对**旧数据**是 fail-closed：升级前写入的“基线停在建账修订 + 目标已推进”的豁免，
  读出来会降级成待复核（作者需重新豁免一次）。pre-release 无兼容承诺，未做迁移。
- 豁免的并发窗口现在按真实语义闭合：`expectedTargetRevision` 是**面板展示账项时**读到的修订
  （不是点击时重读的快照），所以“作者读到账项之后目标被改”一定 409、不写豁免；
  “豁免成功之后目标又改”由读路径的 live 判定降级（豁免随即失效），不需要文档级 CAS。
- 浏览器 lane 目前只覆盖 REST 级的 409（`waiver-rejects-stale-target-revision`），**没有**覆盖
  “面板加载冲突项 → 后台改稿 → 界面点豁免 → 409 提示”的完整界面序列：这条路径需要一条**非作者提交**
  （同源冲突只在“旧的是作者、新的是 Agent/Task”时成立，`AutoSupersedes` 会让作者的新提交直接取代旧的）。
  本 lane 的所有提交都是作者身份；可行的补法是用 `novel_expand_setting`（Agent 工具、普通写、无
  `RepairOf`）提交一次 + 给本 lane 增配 production 模型路由，属于另一件事，未在本轮擅自扩大范围。
- 浏览器 lane 的回放队列是**审校与影响扫描共用的一条 FIFO**（同一 `provider/model`，按位置取）。
  第四轮在一次加了探针步骤的运行里实测过这种失败：队列被跑空后，清账那一步拿到
  `replay script exhausted for route replay/novel-review-fixture`，面板就一直不出现“已同步”，
  看起来像“慢”而不是“错”。这只证明了“队列耗尽 → 面板等不到已同步”这条症状链；
  第四轮之前那次超时是不是同一原因，仍按上节“未解”处理。现在尾部留了 `[]` 余量（`[]` 对审校=没有发现、对扫描=没有候选都成立），
  并在等待失败时把面板提示与最近 `/review`、`/impact-verify` 应答写进
  `clearing-diagnostics.json`。
