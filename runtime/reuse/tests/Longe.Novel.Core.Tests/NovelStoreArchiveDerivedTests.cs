using Longe.Novel.Core;

namespace Longe.Novel.Core.Tests;

/// <summary>N03 派生发布的严格性：输入固定、来源核验、失败无副作用。</summary>
public sealed class NovelStoreArchiveDerivedTests : NovelStoreTestBase
{
    [Fact]
    public async Task PublishDerived_LateResultAfterSourceChangedTwice_IsRejectedWithoutSideEffects()
    {
        var book = await OpenBookAsync();
        await Store.UpsertEntityAsync(
            book.BookId, "main", new StoryEntity("lin", StoryEntityKind.Character, "林昭", []),
            null, "e-lin", Scope, Author);
        var created = await Store.CommitAsync(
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
                        InitialBlocks: [Block("c1", "初稿", NovelBlockOwnership.Author)]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, created.Status);

        var v1 = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshotV1 = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var patch = DerivedPatch(snapshotV1, v1, "fp-1", [DerivedClaim("cl1", v1.Blocks[0].Text, v1.Revision)]);
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(patch, "d-1", Scope, TaskActor)).Status);

        // 源文改两次（两次读它、改写它）：旧派生的输入向量已经不是当前 head。
        for (var i = 2; i <= 3; i++)
        {
            var current = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
            var edit = await Store.CommitAsync(
                new NovelCommitRequest(
                    $"edit-{i}",
                    new NovelReadSet([], Complete: true),
                    new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                    [
                        new NovelChange(
                            NovelChangeKind.PatchBlocks,
                            "ch1",
                            BlockPatches:
                            [
                                new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, $"第 {i} 稿", ExpectedVersion: current.BlockVersions["c1"]),
                            ]),
                    ]),
                Scope,
                Author);
            Assert.Equal(NovelCommitStatus.Committed, edit.Status);
        }

        var beforeLate = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var watermarksBefore = await Store.GetWatermarksAsync(book.BookId, "main", Scope, Author);
        var late = patch with
        {
            Snapshot = snapshotV1,
            Coverage = patch.Coverage with { InputFingerprint = "fp-late" },
            Claims = [DerivedClaim("cl-late", v1.Blocks[0].Text, v1.Revision)],
        };
        var rejected = await Store.PublishDerivedAsync(late, "d-late", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Conflict, rejected.Status);
        Assert.Equal(NovelErrorCodes.StaleRevision, rejected.Conflict!.Code);

        // 失败无副作用：分支 head、水位、断言都没变。
        var afterLate = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        Assert.Equal(beforeLate.Revision, afterLate.Revision);
        var watermarksAfter = await Store.GetWatermarksAsync(book.BookId, "main", Scope, Author);
        Assert.Equal(watermarksBefore.Count, watermarksAfter.Count);
        var claims = await Store.QueryClaimsAsync(
            new StoryClaimQuery(afterLate, EntityId: "lin"), Scope, Author);
        Assert.DoesNotContain(claims.Claims, c => c.ClaimId == "cl-late");
    }

    [Fact]
    public async Task PublishDerived_ClaimsOutsidePinnedVectorOrBadSpans_AreRejected()
    {
        var book = await OpenBookAsync();
        await Store.UpsertEntityAsync(
            book.BookId, "main", new StoryEntity("lin", StoryEntityKind.Character, "林昭", []),
            null, "e-lin", Scope, Author);
        await Store.CommitAsync(
            new NovelCommitRequest(
                "d-0",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1", "ch2"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        InitialBlocks: [Block("c1", "第一章正文", NovelBlockOwnership.Author)]),
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "ch2",
                        NovelDocumentKind.Manuscript,
                        "第二章",
                        InitialBlocks: [Block("c1", "第二章正文", NovelBlockOwnership.Author)]),
                ]),
            Scope,
            Author);
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;

        // 覆盖只声明 ch1：引用 ch2 的修订属于固定输入向量之外。
        var foreignSource = new StoryClaim(
            "cl-foreign",
            "lin",
            "经历",
            "事实",
            Sources: [Source("ch2", "c1", chapter.Revision, "第二章正文")]);
        var foreign = DerivedPatch(snapshot, chapter, "fp-foreign", [foreignSource]);
        var foreignResult = await Store.PublishDerivedAsync(foreign, "d-foreign", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Conflict, foreignResult.Status);
        Assert.Equal(NovelErrorCodes.SourceUnresolved, foreignResult.Conflict!.Code);

        // 引文哈希不符。
        var badQuote = new StoryClaim(
            "cl-quote",
            "lin",
            "经历",
            "事实",
            Sources: [new NovelSourceRef("ch1", "c1", chapter.Revision, null, LongePlugins.NovelCore.NovelJson.HashText("改过的引文"))]);
        var quoteResult = await Store.PublishDerivedAsync(
            DerivedPatch(snapshot, chapter, "fp-quote", [badQuote]), "d-quote", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Conflict, quoteResult.Status);
        Assert.Equal(NovelErrorCodes.SourceUnresolved, quoteResult.Conflict!.Code);

        // 区间越界。
        var badSpan = new StoryClaim(
            "cl-span",
            "lin",
            "经历",
            "事实",
            Sources: [new NovelSourceRef("ch1", "c1", chapter.Revision, new NovelSourceSpan(0, 10_000))]);
        var spanResult = await Store.PublishDerivedAsync(
            DerivedPatch(snapshot, chapter, "fp-span", [badSpan]), "d-span", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Conflict, spanResult.Status);
        Assert.Equal(NovelErrorCodes.SourceUnresolved, spanResult.Conflict!.Code);

        // 无来源的派生断言（证据不足）与非法枚举/空体都是形状错误。
        await Assert.ThrowsAsync<NovelException>(async () =>
            await Store.PublishDerivedAsync(
                DerivedPatch(snapshot, chapter, "fp-nosource", [DerivedClaim("cl-none", "x", chapter.Revision) with { Sources = null }]),
                "d-nosource",
                Scope,
                TaskActor));
        await Assert.ThrowsAsync<NovelException>(async () =>
            await Store.PublishDerivedAsync(
                DerivedPatch(snapshot, chapter, "fp-enum", [DerivedClaim("cl-enum", chapter.Blocks[0].Text, chapter.Revision) with { Kind = (StoryClaimKind)99 }]),
                "d-enum",
                Scope,
                TaskActor));
        await Assert.ThrowsAsync<NovelException>(async () =>
            await Store.PublishDerivedAsync(
                DerivedPatch(snapshot, chapter, "fp-empty", [DerivedClaim("cl-empty", chapter.Blocks[0].Text, chapter.Revision) with { ObjectText = " " }]),
                "d-empty",
                Scope,
                TaskActor));

        // 以上失败都没有写入：head 与水位数保持一致。
        var after = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        Assert.Equal(snapshot.Revision, after.Revision);
        Assert.Empty(await Store.GetWatermarksAsync(book.BookId, "main", Scope, Author));
    }

    [Fact]
    public async Task PublishDerived_DuplicateTargetsAndStaleDocumentCas_AreRejected()
    {
        var book = await OpenBookAsync();
        await Store.CommitAsync(WithBook(CreateChapterRequest("ch1", "d-0"), book.BookId, "main"), Scope, Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;

        await Assert.ThrowsAsync<NovelException>(async () =>
            await Store.PublishDerivedAsync(
                DerivedPatch(
                    snapshot,
                    chapter,
                    "fp-dup",
                    [DerivedClaim("cl-1", chapter.Blocks[0].Text, chapter.Revision), DerivedClaim("cl-1", chapter.Blocks[0].Text, chapter.Revision)]),
                "d-dup",
                Scope,
                TaskActor));

        await Assert.ThrowsAsync<NovelException>(async () =>
            await Store.PublishDerivedAsync(
                DerivedPatch(snapshot, chapter, "fp-dupd", null) with
                {
                    Claims = null,
                    Documents =
                    [
                        new NovelDerivedDocumentEdit("ch1", chapter.Revision, [Block("c9", "A", NovelBlockOwnership.AiManaged)]),
                        new NovelDerivedDocumentEdit("ch1", chapter.Revision, [Block("c10", "B", NovelBlockOwnership.AiManaged)]),
                    ],
                },
                "d-dupd",
                Scope,
                TaskActor));

        var staleDocument = DerivedPatch(snapshot, chapter, "fp-stale-doc", null) with
        {
            Claims = null,
            Documents =
            [
                new NovelDerivedDocumentEdit("ch1", chapter.Revision + 7, [Block("c9", "A", NovelBlockOwnership.AiManaged)]),
            ],
        };
        var staleResult = await Store.PublishDerivedAsync(staleDocument, "d-stale-doc", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Conflict, staleResult.Status);
        Assert.Equal(NovelErrorCodes.StaleRevision, staleResult.Conflict!.Code);
    }

    [Fact]
    public async Task PublishDerived_WritesAiManagedBlocksAndReportsCoverage()
    {
        var book = await OpenBookAsync();
        var bare = await Store.CreateBookAsync(
            new NovelCreateBookRequest("bare-1", "只有正文"),
            Scope,
            Author);
        await Store.CommitAsync(
            new NovelCommitRequest(
                "d-0",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(bare.BookId, "main", ["ch1"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        InitialBlocks: [Block("c1", "正文", NovelBlockOwnership.Author)]),
                ]),
            Scope,
            Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(bare.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(bare.BookId, "main", Scope, Author))!;

        // 覆盖前：空索引绝不能宣称完整。
        var empty = await Store.QueryClaimsAsync(new StoryClaimQuery(snapshot), Scope, Author);
        Assert.False(empty.Complete);
        Assert.Empty(empty.Claims);

        var patch = DerivedPatch(snapshot, chapter, "fp-1", null) with
        {
            Documents =
            [
                new NovelDerivedDocumentEdit(
                    "ch1",
                    chapter.Revision,
                    [Block("ai1", "AI 小传草稿", NovelBlockOwnership.AiManaged)]),
            ],
            Claims =
            [
                new StoryClaim("cl1", "lin", "经历", "事实", Sources: [Source("ch1", "c1", chapter.Revision, "正文")]),
            ],
        };
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(patch, "d-1", Scope, TaskActor)).Status);

        var updated = (await Store.GetDocumentAsync(new NovelDocumentQuery(bare.BookId, "main", "ch1"), Scope, Author))!;
        Assert.Equal(chapter.Revision + 1, updated.Revision);
        Assert.Contains(updated.Blocks, b => b.BlockId == "ai1" && b.Text == "AI 小传草稿");
        Assert.Equal("正文", updated.Blocks.Single(b => b.BlockId == "c1").Text);

        var watermarks = await Store.GetWatermarksAsync(bare.BookId, "main", Scope, Author);
        Assert.Equal(updated.Revision, Assert.Single(watermarks).CompletedRevision);

        // 本事务自己也覆盖了目标文档写入后的修订：当前快照完整，派生断言可查。
        var afterDerive = (await Store.GetSnapshotAsync(bare.BookId, "main", Scope, Author))!;
        var complete = await Store.QueryClaimsAsync(new StoryClaimQuery(afterDerive), Scope, Author);
        Assert.True(complete.Complete);
        Assert.Single(complete.Claims);

        // 作者随后改了源块：水位落后于当前修订，明确降级为不完整。
        var authorEdit = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-1",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(bare.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "改写后的正文", ExpectedVersion: updated.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, authorEdit.Status);
        var staleSnapshot = (await Store.GetSnapshotAsync(bare.BookId, "main", Scope, Author))!;
        var stale = await Store.QueryClaimsAsync(new StoryClaimQuery(staleSnapshot), Scope, Author);
        Assert.False(stale.Complete);

        // 按新修订再派生一次：新来源版本取代旧版本，覆盖重新变完整。
        var rewritten = (await Store.GetDocumentAsync(new NovelDocumentQuery(bare.BookId, "main", "ch1"), Scope, Author))!;
        var refresh = DerivedPatch(
            staleSnapshot,
            rewritten,
            "fp-2",
            [new StoryClaim("cl1", "lin", "经历", "事实", Sources: [Source("ch1", "c1", rewritten.Revision, "改写后的正文")])]);
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(refresh, "d-2", Scope, TaskActor)).Status);
        var finalSnapshot = (await Store.GetSnapshotAsync(bare.BookId, "main", Scope, Author))!;
        var finalQuery = await Store.QueryClaimsAsync(new StoryClaimQuery(finalSnapshot), Scope, Author);
        Assert.True(finalQuery.Complete);
        Assert.Equal(rewritten.Revision, Assert.Single(finalQuery.Claims).Sources!.Single().Revision);

        // 旧快照仍能看到原来那次派生的证据（后来的不同输入不遮蔽历史可用证据）。
        var historical = await Store.QueryClaimsAsync(new StoryClaimQuery(afterDerive), Scope, Author);
        Assert.Equal(chapter.Revision, Assert.Single(historical.Claims).Sources!.Single().Revision);
    }

    [Fact]
    public async Task QueryClaims_LateDerivationIsVisibleForTheSnapshotItWasComputedFrom()
    {
        var book = await OpenBookAsync();
        await Store.UpsertEntityAsync(
            book.BookId, "main", new StoryEntity("lin", StoryEntityKind.Character, "林昭", []),
            null, "e-lin", Scope, Author);
        await Store.CommitAsync(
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
                        InitialBlocks: [Block("c1", "正文第一段", NovelBlockOwnership.Author)]),
                ]),
            Scope,
            Author);

        // N04 场景：先取快照，派生在这一快照之后才完成（异步/延迟），查询仍用原快照。
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var result = await Store.PublishDerivedAsync(
            DerivedPatch(snapshot, chapter, "fp-late", [DerivedClaim("cl1", chapter.Blocks[0].Text, chapter.Revision)]),
            "d-1",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
        Assert.True(result.Receipt!.Revision > snapshot.Revision);

        var query = await Store.QueryClaimsAsync(new StoryClaimQuery(snapshot, EntityId: "lin"), Scope, Author);
        Assert.Equal("cl1", Assert.Single(query.Claims).ClaimId);
    }

    [Fact]
    public async Task QueryClaims_LimitTruncationIsNotComplete()
    {
        var book = await OpenBookAsync();
        var bare = await Store.CreateBookAsync(new NovelCreateBookRequest("bare-1", "截断"), Scope, Author);
        await Store.CommitAsync(
            new NovelCommitRequest(
                "d-0",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(bare.BookId, "main", ["ch1"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        InitialBlocks: [Block("c1", "正文", NovelBlockOwnership.Author)]),
                ]),
            Scope,
            Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(bare.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(bare.BookId, "main", Scope, Author))!;
        var patch = DerivedPatch(
            snapshot,
            chapter,
            "fp-1",
            [
                DerivedClaim("cl-a", "正文", chapter.Revision),
                DerivedClaim("cl-b", "正文", chapter.Revision),
                DerivedClaim("cl-c", "正文", chapter.Revision),
            ]);
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(patch, "d-1", Scope, TaskActor)).Status);

        var current = (await Store.GetSnapshotAsync(bare.BookId, "main", Scope, Author))!;
        var limited = await Store.QueryClaimsAsync(new StoryClaimQuery(current, Limit: 1), Scope, Author);
        Assert.Single(limited.Claims);
        Assert.False(limited.Complete);

        var all = await Store.QueryClaimsAsync(new StoryClaimQuery(current, Limit: 10), Scope, Author);
        Assert.Equal(3, all.Claims.Count);
        Assert.True(all.Complete);
    }

    [Fact]
    public async Task QueryClaims_SourceRewrittenLater_IsUnresolvedForNewSnapshotButHistoryStays()
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "rewrite-book",
                "改写",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [
                            Block("c1", "第一段原文", NovelBlockOwnership.Author),
                            Block("c2", "第二段原文", NovelBlockOwnership.Author),
                        ]),
                ]),
            Scope,
            Author);
        var v1 = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshotV1 = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var patch = DerivedPatch(snapshotV1, v1, "fp-1", [DerivedClaim("cl1", "第一段原文", v1.Revision)]);
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(patch, "d-1", Scope, TaskActor)).Status);
        var afterDerive = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;

        // 作者改写 c1（来源原文变了），别的块不动。
        var rewrite = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-c1",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "第一段改写", ExpectedVersion: v1.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, rewrite.Status);
        var afterRewrite = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;

        // 新快照：来源原文已变，旧断言不得被当作可信事实（显式 unresolved 排除）。
        var current = await Store.QueryClaimsAsync(new StoryClaimQuery(afterRewrite, EntityId: "lin"), Scope, Author);
        Assert.Empty(current.Claims);
        Assert.Contains("cl1", current.UnresolvedClaimIds);

        // 历史快照仍然可查（当时的原文确实匹配）。
        var historical = await Store.QueryClaimsAsync(new StoryClaimQuery(afterDerive, EntityId: "lin"), Scope, Author);
        Assert.Equal("cl1", Assert.Single(historical.Claims).ClaimId);
        Assert.Empty(historical.UnresolvedClaimIds);

        // 只改别的块（c2）后来源原文未变：断言仍然有效。
        var afterRewriteDocument = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var otherEdit = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-c2",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c2", NovelBlockPatchKind.Upsert, "第二段改写", ExpectedVersion: afterRewriteDocument.BlockVersions["c2"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, otherEdit.Status);
        var afterOther = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var afterOtherDocument = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        // 但 c1 已被上一轮改写，所以这里仍然 unresolved；先恢复 c1 原文再验“其他块变更保留”。
        var restore = await Store.CommitAsync(
            new NovelCommitRequest(
                "restore-c1",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        BlockPatches:
                        [
                            new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "第一段原文", ExpectedVersion: afterOtherDocument.BlockVersions["c1"]),
                        ]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, restore.Status);
        var afterRestore = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var restored = await Store.QueryClaimsAsync(new StoryClaimQuery(afterRestore, EntityId: "lin"), Scope, Author);
        Assert.Equal("cl1", Assert.Single(restored.Claims).ClaimId);
        Assert.Empty(restored.UnresolvedClaimIds);
    }

    [Fact]
    public async Task QueryClaims_CoverageNeedsExactRevisionAndCompleteBlockSetPerExtractor()
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "coverage-book",
                "覆盖",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [
                            Block("c1", "第一段", NovelBlockOwnership.Author),
                            Block("c2", "第二段", NovelBlockOwnership.Author),
                        ]),
                ]),
            Scope,
            Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;

        async Task PublishAsync(string requestId, string fingerprint, string extractor, IReadOnlyList<string> indexed)
        {
            var patch = new NovelDerivedPatch(
                (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!,
                new NovelDerivationCoverage(
                    extractor,
                    fingerprint,
                    new Dictionary<string, long> { ["ch1"] = chapter.Revision },
                    indexed,
                    DateTimeOffset.UtcNow),
                Claims:
                [
                    new StoryClaim(
                        "cl-" + fingerprint,
                        "lin",
                        "经历",
                        "事实",
                        Sources: [Source("ch1", "c1", chapter.Revision, "第一段")]),
                ]);
            Assert.Equal(
                NovelCommitStatus.Committed,
                (await Store.PublishDerivedAsync(patch, requestId, Scope, TaskActor)).Status);
        }

        // 只处理一个块：不能宣称整篇已覆盖。
        await PublishAsync("d-1", "fp-partial", "extractor-a", ["c1"]);
        var partial = await Store.QueryClaimsAsync(
            new StoryClaimQuery((await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!, Limit: 100),
            Scope,
            Author);
        Assert.False(partial.Complete);

        // 同版本处理全部块：完整。
        await PublishAsync("d-2", "fp-full", "extractor-a", ["c1", "c2"]);
        var full = await Store.QueryClaimsAsync(
            new StoryClaimQuery((await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!, Limit: 100),
            Scope,
            Author);
        Assert.True(full.Complete);

        // 另一个 extractor 版本只覆盖一个块，不能顶替前一个版本的整篇覆盖。
        await PublishAsync("d-3", "fp-other", "extractor-b", ["c1"]);
        var mixed = await Store.QueryClaimsAsync(
            new StoryClaimQuery((await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!, Limit: 100),
            Scope,
            Author);
        Assert.True(mixed.Complete); // extractor-a 仍是整篇覆盖

        // 正文再改一个块：旧覆盖落在旧修订上，不得冒充新修订的覆盖。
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
                            new NovelBlockPatch("c2", NovelBlockPatchKind.Upsert, "第二段改", ExpectedVersion: chapter.BlockVersions["c2"]),
                        ]),
                ]),
            Scope,
            Author);

        Assert.Equal(NovelCommitStatus.Committed, edit.Status);
        var afterEdit = await Store.QueryClaimsAsync(
            new StoryClaimQuery((await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!, Limit: 100),
            Scope,
            Author);
        Assert.False(afterEdit.Complete);
    }

    [Fact]
    public async Task PublishDerived_OverflowingSourceSpan_IsSourceUnresolvedWithoutSideEffects()
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "span-book",
                "区间",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [Block("c1", "正文", NovelBlockOwnership.Author)]),
                ]),
            Scope,
            Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var claim = new StoryClaim(
            "cl-span",
            "lin",
            "经历",
            "事实",
            Sources: [new NovelSourceRef("ch1", "c1", chapter.Revision, new NovelSourceSpan(int.MaxValue - 1, 10))]);
        var result = await Store.PublishDerivedAsync(
            DerivedPatch(snapshot, chapter, "fp-span", [claim]), "d-span", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Conflict, result.Status);
        Assert.Equal(NovelErrorCodes.SourceUnresolved, result.Conflict!.Code);
        Assert.Empty(await Store.GetWatermarksAsync(book.BookId, "main", Scope, Author));
    }

    [Fact]
    public async Task PublishDerived_RejectedWhenAuthorRepointedTheBaseline()
    {
        var book = await OpenBookAsync();
        await Store.CommitAsync(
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
                        InitialBlocks: [Block("i1", "新契约")]),
                ]),
            Scope,
            Author);
        await Store.CommitAsync(WithBook(CreateChapterRequest("ch1", "d-1"), book.BookId, "main"), Scope, Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var patch = DerivedPatch(snapshot, chapter, "fp-1", [DerivedClaim("cl1", chapter.Blocks[0].Text, chapter.Revision)]);

        // 作者把意图基线指到另一个文档：基于旧基线的派生结果必须被拒绝。
        var repoint = await Store.CommitAsync(
            new NovelCommitRequest(
                "repoint",
                new NovelReadSet([], Complete: true),
                new NovelWriteScope(book.BookId, "main", [], [NovelWriteOperation.UpdateAuthorIntent]),
                [],
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef("intent2", 1),
                    ExpectedIntent: snapshot.IntentRevision)),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, repoint.Status);

        var rejected = await Store.PublishDerivedAsync(patch, "d-late", Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Conflict, rejected.Status);
        Assert.Equal(NovelErrorCodes.StaleRevision, rejected.Conflict!.Code);
        Assert.Empty(await Store.GetWatermarksAsync(book.BookId, "main", Scope, Author));
    }
}
