状态：fixed（随 #1126 落地；回归测试 `Longe.Novel.Production.Tests.NovelBatchSceneBoundaryTests`、`NovelBatchChapterContinuityTests`、`NovelBatchChapterPositioningTests` 与 `Longe.Novel.Context.Tests.NovelContextCompileTests.Compile_SettingBlocks_CarryTheirOwnBlockIdInTheHeader`，形式化模型 `LongeFormal/Novel/ChapterContinuity.lean`）

# novel-batch-chapter-continuity —— 第 3 章看不到第 1、2 章正文、设定段不标块 id、提示没有章节定位（#1126）

## Severity
High（真实试写里第 3 章几乎原样重演第 2 章：起草模型既拿不到前两章正文，也不知道本章在全书里的位置；作者的写作模式在“连续章节”这个最基本要求上失效）

## Source location
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - `DeriveSceneNodeId`（修复前）：先找绑定本章正文（`NovelIds.ChapterDocumentId(chapter)`）的 Chapter 节点；
    没有就按顺序取第 N 个章节点；再没有就返回合成 id `chapter-node-{N:D4}`。
  - `CompilePackAsync`：`SceneId: batch.SceneNodeId ?? DeriveSceneNodeId(snapshot, chapter)`。
  - `BuildStepPrompt` / `CommitStepAsync`（plan 分支）：章纲写进总纲块 `chK-plan`；用户提示只有机器头
    `book=… chapter=N step=…`，没有自然语言章节定位。
- `extensions/longe-plugin-novel-context/NovelContextCompiler.cs`
  - `CompileAsync`「阅读边界」一段：`SceneId` 节点不在 `snapshot.Structure` 里就记
    `SceneId 节点 … 不在快照结构内，无法确定阅读边界`，`boundaryUnknown` 后把全部正文片段整体排除。
  - `CompileAsync` 作者设定段头部：`[设定 {DocumentId} r{Revision}]`——同一文档的多个块头部完全相同。

## Defect
1. **阅读边界推导到不存在的节点。** 本章结构节点要到起草提交（`CommitStepAsync`）才创建，所以章纲与起草时
   `chapter-node-{N:D4}` 不在快照里；编译器判定边界不可判定，第 N 章看不到第 1..N-1 章正文。
   位置回退（第 N 个章节点）还会在结构为 [第 1、2、4 章] 时选中第 4 章节点，把后章当边界——起草时读到未来正文。
2. **设定段头部不带块 id。** `volume-outline` 里开书种子 `trial-ch1` 与每章章纲 `chK-plan` 头部相同，
   模型无法区分哪块是种子、哪块是本章章纲（真实试写的第 3 章提示里，第 1/2/3 章章纲与种子混在一起）。
3. **提示没有章节定位。** 用户提示只有机器头 `chapter=N`：模型不知道“本批第 3 章”对应总纲里哪块章纲，
   也没有“从第 2 章接续、不重复前序事件/场景/对白”的要求。

## Reproduction
真实试写证据：本机工件目录下的 `m58-followups/1121/live-final/trial/live-trial/`（不入库）
- `llm-requests.jsonl` 第 10、11 条（第 3 章 plan/draft）的用户提示里没有任何 `[excerpt chapter-0001#…]` /
  `[excerpt chapter-0002#…]` 片段，却带着
  `SceneId 节点 chapter-node-0003 不在快照结构内，无法确定阅读边界`；第 13 条（`revise0`，第 3 章节点已存在）
  才第一次出现第 1、2 章正文。
- `snapshot.json` 结构是平铺的 `chapter-node-0001..0004`（`parentId` 为 null，`orderKey` 000001..000004，
  各自绑定 `chapter-000N` 正文）；`documents.json` 里 `volume-outline` 的块 id 为 `trial-ch1`、`ch1-plan`、
  `ch2-plan`……
- `context/chapter-0003.json` 的 `excludedCategories` 含「目标边界之后（未来）或边界不可判定的正文片段」。

## Lean model / counterexample
`LongeFormal/Novel/ChapterContinuity.lean`（结构抽象成“每个阅读位置的绑定章号”，位置先后即阅读顺序；
正文纳入复用 `Novel/Context.lean` 的 `storyExcerptAllowed` 口径）：
- `legacy_misses_earlier_bodies`（RED，`decide`）：结构 `[ch1, ch2]` 推导第 3 章，
  `deriveLegacy = none`（合成 id 不在结构里）且第 2 章 `bodyVisible = false`。
- `legacy_leaks_future_body`（RED，`decide`）：结构 `[ch1, ch2, ch4]` 推导第 3 章，
  `deriveLegacy = some 2`（第 4 章节点）且第 4 章 `bodyVisible = true`（未来泄漏）。
- `fixed_sees_earlier_bodies` / `fixed_hides_future_body`（GREEN，`decide`）：同样两个结构修复后
  第 2 章可见、第 4 章不可见。
- `fixed_rejects_other_chapter_on_positional_fallback`（GREEN，`decide`）：结构 `[ch5, ch6]` 推导第 1 章
  不再拿第 5 章节点当边界。
- `legacy_leaks_through_unbound_position`（RED，`decide`）：结构 `[第 5 章节点, 未绑定节点]` 推导第 2 章，
  旧位置回退取未绑定节点当边界，第 5 章 `bodyVisible = true`；
  `fixed_rejects_mostly_bound_positional_fallback`（GREEN）：同结构修复后退回合成 id、第 5 章不可见。
- 一般性质（对任意结构，前提只是章号沿阅读位置单调不减）：
  - `fixed_uses_own_node`：本章已有节点时推导结果就是它；
  - `explicit_scene_boundary_wins`：显式 `SceneNodeId` 优先；
  - `fixed_boundary_is_previous_node`：有前序章节时边界 = 最大前序章号对应的最后一个已绑定节点；
  - `fixed_sees_all_earlier_chapters`：任意 K < N 的已绑定章节正文在起草目的下都可见；
  - `fixed_hides_later_chapters`：**不带前序章节前提**，同时覆盖「有前序章节」与「位置回退」两个分支，
    任意 K ≥ N 的已绑定正文在起草目的下不可见（`sample5none_hides_future_body` 是位置回退分支的实例）。
- 设定段头部：`header_block_injective`（(文档, 修订, 块 id, 未来标记) 对块 id 单射）、
  `legacy_header_collides`（RED：`volume-outline` r4 的 `trial-ch1` 与 `ch2-plan` 修复前头部相同）、
  `legacy_header_block_ids_differ`、`fixed_header_distinguishes_blocks`。
- 章节定位：`positioning_distinguishes_chapters`（不同章号定位不同）、`first_chapter_has_no_continuation`、
  `later_chapter_continues_previous`（N ≥ 2 接续 N-1）。

## Fix
- `DeriveSceneNodeId`：本章节点 → 「已绑定 K < N 的章节点里 K 最大者」（K 从 N-1 递减、同一 K 取靠后节点）
  → 位置回退（仅当第 1..N 个章节点全都未绑定章号正文时采用第 N 个，否则退回合成 id）→ 合成 id。
  `CompilePackAsync` 的显式优先不变。
- `NovelContextCompiler.CompileAsync`：设定段头部改为 `[设定 {DocumentId} r{Revision} · {BlockId}]`
  （未来计划后缀保留）。
- `NovelBatchEngine.ChapterPositioning`：plan/draft 用户提示机器头之后追加自然语言定位
  （本次写第 N 章、`trial-ch1` 是开书种子、`chK-plan` 是第 K 章章纲、从第 N-1 章章纲与正文结尾接续、
  不重复前序章节已写过的事件/场景/对白；第 1 章改为「没有前序章节可接续」且不假设已发生事件）。revise 不加。
