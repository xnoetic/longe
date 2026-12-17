using System.Text.Json;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// #1050：账项读改写必须以**调用方读到该账项时的修订**作 CAS，附带记录（验证/豁免）与账项更新同一事务原子提交。
/// 以前 <c>UpdateItemAsync</c> 在写入前重读修订，CAS 只覆盖“重读→写入”一瞬，
/// 中途他人提交的账项修改被旧内容静默覆盖（丢失更新）。
/// </summary>
public sealed class NovelItemCasTests : IAsyncLifetime
{
    private ReviewFixture _fixture = null!;
    private ReviewScriptedModel _model = null!;
    private ItemRaceStore _race = null!;
    private string _bookId = string.Empty;

    private NovelCaller Caller => _fixture.Caller;

    public async Task InitializeAsync()
    {
        _fixture = await ReviewFixture.CreateAsync();
        _model = new ReviewScriptedModel();
        _race = new ItemRaceStore(_fixture.Store);
        _bookId = await _fixture.SeedBookAsync();
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    /// <summary>走被竞态装饰的 store 的服务（被测方）。</summary>
    private NovelContinuityService Racy(bool modelAvailable = false)
        => new(
            _race,
            () => modelAvailable ? _model : null,
            () => modelAvailable
                ? NovelModelStatus.AvailableOn("test", "continuity")
                : NovelModelStatus.Unavailable("no-model"));

    /// <summary>走真实 store 的服务（注入的“另一个写入者”，不会再触发竞态钩子）。</summary>
    private NovelContinuityService Direct(bool modelAvailable = false)
        => new(
            _fixture.Store,
            () => modelAvailable ? _model : null,
            () => modelAvailable
                ? NovelModelStatus.AvailableOn("test", "continuity")
                : NovelModelStatus.Unavailable("no-model"));

    private static bool WritesVerificationOrWaiverOrItemUpdate(NovelRecordAppendRequest request)
        => request.Records.Any(record =>
            record.RecordKind is NovelReviewRecordKinds.Verification or NovelReviewRecordKinds.Waiver
            || (record.RecordKind == NovelReviewRecordKinds.ImpactItem && !record.CreateOnly));

    private async Task<ImpactItem> ChangedItemAsync(NovelContinuityService continuity, string changeSetId)
        => (await continuity.GetItemsAsync(Caller, _bookId, "main", changeSetId))
            .Single(item => item.TargetDocumentId == "chapter-0001");

    [Fact]
    public async Task Verification_ConcurrentAuthorWaive_VerificationFailsWithConflictAndLeavesNoOrphanRecord()
    {
        var direct = Direct();
        var changeSet = await direct.AnalyzeImpactAsync(
            "impact-1", Caller, await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "改设定"));
        var item = await ChangedItemAsync(direct, changeSet.Id);

        // 验证已读到账项、尚未写入时，作者的豁免先提交。
        _race.InjectBefore(WritesVerificationOrWaiverOrItemUpdate, async () =>
            await direct.WaiveAsync("waive-author", Caller, _bookId, "main", item.Id, "作者有意保留",
                await _fixture.TargetRevisionAsync(_bookId, item)));

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await Racy().RecordVerificationAsync(
                "verify-1", Caller, _bookId, "main",
                new VerificationRecord("v-1", item.Id, "chapter-0001", 1, [], Passed: true, Detail: "被拒的验证")));
        Assert.Equal(NovelErrorCodes.StaleRevision, failure.Failure.Code);
        Assert.True(_race.Fired);

        // 作者的豁免保持，且豁免指纹仍与当前证据一致（GetItems 的活性判定不会把它降级）。
        var after = await ChangedItemAsync(direct, changeSet.Id);
        Assert.Equal(ImpactState.Waived, after.State);
        Assert.Equal("作者有意保留", after.Reason);

        // 冲突什么都不落盘：没有孤儿验证记录。
        Assert.Null(await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.Verification, "v-1", _fixture.Scope, _fixture.Author));
    }

    [Fact]
    public async Task Waive_ConcurrentRescanWritesNewEvidence_WaiveFailsWithoutOrphanWaiver_RetryFingerprintsCurrentEvidence()
    {
        // 两份文档：被改的章 + 人物设定（自动账里它是 Unscanned 的语义候选）。
        await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "setting-1",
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
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "沈砚在雪夜收尸，改了一句。", "edit-1");
        var request = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "改设定");

        var direct = Direct(modelAvailable: true);
        var changeSet = await direct.AggregateDeterministicAsync("cs-1", Caller, request);
        var unscanned = (await direct.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(item => item.TargetDocumentId == "character-shen");
        Assert.Equal(ImpactState.Unscanned, unscanned.State);

        // 豁免已读到旧内容（Unscanned）；重扫随后给账项写入新证据（r+1）并先提交。
        ImpactItem? rescanned = null;
        _race.InjectBefore(WritesVerificationOrWaiverOrItemUpdate, async () =>
        {
            _model.Reply(JsonSerializer.Serialize(new object[]
            {
                new { documentId = "character-shen", blockId = "profile", reason = "设定改动影响人物" },
            }));
            await direct.AnalyzeImpactAsync("impact-rescan", Caller, request);
            rescanned = (await direct.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
                .Single(item => item.TargetDocumentId == "character-shen");
        });

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await Racy().WaiveAsync("waive-1", Caller, _bookId, "main", unscanned.Id, "作者接受",
                await _fixture.TargetRevisionAsync(_bookId, unscanned)));
        Assert.Equal(NovelErrorCodes.StaleRevision, failure.Failure.Code);
        Assert.NotNull(rescanned);
        Assert.NotEqual(ImpactState.Waived, rescanned!.State);
        Assert.NotEqual(unscanned.EvidenceSources, rescanned.EvidenceSources);

        // 账项保持重扫写入者的内容（新证据没被旧内容盖回去），也没有孤儿豁免记录。
        var current = (await direct.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(item => item.TargetDocumentId == "character-shen");
        Assert.Equal(rescanned.State, current.State);
        Assert.Equal(rescanned.Reason, current.Reason);
        Assert.Equal(rescanned.EvidenceSources, current.EvidenceSources);
        Assert.Null(await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.Waiver, $"{unscanned.Id}:waive", _fixture.Scope, _fixture.Author));

        // 换新 requestId 重试：作者看过新证据后豁免成功，指纹对应当前证据。
        var waived = await direct.WaiveAsync("waive-2", Caller, _bookId, "main", unscanned.Id, "作者接受",
            await _fixture.TargetRevisionAsync(_bookId, unscanned));
        Assert.Equal(ImpactState.Waived, waived.State);
        var waiverRecord = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.Waiver, $"{unscanned.Id}:waive", _fixture.Scope, _fixture.Author);
        var waiver = JsonSerializer.Deserialize<EvidenceWaiver>(
            waiverRecord!.BodyJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(NovelContinuityService.EvidenceFingerprint(current), waiver.EvidenceFingerprint);
        var final = (await direct.GetItemsAsync(Caller, _bookId, "main", changeSet.Id))
            .Single(item => item.TargetDocumentId == "character-shen");
        Assert.Equal(ImpactState.Waived, final.State);
    }

    [Fact]
    public async Task Revalidate_ConcurrentWriterWins_RevalidateSkipsAndAnalyzeImpactDoesNotFail()
    {
        var direct = Direct();
        var first = await direct.AnalyzeImpactAsync(
            "impact-1", Caller, await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "改设定"));
        var item = await ChangedItemAsync(direct, first.Id);
        await direct.WaiveAsync("waive-1", Caller, _bookId, "main", item.Id, "作者有意保留",
            await _fixture.TargetRevisionAsync(_bookId, item));

        // 作者改稿 ⇒ 豁免的目标修订已变，下一次分析的 revalidate 会要把它降级。
        await _fixture.WriteChapterAsync(_bookId, "chapter-0001", "第一章", "沈砚在雪夜收尸，又改了。", "edit-2");
        var second = await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "再改设定");

        // revalidate 已读到 Waived 账项、尚未写入时，别的写入者先提交了 Defer。
        _race.InjectBefore(
            request => request.Records.Any(record =>
                record.RecordKind == NovelReviewRecordKinds.ImpactItem
                && record.RecordId == item.Id
                && !record.CreateOnly),
            async () => await direct.DeferAsync("defer-1", Caller, _bookId, "main", item.Id, "稍后处理"));

        // 较新的写入者为准：冲突时跳过该账项，一次分析不因此失败。
        var analyzed = await Racy().AnalyzeImpactAsync("impact-2", Caller, second);
        Assert.NotNull(analyzed);
        Assert.True(_race.Fired);

        var after = await ChangedItemAsync(direct, first.Id);
        Assert.Equal(ImpactState.Deferred, after.State);
        Assert.Equal("稍后处理", after.Reason);
    }

    [Fact]
    public async Task Waive_WithoutConcurrency_CommitsWaiverAndItemTogether()
    {
        var direct = Direct();
        var changeSet = await direct.AnalyzeImpactAsync(
            "impact-1", Caller, await _fixture.ImpactRequestAsync(_bookId, "chapter-0001", "改设定"));
        var item = await ChangedItemAsync(direct, changeSet.Id);

        var waived = await direct.WaiveAsync("waive-1", Caller, _bookId, "main", item.Id, "作者有意保留",
            await _fixture.TargetRevisionAsync(_bookId, item));
        Assert.Equal(ImpactState.Waived, waived.State);
        Assert.NotNull(await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelReviewRecordKinds.Waiver, $"{item.Id}:waive", _fixture.Scope, _fixture.Author));
        Assert.Equal(ImpactState.Waived, (await ChangedItemAsync(direct, changeSet.Id)).State);
    }
}
