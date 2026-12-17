# NV-008 创作契约正文被写成 JSON（中文全成 `\uXXXX`），经典阅读与上下文不可读

> **状态：fixed（`src/Longe.Novel.Production.Local/NovelContractDocument.cs`、`NovelPlanningService.DecideDirectionAsync`，测试 `DecideDirection_ContractDocumentIsReadableMarkdownWithVerbatimClauses` / `ContractDocumentRenderer_KeepsEveryClauseTextAndDoesNotEscape`）**

- **严重度**：高（作者在经典入口看到的“创作契约”不可读，且同一串进入 ContextPack 的作者硬约束，
  模型也拿不到可读中文）。
- **真机证据**：`/Users/eanzhao/Code/longe/artifacts/m58/development-stage4/opening/AcceptanceReceipt.json`
  的 opening 流程在 `novel-opening-flow` 第 107 行失败：契约文档块文本里匹配不到 `超能力`
  （实际是 `\u8D85\u80FD\u529B`）。
- **Lean**：`LongeFormal/Novel/ContractDocument.lean`
  - 回归定理：`document_keeps_text`、`document_contains_every_clause`、`document_length_matches`、
    `document_render_has_no_escape_prefix`、`provenance_marks_author`、`provenance_marks_inference`
  - 不可读反例抽象：`json_render_is_not_the_text`（JSON 渲染与原句不等）

## 缺陷机制（修复前）

`NovelPlanningService.DecideDirectionAsync` 直接把 `NovelEnvelopeJson.Serialize(contract)`
写进契约文档的 `contract-body` 块：

- `NovelEnvelopeJson` 用 `System.Text.Json` 默认编码，CJK 会被写成 `\uXXXX`；
- 这段文本同时是**经典入口的契约阅读正文**与 **上下文编译器的作者硬约束来源**；
- 结果：作者与模型都只能看到转义串，`超能力` 之类原句无法匹配/理解。

## 修复

- 新增 `NovelContractDocument.Render(CreativeContract)`：渲染 Markdown 正文
  （`# 创作契约` + 按条款种类分节），每条条款**原句逐字保留**，另起一行标注
  `条款 id / 种类 / 来源 / 作者原话|AI 推断`；不含任何 JSON 转义。
- `DecideDirectionAsync` 的契约块改用该渲染；**规范 JSON 序列化保持原样**，只继续用于 memo、
  幂等指纹与记录载荷（避免改变任何既有指纹），并有测试锁定“JSON 仍是 escaped、文档正文不是”。
- 其它 Planning 语义（候选/选向/契约修订与 Intent 基线/变体）未改。

## 证据

- 单测（真实 core）：契约文档正文以 `# 创作契约` 开头、包含 `用冷笔调`/`不使用：系统`/`故事承诺：`、
  含 `作者原话`/`AI 推断`/概念集合 id、不含 `\u` 与 JSON 对象前缀，块归属仍是 `AiManaged`。
- 渲染器单测：每条 clause 的 `Text` 与 `ClauseId` 都出现在渲染结果里，章节标题含硬约束/软偏好/方向关卡，
  且 `NovelEnvelopeJson.Serialize(contract)` 仍含转义（规范 JSON 未被改写）。
- Lean：见上；`lake env lean LongeFormal/Novel/ContractDocument.lean` 无错无警告，strict anchors PASS。

## 追加：#1124 正文“契约修订：r1”与文档修订号混淆

> **状态：fixed（`src/Longe.Novel.Production.Local/NovelContractDocument.cs`；测试
> `ContractDocumentRenderer_VersionLineDoesNotClaimDocumentRevision`）**

- **缺陷机制**：`NovelContractDocument.Render` 的头部行写 `- 契约修订：r{contract.Revision}`。
  `CreativeContract.Revision` 只在开书选向时生成（恒为 1），而**契约文档自己的修订号**会随作者
  写入（风格校准块等）前进到 r2；`contract-body` 块不会因为作者另写块而重渲，于是一份文档里
  同时存在“文档修订号 2”和正文“契约修订：r1”。
- **真机证据**：`/Users/eanzhao/Code/longe-artifacts/m58/live-final4/live-trial/llm-responses.jsonl`
  第 12 条——第 3 章复核的待确认项就是这行版本号（审校提示里基线写 `revision=2`）。
- **修复（只改渲染文字，不改 `CreativeContract` 数据与版本语义）**：头部行改为
  `- 契约版本：{Revision}（开书选向生成；文档修订号另计）`。作者原话条款仍逐字保留。
- **Lean**（`LongeFormal/Novel/ContractDocument.lean`）：新增 `VersionLine`
  （`label` / `revision` / `disclaimsDocumentRevision`）、`claimsDocumentRevision`、
  `consistentWithDocument`：
  - 修复前反例：`#eval consistentWithDocument (legacyVersionLine 1) 2` = `false`，
    形式化为 `legacy_line_contradicts_document_revision`；
  - 回归：`version_line_consistent_with_any_document_revision`（对**任意**文档修订号都相容）、
    `version_line_does_not_claim_document_revision`、`version_line_keeps_contract_revision`、
    `version_label_text`。
