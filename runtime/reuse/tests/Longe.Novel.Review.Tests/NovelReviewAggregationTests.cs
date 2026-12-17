using System.Text.Json;
using CordisContext = Cordis.Context;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;
using LongePlugins.NovelCore;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// N08 自动聚合：正式改稿按事务聚合成 ChangeSet（持久水位、重启补课、不隐式花钱），
/// 以及影响分析的 inflight claim / 计划不造假。
/// </summary>
public sealed class NovelReviewAggregationTests : IAsyncLifetime
{
    private ReviewFixture _fixture = null!;
    private ReviewScriptedModel _model = null!;
    private string _bookId = string.Empty;

    private NovelCaller Caller => _fixture.Caller;

    public async Task InitializeAsync()
    {
        _fixture = await ReviewFixture.CreateAsync();
        _model = new ReviewScriptedModel();
        _bookId = await _fixture.SeedBookAsync();
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private NovelContinuityService Continuity(bool available = true)
        => new(
            _fixture.Store,
            () => available ? _model : null,
            () => available
                ? NovelModelStatus.AvailableOn("test", "continuity")
                : NovelModelStatus.Unavailable("no-model"));

    /// <summary>改动集记录当前修订（批准需要它做 CAS）。</summary>
    private async Task<long> ChangeSetRevisionAsync(string changeSetId)
        => (await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.ChangeSet, changeSetId,
            _fixture.Scope, Caller.Actor))!.Revision;

    /// <summary>读改动集 body（校验取代历史/未清状态用；Superseded 的不在未清清单里）。</summary>
    private async Task<NovelContinuityService.ChangeSetBody> BodyAsync(string changeSetId)
        => BatchJson2.FromJson<NovelContinuityService.ChangeSetBody>(
            (await _fixture.Store.GetRecordAsync(
                _bookId, "main", NovelReviewRecordKinds.ChangeSet, changeSetId,
                _fixture.Scope, Caller.Actor))!.BodyJson)!;

    /// <summary>历史里一共建过几份账（含已取代/已关闭）：用来观察消费者是否真的推进了。</summary>
    private async Task<int> ChangeSetCountAsync()
    {
        var all = new List<NovelRecordView>();
        string? after = null;
        while (true)
        {
            var page = await _fixture.Store.QueryRecordsAsync(
                new NovelRecordQuery(_bookId, "main", NovelReviewRecordKinds.ChangeSet, 200, after),
                _fixture.Scope, Caller.Actor);
            all.AddRange(page);
            if (page.Count < 200)
            {
                return all.Count;
            }

            after = page[^1].RecordId;
        }
    }

    private NovelContinuityAggregator Aggregator(NovelContinuityService continuity)
        => new(continuity, _fixture.Maintenance, _fixture.Store);

    [Fact]
    public async Task AuthorCommit_AggregatesDeterministicChangeSetWithoutModelCalls()
    {
        var continuity = Continuity();
        var aggregator = Aggregator(continuity);
        // 只验证显式聚合（Start 的补课另有用例）。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "沈砚改了口供。", "edit-1");
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);

        // 建书与改稿各是一笔 core 事务；两笔都是作者提交、都动了 chapter-0001 ⇒ 后一笔按作者意图
        // 自动取代前一笔：未清清单只剩最新那份，旧账转 Superseded 留作历史（取代不丢账）。
        var outstanding = await continuity.GetOutstandingAsync(Caller, _bookId, "main");
        var changeSet = Assert.Single(outstanding);
        Assert.Equal(ChangeSetStatus.Open, changeSet.Status);
        var supersededId = Assert.Single(changeSet.SupersededChangeSetIds!);
        var supersededBody = await BodyAsync(supersededId);
        Assert.Equal(nameof(ChangeSetStatus.Superseded), supersededBody.Status);
        Assert.Equal(changeSet.Id, supersededBody.SupersededBy);
        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id);

        // 被改文档 = Exact NeedsEdit；其余文档 = 未扫描（不是“已通过”，也不是已扫描）。
        var changed = items.Single(item => item.TargetDocumentId == "chapter-0001");
        Assert.Equal(DependencyKind.Exact, changed.DependencyKind);
        Assert.Equal(ImpactState.NeedsEdit, changed.State);
        Assert.All(
            items.Where(item => item.TargetDocumentId != "chapter-0001"),
            item =>
            {
                Assert.Equal(DependencyKind.SemanticCandidate, item.DependencyKind);
                Assert.Equal(ImpactState.Unscanned, item.State);
            });

        // 自动路径不消耗模型调用。
        Assert.Empty(_model.Calls);

        // 重复投递/重启重放：同一事务不会产生第二份账（取代只发生一次）。
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);
        Assert.Equal(changeSet.Id, Assert.Single(
            await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Id);
        Assert.Equal(2, await ChangeSetCountAsync());
        await aggregator.DisposeAsync();
    }

    [Fact]
    public async Task MissedTransactions_AreCaughtUpFromPersistedWatermark()
    {
        // 第一次提交时没有订阅者（等价于宿主离线）：事件留在 outbox。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "离线时改的一稿。", "edit-offline");

        var continuity = Continuity();
        var aggregator = Aggregator(continuity);
        // 启动即补课（Start 内的 CatchUpAsync），无需新事件。
        aggregator.Start();
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);

        // 两个没被消费的事务（建章那一笔 + 离线改稿那一笔）都会聚合成账；两笔都是作者提交且都动了
        // chapter-0001 ⇒ 后一笔自动取代前一笔，未清清单只剩 1 份，旧账留作 Superseded 历史。
        var changeSet = Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main"));
        Assert.Single(changeSet.SupersededChangeSetIds!);
        Assert.Contains(
            await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id),
            item => item.TargetDocumentId == "chapter-0001" && item.State == ImpactState.NeedsEdit);

        // 水位已推进：再跑一次不会重复建账。
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);
        Assert.Equal(changeSet.Id, Assert.Single(
            await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Id);
        Assert.Equal(2, await ChangeSetCountAsync());
        await aggregator.DisposeAsync();
    }

    [Fact]
    public async Task AnalyzeImpact_ClaimsBeforeModelAndNeverRecallsAfterUnknown()
    {
        var continuity = Continuity();
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "把组织卧底改成护亲逃犯");

        // 模型抛错（没有脚本回复 = 调用失败）：claim 落 unknown，异常是 outcome-unknown。
        var thrown = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AnalyzeImpactAsync("analyze-1", Caller, request));
        Assert.Equal(NovelErrorCodes.OutcomeUnknown, thrown.Failure.Code);
        Assert.Single(_model.Calls);

        // 同 requestId 再试：不得重调模型（结果未知）。
        var again = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AnalyzeImpactAsync("analyze-1", Caller, request));
        Assert.Equal(NovelErrorCodes.OutcomeUnknown, again.Failure.Code);
        Assert.Single(_model.Calls);

        // 同 requestId 异载荷：request-conflict。
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AnalyzeImpactAsync(
                "analyze-1", Caller, request with { UserIntent = "另一个意图" }));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
        Assert.Single(_model.Calls);
        _ = snapshot;
    }

    [Fact]
    public async Task AnalyzeImpact_ParsesRealCitationsAndRejectsFabricatedOnes()
    {
        var continuity = Continuity();
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "改人物动机");

        // 模型引用了真实块（body）→ SemanticCandidate+NeedsEdit；另一条是伪造块 → 丢弃。
        _model.Reply(JsonSerializer.Serialize(new object[]
        {
            new { documentId = "chapter-0001", blockId = "body", reason = "对白含义变化" },
            new { documentId = "chapter-0001", blockId = "does-not-exist", reason = "伪造引用" },
        }));

        var changeSet = await continuity.AnalyzeImpactAsync("analyze-2", Caller, request);
        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id);
        var changed = items.Single(item => item.TargetDocumentId == "chapter-0001");

        // 被改文档是 Exact（不是语义候选），证据是真实变化的块。
        Assert.Equal(DependencyKind.Exact, changed.DependencyKind);
        Assert.All(changed.EvidenceSources, source => Assert.Equal("chapter-0001", source.DocumentId));

        // 提示里带上了真实正文（不是只有 id/修订）。
        var prompt = _model.Calls.Single().UserPrompt;
        using var document = JsonDocument.Parse(prompt);
        var strings = document.RootElement.GetProperty("excerpts")
            .EnumerateArray()
            .Select(block => block.GetProperty("text").GetString()!)
            .ToList();
        Assert.Contains("沈砚在雪夜收尸。", strings);
    }

    [Fact]
    public async Task PlanRepair_NeverFabricatesPatchReadyOrProposalIds()
    {
        var continuity = Continuity();
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "改动机");
        var changeSet = await continuity.AggregateDeterministicAsync("plan-1", Caller, request);

        var plan = await continuity.PlanRepairAsync("plan-req", Caller, _bookId, "main", changeSet.Id);
        Assert.Empty(plan.PatchReadyItems);
        Assert.Contains(plan.NeedsEditItems, item => item.TargetDocumentId == "chapter-0001");
        Assert.All(plan.NeedsEditItems, item => Assert.Null(item.RepairProposalId));

        // 账本没有被改成“补丁就绪”。
        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id);
        Assert.DoesNotContain(items, item => item.State == ImpactState.PatchReady);
    }

    [Fact]
    public async Task CorruptLedgerRecord_FailsClosedInsteadOfLookingEmpty()
    {
        var continuity = Continuity();
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "改动机");
        var changeSet = await continuity.AggregateDeterministicAsync("corrupt-1", Caller, request);

        // 直接写坏一条账项记录：读取必须显式失败，而不是当成“没有账项”。
        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "corrupt-item",
                _bookId,
                "main",
                [
                    new NovelRecordChange(
                        NovelReviewRecordKinds.ImpactItem,
                        $"{changeSet.Id}--broken",
                        "not-json"),
                ]),
            _fixture.Scope,
            new NovelActor(NovelActorKind.Human, _fixture.Scope.OwnerId));

        await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id));
    }

    [Fact]
    public async Task PluginEntry_MountsProviderServicesAndWithdrawsThem()
    {
        var context = new CordisContext();
        context.Provide<INovelStore>(_fixture.Store);
        context.Provide<INovelMaintenanceService>(_fixture.Maintenance);
        var handle = context.Plugin(new LongePlugins.NovelReview.NovelReviewEntry());
        await handle.AwaitSettledAsync();

        Assert.NotNull(context.Get<IContinuityService>());
        Assert.NotNull(context.Get<INovelReviewService>());
        Assert.NotNull(context.Get<IRevisionProposalService>());

        await handle.DisposeAsync();
        Assert.Null(context.Get<IContinuityService>());
        Assert.Null(context.Get<INovelReviewService>());
        Assert.Null(context.Get<IRevisionProposalService>());
        await context.DisposeAsync();
    }

    [Fact]
    public async Task ReviewReport_ExposesActualCheckedKindsAndIsCurrentForSemantics()
    {
        var review = new NovelReviewService(
            _fixture.Store,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "review"));
        var snapshot = await _fixture.SnapshotAsync(_bookId);

        // 只请求规则/占位：实际完成种类也只有这两个（不能让调用方以为语义已审）。
        _model.Reply("[]");
        var rulesOnly = await review.ReviewAsync(
            "review-rules",
            Caller,
            new ReviewRequest(snapshot, ["chapter-0001"], [], [ReviewCheckKinds.Rules, ReviewCheckKinds.Placeholder], 0));
        Assert.Equal(
            [ReviewCheckKinds.Placeholder, ReviewCheckKinds.Rules],
            rulesOnly.EffectiveCheckedKinds.OrderBy(kind => kind, StringComparer.Ordinal));
        Assert.DoesNotContain(ReviewCheckKinds.Semantic, rulesOnly.EffectiveCheckedKinds);
        Assert.Equal(0, rulesOnly.ModelCalls);

        // 语义审校真的跑过：实际完成种类包含 semantic。
        var semantic = await review.ReviewAsync(
            "review-semantic",
            Caller,
            new ReviewRequest(snapshot, ["chapter-0001"], [], ReviewCheckKinds.Default, 1));
        Assert.Contains(ReviewCheckKinds.Semantic, semantic.EffectiveCheckedKinds);
        Assert.Equal(1, semantic.ModelCalls);

        // 报告依赖基线指针：指针一变即不再“对当前快照有效”。
        Assert.Equal(snapshot.CanonRevision, semantic.Baselines!.Canon);
        Assert.Equal(snapshot.IntentRevision, semantic.Baselines.Intent);
        Assert.True(semantic.IsCurrentFor(snapshot, snapshot.CanonRevision, snapshot.IntentRevision));
        // 当前基线指针指向别的文档/修订（或报告没记录它）：报告不再对当前快照有效。
        Assert.False(semantic.IsCurrentFor(snapshot, new NovelDocumentRef("canon", 1), null));

        // readset 里带着真实依赖（正文 + 基线如果有）。
        Assert.Contains(semantic.ReadSet, reference => reference.DocumentId == "chapter-0001");
    }

    [Fact]
    public async Task AutoAggregation_TracksModificationsByAnyActorButNotNewGeneratedDocsOrDerivations()
    {
        var continuity = Continuity();
        var aggregator = Aggregator(continuity);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"),
            _fixture.Scope,
            _fixture.Author))!;

        // 1) Agent 修改**已有**正文：必须开账（读它的旧稿会失效，与谁改无关）。
        await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "agent-edit",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(_bookId, "main", ["chapter-0001"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "chapter-0001",
                        BlockPatches:
                        [
                            new NovelBlockPatch(
                                "body",
                                NovelBlockPatchKind.Upsert,
                                "AI 改写的正文",
                                ExpectedVersion: chapter.BlockVersions["body"]),
                        ]),
                ],
                SourceTaskId: "task:novel-production",
                EditGrant: new NovelEditGrant(AuthorBlockEdit: true)),
            _fixture.Scope,
            new NovelActor(NovelActorKind.Agent, "session:s-1"));
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);
        var afterModification = await continuity.GetOutstandingAsync(Caller, _bookId, "main");
        Assert.Equal(2, afterModification.Count); // 建书（作者）+ Agent 修改

        // 2) Agent **新建**文档：没有历史依赖，不开账。
        await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "agent-new",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(_bookId, "main", ["chapter-0002"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "chapter-0002",
                        NovelDocumentKind.Manuscript,
                        "第二章",
                        InitialBlocks: [new NovelBlock("body", "AI 新起草的一章", NovelBlockOwnership.AiManaged)]),
                ],
                SourceTaskId: "task:novel-production"),
            _fixture.Scope,
            new NovelActor(NovelActorKind.Agent, "session:s-1"));
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);
        Assert.Equal(2, (await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Count);

        // 3) 派生发布（DerivationVersion 非空）不开账。
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter2 = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0002"), _fixture.Scope, _fixture.Author))!;
        var archive = (IStoryArchiveService)_fixture.Store;
        var derived = await archive.PublishDerivedAsync(
            new NovelDerivedPatch(
                snapshot,
                new NovelDerivationCoverage(
                    "fixture-v1",
                    "fp-derived",
                    new Dictionary<string, long> { ["chapter-0002"] = chapter2.Revision },
                    ["body"],
                    DateTimeOffset.UtcNow),
                Documents:
                [
                    new NovelDerivedDocumentEdit(
                        "chapter-0002",
                        chapter2.Revision,
                        [new NovelBlock("ai-bio", "小传草稿", NovelBlockOwnership.AiManaged)]),
                ]),
            "derived-1",
            _fixture.Scope,
            new NovelActor(NovelActorKind.Task, "task:novel-projection"));
        Assert.Equal(NovelCommitStatus.Committed, derived.Status);
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);
        Assert.Equal(2, (await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Count);

        await aggregator.DisposeAsync();
    }

    [Fact]
    public async Task ConcurrentAnalyze_WithSameRequestId_CallsModelAtMostOnce()
    {
        var continuity = Continuity();
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "并发影响分析");
        _model.Reply("[]");

        using var start = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            try
            {
                return (object)await continuity.AnalyzeImpactAsync("analyze-race", Caller, request);
            }
            catch (NovelException ex)
            {
                return ex.Failure.Code;
            }
        })).ToArray();
        start.Set();
        var results = await Task.WhenAll(tasks);

        // 恰好一个赢者建账，其余是 request-conflict / busy / outcome-unknown；模型只被调用一次。
        Assert.Single(_model.Calls);
        Assert.Contains(results, result => result is ChangeSet);
        Assert.All(
            results.OfType<string>(),
            code => Assert.Contains(
                code,
                new[]
                {
                    NovelErrorCodes.RequestConflict,
                    NovelErrorCodes.Busy,
                    NovelErrorCodes.OutcomeUnknown,
                }));
        Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main"));
    }

    [Fact]
    public async Task RepairApproval_IsHumanOnly_AndPaylodIdempotent()
    {
        var continuity = Continuity();
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-approval",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "批准范围"));

        // 模型/Agent 不能签发批准。
        var agent = new NovelCaller(_fixture.Scope, new NovelActor(NovelActorKind.Agent, "session:s-1"));
        var forbidden = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.ApproveRepairScopeAsync(
                "approve-agent", agent, _bookId, "main",
                new NovelRepairScopeApproval(changeSet.Id, ["chapter-0001"], ExpectedRevision: 1)));
        Assert.Equal(NovelErrorCodes.Forbidden, forbidden.Failure.Code);

        // 作者批准：只授权 chapter-0001（带 CAS 修订）。
        var revision = await ChangeSetRevisionAsync(changeSet.Id);
        var firstApproval = new NovelRepairScopeApproval(
            changeSet.Id, ["chapter-0001"], AllowsPriorChapters: true, ExpectedRevision: revision);
        var approved = await continuity.ApproveRepairScopeAsync("approve-1", Caller, _bookId, "main", firstApproval);
        Assert.StartsWith("human:", approved.AuthorizedRepairScope!.ApprovedBy);
        Assert.True(approved.AuthorizedRepairScope.CoversDocument("chapter-0001"));
        Assert.False(approved.AuthorizedRepairScope.CoversDocument("chapter-0002"));

        // 同 requestId 同载荷：原样返回当初写入的结果（ApprovedAt 不变，不再写盘）。
        var replay = await continuity.ApproveRepairScopeAsync("approve-1", Caller, _bookId, "main", firstApproval);
        Assert.Equal(approved.AuthorizedRepairScope!.ApprovedAt, replay.AuthorizedRepairScope!.ApprovedAt);

        // 同 requestId 换载荷（范围不同）：request-conflict，不会悄悄生效。
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.ApproveRepairScopeAsync(
                "approve-1", Caller, _bookId, "main",
                new NovelRepairScopeApproval(
                    changeSet.Id, ["chapter-0001"], AllowsPriorChapters: false, ExpectedRevision: revision)));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);

        // 新 requestId + 过期修订（载荷也不同）：stale-revision，绝不因为“当前 scope 恰好相同”而成功。
        var stale = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.ApproveRepairScopeAsync(
                "approve-2", Caller, _bookId, "main",
                new NovelRepairScopeApproval(
                    changeSet.Id, ["chapter-0001"], AllowsPriorChapters: true, ExpectedRevision: revision - 1)));
        Assert.Equal(NovelErrorCodes.InvalidRequest, stale.Failure.Code);
        var stale2 = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.ApproveRepairScopeAsync(
                "approve-3", Caller, _bookId, "main",
                new NovelRepairScopeApproval(
                    changeSet.Id, ["chapter-0001"], AllowsPriorChapters: false, ExpectedRevision: revision)));
        Assert.Equal(NovelErrorCodes.StaleRevision, stale2.Failure.Code);

        // 新 requestId + 当前修订 + 不同载荷：允许（这是一次新的批准）。
        var fresh = await continuity.ApproveRepairScopeAsync(
            "approve-4", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"], AllowsPriorChapters: false,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));
        Assert.False(fresh.AuthorizedRepairScope!.AllowsPriorChapters);
    }

    [Fact]
    public async Task Proposal_AgentCannotSelfAuthorizeScopeOrTouchUNApprovedDocuments()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-agent-repair",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "代理修稿"));
        var agent = new NovelCaller(_fixture.Scope, new NovelActor(NovelActorKind.Agent, "session:s-1"));

        NovelChange Patch(string documentId, string text) => new(
            NovelChangeKind.PatchBlocks,
            documentId,
            ExpectedRevision: chapter.Revision,
            BlockPatches:
            [
                new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, text, Ownership: NovelBlockOwnership.AiManaged),
            ]);

        // 没有批准：Agent 的草案一律拒绝（不能靠自报文档列表）。
        var unapproved = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.DraftAsync(
                "agent-draft-0", agent,
                new ProposalDraft(
                    _bookId, "main", changeSet.Id, snapshot,
                    new NovelReadSet([]), ["chapter-0001"],
                    [Patch("chapter-0001", "代理自作主张的修稿")],
                    [], DirectionImpact.None)));
        Assert.Equal(NovelErrorCodes.ScopeDenied, unapproved.Failure.Code);

        // 作者只批准 chapter-0001 的 body 块。
        await continuity.ApproveRepairScopeAsync(
            "approve-scope", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                new Dictionary<string, IReadOnlyList<string>> { ["chapter-0001"] = ["body"] },
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        // 伪造更宽的范围（多写一个未批准文档）：拒绝。
        var forged = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.DraftAsync(
                "agent-draft-1", agent,
                new ProposalDraft(
                    _bookId, "main", changeSet.Id, snapshot,
                    new NovelReadSet([]), ["chapter-0001", "chapter-0002"],
                    [Patch("chapter-0001", "代理修稿")],
                    [], DirectionImpact.None)));
        Assert.Equal(NovelErrorCodes.ScopeDenied, forged.Failure.Code);

        // 改未批准的块：拒绝。
        var forgedBlock = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.DraftAsync(
                "agent-draft-2", agent,
                new ProposalDraft(
                    _bookId, "main", changeSet.Id, snapshot,
                    new NovelReadSet([]), ["chapter-0001"],
                    [
                        new NovelChange(
                            NovelChangeKind.PatchBlocks,
                            "chapter-0001",
                            ExpectedRevision: chapter.Revision,
                            BlockPatches:
                            [
                                new NovelBlockPatch(
                                    "other-block",
                                    NovelBlockPatchKind.Upsert,
                                    "越权块",
                                    Ownership: NovelBlockOwnership.AiManaged),
                            ]),
                    ],
                    [], DirectionImpact.None)));
        Assert.Equal(NovelErrorCodes.ScopeDenied, forgedBlock.Failure.Code);

        // 批准范围内：可以登记。
        var ok = await proposals.DraftAsync(
            "agent-draft-3", agent,
            new ProposalDraft(
                _bookId, "main", changeSet.Id, snapshot,
                new NovelReadSet([]), ["chapter-0001"],
                [Patch("chapter-0001", "代理在批准范围内的修稿")],
                [], DirectionImpact.None));
        Assert.Equal(changeSet.Id, ok.ChangeSetId);
        Assert.Equal(["chapter-0001"], ok.ApprovedWriteScope.DocumentIds);
    }

    [Fact]
    public async Task Proposal_PriorChapterRepairRequiresExplicitAuthorAllowance()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        // 先把这一章推进到 r2：此时 ExpectedRevision=1 才是“旧章”。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "第二稿正文。", "write-prior");
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-prior",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "改旧章"));
        var agent = new NovelCaller(_fixture.Scope, new NovelActor(NovelActorKind.Agent, "session:s-1"));
        var snapshot = await _fixture.SnapshotAsync(_bookId);

        // 批准但**不含**旧章权限。
        await continuity.ApproveRepairScopeAsync(
            "approve-prior", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"], ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        ProposalDraft OldChapterDraft() => new(
            _bookId, "main", changeSet.Id, snapshot,
            new NovelReadSet([]), ["chapter-0001"],
            [
                new NovelChange(
                    NovelChangeKind.PatchBlocks,
                    "chapter-0001",
                    ExpectedRevision: 1, // 旧修订（当前已是 2）
                    BlockPatches:
                    [
                        new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "补旧章", Ownership: NovelBlockOwnership.AiManaged),
                    ]),
            ],
            [], DirectionImpact.None);

        var denied = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.DraftAsync("agent-old-1", agent, OldChapterDraft()));
        Assert.Equal(NovelErrorCodes.ScopeDenied, denied.Failure.Code);

        // 作者补发旧章权限后可以登记。
        await continuity.ApproveRepairScopeAsync(
            "approve-prior-2", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));
        var allowed = await proposals.DraftAsync("agent-old-2", agent, OldChapterDraft());
        Assert.Equal(changeSet.Id, allowed.ChangeSetId);
    }

    [Fact]
    public async Task Aggregation_ReadsPastTheOutboxPageAndKeepsATransactionWhole()
    {
        var continuity = Continuity();
        var aggregator = Aggregator(continuity);

        // 先把 outbox 撑过一页（512 条事件）：一个事务里写 520 条附属记录。
        var records = Enumerable.Range(1, 520)
            .Select(index => new NovelRecordChange(
                "bulk.test",
                $"bulk-{index:0000}",
                JsonSerializer.Serialize(new { index })))
            .ToList();
        var bulk = await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest("bulk-append", _bookId, "main", records),
            _fixture.Scope,
            _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, bulk.Status);

        // 再来一笔真正的正文修改：它排在 520 条事件之后，必须被跨页读到并聚合成账。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "跨页之后的改稿。", "after-page");
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);

        // 建章 1 笔 + 跨页后的改稿 1 笔（都是作者提交、都动了 chapter-0001，故后者取代前者）；
        // 520 条纯记录事务不成账。未清只剩跨页后的那一份，历史里共 2 份。
        var latest = Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main"));
        Assert.Single(latest.SupersededChangeSetIds!);
        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", latest.Id);
        Assert.Contains(items, item =>
            item.TargetDocumentId == "chapter-0001" && item.State == ImpactState.NeedsEdit);

        // 再跑一次不会重复建账（同事务幂等）。
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);
        Assert.Equal(latest.Id, Assert.Single(
            await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Id);
        Assert.Equal(2, await ChangeSetCountAsync());
        await aggregator.DisposeAsync();
    }

    [Fact]
    public async Task Consumer_PicksUpCommitsThatArriveAfterADrain()
    {
        var continuity = Continuity();
        var aggregator = Aggregator(continuity);
        aggregator.Start();

        // 作者连续两次改同一章：每次都建新账并取代上一份，所以未清数永远停在 1——
        // 消费者是否真的推进要看**历史账数**（含 Superseded），不能拿未清数当进度。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "第一次改稿。", "drain-1");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && await ChangeSetCountAsync() < 2)
        {
            await Task.Delay(20);
        }

        // 再提交一次：消费者必须被重新唤醒（dirty 标记），不需要额外显式调用。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "第二次改稿。", "drain-2");
        deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && await ChangeSetCountAsync() < 3)
        {
            await Task.Delay(20);
        }

        Assert.Equal(3, await ChangeSetCountAsync());
        var outstanding = Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main"));
        // 取代是链式的：最新那份只记它直接取代的那一份，更早的已经转 Superseded。
        var previous = Assert.Single(outstanding.SupersededChangeSetIds!);
        var previousBody = await BodyAsync(previous);
        Assert.Equal(nameof(ChangeSetStatus.Superseded), previousBody.Status);
        Assert.Equal(outstanding.Id, previousBody.SupersededBy);
        await aggregator.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_RacesWithEnqueuedEventsWithoutLosingOrThrowing()
    {
        var continuity = Continuity();
        var aggregator = Aggregator(continuity);
        aggregator.Start();

        // 写稿与卸载并发（写稿按顺序串行，避免同一文档的 CAS 互相冲突）。
        var writer = Task.Run(async () =>
        {
            for (var index = 1; index <= 6; index++)
            {
                await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", $"并发改稿 {index}。", $"race-{index}");
            }
        });
        var dispose = Task.Run(async () => await aggregator.DisposeAsync());
        await writer;
        await dispose;

        // 卸载后再提交：不应再产生新账（准入已关闭），也不应有未观察异常。
        var before = (await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Count;
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "卸载后的改稿。", "race-after");
        Assert.Equal(before, (await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Count);
    }

    [Fact]
    public async Task ConcurrentVerifications_NeverClearWithAMismatchedRecord()
    {
        var continuity = Continuity();
        var review = new NovelReviewService(_fixture.Store, () => _model, () => NovelModelStatus.AvailableOn("t", "r"));
        _model.Reply("[]");
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var report = await review.ReviewAsync("review-race", Caller, new ReviewRequest(
            snapshot, ["chapter-0001"], [], ReviewCheckKinds.Default, 1));

        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-verify-race",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "并发验证"));
        var item = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0001");

        // 一个有效验证 + 一个空证据验证并发：无论谁先、谁撞上 CAS，账项都不能凭空证据清账。
        static async Task<ImpactItem?> TryAsync(Func<Task<ImpactItem>> action)
        {
            try
            {
                return await action();
            }
            catch (NovelException)
            {
                // 另一个验证先写入了（记录 CAS 竞争）：可接受。
                return null;
            }
        }

        var results = await Task.WhenAll(
            TryAsync(() => continuity.RecordVerificationAsync(
                "verify-valid", Caller, _bookId, "main",
                new VerificationRecord(
                    "v-valid", item.Id, "chapter-0001", chapter.Revision,
                    [new NovelDocumentRef("chapter-0001", chapter.Revision)], Passed: true,
                    ReviewReportId: report.ReportId)).AsTask()),
            TryAsync(() => continuity.RecordVerificationAsync(
                "verify-bogus", Caller, _bookId, "main",
                new VerificationRecord(
                    "v-bogus", item.Id, "chapter-0001", chapter.Revision,
                    [], Passed: true, ReviewReportId: report.ReportId)).AsTask()));

        var final = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0001");
        if (final.State == ImpactState.Synchronized)
        {
            // 清账必须凭那条**真实且带证据**的验证记录，绝不能是空证据那条。
            Assert.Equal("v-valid", final.VerificationId);
        }

        // 空证据的验证即使写入成功也绝不产生“已同步”。
        var bogusResult = results[1];
        if (bogusResult is not null)
        {
            Assert.NotEqual(ImpactState.Synchronized, bogusResult.State);
        }
    }

    [Fact]
    public async Task ConcurrentProposalApply_DoesNotDoubleApply()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-apply-race",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "并发应用"));
        await continuity.ApproveRepairScopeAsync(
            "approve-apply-race", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        var proposal = await proposals.DraftAsync(
            "draft-apply-race",
            Caller,
            new ProposalDraft(
                _bookId,
                "main",
                changeSet.Id,
                snapshot,
                new NovelReadSet([]),
                ["chapter-0001"],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "chapter-0001",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(
                                "body",
                                NovelBlockPatchKind.Upsert,
                                "并发应用后的正文",
                                Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [],
                DirectionImpact.None));

        // 两个不同 requestId 同时应用同一提案：只能有一次真实提交，另一个是 CAS 冲突。
        var first = proposals.ApplyAsync("apply-race-1", Caller, _bookId, "main", proposal.ProposalId);
        var second = proposals.ApplyAsync("apply-race-2", Caller, _bookId, "main", proposal.ProposalId);
        var outcomes = await Task.WhenAll(first.AsTask(), second.AsTask());

        Assert.Single(outcomes.OfType<ProposalApplyOutcome.Committed>());
        Assert.Single(outcomes.OfType<ProposalApplyOutcome.Conflict>());
        var final = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        Assert.Equal("并发应用后的正文", final.Blocks.Single(b => b.BlockId == "body").Text);
        Assert.Equal(chapter.Revision + 1, final.Revision);
    }

    [Fact]
    public async Task Proposal_AuthorBlockWithoutGrant_IsDeniedByCore()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-author-block",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "改作者块"));

        // 作者批准了范围（含该文档），但 core 仍按块 ownership 拒绝 Agent 改作者块。
        await continuity.ApproveRepairScopeAsync(
            "approve-author-block", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));
        var agent = new NovelCaller(_fixture.Scope, new NovelActor(NovelActorKind.Agent, "session:s-1"));
        var proposal = await proposals.DraftAsync(
            "draft-author-block",
            agent,
            new ProposalDraft(
                _bookId,
                "main",
                changeSet.Id,
                snapshot,
                new NovelReadSet([]),
                ["chapter-0001"],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "chapter-0001",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(
                                "body",
                                NovelBlockPatchKind.Upsert,
                                "代理改作者块",
                                Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [],
                DirectionImpact.None));

        var outcome = await proposals.ApplyAsync(
            "apply-author-block", agent, _bookId, "main", proposal.ProposalId);
        var denied = Assert.IsType<ProposalApplyOutcome.ScopeDenied>(outcome);
        Assert.Contains("作者块", denied.Reason);
        var unchanged = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        Assert.Equal(chapter.Revision, unchanged.Revision);
    }

    [Fact]
    public async Task Review_AfterUnknownOutcome_FreshRequestGetsAFreshReport()
    {
        var review = new NovelReviewService(
            _fixture.Store,
            () => _model,
            () => NovelModelStatus.AvailableOn("t", "r"));
        var snapshot = await _fixture.SnapshotAsync(_bookId);

        // 模型调用失败（没有脚本回复 = 抛错）⇒ 结果未知，且不得自动重调。
        await Assert.ThrowsAsync<NovelException>(async () =>
            await review.ReviewAsync("review-unknown", Caller, new ReviewRequest(
                snapshot, ["chapter-0001"], [], ReviewCheckKinds.Default, 1)));
        Assert.Single(_model.Calls);

        // 同 requestId 重试：outcome-unknown，不重调。
        var retried = await Assert.ThrowsAsync<NovelException>(async () =>
            await review.ReviewAsync("review-unknown", Caller, new ReviewRequest(
                snapshot, ["chapter-0001"], [], ReviewCheckKinds.Default, 1)));
        Assert.Equal(NovelErrorCodes.OutcomeUnknown, retried.Failure.Code);
        Assert.Single(_model.Calls);

        // 新的 requestId：重新审校，产出新报告（不复用旧结局）。
        _model.Reply("[]");
        var fresh = await review.ReviewAsync("review-fresh", Caller, new ReviewRequest(
            snapshot, ["chapter-0001"], [], ReviewCheckKinds.Default, 1));
        Assert.Contains(ReviewCheckKinds.Semantic, fresh.EffectiveCheckedKinds);
        Assert.Equal(2, _model.Calls.Count);
    }

    [Fact]
    public async Task Proposal_NarrowedAfterDraft_IsDeniedAtApply()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;

        // 另建一章，供“收窄”时把授权挪过去。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0002", "第二章", "第二章正文。", "write-ch2");

        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-narrow",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "收窄授权"));
        await continuity.ApproveRepairScopeAsync(
            "approve-broad", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        var agent = new NovelCaller(_fixture.Scope, new NovelActor(NovelActorKind.Agent, "session:s-1"));
        var proposal = await proposals.DraftAsync(
            "draft-narrow",
            agent,
            new ProposalDraft(
                _bookId,
                "main",
                changeSet.Id,
                snapshot,
                new NovelReadSet([]),
                ["chapter-0001"],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "chapter-0001",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(
                                "body",
                                NovelBlockPatchKind.Upsert,
                                "收窄前起草的修稿",
                                Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [],
                DirectionImpact.None));

        // 作者在草案之后收窄授权：把 chapter-0001 移出批准范围。
        await continuity.ApproveRepairScopeAsync(
            "approve-narrow", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0002"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        // 旧提案必须被拒，且不能改稿。
        var denied = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.ApplyAsync("apply-narrow", agent, _bookId, "main", proposal.ProposalId));
        Assert.Equal(NovelErrorCodes.ScopeDenied, denied.Failure.Code);
        var unchanged = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        Assert.Equal(chapter.Revision, unchanged.Revision);
    }

    [Fact]
    public async Task Proposal_ReplayAfterApprovalNarrowingStillReturnsOriginalReceipt()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        await _fixture.WriteChapterAsync(_bookId, "chapter-0002", "第二章", "第二章正文。", "write-ch2-replay");
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-replay-narrow",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "重放后收窄"));

        // 作者批准 + 起草 + 应用（成功）。
        await continuity.ApproveRepairScopeAsync(
            "approve-replay", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));
        var proposal = await proposals.DraftAsync(
            "draft-replay",
            Caller,
            new ProposalDraft(
                _bookId,
                "main",
                changeSet.Id,
                snapshot,
                new NovelReadSet([]),
                ["chapter-0001"],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "chapter-0001",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(
                                "body",
                                NovelBlockPatchKind.Upsert,
                                "已应用的修稿",
                                Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [],
                DirectionImpact.None));
        var applied = await proposals.ApplyAsync("apply-replay", Caller, _bookId, "main", proposal.ProposalId);
        var committed = Assert.IsType<ProposalApplyOutcome.Committed>(applied);
        var afterApply = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;

        // 作者事后收窄（只留另一个文档）——重放原 requestId 只能拿回原回执，不双写。
        await continuity.ApproveRepairScopeAsync(
            "approve-replay-narrow", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0002"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        var replay = await proposals.ApplyAsync("apply-replay", Caller, _bookId, "main", proposal.ProposalId);
        var replayed = Assert.IsType<ProposalApplyOutcome.Committed>(replay);
        Assert.Equal(committed.Receipt.TransactionId, replayed.Receipt.TransactionId);
        var afterReplay = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        Assert.Equal(afterApply.Revision, afterReplay.Revision);
    }

    [Fact]
    public async Task Report_IsCurrentAcrossABaselinePinnedBehindHead_AndFalseAfterRepoint()
    {
        // 一本书：intent 文档 head=r2，但 IntentRevision 仍钉 r1（合法状态）。
        var book = await _fixture.Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "baseline-book",
                "基线书",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "intent",
                        NovelDocumentKind.Outline,
                        "作者意图",
                        [new NovelBlock("i1", "意图：第一卷不揭开身世")]),
                    new NovelInitialDocument(
                        "chapter-0001",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [new NovelBlock("body", "沈砚在雪夜收尸。")]),
                ],
                IntentRevision: new NovelDocumentRef("intent", 1)),
            _fixture.Scope,
            _fixture.Author);
        var intent = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(book.BookId, "main", "intent"), _fixture.Scope, _fixture.Author))!;
        var edit = await _fixture.Store.CommitAsync(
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
            _fixture.Scope,
            _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, edit.Status);

        var snapshot = (await _fixture.Store.GetSnapshotAsync(book.BookId, "main", _fixture.Scope, _fixture.Author))!;
        Assert.Equal(new NovelDocumentRef("intent", 1), snapshot.IntentRevision);
        Assert.Equal(2, snapshot.DocumentRevisions["intent"]);

        var review = new NovelReviewService(
            _fixture.Store, () => _model, () => NovelModelStatus.AvailableOn("t", "r"));
        _model.Reply("[]");
        var report = await review.ReviewAsync(
            "review-baseline",
            Caller,
            new ReviewRequest(snapshot, ["chapter-0001"], [], ReviewCheckKinds.Default, 1));

        // 基线钉 r1、文档 head r2：报告仍然“对当前快照有效”（基线只进 Baselines，不进 head ReadSet）。
        Assert.DoesNotContain(report.ReadSet, reference => reference.DocumentId == "intent");
        Assert.Equal(new NovelDocumentRef("intent", 1), report.Baselines!.Intent);
        Assert.True(report.IsCurrentFor(snapshot, snapshot.CanonRevision, snapshot.IntentRevision));

        // 只有基线指针变了（被指到 r2）：报告立即失效。
        Assert.False(report.IsCurrentFor(
            snapshot, snapshot.CanonRevision, new NovelDocumentRef("intent", 2)));

        // 同名文档同修订的**另一本书/分支**不算当前。
        var otherBookSnapshot = snapshot with { BookId = book.BookId + "-other" };
        Assert.False(report.IsCurrentFor(otherBookSnapshot, snapshot.CanonRevision, snapshot.IntentRevision));
        var otherBranchSnapshot = snapshot with { BranchId = "other-branch" };
        Assert.False(report.IsCurrentFor(otherBranchSnapshot, snapshot.CanonRevision, snapshot.IntentRevision));
    }

    [Fact]
    public async Task RepairApproval_WithoutExpectedRevisionIsRejected()
    {
        var continuity = Continuity();
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-cas-required",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "CAS 必填"));

        // 没有 CAS 就不允许覆盖授权（即使之前没有授权）。
        var missing = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.ApproveRepairScopeAsync(
                "approve-no-cas", Caller, _bookId, "main",
                new NovelRepairScopeApproval(changeSet.Id, ["chapter-0001"])));
        Assert.Equal(NovelErrorCodes.InvalidRequest, missing.Failure.Code);

        // 先批准一次，再用 0（缺省）覆盖：同样拒绝。
        await continuity.ApproveRepairScopeAsync(
            "approve-cas-1", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));
        var overwrite = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.ApproveRepairScopeAsync(
                "approve-cas-2", Caller, _bookId, "main",
                new NovelRepairScopeApproval(changeSet.Id, ["chapter-0001"], AllowsPriorChapters: true)));
        Assert.Equal(NovelErrorCodes.InvalidRequest, overwrite.Failure.Code);
    }

    [Fact]
    public async Task Proposal_PreexistingR1ManuscriptNeedsPriorDraftAllowance()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        Assert.Equal(1, chapter.Revision); // 预先存在的 r1 正文（不是“修订号大才是旧章”）

        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-r1-manuscript",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "r1 旧稿"));
        await continuity.ApproveRepairScopeAsync(
            "approve-r1", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        var agent = new NovelCaller(_fixture.Scope, new NovelActor(NovelActorKind.Agent, "session:s-1"));
        ProposalDraft PatchDraft() => new(
            _bookId,
            "main",
            changeSet.Id,
            snapshot,
            new NovelReadSet([]),
            ["chapter-0001"],
            [
                new NovelChange(
                    NovelChangeKind.PatchBlocks,
                    "chapter-0001",
                    ExpectedRevision: chapter.Revision,
                    BlockPatches:
                    [
                        new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "修 r1 旧稿", Ownership: NovelBlockOwnership.AiManaged),
                    ]),
            ],
            [],
            DirectionImpact.None);

        var denied = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.DraftAsync("draft-r1-1", agent, PatchDraft()));
        Assert.Equal(NovelErrorCodes.ScopeDenied, denied.Failure.Code);

        await continuity.ApproveRepairScopeAsync(
            "approve-r1-prior", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));
        await proposals.DraftAsync("draft-r1-2", agent, PatchDraft());
    }

    [Fact]
    public async Task ApplyReplay_DirectionFlagMismatchInEitherDirectionConflicts()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-flag",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "方向标记"));
        await continuity.ApproveRepairScopeAsync(
            "approve-flag", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));
        var proposal = await proposals.DraftAsync(
            "draft-flag",
            Caller,
            new ProposalDraft(
                _bookId,
                "main",
                changeSet.Id,
                snapshot,
                new NovelReadSet([]),
                ["chapter-0001"],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "chapter-0001",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "标记用例", Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [],
                DirectionImpact.None));

        // 首次：带关卡授权提交成功。
        var applied = await proposals.ApplyAsync(
            "apply-flag", Caller, _bookId, "main", proposal.ProposalId, majorDirectionAuthorized: true);
        Assert.IsType<ProposalApplyOutcome.Committed>(applied);

        // 重放但把 true 改成 false：也是异载荷，必须 request-conflict（不能悄悄降级授权）。
        var flipped = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.ApplyAsync(
                "apply-flag", Caller, _bookId, "main", proposal.ProposalId, majorDirectionAuthorized: false));
        Assert.Equal(NovelErrorCodes.RequestConflict, flipped.Failure.Code);
    }

    [Fact]
    public async Task Proposal_IntentRecoveryAfterOutcomeWriteFailureReturnsTheOriginalReceipt()
    {
        // 真实 core + 故障注入：文档提交**真的成功**，但写申请回执那一次 AppendRecordsAsync 直接失败
        // （等价于“提交成功、回执未落盘”的崩溃窗口）。重启后同 request 再 Apply 必须走冻结意图、
        // 取回原 core receipt，并且不新增文档修订。
        var continuity = Continuity();
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-intent-recovery",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "意图恢复"));
        await continuity.ApproveRepairScopeAsync(
            "approve-intent-recovery", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        var faultStore = new BarrierStore(_fixture.Store);
        var proposals = new NovelRevisionProposalService(faultStore, () => continuity);
        var proposal = await proposals.DraftAsync(
            "draft-intent-recovery",
            Caller,
            new ProposalDraft(
                _bookId,
                "main",
                changeSet.Id,
                snapshot,
                new NovelReadSet([]),
                ["chapter-0001"],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "chapter-0001",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "意图恢复的修稿", Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [],
                DirectionImpact.None));

        faultStore.FailNextApplyOutcomeWrite = true;
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await proposals.ApplyAsync("apply-intent-recovery", Caller, _bookId, "main", proposal.ProposalId));
        Assert.True(faultStore.OutcomeFailureInjected);

        // 提交确实发生了：文档已推进一个修订，但回执记录不存在。
        var afterCrash = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        Assert.Equal(chapter.Revision + 1, afterCrash.Revision);
        Assert.Equal("意图恢复的修稿", afterCrash.Blocks.Single(b => b.BlockId == "body").Text);
        Assert.Null(await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.ProposalApply, "apply:apply-intent-recovery",
            _fixture.Scope, Caller.Actor));

        // 重启（新 service 实例）+ 期间作者收窄授权（真实提交，改动集记录修订前进）。
        // 冻结意图 + core 同 requestId 幂等：重放必须取回原 receipt，而不是被新授权拦住或重新提交。
        var narrowed = await continuity.ApproveRepairScopeAsync(
            "approve-after-crash", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: false,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));
        Assert.False(narrowed.AuthorizedRepairScope!.AllowsPriorChapters);

        var restarted = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var recovered = await restarted.ApplyAsync(
            "apply-intent-recovery", Caller, _bookId, "main", proposal.ProposalId);
        var committed = Assert.IsType<ProposalApplyOutcome.Committed>(recovered);
        Assert.True(committed.Receipt.Replayed); // core 同键重放，返回原回执
        var final = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        Assert.Equal(afterCrash.Revision, final.Revision);
        Assert.Equal(afterCrash.Blocks, final.Blocks);

        // 回执已落盘：再重放同一 request 仍然返回同一回执，不再提交。
        var replay = Assert.IsType<ProposalApplyOutcome.Committed>(
            await restarted.ApplyAsync("apply-intent-recovery", Caller, _bookId, "main", proposal.ProposalId));
        Assert.Equal(committed.Receipt.TransactionId, replay.Receipt.TransactionId);
    }

    [Fact]
    public async Task ApplyBarrier_NarrowingCommitsFirst_TheApplyTransactionMustNotWrite()
    {
        // 真实 core barrier：Apply 在事务里带“改动集记录修订”作为 fence；若作者在 Apply 提交前
        // 成功收窄（把改动集记录推进到下一修订），Apply 的整个事务必须回滚——文档一个字都不能改。
        var continuity = Continuity();
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        await _fixture.WriteChapterAsync(_bookId, "chapter-0002", "第二章", "第二章正文。", "write-barrier-ch2");

        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-barrier",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "barrier"));
        await continuity.ApproveRepairScopeAsync(
            "approve-barrier", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        var barrierStore = new BarrierStore(_fixture.Store);
        var proposals = new NovelRevisionProposalService(barrierStore, () => continuity);
        var proposal = await proposals.DraftAsync(
            "draft-barrier",
            Caller,
            new ProposalDraft(
                _bookId,
                "main",
                changeSet.Id,
                snapshot,
                new NovelReadSet([]),
                ["chapter-0001"],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "chapter-0001",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "barrier 修稿", Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [],
                DirectionImpact.None));

        // barrier：Apply 提交前，作者真实地收窄授权（另一个 core 事务，成功提交）。
        barrierStore.BeforeFenceCommit = async () =>
        {
            await continuity.ApproveRepairScopeAsync(
                "approve-barrier-narrow", Caller, _bookId, "main",
                new NovelRepairScopeApproval(
                    changeSet.Id, ["chapter-0002"],
                    AllowsPriorChapters: true,
                    ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));
        };

        var outcome = await proposals.ApplyAsync("apply-barrier", Caller, _bookId, "main", proposal.ProposalId);
        Assert.True(barrierStore.Fired);
        Assert.IsType<ProposalApplyOutcome.Conflict>(outcome);

        var unchanged = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        Assert.Equal(chapter.Revision, unchanged.Revision);
        Assert.Equal(chapter.Blocks, unchanged.Blocks);
    }

    [Fact]
    public async Task ConcurrentSameRequestApproval_ConvergesOnOnePersistedWinner()
    {
        var continuity = Continuity();
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-approve-race",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "并发批准"));
        var revision = await ChangeSetRevisionAsync(changeSet.Id);
        var approval = new NovelRepairScopeApproval(
            changeSet.Id, ["chapter-0001"], AllowsPriorChapters: true, ExpectedRevision: revision);

        var first = continuity.ApproveRepairScopeAsync("approve-race", Caller, _bookId, "main", approval);
        var second = continuity.ApproveRepairScopeAsync("approve-race", Caller, _bookId, "main", approval);
        var results = await Task.WhenAll(first.AsTask(), second.AsTask());

        // 两次都必须是同一个持久赢家的结果（同 ApprovedAt），且只写了一份授权。
        Assert.Equal(results[0].AuthorizedRepairScope!.ApprovedAt, results[1].AuthorizedRepairScope!.ApprovedAt);
        var stored = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.ChangeSet, changeSet.Id, _fixture.Scope, Caller.Actor);
        Assert.NotNull(stored);
    }

    [Fact]
    public async Task ConcurrentSameRequestApplyIntent_FreezesASingleCorePayload()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-apply-same-request",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "同请求并发应用"));
        await continuity.ApproveRepairScopeAsync(
            "approve-apply-same", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));
        var proposal = await proposals.DraftAsync(
            "draft-apply-same",
            Caller,
            new ProposalDraft(
                _bookId,
                "main",
                changeSet.Id,
                snapshot,
                new NovelReadSet([]),
                ["chapter-0001"],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "chapter-0001",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "同请求并发修稿", Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [],
                DirectionImpact.None));

        var first = proposals.ApplyAsync("apply-same", Caller, _bookId, "main", proposal.ProposalId);
        var second = proposals.ApplyAsync("apply-same", Caller, _bookId, "main", proposal.ProposalId);
        var outcomes = await Task.WhenAll(first.AsTask(), second.AsTask());

        // 两次都拿到同一个已提交回执（或其一为同回执重放），文档只推进一个修订。
        var committed = outcomes.OfType<ProposalApplyOutcome.Committed>().ToList();
        Assert.NotEmpty(committed);
        Assert.Single(committed.Select(o => o.Receipt.TransactionId).Distinct());
        var final = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        Assert.Equal(chapter.Revision + 1, final.Revision);
    }

    [Fact]
    public async Task ApplySameRequest_DifferentDirectionFlag_OnlyOneIdentityWins()
    {
        // 真实 core barrier：同 requestId 下，“false 走 GateRequired”与“true 直接提交”并发竞争；
        // 只能有一份输入身份被承认，失败者 request-conflict 且不得产生额外写稿。
        var continuity = Continuity();
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;

        _model.Reply(JsonSerializer.Serialize(new object[]
        {
            new
            {
                documentId = "chapter-0001",
                kind = "verifiable-conflict",
                severity = "major",
                explanation = "与已提交设定冲突",
                evidence = new[] { new { documentId = "chapter-0001", blockId = "body", quote = "沈砚在雪夜收尸" } },
            },
        }));
        var review = new NovelReviewService(
            _fixture.Store, () => _model, () => NovelModelStatus.AvailableOn("t", "r"));
        var report = await review.ReviewAsync(
            "review-dir-race", Caller, new ReviewRequest(snapshot, ["chapter-0001"], [], ReviewCheckKinds.Default, 1));
        var finding = report.Findings.Single();

        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-dir-race",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "方向竞争"));
        await continuity.ApproveRepairScopeAsync(
            "approve-dir-race", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var proposal = await proposals.DraftAsync(
            "draft-dir-race",
            Caller,
            new ProposalDraft(
                _bookId,
                "main",
                changeSet.Id,
                snapshot,
                new NovelReadSet([]),
                ["chapter-0001"],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "chapter-0001",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "方向竞争修稿", Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [finding.Id],
                DirectionImpact.None));

        // 两个并发请求：同 requestId，但一个不带关卡授权（应 GateRequired），一个带（应提交）。
        var gated = Task.Run(async () =>
        {
            try
            {
                return (object)await proposals.ApplyAsync(
                    "apply-dir-race", Caller, _bookId, "main", proposal.ProposalId);
            }
            catch (NovelException ex)
            {
                return ex.Failure.Code;
            }
        });
        var authorized = Task.Run(async () =>
        {
            try
            {
                return (object)await proposals.ApplyAsync(
                    "apply-dir-race", Caller, _bookId, "main", proposal.ProposalId, majorDirectionAuthorized: true);
            }
            catch (NovelException ex)
            {
                return ex.Failure.Code;
            }
        });
        var results = await Task.WhenAll(gated, authorized);

        // 恰有一条输入身份被承认：另一条必须是 request-conflict（不能返回对方的回执）。
        Assert.Contains(NovelErrorCodes.RequestConflict, results.OfType<string>());
        var winner = results.OfType<ProposalApplyOutcome>().Single();

        var final = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        switch (winner)
        {
            case ProposalApplyOutcome.Committed committed:
                // 授权身份赢了：只写一次稿。
                Assert.Equal(chapter.Revision + 1, final.Revision);
                Assert.NotNull(committed.Receipt);
                break;
            case ProposalApplyOutcome.GateRequired:
                // 关卡身份赢了：完全不写稿。
                Assert.Equal(chapter.Revision, final.Revision);
                break;
            default:
                Assert.Fail($"unexpected winner: {winner}");
                break;
        }
    }

    [Fact]
    public async Task ApplySameRequest_DifferentProposal_IsRejectedAsConflict()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapter = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-two-proposals",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "两个提案"));
        await continuity.ApproveRepairScopeAsync(
            "approve-two-proposals", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                changeSet.Id, ["chapter-0001"],
                AllowsPriorChapters: true,
                ExpectedRevision: await ChangeSetRevisionAsync(changeSet.Id)));

        ProposalDraft DraftFor(string text) => new(
            _bookId,
            "main",
            changeSet.Id,
            snapshot,
            new NovelReadSet([]),
            ["chapter-0001"],
            [
                new NovelChange(
                    NovelChangeKind.PatchBlocks,
                    "chapter-0001",
                    ExpectedRevision: chapter.Revision,
                    BlockPatches:
                    [
                        new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, text, Ownership: NovelBlockOwnership.AiManaged),
                    ]),
            ],
            [],
            DirectionImpact.None);

        var first = await proposals.DraftAsync("draft-two-1", Caller, DraftFor("提案一"));
        var second = await proposals.DraftAsync("draft-two-2", Caller, DraftFor("提案二"));

        var applied = Assert.IsType<ProposalApplyOutcome.Committed>(
            await proposals.ApplyAsync("apply-two", Caller, _bookId, "main", first.ProposalId));

        // 同 requestId 换提案：request-conflict，且不会再用提案二写一次稿。
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.ApplyAsync("apply-two", Caller, _bookId, "main", second.ProposalId));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
        var final = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author))!;
        Assert.Equal(applied.Receipt.DocumentRevisions["chapter-0001"], final.Revision);
        Assert.Equal("提案一", final.Blocks.Single(b => b.BlockId == "body").Text);
    }

    [Fact]
    public async Task Impact_ExplicitAnalysisUpgradesTheAutomaticLedgerInsteadOfDuplicating()
    {
        var continuity = Continuity();
        var aggregator = Aggregator(continuity);
        // 再写一份人物设定：自动账里它会先落成 Unscanned（显式分析后才升级）。
        await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "impact-setting",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(_bookId, "main", ["character-shen"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "character-shen",
                        NovelDocumentKind.Character,
                        "沈砚",
                        InitialBlocks: [new NovelBlock("profile", "沈砚：卧底。", NovelBlockOwnership.Author)]),
                ]),
            _fixture.Scope,
            _fixture.Author);

        // 作者改正文（真的改掉块内容，否则 ChangedBlockIds 为空、账里就没有来源）：
        // 自动聚合会先按真实 core outbox 的 transactionId 建一份确定性账。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "沈砚在雪夜收尸，改了一句。", "impact-seed");
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);

        var outbox = await _fixture.Store.ReadOutboxAsync(
            new NovelOutboxQuery(_bookId, "main", AfterSequence: 0, Max: 256), _fixture.Scope, Caller.Actor);
        var editedEvent = outbox.Last(evt =>
            evt.Kind == NovelOutboxEventKind.DocumentCommitted
            && evt.Document is { DocumentId: "chapter-0001", PreviousRevision: not null });
        var transactionId = editedEvent.TransactionId;
        var editedChanges = outbox
            .Where(evt => string.Equals(evt.TransactionId, transactionId, StringComparison.Ordinal)
                && evt.Kind == NovelOutboxEventKind.DocumentCommitted
                && evt.Document is not null)
            .Select(evt => new NovelChangedDocument(
                evt.Document!.DocumentId,
                evt.Document.PreviousRevision,
                evt.Document.Revision,
                evt.Document.ContentHash,
                evt.Document.ChangedBlockIds))
            .ToList();
        var expectedId = NovelContinuityService.ChangeSetIdForTransaction(_bookId, "main", transactionId);

        var autoLedger = (await continuity.GetOutstandingAsync(Caller, _bookId, "main"))
            .Single(changeSet => changeSet.Id == expectedId);
        Assert.NotEmpty(autoLedger.ChangedSources);
        var autoItems = await continuity.GetItemsAsync(Caller, _bookId, "main", autoLedger.Id);
        Assert.Contains(autoItems, item => item.State == ImpactState.Unscanned);

        // 显式分析同一事务：必须复用同一份账（升级），不新建。
        _model.Reply(JsonSerializer.Serialize(new object[]
        {
            new { documentId = "chapter-0001", blockId = "body", reason = "设定改动影响该章" },
        }));
        var analyzed = await continuity.AnalyzeImpactAsync(
            "impact-explicit",
            Caller,
            new ImpactAnalysisRequest(_bookId, "main", transactionId, editedChanges, "显式影响分析"));

        Assert.Equal(expectedId, analyzed.Id);
        var ledgerRecords = (await continuity.GetOutstandingAsync(Caller, _bookId, "main"))
            .Where(changeSet => changeSet.Id == expectedId)
            .ToList();
        Assert.Single(ledgerRecords); // 同一事务只有一份账
        var upgraded = await continuity.GetItemsAsync(Caller, _bookId, "main", expectedId);
        Assert.DoesNotContain(upgraded, item => item.State == ImpactState.Unscanned);
        Assert.Contains(upgraded, item =>
            item.TargetDocumentId == "chapter-0001"
            && item.DependencyKind == DependencyKind.Exact
            && item.State == ImpactState.NeedsEdit);
        Assert.Single(_model.Calls);

        // 同事务 + 新 requestId：账里仍有 Uncovered 缺口 + 模型可用 ⇒ 允许**显式新一轮扫描**（不是静默假装完成）。
        _model.Reply("[]");
        var again = await continuity.AnalyzeImpactAsync(
            "impact-explicit-2",
            Caller,
            new ImpactAnalysisRequest(_bookId, "main", transactionId, editedChanges, "第二次显式影响分析"));
        Assert.Equal(expectedId, again.Id);
        Assert.Equal(2, _model.Calls.Count); // 第二轮确实又调了一次模型（缺口仍在）
        var afterRescan = await continuity.GetItemsAsync(Caller, _bookId, "main", expectedId);
        // 作者已决定/已修订的项不受重扫影响。
        Assert.Contains(afterRescan, item =>
            item.TargetDocumentId == "chapter-0001" && item.State == ImpactState.NeedsEdit);

        // 作者把剩余 Uncovered 项豁免后：再给一个新 requestId 也不再重扫（无缺口可扫）。
        var uncoveredItem = afterRescan.First(item => item.State == ImpactState.Uncovered);
        await continuity.WaiveAsync("waive-rescan", Caller, _bookId, "main", uncoveredItem.Id, "作者接受未覆盖",
            await _fixture.TargetRevisionAsync(_bookId, uncoveredItem));
        var settled = await continuity.AnalyzeImpactAsync(
            "impact-explicit-3",
            Caller,
            new ImpactAnalysisRequest(_bookId, "main", transactionId, editedChanges, "第三次显式影响分析"));
        Assert.Equal(expectedId, settled.Id);
        Assert.Equal(2, _model.Calls.Count); // 没有可重扫缺口 ⇒ 不调模型
        var finalItems = await continuity.GetItemsAsync(Caller, _bookId, "main", expectedId);
        Assert.Contains(finalItems, item =>
            item.Id == uncoveredItem.Id && item.State == ImpactState.Waived);
        await aggregator.DisposeAsync();
    }

    [Fact]
    public async Task Impact_SameRequestIdDifferentPayloadConflictsEvenWhenTheLedgerExists()
    {
        // 模型不可用：这条路径以前会“账已存在就直接返回”，同 requestId 换载荷被伪幂等吞掉。
        var continuity = Continuity(available: false);
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "第一次意图");
        var first = await continuity.AnalyzeImpactAsync("impact-idem", Caller, request);
        Assert.Equal(NovelContinuityService.ChangeSetIdForTransaction(_bookId, "main", request.TransactionId), first.Id);

        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AnalyzeImpactAsync(
                "impact-idem", Caller, request with { UserIntent = "换了意图" }));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);

        // 同载荷重放：返回同一份账（幂等）。
        var replay = await continuity.AnalyzeImpactAsync("impact-idem", Caller, request);
        Assert.Equal(first.Id, replay.Id);
    }

    [Fact]
    public async Task Impact_DifferentRequestIdSameTransactionReusesTheAnalyzedLedger()
    {
        var continuity = Continuity();
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "共享事务");
        _model.Reply("[]");
        var first = await continuity.AnalyzeImpactAsync("impact-a", Caller, request);
        Assert.Single(_model.Calls);

        // 另一个 requestId、同一事务、同载荷：复用已分析的账，不重复调用模型。
        var second = await continuity.AnalyzeImpactAsync("impact-b", Caller, request);
        Assert.Equal(first.Id, second.Id);
        Assert.Single(_model.Calls);
        Assert.Single(
            await continuity.GetOutstandingAsync(Caller, _bookId, "main"),
            changeSet => changeSet.Id == first.Id);
    }

    [Fact]
    public async Task AutoAggregation_DoesNotDuplicateAnAlreadyAnalyzedTransaction()
    {
        var continuity = Continuity();
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "先显式后自动");
        _model.Reply("[]");
        var analyzed = await continuity.AnalyzeImpactAsync("impact-first", Caller, request);

        // 自动聚合稍后消费同一事务：不得再建一份账，但必须推进水位。
        var aggregated = await continuity.AggregateDeterministicAsync(
            "auto:tx-auto-explicit", Caller, request, consumedOutboxSequence: 7);
        Assert.Equal(analyzed.Id, aggregated.Id);
        Assert.Single(
            await continuity.GetOutstandingAsync(Caller, _bookId, "main"),
            changeSet => changeSet.Id == analyzed.Id);
        var watermark = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.Watermark,
            NovelContinuityService.WatermarkRecordId(_bookId, "main"), _fixture.Scope, Caller.Actor);
        Assert.NotNull(watermark);
    }

    [Fact]
    public async Task Impact_FabricatedTransactionOrMismatchedChangesAreRejected()
    {
        var continuity = Continuity();
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "伪造事务");

        // 1) 任意 tx 字符串（不在 outbox 里）不能建账。
        var fabricated = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AnalyzeImpactAsync(
                "impact-fake-tx",
                Caller,
                request with { TransactionId = "tx-made-up" }));
        Assert.Equal(NovelErrorCodes.NotFound, fabricated.Failure.Code);

        // 2) 同事务但改了 changes（换 revision/hash/块）不能复用/伪造。
        var tampered = request with
        {
            Changes = [request.Changes[0] with { Revision = request.Changes[0].Revision + 5 }],
        };
        var mismatch = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AnalyzeImpactAsync("impact-tampered", Caller, tampered));
        Assert.Contains(
            mismatch.Failure.Code,
            new[] { NovelErrorCodes.RequestConflict, NovelErrorCodes.SourceUnresolved });

        // 篡改过的请求没有留下任何账。
        Assert.DoesNotContain(
            await continuity.GetOutstandingAsync(Caller, _bookId, "main"),
            changeSet => changeSet.Id == NovelContinuityService.ChangeSetIdForTransaction(
                _bookId, "main", request.TransactionId));
    }

    [Fact]
    public async Task Impact_SuccessfulAnalysisReplaysWithoutCallingTheModelAgain()
    {
        var continuity = Continuity();
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "重放不重调");
        _model.Reply("[]");
        var first = await continuity.AnalyzeImpactAsync("impact-replay", Caller, request);
        Assert.Single(_model.Calls);

        // 同一 requestId 重放：Done claim 与结果同事务落盘 ⇒ 直接返回原账，不再调模型。
        var replay = await continuity.AnalyzeImpactAsync("impact-replay", Caller, request);
        Assert.Equal(first.Id, replay.Id);
        Assert.Single(_model.Calls);
    }

    [Fact]
    public async Task Impact_AtomicBatchFailureLeavesNoHalfLedgerAndNewRequestCanRetry()
    {
        var faultStore = new BarrierStore(_fixture.Store);
        var continuity = new NovelContinuityService(
            faultStore,
            () => _model,
            () => NovelModelStatus.AvailableOn("t", "r"));
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "原子批次故障");
        _model.Reply("[]");

        faultStore.FailNextAnalysisBatch = true;
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await continuity.AnalyzeImpactAsync("impact-atomic", Caller, request));
        Assert.True(faultStore.AnalysisBatchFailureInjected);

        // 账与 Done 同事务：失败 ⇒ 既没有半账，也没有“账成功但 Done 缺失”。
        Assert.DoesNotContain(
            await continuity.GetOutstandingAsync(Caller, _bookId, "main"),
            changeSet => changeSet.Id == NovelContinuityService.ChangeSetIdForTransaction(
                _bookId, "main", request.TransactionId));

        // 同 requestId：上一个 inflight claim 未释放 ⇒ busy（可换新 requestId 重试）。
        _model.Reply("[]");
        var busy = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AnalyzeImpactAsync("impact-atomic", Caller, request));
        Assert.Equal(NovelErrorCodes.Busy, busy.Failure.Code);

        var retried = await continuity.AnalyzeImpactAsync(
            "impact-atomic-2", Caller, request);
        Assert.Equal(
            NovelContinuityService.ChangeSetIdForTransaction(_bookId, "main", request.TransactionId),
            retried.Id);
    }

    [Fact]
    public async Task Impact_RepeatedNewRequestsOnASettledLedgerAllSucceedWithoutModelCalls()
    {
        var continuity = Continuity();
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "第一次分析");
        _model.Reply("[]");
        var first = await continuity.AnalyzeImpactAsync("impact-settle-1", Caller, request);
        var ledgerId = first.Id;
        Assert.Single(_model.Calls);

        // 把剩余 Uncovered 项豁免：账已分析且**没有可重扫缺口**。
        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", ledgerId);
        foreach (var item in items.Where(item => item.State == ImpactState.Uncovered))
        {
            await continuity.WaiveAsync($"waive-{item.Id}", Caller, _bookId, "main", item.Id, "作者接受",
                await _fixture.TargetRevisionAsync(_bookId, item));
        }

        // 两个**不同**的新 requestId 依次复用同一份已分析账：都必须成功，且不再调用模型。
        var second = await continuity.AnalyzeImpactAsync(
            "impact-settle-2", Caller, request with { UserIntent = "第二次请求" });
        var third = await continuity.AnalyzeImpactAsync(
            "impact-settle-3", Caller, request with { UserIntent = "第三次请求" });
        Assert.Equal(ledgerId, second.Id);
        Assert.Equal(ledgerId, third.Id);
        Assert.Single(_model.Calls);

        // 各自的异载荷重放仍必须被拒。
        var secondConflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AnalyzeImpactAsync(
                "impact-settle-2", Caller, request with { UserIntent = "第二次请求（改载荷）" }));
        Assert.Equal(NovelErrorCodes.RequestConflict, secondConflict.Failure.Code);
        var thirdConflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AnalyzeImpactAsync(
                "impact-settle-3", Caller, request with { UserIntent = "第三次请求（改载荷）" }));
        Assert.Equal(NovelErrorCodes.RequestConflict, thirdConflict.Failure.Code);

        // 账项状态没被复用路径改写。
        var after = await continuity.GetItemsAsync(Caller, _bookId, "main", ledgerId);
        Assert.DoesNotContain(after, item => item.State == ImpactState.Uncovered);
    }

    [Fact]
    public async Task Impact_TransactionWhoseDocumentsSpanOutboxPagesStillValidatesCompletely()
    {
        // 先补出第二章，再让一笔事务同时改两章：core outbox 会有两条 DocumentCommitted。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0002", "第二章", "第二章初稿。", "seed-2");
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var chapterOne = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author);
        var chapterTwo = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0002"), _fixture.Scope, _fixture.Author);
        var commit = await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "impact-cross-page-tx",
                new NovelReadSet(
                    [
                        new NovelDocumentRef("chapter-0001", chapterOne!.Revision),
                        new NovelDocumentRef("chapter-0002", chapterTwo!.Revision),
                    ],
                    Complete: true),
                new NovelWriteScope(
                    _bookId, "main", ["chapter-0001", "chapter-0002"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        DocumentId: "chapter-0001",
                        ExpectedRevision: chapterOne.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "第一章：跨页事务改了一句。"),
                        ]),
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        DocumentId: "chapter-0002",
                        ExpectedRevision: chapterTwo.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "第二章：跨页事务也改了一句。"),
                        ]),
                ]),
            _fixture.Scope,
            _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, commit.Status);
        Assert.NotNull(snapshot);

        var transactionId = commit.Receipt!.TransactionId;
        var changes = commit.Receipt.ChangedDocuments
            .Select(document => new NovelChangedDocument(
                document.DocumentId,
                document.PreviousRevision,
                document.Revision,
                document.ContentHash,
                document.ChangedBlockIds))
            .ToList();
        Assert.Equal(2, changes.Count);

        // 让该事务的第一条 DocumentCommitted 正好落在第一页页末：第二条只能在第二页读到。
        var realOutbox = await _fixture.Store.ReadOutboxAsync(
            new NovelOutboxQuery(_bookId, "main", AfterSequence: 0, Max: 512), _fixture.Scope, _fixture.Author);
        var firstMatch = realOutbox.First(evt =>
            string.Equals(evt.TransactionId, transactionId, StringComparison.Ordinal)
            && evt.Kind == NovelOutboxEventKind.DocumentCommitted);
        const int PageSize = 512;
        var padding = PageSize - firstMatch.Sequence;
        Assert.True(padding > 0);

        var pagedStore = new BarrierStore(_fixture.Store) { OutboxVirtualPadding = padding };
        var continuity = new NovelContinuityService(
            pagedStore,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "continuity"));
        _model.Reply("[]");

        // 旧规则（本页命中即停）会只拿到第一页的那一条 change ⇒ 误报 request-conflict 拒掉合法分析。
        var analyzed = await continuity.AnalyzeImpactAsync(
            "impact-cross-page",
            Caller,
            new ImpactAnalysisRequest(_bookId, "main", transactionId, changes, "跨页事务影响分析"));

        Assert.Equal(
            NovelContinuityService.ChangeSetIdForTransaction(_bookId, "main", transactionId),
            analyzed.Id);
        Assert.Equal(2, analyzed.ChangedSources.Count);
        Assert.Equal(
            ["chapter-0001", "chapter-0002"],
            analyzed.ChangedSources.Select(source => source.DocumentId).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Impact_TransactionBehindManyOutboxPagesIsStillFoundInsteadOfReportedMissing()
    {
        // 较早的事务（前面已积累大量 outbox 事件）不能被“页数上限”判成不存在。
        var chapter = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author);
        var commit = await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "impact-deep-tx",
                new NovelReadSet([new NovelDocumentRef("chapter-0001", chapter!.Revision)], Complete: true),
                new NovelWriteScope(_bookId, "main", ["chapter-0001"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        DocumentId: "chapter-0001",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "第一章：被很多后续事件埋住的改动。"),
                        ]),
                ]),
            _fixture.Scope,
            _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, commit.Status);
        var transactionId = commit.Receipt!.TransactionId;
        var changes = commit.Receipt.ChangedDocuments
            .Select(document => new NovelChangedDocument(
                document.DocumentId,
                document.PreviousRevision,
                document.Revision,
                document.ContentHash,
                document.ChangedBlockIds))
            .ToList();

        // 102 页以上的填充：旧规则（page < 100）会在这里停止并误报 NotFound。
        var padding = 102L * 512L;
        var pagedStore = new BarrierStore(_fixture.Store) { OutboxVirtualPadding = padding };
        var continuity = new NovelContinuityService(
            pagedStore,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "continuity"));
        _model.Reply("[]");

        var analyzed = await continuity.AnalyzeImpactAsync(
            "impact-deep",
            Caller,
            new ImpactAnalysisRequest(_bookId, "main", transactionId, changes, "被埋住的旧事务"));

        Assert.Equal(
            NovelContinuityService.ChangeSetIdForTransaction(_bookId, "main", transactionId),
            analyzed.Id);
        Assert.Contains(analyzed.ChangedSources, source => source.DocumentId == "chapter-0001");
    }
}

/// <summary>草稿构造 helper（同一基底、不同正文载荷）。</summary>
internal sealed class NovelDraftFor(NovelSnapshot snapshot, string changeSetId)
{
    public ProposalDraft Payload(string text)
        => new(
            snapshot.BookId,
            snapshot.BranchId,
            changeSetId,
            snapshot,
            new NovelReadSet([new NovelDocumentRef("chapter-0001", snapshot.DocumentRevisions["chapter-0001"])]),
            ["chapter-0001"],
            [
                new NovelChange(
                    NovelChangeKind.PatchBlocks,
                    DocumentId: "chapter-0001",
                    ExpectedRevision: snapshot.DocumentRevisions["chapter-0001"],
                    BlockPatches:
                    [
                        new NovelBlockPatch(
                            "body",
                            NovelBlockPatchKind.Upsert,
                            text,
                            Ownership: NovelBlockOwnership.AiManaged),
                    ]),
            ],
            [],
            DirectionImpact.None);
}