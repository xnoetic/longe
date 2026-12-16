状态：fixed（回归测试 `NovelContextCompileTests.Compile_BaselinePinnedAtOldRevisionStillApplies`、`Compile_IncludesSettingsAndMarksFuturePlansAsPlan`、`Compile_BoundaryUsesStrictestKnownPositionAndRejectsUnknown`、`Compile_EveryClaimSourceEntersTheReadSet`、`NovelProjectionTests.Definition_RecoveredPatchKeepsOversizePending`、`NovelStoreArchiveTests.Commit_BaselinePointerDependency_RejectsGenerationBasedOnOldBaseline`、`NovelStoreArchiveDerivedTests.PublishDerived_RejectedWhenAuthorRepointedTheBaseline`）

# novel-context-baseline-boundary-and-recovery —— 基线/边界/读集/覆盖与派生恢复的第二轮缺口

## Severity
High（基线丢硬约束、计划泄漏成事实、边界放行未来正文、读集漏来源、恢复丢 pending）

## C# location
- `extensions/longe-plugin-novel-context/NovelContextCompiler.cs`
- `extensions/longe-plugin-novel-context/NovelProjectionDefinition.cs`
- `extensions/longe-plugin-novel-core/LocalNovelStore.Books.cs`（`ValidateReadSetAndBase`）
- `extensions/longe-plugin-novel-core/LocalNovelStore.Archive.cs`（`PlanDerived`）
- `src/Longe.Novel.Core/NovelCommit.cs`（`NovelReadSet`）

## 缺口与反例（逐条）
1. **result memo 早于 pending 合入**：`ExtractAsync` 先写 memo（提取器原始 patch，`PendingBlockIds` 只含截断块），
   再把 `MaxInputBlocks` 之外的块并入 pending 后返回。重启从 memo 恢复拿到的是**未补全**的 patch ⇒
   超限块既不在 indexed 也不在 pending，覆盖率会误判完整。反例：两块文档 + `MaxInputBlocks=1`，
   正常路径 pending=`[c2]`，恢复路径 pending=`[]`。
2. **基线要求文档 head == 基线修订**：`ReadAuthorBaselines` 里 `document.Revision != reference.Revision → continue`，
   于是 Canon 钉 r1、同文档又有 r2（未推进基线）时**硬约束整段消失**，而且没有任何缺口记录。
3. **非正文作者文档完全不进包**：只收 Manuscript + 断言 + Canon/Intent；Outline/Character/World 全丢。
   N07 把计划写进 volume-outline 后起草看不到；无提取器时主角/世界设定 fallback 也没了。
4. **正文边界只看 SceneId**：`RevealBoundary` 不参与片段边界判断，`Reveal=ch1` + `Scene=ch8` 会把 ch2..ch8
   全文泄漏；未绑定结构的正文（position 为 null）被当成“无边界内”直接放行。
5. **facts 只把第一条来源入 readset**：多来源断言里其他来源文档改稿不会让包失效。
6. **core 只校文档向量**：Canon/Intent 指针改指另一文档（旧文档未改）时，基于旧基线的生成不会被拒绝。
7. **N07 默认 SceneId=null**：起草必须有边界；需要文档化的最终用法（见 Fix）。

## Lean 模型 / 回归定理
`LongeFormal/Novel/Context.lean`
- `oversize_blocks_stay_pending` / `recovery_returns_finalized_pending` / `recovered_pending_contains_oversize`：
  memo 里必须是补全后的 pending，恢复=最终形态；
- `baseline_behind_head_is_reported` / `baseline_at_head_has_no_gap`：基线落后 head 要显式记账；
- `setting_is_author_intent` / `future_plan_is_not_a_fact`：设定 → AuthorIntent，未来计划 → Plan（绝不是事实）；
- `picked_boundary_is_not_later_than_scene` / `..._reveal`：两处边界取最严格；
- `unknown_boundary_excludes_story` / `unknown_position_excludes_story` / `outside_boundary_excludes_story`：
  边界/位置不可判定或越界一律不放正文；`known_position_inside_boundary_is_allowed` 保证不过度排除；
- `every_source_must_be_in_readset` / `readset_with_all_sources_is_complete`：全来源入读集。
`LongeFormal/Novel/Authority.lean`
- `pointer_change_rejects_dependent_generation`：基线指针变化 ⇒ 基于旧基线的生成被拒；
- `ordinary_save_ignores_baseline_pointer`：不声明基线依赖的普通保存不受影响（不全书粗串行）。

## Fix
1. **先补全再 memo**：新增 `FinalizePatch`（把未送出/截断块并入 pending、从 indexed 移除），
   正常路径与恢复路径都只见到最终 patch。
2. **基线按 ref.Revision 读取**：`ReadAuthorBaselinesAsync` 用 `NovelDocumentQuery(..., revision: ref.Revision)`
   读取该修订的全部块；基线落后于快照修订时在 Unresolved 里写明（“仍钉在 rN（快照 rM）”），
   读集里记的是**基线修订**而不是文档 head，且基线文档的时效按“指针是否变化”判定。
3. **作者设定按 purpose 分段**：Outline/Character/World/Item/Ability/Custom 作为 `AuthorIntent` 纳入
   （无提取器时的 fallback）；绑定在边界之后的计划只作为 `Plan` 并标注“未来计划，不是已发生事实”，
   起草/审校不会把它当设定塞入。
4. **阅读边界取最严格已知位置**：`SceneId` 与 `RevealBoundary`（scene ?? chapter）都参与，取最小；
   任一请求边界节点不在快照结构 → 正文整体排除并记账；正文文档 position 不可判定 → 该文档排除并记账；
   审校没有任何边界时才允许通读全书。
5. **全来源入读集**：断言的所有 `Sources` 文档都进 readset（按快照修订），任一改稿都会让包过期。
6. **显式基线指针依赖**：`NovelReadSet.Baselines`（`NovelBaselineDependency`，可选）——
   `ValidateReadSetAndBase` 校验指针一致；`PlanDerived` 也拒绝“快照基线 ≠ 当前基线”的旧派生。
   普通保存不声明即不受影响。
7. **N07 用法文档化**：起草把当前章（或场景）结构节点 id 作为 `SceneId`（章节节点同样支持），
   或传 `RevealBoundary`；两者都缺时起草不注入正文并在 Unresolved 说明。

## 消费者注意（需通知 Workflow/N07）
- 生成类提交若基于作者基线，请传 `NovelReadSet(..., Baselines: new NovelBaselineDependency(snapshot.CanonRevision, snapshot.IntentRevision))`；
  不读基线的普通保存保持 `null`，不会因为基线指针变化而冲突。

## 追加修复（第三轮）：读依赖合同分裂导致「编译能过、提交必冲突」

**Severity** High（pack 看起来 current，但拿它提交必然 `novel/read-set-changed`：作者基线钉在 r1、
文档 head 已到 r2 时，把 `(doc, r1)` 放进 head 级 `ReadSet.Dependencies` 会被 core 的 head 比对判 stale）。

**C# location**
- `extensions/longe-plugin-novel-context/NovelContextCompiler.cs`：`baselineRefs` 与 head 级 `consumed` 分账；
  `NovelContextPack.Baselines` + `ReadDependencies`。
- `src/Longe.Novel.Context/NovelContext.cs`：`NovelContextPack` 追加可选 `Baselines`，并提供
  `ReadDependencies`（`NovelReadSet(Dependencies: ReadSet, Complete: true, Baselines)`，`[JsonIgnore]`）。

**反例**
1. `intent` head=r2、`IntentRevision` 仍钉 r1；Compile 返回的 `ReadSet` 含 `(intent, r1)`。
2. 用该读依赖提交另一篇正文 ⇒ core `ValidateReadSetAndBase` 拿 head=r2 与 r1 比较 ⇒ 必冲突。
3. 修复后：基线只出现在 `Baselines`（完整 doc+rev），head 级 `ReadSet` 不含它；提交成功；
   基线指针改指 r2 后同一旧 pack 的读依赖被拒（`baseline_pointer` 检查）。

**Lean / 回归定理**（`LongeFormal/Novel/Context.lean`）
- `pinned_baseline_in_head_deps_fails`：把钉住旧修订的基线塞进 head 级依赖 ⇒ head 校验失败（修复前形状）；
- `baseline_outside_head_deps_keeps_head_check`：基线不进 head 依赖时，head 校验与基线钉在哪个修订无关；
- `head_dependency_mismatch_blocks` / `pointer_change_blocks`：两类依赖各自的门禁；
- `pack_contract_carries_baseline` / `pack_contract_carries_head_deps`：包合同自身同时携带两部分。

**回归测试**
- `Compile_ReadDependenciesCommitThroughRealCore_AndFailAfterBaselineRepoint`（真实 core 串起来）：
  Canon/Intent 钉 r1、head r2 → compile → 用 `pack.ReadDependencies` 生成另一篇正文 **Committed** →
  基线推进到 r2 → 同一旧 pack 提交 **Conflict/read-set-changed** → 重新编译的 pack 指 r2 可继续提交。
- `Compile_BaselinePinnedAtOldRevisionStillApplies` / `Compile_HardConstraintsComeFromCanonAndIntentBaselines`：
  基线只进 `Baselines`、`IncludedSources` 仍如实记 r1。
