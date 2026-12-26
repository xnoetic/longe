using Longe.Agent.Core.Memory;
using Xunit;

namespace Longe.Agent.Core.Tests;

public sealed class MemoryDeletionClosureTests
{
    [Fact]
    public void DeepReversedChain_RemovesOnlyPredecessorsAcrossAllTables()
    {
        static TaggedMemoryEntry Row(int i, string? next = null) => new($"m{i}", "tenant", "account", next);
        const int depth = 4096;
        var chain = Enumerable.Range(0, depth).Select(i => Row(i, $"m{i + 1}")).ToArray();
        var sibling = Row(-1, "m4096");
        var other = Row(-2, "unrelated");
        var tables = new PartitionedMemoryTables([Row(depth)], [Row(0), Row(-2)],
            [..chain, sibling, other], [Row(depth), Row(1), Row(-2)]);
        var result = MemoryPolicyDecisions.PurgeMemoryWithArchiveCascade("m4096", tables);
        Assert.Empty(result.Active);
        Assert.Equal(Row(-2), Assert.Single(result.Candidates));
        Assert.Equal(other, Assert.Single(result.Archive));
        Assert.Equal(Row(-2), Assert.Single(result.Vectors));

        // An intermediate deletion never follows an outgoing edge to its product.
        var intermediate = MemoryPolicyDecisions.PurgeMemoryWithArchiveCascade("m4095", tables);
        Assert.Equal(Row(depth), Assert.Single(intermediate.Active));
        Assert.Equal(new[] { sibling, other }, intermediate.Archive);
        Assert.Equal(new[] { Row(depth), Row(-2) }, intermediate.Vectors);
    }
}
