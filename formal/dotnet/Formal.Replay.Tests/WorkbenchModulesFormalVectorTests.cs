using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>M5 #135, R-90..R-93, D-71. Exhaustively replays every Formal.WorkbenchModules vector against Host rules.</summary>
public sealed class WorkbenchModulesFormalVectorTests
{
    private const string FileName = "workbench-modules-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static WorkbenchModuleKind ParseModule(string text) => text switch
    {
        "models" => WorkbenchModuleKind.Models,
        "usage" => WorkbenchModuleKind.Usage,
        "terminal" => WorkbenchModuleKind.Terminal,
        _ => throw new InvalidOperationException(text)
    };

    private static ModuleRunState ParseRunState(string text) => text switch
    {
        "active" => ModuleRunState.Active,
        "disabled" => ModuleRunState.Disabled,
        "repair" => ModuleRunState.Repair,
        "removed" => ModuleRunState.Removed,
        _ => throw new InvalidOperationException(text)
    };

    private static string RunStateText(ModuleRunState state) => state switch
    {
        ModuleRunState.Active => "active",
        ModuleRunState.Disabled => "disabled",
        ModuleRunState.Repair => "repair",
        ModuleRunState.Removed => "removed",
        _ => throw new InvalidOperationException(state.ToString())
    };

    private static int? ParseOptInt(JsonElement el) =>
        el.ValueKind == JsonValueKind.Null ? null : el.GetInt32();

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "admit":
                var outAdmit = WorkbenchModuleRules.AdmitTakeover(
                    ParseModule(v.GetString("module")),
                    v.GetBoolean("supersedes"),
                    v.GetBoolean("bundled"));
                Assert.Equal(v.GetString("expected"), outAdmit);
                break;

            case "step":
                var kind = ParseModule(v.GetString("module"));
                var initial = new ModuleSlotState(
                    ParseOptInt(v.Get("consent")),
                    ParseRunState(v.GetString("providerState")),
                    InFlightVoided: false,
                    ReselectRequired: false,
                    SecretsExposed: false);
                var actEl = v.Get("action");
                ModuleAction act = actEl.GetProperty("act").GetString() switch
                {
                    "install" => new ModuleAction.Install(
                        actEl.GetProperty("incoming").GetInt32(),
                        actEl.GetProperty("supersedes").GetBoolean(),
                        ParseOptInt(actEl.GetProperty("seen"))),
                    "manualSwitch" => new ModuleAction.ManualSwitch(ParseOptInt(actEl.GetProperty("target"))),
                    "providerStatus" => new ModuleAction.ProviderStatus(ParseRunState(actEl.GetProperty("state").GetString()!)),
                    "reselectModel" => new ModuleAction.ReselectModel(),
                    var unknown => throw new InvalidOperationException(unknown)
                };
                var (actualOut, actualNext) = WorkbenchModuleRules.Step(kind, initial, act);
                var expected = v.Expected;
                Assert.Equal(expected.GetProperty("out").GetString(), actualOut);
                var expNext = expected.GetProperty("next");
                Assert.Equal(ParseOptInt(expNext.GetProperty("consent")), actualNext.Consent);
                Assert.Equal(expNext.GetProperty("providerState").GetString(), RunStateText(actualNext.ProviderState));
                Assert.Equal(expNext.GetProperty("owner").GetInt32(), WorkbenchModuleRules.EffectiveOwner(actualNext));
                Assert.Equal(expNext.GetProperty("inFlightVoided").GetBoolean(), actualNext.InFlightVoided);
                Assert.Equal(expNext.GetProperty("reselectRequired").GetBoolean(), actualNext.ReselectRequired);
                Assert.Equal(expNext.GetProperty("secretsExposed").GetBoolean(), actualNext.SecretsExposed);
                break;

            case "viewAlive":
                Assert.Equal(v.GetBoolean("expected"),
                    WorkbenchModuleRules.IsModuleViewAlive(
                        v.GetBoolean("providerActive"),
                        v.GetBoolean("providerGenMatch"),
                        v.GetBoolean("hostActive"),
                        v.GetBoolean("hostGenMatch"),
                        v.GetBoolean("consentUsable")));
                break;

            case "viewQuota":
                Assert.Equal(v.GetBoolean("expected"),
                    WorkbenchModuleRules.CanOpenView(
                        v.GetInt32("appLive"),
                        v.GetInt32("totalLive"),
                        v.GetInt32("maxPerApp"),
                        v.GetInt32("maxGlobal")));
                break;

            default:
                throw new InvalidOperationException(op);
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var counts = FormalVectors.All(FileName).GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(["admit", "step", "viewAlive", "viewQuota"], counts.Keys.Order());
        // R-91: three module kinds × supersedes × bundled signer.
        Assert.Equal(3 * 2 * 2, counts["admit"]);
        Assert.Equal(156, counts["step"]);
        Assert.Equal(32, counts["viewAlive"]);
        Assert.Equal(8, counts["viewQuota"]);
    }
}
