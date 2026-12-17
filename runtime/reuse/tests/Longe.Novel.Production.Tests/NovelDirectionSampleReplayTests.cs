using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// 混搭选向回放（#1119）：用三个合成的候选概念与一份混搭选择
/// （base = 候选 1《风眼》/主角苏禾，protagonistFrom = 候选 2《夜班记录》/主角程屿，
/// backgroundFrom = 候选 3《潮间带》）跑 `DecideDirectionAsync`，钉住修复后的种子与契约。
/// </summary>
/// <remarks>
/// <para>
/// 素材：<c>Fixtures/concepts-mixed-choice.json</c>，手写的合成样例，模仿早先一次真实试跑里
/// 候选概念的形态：base 候选的章纲用主角姓名开头，故事承诺里不写姓名。
/// </para>
/// <para>
/// 那次试跑的症状（同一种混搭选向）：<c>volume-outline</c> 的种子还写着 base 候选的主角，
/// 而 <c>protagonist-sheet</c> 写的是被采用的主角；第一、二章章纲因此都自报
/// <c>directionImpact=major</c>，四章 coverageGaps 都挂同一条“主角姓名冲突”。
/// </para>
/// </remarks>
public sealed class NovelDirectionSampleReplayTests : IAsyncLifetime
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

    /// <summary>三个合成的候选概念（模型输出面）。</summary>
    private static string SampleConceptSet()
        => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "concepts-mixed-choice.json"));

    private NovelPlanningService CreateService()
        => new(
            _fixture.Store,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"));

    [Fact]
    public async Task DecideDirection_SampleMixedChoice_RewritesSeedToTheAdoptedProtagonist()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(SampleConceptSet());
        var service = CreateService();
        var generated = await service.GenerateConceptsAsync(
            "concepts-sample-replay", Caller, new OpeningBrief("brief-sample", book.BookId, "现实向海岛气象站中篇", ["现实"], []));
        Assert.Equal(3, generated.Concepts.Count);
        Assert.Equal("风眼", generated.Concepts[0].Title);
        Assert.Equal("夜班记录", generated.Concepts[1].Title);
        Assert.Equal("潮间带", generated.Concepts[2].Title);

        // 混搭选择：base=候选1、主角=候选2、背景=候选3。
        var decision = await service.DecideDirectionAsync(
            "decide-sample-replay", Caller, book.BookId, "main",
            new DirectionChoice(
                generated.Concepts[0].ConceptId,
                [generated.Concepts[1].ConceptId],
                [generated.Concepts[2].ConceptId],
                [],
                "主角用第二个，背景用第三个。"));
        Assert.IsType<DirectionDecision.Adopted>(decision);

        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        Assert.NotNull(outline);
        // 修复前：种子原样保留 base 候选第一章的“苏禾在码头上接过站长递来的一本旧记录册……”。
        Assert.DoesNotContain("苏禾", outline, StringComparison.Ordinal);
        Assert.Contains("程屿在码头上接过站长递来的一本旧记录册", outline, StringComparison.Ordinal);

        var sheet = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ProtagonistDocumentId);
        Assert.NotNull(sheet);
        Assert.Contains("程屿", sheet, StringComparison.Ordinal);
        // 欲望/缺口来自被采用的主角候选（base 候选的是苏禾的动机）。
        Assert.Contains(generated.Concepts[1].DesireGap, sheet, StringComparison.Ordinal);
        Assert.DoesNotContain(generated.Concepts[0].DesireGap, sheet, StringComparison.Ordinal);

        // 契约里一次写清来源与替换，作者不必等章纲逐章重新发现冲突。
        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);
        Assert.NotNull(contract);
        Assert.Contains("## 待决项", contract, StringComparison.Ordinal);
        Assert.Contains("clause-mix-seed-provenance", contract, StringComparison.Ordinal);
        Assert.Contains("种子里的主角姓名已从「苏禾」替换为「程屿」", contract, StringComparison.Ordinal);
        Assert.Contains(generated.Concepts[2].ConceptId, contract, StringComparison.Ordinal);
        // 版本行不再冒充文档修订号（#1124）。
        Assert.DoesNotContain("契约修订：r", contract, StringComparison.Ordinal);
        Assert.Contains("契约版本：1（开书选向生成；文档修订号另计）", contract, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecideDirection_SampleSameChoiceReplay_IsStable()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(SampleConceptSet());
        var service = CreateService();
        var generated = await service.GenerateConceptsAsync(
            "concepts-sample-replay-2", Caller, new OpeningBrief("brief-sample-2", book.BookId, "现实向海岛气象站中篇", ["现实"], []));
        var choice = new DirectionChoice(
            generated.Concepts[0].ConceptId,
            [generated.Concepts[1].ConceptId],
            [generated.Concepts[2].ConceptId],
            [],
            "主角用第二个，背景用第三个。");

        var first = Assert.IsType<DirectionDecision.Adopted>(
            await service.DecideDirectionAsync("decide-sample-replay-2", Caller, book.BookId, "main", choice));
        var outline = await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId);
        var contract = await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId);

        // 同 requestId 同载荷：重放返回同一回执，且不二次改写文档（指纹未变）。
        var replay = Assert.IsType<DirectionDecision.Adopted>(
            await service.DecideDirectionAsync("decide-sample-replay-2", Caller, book.BookId, "main", choice));
        Assert.Equal(first.ContractId, replay.ContractId);
        Assert.Equal(first.ContractRevision, replay.ContractRevision);
        Assert.Equal(first.TrialChapterPlanDocumentId, replay.TrialChapterPlanDocumentId);
        Assert.Equal(outline, await _fixture.DocumentTextAsync(book.BookId, NovelIds.OutlineDocumentId));
        Assert.Equal(contract, await _fixture.DocumentTextAsync(book.BookId, NovelIds.ContractDocumentId));

        // 同 requestId 换载荷（换成非混搭）必须冲突，不能拿旧回执糊过去。
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.DecideDirectionAsync(
                "decide-sample-replay-2", Caller, book.BookId, "main",
                new DirectionChoice(generated.Concepts[0].ConceptId, [], [], [], null)));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
    }
}
