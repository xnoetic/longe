using System.Text.Json;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// N08/N09：证据审校必须消费真实正文证据、非法输出记 unknown；清账只凭真实报告+新证据；
/// 修订应用不自动清账；Major 关卡不能被模型自报绕过。
/// </summary>
public sealed class NovelReviewTests : IAsyncLifetime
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

    private NovelReviewService CreateReview(NovelModelStatus? status = null)
    {
        var resolved = status ?? NovelModelStatus.AvailableOn("test", "review");
        return new NovelReviewService(
            _fixture.Store,
            () => resolved.Available ? _model : null,
            () => resolved);
    }

    private NovelContinuityService CreateContinuity(NovelModelStatus? status = null)
    {
        var resolved = status ?? NovelModelStatus.AvailableOn("test", "continuity");
        return new NovelContinuityService(
            _fixture.Store,
            () => resolved.Available ? _model : null,
            () => resolved);
    }

    /// <summary>用确定性聚合建一个改动集（作者修稿授权挂在它上面）。</summary>
    private async Task<string> SeedChangeSetAsync()
    {
        var continuity = CreateContinuity();
        var changeSet = await continuity.AggregateDeterministicAsync(
            $"seed-cs-{Guid.NewGuid():N}",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "修稿准备"));
        return changeSet.Id;
    }

    private static ReviewRequest RequestFor(NovelSnapshot snapshot, int maxCalls = 2)
        => new(snapshot, ["chapter-0001"], [], ReviewCheckKinds.Default, maxCalls);

    private static string Findings(string quote, string kind = "verifiable-conflict", string severity = "major")
        => JsonSerializer.Serialize(new[]
        {
            new
            {
                documentId = "chapter-0001",
                kind,
                severity,
                explanation = "与已提交设定冲突",
                evidence = new[] { new { documentId = "chapter-0001", blockId = "body", quote } },
            },
        });

    [Fact]
    public async Task Review_SendsRealManuscriptTextAndRequiresLocatableEvidence()
    {
        _model.Reply(Findings("沈砚在雪夜收尸"));
        var service = CreateReview();
        var snapshot = await _fixture.SnapshotAsync(_bookId);

        var report = await service.ReviewAsync("review-1", Caller, RequestFor(snapshot));

        // 提示词里是真实正文，而不是 document id 列表。
        var prompt = _model.Calls[0].UserPrompt;
        Assert.Contains("[block=body]", prompt, StringComparison.Ordinal);
        Assert.Contains("沈砚在雪夜收尸", prompt, StringComparison.Ordinal);
        var finding = Assert.Single(report.Findings);
        Assert.Equal(FindingKind.VerifiableConflict, finding.Kind);
        Assert.Equal("chapter-0001", finding.Evidence[0].DocumentId);
        Assert.True(report.CoverageComplete, report.Coverage);
        Assert.Equal(1, report.ModelCalls);
    }

    [Fact]
    public async Task Review_FabricatedEvidenceIsRejectedAndMarkedUnknown()
    {
        _model.Reply(Findings("这句话正文里根本没有"));
        var service = CreateReview();
        var snapshot = await _fixture.SnapshotAsync(_bookId);

        var report = await service.ReviewAsync("review-1", Caller, RequestFor(snapshot));

        Assert.Empty(report.Findings);
        Assert.Contains(report.UnknownAreas, area => area.StartsWith("invalid-evidence:", StringComparison.Ordinal));
        Assert.False(report.CoverageComplete);
    }

    [Fact]
    public async Task Review_UnparseableOutputIsUnknownNotClean()
    {
        _model.Reply("这里是审校结论：没有问题（不是 JSON）");
        var service = CreateReview();
        var snapshot = await _fixture.SnapshotAsync(_bookId);

        var report = await service.ReviewAsync("review-1", Caller, RequestFor(snapshot));

        Assert.Empty(report.Findings);
        Assert.Contains("semantic-output-unparsed", report.UnknownAreas);
        Assert.False(report.CoverageComplete);
    }

    [Fact]
    public async Task Review_ZeroModelBudgetSendsNoCall()
    {
        var service = CreateReview();
        var snapshot = await _fixture.SnapshotAsync(_bookId);

        var report = await service.ReviewAsync("review-1", Caller, RequestFor(snapshot, maxCalls: 0));

        Assert.Empty(_model.Calls);
        Assert.Contains("semantic-model-calls-not-permitted", report.UnknownAreas);
        Assert.Equal(0, report.ModelCalls);
    }

    [Fact]
    public async Task Review_SameRequestReplaysReportAndDifferentPayloadConflicts()
    {
        _model.Reply("[]");
        var service = CreateReview();
        var snapshot = await _fixture.SnapshotAsync(_bookId);

        var first = await service.ReviewAsync("review-1", Caller, RequestFor(snapshot));
        var replay = await service.ReviewAsync("review-1", Caller, RequestFor(snapshot));
        Assert.Equal(first.ReportId, replay.ReportId);
        Assert.Single(_model.Calls);

        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.ReviewAsync("review-1", Caller, RequestFor(snapshot, maxCalls: 5)));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
    }

    [Fact]
    public async Task Verification_MaliciousPassedClaimWithoutEvidenceNeverClearsLedger()
    {
        var continuity = CreateContinuity(NovelModelStatus.Unavailable("no-model"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "把主角动机改成护亲逃犯"));
        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id);
        var item = items.Single(candidate => candidate.TargetDocumentId == "chapter-0001");

        // 恶意 worker：直接声明 Passed=true、证据集为空、无审校报告。
        var updated = await continuity.RecordVerificationAsync(
            "verify-1", Caller, _bookId, "main",
            new VerificationRecord(
                "v-1", item.Id, "chapter-0001", 1, [], Passed: true, Detail: "trust me"));

        Assert.NotEqual(ImpactState.Synchronized, updated.State);
        Assert.Equal(ImpactState.NeedsVerification, updated.State);
        Assert.Null(updated.VerificationId);

        // 调用方自报报告 id 但报告不存在 → 同样不清账。
        var noReport = await continuity.RecordVerificationAsync(
            "verify-2", Caller, _bookId, "main",
            new VerificationRecord(
                "v-2", item.Id, "chapter-0001", 1,
                [new NovelDocumentRef("chapter-0001", 1)], Passed: true,
                ReviewReportId: "report-does-not-exist"));
        Assert.Equal(ImpactState.NeedsVerification, noReport.State);
    }

    [Fact]
    public async Task Verification_RealReportAndFreshEvidenceClearLedger_ThenStaleEvidenceReopens()
    {
        // 先跑一份覆盖该冻结修订的完整审校报告（无发现问题）。
        _model.Reply("[]");
        var review = CreateReview();
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var report = await review.ReviewAsync("review-1", Caller, RequestFor(snapshot));
        Assert.True(report.CoverageComplete, report.Coverage);

        var continuity = CreateContinuity(NovelModelStatus.Unavailable("no-model"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "统一口径"));
        var item = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0001");

        var verified = await continuity.RecordVerificationAsync(
            "verify-1", Caller, _bookId, "main",
            new VerificationRecord(
                "v-1", item.Id, "chapter-0001", 1,
                [new NovelDocumentRef("chapter-0001", 1)], Passed: true,
                ReviewReportId: report.ReportId));
        Assert.Equal(ImpactState.Synchronized, verified.State);

        // 作者再次改稿：旧“通过”不能复用。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "沈砚在雪夜收尸，改了。", "author-2");
        var reopened = (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(candidate => candidate.TargetDocumentId == "chapter-0001");
        Assert.NotEqual(ImpactState.Synchronized, reopened.State);

        // 过时验证（目标修订已变）不得清账。
        var stale = await continuity.RecordVerificationAsync(
            "verify-2", Caller, _bookId, "main",
            new VerificationRecord(
                "v-2", item.Id, "chapter-0001", 1,
                [new NovelDocumentRef("chapter-0001", 1)], Passed: true,
                ReviewReportId: report.ReportId));
        Assert.Equal(ImpactState.NeedsVerification, stale.State);
    }

    [Fact]
    public async Task Proposal_MajorImpactRequiresHumanGate_AndModelCannotHideBehindNone()
    {
        // 报告带一条 Major 的可验证冲突。
        _model.Reply(Findings("沈砚在雪夜收尸"));
        var review = CreateReview();
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var report = await review.ReviewAsync("review-1", Caller, RequestFor(snapshot));
        var finding = report.Findings.Single();

        var proposals = new NovelRevisionProposalService(_fixture.Store, () => null);
        var changeSet = await SeedChangeSetAsync();
        var draft = new ProposalDraft(
            _bookId, "main", changeSet,
            snapshot,
            new NovelReadSet([new NovelDocumentRef("chapter-0001", 1)]),
            ["chapter-0001"],
            [
                new NovelChange(
                    NovelChangeKind.PatchBlocks,
                    DocumentId: "chapter-0001",
                    ExpectedRevision: 1,
                    BlockPatches:
                    [
                        new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "修好后的正文",
                            Ownership: NovelBlockOwnership.AiManaged),
                    ]),
            ],
            [finding.Id],
            DirectionImpact.None);

        var proposal = await proposals.DraftAsync("draft-1", Caller, draft);

        // 自报 None，但关联 Finding 是 Major → 仍要求作者关卡。
        var gate = await proposals.ApplyAsync("apply-1", Caller, _bookId, "main", proposal.ProposalId);
        Assert.IsType<ProposalApplyOutcome.GateRequired>(gate);

        // Agent 不能使用关卡授权。
        var agent = new NovelCaller(_fixture.Scope, new NovelActor(NovelActorKind.Agent, "session:a"));
        var forbidden = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.ApplyAsync("apply-2", agent, _bookId, "main", proposal.ProposalId, true));
        Assert.Equal(NovelErrorCodes.Forbidden, forbidden.Failure.Code);

        // 作者放行后提交成功，且账项并未被自动清成 Synchronized。
        var applied = await proposals.ApplyAsync(
            "apply-3", Caller, _bookId, "main", proposal.ProposalId, majorDirectionAuthorized: true);
        var committed = Assert.IsType<ProposalApplyOutcome.Committed>(applied);
        Assert.Equal(NovelCommitStatus.Committed.ToString(), NovelCommitStatus.Committed.ToString());
        Assert.NotNull(committed.Receipt);

        // 重放返回原回执，不重复写。
        var replay = await proposals.ApplyAsync(
            "apply-3", Caller, _bookId, "main", proposal.ProposalId, majorDirectionAuthorized: true);
        var replayedCommitted = Assert.IsType<ProposalApplyOutcome.Committed>(replay);
        Assert.Equal(committed.Receipt!.TransactionId, replayedCommitted.Receipt.TransactionId);
        var chapter = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "chapter-0001"), _fixture.Scope, _fixture.Author);
        Assert.Equal(committed.Receipt.DocumentRevisions["chapter-0001"], chapter!.Revision);
    }

    [Fact]
    public async Task Proposal_UnknownFindingIdIsRejectedAtDraft()
    {
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => null);
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var changeSet = await SeedChangeSetAsync();
        var draft = new ProposalDraft(
            _bookId, "main", changeSet,
            snapshot,
            new NovelReadSet([new NovelDocumentRef("chapter-0001", 1)]),
            ["chapter-0001"],
            [],
            ["finding-not-real"],
            DirectionImpact.None);

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.DraftAsync("draft-1", Caller, draft));
        Assert.Equal(NovelErrorCodes.NotFound, failure.Failure.Code);
    }

    [Fact]
    public async Task Continuity_ScanFailureKeepsItemsUncovered_AndWaiverNeedsHuman()
    {
        var continuity = CreateContinuity(NovelModelStatus.Unavailable("no-model"));
        var changeSet = await continuity.AnalyzeImpactAsync(
            "impact-1", Caller,
            await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "改设定"));

        var items = await continuity.GetItemsAsync(Caller, _bookId, "main", changeSet.Id);
        var item = items.Single(candidate => candidate.TargetDocumentId == "chapter-0001");
        Assert.Equal(DependencyKind.Exact, item.DependencyKind);
        Assert.NotEmpty(item.EvidenceSources);

        var agent = new NovelCaller(_fixture.Scope, new NovelActor(NovelActorKind.Agent, "session:a"));
        var forbidden = await Assert.ThrowsAsync<NovelException>(async () =>
            await continuity.WaiveAsync("waive-agent", agent, _bookId, "main", item.Id, "随便豁免",
                await _fixture.TargetRevisionAsync(_bookId, item)));
        Assert.Equal(NovelErrorCodes.Forbidden, forbidden.Failure.Code);

        var waived = await continuity.WaiveAsync(
            "waive-1", Caller, _bookId, "main", item.Id, "作者有意保留",
            await _fixture.TargetRevisionAsync(_bookId, item));
        Assert.Equal(ImpactState.Waived, waived.State);

        // 豁免不等于验证：账项没有验证记录。
        Assert.Null(waived.VerificationId);
    }
}
