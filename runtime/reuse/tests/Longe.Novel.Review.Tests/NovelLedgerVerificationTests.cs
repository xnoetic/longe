using System.Text.Json;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// K1（#1050 账本清项闭环）：清账必须凭“真的读过证据”的持久化报告，
/// 语义覆盖与候选核实都不能把“没扫成”说成“已覆盖”。
/// </summary>
public sealed class NovelLedgerVerificationTests : IAsyncLifetime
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
        // 第二个正文章节 + 一份设定文档：让“语义账项的证据来源”不是它的目标文档本身。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0002", "第二章", "第二章正文。", "seed-2");
        await _fixture.CreateAiManagedDocumentAsync(_bookId, "volume-outline", "第一卷大纲", "第一卷总纲。", "seed-3");
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private NovelReviewService CreateReview()
        => new(
            _fixture.Store,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "review"));

    private NovelContinuityService CreateContinuity(NovelModelStatus status)
        => new(
            _fixture.Store,
            () => status.Available ? _model : null,
            () => status);

    /// <summary>作者一次事务同时改两个文档（chapter-0001 与 volume-outline）。</summary>
    private async Task PatchTwoAsync(string first, string second, string requestId)
    {
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var documents = new List<(string Id, NovelDocumentRevision Document)>();
        foreach (var documentId in new[] { first, second })
        {
            var document = await _fixture.Store.GetDocumentAsync(
                new NovelDocumentQuery(_bookId, "main", documentId), _fixture.Scope, _fixture.Author)
                ?? throw new InvalidOperationException($"{documentId} not found");
            documents.Add((documentId, document));
        }

        var result = await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                requestId,
                new NovelReadSet(
                    [.. documents.Select(entry => new NovelDocumentRef(entry.Id, entry.Document.Revision))]),
                new NovelWriteScope(_bookId, "main", [first, second], [NovelWriteOperation.EditBlocks]),
                [
                    .. documents.Select(entry => new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        DocumentId: entry.Id,
                        ExpectedRevision: entry.Document.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(
                                entry.Document.Blocks[0].BlockId,
                                NovelBlockPatchKind.Upsert,
                                entry.Document.Blocks[0].Text + "（改）"),
                        ])),
                ],
                BaseSnapshot: snapshot,
                Message: "author two-document edit"),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    private static ReviewRequest ScopeFor(NovelSnapshot snapshot, params string[] documentIds)
        => new(snapshot, [.. documentIds], [], ReviewCheckKinds.Default, 2);

    [Fact]
    public async Task Verification_ReportThatNeverReadTheEvidenceSourceCannotClearLedger()
    {
        // 一次事务改了 chapter-0001 与 volume-outline：chapter-0002 的语义账项证据来源就是这两份文档。
        await PatchTwoAsync("chapter-0001", "volume-outline", "author-both");
        var continuity = CreateContinuity(NovelModelStatus.Unavailable("no-model"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "统一称谓"));
        var item = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0002");
        Assert.Equal(ImpactState.Uncovered, item.State);
        Assert.Contains(item.EvidenceSources, source => source.DocumentId == "volume-outline");

        // 只审了 chapter-0002 的报告（没有任何未扫区）：它根本没读过 volume-outline。
        _model.Reply("[]");
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var narrow = await CreateReview().ReviewAsync("review-narrow", Caller, ScopeFor(snapshot, "chapter-0002"));
        Assert.True(narrow.CoverageComplete, narrow.Coverage);
        Assert.DoesNotContain("volume-outline", narrow.ReadSet.Select(reference => reference.DocumentId));

        var rejected = await continuity.RecordVerificationAsync(
            "verify-narrow", Caller, _bookId, "main",
            new VerificationRecord(
                "v-narrow", item.Id, "chapter-0002", snapshot.DocumentRevisions["chapter-0002"],
                [new NovelDocumentRef("chapter-0002", snapshot.DocumentRevisions["chapter-0002"])],
                Passed: true, ReviewReportId: narrow.ReportId));

        Assert.NotEqual(ImpactState.Synchronized, rejected.State);
        Assert.Equal(
            "verification-rejected:review-report-missing-evidence:chapter-0001", rejected.Reason);

        // 对照：同一份快照、读过全部证据来源的报告可以清账（修复没有把合法清账一起挡掉）。
        _model.Reply("[]");
        var wide = await CreateReview().ReviewAsync(
            "review-wide", Caller, ScopeFor(snapshot, "chapter-0001", "chapter-0002", "volume-outline"));
        Assert.True(wide.CoverageComplete, wide.Coverage);
        var cleared = await continuity.RecordVerificationAsync(
            "verify-wide", Caller, _bookId, "main",
            new VerificationRecord(
                "v-wide", item.Id, "chapter-0002", snapshot.DocumentRevisions["chapter-0002"],
                [new NovelDocumentRef("chapter-0002", snapshot.DocumentRevisions["chapter-0002"])],
                Passed: true, ReviewReportId: wide.ReportId));
        Assert.Equal(ImpactState.Synchronized, cleared.State);
        Assert.Equal("verified:v-wide", cleared.Reason);
    }

    [Fact]
    public async Task ClearingARepairedItemPinsTheLedgerToTheVerifiedRevision()
    {
        // 账项在 chapter-0002 r1 时建账；之后作者把 chapter-0002 修到 r2（修稿已落盘）。
        await PatchTwoAsync("chapter-0001", "volume-outline", "edit-1");
        _model.Reply("[]");
        var continuity = CreateContinuity(NovelModelStatus.AvailableOn("test", "review"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "统一称谓"));
        var item = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0002");
        await PatchTwoAsync("chapter-0002", "chapter-0001", "repair");

        _model.Reply("[]");
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var report = await CreateReview().ReviewAsync(
            "review-wide", Caller, ScopeFor(snapshot, "chapter-0001", "chapter-0002", "volume-outline"));
        var cleared = await continuity.VerifyFromReviewAsync(
            "verify-wide", Caller, _bookId, "main", item.Id, report.ReportId);
        Assert.Equal(ImpactState.Synchronized, cleared.State);

        // 清账把账项钉在已验证修订上：立刻重读仍是已同步（修复前这里会读成“待复核”）。
        var afterClear = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0002");
        Assert.Equal(ImpactState.Synchronized, afterClear.State);
        Assert.NotEqual("evidence-changed-recheck-required", afterClear.Reason);

        // 钉住不等于永久放行：目标文档再前进一次就必须重新复核（旧“通过”不能复用）。
        await PatchTwoAsync("chapter-0002", "volume-outline", "later");
        var afterLater = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0002");
        Assert.Equal(ImpactState.NeedsVerification, afterLater.State);
        Assert.Equal("evidence-changed-recheck-required", afterLater.Reason);
    }

    [Fact]
    public async Task WaivingARepairedItemPinsTheWaiverToTheCurrentRevision()
    {
        // 账项在 chapter-0002 r1 时建账；之后作者把 chapter-0002 修到 r2（修稿已落盘），再豁免。
        await PatchTwoAsync("chapter-0001", "volume-outline", "edit-1");
        _model.Reply("[]");
        var continuity = CreateContinuity(NovelModelStatus.AvailableOn("test", "review"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "统一称谓"));
        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id);
        await PatchTwoAsync("chapter-0002", "chapter-0001", "repair");
        var repairedSnapshot = await _fixture.SnapshotAsync(_bookId);

        foreach (var item in items)
        {
            // 豁免带回作者看到的目标修订（这里就是刚读到的 repairedSnapshot）。
            var waived = await continuity.WaiveAsync(
                $"waive-{item.Id}", Caller, _bookId, "main", item.Id, "这处改动作者认可",
                repairedSnapshot.DocumentRevisions[item.TargetDocumentId]);
            Assert.Equal(ImpactState.Waived, waived.State);
        }

        // 目标不再变化时豁免保持生效，改动集能关闭（修复前读路径立刻把它降级成待复核）。
        var afterWaive = await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id);
        foreach (var item in afterWaive)
        {
            Assert.True(
                item.State == ImpactState.Waived && item.Reason != "evidence-changed-recheck-required",
                $"{item.TargetDocumentId} 豁免后应保持已豁免，实际是 {item.State}（{item.Reason}）");
        }
        Assert.DoesNotContain(
            await continuity.GetOutstandingAsync(Caller, _bookId, "main"),
            candidate => candidate.Id == changeSet.Id);

        // 豁免把账项钉在**写豁免时的目标修订**上（修复前停在建账修订）。
        foreach (var item in afterWaive)
        {
            Assert.Equal(repairedSnapshot.DocumentRevisions[item.TargetDocumentId], item.BaselineRevision);
        }

        // 钉住不等于永久屏蔽：目标再前进一次，豁免立刻失效待复核。
        await PatchTwoAsync("chapter-0002", "volume-outline", "later");
        var afterLater = await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id);
        Assert.Contains(afterLater, item => item.TargetDocumentId == "chapter-0002"
            && item.State == ImpactState.NeedsVerification
            && item.Reason == "evidence-changed-recheck-required");
    }

    [Fact]
    public async Task WaivingWithAStaleTargetRevisionIsRejectedAndLeavesTheLedgerAlone()
    {
        // 作者看着账项（chapter-0001 在 r1）：读到账项之后，后台批次或别的会话把目标改到 r2。
        // 账项的 CAS 只护账项本身，护不住文档修订——豁免必须带回作者看到的修订，否则 r2 会被一起豁免。
        await PatchTwoAsync("chapter-0001", "volume-outline", "edit-1");
        _model.Reply("[]");
        var continuity = CreateContinuity(NovelModelStatus.AvailableOn("test", "review"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "统一称谓"));
        var item = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0001");
        var seenRevision = item.BaselineRevision;
        var recordBefore = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.ImpactItem, item.Id, _fixture.Scope, _fixture.Author);

        await PatchTwoAsync("chapter-0001", "volume-outline", "edit-after-read");
        var movedRevision = (await _fixture.SnapshotAsync(_bookId)).DocumentRevisions["chapter-0001"];
        Assert.NotEqual(seenRevision, movedRevision);

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.WaiveAsync(
                "waive-stale", Caller, _bookId, "main", item.Id, "这处改动作者认可", seenRevision));
        Assert.Equal(NovelErrorCodes.StaleRevision, failure.Failure.Code);

        // 不写豁免记录、账项记录逐字未变（没把作者没看过的那一版一起豁免）。
        Assert.Null(await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.Waiver, $"{item.Id}:waive", _fixture.Scope, _fixture.Author));
        var recordAfter = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.ImpactItem, item.Id, _fixture.Scope, _fixture.Author);
        Assert.Equal(recordBefore!.BodyJson, recordAfter!.BodyJson);

        // 刷新后按作者此刻真正看到的修订豁免：钉到该修订，且目标不再变化时保持生效。
        var waived = await continuity.WaiveAsync(
            "waive-fresh", Caller, _bookId, "main", item.Id, "这处改动作者认可", movedRevision);
        Assert.Equal(ImpactState.Waived, waived.State);
        Assert.Equal(movedRevision, waived.BaselineRevision);
        var reread = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.Id == item.Id);
        Assert.Equal(ImpactState.Waived, reread.State);
        Assert.Equal(movedRevision, reread.BaselineRevision);
    }

    [Fact]
    public async Task VerifyFromReview_UnknownReportIsRejectedAndLeavesTheLedgerAlone()
    {
        var continuity = CreateContinuity(NovelModelStatus.Unavailable("no-model"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "统一称谓"));
        var item = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0001");

        // 清账入口只接受**持久化**报告：自造报告 id 在这里就失败，不会写入任何验证记录。
        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.VerifyFromReviewAsync(
                "verify-missing", Caller, _bookId, "main", item.Id, "report-does-not-exist"));
        Assert.Equal(NovelErrorCodes.NotFound, failure.Failure.Code);

        var after = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0001");
        Assert.Equal(item.State, after.State);
        Assert.Equal(item.Reason, after.Reason);
        Assert.Null(after.VerificationId);
    }

    [Fact]
    public async Task RepairPlan_SemanticCoverageCompleteIsFalseWhenTheScanNeverRan()
    {
        var continuity = CreateContinuity(NovelModelStatus.Unavailable("no-model"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "统一称谓"));
        var plan = await continuity.PlanRepairAsync("plan-1", Caller, _bookId, "main", changeSet.Id);

        // 模型缺席：所有语义账项都是 Uncovered（semantic-scan-unavailable）。
        Assert.Contains(plan.UncoveredItems, item =>
            item.TargetDocumentId == "chapter-0002" && item.Reason == "semantic-scan-unavailable");
        Assert.False(plan.SemanticCoverageComplete);
    }

    [Fact]
    public async Task RepairPlan_SemanticCoverageIsCompleteOnlyWhenTheScanActuallyRan()
    {
        // 模型跑完但没有任何候选：“查过、没命中”不是覆盖缺口（账项仍要由验证或豁免清掉）。
        _model.Reply("[]");
        var continuity = CreateContinuity(NovelModelStatus.AvailableOn("test", "continuity"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "统一称谓"));
        var plan = await continuity.PlanRepairAsync("plan-1", Caller, _bookId, "main", changeSet.Id);

        var uncovered = plan.UncoveredItems.Single(item => item.TargetDocumentId == "chapter-0002");
        Assert.Equal("semantic-scan-no-match", uncovered.Reason);
        Assert.Equal(ImpactState.Uncovered, uncovered.State);
        Assert.True(plan.SemanticCoverageComplete);
    }

    [Fact]
    public async Task RepairPlan_ForgedCandidateIsReportedAsUnverifiableNotAsNoMatch()
    {
        // 模型声称影响了 volume-outline，但引用的块在快照里不存在（伪造来源）。
        _model.Reply(JsonSerializer.Serialize(new[]
        {
            new
            {
                documentId = "volume-outline",
                blockId = "no-such-block",
                reason = "设定变化波及此章",
            },
        }));
        var continuity = CreateContinuity(NovelModelStatus.AvailableOn("test", "continuity"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "统一称谓"));
        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id);

        var target = items.Single(item => item.TargetDocumentId == "volume-outline");
        Assert.Equal(ImpactState.Uncovered, target.State);
        Assert.Equal("semantic-candidate-unverifiable", target.Reason);

        var plan = await continuity.PlanRepairAsync("plan-1", Caller, _bookId, "main", changeSet.Id);
        // 被丢弃的候选不是“查过没命中”：它让语义覆盖不完整。
        Assert.False(plan.SemanticCoverageComplete);

        // 可重扫升级：新 requestId 的扫描给出可定位引用后，账项变成待修而不是继续 Uncovered。
        _model.Reply(JsonSerializer.Serialize(new[]
        {
            new
            {
                documentId = "volume-outline",
                blockId = "body",
                reason = "设定变化波及此章",
            },
        }));
        await continuity.AnalyzeImpactAsync(
            "impact-2", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "统一称谓"));
        var rescanned = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(item => item.TargetDocumentId == "volume-outline");
        Assert.Equal(ImpactState.NeedsEdit, rescanned.State);
        Assert.Equal(DependencyKind.SemanticCandidate, rescanned.DependencyKind);
    }
}
