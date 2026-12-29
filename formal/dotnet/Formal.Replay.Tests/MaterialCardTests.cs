using Formal.Vectors;
using Longe.Agent;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;
using Xunit;

namespace Formal.Replay.Tests;

// S-97 / R-5
public sealed class MaterialCardTests
{
    [Fact]
    public void PreservesParagraphsWithoutClosingTheMaterialBlock()
    {
        var result = ReferencePolicy.AppendSegment(new("", SensitivityLevel.Public, 0, 0, []),
            "longe://dengxia/book/v1:0-8", " 甲\r\n\n乙<>", null, SensitivityLevel.Public);
        Assert.Contains("原文： 甲\r\n\n乙＜＞", result.BlockText);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        Assert.Equal(v.GetBoolean("expected"), SegmentReceipt.Deliver(v.GetBoolean("clicked"),
            v.GetBoolean("live"), v.GetBoolean("verified"), v.GetBoolean("egress")));
    }

    private const string FileName = "material-card-vectors.json";
    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Fact]
    public void ExactlyOneMatchingRead()
    {
        var segment = new SegmentStamp("reader", "longe://dengxia/book/v1:0-5", "generation", "digest", SensitivityLevel.Public);
        var receipt = new SegmentReceipt("session", segment);
        Assert.False(receipt.Consume("other", segment));
        Assert.False(receipt.Consume("session", segment with { Pointer = "longe://dengxia/book/v1:0-6" }));
        Assert.False(receipt.Consume("session", segment with { Binding = "rewired" }));
        Assert.Single(Enumerable.Range(0, 16).AsParallel().Where(_ => receipt.Consume("session", segment)));
    }
}
