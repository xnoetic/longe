using Formal.Vectors;
using Longe.Agent;
using Longe.Agent.Core.Ports;
using Xunit;

namespace Formal.Replay.Tests;

public sealed class MemoryDeliveryFormalVectorTests
{
    private const string FileName = "memory-delivery-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        Assert.Equal("resolve_level", op);
        var level = MemoryDeliveryPolicy.Resolve(
            (SensitivityLevel)v.GetInt32("prior"), (SensitivityLevel)v.GetInt32("projected"),
            Enum.Parse<MemoryDelivery>(v.GetString("outcome")));
        Assert.Equal(v.Expected.GetInt32(), (int)level);
    }
}
