using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-51 to R-53 (#225). Every Rearview vector replays against the decisions the Host really uses.</summary>
public sealed class RearviewFormalVectorTests
{
    private const string FileName = "rearview-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static RearviewReceipt ParseReceipt(string text) => text switch
    {
        "ok" => RearviewReceipt.Ok,
        "unknown" => RearviewReceipt.Unknown,
        "failed" => RearviewReceipt.Failed,
        _ => throw new InvalidOperationException(text)
    };

    private static string ReceiptText(RearviewReceipt receipt) => receipt switch
    {
        RearviewReceipt.Ok => "ok",
        RearviewReceipt.Unknown => "unknown",
        RearviewReceipt.Failed => "failed",
        _ => throw new InvalidOperationException(receipt.ToString())
    };

    private static RearviewSlotEvent ParseEvent(string text) => text switch
    {
        "observeOk" => RearviewSlotEvent.ObserveOk,
        "observeUnknown" => RearviewSlotEvent.ObserveUnknown,
        "observeFail" => RearviewSlotEvent.ObserveFail,
        "expire" => RearviewSlotEvent.Expire,
        _ => throw new InvalidOperationException(text)
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "normalize":
                var normalized = RearviewRules.NormalizeInput(v.GetString("kind"), v.GetString("value"));
                var expected = v.Expected.ValueKind == System.Text.Json.JsonValueKind.Null
                    ? null : v.Expected.GetString();
                Assert.Equal(expected, normalized is { } w ? RearviewRules.WireName(w) : null);
                break;
            case "step":
                var before = new RearviewSlot(ParseReceipt(v.GetString("mark")), v.GetBoolean("settled"));
                var after = RearviewRules.StepSlot(before, ParseEvent(v.GetString("event")));
                Assert.Equal(v.GetString("expected"), $"{ReceiptText(after.Mark)}/{(after.Settled ? "true" : "false")}");
                break;
            case "combine":
                var combined = RearviewRules.CombineReceipt(ParseReceipt(v.GetString("left")), ParseReceipt(v.GetString("right")));
                Assert.Equal(v.GetString("expected"), ReceiptText(combined));
                break;
            case "persist":
                Assert.Equal(v.GetBoolean("expected"),
                    RearviewRules.ShouldPersist(v.GetBoolean("storagePaused"), v.GetBoolean("diskFull")));
                break;
            default: throw new InvalidOperationException(op);
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(["combine", "normalize", "persist", "step"], counts.Keys.Order());
        Assert.Equal(17, counts["normalize"]);
        Assert.Equal(3 * 2 * 4, counts["step"]);
        Assert.Equal(3 * 3, counts["combine"]);
        Assert.Equal(2 * 2, counts["persist"]);
    }
}
