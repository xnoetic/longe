using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-79..R-81. Replay Formal.AppNetwork on the shipped Longe.Core.AppNetworkPolicy.</summary>
public sealed class AppNetworkFormalVectorTests
{
    private const string FileName = "app-network-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string[] Strings(JsonElement arr) =>
        arr.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static ConfirmRule[]? ParseConfirmRules(JsonElement el) =>
        el.TryGetProperty("requiresConfirmation", out var rc)
            ? rc.EnumerateArray().Select(r => new ConfirmRule(
                r.GetProperty("path").GetString()!,
                Strings(r.GetProperty("methods")))).ToArray()
            : null;

    private static string[]? ParseConfirmNotice(JsonElement el) =>
        el.TryGetProperty("confirmNotice", out var cn) ? Strings(cn) : null;

    private static NetworkDestination ParseDest(JsonElement el) =>
        new(el.GetProperty("id").GetString()!,
            el.GetProperty("origin").GetString()!,
            Strings(el.GetProperty("paths")),
            Strings(el.GetProperty("methods")),
            ParseConfirmRules(el),
            ParseConfirmNotice(el));

    private static Signer ParseSigner(string name) => name switch
    {
        "bundled" => Signer.Bundled,
        "local" => Signer.Local,
        "unknown" => Signer.Unknown,
        _ => throw new InvalidDataException(name)
    };

    private static NetworkRunState ParseRunState(string name) => name switch
    {
        "active" => NetworkRunState.Active,
        "disabled" => NetworkRunState.Disabled,
        "repair" => NetworkRunState.Repair,
        "removed" => NetworkRunState.Removed,
        "pending" => NetworkRunState.Pending,
        _ => throw new InvalidDataException(name)
    };

    private static NetworkIpClass ParseIpClass(string name) => name switch
    {
        "public" => NetworkIpClass.Public,
        "tunFakeIp" => NetworkIpClass.TunFakeIp,
        "loopback" => NetworkIpClass.Loopback,
        "private" => NetworkIpClass.Private,
        "linkLocal" => NetworkIpClass.LinkLocal,
        "reserved" => NetworkIpClass.Reserved,
        _ => throw new InvalidDataException(name)
    };

    private static NetworkMachineEvent ParseEvent(JsonElement el) => el.GetProperty("event").GetString() switch
    {
        "start" => new NetworkMachineEvent.Start(
            el.GetProperty("reqId").GetInt64(),
            el.GetProperty("callerGen").GetInt64(),
            el.GetProperty("isWorker").GetBoolean(),
            el.GetProperty("isTrial").GetBoolean(),
            el.GetProperty("policyOk").GetBoolean(),
            el.GetProperty("destId").GetString()!),
        "disable" => new NetworkMachineEvent.Disable(),
        "enterRepair" => new NetworkMachineEvent.EnterRepair(),
        "uninstall" => new NetworkMachineEvent.Uninstall(),
        "beginPending" => new NetworkMachineEvent.BeginPending(),
        "changeGeneration" => new NetworkMachineEvent.ChangeGeneration(),
        "closePage" => new NetworkMachineEvent.ClosePage(el.GetProperty("reqId").GetInt64()),
        "complete" => new NetworkMachineEvent.Complete(
            el.GetProperty("reqId").GetInt64(),
            el.GetProperty("status").GetInt32(),
            el.GetProperty("hasLocation").GetBoolean(),
            el.GetProperty("mediaType").GetString()!,
            el.GetProperty("bodyBytes").GetInt64(),
            el.GetProperty("timedOut").GetBoolean()),
        var other => throw new InvalidDataException("Unknown event: " + other)
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "admit":
                var req = new NetworkRequestCheck(
                    ParseRunState(v.GetString("appState")),
                    v.Get("appGen").GetInt64(),
                    v.Get("callerGen").GetInt64(),
                    v.GetBoolean("isWorker"),
                    v.GetBoolean("isTrial"),
                    ParseSigner(v.GetString("signer")),
                    Strings(v.Get("allowedLoopback")),
                    v.Get("manifest").EnumerateArray().Select(ParseDest).ToArray(),
                    v.Get("recentCount").GetInt32(),
                    v.GetString("destId"),
                    v.GetString("rawPath"),
                    v.GetString("method"),
                    v.Get("bodyBytes").GetInt64());
                var admitted = AppNetworkPolicy.AdmitRequest(AppNetworkPolicy.DefaultLimits, req);
                Assert.Equal(v.GetString("expected"), admitted.Allowed is { } d ? "allow:" + d.Id : admitted.Code);
                break;

            case "transport":
                var dest = ParseDest(v.Get("dest"));
                var route = AppNetworkPolicy.SelectRoute(dest, v.GetBoolean("systemProxy"));
                var ips = v.Get("resolvedIps").EnumerateArray().Select(e => ParseIpClass(e.GetString()!)).ToArray();
                var verdict = AppNetworkPolicy.CheckTransport(dest, route, ips,
                    v.GetBoolean("proxyAvailable"), v.GetBoolean("certValid"));
                var routeText = route == NetworkRouteKind.Direct ? "direct" : "proxy";
                var verdictText = verdict.Kind == "reject" ? verdict.Code : verdict.Kind;
                Assert.Equal(v.GetString("expected"), routeText + ":" + verdictText);
                break;

            case "response":
                var resp = AppNetworkPolicy.EvaluateResponse(
                    AppNetworkPolicy.DefaultLimits,
                    v.Get("status").GetInt32(),
                    v.GetBoolean("hasLocation"),
                    v.GetString("mediaType"),
                    v.Get("bodyBytes").GetInt64(),
                    v.GetBoolean("timedOut"));
                Assert.Equal(v.GetString("expected"), resp.Status is { } st ? "deliver:" + st : resp.Code);
                break;

            case "headers":
                var headers = v.Get("headers").EnumerateArray()
                    .Select(e => (e.GetProperty("name").GetString()!, e.GetProperty("value").GetString()!))
                    .ToArray();
                var filtered = AppNetworkPolicy.FilterResponseHeaders(headers).Select(p => p.Name).ToArray();
                Assert.Equal(Strings(v.Get("expected")), filtered);
                break;

            case "lifecycle":
                var init = new NetworkMachineState(
                    ParseRunState(v.GetString("appState")),
                    v.Get("currentGen").GetInt64(),
                    []);
                var events = v.Get("events").EnumerateArray().Select(ParseEvent).ToArray();
                var (_, outcomes) = AppNetworkPolicy.Run(AppNetworkPolicy.DefaultLimits, init, events);
                Assert.Equal(Strings(v.Get("expected")), outcomes.Select(o => o.Render()).ToArray());
                break;

            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed()
    {
        var ops = FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray();
        Assert.Equal(new[] { "admit", "transport", "response", "headers", "lifecycle" }, ops);
    }
}
