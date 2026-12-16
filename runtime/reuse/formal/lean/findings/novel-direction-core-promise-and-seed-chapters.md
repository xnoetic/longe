# NV-025 混搭选向：契约核心承诺仍写 base 主角名、种子卷纲没有章号（#1125）

> **状态：fixed（`src/Longe.Novel.Production.Local/NovelPlanningService.cs`、
> `src/Longe.Novel.Production.Local/NovelTrialSeed.cs`（新增）；
> 测试 `DecideDirection_MixedProtagonist_CorePromiseFollowsAdoptedProtagonist` /
> `DecideDirection_MixedProtagonist_SameNameKeepsCorePromiseAndSeed` /
> `DecideDirection_MixedProtagonist_UnnamedProtagonist_KeepsCorePromise` /
> `DecideDirection_MixedProtagonist_CorePromiseWithoutNameSaysNothingToReplace` /
> `DecideDirection_MixedProtagonist_RoleWordNameDoesNotRewriteCorePromise` /
> `DecideDirection_MixedProtagonist_NameResidueKeepsCorePromise` /
> `DecideDirection_MixedProtagonist_SeedWithoutNameSaysNothingToReplace`、
> `DecideDirection_EmptyTrialChapters_FallsBackToPlaceholderSeed` /
> `DecideDirection_OutlineSeedRendersPositionalChapterNumbers` /
> `DecideDirection_OutlineSeedStripsModelChapterPrefix` /
> `TrialSeed_StripsOnlyPlausibleChapterPrefixes` / `TrialSeed_RendersPositionalNumbersAndKeepsCount`）**

- **严重度**：高（开书选向造出的自相矛盾让四章主角名不统一、试写章一次写掉三章事件）。
- **真机证据**：本机工件目录下的 `m58-followups/1121/live-final/trial/live-trial/`（不入库）
  （`87620c414` 上 DeepSeek deepseek-flash 的最终真实试写，17 次调用，回执 passed）
  - `documents.json` 的 `creative-contract`：硬约束 `clause-core-promise` 写
    「故事承诺：省城修表师**林默**回老城处理父亲铺面拆迁……」；同批待决项
    `clause-mix-seed-provenance` 却写「种子里的主角姓名已从「林默」替换为「**周启**」」。
  - `documents.json` 的 `volume-outline` 的 `trial-ch1` 块：
    `"# 第一阶段大纲（试写一章）\n\n周启回老城……\n- 周启清点柜台……\n- 周启拆开第一只表……"`
    ——三条事件没有章号，标题又说「试写一章」。
  - 后果：第 1、3、4 章主角叫林默（`ch1-plan` 明写「按硬约束采用林默/省城修表师口径」），
    第 2 章改成周启（「我爸没了」）；试写第 1 章把种子三条事件一次写完。

## 缺陷机制（修复前，`origin/main` 6fc80a122，即 #1119 落地后）

`NovelPlanningService.DecideDirectionAsync` 里：

1. **A（核心承诺没跟着混搭走）**：`#1119` 只对种子 `trialChapters` 做了确定性姓名替换
   （`NovelProtagonistName.TryExtract` / `ReplaceInChapters`），并写了待决项
   `clause-mix-seed-provenance`；但硬约束仍是
   `"clause-core-promise", $"故事承诺：{baseConcept.StoryPromise}"`——逐字沿用 base 候选的
   故事承诺，里面写着 base 主角姓名。契约（硬约束）与主角小传/种子各写一个主角，
   章纲只能自己选边，各章取舍不一致。
2. **B（种子没有章号）**：种子渲染是
   `"# 第一阶段大纲（试写一章）\n\n" + string.Join("\n- ", trialChapters)`：
   第一条没有项目符号，章号全靠模型自己在 `firstThreeChapters` 里写「第一章：」。
   M58 上一轮模型写了、这轮没写，于是三条事件既没有章号、标题又说「试写一章」，
   试写章规划把三条都当成第 1 章。

## 修复

1. **A**：混搭（`isMixedProtagonist`）且两侧姓名都能提取、且**不同名**时，对核心承诺
   `corePromise` 做与种子同一个确定性替换（`string.Replace(..., StringComparison.Ordinal)`），
   待决项写明这次替换。同名、提取失败、非混搭三个分支的 `corePromise` 与 `mixSeedNote` 文本
   都保持修复前逐字节一致（同名分支替换是恒等，故不跑替换也不写那句）。
   评审后加的**判据**（硬约束是契约里权威最高的文本，不能跟着启发式姓名提取无条件改）：
   - `seedUsesName`：base 候选**自己的章纲**确实把这个片段当姓名用过。姓名提取是启发式的，
     `protagonist = "修表师，43岁，……"` 会被提取成「修表师」；无条件替换会把
     「故事承诺：修表师陈默……」改成「故事承诺：林致远陈默……」，既插入了错名字又留下原主角名。
     判据不成立时承诺原样保留，待决项写「未做替换：base 候选的章纲没有把「X」当主角姓名用过」。
   - 承诺文本里没有该姓名时不动，待决项写「文本里没有「X」，无需替换」——真实回放素材
     （`Fixtures/concepts-live-m58.json`）的 base 承诺就没有姓名，不能谎称替换过。
   - 替换后若仍残留该姓名（被采用姓名包含 base 姓名）则不做替换，交作者改写硬约束。
2. **B**：新增 `NovelTrialSeed.Render` / `StripChapterNumber`：标题改为
   `# 第一阶段大纲（前三章；试写只写第 1 章）`，每条渲染为 `- 第 i 章：<正文>`（i 由位置给出，
   第一条是第 1 章）；条目已自带「第一章：」「第1章：」「第 1 章:」这类前缀时先剥掉再统一加章号。
   剥前缀要求「章」字后面有分隔符（冒号/顿号/逗号/句点/句号/右括号，全角或半角）或空白，
   因此 `第一章风起`、`第一桌客人` 这类正文不会被误剥。兜底单条
   `NovelTrialSeed.FallbackChapter`（「试写章节计划待生成」）格式一致。

3. **待决项两句口径一致（复审）**：种子那一句也按 `seedUsesName` 如实写——base 候选的章纲
   真的出现过这个名字才写「种子里的主角姓名已从「X」替换为「Y」」，否则写
   「种子里没有出现「X」，未做替换」；否则同一段待决项里会出现「种子已替换」+
   「核心承诺无需替换」的自相矛盾（真实回放素材里 base 章纲只有真名、故事承诺里没有姓名）。
4. **空数组种子也走兜底（复审）**：`firstThreeChapters` 是空数组时（解析器对缺字段也给 `[]`）
   与“没有 base 候选”用同一个单条兜底 `NovelTrialSeed.FallbackChapter`，不再渲染出一个
   只有标题、没有任何条目的种子。

## Lean

### `LongeFormal/Novel/DirectionSeed.lean`（扩展 #1119 的模型：`Outcome` 新增 `promise`）

- 修复前反例（`#eval` 直读 + 定理）：`decideBeforeCorePromise` 是 #1125 的修复前真实规则
  （种子已替换、核心承诺原样）。
  `#eval` 输出：种子 `[lit "第一章：", name "周启", …]`、
  核心承诺 `[lit "故事承诺：省城修表师", name "林默", …]`——
  同一次混搭里两个主角名字并存。形式化为 `before_core_promise_keeps_base_name`。
- 修复后回归（任意输入）：
  - `fixed_mixed_core_promise_follows_adopted_protagonist`（同一选向下承诺写周启、种子也写周启）
  - `decide_fixed_renamed` / `decide_fixed_same_name`（异名/同名两条真实分支的形态）
  - `fixed_mixed_core_promise_removes_base_name`（判据成立 ⇒ 承诺里不再残留 base 姓名）
  - `fixed_mixed_core_promise_maps_base_to_adopted`（承诺里原本出现的 base 姓名确实以采用姓名出现）
  - `fixed_mixed_core_promise_keeps_literals`（承诺措辞逐字不变，只换姓名）
  - `fixed_promise_renamed_of_guard` / `fixed_promise_kept_of_no_guard` / `guard_implies_promise_mem`
    （判据成立才替换；判据不成立时逐字保留）
  - `fixed_role_word_extraction_keeps_promise`（职业词被当姓名时硬约束不被改坏）
  - `fixed_same_name_keeps_promise` / `fixed_extraction_failure_keeps_promise`（同名/提取失败逐字保持）
  - `fixed_nonmixed_unchanged`（非混搭整体与修复前逐字一致）
  - `before_and_fixed_promise_agree_outside_rename`（修复前/修复后只在「混搭 ∧ 两侧都取到姓名 ∧
    异名」时承诺可能不同——其余分支输出相同）
- 既有的 #1119 定理全部保留（种子侧性质不变）。

### `LongeFormal/Novel/TrialSeedRendering.lean`（新增模块，已加入 `LongeFormal.lean` 根 import）

- 修复前反例：`renderLegacy` = 逐条原样拼接、不加章号。
  `#eval nums (renderLegacy unnumberedSeed)` = `[]`（一个章号都没有），
  形式化为 `legacy_unnumbered_render_has_no_chapter_number`（具体样例）与
  `legacy_unnumbered_render_general`（任意“每条都没写章号”的条目列表）；
  `#eval nums (renderFixedTokens unnumberedSeed)` = `[1, 2, 3]`。
- `render_from_tokens_eq_lines`：`renderFromTokens` 与 `renderFrom` 两个递归的桥接引理
  （token 流 = 逐行 token 的拼接），防止两处递归各自演化后一方的定理失真。
- 修复后回归（任意条目列表，`WellFormed` = 一条章纲最多带一处章号且在开头）：
  - `render_fixed_length`（渲染条目数 = 输入条目数）
  - `render_from_drop_head` / `render_fixed_drop_head`（第 i 条的章号恰好是 i+1）
  - `render_from_numbers` / `render_from_numbers_nodup`（章号按位置递增且互不相同）
  - `render_from_tokens_numbers` / `render_fixed_tokens_numbers`（token 流里的章号恰好是 `1 … n`）
  - `render_from_line_starts_with_number` / `render_from_no_double_number`
    （每条只以位置章号开头；剥掉自带章号后位置章号之后不再是章号，故不产生双章号）
  - `render_fixed_keeps_text`（剥前缀只丢章号，正文 token 逐字保留）
  - `strip_leading_of_no_number` / `strip_leading_nums_nil` / `strip_leading_head_is_text` /
    `texts_strip_leading`（剥前缀的局部性质）

## 证据（本工作树）

- RED（旧源码 `NovelPlanningService.cs`，只加了新测试）：`…/1125/red-1125.log`
  —— `DecideDirection` 过滤下 8 failed / 15 passed，关键片段：
  - `DecideDirection_MixedProtagonist_CorePromiseFollowsAdoptedProtagonist`：
    `Not found: "故事承诺：修表师林致远借七只旧表的拆洗与校准，逐日靠近父亲沉默的晚年。"`
    （旧源码里硬约束仍是 `故事承诺：修表师陈默……`）
  - `DecideDirection_OutlineSeedRendersPositionalChapterNumbers`：
    `Expected: "# 第一阶段大纲（前三章；试写只写第 1 章）\n\n- 第 1 章：替一名不该死的人"···`
    / `Actual:   "# 第一阶段大纲（试写一章）\n\n替一名不该死的人收尸\n- 尸身手里的半页账册\n- "···`
- 复审 RED（旧源码 + 两条新测试，`…/1125/rework/red-rework.log`，退出 1、8 条过滤下 2 failed / 26 passed）：
  - `DecideDirection_MixedProtagonist_SeedWithoutNameSaysNothingToReplace`：
    `Not found: "种子里没有出现「修表师」，未做替换"`（旧措辞谎称「已从「修表师」替换为「林致远」」）
  - `DecideDirection_EmptyTrialChapters_FallsBackToPlaceholderSeed`：
    `Expected: "…（前三章；试写只写第 1 章）\n\n- 第 1 章：试写章节计划待生成"` /
    `Actual: "…（前三章；试写只写第 1 章）\n\n"`（空种子只渲染出标题）
  - 复审 GREEN：`…/1125/rework/green-rework.log`（`NovelPlanningTests` 207 passed）
- GREEN：`…/1125/green-1125.log`（`NovelPlanningTests` 199 passed）、
  `…/1125/green-1125-2.log` / `green-1125-3.log` / `green-1125-4.log`
  （评审加固后 `NovelPlanningTests` 201 → 204 → 205 passed）、
  `…/1125/green-1125-full.log`（`Longe.Novel.Production.Tests` 325 passed；加固前）、
  `…/1125/green-1125-full-3.log` / `green-1125-full-4.log`（加固后 330 / 331 passed）、
  `…/1125/green-trialseed.log`（`TrialSeed` 15 passed）。
- 门禁（本工作树、候选 `6fc80a122` + 未提交改动）：
  - `scripts/run-tests.sh Longe.Novel.Production.Tests` → 退出 0
  - `node novel-live-trial.mjs --evidence …/1125/main-dry-run --dry-run` → 退出 0（回放 passed，
    15 次回放请求、预算 25；`volume-outline` 已是 `- 第 1/2/3 章：…` 新格式）
  - `npm run formal:check -- --update-readme` 之后 `npm run formal:check` → 退出 0（门 1/门 2/门 2b/差分向量）
  - `cd formal/lean && ~/.elan/bin/lake build` → 退出 0（CheckAxioms PASSED，99277 个声明）
  - `npm run brand:check` → 退出 0

## 仍未解决 / 有意不做

- 替换仍是字符串级近似：base 主角姓名若也出现在另一个角色名字里会被一起替换（与 #1119 同一口径）。
- 种子标题写死「前三章」（与 #1126 的章节定位措辞对齐），不随条目数变化：
  `firstThreeChapters` 的条目数没有在这里校验（宽容解析允许 1–n 条），条目数是 4 时会出现
  「前三章」标题下的「第 1…4 章」。条目数为 0 已按单条兜底处理（见修复 2b）。
- 核心承诺替换对「base 姓名是被采用姓名的子串」这种文本情形选择不替换（交作者），
  模型把姓名当原子片段，不对这一条建模。
- 种子**事件**仍来自 base 候选的故事线（混搭语义就是「主方案故事线 + 借用人物」），
  事件是否在新主角身上成立仍由作者在待决项里确认。
- 「第 i 章」与真实章序一致依赖「种子只放前三章」；若将来种子里出现别的章号语义，需要重新建模。
