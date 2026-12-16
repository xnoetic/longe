using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// #1050 步骤 3：取代（supersede）与同源冲突的真实语义。
/// </summary>
/// <remarks>
/// 取代只归作者：作者显式声明，或作者再次修改同一来源文档时自动取代旧的未清意图；Agent 带 supersedes
/// 一律 Forbidden，Agent 的修改不会取代任何人。取代不丢账（旧账转 Superseded 留历史、未清目标并入新账），
/// 迟到的扫描结果只记历史。两个未清改动集改了同一来源且没有作者取代关系时，引用该来源的账项转 Conflict：
/// 不出修稿计划、不能靠验证清账、导出保持阻塞，只能由作者选定赢家（取代）或豁免解决。
/// </remarks>
public sealed class NovelSupersedeTests : IAsyncLifetime
{
    private ReviewFixture _fixture = null!;
    private string _bookId = string.Empty;

    private NovelCaller Caller => _fixture.Caller;

    private NovelCaller Agent => _fixture.AgentCaller;

    /// <summary>作者提交者（core outbox 里的已验证身份）。</summary>
    private string AuthorCommitter => _fixture.Author.Id;

    /// <summary>Agent 提交者。</summary>
    private string AgentCommitter => _fixture.Agent.Id;

    public async Task InitializeAsync()
    {
        _fixture = await ReviewFixture.CreateAsync();
        _bookId = await _fixture.SeedBookAsync();
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private NovelContinuityService Continuity()
        => new(_fixture.Store, () => null, () => NovelModelStatus.Unavailable("no-model"));

    private async Task<NovelContinuityService.ChangeSetBody> BodyAsync(string changeSetId)
        => BatchJson2.FromJson<NovelContinuityService.ChangeSetBody>(
            (await _fixture.Store.GetRecordAsync(
                _bookId, "main", NovelReviewRecordKinds.ChangeSet, changeSetId,
                _fixture.Scope, _fixture.Author))!.BodyJson)!;

    private async Task<int> RecordCountAsync(string kind, string? recordId = null)
        => (await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", kind), _fixture.Scope, _fixture.Author))
        .Count(record => recordId is null || record.RecordId == recordId);

    private async Task<ChangeSet> AggregateAsync(
        NovelContinuityService continuity, string requestId, NovelCaller caller, string documentId,
        string intent, string committer)
        => await continuity.AggregateDeterministicAsync(
            requestId, caller, await _fixture.ImpactRequestAsync(_bookId, documentId, intent),
            consumedOutboxSequence: null, committedBy: [committer]);

    /// <summary>作者显式带 supersedes 的请求：Agent 一律被拒，而且不落任何记录。</summary>
    [Fact]
    public async Task AgentSupersedes_IsForbiddenAndWritesNothing()
    {
        var continuity = Continuity();
        var request = (await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "agent intent"))
            with
        { Supersedes = "changeset-from-author" };

        var analyzeFailure = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AnalyzeImpactAsync("agent-supersede-analyze", Agent, request));
        Assert.Equal(NovelErrorCodes.Forbidden, analyzeFailure.Failure.Code);
        var aggregateFailure = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.AggregateDeterministicAsync("agent-supersede-aggregate", Agent, request));
        Assert.Equal(NovelErrorCodes.Forbidden, aggregateFailure.Failure.Code);

        // 拒绝发生在任何写入之前：没有账、没有 claim、没有取代意图记录。
        Assert.Equal(0, await RecordCountAsync(NovelReviewRecordKinds.ChangeSet));
        Assert.Equal(0, await RecordCountAsync(NovelReviewRecordKinds.AnalysisClaim));
        Assert.Equal(0, await RecordCountAsync(NovelReviewRecordKinds.SupersedeIntent));
        Assert.Empty(await continuity.GetOutstandingAsync(Caller, _bookId, "main"));
    }

    /// <summary>作者再次修改同一来源文档 ⇒ 自动取代旧账：历史保留、欠账不丢、未清清单只剩新账。</summary>
    [Fact]
    public async Task AuthorReEdit_SupersedesPreviousIntentWithoutLosingDebt()
    {
        var continuity = Continuity();

        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "第二稿。", "edit-a");
        var first = await AggregateAsync(continuity, "agg-a", Caller, "chapter-0001", "intent-a", AuthorCommitter);

        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "第三稿。", "edit-b");
        var second = await AggregateAsync(continuity, "agg-b", Caller, "chapter-0001", "intent-b", AuthorCommitter);

        Assert.Equal(ChangeSetStatus.Open, second.Status);
        Assert.Equal([first.Id], second.SupersededChangeSetIds!);
        var supersededBody = await BodyAsync(first.Id);
        Assert.Equal(nameof(ChangeSetStatus.Superseded), supersededBody.Status);
        Assert.Equal(second.Id, supersededBody.SupersededBy);

        // 取代不丢账：旧账里每个未清目标都仍然出现在新账里（按新意图重新分析）。
        var oldItems = await continuity.GetItemsAsync(Caller, _bookId, "main", first.Id);
        var newItems = await continuity.GetItemsAsync(Caller, _bookId, "main", second.Id);
        Assert.NotEmpty(oldItems);
        Assert.All(
            oldItems.Where(item => item.State is not (ImpactState.Synchronized or ImpactState.Waived)),
            item => Assert.Contains(newItems, fresh => fresh.TargetDocumentId == item.TargetDocumentId));

        // 已取代的账不是未清账；同一事务重复聚合也不会让它复活。
        Assert.Equal(second.Id, Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Id);
        await AggregateAsync(continuity, "agg-b", Caller, "chapter-0001", "intent-b", AuthorCommitter);
        Assert.Equal(second.Id, Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Id);
        Assert.Equal(2, await RecordCountAsync(NovelReviewRecordKinds.ChangeSet));
    }

    /// <summary>旧账里新账快照覆盖不到的未清目标必须带进新账，而不是随旧账一起消失。</summary>
    [Fact]
    public async Task Supersede_CarriesDebtThatOnlyTheOldIntentKnew()
    {
        var continuity = Continuity();
        // 历史账：作者在 chapter-0001 上未清的意图，还欠着一篇新账快照里已经没有的目标。
        var legacy = BatchJson2.ToJson(new NovelContinuityService.ChangeSetBody(
            _bookId, "main", 0, 0,
            [new NovelSourceRef("chapter-0001", "body", 1)],
            "legacy intent", null, null, nameof(ChangeSetStatus.Open), null, null,
            Analyzed: true));
        var legacyItem = BatchJson2.ToJson(new NovelContinuityService.ImpactItemBody(
            "legacy-cs", "chapter-ghost",
            [new NovelSourceRef("chapter-0001", "body", 1)],
            nameof(DependencyKind.Exact), 1, nameof(ImpactState.NeedsEdit), "changed-source-exact", null, null));
        var appended = await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "seed-legacy",
                _bookId,
                "main",
                [
                    new NovelRecordChange(NovelReviewRecordKinds.ChangeSet, "legacy-cs", legacy, CreateOnly: true),
                    new NovelRecordChange(
                        NovelReviewRecordKinds.ImpactItem, "legacy-cs--chapter-ghost", legacyItem, CreateOnly: true),
                ]),
            _fixture.Scope,
            _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, appended.Status);

        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "改稿。", "edit-carry");
        var current = await AggregateAsync(continuity, "agg-carry", Caller, "chapter-0001", "carry intent", AuthorCommitter);

        Assert.Equal(["legacy-cs"], current.SupersededChangeSetIds!);
        Assert.Equal(nameof(ChangeSetStatus.Superseded), (await BodyAsync("legacy-cs")).Status);
        var carried = (await continuity.GetItemsAsync(Caller, _bookId, "main", current.Id))
            .Single(item => item.TargetDocumentId == "chapter-ghost");
        Assert.Equal(ImpactState.NeedsEdit, carried.State);
        Assert.Equal("superseded-carryover:legacy-cs", carried.Reason);
        Assert.Equal(current.Id, Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Id);
    }

    /// <summary>
    /// 被取代账里已确认的待修目标，在新账里本来只有“未扫描”占位：并入时必须接管占位
    /// （保留旧证据与待修状态）。否则取代会把欠账降级成占位，修稿计划里再也看不到它——
    /// 欠账名义上还在，实际上是“被取代丢掉了可执行的那一半”。
    /// </summary>
    [Fact]
    public async Task Supersede_CarriedDebtUpgradesPlaceholder()
    {
        var continuity = Continuity();
        // 目标文档 chapter-0002 仍在书里：新账会为它写一条“未扫描”占位。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0002", "第二章", "沈砚在城南等人。", "seed-chapter-2");
        // 历史账：作者在 chapter-0001 上的未清意图，已确认 chapter-0002 需要跟着改。
        var legacy = BatchJson2.ToJson(new NovelContinuityService.ChangeSetBody(
            _bookId, "main", 0, 0,
            [new NovelSourceRef("chapter-0001", "body", 1)],
            "legacy intent", null, null, nameof(ChangeSetStatus.Open), null, null,
            Analyzed: true));
        var legacyItem = BatchJson2.ToJson(new NovelContinuityService.ImpactItemBody(
            "legacy-cs", "chapter-0002",
            [new NovelSourceRef("chapter-0001", "body", 1)],
            nameof(DependencyKind.Exact), 1, nameof(ImpactState.NeedsEdit), "changed-source-exact", null, null));
        var appended = await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "seed-legacy-placeholder",
                _bookId,
                "main",
                [
                    new NovelRecordChange(NovelReviewRecordKinds.ChangeSet, "legacy-cs", legacy, CreateOnly: true),
                    new NovelRecordChange(
                        NovelReviewRecordKinds.ImpactItem, "legacy-cs--chapter-0002", legacyItem, CreateOnly: true),
                ]),
            _fixture.Scope,
            _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, appended.Status);

        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "改稿。", "edit-placeholder");
        var current = await AggregateAsync(
            continuity, "agg-placeholder", Caller, "chapter-0001", "carry intent", AuthorCommitter);

        Assert.Equal(["legacy-cs"], current.SupersededChangeSetIds!);
        var carried = (await continuity.GetItemsAsync(Caller, _bookId, "main", current.Id))
            .Single(item => item.TargetDocumentId == "chapter-0002");
        Assert.Equal(ImpactState.NeedsEdit, carried.State);
        Assert.Equal("superseded-carryover:legacy-cs", carried.Reason);

        // 接管必须对修稿计划可见：占位（Unscanned）不进修稿计划，接管后的待修才进。
        var plan = await continuity.PlanRepairAsync("plan-placeholder", Caller, _bookId, "main", current.Id);
        Assert.Contains(plan.NeedsEditItems, item => item.TargetDocumentId == "chapter-0002");
    }

    /// <summary>
    /// 账项指向根本不存在的改动集：读取必须显式失败（账本损坏），不能当成一条合法欠账继续判定；
    /// 但“改动集列表读到之后才追加的账项”不算损坏——单条记录复查仍读不到才算。
    /// </summary>
    [Fact]
    public async Task ImpactItemWithoutChangeSet_FailsClosedAsCorrupt()
    {
        var continuity = Continuity();
        const string orphan = """
            {
              "changeSetId": "cs-does-not-exist",
              "targetDocumentId": "chapter-0001",
              "evidenceSources": [{ "documentId": "chapter-0001", "revision": 1 }],
              "dependencyKind": "Exact",
              "baselineRevision": 1,
              "state": "NeedsEdit",
              "reason": "changed-source-exact",
              "repairProposalId": null,
              "verificationId": null
            }
            """;
        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "orphan-item",
                _bookId,
                "main",
                [
                    new NovelRecordChange(
                        NovelReviewRecordKinds.ImpactItem,
                        "cs-does-not-exist--chapter-0001",
                        orphan),
                ]),
            _fixture.Scope,
            new NovelActor(NovelActorKind.Human, _fixture.Scope.OwnerId));

        var error = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.GetOutstandingAsync(Caller, _bookId, "main"));
        Assert.Equal(NovelErrorCodes.Corrupt, error.Failure.Code);
        Assert.Contains("references missing change set", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 作者走路由裁决（<c>SupersedeAsync</c>）时，胜出账里只是“未扫描”占位的目标，也要由被取代账
    /// 已确认的待修状态接管——路由与自动取代在“取代不丢账”上必须是同一条规则。
    /// </summary>
    [Fact]
    public async Task RouteSupersede_UpgradesWinnerPlaceholder()
    {
        var continuity = Continuity();
        // 人物设定由 Agent 起草：不自动开账，只作为被影响的目标文档存在。
        await _fixture.CreateAiManagedDocumentAsync(_bookId, "character-shen", "沈砚", "沈砚：卧底。", "seed-agent-setting");
        await _fixture.WriteChapterAsync(_bookId, "chapter-0002", "第二章", "沈砚在城南等人。", "seed-chapter-2");

        // 胜出账：作者改第一章 → character-shen 只有“未扫描”占位。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "改稿一。", "edit-winner");
        var winner = await AggregateAsync(continuity, "agg-winner", Caller, "chapter-0001", "winner intent", AuthorCommitter);
        var winnerItems = await continuity.GetItemsAsync(Caller, _bookId, "main", winner.Id);
        Assert.Equal(ImpactState.Unscanned, winnerItems.Single(item => item.TargetDocumentId == "character-shen").State);

        // 被取代账：作者改人物设定 → 已确认 character-shen 需要改，chapter-0001 只是占位。
        await _fixture.AuthorPatchAsync(_bookId, "character-shen", "沈砚：护亲逃犯。", "edit-loser");
        var loser = await AggregateAsync(continuity, "agg-loser", Caller, "character-shen", "loser intent", AuthorCommitter);
        Assert.NotEqual(winner.Id, loser.Id);

        var superseded = await continuity.SupersedeAsync(
            "route-supersede", Caller, _bookId, "main", winner.Id, loser.Id, "以第一章那条为准");
        Assert.Equal([loser.Id], superseded.SupersededChangeSetIds!);

        var merged = (await continuity.GetItemsAsync(Caller, _bookId, "main", winner.Id))
            .Single(item => item.TargetDocumentId == "character-shen");
        Assert.Equal(ImpactState.NeedsEdit, merged.State);
        Assert.Equal($"superseded-carryover:{loser.Id}", merged.Reason);
        var plan = await continuity.PlanRepairAsync("plan-route", Caller, _bookId, "main", winner.Id);
        Assert.Contains(plan.NeedsEditItems, item => item.TargetDocumentId == "character-shen");
    }

    /// <summary>Agent 改了作者仍有未清意图的来源：同源冲突，不出计划、不能清账、导出阻塞。</summary>
    [Fact]
    public async Task AgentEditOnAuthorSource_CreatesConflictThatBlocksRepair()
    {
        var continuity = Continuity();
        await _fixture.CreateAiManagedDocumentAsync(_bookId, "setting-0001", "世界观", "旧设定。", "seed-setting");

        await _fixture.AuthorPatchAsync(_bookId, "setting-0001", "作者新设定。", "author-setting");
        var authorSet = await AggregateAsync(
            continuity, "agg-author", Caller, "setting-0001", "author intent", AuthorCommitter);

        // Agent 改同一来源：Agent 的修改不会取代作者意图（只有作者能取代）。
        await _fixture.AgentWriteAsync(_bookId, "setting-0001", "Agent 改的设定。", "agent-setting");
        var agentSet = await AggregateAsync(
            continuity, "agg-agent", Agent, "setting-0001", "agent intent", AgentCommitter);

        Assert.Equal(ChangeSetStatus.Open, agentSet.Status);
        Assert.Empty(agentSet.SupersededChangeSetIds!);
        var outstanding = await continuity.GetOutstandingAsync(Caller, _bookId, "main");
        Assert.Equal(2, outstanding.Count);
        Assert.All(outstanding, changeSet => Assert.NotEmpty(changeSet.ConflictingChangeSetIds!));

        // 引用冲突来源的账项：两边都是 Conflict，且不能靠验证清账。
        foreach (var changeSet in outstanding)
        {
            var conflicted = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
                .Single(item => item.TargetDocumentId == "setting-0001");
            Assert.Equal(ImpactState.Conflict, conflicted.State);
            Assert.Equal("conflict-source:setting-0001", conflicted.Reason);
            var planFailure = await Assert.ThrowsAsync<NovelException>(async () =>
                await continuity.PlanRepairAsync($"plan-{changeSet.Id}", Caller, _bookId, "main", changeSet.Id));
            Assert.Equal(NovelProductionErrorCodes.ContinuityConflict, planFailure.Failure.Code);
        }

        var item = (await continuity.GetItemsAsync(Caller, _bookId, "main", authorSet.Id))
            .Single(entry => entry.TargetDocumentId == "setting-0001");
        var verification = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.RecordVerificationAsync(
                "verify-conflict", Caller, _bookId, "main",
                new VerificationRecord("verification-1", item.Id, "setting-0001", 2, [], true)));
        Assert.Equal(NovelProductionErrorCodes.ContinuityConflict, verification.Failure.Code);
        Assert.Equal(ImpactState.Conflict, (await continuity.GetItemsAsync(Caller, _bookId, "main", authorSet.Id))
            .Single(entry => entry.TargetDocumentId == "setting-0001").State);
    }

    /// <summary>作者选定以哪个改动集为准 ⇒ 冲突解除、败方转历史、欠账并入胜方。</summary>
    [Fact]
    public async Task AuthorSupersede_ResolvesConflictAndUnblocksRepair()
    {
        var continuity = Continuity();
        await _fixture.CreateAiManagedDocumentAsync(_bookId, "setting-0001", "世界观", "旧设定。", "seed-setting-2");
        await _fixture.AuthorPatchAsync(_bookId, "setting-0001", "作者新设定。", "author-setting-2");
        var authorSet = await AggregateAsync(
            continuity, "agg-author-2", Caller, "setting-0001", "author intent", AuthorCommitter);
        await _fixture.AgentWriteAsync(_bookId, "setting-0001", "Agent 改的设定。", "agent-setting-2");
        var agentSet = await AggregateAsync(
            continuity, "agg-agent-2", Agent, "setting-0001", "agent intent", AgentCommitter);

        // Agent 不能自己裁决。
        var forbidden = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.SupersedeAsync(
                "sup-agent", Agent, _bookId, "main", agentSet.Id, authorSet.Id, "agent wins"));
        Assert.Equal(NovelErrorCodes.Forbidden, forbidden.Failure.Code);

        var resolved = await continuity.SupersedeAsync(
            "sup-author", Caller, _bookId, "main", authorSet.Id, agentSet.Id, "作者意图优先");
        Assert.Equal(authorSet.Id, resolved.Id);
        Assert.Contains(agentSet.Id, resolved.SupersededChangeSetIds!);
        var loser = await BodyAsync(agentSet.Id);
        Assert.Equal(nameof(ChangeSetStatus.Superseded), loser.Status);
        Assert.Equal(authorSet.Id, loser.SupersededBy);

        // 冲突标记解除：胜方账项回到需要修订，计划可以出了。
        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", authorSet.Id);
        Assert.DoesNotContain(items, item => item.State == ImpactState.Conflict);
        Assert.Equal("conflict-cleared:setting-0001", items.Single(
            item => item.TargetDocumentId == "setting-0001").Reason);
        Assert.Equal(authorSet.Id, Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Id);
        var plan = await continuity.PlanRepairAsync("plan-after-supersede", Caller, _bookId, "main", authorSet.Id);
        Assert.Contains(plan.NeedsEditItems, item => item.TargetDocumentId == "setting-0001");

        // requestId 幂等：同载荷重放返回同一结果，换载荷是 request-conflict。
        var replay = await continuity.SupersedeAsync(
            "sup-author", Caller, _bookId, "main", authorSet.Id, agentSet.Id, "作者意图优先");
        Assert.Equal(authorSet.Id, replay.Id);
        var reuse = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.SupersedeAsync(
                "sup-author", Caller, _bookId, "main", agentSet.Id, authorSet.Id, "换个载荷"));
        Assert.Equal(NovelErrorCodes.RequestConflict, reuse.Failure.Code);
    }

    /// <summary>豁免是作者的另一条出路：豁免冲突账项后计划恢复。</summary>
    [Fact]
    public async Task Waive_IsTheOtherEscapeFromConflict()
    {
        var continuity = Continuity();
        await _fixture.CreateAiManagedDocumentAsync(_bookId, "setting-0001", "世界观", "旧设定。", "seed-setting-3");
        await _fixture.AuthorPatchAsync(_bookId, "setting-0001", "作者新设定。", "author-setting-3");
        var authorSet = await AggregateAsync(
            continuity, "agg-author-3", Caller, "setting-0001", "author intent", AuthorCommitter);
        await _fixture.AgentWriteAsync(_bookId, "setting-0001", "Agent 改的设定。", "agent-setting-3");
        await AggregateAsync(continuity, "agg-agent-3", Agent, "setting-0001", "agent intent", AgentCommitter);

        var item = (await continuity.GetItemsAsync(Caller, _bookId, "main", authorSet.Id))
            .Single(entry => entry.TargetDocumentId == "setting-0001");
        var waived = await continuity.WaiveAsync("waive-conflict", Caller, _bookId, "main", item.Id, "作者接受该设定",
            await _fixture.TargetRevisionAsync(_bookId, item));
        Assert.Equal(ImpactState.Waived, waived.State);

        // 作者豁免这一侧后，本账不再被冲突挡住（对端仍算未清、导出照旧阻塞）。
        var plan = await continuity.PlanRepairAsync("plan-after-waive", Caller, _bookId, "main", authorSet.Id);
        Assert.DoesNotContain(plan.NeedsEditItems, entry => entry.TargetDocumentId == "setting-0001");
        Assert.DoesNotContain(plan.PatchReadyItems, entry => entry.TargetDocumentId == "setting-0001");
        Assert.Equal(2, (await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Count);
    }

    /// <summary>不同来源影响同一目标文档是合并而非冲突：两份账都保留、都不标冲突。</summary>
    [Fact]
    public async Task DifferentSources_AffectTheSameTargetWithoutConflict()
    {
        var continuity = Continuity();
        await _fixture.CreateAiManagedDocumentAsync(_bookId, "setting-0001", "世界观", "旧设定。", "seed-setting-4");

        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "改正文。", "source-a");
        var chapterSet = await AggregateAsync(
            continuity, "agg-source-a", Caller, "chapter-0001", "chapter intent", AuthorCommitter);
        await _fixture.AgentWriteAsync(_bookId, "setting-0001", "Agent 改设定。", "source-b");
        var settingSet = await AggregateAsync(
            continuity, "agg-source-b", Agent, "setting-0001", "setting intent", AgentCommitter);

        Assert.NotEqual(chapterSet.Id, settingSet.Id);
        var outstanding = await continuity.GetOutstandingAsync(Caller, _bookId, "main");
        Assert.Equal(2, outstanding.Count);
        Assert.All(outstanding, changeSet => Assert.Empty(changeSet.ConflictingChangeSetIds!));
        foreach (var changeSet in outstanding)
        {
            var items = await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id);
            Assert.DoesNotContain(items, item => item.State == ImpactState.Conflict);
            // 两份账都能出计划（合并而非相互阻塞）。
            await continuity.PlanRepairAsync($"plan-{changeSet.Id}", Caller, _bookId, "main", changeSet.Id);
        }
    }

    /// <summary>同一段历史换个分析顺序必须得到同样的结论（冲突与取代都不依赖落地先后）。</summary>
    [Fact]
    public async Task ConflictDetection_IsOrderIndependent()
    {
        var chronological = await ConflictShapeAsync(_fixture, _bookId, authorFirst: true);
        await using var other = await ReviewFixture.CreateAsync();
        var reordered = await ConflictShapeAsync(other, await other.SeedBookAsync(), authorFirst: false);
        Assert.Equal(chronological, reordered);
    }

    /// <summary>
    /// 建一段“作者先改、Agent 后改同一来源”的历史，按给定顺序分析两份账，返回可比较的账本形状：
    /// 同一段历史无论哪份账先落地，未清集合与冲突来源都必须一致。
    /// </summary>
    private static async Task<string> ConflictShapeAsync(
        ReviewFixture fixture, string bookId, bool authorFirst)
    {
        var continuity = new NovelContinuityService(
            fixture.Store, () => null, () => NovelModelStatus.Unavailable("no-model"));
        await fixture.CreateAiManagedDocumentAsync(bookId, "setting-0001", "世界观", "旧设定。", "order-seed");
        await fixture.AuthorPatchAsync(bookId, "setting-0001", "作者新设定。", "order-author");
        var authorRequest = await fixture.ImpactRequestAsync(bookId, "setting-0001", "author intent");
        await fixture.AgentWriteAsync(bookId, "setting-0001", "Agent 改的设定。", "order-agent");
        var agentRequest = await fixture.ImpactRequestAsync(bookId, "setting-0001", "agent intent");

        var author = () => continuity.AggregateDeterministicAsync(
            "order-author", fixture.Caller, authorRequest, null, [fixture.Author.Id]);
        var agent = () => continuity.AggregateDeterministicAsync(
            "order-agent", fixture.AgentCaller, agentRequest, null, [fixture.Agent.Id]);
        if (authorFirst)
        {
            await author();
            await agent();
        }
        else
        {
            await agent();
            await author();
        }

        var outstanding = await continuity.GetOutstandingAsync(fixture.Caller, bookId, "main");
        var lines = new List<string>();
        foreach (var changeSet in outstanding.OrderBy(entry => entry.Id, StringComparer.Ordinal))
        {
            var items = await continuity.GetItemsAsync(fixture.Caller, bookId, "main", changeSet.Id);
            lines.Add(
                $"{changeSet.Status}/peers={changeSet.ConflictingChangeSetIds!.Count}"
                + $"/superseded={changeSet.SupersededChangeSetIds!.Count}/"
                + string.Join(
                    ",",
                    items.OrderBy(item => item.TargetDocumentId, StringComparer.Ordinal)
                        .Select(item => $"{item.TargetDocumentId}={item.State}")));
        }

        return string.Join("|", lines);
    }

    /// <summary>迟到的分析结果只记历史：不重开欠账、不改动新账的账项。</summary>
    [Fact]
    public async Task LateAnalysisOfSupersededChangeSet_StaysHistory()
    {
        var continuity = Continuity();
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "第二稿。", "late-a");
        var lateRequest = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "late intent");
        var first = await continuity.AggregateDeterministicAsync(
            "agg-late-a", Caller, lateRequest, null, [AuthorCommitter]);

        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "第三稿。", "late-b");
        var second = await AggregateAsync(continuity, "agg-late-b", Caller, "chapter-0001", "new intent", AuthorCommitter);
        var before = await continuity.GetItemsAsync(Caller, _bookId, "main", second.Id);

        // 迟到的显式分析：账已是历史，只记历史，不产新账项、不动新账。
        var late = await continuity.AnalyzeImpactAsync("late-analyze", Caller, lateRequest);
        Assert.Equal(ChangeSetStatus.Superseded, late.Status);
        var afterItems = await continuity.GetItemsAsync(Caller, _bookId, "main", second.Id);
        Assert.Equal(
            before.Select(item => (item.Id, item.State)).OrderBy(entry => entry.Id),
            afterItems.Select(item => (item.Id, item.State)).OrderBy(entry => entry.Id));
        Assert.Equal(second.Id, Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Id);
        Assert.Equal(2, await RecordCountAsync(NovelReviewRecordKinds.ChangeSet));
    }
    private async Task<long> RevisionAsync(string changeSetId)
        => (await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.ChangeSet, changeSetId,
            _fixture.Scope, _fixture.Author))!.Revision;

    private static async Task<NovelContinuityService.ChangeSetBody> BodyAsync(
        ReviewFixture fixture, string bookId, string changeSetId)
        => BatchJson2.FromJson<NovelContinuityService.ChangeSetBody>(
            (await fixture.Store.GetRecordAsync(
                bookId, "main", NovelReviewRecordKinds.ChangeSet, changeSetId,
                fixture.Scope, fixture.Author))!.BodyJson)!;

    /// <summary>
    /// 同一来源上一旧一新两笔编辑，无论先分析哪一笔，账本都相同：新的作者编辑取代旧的；两笔非作者编辑合并成新的
    /// 那一份；非作者的新编辑压在作者仍未清的意图上则是同源冲突（只能由作者裁决）。修复前的规则只在“按时间顺序
    /// 分析”时才取代——先分析新的、再分析旧的，会把作者→作者、Agent 旧→作者新判成冲突；两笔 Agent 编辑无论顺序
    /// 都判成冲突，日常的连续修稿被卡住等作者裁决。
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task PairwiseRule_GivesTheSameLedgerInEitherAnalysisOrder(bool olderIsAuthor, bool newerIsAuthor)
    {
        var chronological = await PairShapeAsync(_fixture, _bookId, olderIsAuthor, newerIsAuthor, newestFirst: false);
        await using var other = await ReviewFixture.CreateAsync();
        var reordered = await PairShapeAsync(
            other, await other.SeedBookAsync(), olderIsAuthor, newerIsAuthor, newestFirst: true);
        Assert.Equal(chronological, reordered);

        var supersedes = newerIsAuthor || !olderIsAuthor;
        Assert.StartsWith(
            supersedes
                ? "older=Superseded(by newer)|newer=Open/peers=0"
                : "older=Open/peers=1|newer=Open/peers=1",
            chronological,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// 按时间顺序做出“旧、新两笔改同一份设定”的历史，再按给定顺序建账，返回与 id 无关、可比较的账本形状：
    /// 每份账的状态（被谁取代 / 冲突对端数）与它的全部账项状态。
    /// </summary>
    private static async Task<string> PairShapeAsync(
        ReviewFixture fixture, string bookId, bool olderIsAuthor, bool newerIsAuthor, bool newestFirst)
    {
        var continuity = new NovelContinuityService(
            fixture.Store, () => null, () => NovelModelStatus.Unavailable("no-model"));
        await fixture.CreateAiManagedDocumentAsync(bookId, "setting-0001", "世界观", "旧设定。", "pair-seed");

        Task Edit(bool author, string text, string requestId)
            => author
                ? fixture.AuthorPatchAsync(bookId, "setting-0001", text, requestId)
                : fixture.AgentWriteAsync(bookId, "setting-0001", text, requestId);

        await Edit(olderIsAuthor, "第一次改的设定。", "pair-older");
        var olderRequest = await fixture.ImpactRequestAsync(bookId, "setting-0001", "older");
        await Edit(newerIsAuthor, "第二次改的设定。", "pair-newer");
        var newerRequest = await fixture.ImpactRequestAsync(bookId, "setting-0001", "newer");

        async Task<ChangeSet> AggregateAs(bool author, ImpactAnalysisRequest request, string requestId)
            => await continuity.AggregateDeterministicAsync(
                requestId,
                author ? fixture.Caller : fixture.AgentCaller,
                request,
                null,
                [author ? fixture.Author.Id : fixture.Agent.Id]);

        ChangeSet older;
        ChangeSet newer;
        if (newestFirst)
        {
            newer = await AggregateAs(newerIsAuthor, newerRequest, "pair-agg-newer");
            older = await AggregateAs(olderIsAuthor, olderRequest, "pair-agg-older");
        }
        else
        {
            older = await AggregateAs(olderIsAuthor, olderRequest, "pair-agg-older");
            newer = await AggregateAs(newerIsAuthor, newerRequest, "pair-agg-newer");
        }

        var outstanding = await continuity.GetOutstandingAsync(fixture.Caller, bookId, "main");
        string Label(string? id)
            => id == older.Id ? "older" : id == newer.Id ? "newer" : id ?? "-";

        var summary = new List<string>();
        var detail = new List<string>();
        foreach (var (label, id) in new[] { ("older", older.Id), ("newer", newer.Id) })
        {
            var body = await BodyAsync(fixture, bookId, id);
            var view = outstanding.SingleOrDefault(changeSet => changeSet.Id == id);
            summary.Add(body.Status == nameof(ChangeSetStatus.Superseded)
                ? $"{label}=Superseded(by {Label(body.SupersededBy)})"
                : $"{label}={view?.Status.ToString() ?? body.Status}/peers={view?.ConflictingChangeSetIds?.Count ?? 0}");
            var items = await continuity.GetItemsAsync(fixture.Caller, bookId, "main", id);
            detail.Add(
                $"{label}:supersedes=[{string.Join(",", (body.SupersededChangeSetIds ?? []).Select(Label))}]:"
                + string.Join(
                    ",",
                    items.OrderBy(item => item.TargetDocumentId, StringComparer.Ordinal)
                        .Select(item => $"{item.TargetDocumentId}={item.State}")));
        }

        return string.Join("|", summary) + " || " + string.Join("|", detail);
    }

    /// <summary>
    /// 修稿是那份账自己的执行，不是新意图：在作者批准的范围内改到改动集**自己的来源**时，不能把那份账判成同源冲突
    /// （Agent 应用修稿），也不能自动取代掉它（作者应用修稿）。修复前前者让冲突挡住那份账的修稿计划，后者让它的授权与
    /// 提案全部失效。“这是修稿”来自 core outbox（同一事务写了那份账的修稿 fence），自动聚合与显式分析两条路径一致。
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RepairApplyOnOwnSource_NeitherConflictsWithNorSupersedesTheRepairedChangeSet(
        bool authorApplies, bool explicitAnalysis)
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        var aggregator = new NovelContinuityAggregator(continuity, _fixture.Maintenance, _fixture.Store);
        await _fixture.CreateAiManagedDocumentAsync(_bookId, "setting-0001", "世界观", "沈砚：卧底。", "repair-seed");
        await _fixture.AuthorPatchAsync(_bookId, "setting-0001", "沈砚：护亲逃犯。", "repair-author");
        await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);
        var repaired = Assert.Single(
            await continuity.GetOutstandingAsync(Caller, _bookId, "main"),
            changeSet => changeSet.ChangedSources.Any(source => source.DocumentId == "setting-0001"));

        // 作者把改动集自己的来源也列进修稿范围（面板允许勾选来源文档）。
        await continuity.ApproveRepairScopeAsync(
            "approve-own-source", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                repaired.Id, ["setting-0001"], AllowsPriorChapters: true,
                ExpectedRevision: await RevisionAsync(repaired.Id)));
        var setting = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "setting-0001"), _fixture.Scope, _fixture.Author))!;
        var applier = authorApplies ? Caller : Agent;
        var proposal = await proposals.DraftAsync(
            "draft-own-source", applier,
            new ProposalDraft(
                _bookId, "main", repaired.Id, await _fixture.SnapshotAsync(_bookId),
                new NovelReadSet([]), ["setting-0001"],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "setting-0001",
                        ExpectedRevision: setting.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(
                                setting.Blocks[0].BlockId, NovelBlockPatchKind.Upsert, "沈砚：护亲逃犯，旧组织仍在追他。",
                                Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [], DirectionImpact.None));
        Assert.IsType<ProposalApplyOutcome.Committed>(
            await proposals.ApplyAsync("apply-own-source", applier, _bookId, "main", proposal.ProposalId));

        ChangeSet followUp;
        if (explicitAnalysis)
        {
            followUp = await continuity.AnalyzeImpactAsync(
                "analyze-own-source", applier,
                await _fixture.ImpactRequestAsync(_bookId, "setting-0001", "修稿后续"));
        }
        else
        {
            await aggregator.AggregatePendingAsync(_fixture.Scope, _bookId, "main", CancellationToken.None);
            followUp = Assert.Single(
                await continuity.GetOutstandingAsync(Caller, _bookId, "main"),
                changeSet => changeSet.ChangedSources.Any(source =>
                    source.DocumentId == "setting-0001" && source.Revision == setting.Revision + 1));
        }

        await aggregator.DisposeAsync();
        var followUpBody = await BodyAsync(followUp.Id);
        Assert.Equal([repaired.Id], followUpBody.RepairOf!);
        Assert.Equal(authorApplies, followUpBody.AuthorEdit);
        Assert.Equal(nameof(ChangeSetStatus.Open), followUpBody.Status);

        // 被修的账仍然生效（没被取代），两份账之间也没有冲突；它的修稿计划照常可出。
        var repairedBody = await BodyAsync(repaired.Id);
        Assert.Equal(nameof(ChangeSetStatus.Open), repairedBody.Status);
        Assert.Null(repairedBody.SupersededBy);
        var outstanding = await continuity.GetOutstandingAsync(Caller, _bookId, "main");
        Assert.Contains(outstanding, changeSet => changeSet.Id == repaired.Id);
        Assert.Contains(outstanding, changeSet => changeSet.Id == followUp.Id);
        Assert.All(outstanding, changeSet => Assert.Empty(changeSet.ConflictingChangeSetIds!));
        await continuity.PlanRepairAsync("plan-own-source", Caller, _bookId, "main", repaired.Id);
    }

    /// <summary>
    /// 被取代的账是只读历史：它的欠账已并入取代者，在它上面批准修稿、出计划、验证、延期、豁免、登记或应用修稿提案
    /// 一律 <c>novel/invalid-state</c>，账本与正文都不变。修复前这些入口都还能写——第二份账可以绕开取代者修稿、清账。
    /// </summary>
    [Fact]
    public async Task SupersededChangeSet_IsReadOnlyHistory()
    {
        var continuity = Continuity();
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => continuity);
        await _fixture.CreateAiManagedDocumentAsync(_bookId, "setting-0001", "世界观", "旧设定。", "history-seed");
        await _fixture.AuthorPatchAsync(_bookId, "setting-0001", "作者第一次改。", "history-first");
        var first = await AggregateAsync(
            continuity, "agg-history-first", Caller, "setting-0001", "first intent", AuthorCommitter);

        // 旧账上作者批准过修稿、Agent 也登记过提案；随后作者再次修改这份设定，旧账被取代。
        await continuity.ApproveRepairScopeAsync(
            "approve-before-supersede", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                first.Id, ["setting-0001"], AllowsPriorChapters: true,
                ExpectedRevision: await RevisionAsync(first.Id)));
        var setting = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "setting-0001"), _fixture.Scope, _fixture.Author))!;
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        ProposalDraft Draft() => new(
            _bookId, "main", first.Id, snapshot,
            new NovelReadSet([]), ["setting-0001"],
            [
                new NovelChange(
                    NovelChangeKind.PatchBlocks,
                    "setting-0001",
                    ExpectedRevision: setting.Revision,
                    BlockPatches:
                    [
                        new NovelBlockPatch(
                            setting.Blocks[0].BlockId, NovelBlockPatchKind.Upsert, "按旧意图修的设定。",
                            Ownership: NovelBlockOwnership.AiManaged),
                    ]),
            ],
            [], DirectionImpact.None);
        var proposal = await proposals.DraftAsync("draft-before-supersede", Agent, Draft());

        await _fixture.AuthorPatchAsync(_bookId, "setting-0001", "作者第二次改。", "history-second");
        var second = await AggregateAsync(
            continuity, "agg-history-second", Caller, "setting-0001", "second intent", AuthorCommitter);
        Assert.Equal(second.Id, (await BodyAsync(first.Id)).SupersededBy);
        var settingRevision = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "setting-0001"), _fixture.Scope, _fixture.Author))!.Revision;
        var before = await LedgerFingerprintAsync();
        var item = (await continuity.GetItemsAsync(Caller, _bookId, "main", first.Id))
            .Single(entry => entry.TargetDocumentId == "setting-0001");

        await AssertHistoryAsync(async () => await continuity.ApproveRepairScopeAsync(
            "approve-history", Caller, _bookId, "main",
            new NovelRepairScopeApproval(
                first.Id, ["setting-0001"], ExpectedRevision: await RevisionAsync(first.Id))));
        await AssertHistoryAsync(async () => await continuity.PlanRepairAsync(
            "plan-history", Caller, _bookId, "main", first.Id));
        await AssertHistoryAsync(async () => await continuity.RecordVerificationAsync(
            "verify-history", Caller, _bookId, "main",
            new VerificationRecord("verification-history", item.Id, "setting-0001", settingRevision, [], true)));
        await AssertHistoryAsync(async () => await continuity.DeferAsync(
            "defer-history", Caller, _bookId, "main", item.Id, "稍后再说"));
        await AssertHistoryAsync(async () => await continuity.WaiveAsync(
            "waive-history", Caller, _bookId, "main", item.Id, "不改了",
            await _fixture.TargetRevisionAsync(_bookId, item)));
        await AssertHistoryAsync(async () => await proposals.DraftAsync("draft-history", Agent, Draft()));
        await AssertHistoryAsync(async () => await proposals.ApplyAsync(
            "apply-history", Agent, _bookId, "main", proposal.ProposalId));

        Assert.Equal(before, await LedgerFingerprintAsync());
        Assert.Equal(settingRevision, (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "setting-0001"), _fixture.Scope, _fixture.Author))!.Revision);
        Assert.Equal(second.Id, Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main")).Id);
    }

    private static async Task AssertHistoryAsync(Func<Task> action)
    {
        var failure = await Assert.ThrowsAsync<NovelException>(action);
        Assert.Equal(NovelProductionErrorCodes.InvalidState, failure.Failure.Code);
    }

    /// <summary>账本记录（改动集、账项、验证、豁免、提案与回执）的修订快照：用来断言“什么都没写”。</summary>
    private async Task<string> LedgerFingerprintAsync()
    {
        var lines = new List<string>();
        foreach (var kind in new[]
                 {
                     NovelReviewRecordKinds.ChangeSet, NovelReviewRecordKinds.ImpactItem,
                     NovelReviewRecordKinds.Verification, NovelReviewRecordKinds.Waiver,
                     NovelReviewRecordKinds.Proposal, NovelReviewRecordKinds.ProposalApplyIntent,
                     NovelReviewRecordKinds.ProposalApply, NovelReviewRecordKinds.RepairApprovalIntent,
                 })
        {
            lines.AddRange((await _fixture.Store.QueryRecordsAsync(
                    new NovelRecordQuery(_bookId, "main", kind, 200), _fixture.Scope, _fixture.Author))
                .Select(record => $"{kind}/{record.RecordId}@{record.Revision}"));
        }

        return string.Join("\n", lines.OrderBy(line => line, StringComparer.Ordinal));
    }

    /// <summary>
    /// 已全部清账（Closed）的旧意图同样会被作者对同一来源的新编辑取代：否则新编辑让它的豁免/验证证据失效后，
    /// 它会作为“未清账”重新冒出来，和新意图并列（一旦重开还会与之构成冲突）。修复前取代只看 Open 的旧账。
    /// </summary>
    [Fact]
    public async Task ClosedOlderIntent_IsSupersededByAuthorReEdit()
    {
        var continuity = Continuity();
        await _fixture.CreateAiManagedDocumentAsync(_bookId, "setting-0001", "世界观", "旧设定。", "closed-seed");
        await _fixture.AuthorPatchAsync(_bookId, "setting-0001", "作者第一次改。", "closed-first");
        var first = await AggregateAsync(
            continuity, "agg-closed-first", Caller, "setting-0001", "first intent", AuthorCommitter);
        foreach (var item in await continuity.GetItemsAsync(Caller, _bookId, "main", first.Id))
        {
            await continuity.WaiveAsync($"waive-{item.Id}", Caller, _bookId, "main", item.Id, "作者确认无需同步",
                await _fixture.TargetRevisionAsync(_bookId, item));
        }

        Assert.Equal(nameof(ChangeSetStatus.Closed), (await BodyAsync(first.Id)).Status);
        Assert.Empty(await continuity.GetOutstandingAsync(Caller, _bookId, "main"));

        await _fixture.AuthorPatchAsync(_bookId, "setting-0001", "作者第二次改。", "closed-second");
        var second = await AggregateAsync(
            continuity, "agg-closed-second", Caller, "setting-0001", "second intent", AuthorCommitter);

        var firstBody = await BodyAsync(first.Id);
        Assert.Equal(nameof(ChangeSetStatus.Superseded), firstBody.Status);
        Assert.Equal(second.Id, firstBody.SupersededBy);
        Assert.Equal([first.Id], second.SupersededChangeSetIds!);
        var outstanding = Assert.Single(await continuity.GetOutstandingAsync(Caller, _bookId, "main"));
        Assert.Equal(second.Id, outstanding.Id);
        Assert.Empty(outstanding.ConflictingChangeSetIds!);
    }

    /// <summary>
    /// 显式分析与自动聚合并发建同一份账：分析的模型调用期间聚合器先建好了账，分析的最终写入撞上 AlreadyExists。
    /// 修复后按最新账本重建再写（升级那份账，不重调模型），claim 落 Done；修复前这次写入直接失败，
    /// claim 停在 inflight——同 requestId 永远 Busy，换 requestId 又要再付一次模型费用。
    /// </summary>
    [Fact]
    public async Task ExplicitAnalysisRacingAggregation_RebuildsWithoutCallingTheModelAgain()
    {
        // 第二章让账里有一条“未扫描”占位：显式分析写入时必须把它升级成如实的“未覆盖”。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0002", "第二章", "沈砚在城南等人。", "race-seed");
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "第二稿。", "race-edit");
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "race intent");
        NovelContinuityService? continuity = null;
        var model = new RacingModel(async () =>
        {
            // 模型调用期间，自动聚合为同一事务建好了确定性账。
            await continuity!.AggregateDeterministicAsync("race-auto", Caller, request, null, [AuthorCommitter]);
        });
        continuity = new NovelContinuityService(
            _fixture.Store, () => model, () => NovelModelStatus.AvailableOn("test", "continuity"));

        var analyzed = await continuity.AnalyzeImpactAsync("race-analyze", Caller, request);

        Assert.Equal(1, model.Calls);
        Assert.Equal(ChangeSetStatus.Open, analyzed.Status);
        var body = await BodyAsync(analyzed.Id);
        Assert.True(body.Analyzed);
        Assert.True(body.AuthorEdit);
        Assert.Equal(1, await RecordCountAsync(NovelReviewRecordKinds.ChangeSet, analyzed.Id));
        // 聚合器的“未扫描”占位被这次分析升级成如实的“未覆盖”（模型没有命中），改动文档仍是 Exact 待修。
        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", analyzed.Id);
        var placeholder = items.Single(item => item.TargetDocumentId == "chapter-0002");
        Assert.Equal(ImpactState.Uncovered, placeholder.State);
        Assert.Equal("semantic-scan-no-match", placeholder.Reason);
        Assert.Equal(ImpactState.NeedsEdit, items.Single(item => item.TargetDocumentId == "chapter-0001").State);

        // claim 已落 Done：同 requestId 重放直接返回，不再调用模型，也不是 Busy。
        var replay = await continuity.AnalyzeImpactAsync("race-analyze", Caller, request);
        Assert.Equal(analyzed.Id, replay.Id);
        Assert.Equal(1, model.Calls);
    }

    /// <summary>模型调用期间先跑一段并发写入、再返回“无命中”的确定性模型。</summary>
    private sealed class RacingModel(Func<Task> duringCall) : INovelGenerationModel
    {
        public int Calls { get; private set; }

        public async ValueTask<string> GenerateAsync(
            NovelGenerationRequest request, CancellationToken cancellation = default)
        {
            Calls++;
            await duringCall();
            return "[]";
        }
    }
}
