using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

// Host R-102 · D-122 · #376. Replays all Formal.TaiweiGovernance vectors against Longe.Core.TaiweiGovernanceDecisions.
public sealed class TaiweiGovernanceFormalVectorTests
{
    private const string FileName = "taiwei-governance-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static TaiweiOfficeId ParseOffice(string s) => s switch
    {
        "tianguan" => TaiweiOfficeId.Tianguan,
        "dongguan" => TaiweiOfficeId.Dongguan,
        "qiuguan" => TaiweiOfficeId.Qiuguan,
        _ => throw new InvalidOperationException("unknown office: " + s),
    };

    private static TaiweiActionKind ParseAction(string s) =>
        TaiweiGovernanceCenter.ParseAction(s) ?? throw new InvalidOperationException("unknown action: " + s);

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "canVerify":
                Assert.Equal(v.GetBoolean("expected"),
                    TaiweiGovernanceDecisions.CanVerify(ParseOffice(v.GetString("executor")), ParseOffice(v.GetString("verifier"))));
                break;
            case "canPreapprove":
                Assert.Equal(v.GetBoolean("expected"), TaiweiGovernanceDecisions.CanPreapprove(ParseAction(v.GetString("action"))));
                break;
            case "canExecuteDirect":
                Assert.Equal(v.GetBoolean("expected"),
                    TaiweiGovernanceDecisions.CanExecuteDirect(
                        ParseAction(v.GetString("action")), v.GetBoolean("officeGranted"),
                        v.GetBoolean("preapproved"), v.GetBoolean("taintedRound")));
                break;
            case "canRunThinkingCall":
                Assert.Equal(v.GetBoolean("expected"),
                    TaiweiGovernanceDecisions.CanRunThinkingCall(new ThinkingWindowEnvModel(
                        v.GetBoolean("taiweiEnabled"), v.GetBoolean("windowConfigured"), v.GetBoolean("withinWindow"),
                        v.GetInt32("budgetRemaining"), v.GetInt32("tokenRemaining"), v.GetBoolean("readOnlyIdentity"))));
                break;
            case "disableOrUninstall":
            {
                var lc = new TaiweiLifecycleModel(true, false, v.GetBoolean("enabled"), v.GetBoolean("uninstalled"), v.GetInt32("openProposals"));
                var lc2 = TaiweiGovernanceDecisions.DisableOrUninstall(lc, v.GetBoolean("uninstall"));
                var actual = $"{(TaiweiGovernanceDecisions.WakeAllowed(lc2) ? "true" : "false")}/{lc2.OpenProposals}/{(TaiweiGovernanceDecisions.ShouldAutoInstall(lc) ? "true" : "false")}";
                Assert.Equal(v.GetString("expected"), actual);
                break;
            }
            default:
                throw new InvalidOperationException("unknown op: " + op);
        }
    }
}
