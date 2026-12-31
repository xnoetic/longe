using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-11..R-15, R-22, R-24, R-29, R-37. Replay Formal.Admission on the shipped Longe.Core.Admission.</summary>
public sealed class AdmissionFormalVectorTests
{
    private const string FileName = "admission-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string[] Strings(FormalVector v, string key) =>
        v.Get(key).EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static Contract ParseContract(string text)
    {
        var parts = text.Split('/');
        return new Contract(Version3.Parse(parts[0]) ?? throw new InvalidDataException(text), int.Parse(parts[1]));
    }

    private static Declaration Kind(string name) =>
        Admission.Order.Single(d => Admission.Name(d) == name);

    private static Signer SignerOf(string name) => name switch
    {
        "bundled" => Signer.Bundled,
        "local" => Signer.Local,
        "unknown" => Signer.Unknown,
        _ => throw new InvalidDataException(name)
    };

    private static ConfirmRule[]? ParseConfirmRules(JsonElement el) =>
        el.TryGetProperty("requiresConfirmation", out var rc)
            ? rc.EnumerateArray().Select(r => new ConfirmRule(
                r.GetProperty("path").GetString()!,
                r.GetProperty("methods").EnumerateArray().Select(m => m.GetString()!).ToArray())).ToArray()
            : null;

    private static string[]? ParseConfirmNotice(JsonElement el) =>
        el.TryGetProperty("confirmNotice", out var cn)
            ? cn.EnumerateArray().Select(s => s.GetString()!).ToArray()
            : null;

    private static NetworkDestination ParseDest(JsonElement el) =>
        new(el.GetProperty("id").GetString()!,
            el.GetProperty("origin").GetString()!,
            el.GetProperty("paths").EnumerateArray().Select(e => e.GetString()!).ToArray(),
            el.GetProperty("methods").EnumerateArray().Select(e => e.GetString()!).ToArray(),
            ParseConfirmRules(el),
            ParseConfirmNotice(el));

    private static NetworkDestination[] Dests(FormalVector v, string key) =>
        v.Get(key).EnumerateArray().Select(ParseDest).ToArray();

    private static NormalizedAccountSlot ParseAccount(JsonElement el) =>
        new(el.GetProperty("id").GetString()!,
            el.GetProperty("issuer").GetString()!,
            el.GetProperty("clientId").GetString()!,
            el.GetProperty("destination").GetString()!,
            el.GetProperty("audience").GetString()!,
            el.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()!).ToArray(),
            el.GetProperty("paths").EnumerateArray().Select(e => e.GetString()!).ToArray(),
            el.GetProperty("methods").EnumerateArray().Select(e => e.GetString()!).ToArray());

    private static NormalizedAccountSlot[] Accounts(FormalVector v, string key) =>
        v.Get(key).EnumerateArray().Select(ParseAccount).ToArray();

    private static HostFacts Host(FormalVector v) =>
        new(v.GetBoolean("mode"), Strings(v, "registered"), Strings(v, "contracts").Select(ParseContract).ToArray())
        {
            Interfaces = Strings(v, "interfaces"),
            LoopbackOrigins = Strings(v, "loopbackOrigins"),
        };

    private static PackageFacts Facts(FormalVector v, bool withSigner = true) =>
        new(withSigner && v.GetBoolean("envelope"), withSigner ? SignerOf(v.GetString("signer")) : Signer.Unknown,
            Strings(v, "declarations").Select(Kind).ToArray(), v.GetBoolean("outdated"), v.GetBoolean("fields"),
            v.GetString("contract"), Strings(v, "capabilities"), Strings(v, "experimental"))
        {
            Provides = Strings(v, "provides"), Consumes = Strings(v, "consumes"), Supersedes = Strings(v, "supersedes"),
            Worker = v.GetBoolean("worker"),
            Network = Dests(v, "network"),
            Accounts = Accounts(v, "accounts"),
        };

    private static string Text(AdmissionVerdict verdict) =>
        verdict.Accepted is { } c ? "accept:" + c.Version :
        verdict.Code == "UNSUPPORTED_DECLARATION" ? verdict.Code + ":" + string.Join(",", verdict.Detail) : verdict.Code;

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        string Expected() => v.GetString("expected");
        switch (op)
        {
            case "range":
                var range = v.GetString("kind") == "contract" ?
                    VersionRange.ParseContract(v.GetString("text")) : VersionRange.ParseDependency(v.GetString("text"));
                Assert.Equal(Expected(), range?.ToString() ?? "invalid");
                break;
            case "select":
                var parsed = VersionRange.ParseContract(v.GetString("text"));
                var contracts = Strings(v, "contracts").Select(ParseContract).ToArray();
                Assert.Equal(Expected(), parsed is { } r ? Admission.Select(contracts, r)?.Version.ToString() ?? "none" : "invalid");
                break;
            case "caps":
                Assert.Equal(v.Get("expected").GetBoolean(),
                    Admission.Allowed(Version3.Parse(v.GetString("version"))!.Value, Strings(v, "capabilities")));
                break;
            case "interface":
                var text = v.GetString("text");
                Assert.Equal(Expected(), !Interfaces.Named(text) ? "invalid" : Interfaces.Reserved(text) ? "reserved" : "named");
                break;
            case "inspect":
                Assert.Equal(Expected(), Text(Admission.Inspect(Host(v), Facts(v))));
                break;
            case "update":
                var updated = Admission.Update(Host(v), ParseContract(v.GetString("current")), Facts(v));
                Assert.Equal(Expected(), updated.Accepted is { } u ? "accept:" + u.Version : updated.Code);
                break;
            case "updateNetwork":
                var netUpdated = Admission.UpdateNetwork(Host(v), ParseContract(v.GetString("current")),
                    Dests(v, "currentNetwork"), Facts(v), v.GetBoolean("networkReconfirmed"));
                Assert.Equal(Expected(), netUpdated.Accepted is { } nu ? "accept:" + nu.Version : netUpdated.Code);
                break;
            case "updateAccounts":
                var accUpdated = Admission.UpdateAccounts(Host(v), ParseContract(v.GetString("current")),
                    Dests(v, "currentNetwork"), Accounts(v, "currentAccounts"), Facts(v),
                    v.GetBoolean("networkReconfirmed"), v.GetBoolean("accountReconfirmed"));
                Assert.Equal(Expected(), accUpdated.Accepted is { } au ? "accept:" + au.Version : accUpdated.Code);
                break;
            case "reinstall":
                var retained = v.Get("retained");
                var again = Admission.Reinstall(Host(v), retained.ValueKind == System.Text.Json.JsonValueKind.Null ? null : retained.GetInt32(),
                    v.Get("saved").GetBoolean(), Facts(v));
                Assert.Equal(Expected(), again.Accepted is { } a ? "accept:" + a.Version : again.Code);
                break;
            case "pack":
                var (signed, rejected) = Admission.Pack(Host(v), v.GetString("who") == "owner", Facts(v, withSigner: false));
                Assert.Equal(Expected(), signed is { } s ? "signed:" + s.Version :
                    rejected is { } x ? "rejected:" + Text(x) : "refused");
                break;
            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed()
    {
        var ops = FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray();
        Assert.Equal(new[] { "range", "select", "caps", "interface", "inspect", "update", "updateNetwork", "updateAccounts", "reinstall", "pack" }, ops);
    }
}
