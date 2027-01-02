using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-83..R-86, D-118, D-119. Replay Formal.AppAccounts on the shipped Longe.Core.AppAccountPolicy.</summary>
public sealed class AppAccountsFormalVectorTests
{
    private const string FileName = "app-accounts-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string[] Strings(JsonElement arr) =>
        arr.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static AccountTriple ParseTriple(JsonElement el) =>
        new(el.GetProperty("profile").GetString()!,
            el.GetProperty("issuer").GetString()!,
            el.GetProperty("clientId").GetString()!);

    private static AccountMasterRecord ParseMaster(JsonElement el) =>
        new(ParseTriple(el.GetProperty("triple")),
            el.GetProperty("refreshToken").GetString()!,
            el.GetProperty("displayName").GetString()!,
            Strings(el.GetProperty("approvedAudiences")),
            Strings(el.GetProperty("approvedScopes")));

    private static AccountConsentRecord ParseConsent(JsonElement el) =>
        new(el.GetProperty("appId").GetString()!,
            el.GetProperty("keyFp").GetString()!,
            el.GetProperty("slotId").GetString()!,
            ParseTriple(el.GetProperty("triple")),
            el.GetProperty("destinationId").GetString()!,
            el.GetProperty("audience").GetString()!,
            Strings(el.GetProperty("scopes")),
            Strings(el.GetProperty("paths")),
            Strings(el.GetProperty("methods")));

    private static AccountAccessTokenRecord ParseAccess(JsonElement el) =>
        new(ParseTriple(el.GetProperty("triple")),
            el.GetProperty("appId").GetString()!,
            el.GetProperty("slotId").GetString()!,
            el.GetProperty("audience").GetString()!,
            Strings(el.GetProperty("scopes")),
            el.GetProperty("value").GetString()!);

    private static AccountRecipient ParseRecipient(JsonElement el) => el.GetProperty("kind").GetString() switch
    {
        "appPage" => AccountRecipient.AppPage,
        "appWorker" => AccountRecipient.AppWorker,
        "agent" => AccountRecipient.Agent,
        "logOrExport" => AccountRecipient.LogOrExport,
        "issuer" => AccountRecipient.IssuerEndpoint(el.GetProperty("issuer").GetString()!, el.GetProperty("clientId").GetString()!),
        "business" => AccountRecipient.BusinessDestination(el.GetProperty("origin").GetString()!),
        var other => throw new InvalidDataException("Unknown recipient: " + other)
    };

    private static AccountOutboundToken ParseOutbound(JsonElement el) => el.GetProperty("kind").GetString() switch
    {
        "none" => AccountOutboundToken.None,
        "refresh" => AccountOutboundToken.Refresh(ParseTriple(el.GetProperty("triple")), el.GetProperty("value").GetString()!),
        "access" => AccountOutboundToken.Access(ParseAccess(el.GetProperty("token"))),
        var other => throw new InvalidDataException("Unknown outbound token: " + other)
    };

    private static AccountExchangeErrorKind ParseError(string name) => name switch
    {
        "invalid_target" => AccountExchangeErrorKind.InvalidTarget,
        "invalid_scope" => AccountExchangeErrorKind.InvalidScope,
        "invalid_grant" => AccountExchangeErrorKind.InvalidGrant,
        "network_error" => AccountExchangeErrorKind.NetworkError,
        _ => throw new InvalidDataException("Unknown exchange error: " + name)
    };

    private static AccountMachineEvent ParseEvent(JsonElement el) => el.GetProperty("event").GetString() switch
    {
        "signIn" => new AccountMachineEvent.SignIn(ParseMaster(el.GetProperty("master"))),
        "grantConsent" => new AccountMachineEvent.GrantConsent(ParseConsent(el.GetProperty("consent"))),
        "cacheAccess" => new AccountMachineEvent.CacheAccess(ParseAccess(el.GetProperty("token"))),
        "revokeApp" => new AccountMachineEvent.RevokeApp(el.GetProperty("appId").GetString()!, el.GetProperty("slotId").GetString()!),
        "uninstallApp" => new AccountMachineEvent.UninstallApp(
            el.GetProperty("appId").GetString()!,
            el.GetProperty("remainingTriples").EnumerateArray().Select(ParseTriple).ToArray()),
        "rotateAppKey" => new AccountMachineEvent.RotateAppKey(el.GetProperty("appId").GetString()!),
        "signOutTriple" => new AccountMachineEvent.SignOutTriple(ParseTriple(el.GetProperty("triple"))),
        "exchangeFailed" => new AccountMachineEvent.ExchangeFailed(
            ParseTriple(el.GetProperty("triple")),
            ParseError(el.GetProperty("error").GetString()!)),
        var other => throw new InvalidDataException("Unknown event: " + other)
    };

    private static AccountMachineState ParseState(FormalVector v, bool withAccess = true) =>
        new(v.Get("masters").EnumerateArray().Select(ParseMaster).ToArray(),
            v.Get("consents").EnumerateArray().Select(ParseConsent).ToArray(),
            withAccess ? v.Get("accessCache").EnumerateArray().Select(ParseAccess).ToArray() : []);

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "selectAccount":
                Assert.Equal(v.GetString("expected"), AppAccountPolicy.SelectedAccount(
                    v.GetString("active"), v.GetString("target"), Strings(v.Get("saved")), v.GetBoolean("verified")));
                break;

            case "canSend":
                Assert.Equal(v.GetBoolean("expected"),
                    AppAccountPolicy.CanSendToken(ParseRecipient(v.Get("recipient")), ParseOutbound(v.Get("token"))));
                break;

            case "echo":
                var verdict = AppAccountPolicy.DeliverCheckedResponse(
                    v.Get("status").GetInt32(),
                    v.GetBoolean("containsAccess"),
                    v.GetBoolean("containsRefresh"));
                Assert.Equal(v.GetString("expected"), verdict.Render());
                break;

            case "status":
                var st = ParseState(v, withAccess: false);
                var status = AppAccountPolicy.StatusForApp(st, v.GetString("appId"), v.GetString("keyFp"), v.GetString("slotId"));
                var exp = v.Get("expected");
                Assert.Equal(exp.GetProperty("available").GetBoolean(), status.Available);
                var expName = exp.GetProperty("displayName");
                Assert.Equal(expName.ValueKind == JsonValueKind.Null ? null : expName.GetString(), status.DisplayName);
                Assert.Equal(Strings(exp.GetProperty("scopes")), status.Scopes);
                break;

            case "inject":
                var ist = ParseState(v, withAccess: true);
                var injected = AppAccountPolicy.SelectInjection(
                    ist,
                    v.GetString("appId"), v.GetString("keyFp"),
                    v.GetBoolean("appActive"), v.GetBoolean("genMatch"),
                    v.GetString("slotId"), v.GetString("destId"), v.GetString("destOrigin"),
                    v.GetString("rawPath"), v.GetString("method"));
                Assert.Equal(v.GetString("expected"), injected.Render());
                break;

            case "exchange":
                var est = new AccountMachineState(
                    v.Get("masters").EnumerateArray().Select(ParseMaster).ToArray(), [], []);
                var ex = AppAccountPolicy.SelectExchange(
                    est, ParseTriple(v.Get("triple")), v.GetString("targetIssuer"), v.GetString("requestedClientId"));
                Assert.Equal(v.GetString("expected"), ex.Render());
                break;

            case "lifecycle":
                var init = ParseState(v, withAccess: true);
                var events = v.Get("events").EnumerateArray().Select(ParseEvent).ToArray();
                var (finalSt, outs) = AppAccountPolicy.Run(init, events);
                var le = v.Get("expected");
                Assert.Equal(Strings(le.GetProperty("outcomes")), outs);
                var tripleA = new AccountTriple("prof-1", "https://id.example.com", "client-a");
                var tripleB = new AccountTriple("prof-1", "https://id.example.com", "client-b");
                Assert.Equal(le.GetProperty("masterA").GetBoolean(), AppAccountPolicy.HasMaster(finalSt, tripleA));
                Assert.Equal(le.GetProperty("masterB").GetBoolean(), AppAccountPolicy.HasMaster(finalSt, tripleB));
                Assert.Equal(le.GetProperty("app1Inject").GetString(),
                    AppAccountPolicy.SelectInjection(finalSt, "app.one", "fp1", true, true, "main", "svcA", "https://svc-a.example", "/open/v1/books/1", "GET").Render());
                Assert.Equal(le.GetProperty("app2Inject").GetString(),
                    AppAccountPolicy.SelectInjection(finalSt, "app.two", "fp2", true, true, "main", "svcB", "https://svc-b.example", "/open/v1/works/pub", "POST").Render());
                Assert.Equal(le.GetProperty("app3Inject").GetString(),
                    AppAccountPolicy.SelectInjection(finalSt, "app.three", "fp3", true, true, "main", "svcA", "https://svc-a.example", "/open/v1/books/1", "GET").Render());
                break;

            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed()
    {
        var ops = FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray();
        Assert.Equal(new[] { "canSend", "echo", "status", "inject", "exchange", "lifecycle", "selectAccount" }, ops);
    }
}
