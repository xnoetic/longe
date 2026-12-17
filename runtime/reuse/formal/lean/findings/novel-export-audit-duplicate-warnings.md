状态：fixed（回归测试 `Longe.Novel.Export.Tests.NovelExportTests.*` 新增 7 条用例（含 Theory 两个格式）；`dotnet test tests/Longe.Novel.Export.Tests` 40/40 全绿，修复前 6 条失败；Lean 回归 `LongeFormal.Novel.ExportCompletion` §14）

# novel-export-audit-duplicate-warnings —— 审定警告里当前未清账改动集与冻结/当前都有的豁免各出现两次（#1054）

关联 issue：#1054（写作模式 N12，完本全书验收快照与可追溯导出）；引入提交 `81f6a496b`。

## Severity
Low（只影响展示与导出清单：警告重复，门禁判定不受影响；blocking 没有重复，`FinalExportAllowed` / `WorkingDraftExportAllowed` 不变。无数据损坏，无静默放行。）

## C# location
- `src/Longe.Novel.Export.Local/NovelExportService.cs`
  - `BuildAuditAsync`：往 `warnings` 写「每条**当前**豁免 `豁免：…`」「各章正文缺失/空章/占位」「每个**当前**未清账改动集 `未清账改动集：…`」。
  - `AuditAsync`：以 `new List<string>(audit.Warnings)` 起步，又对「当前 ∪ 冻结时」未清账改动集 `outstanding`
    （已按 Ordinal 去重合并 `audit.OutstandingChangeSets` 与 `completion.OutstandingChangeSetIds`）**再写一遍**
    同样的 `未清账改动集：…` 警告，并对冻结快照里的每条豁免 `completion.Waivers` **再写一遍** `豁免：…`。
  - 这些警告随后进入 `SnapshotAudit.Warnings`、导出面板、`ExportAsync` 写入的 `ExportIntentBody.warnings`、
    回执 `ExportReceipt.Warnings` 与渲染出的导出正文（`RenderMarkdown` / `RenderText` 的「导出清单」）。
  - `BuildAuditAsync` 的另一个调用方（`CreateSnapshotAsync`）只读取 `OutstandingChangeSets` / `Waivers` /
    覆盖报告，不使用 `Warnings`，因此不受修复影响。

## Defect（修复前）
每个**当前**未清账的改动集在 `SnapshotAudit.Warnings` 里出现两次（`BuildAuditAsync` 一次、`AuditAsync` 并集循环一次）；
在冻结时与当前都存在的豁免同样出现两次（`BuildAuditAsync` 的当前豁免一次、`AuditAsync` 的冻结豁免一次）。
重复行会原样落进导出意图、回执和导出正文。

## 反例（最小）
`LongeFormal/Novel/ExportCompletion.lean` §14「审定警告去重（#1054）」，修复前规则 `legacyWarnings`
（基础警告后直接拼接并集行与冻结豁免行）：
- 基础警告已含 `未清账改动集：c1`，当前未清账 `[c1]`：该行在 `legacyAssemble … .warnings` 里出现 2 次
  （`example … .count (outstandingLine "c1") = 2 := by decide`）；
- 基础警告含 `豁免：f（理由）`，冻结豁免行也是它：出现 2 次（`example … = 2 := by decide`）。
同一输入在修复后规则 `fixedAssemble` 下恰好 1 次（`example … = 1 := by decide`）。

## 原因
`AuditAsync` 需要对「当前 ∪ 冻结」补齐未清账改动集与豁免（#1054 验收第 2 条：冻结时未清账、之后已关闭的改动集
仍须同时进 blocking 与 warnings），但直接往已包含当前项的 `BuildAuditAsync` 警告列表上追加，没有按字面去重。

## 修复
`AuditAsync` 在组装完 blocking 与 warnings 之后，按 `StringComparer.Ordinal` 对整个 warnings 列表去重
（显式循环 + `HashSet<string>`，保留首次出现顺序，基础列表自身重复也只留一份）。blocking 构造、
`AllDeclaredScopesChecked` / `FinalExportAllowed` / `WorkingDraftExportAllowed` 不变；`BuildAuditAsync` 的写入保留；
`ExportAsync` 追加的 `working-draft-export` 仍只加一次。

## Lean 模型 / 回归定理
`LongeFormal/Novel/ExportCompletion.lean` §14：
- 去重追加原语 `appendNew`：`appendNew_mem`（成员恰为已有 ∪ 新来）、`appendNew_nodup`、`appendNew_prefix`
  （已有部分保持在最前）、`appendNew_sublist`（结果是 `acc ++ ws` 的子序列，只丢弃不重排）；
- 警告组装：`audit_warnings_nodup`（最终列表逐字无重复）、`audit_warnings_members_preserved`（不丢不增）、
  `audit_warnings_subsequence`、`audit_warnings_keep_base_prefix`（基础列表无重复时原样留在最前）；
- 并集语义：`outstanding_union_in_warnings` / `outstanding_union_in_blocking`（当前或冻结的每个未清账改动集同时在
  警告与阻塞项里）、`outstanding_warning_exactly_once`、`frozen_waiver_exactly_once`（各恰好一次）；
- 门禁不变：`dedup_keeps_blocking`、`dedup_keeps_gate`（沿用 §4 的 `finalAllowed`）、
  `outstanding_still_blocks_final`（存在未清账改动集不放行审定成稿）。

## 抽象边界
- 警告/阻塞文本抽象成字符串列表，基础警告与基础阻塞视为 `BuildAuditAsync` 的不透明输出；
- 「首次出现顺序」由前缀保留 + 子序列两条定理与一个具体 `decide` 实例刻画，未证明与 `eraseDups` 的完全等式；
- 当前未清账 id 假设来自记录 id（唯一），`outstanding_*_exactly_once` 的"恰好一次"由整个最终列表无重复推出，
  不依赖该假设。

## C# 回归测试
`tests/Longe.Novel.Export.Tests/NovelExportTests.cs`：
- `Audit_CurrentOutstandingChangeSet_IsInBlockingAndWarningsExactlyOnce`
- `Audit_OutstandingBothAtFreezeAndNow_IsNotDuplicated`
- `Audit_ChangeSetOutstandingOnlyAtFreeze_StaysInBlockingAndWarningsOnce`（并集语义守卫；修复前后均通过）
- `Audit_WaiverAtFreezeAndNow_AppearsOnceInWarnings`
- `Audit_FrozenAndLaterWaivers_EachAppearOnce`
- `Export_WorkingDraftWithOutstandingChangeSet_ListsItOnceInReceiptIntentAndBody`（Txt / Markdown：回执 warnings、
  经 `OpenArtifactAsync` 读到的导出正文各恰好一行）

红 → 绿：未修复代码上 6 条失败（`Assert.Single() Failure: The collection contained 2 matching items`，
集合形如 `["未清账改动集：change-1", "未清账改动集：change-1"]`、`["豁免：finding-x（…）", "豁免：finding-x（…）"]`），
修复后 40/40 通过。
