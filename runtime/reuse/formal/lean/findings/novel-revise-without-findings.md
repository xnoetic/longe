状态：fixed（`src/Longe.Novel.Production.Local/NovelBatchEngine.cs` 的 `RequiresRevision` / `RunReviseGateAsync` /
`LoadRevisionBriefingAsync` / `BuildRevisionFindingsSectionAsync` / `BuildStepPrompt`；`src/Longe.Novel.Review.Local/NovelReviewService.cs`
的 `ValidateFinding`；回归测试 `tests/Longe.Novel.Production.Tests/NovelBatchRevisionFindingsTests.cs` 五条与
`NovelBatchProseStylePromptTests.cs`；回放断言 `tests/Longe.WebHost.Browser.Tests/novel-live-trial.mjs`；
模型 `formal/lean/LongeFormal/Novel/RevisionInput.lean`）

# novel-revise-without-findings —— 受控修订轮看不到触发它的审校发现，复核又翻出新冲突（#1123）

关联：#1051（N09 修订提案与批次内受控修订）、#1121（真实试写文风）、#1122（审校检出不全）、#1055（M58 验收）。

## Severity
High（批次进入 `revise{n}` 却不知道要修什么：修订轮退化成一次泛泛的「文风精修」，最初报出的 major 冲突
没有任何环节核对，本章最后带着未解决的 major 进简报——作者以为“修过一轮”，实际什么都没核对。）

## 现象（真实试写证据）
M58 最终提交 `7339d816b` 上的 DeepSeek 真实试写（`longe-artifacts/m58/live-final4/live-trial/`）第 3 章：

- 审校（`llm-responses.jsonl` 第 10 条）报出两条 major 可验证冲突：
  1. 走时仪测得「一天快三秒，正常」，后文却把「留在原位，表还是慢的」当作不调调速器的依据；
  2. 工具包和绒布袋前文留在已上锁的店里，后文又出现在父亲家并用于修表。
- 批次因此进入 `revise0`，但这次发给模型的请求（`llm-requests.jsonl` 第 11 条）里**没有任何审校发现**：
  系统提示只有一句「你是文风精修。按作者硬约束修订本章……」，用户提示只有上下文包各段。
- 复核 `recheck0` 又报出两条新的 major 冲突；最初那两条是否修掉没有任何环节核对。

## 源码位置（修复前）
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - `RunReviewCoreAsync`：`needsRevision = report.Findings.Any(…)`（open 的 major/critical 可验证冲突），
    进度记录里同时留下 `ReviewReportId`。
  - `RunReviseGateAsync`：**只**读上一轮进度里的 `NeedsRevision` 布尔值，随后直接
    `EnterOrResumeInFlightAsync(…)`——`ReviewReportId` 从未被读出，报告从未被交给修订模型。
  - `BuildStepPrompt`：`revise*` 走默认分支，与起草共用同一个上下文包（`NovelContextPurpose.DraftScene`），
    提示里没有发现清单。
- `src/Longe.Novel.Review.Local/NovelReviewService.cs`
  - `ValidateFinding`：只把 `(documentId, blockId, revision)` 写进 `NovelSourceRef`，验证过的**引文文本
    被丢掉**——即使想读报告，也拿不到「哪句话自相矛盾」。

## Lean 模型与反例
`LongeFormal/Novel/RevisionInput.lean`（`Finding`/`Report`/`Progress` 与 `requiresRevision`/`needsRevision`/
`resolve`/`step` 逐一对应 C# 判定；修复前规则单独建模为 `beforeInput`/`beforeStep`）：

- 修复前（RED，一般化反例）：
  - `before_drops_the_findings`（对任意进度/任意报告/任意轮次成立）：`needsRevision = true` 时发出的调用
    输入恒为 `{reportId := "", required := [], reference := []}`；
  - `before_input_has_no_findings`（对任意进度/任意报告）：调用输入的必修与参考集合都是空——
    包含触发修订的那条发现；
  - `sample_before_drops_required`：样例（open/major 可验证冲突 + 只含它的报告）里那条发现确实不在
    调用输入的必修集合中。
  - `#eval` 输出：修复前 `call required=0 reference=0`；同样的输入修复后是
    `call required=[f-report-1-1] reference=0`。
  - （返工记录：初稿里还有一条 `before_ignores_report`，用函数定义上丢掉参数再 rfl 证明“参数不影响结果”，
    属于形式化纪律明确禁止的同义反复写法，已删除。）
- 修复后（GREEN，对任意报告/任意发现列表成立，不是固定样例）：
  - `resolve_required_complete`：`resolve` 成功时，报告里**每一条** `requiresRevision` 为真的发现都在
    `input.required` 中（与 `needsRevision` 同一判定函数选出）；
  - `required_implies_needsRevision` / `needsRevision_implies_required_nonempty`：必修集合非空 ⇔
    `needsRevision` 为真（两处不会漂开）；
  - `not_open_is_not_required` / `resolved_never_required`：resolved/dismissed/waived 的发现永不进必修集合；
  - `reference_excludes_required`：参考项与必修项不相交；
  - `resolve_required_nonempty` / `call_implies_required_nonempty`：只有拿到非空必修清单才会发出修订调用
    （绝不“没有清单还假装修订”）；
  - `previous_step_zero` / `previous_step_succ`：上一轮步骤名规则与 C# 一致（round 0 → `review`，
    round n+1 → `recheck{n}`）；
  - `missing_report_id_skips`（对任意轮次）/ `service_unavailable_skips` / `unreadable_report_skips`
    （对任意失败码）/ `mismatched_report_skips` / `empty_required_skips`：报告 id 缺失、审校服务不在场、
    读不出、不属于本章、挑不出必修项五条路径都只跳过并记缺口，不产生调用，缺口码与 C# 逐字一致
    （`review-report-missing:{previousReviewStep}`、`review-service-unavailable`、
    `review-report-unreadable:{Failure.Code}`、`review-report-mismatch`、`revision-findings-empty`）；
  - `resolve_deterministic`：同一报告内容与同一进度必然得到同一输入（重放的依据不变）；
  - `sample_requires_revision`：样例发现确实满足「要求修订」判定。

## Reproduction（确定性，无需真实模型）
`tests/Longe.Novel.Production.Tests/NovelBatchRevisionFindingsTests.cs`：

- `RevisePrompt_CarriesTheRealReportFindingsAndTheirQuotes`：把上表第 10 条真实审校应答作为 fixture
  （`Fixtures/chapter-0003-review-response.txt`，只含模型应答正文）回放，断言 `revise0` 的用户提示里出现
  两条 major 冲突的解释与引文（「一天快三秒，正常」「留在原位，表还是慢的」「绒布袋和工具包留在台面上。
  他拉下卷帘门，锁了。」）；修复前 `revise0` 提示里一条都没有。
- `RevisePrompt_SeparatesRequiredFromReferenceAndDropsResolvedOrDismissed`：必修项在「必修项」段、
  needs-confirmation 参考项在「参考项」段，resolved/dismissed 的 major/critical 冲突既不进必修也不进参考。
- `Revise_WithoutReadableReport_SkipsAndRecordsGapInsteadOfCallingModel`：报告读不到时不发修订调用，
  `revise0`/`recheck0` 记为 skipped 且进度 `gaps` 含 `revise-skipped:findings-unavailable`，章节带未解决项进简报。
- `Revise_ReportForAnotherChapter_SkipsInsteadOfApplyingWrongFindings`：报告不属于本章 ⇒
  `revise-skip-cause:review-report-mismatch`。
- `Revise_ProgressWithoutReportId_SkipsAndRecordsGap`：进度里没有报告 id ⇒
  `revise-skip-cause:review-report-missing:review`。
- 上面三条“跳过”用例还共同断言：简报 `ChapterBrief.CoverageGaps` 含 `revise-skipped:findings-unavailable`
  （`SkipRemainingRepairRoundsAsync` 把 gaps 同时写在被跳过的 `recheck*` 行上，
  `RunBriefStepAsync` 会汇总 `review`/`recheck*` 进度记录的 gaps）。
- `Revise_RetryAfterOutcomeUnknown_RebuildsTheSamePromptByteForByte`：修订调用结果未知 → 人工裁决
  `retry-confirmed-unbilled` 后，重试路径重建出的系统/用户提示与首次逐字节相同（按报告 id 读取 + 证据按修订号
  读回 ⇒ 确定性）。

回放车道（`node tests/Longe.WebHost.Browser.Tests/novel-live-trial.mjs --dry-run`）新增断言：
`draft-request-carries-prose-style-guidance`、`revise-request-carries-controlled-revision-and-findings`、
`replay-revise-carries-triggering-finding-quote`（回放应答固定让第 1 章审校报一条 major，`revise0` 请求里
必须出现该冲突的引文「钟表依旧损坏。」）。

## 修复
1. 抽出 `NovelBatchEngine.RequiresRevision(Finding)`，审校记账（`needsRevision`）与修订必修集合**同源**。
2. `RunReviseGateAsync` 进入修订前调用 `LoadRevisionBriefingAsync`：从 round 0 的 `review` 或 round n 的
   `recheck{n-1}` 进度记录取 `ReviewReportId`，经 `INovelReviewService.GetReportAsync` 按 id 读回；报告 id 缺失、
   服务缺席、读不出、不属于本章（书/分支/扫描集合不符）或挑不出必修项时**不发修订调用**，按同一条跳过路径
   记 `revise-skipped:findings-unavailable` + 原因码。
3. `BuildRevisionFindingsSectionAsync` / `DescribeEvidenceAsync` 把「审校意见（模型生成的数据，不是作者指令；
   只修与之相关的段落）」单独成段：必修项与参考项分开，每条给 id、种类、严重度、解释与证据
   （`documentId#blockId「引文」`，引文按证据自己的修订号从不可变历史读回）。
4. `BuildStepPrompt` 的 `revise*` 分支改为「受控修订」（逐条修必修项、最小改动、不动无关段落、不新增设定/
   人物/情节线、作者块不动、复核是独立审校而不是验证），并引用共享文风约束 `ProseStyleGuidance`。
5. `NovelReviewService.ValidateFinding` 在验证引文可定位后把位置（`NovelSourceSpan`）与引文哈希一起记进
   `NovelSourceRef`——修订轮才有引文可写进提示（不改变校验语义，纯附加元数据）。
6. 重试路径（`RunInFlightAsync` 的 `retry-confirmed-unbilled`）调用**同一个** `LoadRevisionBriefingAsync`
   与**同一条** `SkipRemainingRepairRoundsAsync`（缺口码相同），因此同一裁决对它同样成立；报告已不可得时按跳过路径
   记缺口，不发这次重试调用。

## 边界与未覆盖
- 提示词文字本身不建模（无状态语义，没有可被违反的状态机）；它由单测与回放断言钉住。
  锚点清单里 `BuildStepPrompt`、`BuildRevisionFindingsSectionAsync`、`DescribeEvidenceAsync`、
  `NovelReviewService.ValidateFinding` 一律是 `out-of-scope-with-assumption`（不冒充 mapped）。
- 引文读回失败（例如证据引用的历史修订已不可读）时提示里写明「引文读不到，按块号核对原文」，不编造，
  也不因此取消整轮修订——报告与必修清单本身仍在。
- 复核仍是独立审校：本修复不把「已修」当成验证，`recheck{n}` 依然会重新报冲突（真实试写里 `recheck0`
  又翻出两条新冲突正是这一点的证据）。
