using Microsoft.Extensions.AI;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>测试侧构造 in-flight 意图记录体（与 provider 的持久化形状一致）。</summary>
internal static class InflightPayloads
{
    public static string Concept(string requestId, string fingerprint)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            requestId,
            fingerprint,
            operation = "generate-concepts",
            provider = "test",
            model = "scripted",
        });
}

/// <summary>
/// N06（#1048）开书规划：候选概念、方向采纳与创作契约、非正史大纲分支。
/// 全部走真实 core 权威（<see cref="NovelCoreFixture"/>）+ 确定性脚本模型。
/// </summary>
public sealed class NovelPlanningTests : IAsyncLifetime
{
    private NovelCoreFixture _fixture = null!;
    private ScriptedGenerationModel _model = null!;

    private NovelCaller Caller => new(_fixture.Scope, _fixture.Author);

    public async Task InitializeAsync()
    {
        _fixture = await NovelCoreFixture.CreateAsync();
        _model = new ScriptedGenerationModel();
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private NovelPlanningService CreateService(
        ScriptedGenerationModel? model = null,
        NovelModelStatus? status = null)
    {
        var scripted = model ?? _model;
        var resolved = status ?? NovelModelStatus.AvailableOn("test", "scripted");
        return new NovelPlanningService(
            _fixture.Store,
            () => resolved.Available ? scripted : null,
            () => resolved);
    }

    private static OpeningBrief Brief(
        string bookId, string raw = "想写一个冬天的悬疑故事", IReadOnlyList<string>? excluded = null)
        => new("brief-1", bookId, raw, ["悬疑"], excluded ?? []);

    private static async Task<Exception?> CaptureAsync<T>(Task<T> task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception failure)
        {
            return failure;
        }
    }

    private async Task<ConceptGenerationResult> GenerateAsync(
        NovelPlanningService service, string bookId, string requestId, OpeningBrief? brief = null)
        => await service.GenerateConceptsAsync(requestId, Caller, brief ?? Brief(bookId));

    [Fact]
    public async Task GenerateConcepts_EmptyBook_ReturnsThreeComparableCandidates()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();

        var result = await service.GenerateConceptsAsync(
            "concepts-1", Caller, Brief(book.BookId));

        Assert.Equal(3, result.Concepts.Count);
        Assert.Equal(1, result.ModelCalls);
        Assert.Equal("雪落长街", result.Concepts[0].Title);
        // 不默认修仙：题材来自 brief，候选各自独立可比较。
        Assert.All(result.Concepts, concept => Assert.False(string.IsNullOrWhiteSpace(concept.CoreConflict)));
        Assert.Single(_model.Calls);
        // 用户简报真的进了提示载荷（JSON 会把非 ASCII 转义，故按解析后的值断言）。
        using var prompt = System.Text.Json.JsonDocument.Parse(_model.Calls[0].UserPrompt);
        var genres = prompt.RootElement.GetProperty("brief").GetProperty("preferredGenres");
        Assert.Equal("悬疑", genres[0].GetString());
    }

    [Fact]
    public async Task GenerateConcepts_SameRequestReplaysResult_WithoutSecondModelCall()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();

        var first = await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId));
        var replayed = await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId));

        Assert.Equal(first.Concepts.Select(item => item.Title), replayed.Concepts.Select(item => item.Title));
        Assert.Single(_model.Calls);
        Assert.Equal(1, _model.CompletedCalls);
    }

    [Fact]
    public async Task GenerateConcepts_SameRequestDifferentBrief_IsRequestConflict()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();

        await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId, "悬疑"));

        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId, "甜宠")));

        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
        Assert.Single(_model.Calls);
    }

    [Fact]
    public async Task GenerateConcepts_UnresolvedInflightFailsUnknown_AndNeverCallsAgain()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        // 模拟“意图已持久、调用前崩溃”：in-flight 记录在，结果记录不在。
        var fingerprint = NovelPlanningService.ConceptRequestFingerprint(
            Brief(book.BookId), new ConceptGenerationOptions(), Caller);
        var seeded = await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "seed-inflight", book.BookId, "main",
                [new NovelRecordChange(
                    NovelRecordKinds.PlanningInflight, $"concepts:concepts-1",
                    InflightPayloads.Concept("concepts-1", fingerprint), CreateOnly: true)]),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, seeded.Status);
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();

        var unknown = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId)));

        Assert.Equal(NovelErrorCodes.OutcomeUnknown, unknown.Failure.Code);
        Assert.Empty(_model.Calls);
    }

    [Fact]
    public async Task GenerateConcepts_UnparseableOutputRecordsFailure_AndReplaysWithoutRecall()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply("这不是 JSON").Reply("不应该被第二次调用");
        var service = CreateService();

        var first = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId)));
        Assert.Equal(NovelProductionErrorCodes.InvalidModelOutput, first.Failure.Code);

        var replay = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId)));
        Assert.Equal(NovelProductionErrorCodes.InvalidModelOutput, replay.Failure.Code);
        Assert.Single(_model.Calls);
    }

    [Fact]
    public async Task GenerateConcepts_ModelUnavailable_IsExplicitAndCallsNothing()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        var service = CreateService(status: NovelModelStatus.Unavailable("llm-route-not-configured"));

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId)));

        Assert.Equal(NovelProductionErrorCodes.LlmUnavailable, failure.Failure.Code);
        Assert.Contains("llm-route-not-configured", failure.Message, StringComparison.Ordinal);
        Assert.Empty(_model.Calls);
    }

    [Fact]
    public async Task DecideDirection_Adopted_WritesContractSeedDocumentsAndIntentBaseline()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();
        await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId));

        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        var decision = await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [ids[1]], [ids[2]], [], "想要更冷的笔调"));

        var adopted = Assert.IsType<DirectionDecision.Adopted>(decision);
        Assert.Equal(NovelIds.ContractDocumentId, adopted.ContractId);
        Assert.Equal(1, adopted.ContractRevision);
        Assert.Contains(NovelIds.ProtagonistDocumentId, adopted.SeedDocumentIds);
        Assert.Contains(NovelIds.WorldDocumentId, adopted.SeedDocumentIds);

        var snapshot = await _fixture.SnapshotAsync(book.BookId);
        // 作者选择形成 AuthorIntent 基线：指向创作契约文档的真实修订，不是分支 head。
        Assert.NotNull(snapshot.IntentRevision);
        Assert.Equal(NovelIds.ContractDocumentId, snapshot.IntentRevision!.DocumentId);
        Assert.Equal(adopted.ContractRevision, snapshot.IntentRevision.Revision);

        // 种子文档与试写章真实存在；主角来自混搭的第二个概念。
        Assert.Contains("陆七",
            await _fixture.DocumentTextAsync(book.BookId, NovelIds.ProtagonistDocumentId),
            StringComparison.Ordinal);
        // 混搭：主角取第二个概念，世界规则取第三个概念（两处来源都被采纳）。
        Assert.Contains("任务失败扣除寿命",
            await _fixture.DocumentTextAsync(book.BookId, NovelIds.WorldDocumentId),
            StringComparison.Ordinal);
        Assert.NotNull(await _fixture.DocumentTextAsync(book.BookId, NovelIds.TrialChapterDocumentId));
        Assert.Contains("volume-outline", snapshot.DocumentRevisions.Keys);
    }

    [Fact]
    public async Task DecideDirection_ContradictingExclusion_NeedsDecisionAndWritesNoDocuments()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();
        await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId));

        // 第三个候选是系统流；排除“系统”与该候选的核心承诺互斥 → 必须让作者拍板。
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var decision = await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(generated.Concepts[2].ConceptId, [], [], ["系统"], null));

        var needs = Assert.IsType<DirectionDecision.NeedsDecision>(decision);
        Assert.NotEmpty(needs.Contradictions);
        var snapshot = await _fixture.SnapshotAsync(book.BookId);
        Assert.DoesNotContain(NovelIds.ContractDocumentId, snapshot.DocumentRevisions.Keys);
        Assert.Null(snapshot.IntentRevision);
    }

    [Fact]
    public async Task DecideDirection_ReplayReturnsSameRecord_AndDifferentChoiceConflicts()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();
        await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId));

        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var choice = new DirectionChoice(generated.Concepts[0].ConceptId, [], [], [], "冷笔调");
        var first = Assert.IsType<DirectionDecision.Adopted>(
            await service.DecideDirectionAsync("decide-1", Caller, book.BookId, "main", choice));
        var replayed = Assert.IsType<DirectionDecision.Adopted>(
            await service.DecideDirectionAsync("decide-1", Caller, book.BookId, "main", choice));
        Assert.Equal(first.ContractRevision, replayed.ContractRevision);

        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.DecideDirectionAsync(
                "decide-1", Caller, book.BookId, "main",
                new DirectionChoice(generated.Concepts[1].ConceptId, [], [], [], null)));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
    }

    [Fact]
    public async Task DecideDirection_RequiresHumanActor()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();
        await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId));

        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.DecideDirectionAsync(
                "decide-1", new NovelCaller(_fixture.Scope, _fixture.Agent), book.BookId, "main",
                new DirectionChoice(generated.Concepts[0].ConceptId, [], [], [], null)));

        Assert.Equal(NovelErrorCodes.Forbidden, failure.Failure.Code);
    }

    [Fact]
    public async Task ProposeVariant_SameRequestReplays_WithoutCreatingSecondBranch()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Variant("甲"));
        var service = CreateService();

        var draft = new VariantDraft(
            book.BookId, "main", "第一章末主角提前遇到旧敌", ["旧敌仍活着"], ["提前翻脸"]);
        var first = await service.ProposeVariantAsync("variant-1", Caller, draft);
        var replayed = await service.ProposeVariantAsync("variant-1", Caller, draft);

        Assert.Equal(first.VariantId, replayed.VariantId);
        Assert.Equal(first.BranchId, replayed.BranchId);
        Assert.Single(_model.Calls);
        var book2 = await _fixture.Store.GetBookAsync(book.BookId, _fixture.Scope, _fixture.Author);
        Assert.Equal(2, book2!.Branches.Count); // main + 一个非正史分支
    }

    [Fact]
    public async Task SelectVariant_SelectsPlan_RejectsSiblings_AndDoesNotPromoteFacts()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Variant("甲")).Reply(ModelEnvelopes.Variant("乙"));
        var service = CreateService();
        var variantA = await service.ProposeVariantAsync(
            "variant-a", Caller,
            new VariantDraft(book.BookId, "main", "分支甲", [], []));
        var variantB = await service.ProposeVariantAsync(
            "variant-b", Caller,
            new VariantDraft(book.BookId, "main", "分支乙", [], []));

        var outcome = await service.SelectVariantAsync("select-a", Caller, book.BookId, variantA.VariantId);

        var selected = Assert.IsType<VariantSelectionOutcome.Selected>(outcome);
        Assert.Equal(variantA.VariantId, selected.VariantId);
        var variants = await service.ListVariantsAsync(Caller, book.BookId);
        Assert.Equal(OutlineVariantStatus.Selected,
            variants.Single(item => item.VariantId == variantA.VariantId).Status);
        Assert.Equal(OutlineVariantStatus.Rejected,
            variants.Single(item => item.VariantId == variantB.VariantId).Status);

        // 选中只是当前计划：main 分支的文档向量没有因为变体推演而变化，也没有把计划事件写成正文。
        var mainSnapshot = await _fixture.SnapshotAsync(book.BookId);
        Assert.DoesNotContain(NovelIds.TrialChapterDocumentId, mainSnapshot.DocumentRevisions.Keys);
        Assert.Null(mainSnapshot.CanonRevision);
    }

    [Fact]
    public async Task SelectVariant_WhenSourceSettingsChanged_ReturnsConflictInsteadOfOverwriting()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Variant("甲"));
        var service = CreateService();
        await _fixture.AuthorEditAsync(book.BookId, "main", "volume-outline", "b1", "原始大纲");
        var variant = await service.ProposeVariantAsync(
            "variant-a", Caller,
            new VariantDraft(book.BookId, "main", "分支甲", [], []));

        // 源设定在推演之后被作者改写 → 旧候选不得覆盖新设定。
        await _fixture.AuthorEditAsync(book.BookId, "main", "volume-outline", "b1", "作者新大纲");

        var outcome = await service.SelectVariantAsync("select-a", Caller, book.BookId, variant.VariantId);

        var conflict = Assert.IsType<VariantSelectionOutcome.Conflict>(outcome);
        Assert.True(conflict.CurrentBranchRevision > variant.BaseSnapshotRevision);
        var variants = await service.ListVariantsAsync(Caller, book.BookId);
        Assert.Equal(OutlineVariantStatus.Proposed,
            variants.Single(item => item.VariantId == variant.VariantId).Status);
        Assert.Equal("作者新大纲",
            await _fixture.DocumentTextAsync(book.BookId, "volume-outline"));
    }

    [Fact]
    public async Task SelectVariant_RequiresHumanActor()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Variant("甲"));
        var service = CreateService();
        var variant = await service.ProposeVariantAsync(
            "variant-a", Caller, new VariantDraft(book.BookId, "main", "分支甲", [], []));

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.SelectVariantAsync(
                "select-a", new NovelCaller(_fixture.Scope, _fixture.Agent), book.BookId, variant.VariantId));

        Assert.Equal(NovelErrorCodes.Forbidden, failure.Failure.Code);
    }

    [Fact]
    public async Task CompareVariants_ReportsConsequencesWithoutFakeScore()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Variant("甲")).Reply(ModelEnvelopes.Variant("乙"));
        var service = CreateService();
        var a = await service.ProposeVariantAsync(
            "variant-a", Caller, new VariantDraft(book.BookId, "main", "分支甲", ["假设甲"], []));
        var b = await service.ProposeVariantAsync(
            "variant-b", Caller, new VariantDraft(book.BookId, "main", "分支乙", ["假设乙"], []));

        var comparison = await service.CompareVariantsAsync(Caller, book.BookId, a.VariantId, b.VariantId);

        Assert.Equal(2, comparison.ImmediateConsequences.Count);
        Assert.Contains(comparison.ImmediateConsequences, item => item.StartsWith(a.VariantId, StringComparison.Ordinal));
        Assert.Contains(comparison.LongTermConsequences, item => item.StartsWith(b.VariantId, StringComparison.Ordinal));
        Assert.Contains(comparison.CharacterMotivations, item => item.Contains("复仇", StringComparison.Ordinal));
        // 模型给出的不确定假设优先于草稿声明（草稿只是输入）。
        Assert.Contains(comparison.UncertainAssumptions,
            item => item.Contains("假定旧敌仍活着", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExpandSettingDocument_WritesAiManagedDocument_AndReplaysIdempotently()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply("# 世界规则\n\n夜禁").Reply("# 不应该再次调用");
        var service = CreateService();

        var first = await service.ExpandSettingDocumentAsync(
            "expand-1", Caller, book.BookId, "main", "world-sheet", "补一套夜禁规则");
        var replayed = await service.ExpandSettingDocumentAsync(
            "expand-1", Caller, book.BookId, "main", "world-sheet", "补一套夜禁规则");

        Assert.Equal(first.NewRevision, replayed.NewRevision);
        Assert.Single(_model.Calls);
        Assert.Contains("夜禁", await _fixture.DocumentTextAsync(book.BookId, "world-sheet"),
            StringComparison.Ordinal);
        // 模型输出写入 AI 区，不冒充作者手写。
        var document = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(book.BookId, "main", "world-sheet"), _fixture.Scope, _fixture.Author);
        Assert.All(document!.Blocks, block => Assert.Equal(NovelBlockOwnership.AiManaged, block.Ownership));
    }

    [Fact]
    public async Task LlmAdapter_PassesConfiguredRouteAndModelThroughChatOptions()
    {
        var client = new CapturingLlmClient("{\"ok\":true}");
        var route = new NovelModelRoute("deepseek", "deepseek-chat", 0.3f, 512);
        var adapter = new LlmNovelGenerationModel(client, () => route);

        var text = await adapter.GenerateAsync(
            new NovelGenerationRequest("memo", "system", "user", 256));

        Assert.Equal("{\"ok\":true}", text);
        Assert.Equal(1, client.ResponseCalls);
        Assert.NotNull(client.LastOptions);
        // 规范实现 LlmCallConfig.CreateChatOptions：ModelId = 纯 model，路由走 longe:provider。
        Assert.Equal("deepseek-chat", client.LastOptions!.ModelId);
        Assert.True(client.LastOptions.AdditionalProperties!.TryGetValue("longe:provider", out var pinned));
        Assert.Equal("deepseek", pinned);
        Assert.Equal(256, client.LastOptions.MaxOutputTokens);
        Assert.Equal(0.3f, client.LastOptions.Temperature);
        Assert.Equal(ChatRole.System, client.LastMessages[0].Role);
        Assert.Equal(ChatRole.User, client.LastMessages[1].Role);
    }

    [Fact]
    public async Task LlmAdapter_UnconfiguredRoute_IsUnavailableAndNeverCallsClient()
    {
        var client = new CapturingLlmClient();
        var adapter = new LlmNovelGenerationModel(client, () => null);

        Assert.Equal("llm-route-not-configured",
            LlmNovelGenerationModel.Probe(client, null).Reason);
        Assert.False(LlmNovelGenerationModel.Probe(client, null).Available);

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await adapter.GenerateAsync(new NovelGenerationRequest("memo", "s", "u")));
        Assert.Equal(NovelProductionErrorCodes.LlmUnavailable, failure.Failure.Code);
        Assert.Equal(0, client.ResponseCalls);
    }

    [Fact]
    public async Task GenerateConcepts_TwoConcurrentServices_OnlyOneCallsTheModel()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var arrived = 0;
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task BarrierAsync(string kind, string recordId)
        {
            if (kind != NovelRecordKinds.PlanningInflight || recordId != "concepts:race-1")
            {
                return;
            }

            if (Interlocked.Increment(ref arrived) == 2)
            {
                bothArrived.TrySetResult();
            }

            await bothArrived.Task.ConfigureAwait(false);
        }

        var storeA = new InterceptingNovelStore(_fixture.Store) { BeforeGetRecord = BarrierAsync };
        var storeB = new InterceptingNovelStore(_fixture.Store) { BeforeGetRecord = BarrierAsync };
        var serviceA = new NovelPlanningService(
            storeA, () => _model, () => NovelModelStatus.AvailableOn("test", "scripted"));
        var serviceB = new NovelPlanningService(
            storeB, () => _model, () => NovelModelStatus.AvailableOn("test", "scripted"));

        var first = serviceA.GenerateConceptsAsync("race-1", Caller, Brief(book.BookId)).AsTask();
        var second = serviceB.GenerateConceptsAsync("race-1", Caller, Brief(book.BookId)).AsTask();
        var failures = await Task.WhenAll(CaptureAsync(first), CaptureAsync(second));

        // 真实 core 的持久 claim 决定赢家：只允许一次外部调用，输家得到 unknown（不是第二次调用权）。
        Assert.Single(_model.Calls);
        Assert.Single(failures, failure => failure is null);
        var loser = failures.OfType<Exception>().Single();
        Assert.Equal(NovelErrorCodes.OutcomeUnknown, Assert.IsType<NovelException>(loser).Failure.Code);
        var stored = await _fixture.Store.GetRecordAsync(
            book.BookId, "main", NovelRecordKinds.ConceptResult, "concepts:race-1",
            _fixture.Scope, _fixture.Author);
        Assert.NotNull(stored);
    }

    [Fact]
    public async Task ProposeVariant_TwoConcurrentServices_OnlyOneCallsTheModel()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Variant("并发"));
        var arrived = 0;
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task BarrierAsync(string kind, string recordId)
        {
            if (kind != NovelRecordKinds.PlanningInflight || recordId != "variant:race-v")
            {
                return;
            }

            if (Interlocked.Increment(ref arrived) == 2)
            {
                bothArrived.TrySetResult();
            }

            await bothArrived.Task.ConfigureAwait(false);
        }

        var storeA = new InterceptingNovelStore(_fixture.Store) { BeforeGetRecord = BarrierAsync };
        var storeB = new InterceptingNovelStore(_fixture.Store) { BeforeGetRecord = BarrierAsync };
        var serviceA = new NovelPlanningService(
            storeA, () => _model, () => NovelModelStatus.AvailableOn("test", "scripted"));
        var serviceB = new NovelPlanningService(
            storeB, () => _model, () => NovelModelStatus.AvailableOn("test", "scripted"));
        var draft = new VariantDraft(book.BookId, "main", "并发分支", [], []);

        var first = serviceA.ProposeVariantAsync("race-v", Caller, draft).AsTask();
        var second = serviceB.ProposeVariantAsync("race-v", Caller, draft).AsTask();
        var failures = await Task.WhenAll(CaptureAsync(first), CaptureAsync(second));

        Assert.Single(_model.Calls);
        Assert.Single(failures, failure => failure is null);
        Assert.Equal(
            NovelErrorCodes.OutcomeUnknown,
            Assert.IsType<NovelException>(failures.OfType<Exception>().Single()).Failure.Code);
        var bookAfter = await _fixture.Store.GetBookAsync(book.BookId, _fixture.Scope, _fixture.Author);
        Assert.Equal(2, bookAfter!.Branches.Count); // 只建了一个非正史分支
    }

    [Fact]
    public async Task GenerateConcepts_ReplayWorksAfterModelRouteDisappears()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var online = CreateService();
        var first = await online.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId));

        // 重启后模型路由被取消：同一 requestId 必须仍能重放原结果，且不产生任何调用。
        var offline = CreateService(
            status: NovelModelStatus.Unavailable("llm-route-not-configured"));
        var replayed = await offline.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId));

        Assert.Equal(first.Concepts.Select(item => item.ConceptId),
            replayed.Concepts.Select(item => item.ConceptId));
        Assert.Single(_model.Calls); // 重放没有新增调用
        // 同一 brief 的候选 id 跨重启稳定（浏览器旧页面可精确选向）。
        Assert.Equal(first.ConceptSetId, replayed.ConceptSetId);
    }

    [Fact]
    public async Task DecideDirection_TwoGenerationsAndStalePage_SelectsTheExactGeneration()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts()).Reply(ModelEnvelopes.Concepts());
        var service = CreateService();

        var firstRound = await service.GenerateConceptsAsync(
            "round-1", Caller, Brief(book.BookId, "第一轮方向", ["不要系统流"]));
        var secondRound = await service.GenerateConceptsAsync(
            "round-2", Caller, Brief(book.BookId, "第二轮方向"));

        // 两轮共 6 个唯一 id（不共用 concept-1/2/3）。
        var allIds = firstRound.Concepts.Concat(secondRound.Concepts)
            .Select(concept => concept.ConceptId).ToArray();
        Assert.Equal(6, allIds.Distinct(StringComparer.Ordinal).Count());
        Assert.NotEqual(firstRound.ConceptSetId, secondRound.ConceptSetId);

        // 作者从旧页面选第一轮的候选：必须解析到第一轮那条不可变记录。
        var adopted = Assert.IsType<DirectionDecision.Adopted>(
            await service.DecideDirectionAsync(
                "decide-old", Caller, book.BookId, "main",
                new DirectionChoice(firstRound.Concepts[1].ConceptId, [], [], [], null)));
        var contractText = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        // 契约文档正文必须是可读中文：原句逐字保留、无 JSON \uXXXX 转义、并标注来源。
        Assert.Contains("第一轮方向", contractText, StringComparison.Ordinal);
        Assert.Contains("不要系统流", contractText, StringComparison.Ordinal);
        Assert.DoesNotContain("第二轮方向", contractText, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", contractText, StringComparison.Ordinal);
        Assert.Contains("作者原话", contractText, StringComparison.Ordinal);
        Assert.Contains("opening-brief:brief-1", contractText, StringComparison.Ordinal);
        Assert.Contains("# 创作契约", contractText, StringComparison.Ordinal);
        Assert.Equal(1, adopted.ContractRevision);
    }

    [Fact]
    public async Task DecideDirection_UnknownConceptId_IsRejectedInsteadOfFallback()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();
        await service.GenerateConceptsAsync("concepts-1", Caller, Brief(book.BookId));

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.DecideDirectionAsync(
                "decide-unknown", Caller, book.BookId, "main",
                new DirectionChoice("set-00000000-concept-1", [], [], [], null)));

        Assert.Equal(NovelErrorCodes.NotFound, failure.Failure.Code);
        Assert.Null(await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId));
    }

    [Fact]
    public async Task SelectVariant_TwoConcurrentSelects_LeaveExactlyOneSelected()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Variant("甲")).Reply(ModelEnvelopes.Variant("乙"));
        var service = CreateService();
        var variantA = await service.ProposeVariantAsync(
            "variant-a", Caller, new VariantDraft(book.BookId, "main", "分支甲", [], []));
        var variantB = await service.ProposeVariantAsync(
            "variant-b", Caller, new VariantDraft(book.BookId, "main", "分支乙", [], []));

        // 两个服务实例在 selection 记录读取处对齐，再并发选中不同变体。
        var arrived = 0;
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task BarrierAsync(string kind, string recordId)
        {
            if (kind != NovelRecordKinds.Selection)
            {
                return;
            }

            if (Interlocked.Increment(ref arrived) == 2)
            {
                bothArrived.TrySetResult();
            }

            await bothArrived.Task.ConfigureAwait(false);
        }

        var serviceA = new NovelPlanningService(
            new InterceptingNovelStore(_fixture.Store) { BeforeGetRecord = BarrierAsync },
            () => _model, () => NovelModelStatus.AvailableOn("test", "scripted"));
        var serviceB = new NovelPlanningService(
            new InterceptingNovelStore(_fixture.Store) { BeforeGetRecord = BarrierAsync },
            () => _model, () => NovelModelStatus.AvailableOn("test", "scripted"));

        var first = serviceA.SelectVariantAsync("select-a", Caller, book.BookId, variantA.VariantId).AsTask();
        var second = serviceB.SelectVariantAsync("select-b", Caller, book.BookId, variantB.VariantId).AsTask();
        await Task.WhenAll(first, second);

        // 不论谁最后赢，书里只能有一个 Selected；selection 记录与它一致。
        var variants = await service.ListVariantsAsync(Caller, book.BookId);
        var selected = variants.Where(item => item.Status == OutlineVariantStatus.Selected).ToArray();
        Assert.Single(selected);
        var selectionRecord = await _fixture.Store.GetRecordAsync(
            book.BookId, "main", NovelRecordKinds.Selection, NovelIds.SelectionId(book.BookId),
            _fixture.Scope, _fixture.Author);
        Assert.NotNull(selectionRecord);
        Assert.Contains(selected[0].VariantId, selectionRecord!.BodyJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecideDirection_ContractDocumentIsReadableMarkdownWithVerbatimClauses()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(generated.Concepts[0].ConceptId, [], [], ["系统"], "用冷笔调"));

        var document = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(book.BookId, "main", NovelIds.ContractDocumentId),
            _fixture.Scope, _fixture.Author);
        Assert.NotNull(document);
        var text = string.Join("\n", document!.Blocks.Select(block => block.Text));

        // 1. 可读中文正文：没有 JSON 转义、不是 JSON 对象。
        Assert.StartsWith("# 创作契约", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", text, StringComparison.Ordinal);
        Assert.DoesNotContain("{\"contractId\"", text, StringComparison.Ordinal);

        // 2. 原句逐字保留（作者原话与 AI 推断都可见）。
        Assert.Contains("用冷笔调", text, StringComparison.Ordinal);
        Assert.Contains("不使用：系统", text, StringComparison.Ordinal);
        Assert.Contains("故事承诺：", text, StringComparison.Ordinal);

        // 3. 结构与来源仍在：条款 id、种类、作者原话/推断标记、来源。
        Assert.Contains("clause-user-freeform", text, StringComparison.Ordinal);
        Assert.Contains("softPreference", text, StringComparison.Ordinal);
        Assert.Contains("作者原话", text, StringComparison.Ordinal);
        Assert.Contains("AI 推断", text, StringComparison.Ordinal);
        Assert.Contains(generated.ConceptSetId, text, StringComparison.Ordinal);

        // 4. 文档归属仍是 AI 管理（作者可随时编辑，但不会被当成作者手写）。
        Assert.All(document.Blocks, block => Assert.Equal(NovelBlockOwnership.AiManaged, block.Ownership));
    }

    [Theory]
    [InlineData("现实沿海小城，没有超能力", "超能力", false)]
    [InlineData("主角拥有超能力", "超能力", true)]
    [InlineData("没有超能力，但后期会获得超能力", "超能力", true)]
    [InlineData("不是没有超能力", "超能力", true)]
    [InlineData("不能没有超能力", "超能力", true)]
    [InlineData("禁止出现超能力", "超能力", false)]
    [InlineData("超能力被禁止", "超能力", false)]
    [InlineData("故事里没有金手指。", "金手指", false)]
    [InlineData("普通现实故事", "超能力", false)]
    [InlineData("虽然禁止暴力但要写超能力", "超能力", true)]
    // 收紧：前置/后置否定只有在“完整约束表达”时才放行，改写语义的句子交作者决策。
    [InlineData("超能力不存在限制", "超能力", true)]
    [InlineData("超能力被禁止但主角偷偷使用", "超能力", true)]
    [InlineData("没有超能力是不可能的", "超能力", true)]
    [InlineData("超能力不存在", "超能力", false)]
    [InlineData("没有超能力。", "超能力", false)]
    [InlineData("现实沿海小城，没有超能力的世界", "超能力", false)]
    [InlineData("主角没有超能力，是个普通人", "超能力", true)]
    public void ExclusionMatcher_DistinguishesNegationFromPositiveMention(
        string text, string excluded, bool expectedConflict)
    {
        Assert.Equal(expectedConflict, NovelExclusionMatcher.Violates(text, excluded));
    }

    [Theory]
    // 合成样例，模仿早先真实试跑里卡在方向关卡的那种写法：排除词后面跟着另一个并列否定项。
    [InlineData("近海小岛，无神怪、无穿越、无天降横财。", "穿越", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("近海小岛，无神怪、无穿越、无天降横财。", "超能力", NovelExclusionMatcher.Verdict.NotMentioned)]
    // 后续单元不是否定 ⇒ 仍按违反处理（改写语义的句子也要交作者决策，保守不变）。
    [InlineData("无超自然、无穿越，主角有超能力", "穿越", NovelExclusionMatcher.Verdict.Violated)]
    [InlineData("无穿越、主角偷偷使用", "穿越", NovelExclusionMatcher.Verdict.Violated)]
    // 同一个排除词的第二次出现：由那一次自己判，不在尾巴里吞掉。
    [InlineData("无穿越、有穿越的设定", "穿越", NovelExclusionMatcher.Verdict.Violated)]
    // 一个否定统摄整串（“没有超能力、穿越和系统”）：前置链里「超能力」是名词、去掉名词后没有
    // 禁止词，链成立；尾巴「和系统」是列表连接符接的普通并列项 ⇒ 完整否定。
    // （上一版把首项“超能力”含“能”当成不合格普通项而判违反，那个保守边界已按本轮指令撤回。）
    [InlineData("没有超能力、穿越和系统", "穿越", NovelExclusionMatcher.Verdict.NegatedOnly)]
    // 单元以双重否定开头（不在否定标记表里）⇒ 尾巴不完整。
    [InlineData("无穿越、不是没有系统", "穿越", NovelExclusionMatcher.Verdict.Violated)]
    // 全角逗号分隔的并列否定也算完整。
    [InlineData("无穿越，无系统，无金手指", "穿越", NovelExclusionMatcher.Verdict.NegatedOnly)]
    public void ExclusionMatcher_ParallelNegationTail(
        string text, string excluded, NovelExclusionMatcher.Verdict expected)
    {
        Assert.Equal(expected, NovelExclusionMatcher.Evaluate(text, excluded));
    }

    [Theory]
    // —— 模仿早先真实试跑里模型写排除项的 5 种句式（合成样例，每个都同时试两个排除项）——
    [InlineData("近海小岛，无神怪、无穿越、无天降横财。", "穿越", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("近海小岛，无神怪、无穿越、无天降横财。", "超能力", NovelExclusionMatcher.Verdict.NotMentioned)]
    [InlineData("只写眼前的日子，无任何离奇巧合；不托梦、不显灵、不穿越。", "穿越", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("只写眼前的日子，无任何离奇巧合；不托梦、不显灵、不穿越。", "超能力", NovelExclusionMatcher.Verdict.NotMentioned)]
    [InlineData("不出现超能力、鬼魂托梦、离奇失踪或天降遗产。", "超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不出现超能力、鬼魂托梦、离奇失踪或天降遗产。", "穿越", NovelExclusionMatcher.Verdict.NotMentioned)]
    [InlineData("不写超能力、幻觉或失忆反转。", "超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不写超能力、幻觉或失忆反转。", "穿越", NovelExclusionMatcher.Verdict.NotMentioned)]
    [InlineData("不出现超能力、鬼怪或反派过于离谱的追杀。", "超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不出现超能力、鬼怪或反派过于离谱的追杀。", "穿越", NovelExclusionMatcher.Verdict.NotMentioned)]
    // —— 光杆「不」只认紧贴排除词；中间隔任何字都不算否定 ——
    [InlineData("主角不穿越。", "穿越", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("他从头到尾不穿越。", "穿越", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不断穿越", "穿越", NovelExclusionMatcher.Verdict.Violated)]
    [InlineData("不只是穿越", "穿越", NovelExclusionMatcher.Verdict.Violated)]
    [InlineData("不能穿越", "穿越", NovelExclusionMatcher.Verdict.Violated)]
    [InlineData("不是不穿越", "穿越", NovelExclusionMatcher.Verdict.Violated)]
    // —— 前置统摄式否定：否定标记后接「普通并列项 + 列表连接符」链 ——
    [InlineData("没有魔法与超能力", "超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不写梦境、超能力", "超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不写梦境、魔法与超能力", "超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    // —— 必须仍是违反（保守边界，逐条回归）——
    [InlineData("不出现超能力、主角会飞", "超能力", NovelExclusionMatcher.Verdict.Violated)]
    [InlineData("不写梦境、超能力是主线", "超能力", NovelExclusionMatcher.Verdict.Violated)]
    [InlineData("不写梦境、超能力是主线", "梦境", NovelExclusionMatcher.Verdict.Violated)]
    [InlineData("没有魔法、超能力却无处不在", "超能力", NovelExclusionMatcher.Verdict.Violated)]
    [InlineData("无穿越，主角有超能力", "穿越", NovelExclusionMatcher.Verdict.Violated)]
    [InlineData("超能力被禁止但主角偷偷使用", "超能力", NovelExclusionMatcher.Verdict.Violated)]
    public void ExclusionMatcher_ModelPhrasingVariants(
        string text, string excluded, NovelExclusionMatcher.Verdict expected)
    {
        Assert.Equal(expected, NovelExclusionMatcher.Evaluate(text, excluded));
    }

    [Theory]
    // 规则 A 的否定标记词表：每一种新写法都必须单独守住（简繁各一条），
    // 并且仍然要求“标记作用到排除词上”（隔着实词的句子照样交作者决策）。
    [InlineData("不出现超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不出現超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不写超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不寫超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不涉及超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不依赖超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不依賴超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不用超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("不靠超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("避免超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("杜绝超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("杜絕超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("拒绝超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("拒絕超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("绝无超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("絕無超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("毫无超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("毫無超能力", NovelExclusionMatcher.Verdict.NegatedOnly)]
    [InlineData("避免暴力但要写超能力", NovelExclusionMatcher.Verdict.Violated)]
    public void ExclusionMatcher_MarkerTableVariants(
        string text, NovelExclusionMatcher.Verdict expected)
    {
        Assert.Equal(expected, NovelExclusionMatcher.Evaluate(text, "超能力"));
    }

    [Theory]
    // —— 假阴性（必须判违反，否则方向关卡会静默放行正向/疑问语义）——
    // E1 双重否定/情态前缀：紧前的“不得/不可/没法/没人/无法/难以/没能/不用/没有/取消”把否定抵掉。
    [InlineData("主角不得不穿越。", "穿越")]
    [InlineData("他不可不穿越。", "穿越")]
    [InlineData("没法不穿越。", "穿越")]
    [InlineData("无人不穿越。", "穿越")]
    [InlineData("没有人不穿越。", "穿越")]
    [InlineData("无法避免穿越。", "穿越")]
    [InlineData("难以避免穿越。", "穿越")]
    [InlineData("没能避免穿越。", "穿越")]
    [InlineData("不用避免穿越。", "穿越")]
    [InlineData("没有拒绝穿越。", "穿越")]
    [InlineData("不得不写穿越。", "穿越")]
    [InlineData("没有禁止穿越。", "穿越")]
    [InlineData("取消禁止穿越。", "穿越")]
    [InlineData("不得不使用超能力。", "超能力")]
    // E2 正反问：标记“不要/没有/不写/不出现”与紧前一字构成重复，是提问、不是否定。
    [InlineData("要不要穿越。", "穿越")]
    [InlineData("有没有穿越。", "穿越")]
    [InlineData("写不写穿越。", "穿越")]
    [InlineData("穿不穿越。", "穿越")]
    // E3 “别的/別的”＝其他的：“还有别的穿越”说的是别的元素里有穿越。
    [InlineData("还有别的穿越。", "穿越")]
    // F1/F2 前置链夹了逗号、或者被“以外/之外”改掉排除范围。
    [InlineData("没有魔法，科技与超能力。", "超能力")]
    [InlineData("禁止超能力与穿越以外的设定。", "穿越")]
    [InlineData("无穿越和魔法之外的设定。", "穿越")]
    // F4 尾巴单元不是“否定标记 + 可选连接词 + 合格普通项”。
    [InlineData("无穿越，无奈主角却能回到过去。", "穿越")]
    [InlineData("无穿越，无处不在的是人心。", "穿越")]
    // F3 名词豁免不能放到整项上：“没有超能力者会飞”去掉「超能力」后仍含“会”。
    [InlineData("没有超能力者会飞、穿越。", "穿越")]
    // C1（Lead 落地复核）：正反问与「别的」直接挡住，后置否定也救不回来——
    // 「有没有 X」「别的 X」预设 X 存在，不是否定。
    [InlineData("有没有超能力被禁止。", "超能力")]
    [InlineData("要不要超能力被禁止。", "超能力")]
    [InlineData("还有别的超能力被禁止。", "超能力")]
    // C2 部分量化：否定只作用于一部分人，暗示其余人有（“有人没有 X”≠ 没有 X）。
    [InlineData("有人没有超能力。", "超能力")]
    [InlineData("有些人没有超能力。", "超能力")]
    [InlineData("大多数人没有超能力。", "超能力")]
    [InlineData("部分人没有超能力。", "超能力")]
    [InlineData("普通人没有超能力。", "超能力")]
    [InlineData("不会有人没有超能力。", "超能力")]
    // 保守边界（已知副作用，见 findings NV-019）：“所有人没有 X”以「有人」结尾，一并被挡；
    // 「所有人都没有 X」不受影响（见下面 NegatedOnly 的用例）。
    [InlineData("所有人没有超能力。", "超能力")]
    public void ExclusionMatcher_ModalQuestionAndOtherBieShapes_AreViolations(string text, string excluded)
    {
        Assert.Equal(NovelExclusionMatcher.Verdict.Violated, NovelExclusionMatcher.Evaluate(text, excluded));
    }

    [Theory]
    // —— 假阳性（real exclusion，模型最常这么写；判违反就等于又给 409）——
    // F3 名词豁免：「超能力」含“能”、「社会」含“会”，先去掉名词再判禁止词。
    [InlineData("不出现超能力、穿越。", "超能力")]
    [InlineData("不出现超能力、穿越。", "穿越")]
    [InlineData("没有超能力和穿越。", "超能力")]
    [InlineData("没有超能力和穿越。", "穿越")]
    [InlineData("不涉及超能力、穿越、系统。", "穿越")]
    [InlineData("现实题材，不写超能力、黑社会或穿越。", "穿越")]
    [InlineData("写实题材，不出现超能力、穿越等桥段。", "超能力")]
    [InlineData("写实题材，不出现超能力、穿越等桥段。", "穿越")]
    // 「等 + 合格普通项」也是允许的紧接段收尾（“无超能力、穿越等元素”）。
    [InlineData("无超能力、穿越等元素。", "超能力")]
    [InlineData("无超能力、穿越等元素。", "穿越")]
    // F4 尾巴单元的否定标记也要求“后面只剩连接词 + 合格普通项”。
    [InlineData("无超自然要素、无穿越。", "穿越")]
    [InlineData("无鬼、无穿越。", "穿越")]
    [InlineData("未来世界没有超能力。", "超能力")]
    [InlineData("绝不穿越。", "穿越")]
    [InlineData("并不穿越。", "穿越")]
    [InlineData("主角从不穿越。", "穿越")]
    [InlineData("无超能力，不穿越。", "穿越")]
    [InlineData("不穿越，不作梦。", "穿越")]
    // C3（Lead 落地复核）前置否定的常见写法：「不存在/不会有/不可能有/禁用/勿用/严禁」。
    [InlineData("世界上不存在超能力。", "超能力")]
    [InlineData("不存在超能力或穿越。", "穿越")]
    [InlineData("不会有超能力。", "超能力")]
    [InlineData("主角不会有超能力。", "超能力")]
    [InlineData("不可能有超能力。", "超能力")]
    [InlineData("禁用超能力。", "超能力")]
    [InlineData("勿用超能力。", "超能力")]
    [InlineData("严禁超能力。", "超能力")]
    [InlineData("并不存在超能力。", "超能力")]
    // C2 的对照面：「所有人都没有 X」是否定作用到全体，不被量化前缀挡住。
    [InlineData("所有人都没有超能力。", "超能力")]
    public void ExclusionMatcher_NounItemsAndListTails_AreNegatedOnly(string text, string excluded)
    {
        Assert.Equal(NovelExclusionMatcher.Verdict.NegatedOnly, NovelExclusionMatcher.Evaluate(text, excluded));
    }

    [Fact]
    public async Task DecideDirection_LongRealityRuleWithListTail_IsAdopted()
    {
        // 早先真实试跑里最长的那种写法（这里是合成样例）：“写实题材，不出现超能力、穿越等桥段。”
        // 前置标记「不出现」+ 前置链 + “等桥段”收尾，所有层都放行，方向关卡不能再给 409。
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(RealityConcepts(superpowerRule: "写实题材，不出现超能力、穿越等桥段。"));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-list-tail");

        var decision = await service.DecideDirectionAsync(
            "decide-list-tail", Caller, book.BookId, "main",
            new DirectionChoice(generated.Concepts[0].ConceptId, [], [], ["超能力", "穿越"], null));

        Assert.IsType<DirectionDecision.Adopted>(decision);
    }

    [Fact]
    public async Task DecideDirection_ExplicitlyNegatedExclusion_IsNotAConflict()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        // 现实题材候选：世界规则里明确“没有超能力”；作者排除的正是“超能力”。
        _model.Reply(RealityConcepts(superpowerRule: "现实沿海小城，没有超能力"));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");

        var decision = await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(generated.Concepts[0].ConceptId, [], [], ["超能力"], null));

        Assert.IsType<DirectionDecision.Adopted>(decision);
    }

    [Fact]
    public async Task DecideDirection_RealWorldRulesWithParallelNegations_IsAdopted()
    {
        // 早先真实试跑里，排除「穿越」时被判违反的世界规则就是这种形态（这里是合成样例）：
        // “近海小岛，无神怪、无穿越、无天降横财。”——“无穿越”后面跟着另一个并列否定项。
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(RealityConcepts(superpowerRule: "近海小岛，无神怪、无穿越、无天降横财。"));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");

        var decision = await service.DecideDirectionAsync(
            "decide-parallel", Caller, book.BookId, "main",
            new DirectionChoice(generated.Concepts[0].ConceptId, [], [], ["超能力", "穿越"], null));

        Assert.IsType<DirectionDecision.Adopted>(decision);
    }

    [Fact]
    public async Task DecideDirection_EveryRealWorldPhrasing_IsAdopted()
    {
        // 三个候选分别用模仿早先真实试跑的三种句式（合成样例；base / protagonistFrom / backgroundFrom），
        // 排除项同时是「超能力」与「穿越」：三种写法都必须判成不冲突。
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(RealWorldConcepts(
        [
            "近海小岛，无神怪、无穿越、无天降横财。",
            "只写眼前的日子，无任何离奇巧合；不托梦、不显灵、不穿越。",
            "不出现超能力、鬼魂托梦、离奇失踪或天降遗产。",
        ]));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-phrasings");
        Assert.Equal(3, generated.Concepts.Count);

        var decision = await service.DecideDirectionAsync(
            "decide-phrasings", Caller, book.BookId, "main",
            new DirectionChoice(
                generated.Concepts[0].ConceptId,
                [generated.Concepts[1].ConceptId],
                [generated.Concepts[2].ConceptId],
                ["超能力", "穿越"], null));

        Assert.IsType<DirectionDecision.Adopted>(decision);
    }

    [Fact]
    public async Task DecideDirection_PositiveExclusionOrMixedText_StillNeedsAuthorDecision()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(RealityConcepts(superpowerRule: "主角拥有超能力，可以暂停时间"));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");

        var positive = await service.DecideDirectionAsync(
            "decide-positive", Caller, book.BookId, "main",
            new DirectionChoice(generated.Concepts[0].ConceptId, [], [], ["超能力"], null));
        Assert.IsType<DirectionDecision.NeedsDecision>(positive);

        // 同一文本里既有否定又有正向：仍需要作者决策（不能因为出现“没有”就放行）。
        _model.Reply(RealityConcepts(superpowerRule: "没有超能力，但主角后期会获得超能力"));
        var generated2 = await GenerateAsync(service, book.BookId, "concepts-2");
        var mixed = await service.DecideDirectionAsync(
            "decide-mixed", Caller, book.BookId, "main",
            new DirectionChoice(generated2.Concepts[0].ConceptId, [], [], ["超能力"], null));
        Assert.IsType<DirectionDecision.NeedsDecision>(mixed);

        // 双重否定同样不能误放行。
        _model.Reply(RealityConcepts(superpowerRule: "这个世界不是没有超能力"));
        var generated3 = await GenerateAsync(service, book.BookId, "concepts-3");
        var doubleNegation = await service.DecideDirectionAsync(
            "decide-double", Caller, book.BookId, "main",
            new DirectionChoice(generated3.Concepts[0].ConceptId, [], [], ["超能力"], null));
        Assert.IsType<DirectionDecision.NeedsDecision>(doubleNegation);
    }

    private static string RealityConcepts(string superpowerRule) => RealWorldConcepts([superpowerRule]);

    private static string RealWorldConcepts(IReadOnlyList<string> worldRules)
        => System.Text.Json.JsonSerializer.Serialize(worldRules.Select((worldRule, index) => new
        {
            title = $"沿海小城 {index + 1}",
            storyPromise = "写一部沿海小城的家庭小说",
            protagonist = "林昭",
            desireGap = "想回家而不敢开口",
            coreConflict = "父子不愿沟通",
            sustainMechanism = "每章由一件具体旧事推进",
            minimalWorldRules = new[] { worldRule },
            firstThreeChapters = new[] { "旧表", "旧信", "海边" },
            openingSample = "林昭推开了修表铺的门。",
            longTermRisks = new[] { "重复争吵" },
            rationale = "具体行动推动关系变化",
        }));

    [Fact]
    public void ContractDocumentRenderer_KeepsEveryClauseTextAndDoesNotEscape()
    {
        var contract = new CreativeContract(
            "contract-book", "book", 2,
            [
                new CreativeContractClause("c1", ContractClauseKind.HardConstraint, "不使用：系统流", true, "user-choice"),
                new CreativeContractClause("c2", ContractClauseKind.SoftPreference, "偏好冷笔调", true, null),
                new CreativeContractClause("c3", ContractClauseKind.DirectionGate, "核心身份改变需拍板", false, "system-default"),
            ]);

        var rendered = NovelContractDocument.Render(contract);

        Assert.DoesNotContain("\\u", rendered, StringComparison.Ordinal);
        foreach (var clause in contract.Clauses)
        {
            Assert.Contains(clause.Text, rendered, StringComparison.Ordinal);
            Assert.Contains(clause.ClauseId, rendered, StringComparison.Ordinal);
        }

        Assert.Contains("硬约束", rendered, StringComparison.Ordinal);
        Assert.Contains("软偏好", rendered, StringComparison.Ordinal);
        Assert.Contains("方向关卡", rendered, StringComparison.Ordinal);
        Assert.Contains("契约版本：2", rendered, StringComparison.Ordinal);
        // memo/指纹用的规范 JSON 仍然保持原样（escaped），不被文档正文复用。
        Assert.Contains("\\u", NovelEnvelopeJson.Serialize(contract), StringComparison.Ordinal);
    }

    /// <summary>
    /// #1124：正文里的版本行不能叫“契约修订”，否则会与**文档修订号**混淆——
    /// 作者写完风格校准块后文档修订号前进，正文仍是开书时那一行，审校提示里的
    /// <c>revision=2</c> 与正文“契约修订：r1”并排就成了矛盾。
    /// </summary>
    [Fact]
    public void ContractDocumentRenderer_VersionLineDoesNotClaimDocumentRevision()
    {
        var contract = new CreativeContract(
            "contract-book", "book", 1,
            [new CreativeContractClause("c1", ContractClauseKind.HardConstraint, "不使用：系统流", true, "user-choice")]);

        var rendered = NovelContractDocument.Render(contract);

        // 旧写法（把契约 Revision 说成“契约修订：rN”）必须消失。
        Assert.DoesNotContain("契约修订：r", rendered, StringComparison.Ordinal);
        // 新写法自报版本，并显式声明文档修订号另计。
        Assert.Contains("契约版本：1", rendered, StringComparison.Ordinal);
        Assert.Contains("文档修订号另计", rendered, StringComparison.Ordinal);
        // 作者原话仍逐字保留。
        Assert.Contains("不使用：系统流", rendered, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1119：混搭选向（base = 候选 1，主角取候选 2）时，卷纲种子不得原样沿用 base 候选的
    /// 主角身份——早先一次真实试跑里种子写的是 base 候选的主角、人物设定写的是被采用的主角，
    /// 第一二章章纲都自报 major。
    /// </summary>
    [Fact]
    public async Task DecideDirection_MixedProtagonist_RewritesOutlineSeedNameAndUsesAdoptedDesireGap()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.NamedConcepts());
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();

        var adopted = Assert.IsType<DirectionDecision.Adopted>(
            await service.DecideDirectionAsync(
                "decide-1", Caller, book.BookId, "main",
                new DirectionChoice(ids[0], [ids[1]], [ids[2]], [], null)));
        Assert.Equal(1, adopted.ContractRevision);

        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        Assert.NotNull(outline);
        // 种子里的 base 主角姓名被替换成被采用的主角姓名。
        Assert.DoesNotContain("苏禾", outline, StringComparison.Ordinal);
        Assert.Contains("程屿", outline, StringComparison.Ordinal);
        // 只换姓名，不改写事件：不提姓名的那一章逐字保留（章号由 #1125 统一按位置渲染）。
        Assert.Contains("第 2 章：她第一次独自值夜班，发现量杯的读数比自动站多出一截。", outline,
            StringComparison.Ordinal);

        // 章节人物与人物小传一致。
        var sheet = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ProtagonistDocumentId);
        Assert.NotNull(sheet);
        Assert.Contains("程屿", sheet, StringComparison.Ordinal);
        // 欲望/缺口也来自被采用的主角候选（base 候选的是另一个主角的动机）。
        Assert.Contains(generated.Concepts[1].DesireGap, sheet, StringComparison.Ordinal);
        Assert.DoesNotContain(generated.Concepts[0].DesireGap, sheet, StringComparison.Ordinal);

        // 契约版本行不与文档修订号混为一谈（#1124）。
        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        Assert.Contains("契约版本：1（开书选向生成；文档修订号另计）", contract, StringComparison.Ordinal);

        // 同一 requestId 重放仍是同一结果（指纹未变），且文档不被二次改写。
        var replayed = Assert.IsType<DirectionDecision.Adopted>(
            await service.DecideDirectionAsync(
                "decide-1", Caller, book.BookId, "main",
                new DirectionChoice(ids[0], [ids[1]], [ids[2]], [], null)));
        Assert.Equal(adopted.ContractId, replayed.ContractId);
        Assert.Equal(adopted.ContractRevision, replayed.ContractRevision);
        Assert.Equal(adopted.TrialChapterPlanDocumentId, replayed.TrialChapterPlanDocumentId);
        Assert.Equal(outline, await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId));
    }

    /// <summary>
    /// #1119：混搭的来源必须进创作契约的待决项，让作者一次看到“种子/人物/背景各来自哪个候选”，
    /// 不必等章纲逐章重新发现冲突。
    /// </summary>
    [Fact]
    public async Task DecideDirection_MixedProtagonist_ContractRecordsSeedProvenancePendingDecision()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.NamedConcepts());
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [ids[1]], [ids[2]], [], null));

        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        Assert.Contains("## 待决项", contract, StringComparison.Ordinal);
        Assert.Contains("clause-mix-seed-provenance", contract, StringComparison.Ordinal);
        Assert.Contains("pendingDecision", contract, StringComparison.Ordinal);
        // 三个候选 id 都挂在这条条款的来源上（种子/人物/背景各来自哪一候选）。
        Assert.Contains($"{ids[0]}+{ids[1]}+{ids[2]}", contract, StringComparison.Ordinal);
        // 替换做了什么写清楚（含替换前后姓名）。
        Assert.Contains("苏禾", contract, StringComparison.Ordinal);
        Assert.Contains("程屿", contract, StringComparison.Ordinal);
        // 条款来源标 AI 推断，不是伪造的作者原话。
        Assert.Contains("AI 推断", contract, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1119：姓名提取失败时不猜、不替换，但待决项必须写明“没做替换”及原因。
    /// </summary>
    [Fact]
    public async Task DecideDirection_MixedProtagonist_UnnamedProtagonist_KeepsSeedAndRecordsPendingDecision()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.NamedConcepts(unnamedTargetProtagonist: true));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [ids[1]], [], [], null));

        // 提取失败 → 种子原样保留（不猜姓名；章号仍由 #1125 统一按位置渲染）。
        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        Assert.NotNull(outline);
        Assert.Equal(TrialSeedText(NamedSeedBodies), outline);

        // 但待决项必须写明种子未替换。
        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        Assert.Contains("## 待决项", contract, StringComparison.Ordinal);
        Assert.Contains("clause-mix-seed-provenance", contract, StringComparison.Ordinal);
        Assert.Contains("未替换", contract, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1119 回归：非混搭（protagonistFrom 为空）时种子与人物小传仍是 base 候选，且不写待决项。
    /// </summary>
    [Fact]
    public async Task DecideDirection_NonMixed_OutlineSeedAndSheetStayOnBaseConcept()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.NamedConcepts());
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [], [], [], null));

        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        Assert.Equal(TrialSeedText(NamedSeedBodies), outline);

        var sheet = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ProtagonistDocumentId);
        Assert.Equal(
            $"# 主角：{generated.Concepts[0].Protagonist}\n\n欲望/缺口：{generated.Concepts[0].DesireGap}",
            sheet);

        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        Assert.DoesNotContain("待决项", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("clause-mix-seed-provenance", contract, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("苏禾，24岁，海岛气象站观测员。", "苏禾")]
    [InlineData("程屿", "程屿")]
    [InlineData("沈砚（39岁）", "沈砚")]
    [InlineData("阿七 码头调度员", "阿七")]
    [InlineData("欧阳修文，复姓四字也在上限内", "欧阳修文")]
    // 提取失败：太长的描述、含数字、空串/空白都不猜姓名。
    [InlineData("一位不肯报出名字的码头调度员，暂住在站里。", null)]
    [InlineData("苏禾24岁", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void ProtagonistName_ExtractsOnlyPlausibleNames(string? protagonist, string? expected)
    {
        var extracted = NovelProtagonistName.TryExtract(protagonist, out var name);

        Assert.Equal(expected is not null, extracted);
        Assert.Equal(expected ?? string.Empty, name);
    }

    [Fact]
    public void ProtagonistName_ReplaceInChapters_KeepsInputWhenNamesMatchOrMissing()
    {
        string[] chapters = ["第一章：苏禾量雨。", "第二章：他不说话。"];

        // 同名或任一侧缺失时原样返回（非混搭/同名时输出与替换前逐字节一致）。
        Assert.Same(chapters, NovelProtagonistName.ReplaceInChapters(chapters, "苏禾", "苏禾"));
        Assert.Same(chapters, NovelProtagonistName.ReplaceInChapters(chapters, "", "程屿"));
        Assert.Same(chapters, NovelProtagonistName.ReplaceInChapters(chapters, "苏禾", ""));
        // 替换只改姓名，其余文字逐字保留。
        Assert.Equal(
            ["第一章：程屿量雨。", "第二章：他不说话。"],
            NovelProtagonistName.ReplaceInChapters(chapters, "苏禾", "程屿"));
        Assert.Equal("第一章：苏禾量雨。", chapters[0]);
    }

    /// <summary>
    /// #1125：混搭且异名时，契约的核心承诺（硬约束）也必须做与种子相同的确定性姓名替换。
    /// 早先一次真实试跑里，硬约束的故事承诺写着 base 候选的主角、人物小传写着被采用的主角，
    /// 有的章节按硬约束写、有的按小传写，主角在章与章之间换了人。
    /// </summary>
    [Fact]
    public async Task DecideDirection_MixedProtagonist_CorePromiseFollowsAdoptedProtagonist()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.PromiseNamedConcepts());
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        var basePromise = generated.Concepts[0].StoryPromise;
        Assert.Contains("苏禾", basePromise, StringComparison.Ordinal);

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [ids[1]], [ids[2]], [], null));

        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        // 核心承诺改用被采用主角的姓名，不再逐字沿用 base 候选的故事承诺。
        Assert.Contains(
            $"故事承诺：{basePromise.Replace("苏禾", "程屿", StringComparison.Ordinal)}",
            contract, StringComparison.Ordinal);
        Assert.DoesNotContain($"故事承诺：{basePromise}", contract, StringComparison.Ordinal);
        // 待决项里写明核心承诺也做了同一替换，作者不必自己对比两份文本。
        Assert.Contains("核心承诺（clause-core-promise）也做了同一姓名替换", contract, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1125 回归：混搭但两个候选的主角同名时不替换（无同名可换），核心承诺与种子逐字保持。
    /// </summary>
    [Fact]
    public async Task DecideDirection_MixedProtagonist_SameNameKeepsCorePromiseAndSeed()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.PromiseNamedConcepts(sameProtagonistName: true));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        var basePromise = generated.Concepts[0].StoryPromise;

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [ids[1]], [ids[2]], [], null));

        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        // 同名：核心承诺逐字保留（与修复前一致），也不声称做过替换。
        Assert.Contains($"故事承诺：{basePromise}", contract, StringComparison.Ordinal);
        Assert.Contains("两个候选的主角同名", contract, StringComparison.Ordinal);
        Assert.Contains("种子未改动", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("也做了同一姓名替换", contract, StringComparison.Ordinal);

        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        Assert.Equal(
            TrialSeedText(
                "苏禾在码头上接过站长递来的一本旧记录册。",
                "她第一次独自值夜班，发现量杯的读数比自动站多出一截。",
                "苏禾在比对旧记录时发现有一页被人撕掉。"),
            outline);
    }

    /// <summary>
    /// #1125 回归：姓名提取失败时既不替换种子也不替换核心承诺（不猜姓名）。
    /// </summary>
    [Fact]
    public async Task DecideDirection_MixedProtagonist_UnnamedProtagonist_KeepsCorePromise()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.PromiseNamedConcepts(unnamedTargetProtagonist: true));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        var basePromise = generated.Concepts[0].StoryPromise;

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [ids[1]], [ids[2]], [], null));

        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        Assert.Contains($"故事承诺：{basePromise}", contract, StringComparison.Ordinal);
        Assert.Contains("无法从候选文本中可靠提取主角姓名", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("也做了同一姓名替换", contract, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1125：base 候选的故事承诺里没有主角姓名（早先真实试跑的候选就是这种形态）时，
    /// 核心承诺原样保留，待决项如实写“无需替换”，不假装做过替换。
    /// </summary>
    [Fact]
    public async Task DecideDirection_MixedProtagonist_CorePromiseWithoutNameSaysNothingToReplace()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.NamedConcepts());
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        var basePromise = generated.Concepts[0].StoryPromise;
        Assert.DoesNotContain("苏禾", basePromise, StringComparison.Ordinal);

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [ids[1]], [], [], null));

        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        Assert.Contains($"故事承诺：{basePromise}", contract, StringComparison.Ordinal);
        Assert.Contains("契约的核心承诺（clause-core-promise）文本里没有「苏禾」，无需替换", contract,
            StringComparison.Ordinal);
        Assert.DoesNotContain("也做了同一姓名替换", contract, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1125：姓名提取把职业词（「观测员」）当成了姓名时不得改硬约束——base 候选自己的章纲
    /// 并没有把这个片段当姓名用过，替换只会把「观测员守着……」改成「程屿守着……」这种坏文本。
    /// </summary>
    [Fact]
    public async Task DecideDirection_MixedProtagonist_RoleWordNameDoesNotRewriteCorePromise()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.PromiseNamedConcepts(roleWordProtagonist: true));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        var basePromise = generated.Concepts[0].StoryPromise;
        Assert.Contains("观测员", basePromise, StringComparison.Ordinal);

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [ids[1]], [], [], null));

        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        // 核心承诺逐字保留，没有被“被采用主角名”替换掉职业词。
        Assert.Contains($"故事承诺：{basePromise}", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("程屿守着一座海岛气象站", contract, StringComparison.Ordinal);
        Assert.Contains("契约的核心承诺（clause-core-promise）未做替换", contract, StringComparison.Ordinal);
        Assert.Contains("没有把「观测员」当主角姓名用过", contract, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1125：被采用的主角名包含 base 主角名（「苏禾安」对「苏禾」）时，ordinal 替换会把旧名留在
    /// 新名里（变成「苏禾安」同时含「苏禾」），所以硬约束不做替换，交作者改写。
    /// </summary>
    [Fact]
    public async Task DecideDirection_MixedProtagonist_NameResidueKeepsCorePromise()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.PromiseNamedConcepts(adoptedNameContainsBaseName: true));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        var basePromise = generated.Concepts[0].StoryPromise;

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [ids[1]], [], [], null));

        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        Assert.Contains($"故事承诺：{basePromise}", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("苏禾安守着一座海岛气象站", contract, StringComparison.Ordinal);
        Assert.Contains("契约的核心承诺（clause-core-promise）未做替换：替换后仍会残留「苏禾」", contract,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// #1125：种子章纲里没有出现 base 姓名（姓名只出现在核心承诺里）时，待决项的种子一句
    /// 必须如实写“种子里没有出现「X」，未做替换”，不能谎称替换过——否则同一段待决项里
    /// 种子说替换了、核心承诺说无需替换，作者两边都对不上。
    /// </summary>
    [Fact]
    public async Task DecideDirection_MixedProtagonist_SeedWithoutNameSaysNothingToReplace()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        // 这份夹具的 base 章纲里没有「观测员」（只有真名「苏禾」），职业词只出现在故事承诺里。
        _model.Reply(ModelEnvelopes.PromiseNamedConcepts(roleWordProtagonist: true));
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        Assert.All(
            generated.Concepts[0].FirstThreeChapters,
            chapter => Assert.DoesNotContain("观测员", chapter, StringComparison.Ordinal));

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [ids[1]], [], [], null));

        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        Assert.Contains("种子里没有出现「观测员」，未做替换", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("种子里的主角姓名已从「观测员」替换为", contract, StringComparison.Ordinal);
        // 同一段待决项里的核心承诺一句同样是“未做替换”，两句口径一致。
        Assert.Contains("契约的核心承诺（clause-core-promise）未做替换", contract, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1125：候选的 <c>firstThreeChapters</c> 是空数组时（解析器对缺字段给 <c>[]</c>），
    /// 种子走与“baseConcept 为空”相同的单条兜底，而不是渲染出一个没有条目的标题。
    /// </summary>
    [Fact]
    public async Task DecideDirection_EmptyTrialChapters_FallsBackToPlaceholderSeed()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.ConceptsWithoutTrialChapters());
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        Assert.Empty(generated.Concepts[0].FirstThreeChapters);

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [], [], [], null));

        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        Assert.Equal(TrialSeedText("试写章节计划待生成"), outline);
    }

    /// <summary>
    /// #1125：模型没写章号时（早先一次真实试跑里见过这种形态），种子逐条渲染出位置章号，
    /// 不再把三条事件都当成第 1 章的内容。
    /// </summary>
    [Fact]
    public async Task DecideDirection_OutlineSeedRendersPositionalChapterNumbers()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.Concepts());
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        var chapters = generated.Concepts[0].FirstThreeChapters;
        // 前提：这份夹具的章纲本身不带章号（模型没写）。
        Assert.DoesNotContain(chapters, chapter => chapter.Contains('章', StringComparison.Ordinal));

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [], [], [], null));

        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        Assert.Equal(
            "# 第一阶段大纲（前三章；试写只写第 1 章）\n\n"
            + $"- 第 1 章：{chapters[0]}\n- 第 2 章：{chapters[1]}\n- 第 3 章：{chapters[2]}",
            outline);
    }

    /// <summary>
    /// #1125：模型已经自带了「第一章：」这类前缀时先剥掉，再按位置加统一章号，不产生双章号。
    /// </summary>
    [Fact]
    public async Task DecideDirection_OutlineSeedStripsModelChapterPrefix()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(ModelEnvelopes.NamedConcepts());
        var service = CreateService();
        var generated = await GenerateAsync(service, book.BookId, "concepts-1");
        var ids = generated.Concepts.Select(concept => concept.ConceptId).ToArray();
        Assert.All(
            generated.Concepts[0].FirstThreeChapters,
            chapter => Assert.StartsWith("第", chapter, StringComparison.Ordinal));

        await service.DecideDirectionAsync(
            "decide-1", Caller, book.BookId, "main",
            new DirectionChoice(ids[0], [], [], [], null));

        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        Assert.Equal(TrialSeedText(NamedSeedBodies), outline);
        // 不产生双章号（模型自带的「第一章：」已被剥掉）。
        Assert.DoesNotContain("第一章", outline, StringComparison.Ordinal);
        Assert.DoesNotContain("第 1 章：第", outline, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1125：卷纲种子 `trial-ch1` 的期望正文（标题 + 逐条位置章号）。参入是**已剥掉模型自带章号**
    /// 的章节事件；期望值逐字写在测试里，不用生产侧渲染逻辑自证。
    /// </summary>
    private static string TrialSeedText(params string[] chapterBodies)
        => "# 第一阶段大纲（前三章；试写只写第 1 章）\n\n"
           + string.Join("\n", chapterBodies.Select((body, index) => $"- 第 {index + 1} 章：{body}"));

    /// <summary>`ModelEnvelopes.NamedConcepts()` 候选 1 的前三章事件（已剥掉夹具自带的「第一章：」前缀）。</summary>
    private static readonly string[] NamedSeedBodies =
    [
        "苏禾在码头上接过站长递来的一本旧记录册。",
        "她第一次独自值夜班，发现量杯的读数比自动站多出一截。",
        "补给船晚到三天，苏禾在比对旧记录时发现有一页被人撕掉。",
    ];

    [Theory]
    [InlineData("第一章：苏禾量雨。", "苏禾量雨。")]
    [InlineData("第1章：苏禾量雨。", "苏禾量雨。")]
    [InlineData("第 1 章: 苏禾量雨。", "苏禾量雨。")]
    [InlineData("第十二章、苏禾量雨。", "苏禾量雨。")]
    [InlineData("第一章。苏禾量雨。", "苏禾量雨。")]
    [InlineData("第一章）苏禾量雨。", "苏禾量雨。")]
    [InlineData("第１章：苏禾量雨。", "苏禾量雨。")]
    [InlineData("- 第二章：苏禾量雨。", "苏禾量雨。")]
    [InlineData("第三章 苏禾量雨。", "苏禾量雨。")]
    [InlineData("第一章　苏禾量雨。", "苏禾量雨。")]
    // 「章」字后面直接接正文不剥：那是章节标题本身，不是章号前缀。
    [InlineData("第一章风起", "第一章风起")]
    [InlineData("第一桌客人", "第一桌客人")]
    [InlineData("他翻开第三章", "他翻开第三章")]
    [InlineData("苏禾量雨。", "苏禾量雨。")]
    public void TrialSeed_StripsOnlyPlausibleChapterPrefixes(string chapter, string expected)
        => Assert.Equal(expected, NovelTrialSeed.StripChapterNumber(chapter));

    [Fact]
    public void TrialSeed_RendersPositionalNumbersAndKeepsCount()
    {
        // 模型没写章号（早先一次真实试跑里见过这种形态）：章号全部由位置给出。
        Assert.Equal(
            "# 第一阶段大纲（前三章；试写只写第 1 章）\n\n"
            + "- 第 1 章：替一名不该死的人收尸\n"
            + "- 第 2 章：尸身手里的半页账册\n"
            + "- 第 3 章：被巡城司盯上",
            NovelTrialSeed.Render(["替一名不该死的人收尸", "尸身手里的半页账册", "被巡城司盯上"]));

        // 模型已经写了章号：先剥再加，不双章号。
        Assert.Equal(
            "# 第一阶段大纲（前三章；试写只写第 1 章）\n\n"
            + "- 第 1 章：苏禾量雨。\n"
            + "- 第 2 章：他不说话。",
            NovelTrialSeed.Render(["第一章：苏禾量雨。", "第2章: 他不说话。"]));

        // 兜底单条（种子待生成）格式一致。
        Assert.Equal(
            "# 第一阶段大纲（前三章；试写只写第 1 章）\n\n- 第 1 章：试写章节计划待生成",
            NovelTrialSeed.Render(["试写章节计划待生成"]));

        // 条目数守恒：渲染行数 = 入参条目数。
        var rendered = NovelTrialSeed.Render(["一", "二", "三"]);
        Assert.Equal(
            3, rendered.Split('\n').Count(line => line.StartsWith("- ", StringComparison.Ordinal)));
    }

    /// <summary>
    /// #1119 逐字节回归：非混搭（`protagonistFrom` 为空，或显式等于 base）时五份文档与修复前一致——
    /// 种子/人物/世界规则/试写章原样，契约的条款集合与顺序不变（唯一的既有差异是 #1124 的版本行，
    /// 由 <see cref="ContractDocumentRenderer_VersionLineDoesNotClaimDocumentRevision"/> 单独钉住）。
    /// </summary>
    [Fact]
    public async Task DecideDirection_NonMixedSelections_KeepDocumentBytes()
    {
        _model.Reply(ModelEnvelopes.NamedConcepts());
        _model.Reply(ModelEnvelopes.NamedConcepts());
        var service = CreateService();

        // 两条非混搭路径：protagonistFrom 为空；protagonistFrom 显式就是 base。
        // 两本书用同一个概念生成 requestId（候选 id 由它派生），因此候选 id 相同、正文可比。
        var emptyProtagonistBook = await _fixture.CreateEmptyBookAsync(
            "非混搭-空", "open-nonmixed-empty");
        var explicitBaseBook = await _fixture.CreateEmptyBookAsync(
            "非混搭-同 base", "open-nonmixed-same");
        var generated = await GenerateAsync(service, emptyProtagonistBook.BookId, "concepts-1");
        var regenerated = await GenerateAsync(service, explicitBaseBook.BookId, "concepts-1");
        Assert.Equal(
            generated.Concepts.Select(concept => concept.ConceptId),
            regenerated.Concepts.Select(concept => concept.ConceptId));
        var baseConcept = generated.Concepts[0];

        await service.DecideDirectionAsync(
            "decide-nonmixed-empty", Caller, emptyProtagonistBook.BookId, "main",
            new DirectionChoice(baseConcept.ConceptId, [], [], [], null));
        await service.DecideDirectionAsync(
            "decide-nonmixed-same", Caller, explicitBaseBook.BookId, "main",
            new DirectionChoice(baseConcept.ConceptId, [baseConcept.ConceptId], [], [], null));

        // 两条路径产出同一份文档字节（契约正文里含 bookId，按作品 id 归一后比对）。
        foreach (var documentId in new[]
                 {
                     NovelIds.ContractDocumentId, NovelIds.ProtagonistDocumentId,
                     NovelIds.WorldDocumentId, NovelIds.OutlineDocumentId,
                     NovelIds.TrialChapterDocumentId,
                 })
        {
            var emptyText = await _fixture.DocumentTextAsync(emptyProtagonistBook.BookId, documentId);
            var explicitText = await _fixture.DocumentTextAsync(explicitBaseBook.BookId, documentId);
            Assert.Equal(
                emptyText!.Replace(emptyProtagonistBook.BookId, "<book>", StringComparison.Ordinal),
                explicitText!.Replace(explicitBaseBook.BookId, "<book>", StringComparison.Ordinal));
        }

        // 契约条款集合与顺序与修复前一致（没有待决项，也没有别的条款增减）。
        var expectedContract = new CreativeContract(
            $"contract-{emptyProtagonistBook.BookId}", emptyProtagonistBook.BookId, 1,
            [
                new CreativeContractClause(
                    "clause-opening-direction", ContractClauseKind.HardConstraint,
                    Brief(emptyProtagonistBook.BookId).RawDirection, UserVerbatim: true,
                    Origin: "opening-brief:brief-1"),
                new CreativeContractClause(
                    "clause-pref-genre-" + ShortHashForTest("悬疑"), ContractClauseKind.SoftPreference,
                    "偏好题材：悬疑", UserVerbatim: false, Origin: "opening-brief:brief-1"),
                new CreativeContractClause(
                    "clause-core-promise", ContractClauseKind.HardConstraint,
                    $"故事承诺：{baseConcept.StoryPromise}", UserVerbatim: false,
                    Origin: baseConcept.ConceptId),
                new CreativeContractClause(
                    "clause-direction-gate", ContractClauseKind.DirectionGate,
                    "核心身份/命运/关系逆转、世界规则边界、主线或契约冲突需作者拍板",
                    UserVerbatim: false, Origin: "system-default"),
            ]);
        Assert.Equal(
            NovelContractDocument.Render(expectedContract),
            await _fixture.DocumentTextAsync(emptyProtagonistBook.BookId, NovelIds.ContractDocumentId));

        // 种子与人物小传逐字来自 base 候选。
        Assert.Equal(
            TrialSeedText(NamedSeedBodies),
            await _fixture.DocumentTextAsync(emptyProtagonistBook.BookId, NovelIds.OutlineDocumentId));
        Assert.Equal(
            $"# 主角：{baseConcept.Protagonist}\n\n欲望/缺口：{baseConcept.DesireGap}",
            await _fixture.DocumentTextAsync(emptyProtagonistBook.BookId, NovelIds.ProtagonistDocumentId));
        // 试写章仍是空块（选向不写正文）。
        Assert.Equal(string.Empty,
            await _fixture.DocumentTextAsync(emptyProtagonistBook.BookId, NovelIds.TrialChapterDocumentId));
    }

    /// <summary>
    /// #1121：开书简报里的「风格口味」必须真的进创作契约（软偏好 + 原话逐字），
    /// 否则作者的文风偏好只存在简报里，创作与上下文都看不到。
    /// </summary>
    [Fact]
    public async Task DecideDirection_StyleNote_BecomesSoftPreferenceClause()
    {
        const string styleNote = "克制，但允许人物有念头；少用「了一下」，长短句交替";
        _model.Reply(ModelEnvelopes.Concepts());
        var book = await _fixture.CreateEmptyBookAsync("风格口味", "open-style-note");
        var service = CreateService();
        var brief = Brief(book.BookId) with { StyleNote = styleNote };
        var generated = await service.GenerateConceptsAsync("concepts-1", Caller, brief);
        var baseConcept = generated.Concepts[0];

        await service.DecideDirectionAsync(
            "decide-style-note", Caller, book.BookId, "main",
            new DirectionChoice(baseConcept.ConceptId, [], [], [], null));

        var expected = new CreativeContract(
            $"contract-{book.BookId}", book.BookId, 1,
            [
                new CreativeContractClause(
                    "clause-opening-direction", ContractClauseKind.HardConstraint,
                    Brief(book.BookId).RawDirection, UserVerbatim: true,
                    Origin: "opening-brief:brief-1"),
                new CreativeContractClause(
                    "clause-pref-genre-" + ShortHashForTest("悬疑"), ContractClauseKind.SoftPreference,
                    "偏好题材：悬疑", UserVerbatim: false, Origin: "opening-brief:brief-1"),
                new CreativeContractClause(
                    "clause-core-promise", ContractClauseKind.HardConstraint,
                    $"故事承诺：{baseConcept.StoryPromise}", UserVerbatim: false,
                    Origin: baseConcept.ConceptId),
                new CreativeContractClause(
                    "clause-direction-gate", ContractClauseKind.DirectionGate,
                    "核心身份/命运/关系逆转、世界规则边界、主线或契约冲突需作者拍板",
                    UserVerbatim: false, Origin: "system-default"),
                new CreativeContractClause(
                    "clause-style-note", ContractClauseKind.SoftPreference,
                    "风格口味：" + styleNote, UserVerbatim: true,
                    Origin: "opening-brief:brief-1"),
            ]);
        Assert.Equal(
            NovelContractDocument.Render(expected),
            await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId));
    }

    /// <summary>测试侧复算 `clause-pref-genre-{6 位哈希}` 的后缀（与 provider 用同一 SHA-256 前 6 位）。</summary>
    private static string ShortHashForTest(string value)
        => Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..6];

    [Fact]
    public void LlmAdapter_ClientAbsent_IsUnavailable()
    {
        var status = LlmNovelGenerationModel.Probe(null, new NovelModelRoute("p", "m"));
        Assert.False(status.Available);
        Assert.Equal("llm-client-absent", status.Reason);
    }
}
