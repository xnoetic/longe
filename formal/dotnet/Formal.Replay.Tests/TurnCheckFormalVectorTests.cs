using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Workbench T-94..T-98, D-89 (#175, #177, #180). Exhaustive replay of TurnCheck decisions and the #419 work order.</summary>
public sealed class TurnCheckFormalVectorTests
{
    private const string FileName = "turn-check-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static ShellWrapKind ParseWrap(string text) => text switch
    {
        "clean" => ShellWrapKind.Clean,
        "or_else" => ShellWrapKind.OrElse,
        "semicolon" => ShellWrapKind.Semicolon,
        "unguarded_pipe" => ShellWrapKind.UnguardedPipe,
        "background" => ShellWrapKind.Background,
        "narrowed_args" => ShellWrapKind.NarrowedArgs,
        _ => throw new InvalidOperationException(text)
    };

    private static string FormatKind(TurnCheckKind kind) => kind switch
    {
        TurnCheckKind.OutOfScopeHit => "out_of_scope_hit",
        TurnCheckKind.PostWriteFailed => "post_write_failed",
        TurnCheckKind.CommandFailed => "command_failed",
        TurnCheckKind.UnverifiedAfterWrite => "unverified_after_write",
        TurnCheckKind.PlanVerifyMissing => "plan_verify_missing",
        TurnCheckKind.PostWriteZero => "post_write_zero",
        TurnCheckKind.CommandZero => "command_zero",
        TurnCheckKind.ReadOnly => "read_only",
        _ => throw new InvalidOperationException(kind.ToString())
    };

    private static string FormatTone(TurnCheckTone tone) => tone.ToString().ToLowerInvariant();

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "classify":
                var (kind, tone) = TurnCheckDecisions.Classify(
                    v.GetBoolean("hasWrites"),
                    v.GetBoolean("outOfScopeHit"),
                    v.GetBoolean("postWriteFailed"),
                    v.GetBoolean("hasPostWriteCmd"),
                    v.GetBoolean("missingPlanVerify"),
                    v.GetBoolean("anyCmdFailed"),
                    v.GetBoolean("hasAnyCmd"));
                Assert.Equal(v.GetString("expected"), $"{FormatKind(kind)}/{FormatTone(tone)}");
                break;
            case "verifySatisfied":
                Assert.Equal(v.GetBoolean("expected"), TurnCheckDecisions.VerifySatisfied(
                    v.GetBoolean("hasWrites"),
                    v.GetBoolean("afterLastWrite"),
                    v.GetBoolean("exitZero"),
                    ParseWrap(v.GetString("wrap"))));
                break;
            case "workOrder":
                Assert.Equal(v.GetBoolean("expected"), TurnCheckDecisions.WorkOrder(
                    v.GetBoolean("hasActivePlan"),
                    v.GetBoolean("missingVerify"),
                    v.GetBoolean("postWriteFailed"),
                    v.GetInt32("orders"),
                    v.GetBoolean("denied"),
                    v.GetBoolean("stopped"),
                    v.GetBoolean("planMode"),
                    v.GetBoolean("exhausted"),
                    v.GetBoolean("noSandbox")));
                break;
            case "isCleanShell":
                Assert.Equal(v.GetBoolean("expected"),
                    TurnCheckDecisions.IsCleanShell(ParseWrap(v.GetString("wrap"))));
                break;
            default:
                throw new InvalidOperationException(op);
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(["classify", "isCleanShell", "verifySatisfied", "workOrder"], counts.Keys.Order());
        Assert.Equal(128, counts["classify"]);
        Assert.Equal(2 * 2 * 2 * 6, counts["verifySatisfied"]);
        Assert.Equal(6, counts["isCleanShell"]);
        Assert.Equal(3 * 256, counts["workOrder"]);
    }
}
