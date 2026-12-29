using System.Text.Json;
using Formal.Vectors;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-56..R-60 (#228). Replay Formal.References directly on Longe.Agent.Core.References.</summary>
public sealed class ReferencesFormalVectorTests
{
    private const string FileName = "references-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static SensitivityLevel ParseSens(string value) => value switch
    {
        "public" => SensitivityLevel.Public,
        "internal" => SensitivityLevel.Internal,
        "confidential" => SensitivityLevel.Confidential,
        "secret" => SensitivityLevel.Secret,
        _ => throw new InvalidDataException($"Unknown sensitivity: {value}")
    };

    private static string ShowSens(SensitivityLevel level) => level switch
    {
        SensitivityLevel.Public => "public",
        SensitivityLevel.Internal => "internal",
        SensitivityLevel.Confidential => "confidential",
        SensitivityLevel.Secret => "secret",
        _ => throw new ArgumentOutOfRangeException(nameof(level))
    };

    private static WiringAuthState ParseWiring(string value) => value switch
    {
        "active" => WiringAuthState.Active,
        "revoked" => WiringAuthState.Revoked,
        "staleGen" => WiringAuthState.StaleGen,
        "unconfirmed" => WiringAuthState.Unconfirmed,
        _ => throw new InvalidDataException($"Unknown wiring state: {value}")
    };

    private static ProviderRunState ParseRun(string value) => value switch
    {
        "running" => ProviderRunState.Running,
        "pageClosed" => ProviderRunState.PageClosed,
        "workerDown" => ProviderRunState.WorkerDown,
        _ => throw new InvalidDataException($"Unknown provider run state: {value}")
    };

    private static ReferenceAccessContext ReadContext(JsonElement el) => new(
        CallerProject: el.GetProperty("callerProject").GetInt64().ToString(),
        CallerSession: el.GetProperty("callerSession").GetInt64().ToString(),
        CallerIncognito: el.GetProperty("callerIncognito").GetBoolean(),
        ModelMaxSensitivity: ParseSens(el.GetProperty("modelMaxSens").GetString()!),
        SessionWatermark: ParseSens(el.GetProperty("sessionWatermark").GetString()!),
        HasResourceGrant: el.GetProperty("hasResourceGrant").GetBoolean(),
        Wiring: ParseWiring(el.GetProperty("wiring").GetString()!),
        ProviderRun: ParseRun(el.GetProperty("providerRun").GetString()!),
        IsPageOnlyProvider: el.GetProperty("isPageOnlyProvider").GetBoolean());

    private static ReferenceTargetObject ReadTarget(JsonElement el) => new(
        Exists: el.GetProperty("existsObj").GetBoolean(),
        Kind: el.GetProperty("kind").GetString()!,
        TargetProject: el.GetProperty("targetProject").GetInt64().ToString(),
        TargetSession: el.GetProperty("targetSession").GetInt64().ToString(),
        TargetIncognito: el.GetProperty("targetIncognito").GetBoolean(),
        Sensitivity: ParseSens(el.GetProperty("sensitivity").GetString()!),
        HasLocalCorrelation: el.GetProperty("hasLocalCorrelation").GetBoolean());

    private static void AssertOutcome(JsonElement expected, ReferenceResolveOutcome actual)
    {
        var expStatus = expected.GetProperty("status").GetString();
        var expCode = expected.GetProperty("code").GetString();
        var actStatus = actual.Status switch
        {
            ReferenceOutcomeStatus.Missing => "missing",
            ReferenceOutcomeStatus.ProviderStopped => "providerStopped",
            ReferenceOutcomeStatus.Card => "card",
            _ => throw new ArgumentOutOfRangeException(nameof(actual))
        };
        Assert.Equal(expStatus, actStatus);
        Assert.Equal(expCode, actual.Code);
        if (expStatus == "card")
        {
            Assert.Equal(expected.GetProperty("level").GetString(), ShowSens(actual.EffectiveSensitivity!.Value));
            Assert.Equal(expected.GetProperty("publicOnly").GetBoolean(), actual.PublicOnly);
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        switch (op)
        {
            case "resolve":
            {
                var ctx = ReadContext(v.Element);
                var obj = ReadTarget(v.Element);
                var actual = ReferencePolicy.Resolve(ctx, obj);
                AssertOutcome(v.Expected, actual);
                // R-58: card rendering outcome matches resolve identically.
                Assert.Equal(actual, ReferencePolicy.RenderCardOutcome(ctx, obj));
                break;
            }
            case "replay":
            {
                var ctx = ReadContext(v.Element);
                var refs = v.Get("refs").EnumerateArray().Select(ReadTarget).ToArray();
                var actual = ReferencePolicy.Replay(ctx, refs);
                var expectedOutcomes = v.Expected.GetProperty("outcomes").EnumerateArray().ToArray();
                Assert.Equal(expectedOutcomes.Length, actual.Outcomes.Count);
                for (var i = 0; i < expectedOutcomes.Length; i++)
                    AssertOutcome(expectedOutcomes[i], actual.Outcomes[i]);
                Assert.Equal(v.Expected.GetProperty("watermark").GetString(), ShowSens(actual.Watermark));
                break;
            }
            case "slot":
            {
                var targetSession = v.Get("targetSession").GetInt64().ToString();
                var targetSlot = v.Get("targetSlot").GetInt64();
                var events = v.Get("events").EnumerateArray().Select(e => new JournalSlotEvent(
                    Seq: e.GetProperty("seq").GetInt64(),
                    SessionId: e.GetProperty("sessionId").GetInt64().ToString(),
                    SlotId: e.GetProperty("slotId").GetInt64(),
                    IsRetryOrAttemptFailed: e.GetProperty("isRetryOrAttemptFailed").GetBoolean(),
                    IsCompacted: e.GetProperty("isCompacted").GetBoolean())).ToArray();
                var actual = ReferenceSlotResolver.Resolve(targetSession, targetSlot, events);
                if (v.Expected.ValueKind == JsonValueKind.Null)
                {
                    Assert.Null(actual);
                }
                else
                {
                    Assert.NotNull(actual);
                    Assert.Equal(v.Expected.GetProperty("seq").GetInt64(), actual!.Seq);
                    Assert.Equal(v.Expected.GetProperty("sessionId").GetInt64().ToString(), actual.SessionId);
                    Assert.Equal(v.Expected.GetProperty("slotId").GetInt64(), actual.SlotId);
                    Assert.Equal(v.Expected.GetProperty("isRetryOrAttemptFailed").GetBoolean(), actual.IsRetryOrAttemptFailed);
                    Assert.Equal(v.Expected.GetProperty("isCompacted").GetBoolean(), actual.IsCompacted);
                }
                break;
            }
            case "parse_uri":
            {
                var useExt = v.Get("useExtensions").GetBoolean();
                var raw = v.Get("raw").GetString()!;
                var reg = useExt ? ReferenceRegistry.Standard : ReferenceRegistry.Default;
                var actual = ReferenceParser.ParseUri(raw, reg);
                var expOk = v.Expected.GetProperty("ok").GetBoolean();
                Assert.True(expOk == actual.Ok, $"{name}: expected ok={expOk}, got ok={actual.Ok}, err={actual.Error}");
                if (expOk)
                {
                    Assert.NotNull(actual.Reference);
                    Assert.Equal(v.Expected.GetProperty("kind").GetString(), actual.Reference!.Kind);
                    Assert.Equal(v.Expected.GetProperty("id").GetString(), actual.Reference.Id);
                    var expSlot = v.Expected.GetProperty("slotId").ValueKind == JsonValueKind.Null ? null : v.Expected.GetProperty("slotId").GetString();
                    var expItem = v.Expected.GetProperty("itemId").ValueKind == JsonValueKind.Null ? null : v.Expected.GetProperty("itemId").GetString();
                    Assert.Equal(expSlot, actual.Reference.SlotId);
                    Assert.Equal(expItem, actual.Reference.ItemId);
                    var expSpan = v.Expected.GetProperty("span");
                    if (expSpan.ValueKind == JsonValueKind.Null)
                    {
                        Assert.Null(actual.Reference.Span);
                    }
                    else
                    {
                        Assert.NotNull(actual.Reference.Span);
                        Assert.Equal(expSpan.GetProperty("start").GetInt32(), actual.Reference.Span!.Start);
                        Assert.Equal(expSpan.GetProperty("end").GetInt32(), actual.Reference.Span.End);
                    }
                }
                else
                {
                    Assert.Equal(v.Expected.GetProperty("error").GetString(), actual.Error);
                }
                break;
            }
            case "owner":
            {
                var ctx = ReadContext(v.Element);
                var obj = ReadTarget(v.Element);
                var bindingEl = v.Get("binding");
                ReferenceKindOwner? owner = bindingEl.ValueKind == JsonValueKind.Null
                    ? null
                    : new ReferenceKindOwner(
                        bindingEl.GetProperty("packageId").GetString()!,
                        bindingEl.GetProperty("publisherFingerprint").GetString()!);
                var spec = new ReferenceKindSpec(
                    obj.Kind, obj.Kind, $"longe://{obj.Kind}/", ReferenceScope.Session, "",
                    BuiltIn: false, AllowItemPath: true, RequireItemPath: obj.Kind == "dengxia",
                    AllowSpanSuffix: obj.Kind == "dengxia", Owner: owner, UsesResourceGrant: true);
                var reg = ReferenceRegistry.Default.WithExtensions([spec]);
                var providerPkg = v.Get("providerPackageId").GetString()!;
                var providerFp = v.Get("providerFingerprint").GetString()!;
                var actual = ReferencePolicy.ResolveOwned(spec, providerPkg, providerFp, ctx, obj, reg);
                AssertOutcome(v.Expected, actual);
                // Also verify string-identity overload matches identically.
                var identity = $"{providerPkg}@{providerFp}";
                Assert.Equal(actual, ReferencePolicy.ResolveOwned(spec, identity, ctx, obj, reg));
                break;
            }
            default:
                throw new InvalidDataException($"Unknown vector op: {op}");
        }
    }
}
