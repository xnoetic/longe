using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-111..R-115, Workbench R-77, Calendar R-8, D-144.
/// Replays ALL 103 deterministic vectors from Formal.GitHubApp on shipped Longe.Core implementations.</summary>
public sealed class GitHubAppFormalVectorTests
{
    private const string FileName = "github-app-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string[] Strings(JsonElement arr) =>
        arr.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static string? OptString(JsonElement el) =>
        el.ValueKind == JsonValueKind.Null ? null : el.GetString();

    private static int? OptInt(JsonElement el) =>
        el.ValueKind == JsonValueKind.Null ? null : el.GetInt32();

    private static Signer ParseSigner(string name) => name switch
    {
        "bundled" => Signer.Bundled,
        "localKey" or "local" => Signer.Local,
        "unknown" => Signer.Unknown,
        _ => throw new InvalidDataException(name)
    };

    private static GraphQlOpKind ParseGraphQlKind(string name) => name switch
    {
        "singleQuery" => GraphQlOpKind.SingleQuery,
        "mutation" => GraphQlOpKind.Mutation,
        "subscription" => GraphQlOpKind.Subscription,
        "multiOp" => GraphQlOpKind.MultiOp,
        "parseError" => GraphQlOpKind.ParseError,
        _ => throw new InvalidDataException(name)
    };

    private static GitHubRepoVisibility ParseVis(string name) => name switch
    {
        "public" => GitHubRepoVisibility.Public,
        "private" => GitHubRepoVisibility.Private,
        "internal" => GitHubRepoVisibility.Internal,
        "unknown" => GitHubRepoVisibility.Unknown,
        _ => throw new InvalidDataException(name)
    };

    private static GitHubSensitivityLevel ParseSens(string name) => name switch
    {
        "public" => GitHubSensitivityLevel.Public,
        "internal" => GitHubSensitivityLevel.Internal,
        "confidential" => GitHubSensitivityLevel.Confidential,
        "secret" => GitHubSensitivityLevel.Secret,
        _ => throw new InvalidDataException(name)
    };

    private static string RenderSens(GitHubSensitivityLevel s) => s switch
    {
        GitHubSensitivityLevel.Public => "public",
        GitHubSensitivityLevel.Internal => "internal",
        GitHubSensitivityLevel.Confidential => "confidential",
        GitHubSensitivityLevel.Secret => "secret",
        _ => throw new InvalidDataException(s.ToString())
    };

    private static GitHubActionCaller ParseCaller(string name) => name switch
    {
        "githubAppPage" => GitHubActionCaller.GitHubAppPage,
        "agentPropose" => GitHubActionCaller.AgentPropose,
        "ordinaryRequestBridge" => GitHubActionCaller.OrdinaryRequestBridge,
        _ => throw new InvalidDataException(name)
    };

    private static GitHubActionKind ParseAction(string name) => name switch
    {
        "comment" => GitHubActionKind.Comment,
        "reviewComment" => GitHubActionKind.ReviewComment,
        "createIssue" => GitHubActionKind.CreateIssue,
        "setIssueState" => GitHubActionKind.SetIssueState,
        "addLabels" => GitHubActionKind.AddLabels,
        "removeLabel" => GitHubActionKind.RemoveLabel,
        "submitReview" => GitHubActionKind.SubmitReview,
        _ => throw new InvalidDataException(name)
    };

    private static GitHubActionTicketState ParseTicketState(string name) => name switch
    {
        "pending" => GitHubActionTicketState.Pending,
        "confirmed" => GitHubActionTicketState.Confirmed,
        "consumed" => GitHubActionTicketState.Consumed,
        "invalidated" => GitHubActionTicketState.Invalidated,
        "unknownOutcome" => GitHubActionTicketState.UnknownOutcome,
        "settled" => GitHubActionTicketState.Settled,
        "notFoundUncertain" => GitHubActionTicketState.NotFoundUncertain,
        _ => throw new InvalidDataException(name)
    };

    private static string RenderVibeSource(CalendarVibeSourceKind kind) => kind switch
    {
        CalendarVibeSourceKind.GhCli => "ghCli",
        CalendarVibeSourceKind.GitHubAppCache => "githubAppCache",
        CalendarVibeSourceKind.Unavailable => "unavailable",
        _ => throw new InvalidDataException(kind.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "providerBind":
            {
                var req = new GitHubProviderBindRequest(
                    v.GetString("issuer"),
                    v.GetString("packageId"),
                    v.GetString("publisherFingerprint"),
                    v.GetString("clientId"),
                    v.GetString("officialFingerprint"),
                    v.GetString("officialClientId"),
                    v.GetBoolean("devMode"),
                    ParseSigner(v.GetString("signer")),
                    Strings(v.Get("allowedLoopback")),
                    OptString(v.Get("loopbackOrigin")));
                Assert.Equal(v.GetString("expected"), GitHubAppPolicy.AdmitBuiltInProvider(req));
                break;
            }

            case "discovery":
            {
                var d = new GitHubDiscoveryCheck(
                    v.GetString("issuer"),
                    v.GetString("deviceAuthEndpoint"),
                    v.GetString("verificationUri"),
                    v.GetString("tokenEndpoint"),
                    v.GetString("userInfoEndpoint"),
                    v.GetBoolean("allEndpointsSameOriginAsIssuer"));
                Assert.Equal(v.GetString("expected"), GitHubAppPolicy.ValidateProviderEndpoints(d));
                break;
            }

            case "deviceFlow":
            {
                var init = new GitHubDeviceFlowState(
                    "polling", "dc-secret-123", "ABCD-1234",
                    v.Get("initialInterval").GetInt32(), 900, []);
                var next = GitHubAppPolicy.StepDeviceFlow(
                    init,
                    v.GetString("event"),
                    OptInt(v.Get("serverInterval")),
                    OptString(v.Get("subject")),
                    v.GetBoolean("hasRefreshToken"),
                    v.GetBoolean("hasExpiresIn"));
                var snap = GitHubAppPolicy.UiSnapshot(next);
                var exp = v.Get("expected");
                Assert.Equal(exp.GetProperty("phase").GetString(), next.Phase);
                Assert.Equal(exp.GetProperty("intervalSec").GetInt32(), next.IntervalSec);
                Assert.Equal(exp.GetProperty("persistedCount").GetInt32(), next.PersistedMasters.Count);
                Assert.Equal(exp.GetProperty("snapshotHasDeviceCode").GetBoolean(), snap.HasDeviceCode);
                break;
            }

            case "tokenRotation":
            {
                var init = new GitHubRotationState(
                    ["acct-a", "acct-b"],
                    [("acct-a", "ghu_old_a"), ("acct-b", "ghu_b")],
                    ["acct-a"]);
                var outcome = v.GetString("outcome");
                var acct = v.GetString("account");
                var newAccess = outcome == "rotated" ? "ghu_new_a" : outcome == "keychain_write_failed" ? "ghu_mem_only" : null;
                var (next, code) = GitHubAppPolicy.ApplyRefreshOutcome(init, acct, outcome, newAccess);
                var exp = v.Get("expected");
                Assert.Equal(exp.GetProperty("code").GetString(), code);
                Assert.Equal(exp.GetProperty("masterRetainedA").GetBoolean(), next.Masters.Contains("acct-a", StringComparer.Ordinal));
                Assert.Equal(exp.GetProperty("masterRetainedB").GetBoolean(), next.Masters.Contains("acct-b", StringComparer.Ordinal));
                Assert.Equal(exp.GetProperty("accessCountA").GetInt32(), next.SharedAccess.Count(x => x.AccountKey == "acct-a"));
                break;
            }

            case "partitionErase":
            {
                var stage = v.GetString("stage");
                var part = v.GetString("partition");
                var map = stage switch
                {
                    "active" => new Dictionary<string, string> { ["part-a"] = "active", ["part-b"] = "active" },
                    "pendingErase" or "afterRestart" => new Dictionary<string, string> { ["part-a"] = "pendingErase", ["part-b"] = "active" },
                    "erased" => new Dictionary<string, string> { ["part-a"] = "erased", ["part-b"] = "active" },
                    _ => throw new InvalidDataException(stage)
                };
                Assert.Equal(v.GetString("expected"), GitHubAppPolicy.ReadPartitionCache(map, part));
                break;
            }

            case "graphqlManifest":
            {
                var kinds = Strings(v.Get("kinds")).Select((k, idx) => ($"q{idx}", ParseGraphQlKind(k))).ToArray();
                Assert.Equal(v.GetBoolean("expected"), GraphQlPolicy.AdmitManifestKinds(kinds));
                break;
            }

            case "graphqlRuntime":
            {
                var decls = new (string Id, GraphQlOpKind OpKind)[]
                {
                    ("inbox", GraphQlOpKind.SingleQuery),
                    ("badMut", GraphQlOpKind.Mutation)
                };
                var actual = GraphQlPolicy.AdmitRuntimeRequest(
                    decls,
                    v.GetString("queryId"),
                    v.GetBoolean("hasRawQueryText"),
                    v.GetBoolean("hasRawPostBody"));
                Assert.Equal(v.GetBoolean("expected"), actual);
                break;
            }

            case "ifNoneMatch":
            {
                var actual = AppNetworkPolicy.AdmitIfNoneMatch(v.GetString("method"), OptString(v.Get("ifNoneMatch")));
                Assert.Equal(v.GetBoolean("expected"), actual);
                break;
            }

            case "conditionalResponse":
            {
                var actual = AppNetworkPolicy.EvaluateConditionalResponse(
                    v.GetBoolean("appActive"),
                    v.GetBoolean("genMatch"),
                    v.GetBoolean("hadIfNoneMatch"),
                    v.Get("status").GetInt32(),
                    v.Get("bodyBytes").GetInt64(),
                    v.GetString("mediaType"),
                    v.GetBoolean("echoAccess"),
                    v.GetBoolean("echoRefresh"));
                Assert.Equal(v.GetString("expected"), actual);
                break;
            }

            case "githubPointer":
            {
                var parsed = GitHubAppPolicy.ParseGitHubPointer(v.GetString("raw"));
                var exp = v.Get("expected");
                if (exp.ValueKind == JsonValueKind.Null)
                {
                    Assert.Null(parsed);
                }
                else
                {
                    Assert.NotNull(parsed);
                    Assert.Equal(exp.GetProperty("owner").GetString(), parsed!.Owner);
                    Assert.Equal(exp.GetProperty("repo").GetString(), parsed.Repo);
                    Assert.Equal(exp.GetProperty("kind").GetString(), parsed.Kind);
                    Assert.Equal(exp.GetProperty("number").GetInt32(), parsed.Number);
                }
                break;
            }

            case "repoSensitivity":
            {
                var vis = ParseVis(v.GetString("visibility"));
                var claimed = ParseSens(v.GetString("pageClaimed"));
                var maxS = ParseSens(v.GetString("modelMaxSens"));
                var exp = v.Get("expected");
                Assert.Equal(exp.GetProperty("effective").GetString(), RenderSens(GitHubAppPolicy.EffectiveSensitivity(vis, claimed)));
                Assert.Equal(exp.GetProperty("canEgress").GetBoolean(), GitHubAppPolicy.CanEgressGitHubMaterial(vis, claimed, maxS));
                Assert.Equal(exp.GetProperty("canPersistBody").GetBoolean(), GitHubAppPolicy.CanPersistBodyToDisk(vis, isUserDraft: false));
                Assert.Equal(exp.GetProperty("canPersistDraft").GetBoolean(), GitHubAppPolicy.CanPersistBodyToDisk(vis, isUserDraft: true));
                break;
            }

            case "githubAction":
            {
                var caller = ParseCaller(v.GetString("caller"));
                var action = ParseAction(v.GetString("action"));
                var sameAccount = v.GetBoolean("sameAccount");
                var ticketStateStr = OptString(v.Get("ticketState"));
                var liveHeadSha = name == "app-review-head-drifted" ? "def9999" : "abc1234";
                var digest = name == "app-review-digest-drifted" ? 2002 : 1001;
                var ticket = ticketStateStr == null
                    ? null
                    : new GitHubActionTicketSpec(
                        ParseTicketState(ticketStateStr),
                        "17485381",
                        "xnoetic/longe#433",
                        action,
                        1001,
                        "abc1234");
                var req = new GitHubActionCheckRequest(
                    caller,
                    AppActive: true,
                    ActiveAccountSubject: "17485381",
                    RequestAccountSubject: sameAccount ? "17485381" : "999999",
                    TargetId: "xnoetic/longe#433",
                    Action: action,
                    IsSelfAuthoredIssue: v.GetBoolean("isSelfAuthoredIssue"),
                    IsPullRequest: v.GetBoolean("isPullRequest"),
                    Digest: digest,
                    LiveHeadSha: liveHeadSha,
                    Ticket: ticket);
                Assert.Equal(v.GetString("expected"), GitHubAppPolicy.AdmitGitHubAction(req));
                break;
            }

            case "vibeSource":
            {
                var actual = GitHubAppPolicy.SelectVibeSource(v.GetBoolean("ghAvailable"), v.GetBoolean("githubAppAvailable"));
                Assert.Equal(v.GetString("expected"), RenderVibeSource(actual));
                break;
            }

            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed()
    {
        var ops = FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray();
        Assert.Equal(new[]
        {
            "providerBind", "discovery", "deviceFlow", "tokenRotation", "partitionErase",
            "graphqlManifest", "graphqlRuntime", "ifNoneMatch", "conditionalResponse",
            "githubPointer", "repoSensitivity", "githubAction", "vibeSource"
        }, ops);
        Assert.Equal(103, FormalVectors.All(FileName).Count);
    }
}
