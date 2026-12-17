状态：fixed（`src/Longe.Novel.Production.Local/NovelExclusionMatcher.cs` 的 `IsNegatedBefore` / `IsCleanTail` /
`IsCleanImmediate` / `IsNegationUnit` / `IsPlainItem` / `IsPlainItemChain`；回归测试 `NovelPlanningTests` 的
`ExclusionMatcher_*` 与 `DecideDirection_*`；模型 `formal/lean/LongeFormal/Novel/ExclusionMatching.lean`）

# NV-011 排除项判定把「逐项否定的并列」误判为违反，真实试写卡在方向关卡

关联：#1055（M58 验收）、#1048。前置报告：[NV-009 排除项子串匹配把“没有超能力”判成违反排除](novel-exclusion-negation-false-positive.md)——本缺陷是那轮“收紧”（只放行完整否定表达）引入的过度收紧。

## 当前状态（先读这一节）

本报告按时间记录了四轮修复。**最终规则以第三轮（NV-018）与第四轮（C1–C3）为准**；前两节里的
「统摄式否定仍判违反」等边界已被后续轮次推翻，`exemptsLegacy`、`parallelNegationTail`、`#eval!`
等名字属于早期模型版本，现行模型分别对应 `exemptsOriginMain` / `exempts`、`Hit` / `Tail` 与 `#eval`。

最终判定的要点：否定标记（含「不出现/不写/不存在/严禁…」与紧贴的光杆「不」）作用到排除词，
或「标记 + 普通并列项 + 列表连接符」链作用到排除词，或后置否定（「超能力被禁止」）；紧前若是双重否定、
情态、部分量化前缀，或正反问、「别的」，一律挡住；尾巴只接列表连接符后的合格普通项与逗号后的
否定单元。Lead 落地前用最终 DLL 复核：前两次真实试写的 45 条 DeepSeek 概念文本 × {超能力, 穿越}
零误判，约 150 条对抗句全部符合预期。

仍保留的已知保守边界（方向是“多问作者”，不会静默放行）：

- 「所有人没有 X」以量化前缀「有人」结尾而被挡（「所有人都没有 X」不受影响）；
- 排除词是更长名词的前缀时，名词后缀不是允许收尾：排除「超自然」时「无超自然力量」「故事里不存在超自然力量」
  仍判违反（排除「超自然力量」时判否定）；「无穿越者」同理；
- 否定标记离排除词超过 16 字的窗口、或链里夹了超长/含禁止词的项，按未附着处理；
- 「禁止一切穿越」「没有人穿越」「不让穿越」这类标记表与连接词表外的写法仍判违反；
- 同义改写（「主角觉醒能力后飞天」）不在判定范围内。

## 结论（第一轮，历史记录）

排除词后面跟着**另一个并列的否定项**（模型最常写的 `无 A、无 B、无 C`）时，`IsCleanTail` 把
`、无巧合性奇迹` 当成“改写语义的尾巴”，于是整句判违反，选向稳定 409 `novel/gate-required`。
真实用户在现实向开书上无法选向。修复只放宽这一种形状：尾巴 = 紧接段（仍须是 `AllowedTails`）
+ 零个或多个「分隔符（`、`／`，`／`,`）+ 以 `NegationsBefore` 否定标记开头的单元」；
零个单元时与收紧前**完全一致**，非否定单元／双重否定开头／统摄式否定仍保持违反。

## Severity

High（真实供应商上功能不可用：开书概念已成功，选向必然要求作者决策，且每次重试同样失败）。

## 真机证据

M58 收尾在 `0e8cecacf` 上跑 DeepSeek 真实试写，选向 `POST /api/novel/live-trial/direction` 返回 409：

```json
{"status":"needsDecision","contradictions":[{"topic":"排除「穿越」","optionA":"不使用：穿越",
 "optionB":"游丝 的核心承诺包含该要素","source":"set-d6fd09-concept-1"}],
 "error":{"code":"novel/gate-required","message":"存在互斥约束，请决定创作方向"}}
```

作者简报 `excluded: ["超能力","穿越"]`。被判违反的候选（真实 DeepSeek 输出）`minimalWorldRules` 第一条：

```
当代普通城市，无超自然、无穿越、无巧合性奇迹。
```

另外两个候选写的是「当代南方小城，无超自然、无穿越。」「当代北方工业城市，无超自然、无穿越。」——
都**没有**被判违反；差别只在「无穿越」后面还跟着一个并列的否定项「、无巧合性奇迹」。

## 缺陷机制（修复前）

`Evaluate` 按 `。！？；;!?\n\r` 切分句，排除词「穿越」所在分句是
`当代普通城市，无超自然、无穿越、无巧合性奇迹`；前置否定「无」紧贴排除词 → `attached`；
排除词之后的余下文本 `、无巧合性奇迹` 在旧 `IsCleanTail` 里剥掉前导分隔符后得到
`无巧合性奇迹`，不在 `AllowedTails`（空/的/了/等/而已/的世界…）里 → 尾巴不完整 → `Violated`。

`AllowedTails` 的本意是拦「超能力不存在限制」「超能力被禁止但主角偷偷使用」这类改写排除词语义的
尾巴；并列的下一个否定项不是改写，而是另一条约束。

Lean 侧反例（旧规则，`#eval!` 原文）：

```
#eval! tailCompleteLegacy parallelNegationTail    -- false   （紧接段为空 + 一个否定单元 → 旧规则判不完整）
#eval! exemptsLegacy true parallelNegationTail    -- false   （于是这一句的“否定”不豁免 → 违反）
```

单测 RED（修复前跑新用例，`/Users/eanzhao/Code/longe-artifacts/m58/l3/l3-red-exclusion.log` 原文）：

```
  失败 Longe.Novel.Production.Tests.NovelPlanningTests.ExclusionMatcher_ParallelNegationTail(text: "当代普通城市，无超自然、无穿越、无巧合性奇迹。", excluded: "穿越", expected: NegatedOnly) [< 1 ms]
  错误消息:
   Assert.Equal() Failure: Values differ
Expected: NegatedOnly
Actual:   Violated
  失败 Longe.Novel.Production.Tests.NovelPlanningTests.DecideDirection_RealWorldRulesWithParallelNegations_IsAdopted [701 ms]
  错误消息:
   Assert.IsType() Failure: Value is not the exact type
Expected: typeof(Longe.Novel.Production.DirectionDecision+Adopted)
Actual:   typeof(Longe.Novel.Production.DirectionDecision+NeedsDecision)
失败!  - 失败:     3，通过:     6，已跳过:     0，总计:     9，持续时间: 855 ms - Longe.Novel.Production.Tests.dll (net10.0)
```

（第三条失败是同一条用例的另一行 `无穿越，无系统，无金手指`，同样期望 `NegatedOnly` 得到 `Violated`。）

## 修复后的尾巴规则（`IsCleanTail` 的确切表述）

1. 先剥掉排除词之后的句末标点与空白（**不**剥 `、`／`，`／`,`——它们是并列单元的边界）；
2. 按 `、`／`，`／`,` 切成单元表，`units[0]` 是**紧接段**，必须仍属于 `AllowedTails`（含空）；
3. `units[1..]` 的每个单元都必须以 `NegationsBefore` 里的否定标记开头（如「无巧合性奇迹」）；
4. 满足 2+3 即尾巴完整（后续单元的个数不设上限）。

其余规则一律不变：分句切分、16 字符窗口、`AllowedConnectors`、`NegationsAfter`、
`DoubleNegationPrefixes`、`AllowedTails` 词表都未改动；`NovelPlanningService.DecideDirectionAsync`
不需要改（它只调用 `Violates`），提示词与试写脚本未改。

## 保守边界（本次刻意不放宽，仍判违反）

- 后续单元不以否定标记开头：`无穿越、主角偷偷使用`、`无穿越，主角有超能力`；
- 后续单元以双重否定开头：`无穿越、不是没有系统`（「不是」不在 `NegationsBefore` 里）；
- 一个否定统摄整串：`没有超能力、穿越和系统`（排除词之前不是“紧贴的否定”，本次不猜）；
- 排除词在尾巴里再次出现：`无穿越、有穿越的设定`——尾巴判定先因「有穿越的设定」不是否定单元失败，
  即使不失败，外层循环也会对那一次出现单独判定（从不被尾巴吞掉）；
- 紧接段本身不合法：`超能力不存在限制`、`超能力被禁止但主角偷偷使用`、`没有超能力是不可能的`。

## Lean（`LongeFormal/Novel/ExclusionMatching.lean` 尾巴一节重建）

建模：`Tail`（`immediateOk`：紧接段是否属于 `AllowedTails`；`unitsNegated`：每个后续单元是否以否定标记开头）、
`tailCompleteLegacy`（单元表必须为空）、`tailComplete`（每个单元都必须为真）、
`exempts`（否定 且 尾巴完整）、`exemptsLegacy`（旧规则的豁免）。

新增/更新定理：

- 反例：`legacy_rejects_parallel_negation_unit`（rfl）、`legacy_violates_on_parallel_negation_unit`（rfl）；
- 修复后：`parallel_negation_unit_is_complete`（rfl）、`parallel_negation_unit_exempts`（rfl）；
- (a) 保守扩展：`tail_complete_extends_legacy`、`exempts_extends_legacy`（无后续单元时新旧规则同结论）；
- (b) 非否定单元：`non_negated_unit_not_complete`、`non_negated_unit_not_exempt`；
- (b′) 紧接段不合法：`incomplete_immediate_not_complete`；
- (c) 正向提及：`positive_not_exempt`（尾巴再完整也不豁免）；
- 保留前置结论：`incomplete_tail_not_exempt`、`complete_negation_exempts`、`all_negated_units_complete`。

`#eval!` 修复后原文：`tailComplete parallelNegationTail → true`、`exempts true parallelNegationTail → true`、
`tailComplete ⟨true, []⟩ → true`、`tailComplete ⟨true, [false]⟩ → false`、
`tailComplete ⟨true, [true, true, true]⟩ → true`。

## 验证

- 单测 RED：`失败: 3，通过: 6，总计: 9`（见上）；
- 单测 GREEN：`--filter "FullyQualifiedName~ExclusionMatcher|FullyQualifiedName~DecideDirection"` →
  `已通过! - 失败: 0，通过: 35`；整项目 `scripts/run-tests.sh Longe.Novel.Production.Tests` 见提交说明；
- 端到端：`DecideDirectionAsync` + 真实世界规则原文 + `excluded = ["超能力","穿越"]` → `Adopted`；
- `npm run formal:check`、`cd formal/lean && lake build`、`npm run brand:check` 全绿（strict anchors 认领新定理）。

## 追加：同一缺陷的第二轮放宽（规则 A–D，Lead 复核 4 份真实输出后）

第一轮只放宽了「逐项否定的并列」一种形状。Lead 随后逐句复核 4 份真实 DeepSeek 输出里的
`minimalWorldRules`，发现带排除项的句子还有 4 种写法仍被判违反（否定动词不在词表、光杆「不」、
列表连接符接普通并列项、前置统摄式否定）。因此本轮把「附着」和「尾巴」都建成单元序列，
并补上概念提示词约束（D）。

### 5 句真实原文与判定（每个都同时试「超能力」与「穿越」）

| # | 原文（逐字） | 排除「超能力」 | 排除「穿越」 |
|---|---|---|---|
| 1 | `当代普通城市，无超自然、无穿越、无巧合性奇迹。` | `NotMentioned` | `NegatedOnly` |
| 2 | `全部现实，无任何超常元素；不出现奇迹、不作梦、不穿越。` | `NotMentioned` | `NegatedOnly` |
| 3 | `不出现超能力、梦境预言、神秘顾客或癌症奇迹。` | `NegatedOnly` | `NotMentioned` |
| 4 | `不写超能力、梦境或巧合认亲。` | `NegatedOnly` | `NotMentioned` |
| 5 | `不出现超能力、灵异或黑恶势力夸张威胁。` | `NegatedOnly` | `NotMentioned` |

### 规则 A：否定标记词表补 11 类写法 + 光杆「不」

`NegationsBefore` 新增「不出现／不出現／不写／不寫／不涉及／不依赖／不依賴／不用／不靠／避免／
杜绝／杜絕／拒绝／拒絕／绝无／絕無／毫无／毫無」。「不」本身不进词表：光杆「不」**只在紧贴排除词时**
算否定（`不穿越` 算），中间隔任何字都不算（`不断穿越`、`不只是穿越`、`不能穿越` 仍判违反）；
双重否定前缀照旧先看（`不是不穿越` 判违反）。

### 规则 B：尾巴按连接符分两类

尾巴 = 紧接段（仍必须是 `AllowedTails`）+ 零个或多个单元；单元按**前面的连接符**判定：

- 逗号类（`，`／`,`）：只接「以否定标记开头的单元」（`无穿越，无系统，无金手指`）；
- 列表类（`、`／`或`／`和`／`与`／`與`／`及`／`以及`／`或者`）：还接**普通并列项**，
  普通项须 ≤ 12 字且不含 `但 却 卻 而 然而 可是 只是 不过 不過 仍 还是 還是 会 會 能 可以 有 是 要
  让 讓 使 拥有 擁有 获得 獲得 变成 變成 成为 成為 偷偷`；最后一项可带一个 `AllowedTails` 收尾
  （`梦境等`／`梦境之类`）。

### 规则 C：前置统摄式否定

否定标记与排除词之间若是「普通并列项 + 列表连接符」链（`不写梦境、超能力`、`没有魔法与超能力`），
排除词同样按被否定处理；普通项约束与 B 相同，且只认 B 的列表连接符（逗号不构成链）。

### 规则 D：概念提示词直接约束

`NovelPlanningService.ConceptSystemPrompt(count)` 追加一句：作者排除的元素不要出现在
`storyPromise`／`coreConflict`／`sustainMechanism`／`minimalWorldRules` 里，**否定句也不要写**，
排除项单独写进创作契约——让模型根本不把排除项写进候选，比事后判定更早、更省作者决策。

### 必须仍是违反（新增的保守回归）

- `不出现超能力、主角会飞`（普通项含「会」）；
- `不写梦境、超能力是主线`（普通项含「是」；同时 `梦境` 的尾巴也不完整）；
- `没有魔法、超能力却无处不在`（普通项含「却」）；
- `无穿越，主角有超能力`（逗号类不接普通项）；
- `不断穿越`／`不只是穿越`／`不能穿越`／`不是不穿越`；
- `超能力被禁止但主角偷偷使用`（紧接段不合法）；
- `没有超能力、穿越和系统`：首项「超能力」含「能」，不是合格的普通并列项，前置链不成立
  （已知的保守边界：含「会／是／有／能」等字样的首项会让整条统摄否定判违反）。

### Lean（`ExclusionMatching.lean`：附着与尾巴都建成单元序列）

- `Seg`（`negated` / `plain` / `bad`）+ `Link`（`comma` / `list`）+ `segOk`（逗号类只接否定单元，
  列表类两类都接，`bad` 一律不接）；
- `Tail`（`immediateOk` + `units : List (Link × Seg)`）、`tailCompleteLegacy` / `tailComplete`；
- `Prefix`（`marker` / `bareNegation` / `doubleNegation` / `gapOk` / `chain`）、`chainOk`、
  `attachesLegacy` / `attaches`、`exemptsLegacy` / `exempts`；
- 5 种形状各自的旧规则反例 + 修复后豁免：
  `legacy_rejects_shape1` / `shape1_exempts`、`legacy_rejects_shape2` / `shape2_exempts`、
  `legacy_rejects_shape3` / `shape3_exempts`、`legacy_rejects_shape4` / `shape4_exempts`、
  `legacy_rejects_shape5` / `shape5_exempts`、`legacy_rejects_prefix_chain` / `prefix_chain_exempts`（全部 `rfl`）；
- 保守扩展：`tail_complete_extends_legacy`、`attaches_extends_legacy`、`exempts_extends_legacy`；
- 不合格项永不豁免：`all_segOk_false_of_member`、`bad_unit_not_complete`、`bad_unit_not_exempt`、
  `comma_plain_not_complete`、`comma_plain_not_exempt`、`chain_bad_unit_not_attached`；
- 正向／双重否定永不豁免：`positive_not_exempt`、`double_negation_never_exempt`、
  `double_negation_never_exempt_general`、`incomplete_immediate_not_complete`、
  `incomplete_tail_not_exempt`、`complete_negation_exempts`、`list_units_complete`、
  `plain_items_after_list_complete`。

`#eval!` 原文（旧规则 / 新规则，成对）：

```
exemptsLegacy markerPrefix shape1Tail      false    exempts markerPrefix shape1Tail      true
exemptsLegacy barePrefix noTail            false    exempts barePrefix noTail            true
exemptsLegacy markerPrefix shape3Tail      false    exempts markerPrefix shape3Tail      true
exemptsLegacy unlistedMarkerPrefix shape45Tail false exempts markerPrefix shape45Tail    true
exemptsLegacy markerPrefix shape45Tail     false    exempts markerPrefix shape45Tail     true
exemptsLegacy chainPrefix noTail           false    exempts chainPrefix noTail           true
exempts positivePrefix noTail              false
exempts doublePrefix noTail                false
```

### RED / GREEN（第二轮，新增用例）

RED（把 `src/` 还原到基线后跑新用例，`/Users/eanzhao/Code/longe-artifacts/m58/l3/l3-red-expanded.log`）：

```
  失败 ...ExclusionMatcher_ModelPhrasingVariants(text: "主角不穿越。", excluded: "穿越", expected: NegatedOnly)
Expected: NegatedOnly
Actual:   Violated
  失败 ...ExclusionMatcher_ModelPhrasingVariants(text: "没有魔法与超能力", excluded: "超能力", expected: NegatedOnly)
  失败 ...ExclusionMatcher_ModelPhrasingVariants(text: "不写超能力、梦境或巧合认亲。", excluded: "超能力", expected: NegatedOnly)
  失败 ...ExclusionMatcher_ModelPhrasingVariants(text: "不出现超能力、灵异或黑恶势力夸张威胁。", excluded: "超能力", expected: NegatedOnly)
  失败 ...DecideDirection_EveryRealWorldPhrasing_IsAdopted
Expected: typeof(Longe.Novel.Production.DirectionDecision+Adopted)
Actual:   typeof(Longe.Novel.Production.DirectionDecision+NeedsDecision)
失败!  - 失败:    15，通过:    48，已跳过:     0，总计:    63
```

GREEN（`/Users/eanzhao/Code/longe-artifacts/m58/l3/l3-green-expanded.log`）：

```
已通过! - 失败:     0，通过:    63，已跳过:     0，总计:    63，持续时间: 2 s - Longe.Novel.Production.Tests.dll (net10.0)
```

端到端：`DecideDirectionAsync` 三个候选分别写上面第 1／2／3 句原文的世界规则（base + `protagonistFrom` +
`backgroundFrom`），`excluded = ["超能力","穿越"]` → `Adopted`。

---

# 第三轮（NV-018）：两个方向都还在错——假阴性与假阳性同时存在

状态：fixed（`IsNegatedBefore` 的紧前缀分类 E1–E3、`IsPlainItem` 的名词豁免与标点表 F1–F3、
`IsNegationUnit`／`IsCleanImmediate` 的尾巴口径 F4、`Evaluate` 的后置否定与尾巴关系 G1；
回归测试 `ExclusionMatcher_ModalQuestionAndOtherBieShapes_AreViolations`、
`ExclusionMatcher_NounItemsAndListTails_AreNegatedOnly`、`DecideDirection_LongRealityRuleWithListTail_IsAdopted`；
模型 `formal/lean/LongeFormal/Novel/ExclusionMatching.lean`）

前置：本文上一轮（NV-017）。这一轮不再只往“放宽”一个方向推——用 `dotnet fsi` 直接把 `Evaluate`
逐句跑了一遍对抗语料，发现上一轮的口径**两个方向都错**：既把正向/疑问语义当否定放行（假阴性，方向关卡
会静默通过），也把模型最常写的真实排除写法人判成违反（假阳性，等于又给一次 409）。

## 1. 假阴性（判 NegatedOnly，必须判 Violated）

| 句子（排除项） | 修复前 | 根因 |
|---|---|---|
| 主角不得不穿越 | NegatedOnly | E1：光杆「不」紧前是「不得」，情态前缀把否定抵掉 |
| 他不可不穿越 | NegatedOnly | E1：「不可」 |
| 没法不穿越 | NegatedOnly | E1：「没法」 |
| 无人不穿越 / 没有人不穿越 | NegatedOnly | E1：「无人」「没有人」 |
| 无法避免穿越 / 难以避免穿越 / 没能避免穿越 / 不用避免穿越 | NegatedOnly | E1：标记「避免」，紧前「无法/难以/没能/不用」 |
| 没有拒绝穿越 | NegatedOnly | E1：标记「拒绝」，紧前「没有」 |
| 不得不写穿越 | NegatedOnly | E1：标记「不写」，紧前「不得不」 |
| 没有禁止穿越 / 取消禁止穿越（origin/main 上就已存在） | NegatedOnly | E1：标记「禁止」，紧前「没有/取消」 |
| 不得不使用超能力（origin/main 上就已存在） | NegatedOnly | E1：标记「不使用」，紧前「不得不」 |
| 要不要穿越 / 有没有穿越（origin/main 上就已存在） | NegatedOnly | E2：标记「不要/没有」的正反问 |
| 写不写穿越 / 穿不穿越 | NegatedOnly | E2：标记「不写」的正反问 / 光杆「不」的正反问 |
| 还有别的穿越（origin/main 上就已存在） | NegatedOnly | E3：「别的」＝其他的，标记「别」，空隙「的」 |
| 没有魔法，科技与超能力（超能力） | NegatedOnly | F1：前置链被「，」切断，链不成立 |
| 禁止超能力与穿越以外的设定（穿越） | NegatedOnly | F2：紧接段「以外的设定」不是允许的收尾 |
| 无穿越和魔法之外的设定（穿越） | NegatedOnly | F2：列表单元含「之外」 |
| 无穿越，无奈主角却能回到过去 / 无穿越，无处不在的是人心 | NegatedOnly | F4：尾巴单元不是「否定标记 + 可选连接词 + 合格普通项」 |
| 没有超能力者会飞、穿越（穿越） | NegatedOnly | F3：去掉名词「超能力」后仍含「会」 |

其中「没有禁止穿越」「取消禁止穿越」「不得不使用超能力」「要不要穿越」「有没有穿越」「还有别的穿越」
**在 origin/main 上就已经判 NegatedOnly**（旧代码同样错），属于既有缺陷；其余是本轮 WIP 引入后在同一轮
修掉的形状（**曾出现在未落地版本，未上 main**）。

## 2. 假阳性（判 Violated，必须判 NegatedOnly）

| 句子（排除项） | 根因 |
|---|---|
| 不出现超能力、穿越（穿越） | F3：「超能力」含「能」，永远不是合格普通项 ⇒ 前置链/尾巴永远不合格 |
| 没有超能力和穿越（穿越） | 同上 |
| 不涉及超能力、穿越、系统（穿越） | 同上 |
| 现实题材，不写超能力、黑社会或穿越（穿越） | F3：「黑社会」含「会」 |
| 无超能力、穿越等元素 / 现实题材，不出现超能力、穿越等元素 | 紧接段「等元素」不在 `AllowedTails` 里（「等」单独在），需要「等/之类/等等 + 合格普通项」 |

上一轮刻意保留的保守边界「没有超能力、穿越和系统 ⇒ 违反」**按本轮指令撤回**：前置链里的「超能力」
是名词，去掉名词后没有禁止词，链成立。

## 3. 规则（与本轮代码、XML doc、模型三处一致）

- **E1 双重否定/情态前缀**：命中的否定标记（含光杆「不」）**紧前文本以** `DoubleNegationPrefixes`
  之一**结尾** ⇒ 双重否定，不豁免。词表在 origin/main 的 11 个之外补：不得、不可（含不可以）、不必、
  没法/沒法、无法/無法、难以/難以、难免/難免、没能/沒能、未能、不再、不敢、不好、不由得、不一定、
  未必、何尝/何嘗、未尝/未嘗、没有/沒有、没有人/沒有人、没人/沒人、无人/無人、无一/無一、莫、
  无须/無須、无需/無需、毋须/毋需、不需/不需要、不用、取消、解除、撤销/撤銷。
  判定用 `EndsWith`，不做窗口内任意位置匹配。
- **E2 正反问**：标记以 不/没/沒 开头，且**紧前一字等于标记的第二个字** ⇒ 不是否定；
  光杆「不」时比较**排除词首字**（“穿不穿越”）。
- **E3「别的」**：标记是 别/別 且空隙以「的」开头 ⇒ 不附着。
- **F1**：普通项内部不得含 `，,、；;：:`（夹了标点就是两项）。
- **F2**：`PlainItemForbidden` 追加 之外、以外、除外、除了、例外。
- **F3 名词豁免**：判禁止词之前先从普通项里去掉 超能力、能力、超能、异能/異能、智能、技能、
  潜能/潛能、本能、能量、社会/社會、要素、天使；去掉后为空的项算合格（名词本身不是肯定标记），
  去掉后仍含禁止词的（“主角能获得能力”⇒“主角能获得”）照样不合格。
- **F4 否定单元**：单元 = 否定标记 或 光杆「不」+ 可选连接词 + 合格普通项；光杆「不」开头的单元若以
  不过/不過/不但/不仅/不僅/不只/不光/不止/不断/不斷/不停/不再/不是/不能/不会/不會/不可能 开头则不是否定。
  逗号类连接符仍然只接否定单元。
- **F5 紧接段**：`AllowedTails` 之外还允许「等/之类/等等 + 合格普通项」（“穿越等元素”）。
- **G1 后置否定**：`Evaluate` 的前置/后置否定是**两条并列路径**，都要尾巴完整；
  模型此前漏掉了后置这条（“超能力被禁止”），本轮补回：`exempts = ¬blocks ∧ (attaches ∨ after) ∧ tailComplete`。
- **G2 前置链单元面**：链只接受「列表连接符 + 合格普通项」（`unitOk`），逗号类与否定单元都不行。

## 4. 模型（`formal/lean/LongeFormal/Novel/ExclusionMatching.lean`）

新增/重建的类型：

- `Seg`（negated / plain / bad，F4 与 F1–F3 的抽象）、`Link`（comma / list）、`segOk`、`unitOk`（G2）、
  `Tail`（immediateOk / units）、`tailCompleteLegacy`、`tailComplete`；
- `Preceding`（**原始事实**：`legacyDouble`、`modalDouble`、`aNotA`、`otherBie`）+
  `Preceding.blocksOriginMain`（只认 `legacyDouble`）/ `Preceding.blocks`（还认 `modalDouble`、`aNotA`）；
- `Hit`（marker / bareNegation / gapOk / chain / after / preceding / tail）+
  `chainOk`、`attachesOriginMain`、`attaches`、`exemptsOriginMain`、`exempts`。

两套规则分开定义（G3）：`exemptsOriginMain` 是 origin/main 的判定，`exempts` 是当前判定。
新增定理（共 70 条，全部被锚点认领）：

- 前缀：`blocks_extends_origin_main`（新阻挡集是旧集的超集）、`modal_double_never_exempt`、
  `a_not_a_never_exempt`、`other_bie_never_attaches`、`double_negation_never_exempt(+_general)`、
  `attaches_extends_origin_main`、`exempts_extends_origin_main`（旧结论没有被削弱）；
- origin/main 假阴性反例 + 修复后回归：`origin_main_exempts_not_forbid`/`not_forbid_not_exempt`、
  `origin_main_exempts_a_not_a`/`a_not_a_not_exempt`、
  `origin_main_exempts_other_bie`/`other_bie_not_exempt`、
  `origin_main_exempts_bu_de_yong`/`bu_de_yong_not_exempt`、
  以及本轮 WIP 回归 `bare_bu_de_not_exempt`、`wu_fa_avoid_not_exempt`、
  `a_not_a_write_not_exempt`、`a_not_a_bare_not_exempt`；
- 前置链（F1/G2）：`all_false_of_member`、`chain_requires_unit_ok`、`chain_comma_not_attached`、
  `chain_negated_not_attached`、`comma_chain_not_attached`、`comma_chain_not_exempt`、
  `legacy_rejects_prefix_chain`、`prefix_chain_exempts`、`chain_hit_exempts`；
- 尾巴（F1–F4/G1）：`clause_unit_not_exempt`、`negated_unit_after_comma_complete`、
  `negated_unit_after_comma_exempts`、`beyond_unit_not_exempt`、`term_unit_tail_exempts`、
  `after_only_exempts`、`origin_main_no_after_path`、`after_with_bad_tail_not_exempt`、
  `beyond_tail_not_exempt`、`incomplete_immediate_not_complete`、
  `tail_complete_extends_legacy`、`tail_complete_of_legacy`、`bad_unit_not_complete`/`_not_exempt`、
  `comma_plain_not_complete`/`_not_exempt`、`incomplete_tail_not_exempt`、`complete_negation_exempts`、
  `list_units_complete`、`plain_items_after_list_complete`；
- 五种真实句式：`legacy_rejects_shape1..5` + `shape1..5_exempts`。

`#eval`（G5：`#eval!` 全部改成 `#eval`；两模块都被 Lean 接受，没有报错）原文输出，按行序：

```
exemptsOriginMain notForbidHit        true      exempts notForbidHit        false
exemptsOriginMain aNotAHit            true      exempts aNotAHit            false
exemptsOriginMain otherBieHit         true      exempts otherBieHit         false
exemptsOriginMain buDeYongHit         true      exempts buDeYongHit         false
exempts bareBuDeHit                   false
exempts wuFaAvoidHit                  false
exempts aNotAWriteHit                 false
exempts aNotABareHit                  false
exempts commaChainHit                 false
exempts beyondTailHit                 false
exempts beyondUnitHit                 false
exempts clauseAfterHit                false
exempts termUnitHit                   true
exempts afterHit                      true
exempts { afterHit with tail := ⟨false, []⟩ }   false
exemptsOriginMain afterHit            false     （G1：旧模型没有后置否定路径）
exempts positiveHit                   false
exempts doubleNegationHit             false
exemptsOriginMain shape1/2/3/4/chain  false ×5
exempts shape1/2/3/4/chain            true  ×5
```

## 5. RED / GREEN

RED（把 `src/` 还原成 origin/main 后跑新用例，`/Users/eanzhao/Code/longe-artifacts/m58/l3/e-rework/red-main-full.log`）：

```
失败!  - 失败:    49，通过:    64，已跳过:     0，总计:   113
```

RED（把 `src/` 换成上一轮 WIP 的 patch 再跑，`red-wip-full.log`）：

```
失败!  - 失败:    33，通过:    80，已跳过:     0，总计:   113
  失败 ...ExclusionMatcher_NounItemsAndListTails_AreNegatedOnly(text: "现实题材，不写超能力、黑社会或穿越。", excluded: "穿越")
Expected: NegatedOnly
Actual:   Violated
  失败 ...ExclusionMatcher_ModalQuestionAndOtherBieShapes_AreViolations(text: "主角不得不穿越。", excluded: "穿越")
Expected: Violated
Actual:   NegatedOnly
  失败 ...DecideDirection_LongRealityRuleWithListTail_IsAdopted
Expected: typeof(...DirectionDecision+Adopted)
Actual:   typeof(...DirectionDecision+NeedsDecision)
```

GREEN（`green-filtered.log`）：

```
已通过! - 失败:     0，通过:   113，已跳过:     0，总计:   113
```

---

# 第四轮：Lead 落地复核（C1–C3）

状态：fixed（`IsNegatedBefore` 的“挡住”语义 C1、`DoubleNegationPrefixes` 的部分量化前缀 C2、
`NegationsBefore` 的前置否定词表 C3；回归测试并入
`ExclusionMatcher_ModalQuestionAndOtherBieShapes_AreViolations`（+10）与
`ExclusionMatcher_NounItemsAndListTails_AreNegatedOnly`（+10）；
模型 `formal/lean/LongeFormal/Novel/ExclusionMatching.lean`）

Lead 用本轮 DLL 跑了 45 条真实 DeepSeek 概念文本 × {超能力, 穿越} 零误判、约 100 条自造对抗句全对，
复核出四处需要收尾的边角。全部是**模型与实现不一致**或**词表缺项**，不是上一轮规则本身错。

## C1 正反问与「别的」应当“挡住”，不是“跳过”

上一轮把 E2（正反问）与 E3（「别的」）实现成“这次出现不算否定”，于是 `Evaluate` 会落到**后置否定**
路径：

| 句子 | 修复前 | 修复后 |
|---|---|---|
| 有没有超能力被禁止 | NegatedOnly | Violated |
| 要不要超能力被禁止 | NegatedOnly | Violated |
| 还有别的超能力被禁止 | NegatedOnly | Violated |

根因：「有没有 X」「别的 X」都**预设 X 存在**，后置的「被禁止」只说明这条约束存在，不是“不写 X”。
Lean 早就把它建成 `Preceding.blocks`（不豁免），C# 却只是跳过标记——两边语义分叉。
修复：光杆「不」分支命中 E2 时 `doubleNegated = true; return true`；标记循环里把“附着但是正反问/别的”
的出现记进 `blockedAt`（不当 best，继续找更早的出现），循环结束后 `blockedAt > best` 同样置
`doubleNegated = true`。`Evaluate` 里 `doubleNegated` 直接短路成 `Violated`，两条否定路径都没机会放行。
Lean 侧把 `otherBie` 并入 `Preceding.blocks`，新增
`other_bie_never_exempt : exempts {h with preceding := otherBiePrefix} = false`（对任意 h 成立，
包括 `after = true`）与 `a_not_a_after_not_exempt`（正反问 + 后置否定 + 空尾巴）。

## C2 部分量化的否定（origin/main 上就已存在）

| 句子 | 修复前 | 修复后 |
|---|---|---|
| 有人没有超能力 / 有些人 / 有的人 / 一些人 / 某些人 | NegatedOnly | Violated |
| 部分人 / 少数人 / 多数人 / 大多数人 / 大部分人 / 很多人 / 许多人 / 不少人 | NegatedOnly | Violated |
| 普通人 / 常人 / 凡人 / 一般人 没有超能力 | NegatedOnly | Violated |
| 不会有人没有超能力 | NegatedOnly | Violated |
| 所有人没有超能力 | NegatedOnly | **Violated（已知保守边界）** |
| 所有人都没有超能力 | NegatedOnly | NegatedOnly（不变，测试钉住） |

「有人没有 X」只否定了那部分人，反而暗示其余人有 X，属于正向提及。修复是把这组前缀并进
`DoubleNegationPrefixes`（与「不得不」同一条 `EndsWith` 判定），不是新增一套规则。

**已知副作用（保守方向，写进 doc 与模型 assumption）**：「所有人没有超能力」以「有人」结尾，
因此一并被挡；「所有人都没有超能力」里否定标记「没有」的紧前是「都」，不以任何量化前缀结尾，
不受影响（有测试）。
Lean 侧这组前缀归入 `modalDouble`（前缀词表本身是 C# 细节，模型只保留“是不是情态/量化前缀”）。

## C3 常见前置否定的假阳性

| 句子 | 修复前 | 修复后 |
|---|---|---|
| 世界上不存在超能力 | Violated | NegatedOnly |
| 不存在超能力或穿越（穿越） | Violated | NegatedOnly |
| 不会有超能力 / 主角不会有超能力 | Violated | NegatedOnly |
| 不可能有超能力 | Violated | NegatedOnly |
| 禁用超能力 / 勿用超能力 / 严禁超能力 | Violated | NegatedOnly |
| 并不存在超能力 | Violated | NegatedOnly |
| 故事里不存在超自然力量（排除项是「超自然力量」） | Violated | NegatedOnly |

`NegationsBefore` 补 `不存在、不会有、不會有、不可能有、禁用、勿用、严禁、嚴禁`。
「不存在」此前只作为**后置**标记在表内（“超能力不存在限制”仍 Violated，因为尾巴「限制」不是允许收尾）。
Lean 侧只换了 C# 词表，模型结构不变（`marker` 本来就是抽象位）。
上一轮上报的“已知遗留：前置「不存在」不在 `NegationsBefore`（「故事里不存在超自然力量」仍 Violated）”
正是这一条，C3 一并修掉（探针现在 0 个 FAIL）。

## 模型与锚点

模板块（`ExclusionMatching.lean`）：定理总数 70 → **72**，全部被 8 个 anchor 认领；
`other_bie_never_exempt`、`a_not_a_after_not_exempt` 归到 `IsNegatedBefore` 锚点，
两条 assumptions 写明 C1 的“挡住”语义、C2 的量化前缀 + 已知边界、C3 只扩词表。
`#eval` 增 `exempts aNotAAfterHit = false`、`exempts { otherBieHit with after := true } = false`。
`sync-formal-anchors`（无 `--reviewed-at`）只改写 `anchors/Novel/ExclusionMatching.yaml`。

## RED / GREEN

RED（`/Users/eanzhao/Code/longe-artifacts/m58/l3/e-rework/red-round4.log`，新用例 + 未修的 src）：

```
  失败 ...ExclusionMatcher_ModalQuestionAndOtherBieShapes_AreViolations(text: "有没有超能力被禁止。", ...)
  失败 ...(text: "还有别的超能力被禁止。", ...)
  失败 ...(text: "所有人没有超能力。", ...) / 有人 / 有些人 / 大多数人 / 部分人 / 普通人 / 不会有人
  失败 ...ExclusionMatcher_NounItemsAndListTails_AreNegatedOnly(text: "世界上不存在超能力。", ...)
  失败 ...(text: "不存在超能力或穿越。") / 不会有 / 主角不会有 / 不可能有 / 禁用 / 勿用 / 严禁 / 并不存在
失败!  - 失败:    19，通过:    44，已跳过:     0，总计:    63
```

GREEN（`green-round4.log`，过滤 `ExclusionMatcher|DecideDirection`）：

```
已通过! - 失败:     0，通过:   144，已跳过:     0，总计:   144
```
