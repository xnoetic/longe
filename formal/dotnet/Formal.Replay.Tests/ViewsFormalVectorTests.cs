using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>S-10 / S-11 / S-32 / R-15 / R-17. Exhaustively replay every Lean view-lifecycle, layout-recovery,
/// terminal-reconnect, and leave-effect vector against Longe.Core.</summary>
public sealed class ViewsFormalVectorTests
{
    private const string FileName = "views-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var vector = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        switch (op)
        {
            case "step":
            {
                var phase = ViewLifecycle.ParsePhase(vector.GetString("phase"));
                var action = ViewLifecycle.ParseAction(vector.GetString("action"));
                var genMatch = vector.GetBoolean("genMatch");
                var (next, outcome) = ViewLifecycle.Step(phase, action, genMatch);
                Assert.Equal(vector.GetString("expected"), $"{ViewLifecycle.Name(next)}/{ViewLifecycle.Name(outcome)}");
                break;
            }
            case "restoreLayout":
            {
                var entry = LayoutRecovery.ParseEntryKind(vector.GetString("entry"));
                var app = LayoutRecovery.ParseAppStatus(vector.GetString("app"));
                var ws = LayoutRecovery.ParseWorkspaceStatus(vector.GetString("workspace"));
                var focusLive = vector.GetBoolean("focusLive");
                var actual = LayoutRecovery.RestoreLayout(entry, app, ws, focusLive);
                Assert.Equal(vector.GetString("expected"), LayoutRecovery.Name(actual));
                break;
            }
            case "restoreTerminal":
            {
                var authorized = vector.GetBoolean("authorized");
                var state = LayoutRecovery.ParseTerminalState(vector.GetString("state"));
                var actual = LayoutRecovery.RestoreTerminal(authorized, state);
                Assert.Equal(vector.GetString("expected"), LayoutRecovery.Name(actual));
                break;
            }
            case "leaveEffect":
            {
                var trigger = LayoutRecovery.ParseLeaveTrigger(vector.GetString("trigger"));
                var actual = LayoutRecovery.GetLeaveEffect(trigger);
                Assert.Equal(vector.GetString("expected"), LayoutRecovery.Name(actual));
                break;
            }
            default:
                Assert.Fail($"Unexpected op: {op}");
                break;
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(new[] { "leaveEffect", "restoreLayout", "restoreTerminal", "step" },
            counts.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(4 * 4 * 2, counts["step"]);
        Assert.Equal(3 * 5 * 3 * 2, counts["restoreLayout"]);
        Assert.Equal(2 * 3, counts["restoreTerminal"]);
        Assert.Equal(4, counts["leaveEffect"]);
    }
}
