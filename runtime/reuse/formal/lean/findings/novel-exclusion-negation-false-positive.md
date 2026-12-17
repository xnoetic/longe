# NV-009 排除项子串匹配把“没有超能力”判成违反排除，正常现实开书被卡在方向关卡

> **状态：fixed（`src/Longe.Novel.Production.Local/NovelExclusionMatcher.cs` + `NovelPlanningService.DecideDirectionAsync`，测试 `ExclusionMatcher_DistinguishesNegationFromPositiveMention` 等）**
>
> **后续**：本条“收紧”在真实试写上过度——排除词后面并列另一个否定项（`无 A、无 B`）被误判为违反，见 [NV-011](novel-exclusion-parallel-negation-tail.md)。

- **严重度**：高（正常方向选择返回 409 `needsDecision`，从零开书无法继续）。
- **真机证据**：`/Users/eanzhao/Code/longe/artifacts/m58/development-stage4b/production/AcceptanceReceipt.json`：
  production browser fixture 的候选 `minimalWorldRules = ["现实沿海小城，没有超能力"]`、
  作者 `excluded = ["超能力"]`，`DecideDirection` 返回 needsDecision（409）。
- **Lean**：`LongeFormal/Novel/ExclusionMatching.lean`
  - 回归定理：`explicit_negation_not_violated`、`positive_mention_violates`、
    `mixed_negation_and_positive_violates`、`double_negation_counts_as_positive`、
    `detached_negation_is_positive`、`negation_elsewhere_does_not_excuse`、`not_mentioned_not_violated`

## 缺陷机制（修复前）

`NovelPlanningService.DecideDirectionAsync` 把候选承诺/冲突/机制/世界规则拼成一个字符串，
对每个排除项做 `text.Contains(excluded)` 子串匹配：只要词出现即判冲突。于是

- `没有超能力` 命中 `超能力` → 误判违反（fixture 的失败）；
- 反向也危险：任何“禁止超能力”的写法都会被误伤。

## 修复

新增 `NovelExclusionMatcher.Evaluate(text, term)`：

1. 按句末/分句标点与换行切分，只在**出现排除词的那个分句**里判定修饰语；
2. 排除词之前（16 字符窗口）存在否定标记（没有/沒有/禁止/不使用/不采用/不含/不得/不要/勿/无…），
   且标记与排除词之间只隔连接词（出现/使用/包含/设定/存在/任何/的/等/与/和…）→ 记为 negated；
   排除词之后紧跟“被禁止/不存在/不出现”等 → 同样 negated；
3. 双重否定（不是没有/不能没有/并非没有/绝不没有…）→ 按正向处理，不能误放行；
4. 否定作用在别的成分上（“虽然禁止暴力但要写超能力”）→ 按正向处理（仍需作者决策）；
5. 结论：出现任一正向提及 → **violated**（NeedsDecision）；只有否定 → 不冲突；完全没提 → 不冲突。

`DecideDirectionAsync` 改用该判定，其它 Planning 语义（候选、选向、契约修订/Intent 基线、变体）不变。
这是保守的确定性规则匹配：不声称自然语言语义证明，也不引入任何模型/付费判断。

## 收紧（Lead 复核补充）

仅“出现否定/前置否定”不足以豁免。只有**完整、明确的约束表达**才放行：

- `没有超能力` / `没有超能力的世界` / `超能力被禁止` / `超能力不存在` → 不冲突；
- `超能力不存在限制`（改写为“没有限制”）、`超能力被禁止但主角偷偷使用`（附加了使用事实）、
  `没有超能力是不可能的`（否定被再否定）、`主角没有超能力，是个普通人`（附加内容）→ 仍需作者决策。

实现上：后置否定只消耗自己的标记，剩余部分必须是空或仅收尾词（的/了/等/而已/的世界…）；
前置否定同样要求排除词之后收住；双重否定一律按正向。

## 证据

- 单测：明确否定不冲突；正向冲突；同文本否定+正向仍冲突；双重否定不放行；
  收紧项（不存在限制 / 被禁止但偷偷使用 / 没有是不可能的 / 附加内容）均交决策；
  “禁止出现超能力/超能力被禁止”不冲突；“虽然禁止暴力但要写超能力”仍冲突；未提及不冲突。
- 真实 core 集成：现实题材候选（世界规则“现实沿海小城，没有超能力”）+ `excluded=["超能力"]` →
  `Adopted`；同一 fixture 把规则改成“主角拥有超能力” → `NeedsDecision`。
- Lean：见上；strict anchors PASS。
