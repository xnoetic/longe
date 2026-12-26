using Formal.Vectors;
using Longe.Agent.Core.Memory;
using Xunit;

namespace Formal.Replay.Tests;

public sealed class MemorySelectionFormalVectorTests
{
    private const string FileName = "memory-selection-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        var actual = op switch
        {
            "dedup" => MemoryConsolidator.DedupKey(Enum.Parse<MemoryCategory>(v.GetString("a")), " report ") ==
                       MemoryConsolidator.DedupKey(Enum.Parse<MemoryCategory>(v.GetString("b")), v.GetString("other")),
            "pin" => MemoryPromptProjector.ShouldAppendPin(
                v.Get("seen").EnumerateArray().Select(id => id.GetString()!).ToHashSet(StringComparer.Ordinal), "m"),
            "summary" => MemoryPromptProjector.IsPostSummary(v.GetInt32("seq"), v.GetOptional("boundary")?.GetInt64()),
            _ => throw new InvalidOperationException(op)
        };
        Assert.Equal(v.Expected.GetBoolean(), actual);
    }
}
