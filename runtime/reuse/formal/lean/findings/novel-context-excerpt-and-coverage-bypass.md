状态：fixed（回归测试 `Longe.Novel.Context.Tests.NovelContextCompileTests.Compile_ExcludesBlocksCarryingFilteredClaims`、`Compile_ReviewReadsWholeBookWhileDraftNeedsBoundary`、`Compile_HardConstraintsComeFromCanonAndIntentBaselines`、`Compile_ReadSetIsPreciseSoUnrelatedEditsDoNotStale`、`Compile_PackIdCoversTheWholeRequest`、`Compile_UsesExactBlockCoverageForReadSetDocuments`；落地基线见本 worktree 汇总提交）

# novel-context-excerpt-and-coverage-bypass —— 上下文包把被三轴过滤掉的正文又整段塞回来，覆盖率/readset/cachekey 都不精确

## Severity
High（泄露未来与秘密 + 用不完整的索引宣称完整 + 无关改动让包失效/同 key 不同内容）

## C# location
- `extensions/longe-plugin-novel-context/NovelContextCompiler.cs`（修复前）
  - 正文片段：只按章序判断"文档 ≤ 目标场景"就把**整块**原文塞进 `StoryText`，完全没用
    `StoryTime` / `PovEntityId` / `RevealBoundary`；`SceneId = null` 时对 `Review` 也一律排除正文。
  - 覆盖率：`CompletedRevision >= 快照修订`（不看块集合、不看 extractor 版本、不看 pending）。
  - readset：全书所有文档；`Staleness` 因此把无关文档改动判成过期。
  - `PackId`：只含 purpose/scene/pov/预算/向量，漏 `SecretAllowances`、`StoryTime` 的
    before/after/interval 分量，同 ID 不同内容。
  - 硬约束：只读 Intent 文档的 Author 块（按 ownership 猜权威），漏
    `NovelSnapshot.CanonRevision` 与作者已采纳的 AI-managed 契约块。
- `extensions/longe-plugin-novel-core/LocalNovelStore.Archive.cs`：`HasFullCoverage` 已是
  (document, extractor, exact revision, block set) 口径，但 P3 没有接上。

## 反例（最小）
1. 断言 `cl-secret` 引用了第一章（边界内）的块 `c1`，且带 `Knowledge(lin, knows)`。以
   `PovEntityId = "qi"` 起草：断言被 `KnowledgeVerdict` 正确过滤，但 `c1` 的原文仍然整块进了
   `StoryText` —— 秘密从"结构化过滤"绕回原文。
2. `Review` + `SceneId = null`：审稿人拿不到任何正文（原本应能通读全书）。
3. 派生只处理 `c1`、或只覆盖到 r1，而快照是 r2：`CompletedRevision >= 2` 若旧水位是 2 就宣称完整，
   实际没处理 `c2`/没处理 r2。
4. 改第二章：包只依赖第一章，但 readset 含全书 ⇒ `Staleness.IsCurrent = false`（假过期）。
5. 同一个请求只改 `SecretAllowances`：`PackId` 不变 ⇒ 缓存命中会拿到"秘密已解禁"的旧包。

## Lean 模型 / 回归定理
`LongeFormal/Novel/Context.lean`
- `filtered_claim_blocks_excerpt`：块里有未放行断言 ⇒ `excerptSafe = false`（原文不得旁路）；
- `excerpt_allowed_without_blocked_claims`：没有未放行断言时不过度排除；
- `pack_key_covers_allowances` / `pack_key_covers_story_time` / `pack_key_covers_readset`：
  key 的任一成分不同 ⇒ key 不同（哈希按单射抽象）；
- `draft_scene_excludes_future` / `author_planning_allows_future`：边界与目的；
- `newer_coverage_does_not_cover_old_revision`：覆盖率必须精确到修订。
`LongeFormal/Novel/Story.lean`：`missing_block_is_not_coverage` / `pending_block_is_not_coverage` /
`full_coverage`（P2 的块级覆盖口径，P3 复用）。

## Fix
- **原文片段先过断言安全集合**：先取"三轴放行"的断言，再取全量断言；凡是被过滤掉的断言（未来事实、
  其他角色私有知情、读者边界外、来源失效）或线索级秘密所引用的块，整块从片段排除，并在 `Unresolved`
  与 `ExcludedCategories` 显式记账（无法证明安全 ⇒ 保守排除）。
- **边界与目的**：`DraftScene` 必须有边界，没有就不放正文；`Review` 未给场景时允许通读全书；
  `AuthorPlanning` 可读未来正文（Plan 段）；`StoryText` 一律标 `IsUntrustedData`。
- **硬约束改按 exact 基线**：`CanonRevision` + `IntentRevision` 两个快照钉住的文档修订，
  **全部块**都当硬约束（不按 ownership 猜），并进 readset。
- **精确覆盖率**：readset 里每个文档必须由某个 extractor 版本覆盖到**该精确修订**的全部块且无 pending；
  与 core 的 `HasFullCoverage` 同一口径。
- **readset 精确化**：只包含真正进包的文档（基线、被采纳片段、被采纳断言的来源文档），
  过期判定只看 readset。
- **PackId 覆盖完整请求**：purpose/scene/pov/StoryTime 全字段/Reveal 全字段/预算/秘密许可（排序）/
  快照向量/冻结结构/readset/extractor 版本。

## 回归测试
- `Compile_ExcludesBlocksCarryingFilteredClaims`：秘密块在边界内也被排除（并显式 unresolved），
  知道该事实的 POV 仍可读。
- `Compile_ReviewReadsWholeBookWhileDraftNeedsBoundary`：起草无场景不放正文；审校无场景可通读。
- `Compile_HardConstraintsComeFromCanonAndIntentBaselines`：Canon + Intent、含 AI-managed 契约块。
- `Compile_ReadSetIsPreciseSoUnrelatedEditsDoNotStale`：改无关章节不过期，改依赖章节过期。
- `Compile_PackIdCoversTheWholeRequest`：秘密许可/StoryTime 分量/预算任一不同 ⇒ PackId 不同。
- `Compile_UsesExactBlockCoverageForReadSetDocuments`：单块/旧修订/pending 都不算完整。
