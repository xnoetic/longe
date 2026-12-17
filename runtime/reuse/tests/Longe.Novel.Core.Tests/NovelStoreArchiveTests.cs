using Longe.Novel.Core;

namespace Longe.Novel.Core.Tests;

/// <summary>N03 故事档案：幂等重放、快照冻结语义、派生不降级与撤回累积。</summary>
public sealed class NovelStoreArchiveTests : NovelStoreTestBase
{
    [Fact]
    public async Task Archive_ReplayedOldRequest_ReturnsOriginalRevisionAcrossRestart()
    {
        var book = await OpenBookAsync();
        var first = await Store.UpsertEntityAsync(
            book.BookId,
            "main",
            new StoryEntity("lin", StoryEntityKind.Character, "林昭", ["阿昭"]),
            expectedRevision: null,
            requestId: "e-1",
            Scope,
            Author);
        Assert.Equal(1, first.Revision);

        var updated = await Store.UpsertEntityAsync(
            book.BookId,
            "main",
            new StoryEntity("lin", StoryEntityKind.Character, "林昭（改名）", ["阿昭"]),
            expectedRevision: first.Revision,
            requestId: "e-2",
            Scope,
            Author);
        Assert.Equal(2, updated.Revision);

        // 重放旧请求：返回原修订原值，而不是当前最新值。
        var replay = await Store.UpsertEntityAsync(
            book.BookId,
            "main",
            new StoryEntity("lin", StoryEntityKind.Character, "林昭", ["阿昭"]),
            expectedRevision: null,
            requestId: "e-1",
            Scope,
            Author);
        Assert.Equal(1, replay.Revision);
        Assert.Equal("林昭", replay.CanonicalName);

        await using var reopened = NewStore();
        reopened.Startup();
        var replayAfterRestart = await reopened.UpsertEntityAsync(
            book.BookId,
            "main",
            new StoryEntity("lin", StoryEntityKind.Character, "林昭", ["阿昭"]),
            expectedRevision: null,
            requestId: "e-1",
            Scope,
            Author);
        Assert.Equal(1, replayAfterRestart.Revision);
        Assert.Equal("林昭", replayAfterRestart.CanonicalName);

        var current = await reopened.GetEntityAsync(book.BookId, "main", "lin", Scope, Author);
        Assert.Equal(2, current!.Revision);
        Assert.Equal("林昭（改名）", current.CanonicalName);
    }

    [Fact]
    public async Task Archive_ReplayedRelationshipAndDecision_ReturnOriginalRecordsAcrossRestart()
    {
        var book = await OpenBookAsync();
        await Store.UpsertEntityAsync(
            book.BookId, "main", new StoryEntity("lin", StoryEntityKind.Character, "林昭", []),
            null, "e-lin", Scope, Author);
        await Store.UpsertEntityAsync(
            book.BookId, "main", new StoryEntity("qi", StoryEntityKind.Character, "祁", []),
            null, "e-qi", Scope, Author);

        var relation = await Store.UpsertRelationshipAsync(
            book.BookId,
            "main",
            new StoryRelationship("r-1", "lin", "qi", "信任"),
            null,
            "r-1",
            Scope,
            Author);
        Assert.Equal(1, relation.Revision);

        var updatedRelation = await Store.UpsertRelationshipAsync(
            book.BookId,
            "main",
            new StoryRelationship("r-1", "lin", "qi", "猜疑"),
            relation.Revision,
            "r-2",
            Scope,
            Author);
        Assert.Equal(2, updatedRelation.Revision);

        // 派生断言 → 作者确认 → 重放旧决策必须拿回旧状态。
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var manuscript = await Store.CommitAsync(
            WithBook(CreateChapterRequest("ch1", "d-0"), book.BookId, "main"), Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, manuscript.Status);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var quote = chapter.Blocks.Single().Text;
        var patch = DerivedPatch(
            (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!,
            chapter,
            "fp-1",
            [DerivedClaim("cl1", quote, chapter.Revision)]);
        Assert.Equal(
            NovelCommitStatus.Committed,
            (await Store.PublishDerivedAsync(patch, "d-1", Scope, TaskActor)).Status);

        var claim = (await Store.QueryClaimsAsync(
            new StoryClaimQuery((await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!, EntityId: "lin"),
            Scope,
            Author)).Claims.Single();
        var confirmed = await Store.DecideClaimAsync(
            new StoryClaimDecision(book.BookId, "main", "cl1", StoryClaimDecisionKind.Confirm, "作者确认"),
            claim.Revision,
            "dec-1",
            Scope,
            Author);
        Assert.Equal(StoryClaimStatus.Confirmed, confirmed.Status);

        await using var reopened = NewStore();
        reopened.Startup();

        var relationReplay = await reopened.UpsertRelationshipAsync(
            book.BookId,
            "main",
            new StoryRelationship("r-1", "lin", "qi", "信任"),
            null,
            "r-1",
            Scope,
            Author);
        Assert.Equal(1, relationReplay.Revision);
        Assert.Equal("信任", relationReplay.Kind);

        var decisionReplay = await reopened.DecideClaimAsync(
            new StoryClaimDecision(book.BookId, "main", "cl1", StoryClaimDecisionKind.Confirm, "作者确认"),
            claim.Revision,
            "dec-1",
            Scope,
            Author);
        Assert.Equal(StoryClaimStatus.Confirmed, decisionReplay.Status);
        Assert.Equal(claim.Revision + 1, decisionReplay.Revision);

        var currentRelation = (await reopened.ListRelationshipsAsync(book.BookId, "main", Scope, Author)).Single();
        Assert.Equal("猜疑", currentRelation.Kind);
        Assert.Equal(2, currentRelation.Revision);
    }

    [Fact]
    public async Task QueryClaims_OldSnapshotKeepsClaimSemantics_NotLaterDecision()
    {
        var book = await OpenBookAsync();
        await Store.UpsertEntityAsync(
            book.BookId, "main", new StoryEntity("lin", StoryEntityKind.Character, "林昭", []),
            null, "e-lin", Scope, Author);
        await Store.CommitAsync(WithBook(CreateChapterRequest("ch1", "d-0"), book.BookId, "main"), Scope, Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var quote = chapter.Blocks.Single().Text;
        var publishSnapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        Assert.Equal(
            NovelCommitStatus.Committed,
            (await Store.PublishDerivedAsync(
                DerivedPatch(publishSnapshot, chapter, "fp-1", [DerivedClaim("cl1", quote, chapter.Revision)]),
                "d-1",
                Scope,
                TaskActor)).Status);

        var beforeDecision = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var claim = (await Store.QueryClaimsAsync(new StoryClaimQuery(beforeDecision, EntityId: "lin"), Scope, Author))
            .Claims.Single();
        await Store.DecideClaimAsync(
            new StoryClaimDecision(book.BookId, "main", "cl1", StoryClaimDecisionKind.Confirm, "确认"),
            claim.Revision,
            "dec-1",
            Scope,
            Author);

        // 旧快照读到的仍是当时语义（provisional），不会把后来的作者决策提前注入历史。
        var historical = (await Store.QueryClaimsAsync(new StoryClaimQuery(beforeDecision, EntityId: "lin"), Scope, Author))
            .Claims.Single();
        Assert.Equal(StoryClaimStatus.Provisional, historical.Status);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var latest = (await Store.QueryClaimsAsync(new StoryClaimQuery(current, EntityId: "lin"), Scope, Author))
            .Claims.Single();
        Assert.Equal(StoryClaimStatus.Confirmed, latest.Status);
    }

    [Fact]
    public async Task PublishDerived_OnlyProvisionalAndAiManaged_AndQueryResolvesSources()
    {
        var book = await OpenBookAsync();
        await Store.UpsertEntityAsync(
            book.BookId, "main", new StoryEntity("lin", StoryEntityKind.Character, "林昭", []),
            null, "e-lin", Scope, Author);
        var chapter = await Store.CommitAsync(
            WithBook(CreateChapterRequest("ch1", "d-0"), book.BookId, "main"), Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, chapter.Status);

        var manuscript = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author);
        var quote = manuscript!.Blocks.Single().Text;
        var patch = DerivedPatch(
            (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!,
            manuscript,
            "fingerprint-1",
            [DerivedClaim("cl1", quote, manuscript.Revision)]);
        var published = await Store.PublishDerivedAsync(patch, "d-1", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, published.Status);

        var fresh = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var query = await Store.QueryClaimsAsync(new StoryClaimQuery(fresh, EntityId: "lin"), Scope, Author);
        var claim = Assert.Single(query.Claims);
        Assert.Equal(StoryClaimStatus.Provisional, claim.Status);
        Assert.Empty(query.UnresolvedClaimIds);

        // 模型伪造 confirmed 一律拒绝。
        var forged = patch with
        {
            Snapshot = fresh,
            Coverage = patch.Coverage with { InputFingerprint = "fingerprint-2", InputRevisions = new Dictionary<string, long> { ["ch1"] = manuscript.Revision } },
            Claims = [DerivedClaim("cl2", quote, manuscript.Revision) with { Status = StoryClaimStatus.Confirmed }],
        };
        var denied = await Store.PublishDerivedAsync(forged, "d-2", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.ScopeDenied, denied.Status);
        Assert.Equal(NovelErrorCodes.OwnershipDenied, denied.Denied!.Code);

        // 派生不能写作者块。
        var authorDoc = await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "outline"), Scope, Author);
        var toAuthor = patch with
        {
            Snapshot = fresh,
            Coverage = patch.Coverage with { InputFingerprint = "fingerprint-3" },
            Documents =
            [
                new NovelDerivedDocumentEdit(
                    "outline",
                    authorDoc!.Revision,
                    [Block("ob1", "派生改写", NovelBlockOwnership.AiManaged)]),
            ],
            Claims = null,
        };
        var authorDenied = await Store.PublishDerivedAsync(toAuthor, "d-3", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.ScopeDenied, authorDenied.Status);

        // 来源撤回：唯一来源被改写后派生断言撤回，作者断言不受影响。
        var retract = patch with
        {
            Snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!,
            Coverage = patch.Coverage with { InputFingerprint = "fingerprint-4" },
            Claims = null,
            Retractions = [new NovelSourceRetraction("ch1", "c1", manuscript.Revision, null, "源改写")],
        };
        var retracted = await Store.PublishDerivedAsync(retract, "d-4", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, retracted.Status);
        var afterRetract = await Store.QueryClaimsAsync(
            new StoryClaimQuery(
                (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!,
                EntityId: "lin"),
            Scope,
            Author);
        Assert.Equal(StoryClaimStatus.Retracted, Assert.Single(afterRetract.Claims).Status);
    }

    [Fact]
    public async Task PublishDerived_DoesNotDowngradeAuthorDecisionsOrManualRelationships()
    {
        var book = await OpenBookAsync();
        await Store.UpsertEntityAsync(
            book.BookId, "main", new StoryEntity("lin", StoryEntityKind.Character, "林昭", []),
            null, "e-lin", Scope, Author);
        await Store.UpsertEntityAsync(
            book.BookId, "main", new StoryEntity("qi", StoryEntityKind.Character, "祁", []),
            null, "e-qi", Scope, Author);
        var manual = await Store.UpsertRelationshipAsync(
            book.BookId, "main", new StoryRelationship("rel-1", "lin", "qi", "师徒"), null, "rel-1", Scope, Author);
        Assert.Equal(1, manual.Revision);

        await Store.CommitAsync(WithBook(CreateChapterRequest("ch1", "d-0"), book.BookId, "main"), Scope, Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var quote = chapter.Blocks.Single().Text;
        var first = DerivedPatch(
            (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!,
            chapter,
            "fp-1",
            [DerivedClaim("cl1", quote, chapter.Revision)],
            [new StoryRelationship("rel-1", "lin", "qi", "AI 猜测"), new StoryRelationship("rel-2", "qi", "lin", "同门")]);
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(first, "d-1", Scope, TaskActor)).Status);

        var relations = await Store.ListRelationshipsAsync(book.BookId, "main", Scope, Author);
        var kept = relations.Single(r => r.RelationshipId == "rel-1");
        Assert.Equal("师徒", kept.Kind);
        Assert.Equal(1, kept.Revision);
        Assert.Contains(relations, r => r.RelationshipId == "rel-2");

        // 作者确认派生断言。
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var claim = (await Store.QueryClaimsAsync(new StoryClaimQuery(snapshot, EntityId: "lin"), Scope, Author)).Claims.Single();
        await Store.DecideClaimAsync(
            new StoryClaimDecision(book.BookId, "main", "cl1", StoryClaimDecisionKind.Retract, "作者撤回"),
            claim.Revision,
            "dec-1",
            Scope,
            Author);

        // 派生再来一次：不得把作者撤回/确认降级回 provisional，也不得覆盖手工关系；
        // 但派生自己写的关系可以被下一次派生更新。
        var second = DerivedPatch(
            (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!,
            chapter,
            "fp-2",
            [DerivedClaim("cl1", quote, chapter.Revision)],
            [new StoryRelationship("rel-1", "lin", "qi", "AI 猜测2"), new StoryRelationship("rel-2", "qi", "lin", "同门2")]);
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(second, "d-2", Scope, TaskActor)).Status);

        var afterSnapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var afterClaim = (await Store.QueryClaimsAsync(new StoryClaimQuery(afterSnapshot, EntityId: "lin"), Scope, Author)).Claims.Single();
        Assert.Equal(StoryClaimStatus.Retracted, afterClaim.Status);
        Assert.Equal(claim.Revision + 1, afterClaim.Revision);

        var afterRelations = await Store.ListRelationshipsAsync(book.BookId, "main", Scope, Author);
        Assert.Equal("师徒", afterRelations.Single(r => r.RelationshipId == "rel-1").Kind);
        Assert.Equal(1, afterRelations.Single(r => r.RelationshipId == "rel-1").Revision);
        var derivedAgain = afterRelations.Single(r => r.RelationshipId == "rel-2");
        Assert.Equal("同门2", derivedAgain.Kind);
        Assert.Equal(2, derivedAgain.Revision);
    }

    [Fact]
    public async Task PublishDerived_RetractionsAccumulateAndKeepIndependentSources()
    {
        var book = await OpenBookAsync();
        await Store.UpsertEntityAsync(
            book.BookId, "main", new StoryEntity("lin", StoryEntityKind.Character, "林昭", []),
            null, "e-lin", Scope, Author);
        var commit = await Store.CommitAsync(
            new NovelCommitRequest(
                "d-0",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        InitialBlocks:
                        [
                            Block("c1", "第一处证据", NovelBlockOwnership.Author),
                            Block("c2", "第二处证据", NovelBlockOwnership.Author),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, commit.Status);

        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var claim = DerivedClaim("cl1", chapter.Blocks[0].Text, chapter.Revision);
        claim = claim with
        {
            Sources =
            [
                Source("ch1", "c1", chapter.Revision, chapter.Blocks[0].Text),
                Source("ch1", "c2", chapter.Revision, chapter.Blocks[1].Text),
            ],
        };
        var patch = DerivedPatch(
            (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!,
            chapter,
            "fp-1",
            [claim]);
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(patch, "d-1", Scope, TaskActor)).Status);

        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var published = (await Store.QueryClaimsAsync(new StoryClaimQuery(snapshot, EntityId: "lin"), Scope, Author)).Claims.Single();
        Assert.Equal(2, published.Sources!.Count);

        // 第一次撤回：只剩独立来源，仍 provisional。
        var firstRetract = patch with
        {
            Snapshot = snapshot,
            Coverage = patch.Coverage with { InputFingerprint = "fp-2" },
            Claims = null,
            Retractions = [new NovelSourceRetraction("ch1", "c1", chapter.Revision, null, "第一处改写")],
        };
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(firstRetract, "d-2", Scope, TaskActor)).Status);
        var partial = (await Store.QueryClaimsAsync(
            new StoryClaimQuery((await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!, EntityId: "lin"),
            Scope,
            Author)).Claims.Single();
        Assert.Equal(StoryClaimStatus.Provisional, partial.Status);
        Assert.Single(partial.Sources!);

        // 第二次撤回（同批次两条撤回累积）：最后一个来源也失效 → 退休。
        var secondRetract = patch with
        {
            Snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!,
            Coverage = patch.Coverage with { InputFingerprint = "fp-3" },
            Claims = null,
            Retractions =
            [
                new NovelSourceRetraction("ch1", "c2", chapter.Revision, null, "第二处改写"),
                new NovelSourceRetraction("ch1", "c1", chapter.Revision, null, "重复撤回应累积"),
            ],
        };
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(secondRetract, "d-3", Scope, TaskActor)).Status);
        var retired = (await Store.QueryClaimsAsync(
            new StoryClaimQuery((await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!, EntityId: "lin"),
            Scope,
            Author)).Claims.Single();
        Assert.Equal(StoryClaimStatus.Retracted, retired.Status);
        Assert.Empty(retired.Sources!);
    }

    [Fact]
    public async Task Commit_BaselinePointerDependency_RejectsGenerationBasedOnOldBaseline()
    {
        var book = await OpenBookAsync();
        // 另建一个候选意图文档，稍后把基线指过去（旧文档保持不变）。
        var create = await Store.CommitAsync(
            new NovelCommitRequest(
                "d-intent2",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["intent2"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "intent2",
                        NovelDocumentKind.Outline,
                        "新意图",
                        InitialBlocks: [Block("i1", "新契约：可以揭开身世")]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, create.Status);

        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var dependency = new NovelBaselineDependency(snapshot.CanonRevision, snapshot.IntentRevision);

        var repoint = await Store.CommitAsync(
            new NovelCommitRequest(
                "repoint",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(
                    book.BookId,
                    "main",
                    [],
                    [NovelWriteOperation.UpdateAuthorIntent]),
                [],
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef("intent2", 1),
                    ExpectedIntent: snapshot.IntentRevision)),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, repoint.Status);
        Assert.Equal(new NovelDocumentRef("intent2", 1), (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!.IntentRevision);

        // 基于旧基线的生成必须被拒绝（旧意图文档本身没改）。
        var stale = await Store.CommitAsync(
            new NovelCommitRequest(
                "gen-stale",
                new NovelReadSet([], Complete: true, Baselines: dependency),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        InitialBlocks: [Block("c1", "正文", NovelBlockOwnership.AiManaged)]),
                ]),
            Scope,
            Agent);
        Assert.Equal(NovelCommitStatus.Conflict, stale.Status);
        Assert.Equal(NovelErrorCodes.ReadSetChanged, stale.Conflict!.Code);

        // 不声明基线依赖的普通保存不受影响（不会全书粗串行）。
        var ordinary = await Store.CommitAsync(
            new NovelCommitRequest(
                "ordinary",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        InitialBlocks: [Block("c1", "正文", NovelBlockOwnership.AiManaged)]),
                ]),
            Scope,
            Agent);
        Assert.Equal(NovelCommitStatus.Committed, ordinary.Status);
    }
}
