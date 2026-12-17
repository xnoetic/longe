using Longe.Novel.Core;
using Longe.Novel.Context;
using LongePlugins.NovelContext;

namespace Longe.Novel.Context.Tests;

/// <summary>N05 上下文编译：固定快照/readset、三轴、预算、秘密与未来边界、显式降级。</summary>
public sealed class NovelContextCompileTests : NovelContextTestBase
{
    private static NovelContextCompiler Compiler(
        INovelStore store,
        IStoryArchiveService archive,
        IBiographyExtractor? extractor = null,
        NovelContextOptions? options = null)
        => new(store, archive, extractor ?? Unavailable(), () => options ?? new NovelContextOptions());

    private static IBiographyExtractor Unavailable()
        => new StubExtractor(
            _ => new NovelExtractionResult(null, "fp", "stub-v1", new NovelFailure(NovelErrorCodes.Unavailable, "未配置")),
            "unconfigured")
        { IsAvailable = false };

    [Fact]
    public async Task Compile_WithoutIndex_IsDegradedAndSaysSo()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 4000),
            Scope,
            Author);

        Assert.Equal(NovelContextStatus.Degraded, pack.Status);
        Assert.False(pack.Coverage.Complete);
        Assert.Contains("ch1", pack.Coverage.UnindexedDocumentIds);
        Assert.Contains(pack.Content.Sections, s => s.Role == NovelContextSectionRole.Unresolved);
        // head 级 readset 只含真正进了包的当前文稿；作者基线走 Baselines（见另一测试）。
        Assert.Equal(["ch1"], pack.ReadSet.Select(r => r.DocumentId));
        Assert.All(pack.ReadSet, r => Assert.Equal(snapshot.DocumentRevisions[r.DocumentId], r.Revision));
    }

    [Fact]
    public async Task Compile_HardConstraintsAreNeverTrimmed()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8),
            Scope,
            Author);

        Assert.Equal(NovelContextStatus.InsufficientBudget, pack.Status);
        Assert.Equal(NovelErrorCodes.InsufficientBudget, pack.Failure!.Code);
        // 硬约束仍然完整出现，没有被静默裁掉。
        var constraint = Assert.Single(pack.Content.Sections, s => s.Role == NovelContextSectionRole.AuthorConstraint);
        Assert.Contains("主角不得提前知道身世", constraint.Text);
        Assert.DoesNotContain(pack.Content.Sections, s => s.Role == NovelContextSectionRole.StoryText);
    }

    [Fact]
    public async Task Compile_FiltersFutureManuscriptPovSecretsAndKeepsInstructionsSeparate()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        await PublishClaimAsync(
            book.BookId,
            "cl-lin",
            [Source("ch1", "c1", chapter.Revision, "第一章正文，归乡。")],
            NovelKnowledgeState.Knows);
        snapshot = await SnapshotAsync(book.BookId);

        var compiler = Compiler(Store, Store);
        var draft = await compiler.CompileAsync(
            new NovelContextRequest(
                snapshot,
                NovelContextPurpose.DraftScene,
                SceneId: "n1",
                PovEntityId: "lin",
                TokenBudget: 8000),
            Scope,
            Author);

        // 只取目标场景（第一章）之前的正文，第二章（未来）不泄漏。
        Assert.Contains(draft.Content.Sections, s => s.Role == NovelContextSectionRole.StoryText && s.Text.Contains("归乡"));
        Assert.DoesNotContain(draft.Content.Sections, s => s.Role == NovelContextSectionRole.StoryText && s.Text.Contains("揭示身世"));
        Assert.Contains("目标边界之后（未来）或边界不可判定的正文片段", draft.ExcludedCategories);

        // 指令与不可信数据分段独立。
        var instruction = draft.Content.Sections[0];
        Assert.Equal(NovelContextSectionRole.Instruction, instruction.Role);
        Assert.All(
            draft.IncludedSources.Where(s => s.Category == "manuscript"),
            s => Assert.True(s.IsUntrustedData));

        // POV 过滤：lin 已知该断言，其他角色视角看不到。
        Assert.Contains(draft.IncludedSources, s => s.Category == "fact");
        var otherPov = await compiler.CompileAsync(
            new NovelContextRequest(
                snapshot,
                NovelContextPurpose.DraftScene,
                SceneId: "n1",
                PovEntityId: "qi",
                TokenBudget: 8000),
            Scope,
            Author);
        Assert.DoesNotContain(otherPov.IncludedSources, s => s.Category == "fact");
        Assert.Contains("其他角色私有知情（POV=qi）", otherPov.ExcludedCategories);

        // 线索级秘密不把原文写进上下文。
        var clueOnly = await compiler.CompileAsync(
            new NovelContextRequest(
                snapshot,
                NovelContextPurpose.DraftScene,
                SceneId: "n1",
                PovEntityId: "lin",
                TokenBudget: 8000,
                SecretAllowances: [new NovelSecretAllowance("cl-lin", ClueOnly: true)]),
            Scope,
            Author);
        Assert.DoesNotContain(clueOnly.Content.Sections, s => s.Text.Contains("守夜人之后"));
        Assert.Contains(clueOnly.Content.Sections, s => s.Text.Contains("未揭示的信息"));
    }

    [Fact]
    public async Task Compile_ReportsStaleSnapshotAndIndexStatus()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;

        // 快照之后作者改稿：旧快照必须显式标明过期。
        var edit = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-1",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "改写后的正文", ExpectedVersion: chapter.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, edit.Status);

        var compiler = Compiler(Store, Store);
        var pack = await compiler.CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.Review, TokenBudget: 8000),
            Scope,
            Author);
        Assert.False(pack.Staleness.IsCurrent);
        Assert.Contains(pack.Staleness.StaleInputs, s => s.DocumentId == "ch1" && s.CurrentRevision > s.BasedRevision);
        Assert.Contains(pack.Content.Sections, s => s.Role == NovelContextSectionRole.Unresolved && s.Text.Contains("快照已过期"));

        var status = await compiler.GetIndexStatusAsync(book.BookId, "main", Scope, Author);
        Assert.False(status.ModelAvailable);
        Assert.NotNull(status.UnavailableReason);
        Assert.Contains("ch1", status.PendingDerivations);
    }

    [Fact]
    public async Task Compile_IsCompleteWhenEveryDocumentIsCoveredAtThatRevision()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var intent = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "intent"), Scope, Author))!;
        var other = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch2"), Scope, Author))!;
        var snapshot = await SnapshotAsync(book.BookId);
        var patch = new NovelDerivedPatch(
            snapshot,
            new NovelDerivationCoverage(
                "fixture-v1",
                "fp-all",
                new Dictionary<string, long>
                {
                    ["ch1"] = chapter.Revision,
                    ["ch2"] = other.Revision,
                    ["intent"] = intent.Revision,
                },
                ["c1", "i1"],
                DateTimeOffset.UtcNow),
            Claims:
            [
                new StoryClaim(
                    "cl1",
                    "lin",
                    "经历",
                    "事实",
                    Sources: [Source("ch1", "c1", chapter.Revision, "第一章正文，归乡。")]),
            ]);
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(patch, "d-1", Scope, TaskActor)).Status);

        var compiler = Compiler(Store, Store);
        var pack = await compiler.CompileAsync(
            new NovelContextRequest((await SnapshotAsync(book.BookId))!, NovelContextPurpose.AuthorPlanning, TokenBudget: 8000),
            Scope,
            Author);
        Assert.True(pack.Coverage.Complete);
        Assert.Equal(NovelContextStatus.Complete, pack.Status);
    }

    [Fact]
    public async Task Compile_ExcludesBlocksCarryingFilteredClaims()
    {
        var book = await OpenBookAsync();
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        // 秘密就在第一章（边界内）的正文块里：结构化断言被 POV 过滤后，原文片段必须整块排除。
        await PublishClaimAsync(
            book.BookId,
            "cl-secret",
            [Source("ch1", "c1", chapter.Revision, "第一章正文，归乡。")],
            NovelKnowledgeState.Knows);
        var snapshot = await SnapshotAsync(book.BookId);

        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(
                snapshot,
                NovelContextPurpose.DraftScene,
                SceneId: "n1",
                PovEntityId: "qi",
                TokenBudget: 8000),
            Scope,
            Author);

        // 断言被过滤 → 它引用的块不能又以原文片段的形式旁路进来。
        Assert.DoesNotContain(pack.Content.Sections, s => s.Role == NovelContextSectionRole.StoryText);
        Assert.Contains(pack.ExcludedCategories, c => c.Contains("原文片段已整块排除"));
        Assert.Contains(pack.Content.Sections, s => s.Role == NovelContextSectionRole.Unresolved && s.Text.Contains("ch1#c1"));

        // 同一块在“本来就知道”的视角下仍可读。
        var ownPov = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(
                snapshot,
                NovelContextPurpose.DraftScene,
                SceneId: "n1",
                PovEntityId: "lin",
                TokenBudget: 8000),
            Scope,
            Author);
        Assert.Contains(ownPov.Content.Sections, s => s.Role == NovelContextSectionRole.StoryText && s.Text.Contains("归乡"));
    }

    [Fact]
    public async Task Compile_ReviewReadsWholeBookWhileDraftNeedsBoundary()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var compiler = Compiler(Store, Store);

        // 起草：没有场景就无法证明“已发生”的边界 → 正文一律不进包，并显式记账。
        var draft = await compiler.CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, TokenBudget: 8000),
            Scope,
            Author);
        Assert.DoesNotContain(draft.Content.Sections, s => s.Role == NovelContextSectionRole.StoryText);
        Assert.Contains("目标边界之后（未来）或边界不可判定的正文片段", draft.ExcludedCategories);

        // 审校：没有场景时允许通读全书（审稿人本来要通读）。
        var review = await compiler.CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.Review, TokenBudget: 8000),
            Scope,
            Author);
        var storyText = review.Content.Sections
            .Where(s => s.Role == NovelContextSectionRole.StoryText)
            .Select(s => s.Text)
            .ToList();
        Assert.Contains(storyText, text => text.Contains("归乡"));
        Assert.Contains(storyText, text => text.Contains("揭示身世"));
    }

    [Fact]
    public async Task Compile_HardConstraintsComeFromCanonAndIntentBaselines()
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "baseline-book",
                "基线",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "canon",
                        NovelDocumentKind.World,
                        "正史基线",
                        [Block("cn1", "正史：守夜人不得称王")]),
                    new NovelInitialDocument(
                        "intent",
                        NovelDocumentKind.Outline,
                        "作者意图",
                        [
                            Block("i1", "意图：第一卷不揭开身世"),
                            // 作者已经采纳的 AI 管理块：它同样是硬约束，不能因为 ownership 是 AI 就漏掉。
                            new NovelBlock("i2", "意图：主线只推进一次归乡", NovelBlockOwnership.AiManaged),
                        ]),
                ],
                CanonRevision: new NovelDocumentRef("canon", 1),
                IntentRevision: new NovelDocumentRef("intent", 1)),
            Scope,
            Author);
        var snapshot = await SnapshotAsync(book.BookId);
        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.Review, TokenBudget: 8000),
            Scope,
            Author);

        var constraints = string.Join(
            "\n",
            pack.Content.Sections.Where(s => s.Role == NovelContextSectionRole.AuthorConstraint).Select(s => s.Text));
        Assert.Contains("正史：守夜人不得称王", constraints);
        Assert.Contains("意图：第一卷不揭开身世", constraints);
        Assert.Contains("意图：主线只推进一次归乡", constraints);
        // 两个基线都进基线指针依赖（不混 head 级 ReadSet），且来源如实记 r1。
        Assert.Equal(new NovelDocumentRef("canon", 1), pack.Baselines!.Canon);
        Assert.Equal(new NovelDocumentRef("intent", 1), pack.Baselines.Intent);
        Assert.DoesNotContain(pack.ReadSet, r => r.DocumentId == "canon" || r.DocumentId == "intent");
        Assert.Contains(pack.IncludedSources, s => s.Category == "canon" && s.Revision == 1);
    }

    [Fact]
    public async Task Compile_ReadSetIsPreciseSoUnrelatedEditsDoNotStale()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var other = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch2"), Scope, Author))!;

        // 改第二章（不在包的 readset 里）：包不应因此过期。
        var editOther = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-ch2",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch2"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch2",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "第二章改写", ExpectedVersion: other.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, editOther.Status);

        var compiler = Compiler(Store, Store);
        var unaffected = await compiler.CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);
        Assert.Empty(unaffected.Staleness.StaleInputs);
        Assert.DoesNotContain(unaffected.ReadSet, r => r.DocumentId == "ch2");

        // 改包真正依赖的第一章：过期。
        var editChapter = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-ch1",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "第一章改写", ExpectedVersion: chapter.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, editChapter.Status);
        var stale = await compiler.CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);
        Assert.Contains(stale.Staleness.StaleInputs, s => s.DocumentId == "ch1");
    }

    [Fact]
    public async Task Compile_PackIdCoversTheWholeRequest()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var compiler = Compiler(Store, Store);
        var baseline = new NovelContextRequest(
            snapshot,
            NovelContextPurpose.DraftScene,
            SceneId: "n1",
            PovEntityId: "lin",
            StoryTime: new StoryTime(StoryTimeKind.Event, EventId: "e-ch5", AfterEventIds: ["e-ch1"]),
            TokenBudget: 4000);

        var first = await compiler.CompileAsync(baseline, Scope, Author);
        var again = await compiler.CompileAsync(baseline, Scope, Author);
        Assert.Equal(first.PackId, again.PackId);

        var withAllowance = await compiler.CompileAsync(
            baseline with { SecretAllowances = [new NovelSecretAllowance("cl-x", ClueOnly: true)] },
            Scope,
            Author);
        Assert.NotEqual(first.PackId, withAllowance.PackId);

        var withBefore = await compiler.CompileAsync(
            baseline with
            {
                StoryTime = new StoryTime(StoryTimeKind.Event, EventId: "e-ch5", AfterEventIds: ["e-ch1"], BeforeEventIds: ["e-ch9"]),
            },
            Scope,
            Author);
        Assert.NotEqual(first.PackId, withBefore.PackId);

        var otherBudget = await compiler.CompileAsync(baseline with { TokenBudget = 4001 }, Scope, Author);
        Assert.NotEqual(first.PackId, otherBudget.PackId);
    }

    [Fact]
    public async Task Compile_UsesExactBlockCoverageForReadSetDocuments()
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "coverage-ctx",
                "覆盖",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [Block("c1", "第一段"), Block("c2", "第二段")]),
                ],
                Structure: [new NovelStructureNode("n1", NovelStructureNodeKind.Chapter, null, "000000", "第一章", "ch1")]),
            Scope,
            Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;

        async Task PublishAsync(string requestId, string fingerprint, IReadOnlyList<string> indexed, IReadOnlyList<string>? pending = null)
        {
            var patch = new NovelDerivedPatch(
                (await SnapshotAsync(book.BookId))!,
                new NovelDerivationCoverage(
                    "fixture-v1",
                    fingerprint,
                    new Dictionary<string, long> { ["ch1"] = chapter.Revision },
                    indexed,
                    DateTimeOffset.UtcNow,
                    pending),
                Claims:
                [
                    new StoryClaim(
                        "cl-" + fingerprint,
                        "lin",
                        "经历",
                        "事实",
                        Sources: [Source("ch1", "c1", chapter.Revision, "第一段")]),
                ]);
            Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(patch, requestId, Scope, TaskActor)).Status);
        }

        // 只处理一个块：不算覆盖完。
        await PublishAsync("c-1", "fp-partial", ["c1"]);
        var compiler = Compiler(Store, Store);
        var partial = await compiler.CompileAsync(
            new NovelContextRequest((await SnapshotAsync(book.BookId))!, NovelContextPurpose.Review, TokenBudget: 8000),
            Scope,
            Author);
        Assert.False(partial.Coverage.Complete);
        Assert.Contains("ch1", partial.Coverage.UnindexedDocumentIds);

        // 全块覆盖（同版本同修订）：才算完整。
        await PublishAsync("c-2", "fp-full", ["c1", "c2"]);
        var full = await compiler.CompileAsync(
            new NovelContextRequest((await SnapshotAsync(book.BookId))!, NovelContextPurpose.Review, TokenBudget: 8000),
            Scope,
            Author);
        Assert.True(full.Coverage.Complete);
        Assert.Equal(NovelContextStatus.Complete, full.Status);

        // 还有 pending 块：不能宣称完整。
        await PublishAsync("c-3", "fp-pending", ["c1"], ["c2"]);
        var pending = await compiler.CompileAsync(
            new NovelContextRequest((await SnapshotAsync(book.BookId))!, NovelContextPurpose.Review, TokenBudget: 8000),
            Scope,
            Author);
        Assert.False(pending.Coverage.Complete);

        // 正文再改一块：旧修订的覆盖不算新修订。
        await PublishAsync("c-4", "fp-full-again", ["c1", "c2"]);
        var latest = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var edit = await Store.CommitAsync(
            new NovelCommitRequest(
                "ctx-edit",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c2", NovelBlockPatchKind.Upsert, "第二段改", ExpectedVersion: latest.BlockVersions["c2"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, edit.Status);
        var afterEdit = await compiler.CompileAsync(
            new NovelContextRequest((await SnapshotAsync(book.BookId))!, NovelContextPurpose.Review, TokenBudget: 8000),
            Scope,
            Author);
        Assert.False(afterEdit.Coverage.Complete);
    }

    [Fact]
    public async Task Compile_BaselinePinnedAtOldRevisionStillApplies()
    {
        var book = await OpenBookAsync();
        var intent = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "intent"), Scope, Author))!;

        // 作者改了作者意图文档，但没有推进 Canon/Intent 基线指针。
        var edit = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-intent",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["intent"], [NovelWriteOperation.EditBlocks, NovelWriteOperation.UpdateAuthorIntent]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "intent",
                        BlockPatches:
                        [
                            new NovelBlockPatch("i1", NovelBlockPatchKind.Upsert, "草稿：也许可以揭开身世", ExpectedVersion: intent.BlockVersions["i1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, edit.Status);

        var snapshot = await SnapshotAsync(book.BookId);
        Assert.Equal(new NovelDocumentRef("intent", 1), snapshot.IntentRevision); // 基线仍钉 r1
        Assert.Equal(2, snapshot.DocumentRevisions["intent"]);

        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);

        // 硬约束仍按基线修订 r1 生效，不因文档另有新稿而丢失。
        var constraint = Assert.Single(pack.Content.Sections, s => s.Role == NovelContextSectionRole.AuthorConstraint);
        Assert.Contains("主角不得提前知道身世", constraint.Text);
        Assert.DoesNotContain("也许可以揭开身世", constraint.Text);
        Assert.Equal(1, constraint.Revision);

        // 基线修订表达为**基线指针依赖**，不混进 head 级 ReadSet（否则 core 按 head 校验会误判 stale）。
        Assert.DoesNotContain(pack.ReadSet, r => r.DocumentId == "intent");
        Assert.Equal(new NovelDocumentRef("intent", 1), pack.Baselines!.Intent);
        Assert.Equal(new NovelDocumentRef("intent", 1), pack.ReadDependencies.Baselines!.Intent);
        // 来源仍如实记 r1。
        Assert.Contains(pack.IncludedSources, s => s.Category == "author-intent" && s.Revision == 1);
        Assert.Contains(
            pack.Content.Sections,
            s => s.Role == NovelContextSectionRole.Unresolved && s.Text.Contains("仍钉在 r1"));
    }

    [Fact]
    public async Task Compile_IncludesSettingsAndMarksFuturePlansAsPlan()
    {
        var book = await OpenBookAsync();
        // 追加：主角设定文档 + 绑定在“第二卷”（边界之后）的后续大纲。
        var create = await Store.CommitAsync(
            new NovelCommitRequest(
                "settings",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(
                    book.BookId,
                    "main",
                    ["hero", "vol2-plan"],
                    [NovelWriteOperation.CreateDocument, NovelWriteOperation.ChangeStructure]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "hero",
                        NovelDocumentKind.Character,
                        "主角设定",
                        InitialBlocks: [Block("h1", "林昭：守夜人之后，怕水")]),
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "vol2-plan",
                        NovelDocumentKind.Outline,
                        "第二卷计划",
                        InitialBlocks: [Block("p1", "第二卷：主角称王")]),
                    new NovelChange(
                        NovelChangeKind.EditStructure,
                        Structure: new NovelStructureEdit("n3", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Volume, null, "000001", "第二卷", "vol2-plan")),
                ],
                BaseSnapshot: (await SnapshotAsync(book.BookId))!),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, create.Status);

        var snapshot = await SnapshotAsync(book.BookId);
        var compiler = Compiler(Store, Store);

        // 起草（无提取器）：主角/世界设定仍然进包（作者设定 fallback），但未来卷计划不当已发生事实。
        var draft = await compiler.CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);
        Assert.Contains(draft.Content.Sections, s => s.Role == NovelContextSectionRole.AuthorIntent && s.Text.Contains("守夜人之后"));
        Assert.DoesNotContain(draft.Content.Sections, s => s.Text.Contains("主角称王"));
        Assert.Contains("边界之后的后续计划（未作为已发生事实纳入）", draft.ExcludedCategories);

        // 作者规划：未来计划作为 Plan 段出现，并明确标注“不是已发生事实”。
        var planning = await compiler.CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.AuthorPlanning, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);
        var plan = Assert.Single(planning.Content.Sections, s => s.Role == NovelContextSectionRole.Plan && s.Text.Contains("主角称王"));
        Assert.Contains("未来计划，不是已发生事实", plan.Text);
        Assert.Contains(planning.IncludedSources, s => s.Category == "plan" && s.IsUntrustedData);
    }

    [Fact]
    public async Task Compile_BoundaryUsesStrictestKnownPositionAndRejectsUnknown()
    {
        var book = await OpenBookAsync();
        var create = await Store.CommitAsync(
            new NovelCommitRequest(
                "more-chapters",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(
                    book.BookId,
                    "main",
                    ["ch3", "loose"],
                    [NovelWriteOperation.CreateDocument, NovelWriteOperation.ChangeStructure]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "ch3",
                        NovelDocumentKind.Manuscript,
                        "第三章",
                        InitialBlocks: [Block("c1", "第三章正文")]),
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "loose",
                        NovelDocumentKind.Manuscript,
                        "未绑定正文",
                        InitialBlocks: [Block("c1", "未绑定结构的正文")]),
                    new NovelChange(
                        NovelChangeKind.EditStructure,
                        Structure: new NovelStructureEdit("n3", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Chapter, "vol1", "000002", "第三章", "ch3")),
                ],
                BaseSnapshot: (await SnapshotAsync(book.BookId))!),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, create.Status);

        var snapshot = await SnapshotAsync(book.BookId);
        var compiler = Compiler(Store, Store);

        // Scene 指第三章、读者边界指第一章：取最严格（第一章），第三章不能泄漏。
        var pack = await compiler.CompileAsync(
            new NovelContextRequest(
                snapshot,
                NovelContextPurpose.DraftScene,
                SceneId: "n3",
                RevealBoundary: new NovelReaderReveal(ChapterNodeId: "n1"),
                TokenBudget: 8000),
            Scope,
            Author);
        var story = pack.Content.Sections
            .Where(s => s.Role == NovelContextSectionRole.StoryText)
            .Select(s => s.Text)
            .ToList();
        Assert.Contains(story, text => text.Contains("归乡"));
        Assert.DoesNotContain(story, text => text.Contains("揭示身世"));
        Assert.DoesNotContain(story, text => text.Contains("第三章正文"));
        Assert.Contains("多处阅读边界取最严格者", pack.ExcludedCategories);

        // 未绑定结构的正文：无法证明阅读位置 → 排除并记账。
        Assert.DoesNotContain(story, text => text.Contains("未绑定结构的正文"));
        Assert.Contains(pack.Content.Sections, s => s.Role == NovelContextSectionRole.Unresolved && s.Text.Contains("未绑定可判定的结构节点"));

        // 边界节点不在结构里：正文整体排除并记账。
        var unknownBoundary = await compiler.CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "nope", TokenBudget: 8000),
            Scope,
            Author);
        Assert.DoesNotContain(unknownBoundary.Content.Sections, s => s.Role == NovelContextSectionRole.StoryText);
        Assert.Contains(unknownBoundary.Content.Sections, s => s.Role == NovelContextSectionRole.Unresolved && s.Text.Contains("不在快照结构内"));
    }

    [Fact]
    public async Task Compile_EveryClaimSourceEntersTheReadSet()
    {
        var book = await OpenBookAsync();
        var ch1 = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var ch2 = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch2"), Scope, Author))!;
        var patch = new NovelDerivedPatch(
            (await SnapshotAsync(book.BookId))!,
            new NovelDerivationCoverage(
                "fixture-v1",
                "fp-two-sources",
                new Dictionary<string, long> { ["ch1"] = ch1.Revision, ["ch2"] = ch2.Revision },
                ["c1"],
                DateTimeOffset.UtcNow),
            Claims:
            [
                new StoryClaim(
                    "cl-two",
                    "lin",
                    "经历",
                    "跨章事实",
                    Sources:
                    [
                        Source("ch1", "c1", ch1.Revision, "第一章正文，归乡。"),
                        Source("ch2", "c1", ch2.Revision, "第二章正文，揭示身世。"),
                    ]),
            ]);
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(patch, "d-two", Scope, TaskActor)).Status);

        var snapshot = await SnapshotAsync(book.BookId);
        var compiler = Compiler(Store, Store);
        var pack = await compiler.CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.Review, TokenBudget: 8000),
            Scope,
            Author);
        Assert.Contains(pack.ReadSet, r => r.DocumentId == "ch1");
        Assert.Contains(pack.ReadSet, r => r.DocumentId == "ch2");

        // 改第二个来源文档：包必须失效（不能只盯第一条来源）。
        var edit = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-ch2",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch2"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch2",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "第二章改写", ExpectedVersion: ch2.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, edit.Status);
        var stale = await compiler.CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.Review, TokenBudget: 8000),
            Scope,
            Author);
        Assert.Contains(stale.Staleness.StaleInputs, s => s.DocumentId == "ch2");
    }

    [Fact]
    public async Task Compile_ReadDependenciesCommitThroughRealCore_AndFailAfterBaselineRepoint()
    {
        var book = await OpenBookAsync();
        var intent = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "intent"), Scope, Author))!;
        Assert.Equal(1, intent.Revision);

        // 作者改了意图文档（head=r2），但基线仍钉 r1。
        var edit = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-intent",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["intent"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "intent",
                        BlockPatches:
                        [
                            new NovelBlockPatch("i1", NovelBlockPatchKind.Upsert, "草稿：可以揭开身世", ExpectedVersion: intent.BlockVersions["i1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, edit.Status);

        var snapshot = await SnapshotAsync(book.BookId);
        Assert.Equal(2, snapshot.DocumentRevisions["intent"]);
        Assert.Equal(new NovelDocumentRef("intent", 1), snapshot.IntentRevision); // 基线仍钉 r1

        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);
        Assert.NotEqual(NovelContextStatus.InsufficientBudget, pack.Status);
        // 基线不进 head 级 ReadSet，但完整合同里带着它。
        Assert.DoesNotContain(pack.ReadSet, r => r.DocumentId == "intent");
        Assert.Equal(new NovelDocumentRef("intent", 1), pack.ReadDependencies.Baselines!.Intent);
        Assert.Contains(pack.IncludedSources, s => s.Category == "author-intent" && s.Revision == 1);

        // 用 pack 自带的完整读依赖提交另一篇正文：必须能成功（不能因为基线钉 r1 而被 head 校验误拒）。
        var generated = await Store.CommitAsync(
            new NovelCommitRequest(
                "gen-1",
                pack.ReadDependencies,
                new NovelWriteScope(book.BookId, "main", ["ch3"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "ch3",
                        NovelDocumentKind.Manuscript,
                        "第三章",
                        InitialBlocks: [Block("c1", "按旧基线生成的一章", NovelBlockOwnership.AiManaged)]),
                ],
                SourceTaskId: "task:novel-context"),
            Scope,
            Agent);
        Assert.Equal(NovelCommitStatus.Committed, generated.Status);
        Assert.Equal("task:novel-context",
            (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch3"), Scope, Author))!.SourceTaskId);

        // 作者把意图基线推进到 r2：同一个旧 pack 的读依赖必须被拒绝。
        var repoint = await Store.CommitAsync(
            new NovelCommitRequest(
                "repoint",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", [], [NovelWriteOperation.UpdateAuthorIntent]),
                [],
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef("intent", 2),
                    ExpectedIntent: snapshot.IntentRevision)),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, repoint.Status);

        var staleCommit = await Store.CommitAsync(
            new NovelCommitRequest(
                "gen-2",
                pack.ReadDependencies,
                new NovelWriteScope(book.BookId, "main", ["ch3"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch3",
                        BlockPatches: [new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "按旧基线继续写")]),
                ]),
            Scope,
            Agent);
        Assert.Equal(NovelCommitStatus.Conflict, staleCommit.Status);
        Assert.Equal(NovelErrorCodes.ReadSetChanged, staleCommit.Conflict!.Code);

        // 重新编译后新 pack 指向 r2 基线，可以继续提交。
        var freshSnapshot = await SnapshotAsync(book.BookId);
        var freshPack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(freshSnapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);
        Assert.Equal(new NovelDocumentRef("intent", 2), freshPack.ReadDependencies.Baselines!.Intent);
        var generatedDoc = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch3"), Scope, Author))!;
        var continued = await Store.CommitAsync(
            new NovelCommitRequest(
                "gen-3",
                freshPack.ReadDependencies,
                new NovelWriteScope(book.BookId, "main", ["ch3"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch3",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "按新基线继续写", ExpectedVersion: generatedDoc.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            Agent);
        Assert.Equal(NovelCommitStatus.Committed, continued.Status);
    }

    // ---------------- 作者范文/反例（#1121 建议方向 2） ----------------

    /// <summary>把作者范文/反例块写进作者意图文档，并让作者意图基线跟随本次写入。</summary>
    private async Task<NovelSnapshot> AppendIntentBlocksAsync(string bookId, params NovelBlock[] blocks)
    {
        var document = (await Store.GetDocumentAsync(new NovelDocumentQuery(bookId, "main", "intent"), Scope, Author))!;
        var snapshot = await SnapshotAsync(bookId);
        var result = await Store.CommitAsync(
            new NovelCommitRequest(
                $"style-material-{Guid.NewGuid():N}",
                new NovelReadSet([new NovelDocumentRef("intent", document.Revision)]),
                new NovelWriteScope(
                    bookId, "main", ["intent"],
                    [NovelWriteOperation.EditBlocks, NovelWriteOperation.UpdateAuthorIntent]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "intent",
                        ExpectedRevision: document.Revision,
                        BlockPatches:
                        [
                            .. blocks.Select(block => new NovelBlockPatch(
                                block.BlockId, NovelBlockPatchKind.Upsert, block.Text,
                                Ownership: block.Ownership, BlockKind: block.BlockKind)),
                        ]),
                ],
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef("intent", 0),
                    ExpectedIntent: snapshot.IntentRevision,
                    IntentFollowsWrite: true)),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
        return await SnapshotAsync(bookId);
    }

    /// <summary>作者范文不进硬约束，而是独立分段；非范文块仍按原顺序原文留在硬约束里。</summary>
    [Fact]
    public async Task Compile_AuthorStyleSamples_LandInTheirOwnSections()
    {
        var book = await OpenBookAsync();
        // 范文/反例是手写的合成样例。
        var sampleText = "雨点打在百叶箱上，她数到第三下才去开门。老魏在屋里咳了一声。";
        var counterText = "她心里五味杂陈，泪水模糊了双眼。";
        var snapshot = await AppendIntentBlocksAsync(
            book.BookId,
            [
                new NovelBlock("style-sample-1", sampleText, NovelBlockOwnership.Author, false, "style-sample"),
                new NovelBlock("style-counter-1", counterText, NovelBlockOwnership.Author, false, "style-counter-sample"),
            ]);

        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);

        var constraint = Assert.Single(pack.Content.Sections, s => s.Role == NovelContextSectionRole.AuthorConstraint);
        Assert.DoesNotContain(sampleText, constraint.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(counterText, constraint.Text, StringComparison.Ordinal);
        Assert.Contains("主角不得提前知道身世", constraint.Text, StringComparison.Ordinal);

        var sample = Assert.Single(pack.Content.Sections, s => s.Role == NovelContextSectionRole.StyleSample);
        Assert.Equal(sampleText, sample.Text);
        var counter = Assert.Single(pack.Content.Sections, s => s.Role == NovelContextSectionRole.StyleCounterSample);
        Assert.Equal(counterText, counter.Text);
    }

    /// <summary>AI 管理的块带同一 BlockKind 也只是普通作者基线文本：模型不能自己往契约里塞“范文”。</summary>
    [Fact]
    public async Task Compile_AiManagedBlockWithStyleKind_StaysAHardConstraint()
    {
        var book = await OpenBookAsync();
        var aiText = "AI 自己写的所谓范文：海风呜咽着，仿佛在诉说岛上的往事。";
        var snapshot = await AppendIntentBlocksAsync(
            book.BookId,
            [new NovelBlock("style-sample-2", aiText, NovelBlockOwnership.AiManaged, false, "style-sample")]);

        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);

        Assert.DoesNotContain(pack.Content.Sections, s => s.Role == NovelContextSectionRole.StyleSample);
        var constraint = Assert.Single(pack.Content.Sections, s => s.Role == NovelContextSectionRole.AuthorConstraint);
        Assert.Contains(aiText, constraint.Text, StringComparison.Ordinal);
    }

    /// <summary>没有范文块时编译结果与修复前逐字节一致（硬约束文字与顺序不变）。</summary>
    [Fact]
    public async Task Compile_WithoutStyleSamples_KeepsConstraintBytes()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);

        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);

        var constraint = Assert.Single(pack.Content.Sections, s => s.Role == NovelContextSectionRole.AuthorConstraint);
        Assert.Equal(
            "作者硬约束（author-intent intent r1，必须遵守，不得被裁剪）：\n- 主角不得提前知道身世",
            constraint.Text);
        Assert.DoesNotContain(pack.Content.Sections, s => s.Role == NovelContextSectionRole.StyleSample);
        Assert.DoesNotContain(pack.Content.Sections, s => s.Role == NovelContextSectionRole.StyleCounterSample);
    }

    /// <summary>章纲（作者规划）目的拿不到范文/反例：不给“把范文抄成文风戒律”的机会。</summary>
    [Fact]
    public async Task Compile_PlanPurpose_ExcludesStyleMaterials()
    {
        var book = await OpenBookAsync();
        var sampleText = "范文：她把伞收起来，抖了两下。";
        var snapshot = await AppendIntentBlocksAsync(
            book.BookId,
            [new NovelBlock("style-sample-1", sampleText, NovelBlockOwnership.Author, false, "style-sample")]);

        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.AuthorPlanning, SceneId: "n1", TokenBudget: 8000),
            Scope,
            Author);

        Assert.DoesNotContain(pack.Content.Sections, s => s.Role == NovelContextSectionRole.StyleSample);
        Assert.DoesNotContain(pack.Content.Sections, s => s.Text.Contains(sampleText, StringComparison.Ordinal));
    }

    /// <summary>
    /// 同一文档的多个设定块各自带块 id 的头部（#1126）：volume-outline 里开书种子与每章章纲
    /// 原本共用 `[设定 volume-outline rN]`，模型分不清哪块是种子、哪块是本章章纲。
    /// </summary>
    [Fact]
    public async Task Compile_SettingBlocks_CarryTheirOwnBlockIdInTheHeader()
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "open-headers",
                "头部",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "intent", NovelDocumentKind.Outline, "作者意图",
                        [Block("i1", "主角不得提前知道身世")]),
                    new NovelInitialDocument(
                        "volume-outline", NovelDocumentKind.Outline, "总纲",
                        [
                            Block("trial-ch1", "开书种子：前三章大纲。"),
                            Block("ch2-plan", "第二章章纲：接续第一章的观测簿。"),
                        ]),
                ],
                IntentRevision: new NovelDocumentRef("intent", 1)),
            Scope,
            Author);

        var snapshot = await SnapshotAsync(book.BookId);
        var pack = await Compiler(Store, Store).CompileAsync(
            new NovelContextRequest(snapshot, NovelContextPurpose.AuthorPlanning, TokenBudget: 8000),
            Scope,
            Author);

        var settings = pack.Content.Sections
            .Where(section => section.Role == NovelContextSectionRole.AuthorIntent
                && section.DocumentId == "volume-outline")
            .ToArray();
        Assert.Equal(2, settings.Length);
        Assert.StartsWith("[设定 volume-outline r1 · trial-ch1]", settings[0].Text, StringComparison.Ordinal);
        Assert.StartsWith("[设定 volume-outline r1 · ch2-plan]", settings[1].Text, StringComparison.Ordinal);
        Assert.NotEqual(
            settings[0].Text.Split('\n')[0],
            settings[1].Text.Split('\n')[0]);
    }
}
