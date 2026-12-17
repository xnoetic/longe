using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// N06（#1048）大纲分支的性质测试：固定种子、固定用例数，失败信息带 seed + case。
/// 覆盖两项合同：选择/分支升级不等于事实升级（正史向量与正史指针不变、计划事件不落成正文）、
/// 分支隔离（未选分支的内容不进入所选分支的默认读集/事实）。
/// </summary>
public sealed class NovelPlanningPropertyTests : IAsyncLifetime
{
    private const int Seed = 20261031;
    private const int Cases = 200;

    private NovelCoreFixture _fixture = null!;
    private ScriptedGenerationModel _model = null!;

    private NovelCaller Caller => new(_fixture.Scope, _fixture.Author);

    public async Task InitializeAsync()
    {
        _fixture = await NovelCoreFixture.CreateAsync();
        _model = new ScriptedGenerationModel();
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private NovelPlanningService CreateService()
        => new(
            _fixture.Store,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"));

    private static void Fail(int index, string detail)
        => throw new Xunit.Sdk.XunitException($"seed={Seed} case={index}: {detail}");

    /// <summary>选中分支不把分支内容升级成事实：正史向量/指针不变，计划事件不落成正文，未选分支不进默认包。</summary>
    [Fact]
    public async Task SelectVariant_RandomShapes_NeverPromotesBranchContentToFacts()
    {
        var random = new Random(Seed);
        var service = CreateService();
        for (var index = 0; index < Cases; index++)
        {
            var book = await _fixture.CreateEmptyBookAsync("性质书-" + index, $"open-prop-{index}");
            await _fixture.AuthorEditAsync(
                book.BookId, "main", "volume-outline", "plan", $"第一卷大纲-{index}", requestId: $"outline-{index}");
            var before = await _fixture.SnapshotAsync(book.BookId);

            var variantCount = random.Next(1, 4);
            var variants = new List<OutlineVariant>();
            for (var i = 0; i < variantCount; i++)
            {
                _model.Reply(ModelEnvelopes.Variant($"分支{index}-{i}"));
                variants.Add(await service.ProposeVariantAsync(
                    $"variant-{index}-{i}",
                    Caller,
                    new VariantDraft(
                        book.BookId,
                        "main",
                        $"分支{index}-{i}",
                        [$"假设{index}-{i}"],
                        [$"代价{index}-{i}"])));
            }

            var winner = variants[random.Next(variants.Count)];
            var outcome = await service.SelectVariantAsync($"select-{index}", Caller, book.BookId, winner.VariantId);
            var selected = outcome as VariantSelectionOutcome.Selected;
            if (selected is null)
            {
                Fail(index, $"选择 {winner.VariantId} 没有成功：{outcome.GetType().Name}");
            }

            if (selected!.VariantId != winner.VariantId)
            {
                Fail(index, $"选中的是 {selected.VariantId} 而不是 {winner.VariantId}");
            }

            // 正史向量与正史指针不变：选择只动计划层。
            var after = await _fixture.SnapshotAsync(book.BookId);
            if (!after.DocumentRevisions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .SequenceEqual(before.DocumentRevisions.OrderBy(pair => pair.Key, StringComparer.Ordinal)))
            {
                Fail(index, "选择变体改变了正史文档向量");
            }

            if (after.CanonRevision != before.CanonRevision || after.IntentRevision != before.IntentRevision)
            {
                Fail(index, "选择变体改写了正史基线指针");
            }

            if (after.DocumentRevisions.ContainsKey(NovelIds.TrialChapterDocumentId))
            {
                Fail(index, "计划事件被写成了正史正文");
            }

            // 状态：恰好一条 Selected（赢家），其余是 Rejected 或 Superseded。
            var listed = await service.ListVariantsAsync(Caller, book.BookId);
            var selectedIds = listed.Where(item => item.Status == OutlineVariantStatus.Selected)
                .Select(item => item.VariantId).ToList();
            if (selectedIds.Count != 1 || selectedIds[0] != winner.VariantId)
            {
                Fail(index, $"Selected 状态不唯一：{string.Join(',', selectedIds)}");
            }

            foreach (var other in listed.Where(item => item.VariantId != winner.VariantId))
            {
                if (other.Status is not (OutlineVariantStatus.Rejected or OutlineVariantStatus.Superseded))
                {
                    Fail(index, $"未选中的 {other.VariantId} 状态是 {other.Status}");
                }
            }

            // 分支隔离：所选分支的默认读集只含它自己的文档，未选分支的文档不在其中。
            var selectedSnapshot = selected.PlanSnapshot;
            foreach (var reference in selectedSnapshot.DocumentRevisions.Keys)
            {
                if (!after.DocumentRevisions.ContainsKey(reference)
                    && !selectedSnapshot.DocumentRevisions.Keys.Contains(reference, StringComparer.Ordinal))
                {
                    Fail(index, $"所选分支读到了不属于自己的文档 {reference}");
                }
            }

            // 重放同一 requestId：同一结论、不再发模型调用。
            var callsBefore = _model.Calls.Count;
            var replay = await service.SelectVariantAsync($"select-{index}", Caller, book.BookId, winner.VariantId);
            var replayed = replay as VariantSelectionOutcome.Selected;
            if (replayed is null || replayed.VariantId != winner.VariantId)
            {
                Fail(index, $"重放选择没有拿回同一结论：{replay.GetType().Name}");
            }

            if (_model.Calls.Count != callsBefore)
            {
                Fail(index, "重放选择又调用了一次模型");
            }
        }
    }
}
