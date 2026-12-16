# NV-019 混搭选向后卷纲种子沿用 base 候选的主角，与人物设定冲突（#1119）

> **状态：fixed（`src/Longe.Novel.Production.Local/NovelPlanningService.cs`、`src/Longe.Novel.Production.Local/NovelProtagonistName.cs`、
> `src/Longe.Novel.Production/PlanningContracts.cs`、`src/Longe.Novel.Production.Local/NovelContractDocument.cs`；
> 测试 `DecideDirection_MixedProtagonist_*` / `DecideDirection_NonMixed_OutlineSeedAndSheetStayOnBaseConcept` /
> `DecideDirection_NonMixedSelections_KeepDocumentBytes` / `NovelDirectionLiveReplayTests`）**

- **严重度**：高（开书第一步就把自相矛盾的计划交给作者：卷纲种子与人物设定各写一个主角，
  第一、二章章纲都自报 `directionImpact=major`，四章的 coverageGaps 都挂着同一条“主角姓名冲突”）。
- **真机证据**：`/Users/eanzhao/Code/longe-artifacts/m58/live-final4/live-trial/`
  - `direction.json`：`baseConceptId=set-d6fd09-concept-1`（《游丝》，主角陈默）、
    `protagonistFrom=[set-d6fd09-concept-2]`（《慢十五秒》，主角林致远）、
    `backgroundFrom=[set-d6fd09-concept-3]`（《表把》）。
  - `concepts.json`：候选 1 的 `firstThreeChapters[0]` 写“陈默在商场摊位上接到父亲递来的上海牌旧表……”，
    候选 2 的 `protagonist` 是“林致远，38岁，市区钟表行技师……”。
  - `AcceptanceReceipt.json`：`gates[].directionNotes` 第一条为“主角姓名在作者意图之间冲突：
    volume-outline 写“陈默”，protagonist-sheet 写“林致远””，第 1–4 章 `coverageGaps` 都含该条。

## 缺陷机制（修复前，`origin/main` 918b4bae9）

`NovelPlanningService.DecideDirectionAsync` 里：

- `protagonist = protagonistResolution?.Concept.Protagonist ?? baseConcept?.Protagonist`
  ——主角取被采纳的主角候选（正确）；
- `trialChapters = baseConcept?.FirstThreeChapters ?? [...]`
  ——卷纲种子**始终**取 base 候选的前三章（混搭时那三章写的是另一个主角）；
- `protagonist-sheet` 的欲望/缺口取 `baseConcept?.DesireGap`——混搭时那是**另一个主角**的动机；
- 契约 `clauses` 里没有任何一条说明“种子/人物/背景分别来自哪个候选”。

结果：系统没有静默吞掉冲突（章纲如实自报 major），但冲突本身是选向造出来的，
每章都要重新发现一次，作者拿不到一次性的来源说明。选向不调用模型，所以修复也不能引入模型调用。

## 修复

1. **确定性姓名替换（零模型调用）**：新增 `NovelProtagonistName.TryExtract` / `ReplaceInChapters`。
   姓名 = `protagonist` 文本里第一个分隔符（`，,、；;：:（(【[。.！!？?—/～~·` 与空白）之前的片段；
   为空、超过 8 字或含数字视为**提取失败**。混搭且两侧都取到姓名时，把种子章纲里的 base 姓名
   逐字替换成被采用主角的姓名（只换姓名，不改写章节事件）；提取失败或同名时不替换。
2. **新增契约条款种类 `ContractClauseKind.PendingDecision`**（渲染为 `## 待决项` / `pendingDecision`）：
   混搭时写一条 `clause-mix-seed-provenance`（`UserVerbatim=false`，`Origin` 为
   `base 候选 id + 主角候选 id + 背景候选 id`），说明种子/人物/背景各来自哪个候选、
   做了还是没做替换（含替换前后姓名与提取失败时的原文快照），并说明欲望/缺口取自人物候选。
   非混搭不写这条（输出与修复前逐字节一致）。
3. **欲望/缺口改取被采用的主角候选**（`protagonistConcept.DesireGap`）：混搭时 base 候选的
   `DesireGap` 描述的是另一个主角的动机，留着会再次造成“人物小传自相矛盾”。
   非混搭时两者同一个候选，输出不变。

## Lean

`LongeFormal/Novel/DirectionSeed.lean`（种子 = `lit`/`name` 片段序列；`decideLegacy` 是修复前真实规则，
`decideFixed` 是修复后规则）：

- 修复前反例（`#eval` 直读）：`(decideLegacy true counterexampleSeed counterexamplePromise).seed` =
  `[lit "第一章：", name "陈默", lit "…"]`、`clauses = [directionGate]`（`decideLegacy` 在 #1125 里多了
  核心承诺参数，其规则本身未变）；
  形式化为 `legacy_mixed_seed_knows_only_base_name`（种子里只有 base 主角、没有采用的主角、契约无待决项）。
- 修复后回归：
  - `fixed_mixed_seed_follows_adopted_protagonist`（同一选向下种子不再残留“陈默”、出现“林致远”、契约有待决项）
  - `rewrite_no_base_name` / `fixed_mixed_removes_base_name`（任意片段序列：替换后不再残留 base 姓名）
  - `rewrite_single_protagonist_consistent`（种子里只有 base 主角一个名字时，替换后所有姓名片段都等于人物设定姓名）
  - `rewrite_keeps_literals`（章节事件文本逐字不变）
  - `rewrite_maps_base_to_adopted`（被替换的姓名确实以采用姓名出现）
  - `rewrite_same_name_identity` / `fixed_same_name_keeps_seed`（两个候选同名时替换恒等、种子逐字保持）
  - `fixed_mixed_records_pending_decision`（混搭必写待决项，含提取失败分支）
  - `fixed_extraction_failure_keeps_seed`（提取失败时种子原样保留）
  - `fixed_nonmixed_unchanged`（非混搭输出与修复前逐字一致）

## 证据（本工作树）

- RED（旧源码，`git show HEAD:…NovelPlanningService.cs` 临时还原后跑新测试）
  `/Users/eanzhao/Code/longe-artifacts/m58-followups/1119/red-1119-replay.log`：
  `DecideDirection_LiveM58MixedChoice_RewritesSeedToTheAdoptedProtagonist` 失败于
  `Assert.DoesNotContain` —— `volume-outline` 仍是「第一章：陈默在商场摊位上接到父亲递来的上海牌旧表……」；
  同批的 `DecideDirection_NonMixedSelections_KeepDocumentBytes` 在旧源码上通过（非混搭逐字节不变是回归钉住，
  不是缺陷）。
- 更早一轮的 RED：`…/red-1119.log`（合成夹具的同三条混搭用例 + `#1124` 渲染用例）。
- 回放测试：`tests/Longe.Novel.Production.Tests/NovelDirectionLiveReplayTests.cs` +
  `Fixtures/concepts-live-m58.json`（live-final4 `concepts.json` 的三个候选原文，去掉适配器派生的
  `conceptId`，其余逐字）；同一混搭选择下 `trial-ch1` 由“陈默”变“林致远”，契约含新待决项，
  且同 requestId 重放结果与文档字节不变、换载荷仍 `request-conflict`。
- 渲染快照：`…/rendered-dump.txt`（同一混搭选择下的契约/卷纲/人物小传全文，含“未提取出姓名”分支）。

## 仍未解决 / 有意不做

- 替换是字符串级近似：若 base 主角姓名同时出现在另一个角色名字里，会被一起替换；这种情况只写进待决项，不引入模型判断。
- 种子章节**事件**仍来自 base 候选的故事线（混搭的语义就是“主方案故事线 + 借用人物”），
  事件是否仍成立由作者在待决项里确认，系统不擅自改写剧情。
- 后续（#1125）：本报告只修了**种子**；同一次混搭里契约硬约束 `clause-core-promise`
  仍写 base 候选的故事承诺（含 base 主角名），且种子没有章号。两处已由
  [NV-025](novel-direction-core-promise-and-seed-chapters.md) 修复，模型扩展为
  `LongeFormal/Novel/DirectionSeed.lean` 的 `promise` 字段 + `LongeFormal/Novel/TrialSeedRendering.lean`。
