using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// M58 真实试写的混搭选向回放（#1119）：用 live-final4 抓到的三个候选原文与同一份混搭选择
/// （base = 候选 1《游丝》/主角陈默，protagonistFrom = 候选 2《慢十五秒》/主角林致远，
/// backgroundFrom = 候选 3《表把》）跑 `DecideDirectionAsync`，钉住修复后的种子与契约。
/// </summary>
/// <remarks>
/// <para>
/// 素材：M58 真实试写（live-final4 轮）证据目录里的 <c>concepts.json</c>
/// 的三个候选原文（已去掉适配器自己派生的 <c>conceptId</c>，其余逐字保留；无密钥、无凭据），
/// 落在 <c>Fixtures/concepts-live-m58.json</c>。
/// </para>
/// <para>
/// 真机症状（同一份选向）：<c>volume-outline</c> 的种子写“陈默在商场摊位上接到父亲递来的
/// 上海牌旧表……”，而 <c>protagonist-sheet</c> 写“林致远”；第一、二章章纲因此都自报
/// <c>directionImpact=major</c>，四章 coverageGaps 都挂同一条“主角姓名冲突”。
/// </para>
/// </remarks>
public sealed class NovelDirectionLiveReplayTests : IAsyncLifetime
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

    /// <summary>live-final4 的三个候选原文（模型输出面，逐字保留）。</summary>
    private static string LiveConceptSet()
        => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "concepts-live-m58.json"));

    private NovelPlanningService CreateService()
        => new(
            _fixture.Store,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"));

    [Fact]
    public async Task DecideDirection_LiveM58MixedChoice_RewritesSeedToTheAdoptedProtagonist()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(LiveConceptSet());
        var service = CreateService();
        var generated = await service.GenerateConceptsAsync(
            "concepts-live-replay", Caller, new OpeningBrief("brief-live", book.BookId, "现实向修表父子中篇", ["现实"], []));
        Assert.Equal(3, generated.Concepts.Count);
        Assert.Equal("游丝", generated.Concepts[0].Title);
        Assert.Equal("慢十五秒", generated.Concepts[1].Title);
        Assert.Equal("表把", generated.Concepts[2].Title);

        // live-final4 的真实混搭选择：base=候选1、主角=候选2、背景=候选3。
        var decision = await service.DecideDirectionAsync(
            "decide-live-replay", Caller, book.BookId, "main",
            new DirectionChoice(
                generated.Concepts[0].ConceptId,
                [generated.Concepts[1].ConceptId],
                [generated.Concepts[2].ConceptId],
                [],
                "主角用第二个，背景用第三个。"));
        Assert.IsType<DirectionDecision.Adopted>(decision);

        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        Assert.NotNull(outline);
        // 修复前：种子原样保留 base 候选第一章的“陈默在商场摊位上接到父亲递来的上海牌旧表……”。
        Assert.DoesNotContain("陈默", outline, StringComparison.Ordinal);
        Assert.Contains("林致远在商场摊位上接到父亲递来的上海牌旧表", outline, StringComparison.Ordinal);

        var sheet = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ProtagonistDocumentId);
        Assert.NotNull(sheet);
        Assert.Contains("林致远", sheet, StringComparison.Ordinal);
        // 欲望/缺口来自被采用的主角候选（base 候选的是陈默的动机）。
        Assert.Contains(generated.Concepts[1].DesireGap, sheet, StringComparison.Ordinal);
        Assert.DoesNotContain(generated.Concepts[0].DesireGap, sheet, StringComparison.Ordinal);

        // 契约里一次写清来源与替换，作者不必等章纲逐章重新发现冲突。
        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        Assert.Contains("## 待决项", contract, StringComparison.Ordinal);
        Assert.Contains("clause-mix-seed-provenance", contract, StringComparison.Ordinal);
        Assert.Contains("种子里的主角姓名已从「陈默」替换为「林致远」", contract, StringComparison.Ordinal);
        Assert.Contains(generated.Concepts[2].ConceptId, contract, StringComparison.Ordinal);
        // 版本行不再冒充文档修订号（#1124）。
        Assert.DoesNotContain("契约修订：r", contract, StringComparison.Ordinal);
        Assert.Contains("契约版本：1（开书选向生成；文档修订号另计）", contract, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecideDirection_LiveM58SameChoiceReplay_IsStable()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(LiveConceptSet());
        var service = CreateService();
        var generated = await service.GenerateConceptsAsync(
            "concepts-live-replay-2", Caller, new OpeningBrief("brief-live-2", book.BookId, "现实向修表父子中篇", ["现实"], []));
        var choice = new DirectionChoice(
            generated.Concepts[0].ConceptId,
            [generated.Concepts[1].ConceptId],
            [generated.Concepts[2].ConceptId],
            [],
            "主角用第二个，背景用第三个。");

        var first = Assert.IsType<DirectionDecision.Adopted>(
            await service.DecideDirectionAsync("decide-live-replay-2", Caller, book.BookId, "main", choice));
        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);

        // 同 requestId 同载荷：重放返回同一回执，且不二次改写文档（指纹未变）。
        var replay = Assert.IsType<DirectionDecision.Adopted>(
            await service.DecideDirectionAsync("decide-live-replay-2", Caller, book.BookId, "main", choice));
        Assert.Equal(first.ContractId, replay.ContractId);
        Assert.Equal(first.ContractRevision, replay.ContractRevision);
        Assert.Equal(first.TrialChapterPlanDocumentId, replay.TrialChapterPlanDocumentId);
        Assert.Equal(outline, await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId));
        Assert.Equal(contract, await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId));

        // 同 requestId 换载荷（换成非混搭）必须冲突，不能拿旧回执糊过去。
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.DecideDirectionAsync(
                "decide-live-replay-2", Caller, book.BookId, "main",
                new DirectionChoice(generated.Concepts[0].ConceptId, [], [], [], null)));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
    }
}
