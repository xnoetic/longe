using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Tests;

public sealed class MemorySelectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
    private static MemoryPartition Owner(bool desktop) =>
        desktop ? MemoryPartition.ForDesktopGlobal("test") : MemoryPartition.ForServer("tenant", "app", "test");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecallThenPin_PreservesOriginalPrefixAndChargesExactlyOnce(bool desktop)
    {
        var owner = Owner(desktop);
        var store = new MemoryCoreTests.InMemoryMemoryStore();
        var initial = MemoryCoreTests.MakeMemory("m", owner, MemoryCategory.Lesson, "发布流程必须先跑本机验证和签名检查", Now);
        await store.CreateMemoryAsync(initial);
        var projector = new MemoryPromptProjector(store, new LexicalMemoryRetriever(store));
        var request = new MemoryProjectionRequest(owner, MemoryInjectionMode.NormalTurn, false, "发布流程本机验证",
            64 * 1024, SensitivityLevel.Secret, [], AsOfUtc: Now);
        var first = await projector.ProjectTurnAsync(request);
        Assert.Equal("m", Assert.Single(first.NewRecallSnapshotRefs).MemoryId);
        var before = new MemorySnapshotRecord(1, MemorySnapshotKind.Recall, first.NewRecallSnapshotRefs);
        await store.UpdateMemoryAsync(initial with { Pinned = true, UpdatedAtUtc = Now.AddMinutes(1) });
        // A second reference also simulates a pre-fix journal already carrying the duplicate.
        var duplicate = new MemorySnapshotRecord(2, MemorySnapshotKind.Pinned, first.NewRecallSnapshotRefs);
        foreach (var turn in new[] { 2, 3, 4 })
        {
            var result = await projector.ProjectTurnAsync(request with
            {
                AsOfUtc = Now.AddMinutes(turn),
                PriorSnapshots = turn == 4 ? [before, duplicate] : [before]
            });
            var block = Assert.Single(result.ReplayedSnapshots, b => b.RenderedBlock.Length > 0);
            Assert.Equal(MemorySnapshotKind.Recall, block.Kind);
            Assert.Equal(1, block.SequenceNumber);
            Assert.Equal(first.NewRecallBlock, block.RenderedBlock);
            Assert.Equal(CoreDigest.Utf8ByteCount(block.RenderedBlock), result.TotalMemoryBytesUsed);
            Assert.Equal(0, result.PinnedBytesUsed);
            Assert.Empty(result.NewRecallSnapshotRefs);
            Assert.Empty(result.NewPinnedSnapshotRefs);
            Assert.Null(result.NewPinnedBlock);
            Assert.Null(result.NewRecallBlock);
        }
        var reset = await projector.ProjectTurnAsync(request with
        {
            PriorSnapshots = [before, duplicate], LastCompactionSummarySeq = 2
        });
        Assert.Empty(reset.ReplayedSnapshots);
        Assert.Equal("m", Assert.Single(reset.NewPinnedSnapshotRefs).MemoryId);
        Assert.Empty(reset.NewRecallSnapshotRefs);
        foreach (var (committed, planned) in new[] { (1L, 2L), (2L, 1L) })
        {
            var preview = await projector.ProjectTurnAsync(request with
            {
                PriorSnapshots = [before, duplicate], LastCompactionSummarySeq = committed,
                PlannedCompactionSummarySeq = planned
            });
            Assert.Empty(preview.ReplayedSnapshots);
            Assert.Equal(reset.NewPinnedBlock, preview.NewPinnedBlock);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dedup_IsCategoryLocalAndStillCombinesNormalizedText(bool desktop)
    {
        var owner = Owner(desktop);
        var store = new MemoryCoreTests.InMemoryMemoryStore();
        const string content = "合成记录 日报";
        await store.CreateMemoryAsync(MemoryCoreTests.MakeMemory("p", owner, MemoryCategory.Preference, content, Now));
        await store.CreateMemoryAsync(MemoryCoreTests.MakeMemory("s", owner, MemoryCategory.Status, content, Now.AddHours(1)));
        var consolidator = new MemoryConsolidator(store);
        var request = new ConsolidationRequest(owner, owner, AsOfUtc: Now.AddHours(3));
        Assert.Equal(0, (await consolidator.ConsolidateAsync(request)).DeduplicatedCount);
        await store.CreateMemoryAsync(MemoryCoreTests.MakeMemory("p2", owner, MemoryCategory.Preference,
            " 合成记录   日报 ", Now.AddHours(2)) with { SensitivityLevel = SensitivityLevel.Secret });
        var result = await consolidator.ConsolidateAsync(request);
        Assert.True(result.Succeeded);
        Assert.Equal(1, result.DeduplicatedCount);
        var active = await store.ListMemoriesAsync(new MemoryQueryFilter(owner, IncludeArchived: false));
        Assert.Equal(2, active.Count);
        Assert.Equal("s", Assert.Single(active, m => m.Category == MemoryCategory.Status).MemoryId);
        Assert.Equal(SensitivityLevel.Secret, Assert.Single(active, m => m.Category == MemoryCategory.Preference).SensitivityLevel);
    }
}
