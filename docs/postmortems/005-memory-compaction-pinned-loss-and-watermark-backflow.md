# 005 - 统一记忆压缩后置顶失忆、总预算超支、围栏逃逸与检索水位漏抬升

日期：2026-12-25 | 来源：#212、#213 / PR #221 / 3dc59065 | 模块：Memory / AgentCore | 相关规则：Memory R-1、R-3、R-4、R-6，D-102、D-107

## 现象

M11 统一记忆系统二轮评审中暴露出四处叠加边界缺陷：

1. 会话发生压缩后，压缩点之前的置顶核心记忆快照未重新冻结，导致后续轮次丢失置顶记忆；会话中途新置顶或改写置顶也会出现重复注入或取消置顶未及时剔除。
2. `min(32 KiB, 10%)` 记忆预算只校验单轮新增召回，未计入已在途的置顶与历史回放快照，多轮累计后可超出总预算。
3. 记忆正文或时间锚定若含 `</personal_memory>`、`<system>` 或原始换行符，可逃逸出非授权围栏或伪造条目行。
4. `search_past_sessions` 检索命中高敏过往会话时未单调抬升当前会话的敏感水位，后续切低信任外部模型不会被整轮阻断。

## 原因

- `MemoryPromptProjector` 在压缩点仅清空召回扣重集合，未按 `LastCompactionSummarySeq` 舍弃旧快照并重算置顶基线，且预算账本未对「置顶 + 历史回放 + 当轮新增」做累计核算。
- 渲染记忆正文与时间锚定时直接拼接原始字符串，缺少尖括号转义与换行折叠。
- `SessionArchiveSearchService` 返回过往会话摘录时未向会话水位状态机回灌最高命中敏感等级；规则口径在二轮评审前也尚未由所有者统一拍板。

## 修法

所有者裁定 D-107 后，提交 `3dc59065`（PR #221）在 `MemoryPromptProjector.cs` 与 `SessionArchiveSearchService.cs` 落地修复：

- 压缩点之后丢弃旧快照并干净重冻结置顶核心；会话中途置顶/编辑统一落为 `Pinned` 快照并经统一实时剔除门校核。
- 按 D-107 强制累计总预算 `min(32 KiB, floor(EffectiveMaxInput × 10%))`，超额先收紧当轮新召回、再按最老顺序淘汰历史快照。
- 新增 `SanitizeFenceText` 对记忆正文、标题与时间锚定转义 `<`/`>` 并折叠换行，阻断围栏逃逸。
- 过往会话检索排除当前会话并在命中高敏记录时同步抬升会话水位，且同样经围栏清洗。

## 防再犯

- 回归测试：`tests/Longe.Agent.Core.Tests/MemoryProjectionAndArchiveTests.cs` 中的 `Projector_P1_P2_P3_P11_P12_MidSessionPinCumulativeBudgetCompactionPinnedFenceEscapeAndCategoryEdit` 与 `PastSessionSearch_P7_P8_P11_ContextWindowExcludesCurrentSessionRaisesWatermarkAndEscapesFence`。
- 相关形式化向量对拍：`formal/vectors/memory-policy-vectors.json`。
