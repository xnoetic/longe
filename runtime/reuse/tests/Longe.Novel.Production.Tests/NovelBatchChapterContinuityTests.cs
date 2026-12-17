using System.Text.Json;
using Longe.Novel.Context;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;
using LongePlugins.NovelContext;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// #1126 端到端：第 3 章的章纲与起草请求必须带第 1、2 章正文片段，且不能读到后章正文。
///
/// 用**真实** <see cref="NovelContextCompiler"/>（不是测试替身）配真实 core 权威与真实 durable 语义，
/// 复现真实试写里的结构：结构只有已写完的章节点（第 1、2 章，外加一个不该被读到的第 4 章），
/// 第 3 章自己的节点要到起草提交才创建。
/// </summary>
public sealed class NovelBatchChapterContinuityTests : IAsyncLifetime
{
    private NovelCoreFixture _fixture = null!;
    private ScriptedGenerationModel _model = null!;
    private ScriptedGenerationModel _reviewModel = null!;
    private NovelReviewService _review = null!;
    private RecordingContextCompiler _context = null!;
    private string _bookId = string.Empty;
    private long _planRevision;
    private long _contractRevision;

    private NovelCaller Caller => new(_fixture.Scope, _fixture.Author);

    public async Task InitializeAsync()
    {
        _fixture = await NovelCoreFixture.CreateAsync();
        _model = new ScriptedGenerationModel();
        _reviewModel = new ScriptedGenerationModel();
        _review = new NovelReviewService(
            _fixture.Store,
            () => _reviewModel,
            () => NovelModelStatus.AvailableOn("test", "review"));
        // 真实 core provider 同时实现 INovelStore 与 IStoryArchiveService（fixture 只暴露前者）。
        var archive = (IStoryArchiveService)_fixture.Store;
        _context = new RecordingContextCompiler(new NovelContextCompiler(
            _fixture.Store,
            archive,
            new UnavailableExtractor(),
            () => new NovelContextOptions()));
        var book = await _fixture.CreateEmptyBookAsync();
        _bookId = book.BookId;
        (_planRevision, _contractRevision) = await _fixture.SeedApprovedPlanAsync(book.BookId);
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private BatchProposal Proposal(int chapterStart, int chapterEnd)
        => new(
            _bookId, "main", _planRevision, _contractRevision,
            [
                new NovelDocumentRef("volume-outline", _planRevision),
                new NovelDocumentRef("creative-contract", _contractRevision),
            ],
            chapterStart, chapterEnd,
            new ProductionBudget(8, MaxRepairRounds: 1),
            new ProductionStopConditions(StopOnHardConflict: false),
            PovEntityId: "shen-yan",
            ContextTokenBudget: 6000);

    /// <summary>
    /// 直接种一章已经写完的正文并绑定结构节点（模拟本批之前写完的章节；不经过批次引擎）。
    /// </summary>
    private async Task SeedChapterAsync(int chapter, string body, string? nodeId = null)
    {
        const string branchId = "main";
        var documentId = NovelIds.ChapterDocumentId(chapter);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var result = await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                $"seed-chapter-{chapter}-{Guid.NewGuid():N}",
                new NovelReadSet([]),
                new NovelWriteScope(
                    _bookId, branchId, [documentId],
                    [NovelWriteOperation.CreateDocument, NovelWriteOperation.ChangeStructure]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        documentId,
                        NovelDocumentKind.Manuscript,
                        $"第 {chapter} 章",
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("body", body, NovelBlockOwnership.Author)]),
                    new NovelChange(
                        NovelChangeKind.EditStructure,
                        Structure: new NovelStructureEdit(
                            nodeId ?? $"chapter-node-{chapter:D4}",
                            NovelStructureEditKind.Upsert,
                            NovelStructureNodeKind.Chapter,
                            ParentId: null,
                            OrderKey: chapter.ToString("D6"),
                            Title: $"第 {chapter} 章",
                            DocumentId: documentId)),
                ],
                BaseSnapshot: snapshot,
                Message: "seed chapter"),
            _fixture.Scope,
            _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    private async Task<DurableTaskHarness> PrepareAsync(BatchProposal proposal)
    {
        var durable = new RecordingDurableTasks();
        var service = new NovelProductionService(
            _fixture.Store,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => _review,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));
        var batch = await service.ProposeBatchAsync("batch-1", Caller, proposal);
        await service.ApproveBatchAsync("batch-1-approve", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync(
            "batch-1-start", Caller, _bookId, "main", batch.BatchId);
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                _fixture.Store,
                () => _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => _review,
                () => _context),
            taskId: taskId);
        harness.WithInput(durable.Creates[^1].Input);
        return harness;
    }

    private static string ChapterReply(string body)
        => JsonSerializer.Serialize(new
        {
            title = "第三章 缓",
            bodyMarkdown = body,
            plotChanges = new[] { "接续上一章" },
            characterChanges = new[] { "周启继续核对取件单" },
            coverageGaps = Array.Empty<string>(),
            nextChapterPlan = "第二只表",
        });

    [Fact]
    public async Task ChapterThree_PlanAndDraft_SeeEarlierChaptersButNotLaterOnes()
    {
        await SeedChapterAsync(1, "第一章正文：周启回到老城，卷帘门旁贴着拆迁告示。");
        await SeedChapterAsync(2, "第二章正文：七张取件单摊在柜台上，最早一张背面写着“缓”。");
        await SeedChapterAsync(4, "第四章正文：这段未来正文不能出现在第三章的任何请求里。");
        _model
            .Reply(ModelEnvelopes.Plan("第3章：接续第二章的取件单。"))
            .Reply(ChapterReply("第三章正文：他先把第一张取件单翻过来。"));
        _reviewModel.Reply("[]");

        var harness = await PrepareAsync(Proposal(3, 3));
        await harness.RunAsync();

        var plan = _model.Calls.Single(call => call.MemoKey.EndsWith(":plan", StringComparison.Ordinal));
        var draft = _model.Calls.Single(call => call.MemoKey.EndsWith(":draft", StringComparison.Ordinal));
        foreach (var (label, prompt) in new[] { ("plan", plan.UserPrompt), ("draft", draft.UserPrompt) })
        {
            Assert.Contains("[excerpt chapter-0001#body@", prompt, StringComparison.Ordinal);
            Assert.Contains("[excerpt chapter-0002#body@", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("不在快照结构内", prompt, StringComparison.Ordinal);
            Assert.True(prompt.Contains("第一章正文：周启回到老城", StringComparison.Ordinal), label);
            Assert.True(prompt.Contains("第二章正文：七张取件单摊在柜台上", StringComparison.Ordinal), label);
        }

        // 起草目的（DraftScene）不能读到后章正文；章纲是 AuthorPlanning，按设计允许把后章作为
        // 「尚未发生的计划」出现，所以未来正文只在起草请求上断言。
        Assert.DoesNotContain("[excerpt chapter-0004#", draft.UserPrompt, StringComparison.Ordinal);

        // 起草请求还要带章节定位（#1126）。
        Assert.Contains("本次写第 3 章", draft.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("从第 2 章的章纲与正文结尾接续", draft.UserPrompt, StringComparison.Ordinal);

        // 上下文包：边界落在第 2 章节点上，正文片段不再因「边界不可判定」整体排除。
        var draftPack = _context.Packs.Single(
            pack => pack.Request.Purpose == NovelContextPurpose.DraftScene
                && pack.Request.SceneId == "chapter-node-0002");
        var unresolved = string.Join(
            "\n",
            draftPack.Content.Sections
                .Where(section => section.Role == NovelContextSectionRole.Unresolved)
                .Select(section => section.Text));
        Assert.DoesNotContain("不在快照结构内", unresolved, StringComparison.Ordinal);
        var storyText = string.Join(
            "\n",
            draftPack.Content.Sections
                .Where(section => section.Role == NovelContextSectionRole.StoryText)
                .Select(section => section.Text));
        Assert.Contains("[excerpt chapter-0001#body@", storyText, StringComparison.Ordinal);
        Assert.Contains("[excerpt chapter-0002#body@", storyText, StringComparison.Ordinal);
        Assert.DoesNotContain("[excerpt chapter-0004#", storyText, StringComparison.Ordinal);

        // 本章提交后才创建自己的结构节点（顺序不变：推导发生在请求之前）。
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        Assert.Contains(snapshot.Structure, node => node.DocumentId == NovelIds.ChapterDocumentId(3));
    }

    [Fact]
    public async Task ChapterThree_WithOnlyEarlierChapterNodes_StillSeesTheirBodies()
    {
        // 真实试写的形状：结构里只有第 1、2 章节点（第 3 章节点要到起草提交才创建）。
        // 修复前推导出合成 id chapter-node-0003，编译器判定边界不可判定，正文整体被排除。
        await SeedChapterAsync(1, "第一章正文：周启回到老城，卷帘门旁贴着拆迁告示。");
        await SeedChapterAsync(2, "第二章正文：七张取件单摊在柜台上，最早一张背面写着“缓”。");
        _model
            .Reply(ModelEnvelopes.Plan("第3章：接续第二章的取件单。"))
            .Reply(ChapterReply("第三章正文：他先把第一张取件单翻过来。"));
        _reviewModel.Reply("[]");

        var harness = await PrepareAsync(Proposal(3, 3));
        await harness.RunAsync();

        var plan = _model.Calls.Single(call => call.MemoKey.EndsWith(":plan", StringComparison.Ordinal));
        var draft = _model.Calls.Single(call => call.MemoKey.EndsWith(":draft", StringComparison.Ordinal));
        foreach (var prompt in new[] { plan.UserPrompt, draft.UserPrompt })
        {
            Assert.Contains("[excerpt chapter-0001#body@", prompt, StringComparison.Ordinal);
            Assert.Contains("[excerpt chapter-0002#body@", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("不在快照结构内", prompt, StringComparison.Ordinal);
        }

        var draftPack = _context.Packs.Single(
            pack => pack.Request.Purpose == NovelContextPurpose.DraftScene);
        Assert.Equal("chapter-node-0002", draftPack.Request.SceneId);
        var unresolved = string.Join(
            "\n",
            draftPack.Content.Sections
                .Where(section => section.Role == NovelContextSectionRole.Unresolved)
                .Select(section => section.Text));
        Assert.DoesNotContain("不在快照结构内", unresolved, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FirstChapter_PromptsSayThereIsNoPredecessor_AndReviseHasNoPositioning()
    {
        var body = "他推开门，铺子里一股旧机油味。";
        _model
            .Reply(ModelEnvelopes.Plan("第1章：开篇。"))
            .Reply(ChapterReply(body))
            .Reply("修订后的正文");
        // 审校报一条 major 硬冲突，逼出 revise0（修订提示不该有章节定位段）。
        _reviewModel.Reply(ModelEnvelopes.Findings(
            NovelIds.ChapterDocumentId(1), "body", "铺子里一股旧机油味"));
        _reviewModel.Reply("[]");

        var harness = await PrepareAsync(Proposal(1, 1));
        await harness.RunAsync();

        var plan = _model.Calls.Single(call => call.MemoKey.EndsWith(":plan", StringComparison.Ordinal));
        var draft = _model.Calls.Single(call => call.MemoKey.EndsWith(":draft", StringComparison.Ordinal));
        foreach (var prompt in new[] { plan.UserPrompt, draft.UserPrompt })
        {
            Assert.Contains("本次写第 1 章", prompt, StringComparison.Ordinal);
            Assert.Contains("没有前序章节可接续", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("从上一章接续", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("从第 0 章", prompt, StringComparison.Ordinal);
        }

        var revise = _model.Calls.Single(
            call => call.MemoKey.EndsWith(":revise0", StringComparison.Ordinal));
        Assert.DoesNotContain("章节定位", revise.UserPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("本次写第 1 章", revise.UserPrompt, StringComparison.Ordinal);
    }

    /// <summary>记录的上下文编译器：委托真实实现，留下每个包供断言。</summary>
    private sealed class RecordingContextCompiler(INovelContextService inner) : INovelContextService
    {
        public List<NovelContextPack> Packs { get; } = [];

        public async ValueTask<NovelContextPack> CompileAsync(
            NovelContextRequest request,
            NovelScope scope,
            NovelActor actor,
            CancellationToken cancellation = default)
        {
            var pack = await inner.CompileAsync(request, scope, actor, cancellation).ConfigureAwait(false);
            Packs.Add(pack);
            return pack;
        }

        public ValueTask<NovelContextIndexStatus> GetIndexStatusAsync(
            string bookId,
            string branchId,
            NovelScope scope,
            NovelActor actor,
            CancellationToken cancellation = default)
            => inner.GetIndexStatusAsync(bookId, branchId, scope, actor, cancellation);
    }

    /// <summary>未配置的派生提取器（本测试只关心正文边界，不产生派生）。</summary>
    private sealed class UnavailableExtractor : IBiographyExtractor
    {
        public string ExtractorVersion => "unconfigured";

        public bool IsAvailable => false;

        public ValueTask<NovelExtractionResult> ExtractAsync(
            NovelExtractionRequest request, CancellationToken cancellation = default)
            => ValueTask.FromResult(new NovelExtractionResult(
                null, "fp", "unconfigured",
                new NovelFailure(NovelErrorCodes.Unavailable, "未配置")));
    }
}
