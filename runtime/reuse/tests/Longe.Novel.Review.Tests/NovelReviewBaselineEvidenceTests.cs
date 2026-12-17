using System.Text.Json;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// #1118：审校证据的接受面必须覆盖“报告钉住的作者基线（契约/正史）”，
/// 同时发现仍必须锚定在被审正文。
/// </summary>
/// <remarks>
/// 修复前的缺陷（早先一次真实试跑的第 2–4 章暴露）：模型把创作契约条款列进 evidence 时，
/// <c>NovelReviewService.ValidateFinding</c> 只认本次扫描集合（只有被审那一章），
/// 于是整条发现被丢弃，报告只在 <c>unknownAreas</c> 留一笔
/// <c>invalid-evidence:unknown-document:creative-contract</c>——最该报的“违反创作契约”类发现
/// 因此消失，而且作者无法区分“真没查到”和“证据格式被拒”。
/// 回放用的正文、契约与应答都是手写的合成样例（<c>Fixtures/review-sample/</c>），
/// 模仿那次试跑里见过的应答形态。
/// </remarks>
public sealed class NovelReviewBaselineEvidenceTests : IAsyncLifetime
{
    private const string ContractId = "creative-contract";
    private const string ContractBlock = "contract-body";
    private const string ChapterId = "chapter-0003";

    private ReviewFixture _fixture = null!;
    private ReviewScriptedModel _model = null!;
    private string _bookId = string.Empty;

    private NovelCaller Caller => _fixture.Caller;

    public async Task InitializeAsync()
    {
        _fixture = await ReviewFixture.CreateAsync();
        _model = new ReviewScriptedModel();
        _bookId = await SeedContractBookAsync();
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    /// <summary>建一本“契约已钉住 r2、正文已有一章”的书。</summary>
    private async Task<string> SeedContractBookAsync()
    {
        var book = await _fixture.Store.CreateBookAsync(
            new NovelCreateBookRequest("open-1118", "雪落长街"),
            _fixture.Scope,
            _fixture.Author);
        await _fixture.WriteChapterAsync(
            book.BookId, ChapterId, "第三章", "沈砚在雪夜收尸。", "seed-chapter-r1");
        await _fixture.PinContractAsync(
            book.BookId, ContractId, "契约草稿：条款待定。", ReviewSampleFixture.ContractR2);
        return book.BookId;
    }

    private NovelReviewService CreateReview()
        => new(
            _fixture.Store,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "review"));

    private async Task<ReviewReport> ReviewAsync(string requestId, params string[] scopeDocumentIds)
    {
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        return await CreateReview().ReviewAsync(
            requestId,
            Caller,
            new ReviewRequest(
                snapshot,
                scopeDocumentIds.Length == 0 ? [ChapterId] : scopeDocumentIds,
                [],
                ReviewCheckKinds.Default,
                MaxModelCalls: 1));
    }

    private static string Envelope(params object[] evidence)
        => JsonSerializer.Serialize(new[]
        {
            new
            {
                documentId = ChapterId,
                kind = "verifiable-conflict",
                severity = "major",
                explanation = "撤站的期限是正文自己加的，契约里没有这条线",
                evidence,
            },
        });

    private static object Evidence(string documentId, string blockId, string quote)
        => new { documentId, blockId, quote };

    [Fact]
    public async Task Review_ContractClauseEvidenceIsAcceptedAlongsideManuscriptEvidence()
    {
        // 早先试跑里模型就是这样给的：正文句子 + 契约条款作依据。
        _model.Reply(Envelope(
            Evidence(ContractId, ContractBlock, "故事承诺：一个刚到海岛气象站的年轻观测员"),
            Evidence(ChapterId, "body", "沈砚在雪夜收尸")));

        var report = await ReviewAsync("review-contract-mixed");

        var finding = Assert.Single(report.Findings);
        Assert.DoesNotContain(
            report.UnknownAreas, area => area.Contains("unknown-document", StringComparison.Ordinal));
        Assert.True(report.CoverageComplete, report.Coverage);

        // 正文证据仍是“正文引用”，契约引用单独记，不进修订提案目标。
        Assert.Equal([ChapterId], finding.Evidence.Select(reference => reference.DocumentId));
        var baseline = Assert.Single(finding.EffectiveBaselineEvidence);
        Assert.Equal(ContractId, baseline.DocumentId);
        Assert.Equal(ContractBlock, baseline.BlockId);

        // 契约引用必须钉在**报告钉住的基线修订**（r2），不是 head。
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        Assert.Equal(2, baseline.Revision);
        Assert.Equal(snapshot.IntentRevision?.Revision, baseline.Revision);

        // 被采纳的发现里绝不出现被拒清单。
        Assert.Empty(report.EffectiveRejectedFindings);
    }

    [Fact]
    public async Task Review_BaselineEvidenceUsesPinnedRevisionNotHead()
    {
        // 契约 head 前进到 r3（正文改写），钉住的仍是 r2：证据必须按 r2 解析。
        await _fixture.AdvanceContractHeadAsync(
            _bookId, ContractId, "# 创作契约\n\n- 契约修订：r3（改写，承诺句已换）\n", "contract-head-r3");
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        Assert.Equal(2, snapshot.IntentRevision!.Revision);
        Assert.Equal(3, snapshot.DocumentRevisions[ContractId]);

        // r2 才有的句子接受；r3 才有的句子按 quote-mismatch 拒绝（证明不是拿 head 校验）。
        _model.Reply(Envelope(
            Evidence(ContractId, ContractBlock, "故事承诺：一个刚到海岛气象站的年轻观测员"),
            Evidence(ChapterId, "body", "沈砚在雪夜收尸")));
        var accepted = await ReviewAsync("review-pinned-r2");
        var acceptedFinding = Assert.Single(accepted.Findings);
        var baseline = Assert.Single(acceptedFinding.EffectiveBaselineEvidence);
        Assert.Equal(2, baseline.Revision);

        _model.Reply(Envelope(
            Evidence(ContractId, ContractBlock, "承诺句已换"),
            Evidence(ChapterId, "body", "沈砚在雪夜收尸")));
        var rejected = await ReviewAsync("review-pinned-r2-mismatch");
        Assert.Empty(rejected.Findings);
        Assert.Contains(
            "invalid-evidence:quote-mismatch:creative-contract/contract-body", rejected.UnknownAreas);
    }

    [Fact]
    public async Task Review_BaselineOnlyFindingIsRejectedAsBaselineOnly()
    {
        // 只有契约引用（没有一条指向被审正文）：整条拒绝，并且原因说得清。
        _model.Reply(Envelope(
            Evidence(ContractId, ContractBlock, "故事承诺：一个刚到海岛气象站的年轻观测员")));

        var report = await ReviewAsync("review-baseline-only");

        Assert.Empty(report.Findings);
        Assert.Contains($"invalid-evidence:baseline-only:{ContractId}", report.UnknownAreas);
        Assert.False(report.CoverageComplete);
        var rejected = Assert.Single(report.EffectiveRejectedFindings);
        // 原因指向被引用的基线文档；DocumentId 保留模型自报的锚点（便于回指原始应答）。
        Assert.Equal($"invalid-evidence:baseline-only:{ContractId}", rejected.Reason);
        Assert.Equal(ChapterId, rejected.DocumentId);
        Assert.Equal("verifiable-conflict", rejected.Kind);
    }

    [Fact]
    public async Task Review_BaselineEvidenceStillNeedsLocatableBlockAndQuote()
    {
        _model.Reply(Envelope(
            Evidence(ContractId, "no-such-block", "故事承诺"),
            Evidence(ChapterId, "body", "沈砚在雪夜收尸")));
        var unknownBlock = await ReviewAsync("review-baseline-bad-block");
        Assert.Empty(unknownBlock.Findings);
        Assert.Contains(
            "invalid-evidence:unknown-block:creative-contract/no-such-block", unknownBlock.UnknownAreas);

        _model.Reply(Envelope(
            Evidence(ContractId, ContractBlock, "契约里根本没有这句话"),
            Evidence(ChapterId, "body", "沈砚在雪夜收尸")));
        var badQuote = await ReviewAsync("review-baseline-bad-quote");
        Assert.Empty(badQuote.Findings);
        Assert.Contains(
            "invalid-evidence:quote-mismatch:creative-contract/contract-body", badQuote.UnknownAreas);
        Assert.Single(badQuote.EffectiveRejectedFindings);
    }

    [Fact]
    public async Task Review_DocumentOutsideScanSetAndBaselinesIsStillRejected()
    {
        // 基线之外、扫描集合之外的文档仍不许当证据（别把“放宽”变成“什么都认”）。
        await _fixture.CreateWorldDocumentAsync(
            _bookId, "volume-outline", "卷纲", "第一卷：雪夜。", "seed-outline");
        _model.Reply(Envelope(
            Evidence("volume-outline", "contract-body", "第一卷：雪夜。"),
            Evidence(ChapterId, "body", "沈砚在雪夜收尸")));

        var report = await ReviewAsync("review-foreign-doc");

        Assert.Empty(report.Findings);
        Assert.Contains("invalid-evidence:unknown-document:volume-outline", report.UnknownAreas);
    }

    [Fact]
    public async Task Review_MixedFindingsKeepRejectedOnesReadable()
    {
        // 同一批里：一条可采纳、一条只有基线证据。被拒的那条必须在报告里留下可读原因，
        // 不能只剩一个 unknownAreas 代码。
        _model.Reply(JsonSerializer.Serialize(new object[]
        {
            new
            {
                documentId = ChapterId,
                kind = "verifiable-conflict",
                severity = "major",
                explanation = "撤站的期限是正文自己加的，契约里没有这条线",
                evidence = new object[]
                {
                    Evidence(ContractId, ContractBlock, "故事承诺：一个刚到海岛气象站的年轻观测员"),
                    Evidence(ChapterId, "body", "沈砚在雪夜收尸"),
                },
            },
            new
            {
                documentId = ContractId,
                kind = "needs-confirmation",
                severity = "minor",
                explanation = "契约正文写 r1，而基线标注 r2，需确认是否残留",
                evidence = new object[] { Evidence(ContractId, ContractBlock, "契约修订：r1") },
            },
        }));

        var report = await ReviewAsync("review-mixed");

        Assert.Single(report.Findings);
        var rejected = Assert.Single(report.EffectiveRejectedFindings);
        Assert.Equal(2, rejected.Ordinal);
        Assert.Equal($"invalid-evidence:baseline-only:{ContractId}", rejected.Reason);
        Assert.Contains("契约正文写 r1", rejected.Explanation, StringComparison.Ordinal);
        // 覆盖不完整照实记（不因为“多接受了一种证据”就谎报全绿）。
        Assert.False(report.CoverageComplete);
        Assert.Contains(
            report.UnknownAreas,
            area => area.StartsWith("invalid-evidence:baseline-only:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replay_SampleChapterThreeAdoptsTheContractCitingFinding()
    {
        // 第 3 章 r1 的样例应答：3 条发现，第 3 条同时引用契约条款与正文。
        await _fixture.WriteChapterAsync(
            _bookId, ChapterId, "第三章", ReviewSampleFixture.Chapter(ChapterId, 1), "replay-ch3-r1");
        _model.Reply(ReviewSampleFixture.Response(ChapterId, 1));

        var report = await ReviewAsync("review-replay-ch3-r1");

        Assert.DoesNotContain(
            report.UnknownAreas, area => area.Contains("unknown-document", StringComparison.Ordinal));
        Assert.Equal(3, report.Findings.Count);
        Assert.True(report.CoverageComplete, report.Coverage);
        var contractCiting = report.Findings[2];
        Assert.Equal(FindingKind.NeedsConfirmation, contractCiting.Kind);
        Assert.Equal(2, contractCiting.EffectiveBaselineEvidence.Count);
        Assert.All(
            contractCiting.EffectiveBaselineEvidence,
            reference => Assert.Equal(2, reference.Revision));
        Assert.Equal([ChapterId, ChapterId], contractCiting.Evidence.Select(reference => reference.DocumentId));
        Assert.Empty(report.EffectiveRejectedFindings);
    }

    [Fact]
    public async Task Report_LegacyRecordWithoutNewFieldsIsStillReadable()
    {
        // 旧记录（#1118 之前写入）没有 baselineEvidence / rejectedFindings：必须照样可读，
        // 缺失即“没有这类证据/没有被拒发现”，不能变成解析失败。
        const string legacyReportId = "report-legacy-1118";
        var legacyBody = """
        {"requestId":"legacy-request","fingerprint":"legacy-fingerprint","report":{
        "reportId":"report-legacy-1118",
        "inputSnapshot":{"bookId":"legacy-book","branchId":"main","revision":1,
          "documentRevisions":{"chapter-0003":1},"canonRevision":null,"intentRevision":null,
          "capturedAt":"2026-11-01T00:00:00+00:00"},
        "scannedDocumentIds":["chapter-0003"],"unscannedDocumentIds":[],
        "readSet":[{"documentId":"chapter-0003","revision":1}],
        "findings":[{"id":"f-report-legacy-1118-1","reportId":"report-legacy-1118",
          "kind":1,"severity":1,
          "evidence":[{"documentId":"chapter-0003","blockId":"body","revision":1,
            "span":null,"quoteHash":null}],
          "explanation":"旧记录里的发现","missingEvidence":[],"status":0}],
        "coverage":"1/1 文档已查","unknownAreas":[],"ruleVersion":"rules-1","modelVersion":null,
        "modelCalls":0,"checkedKinds":["rules","semantic","placeholder"],
        "baselines":{"canon":null,"intent":null}}}
        """;
        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "legacy-report-append",
                _bookId,
                "main",
                [
                    new NovelRecordChange(
                        NovelReviewRecordKinds.Report,
                        legacyReportId,
                        legacyBody,
                        CreateOnly: true),
                ]),
            _fixture.Scope,
            _fixture.Author);

        var report = await CreateReview().GetReportAsync(
            Caller, _bookId, "main", legacyReportId);

        Assert.Equal(legacyReportId, report.ReportId);
        var finding = Assert.Single(report.Findings);
        Assert.Empty(finding.EffectiveBaselineEvidence);
        Assert.Empty(report.EffectiveRejectedFindings);
        Assert.True(report.CoverageComplete, report.Coverage);
    }

    [Fact]
    public async Task Proposal_BaselineEvidenceNeverWidensTheRepairScope()
    {
        // 采纳一条“正文 + 契约”混合证据的发现：契约引用只能是参照，不能变成可改目标。
        _model.Reply(Envelope(
            Evidence(ContractId, ContractBlock, "故事承诺：一个刚到海岛气象站的年轻观测员"),
            Evidence(ChapterId, "body", "沈砚在雪夜收尸")));
        var report = await ReviewAsync("review-proposal-scope");
        var finding = Assert.Single(report.Findings);
        Assert.Single(finding.EffectiveBaselineEvidence);

        var continuity = new NovelContinuityService(
            _fixture.Store,
            () => null,
            () => NovelModelStatus.Unavailable("no-model"));
        var changeSet = await continuity.AggregateDeterministicAsync(
            "cs-baseline-evidence",
            Caller,
            await _fixture.ImpactRequestAsync(_bookId, ChapterId, "统一口径"));
        var changeSetRevision = (await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.ChangeSet, changeSet.Id,
            _fixture.Scope, Caller.Actor))!.Revision;

        // 作者只批准被审正文：契约文档不在修复范围内。
        await continuity.ApproveRepairScopeAsync(
            "approve-baseline-evidence",
            Caller,
            _bookId,
            "main",
            new NovelRepairScopeApproval(
                changeSet.Id, [ChapterId], AllowsPriorChapters: true, ExpectedRevision: changeSetRevision));

        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var contract = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", ContractId), _fixture.Scope, _fixture.Author);
        var proposals = new NovelRevisionProposalService(_fixture.Store, () => null);

        // 拿同一个 Finding 去改契约：仍被作者批准范围拦住（基线证据不扩大写权限）。
        var denied = await Assert.ThrowsAsync<NovelException>(async () =>
            await proposals.DraftAsync(
                "draft-contract",
                Caller,
                new ProposalDraft(
                    _bookId, "main", changeSet.Id, snapshot,
                    new NovelReadSet([new NovelDocumentRef(ChapterId, 1)]),
                    [ContractId],
                    [
                        new NovelChange(
                            NovelChangeKind.PatchBlocks,
                            DocumentId: ContractId,
                            ExpectedRevision: contract!.Revision,
                            BlockPatches:
                            [
                                new NovelBlockPatch(
                                    contract.Blocks[0].BlockId, NovelBlockPatchKind.Upsert,
                                    "契约被改写", Ownership: NovelBlockOwnership.AiManaged),
                            ]),
                    ],
                    [finding.Id],
                    DirectionImpact.None)));
        Assert.Equal(NovelErrorCodes.ScopeDenied, denied.Failure.Code);

        // 改正文则照常登记，且提案的写范围只含正文文档。
        var chapter = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", ChapterId), _fixture.Scope, _fixture.Author);
        var proposal = await proposals.DraftAsync(
            "draft-chapter",
            Caller,
            new ProposalDraft(
                _bookId, "main", changeSet.Id, snapshot,
                new NovelReadSet([new NovelDocumentRef(ChapterId, chapter!.Revision)]),
                [ChapterId],
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        DocumentId: ChapterId,
                        ExpectedRevision: chapter.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(
                                chapter.Blocks[0].BlockId, NovelBlockPatchKind.Upsert,
                                "交代撤站期限从哪儿来", Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                [finding.Id],
                DirectionImpact.None));
        Assert.Equal([ChapterId], proposal.ApprovedWriteScope.DocumentIds);
        Assert.DoesNotContain(ContractId, proposal.ApprovedWriteScope.DocumentIds);
    }

    [Fact]
    public async Task Replay_SampleChaptersTwoThreeFourMakeRejectionReasonsExplicit()
    {
        // 第 2 章：一条可定位的排版建议 + 一条只有契约证据的发现（仍拒，但原因改成 baseline-only）。
        await _fixture.WriteChapterAsync(
            _bookId, "chapter-0002", "第二章", ReviewSampleFixture.Chapter("chapter-0002", 1), "replay-ch2");
        _model.Reply(ReviewSampleFixture.Response("chapter-0002", 1));
        var chapterTwo = await ReviewAsync("review-replay-ch2", "chapter-0002");
        Assert.DoesNotContain(
            chapterTwo.UnknownAreas, area => area.Contains("unknown-document", StringComparison.Ordinal));
        Assert.Contains($"invalid-evidence:baseline-only:{ContractId}", chapterTwo.UnknownAreas);
        Assert.Single(chapterTwo.Findings);
        var rejectedTwo = Assert.Single(chapterTwo.EffectiveRejectedFindings);
        Assert.Equal(2, rejectedTwo.Ordinal);
        Assert.Equal($"invalid-evidence:baseline-only:{ContractId}", rejectedTwo.Reason);

        // 第 3 章 r2：引文失配的那条仍拒（证据照样严格），契约-only 那条改成 baseline-only。
        await _fixture.WriteChapterAsync(
            _bookId, ChapterId, "第三章",
            ReviewSampleFixture.Chapter(ChapterId, 1), "replay-ch3-r2-a");
        await _fixture.WriteChapterAsync(
            _bookId, ChapterId, "第三章", ReviewSampleFixture.Chapter(ChapterId, 2), "replay-ch3-r2-b");
        _model.Reply(ReviewSampleFixture.Response(ChapterId, 2));
        var chapterThree = await ReviewAsync("review-replay-ch3-r2");
        Assert.DoesNotContain(
            chapterThree.UnknownAreas, area => area.Contains("unknown-document", StringComparison.Ordinal));
        Assert.Equal(2, chapterThree.Findings.Count);
        Assert.Contains(
            "invalid-evidence:quote-mismatch:chapter-0003/body", chapterThree.UnknownAreas);
        Assert.Contains(
            chapterThree.EffectiveRejectedFindings,
            rejected => rejected.Reason == $"invalid-evidence:baseline-only:{ContractId}");

        // 第 4 章：3 条正文发现照旧采纳，契约-only 那条按 baseline-only 记原因。
        await _fixture.WriteChapterAsync(
            _bookId, "chapter-0004", "第四章",
            ReviewSampleFixture.Chapter("chapter-0004", 1), "replay-ch4");
        _model.Reply(ReviewSampleFixture.Response("chapter-0004", 1));
        var chapterFour = await ReviewAsync("review-replay-ch4", "chapter-0004");
        Assert.DoesNotContain(
            chapterFour.UnknownAreas, area => area.Contains("unknown-document", StringComparison.Ordinal));
        Assert.Equal(3, chapterFour.Findings.Count);
        Assert.Equal(
            $"invalid-evidence:baseline-only:{ContractId}",
            Assert.Single(chapterFour.EffectiveRejectedFindings).Reason);
    }
}
