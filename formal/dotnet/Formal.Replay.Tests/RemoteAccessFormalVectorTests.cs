using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-51..R-54 (D-104, #247). Replay Formal.RemoteAccess on Longe.Core.RemoteAccessPolicy.</summary>
public sealed class RemoteAccessFormalVectorTests
{
    private const string FileName = "remote-access-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static RemoteCallerKind ParseCaller(string s) => s switch
    {
        "localUi" => RemoteCallerKind.LocalUi,
        "localLg" => RemoteCallerKind.LocalLg,
        "remoteTunnel" => RemoteCallerKind.RemoteTunnel,
        _ => throw new InvalidDataException("Unknown caller: " + s)
    };

    private static RemoteAccessMode ParseMode(string s) => s switch
    {
        "readOnly" => RemoteAccessMode.ReadOnly,
        "ask" => RemoteAccessMode.Ask,
        "autoEdit" => RemoteAccessMode.AutoEdit,
        "fullAccess" => RemoteAccessMode.FullAccess,
        _ => throw new InvalidDataException("Unknown mode: " + s)
    };

    private static RemoteCapability ParseCap(string s) => s switch
    {
        "readState" => RemoteCapability.ReadState,
        "readSessions" => RemoteCapability.ReadSessions,
        "sendMessage" => RemoteCapability.SendMessage,
        "approveConfirmedCard" => RemoteCapability.ApproveConfirmedCard,
        "terminalHub" => RemoteCapability.TerminalHub,
        "developerPack" => RemoteCapability.DeveloperPack,
        "appInstall" => RemoteCapability.AppInstall,
        "appUninstall" => RemoteCapability.AppUninstall,
        "editModelKey" => RemoteCapability.EditModelKey,
        "addFolderGrant" => RemoteCapability.AddFolderGrant,
        "remoteSettingsAdmin" => RemoteCapability.RemoteSettingsAdmin,
        _ => throw new InvalidDataException("Unknown capability: " + s)
    };

    private static string DecisionName(RemoteDecision d) => d switch
    {
        RemoteDecision.Allow => "allow",
        RemoteDecision.AllowConfirmed => "allowConfirmed",
        RemoteDecision.DenyDisabled => "denyDisabled",
        RemoteDecision.DenyRevoked => "denyRevoked",
        RemoteDecision.DenyCapability => "denyCapability",
        RemoteDecision.DenyModeEscalation => "denyModeEscalation",
        RemoteDecision.DenyNeedsConfirmation => "denyNeedsConfirmation",
        _ => throw new InvalidDataException("Unknown decision: " + d)
    };

    private static string ModeName(RemoteAccessMode m) => m switch
    {
        RemoteAccessMode.ReadOnly => "readOnly",
        RemoteAccessMode.Ask => "ask",
        RemoteAccessMode.AutoEdit => "autoEdit",
        RemoteAccessMode.FullAccess => "fullAccess",
        _ => throw new InvalidDataException("Unknown mode: " + m)
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "effectiveMode":
                Assert.Equal(
                    v.GetString("expected"),
                    ModeName(RemoteAccessPolicy.EffectiveMode(ParseCaller(v.GetString("caller")), ParseMode(v.GetString("requestedMode")))));
                break;
            case "forbidden":
                Assert.Equal(
                    v.Get("expected").GetBoolean(),
                    RemoteAccessPolicy.IsForbiddenForRemote(ParseCap(v.GetString("cap"))));
                break;
            case "authorize":
                var devices = v.Get("devices").EnumerateArray()
                    .Select(d => new RemoteDeviceRecord(
                        d.GetProperty("deviceId").GetString()!,
                        "test-device",
                        "fp",
                        d.GetProperty("gen").GetInt64(),
                        DateTimeOffset.UnixEpoch,
                        d.GetProperty("revoked").GetBoolean()))
                    .ToArray();
                var session = new RemoteTunnelIdentity(
                    v.GetString("sessionDeviceId"),
                    v.Get("sessionGen").GetInt64(),
                    v.GetBoolean("sessionActive"));
                var actual = RemoteAccessPolicy.Authorize(
                    v.GetBoolean("enabled"),
                    ParseCaller(v.GetString("caller")),
                    ParseCap(v.GetString("cap")),
                    ParseMode(v.GetString("requestedMode")),
                    v.GetBoolean("hasSideEffect"),
                    v.GetBoolean("cardConfirmed"),
                    v.GetBoolean("targetVersionMatch"),
                    v.GetBoolean("payloadHashMatch"),
                    session,
                    devices);
                Assert.Equal(v.GetString("expected"), DecisionName(actual));
                break;
            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed() =>
        Assert.Equal(new[] { "effectiveMode", "forbidden", "authorize" }, FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray());
}
