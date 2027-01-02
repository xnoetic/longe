using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

// M19 (#433, #435, #436, #437, #438, #440, #441), D-144, Host R-112..R-116, Workbench R-77, Calendar R-8.
// Pure, deterministic policy implementations mirroring Formal.GitHubApp (103 replay vectors).

/// <summary>R-112. Authentication flow kind for an account provider.</summary>
public enum AccountAuthFlow
{
    OidcPkce,
    GitHubDeviceCode
}

/// <summary>R-112, D-144 Q2/Q5. Closed built-in non-OIDC provider descriptor with statically pinned endpoints.
/// Universal OIDC same-origin discovery (R-83) is NEVER relaxed for non-built-in issuers.</summary>
public sealed record WellKnownAccountProvider(
    string Issuer,
    AccountAuthFlow Flow,
    string DeviceAuthorizationEndpoint,
    string VerificationUri,
    string TokenEndpoint,
    string UserInfoEndpoint,
    string ExpectedApiAudience,
    string? RevocationEndpoint,
    string RevokeSettingsUrl,
    string AllowedPackageId,
    string WebOrigin,
    string ApiOrigin);

/// <summary>R-112. Closed built-in account provider registry (production entry: https://github.com only).</summary>
public static class WellKnownAccountProviders
{
    public const string GitHubIssuer = "https://github.com";
    public const string GitHubApiOrigin = "https://api.github.com";
    public const string OfficialGitHubPackageId = "ai.longe.github";
    public const string OfficialGitHubClientId = "Iv23liZtvDgGwAjyKjFC";
    public const string OfficialGitHubAppSlug = "xnoetic-longe";
    public const string GitHubInstallUrl = "https://github.com/apps/xnoetic-longe/installations/new";
    public const string GitHubDeviceAuthEndpoint = "https://github.com/login/device/code";
    public const string GitHubVerificationUri = "https://github.com/login/device";
    public const string GitHubTokenEndpoint = "https://github.com/login/oauth/access_token";
    public const string GitHubUserInfoEndpoint = "https://api.github.com/user";
    public const string GitHubRevokeSettingsUrl = "https://github.com/settings/apps/authorizations";
    public const string GitHubApiVersion = "2026-03-10";
    public const string GitHubAcceptHeader = "application/vnd.github+json";
    public const string UnconfiguredClientIdPlaceholder = "unconfigured-official-longe-github-app";

    /// <summary>D-144 Q3. Canonical Longe-internal scope names for ai.longe.github (never sent to GitHub).</summary>
    public static readonly IReadOnlyList<string> CanonicalGitHubScopes =
    [
        "profile",
        "metadata:read",
        "pull_requests:read",
        "pull_requests:write",
        "issues:read",
        "issues:write",
        "contents:read",
        "checks:read",
        "statuses:read"
    ];

    public static readonly WellKnownAccountProvider GitHub = new(
        Issuer: GitHubIssuer,
        Flow: AccountAuthFlow.GitHubDeviceCode,
        DeviceAuthorizationEndpoint: GitHubDeviceAuthEndpoint,
        VerificationUri: GitHubVerificationUri,
        TokenEndpoint: GitHubTokenEndpoint,
        UserInfoEndpoint: GitHubUserInfoEndpoint,
        ExpectedApiAudience: GitHubApiOrigin,
        RevocationEndpoint: null,
        RevokeSettingsUrl: GitHubRevokeSettingsUrl,
        AllowedPackageId: OfficialGitHubPackageId,
        WebOrigin: GitHubIssuer,
        ApiOrigin: GitHubApiOrigin);

    public static bool IsBuiltInIssuer(string? issuer) =>
        string.Equals(issuer?.TrimEnd('/'), GitHubIssuer, StringComparison.Ordinal);

    public static bool IsBuiltInApiOrigin(string? origin) =>
        string.Equals(origin?.TrimEnd('/'), GitHubApiOrigin, StringComparison.Ordinal);

    public static WellKnownAccountProvider? TryGet(string? issuer) =>
        IsBuiltInIssuer(issuer) ? GitHub : null;

    /// <summary>R-112. Constructs a developer-mode loopback test provider bound strictly to an allowlisted loopback origin.</summary>
    public static WellKnownAccountProvider ForDevLoopback(string webLoopbackOrigin, string? apiLoopbackOrigin = null)
    {
        var web = webLoopbackOrigin.TrimEnd('/');
        var api = (apiLoopbackOrigin ?? webLoopbackOrigin).TrimEnd('/');
        return new WellKnownAccountProvider(
            Issuer: web,
            Flow: AccountAuthFlow.GitHubDeviceCode,
            DeviceAuthorizationEndpoint: web + "/login/device/code",
            VerificationUri: web + "/login/device",
            TokenEndpoint: web + "/login/oauth/access_token",
            UserInfoEndpoint: api + "/user",
            ExpectedApiAudience: api,
            RevocationEndpoint: null,
            RevokeSettingsUrl: GitHubRevokeSettingsUrl,
            AllowedPackageId: OfficialGitHubPackageId,
            WebOrigin: web,
            ApiOrigin: api);
    }

    /// <summary>R-112. Verifies that a remote verification_uri returned by device authorization matches
    /// the provider's exact pinned origin and fixed <c>/login/device</c> path (never opens phishing URLs).</summary>
    public static bool IsValidVerificationUri(WellKnownAccountProvider provider, string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri) || rawUri.Length > 512) return false;
        if (!Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var actual)) return false;
        if (!Uri.TryCreate(provider.VerificationUri, UriKind.Absolute, out var expected)) return false;
        if (!string.IsNullOrEmpty(actual.UserInfo) || !string.IsNullOrEmpty(actual.Query) || !string.IsNullOrEmpty(actual.Fragment))
            return false;
        return string.Equals(actual.Scheme, expected.Scheme, StringComparison.Ordinal) &&
               string.Equals(actual.IdnHost, expected.IdnHost, StringComparison.OrdinalIgnoreCase) &&
               actual.Port == expected.Port &&
               string.Equals(actual.AbsolutePath, expected.AbsolutePath, StringComparison.Ordinal);
    }
}

/// <summary>R-114. One read-only GraphQL query declared in a manifest <c>network</c> destination.</summary>
public sealed record ManifestGraphQlQuery(string Id, string Document);

/// <summary>R-114. Classification of a parsed GraphQL document. Mapping: Formal.GitHubApp.GraphQlOpKind.</summary>
public enum GraphQlOpKind
{
    SingleQuery,
    Mutation,
    Subscription,
    MultiOp,
    ParseError
}

/// <summary>R-114. Zero-dependency GraphQL lexer/parser verifying that every manifest query document
/// contains ONLY fragment definitions and EXACTLY ONE read-only query operation (no mutation, subscription,
/// or multiple operations — immune to comments, string literals, block strings, aliases, and directives).</summary>
public static class GraphQlPolicy
{
    public const int MaxQueriesPerDestination = 32;
    public const int MaxQueryDocumentLength = 16 * 1024;

    public static GraphQlOpKind ClassifyDocument(string? document)
    {
        if (string.IsNullOrWhiteSpace(document) || document.Length > MaxQueryDocumentLength)
            return GraphQlOpKind.ParseError;

        var tokens = Tokenize(document, out var lexOk);
        if (!lexOk || tokens.Count == 0) return GraphQlOpKind.ParseError;

        // One stack for all three bracket kinds: counting them apart would let `( { ) mutation ... }` hide a definition.
        var open = new Stack<char>();
        var queryOps = 0;
        var sawMutation = false;
        var sawSubscription = false;
        var expectingDefinition = true;
        var inDefinitionHeader = false;

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Kind == TokenKind.Punct)
            {
                switch (tok.Text)
                {
                    case "{":
                        if (open.Count == 0)
                        {
                            if (expectingDefinition)
                            {
                                // Anonymous shorthand query: `{ viewer { login } }`
                                queryOps++;
                                expectingDefinition = false;
                                inDefinitionHeader = false;
                            }
                            else if (inDefinitionHeader)
                            {
                                inDefinitionHeader = false;
                            }
                            else
                            {
                                return GraphQlOpKind.ParseError;
                            }
                        }
                        open.Push('}');
                        break;
                    case "}":
                        if (!open.TryPop(out var brace) || brace != '}') return GraphQlOpKind.ParseError;
                        if (open.Count == 0)
                        {
                            expectingDefinition = true;
                        }
                        break;
                    case "(":
                        open.Push(')');
                        break;
                    case ")":
                        if (!open.TryPop(out var paren) || paren != ')') return GraphQlOpKind.ParseError;
                        break;
                    case "[":
                        open.Push(']');
                        break;
                    case "]":
                        if (!open.TryPop(out var bracket) || bracket != ']') return GraphQlOpKind.ParseError;
                        break;
                }
                continue;
            }

            if (open.Count == 0 && expectingDefinition)
            {
                if (tok.Kind != TokenKind.Name) return GraphQlOpKind.ParseError;
                switch (tok.Text)
                {
                    case "query":
                        queryOps++;
                        expectingDefinition = false;
                        inDefinitionHeader = true;
                        break;
                    case "mutation":
                        sawMutation = true;
                        expectingDefinition = false;
                        inDefinitionHeader = true;
                        break;
                    case "subscription":
                        sawSubscription = true;
                        expectingDefinition = false;
                        inDefinitionHeader = true;
                        break;
                    case "fragment":
                        expectingDefinition = false;
                        inDefinitionHeader = true;
                        break;
                    default:
                        return GraphQlOpKind.ParseError;
                }
            }
        }

        if (open.Count != 0 || inDefinitionHeader)
            return GraphQlOpKind.ParseError;
        if (sawMutation) return GraphQlOpKind.Mutation;
        if (sawSubscription) return GraphQlOpKind.Subscription;
        if (queryOps == 0) return GraphQlOpKind.ParseError;
        if (queryOps > 1) return GraphQlOpKind.MultiOp;
        return GraphQlOpKind.SingleQuery;
    }

    public static bool AdmitManifestQueries(IReadOnlyList<ManifestGraphQlQuery>? queries)
    {
        if (queries == null || queries.Count == 0) return true;
        if (queries.Count > MaxQueriesPerDestination) return false;
        if (queries.Select(q => q?.Id).Distinct(StringComparer.Ordinal).Count() != queries.Count) return false;
        return queries.All(q =>
            q != null &&
            AppNetworkPolicy.IsValidDestId(q.Id) &&
            ClassifyDocument(q.Document) == GraphQlOpKind.SingleQuery);
    }

    public static bool AdmitManifestKinds(IEnumerable<(string Id, GraphQlOpKind OpKind)> queries) =>
        queries.All(q => !string.IsNullOrEmpty(q.Id) && q.OpKind == GraphQlOpKind.SingleQuery);

    public static bool AdmitRuntimeRequest(
        IReadOnlyList<(string Id, GraphQlOpKind OpKind)> declared,
        string queryId,
        bool hasRawQueryText,
        bool hasRawPostBody)
    {
        if (hasRawQueryText || hasRawPostBody) return false;
        foreach (var q in declared)
        {
            if (string.Equals(q.Id, queryId, StringComparison.Ordinal))
                return !string.IsNullOrEmpty(q.Id) && q.OpKind == GraphQlOpKind.SingleQuery;
        }
        return false;
    }

    private enum TokenKind { Name, Punct, Other }
    private readonly record struct Token(TokenKind Kind, string Text);

    private static List<Token> Tokenize(string src, out bool ok)
    {
        var list = new List<Token>();
        ok = true;
        var i = 0;
        var n = src.Length;
        while (i < n)
        {
            var c = src[i];
            // Whitespace or insignificant comma (GraphQL treats ',' as whitespace)
            if (c is ' ' or '\t' or '\r' or '\n' or ',' or '\uFEFF')
            {
                i++;
                continue;
            }
            // Comment until end of line
            if (c == '#')
            {
                while (i < n && src[i] != '\n' && src[i] != '\r') i++;
                continue;
            }
            // Block string """ ... """
            if (c == '"' && i + 2 < n && src[i + 1] == '"' && src[i + 2] == '"')
            {
                i += 3;
                var closed = false;
                while (i < n)
                {
                    if (src[i] == '\\' && i + 3 < n && src[i + 1] == '"' && src[i + 2] == '"' && src[i + 3] == '"')
                    {
                        i += 4;
                        continue;
                    }
                    if (src[i] == '"' && i + 2 < n && src[i + 1] == '"' && src[i + 2] == '"')
                    {
                        i += 3;
                        closed = true;
                        break;
                    }
                    i++;
                }
                if (!closed) { ok = false; return list; }
                list.Add(new Token(TokenKind.Other, "\"\"\""));
                continue;
            }
            // Regular string "..."
            if (c == '"')
            {
                i++;
                var closed = false;
                while (i < n)
                {
                    var ch = src[i];
                    if (ch is '\n' or '\r') { ok = false; return list; }
                    if (ch == '\\')
                    {
                        i += 2;
                        continue;
                    }
                    if (ch == '"')
                    {
                        i++;
                        closed = true;
                        break;
                    }
                    i++;
                }
                if (!closed) { ok = false; return list; }
                list.Add(new Token(TokenKind.Other, "\"\""));
                continue;
            }
            // Spread operator ...
            if (c == '.' && i + 2 < n && src[i + 1] == '.' && src[i + 2] == '.')
            {
                list.Add(new Token(TokenKind.Punct, "..."));
                i += 3;
                continue;
            }
            // Single-char punctuators
            if (c is '{' or '}' or '(' or ')' or '[' or ']' or ':' or '=' or '@' or '$' or '!' or '&' or '|')
            {
                list.Add(new Token(TokenKind.Punct, c.ToString()));
                i++;
                continue;
            }
            // Name
            if (c == '_' || char.IsAsciiLetter(c))
            {
                var start = i++;
                while (i < n && (src[i] == '_' || char.IsAsciiLetterOrDigit(src[i]))) i++;
                list.Add(new Token(TokenKind.Name, src[start..i]));
                continue;
            }
            // Number
            if (c == '-' || char.IsAsciiDigit(c))
            {
                var start = i++;
                while (i < n && (char.IsAsciiDigit(src[i]) || src[i] is '.' or 'e' or 'E' or '+' or '-')) i++;
                list.Add(new Token(TokenKind.Other, src[start..i]));
                continue;
            }
            ok = false;
            return list;
        }
        return list;
    }
}

// ---- Pure Formal.GitHubApp replay policy types & functions ----

public sealed record GitHubProviderBindRequest(
    string Issuer,
    string PackageId,
    string PublisherFingerprint,
    string ClientId,
    string OfficialFingerprint,
    string OfficialClientId,
    bool DevMode,
    Signer Signer,
    IReadOnlyCollection<string> AllowedLoopback,
    string? LoopbackOrigin);

public sealed record GitHubDiscoveryCheck(
    string Issuer,
    string DeviceAuthEndpoint,
    string VerificationUri,
    string TokenEndpoint,
    string UserInfoEndpoint,
    bool AllEndpointsSameOriginAsIssuer);

public sealed record GitHubDeviceFlowState(
    string Phase,
    string DeviceCode,
    string UserCode,
    int IntervalSec,
    int ExpiresInSec,
    IReadOnlyList<string> PersistedMasters);

public sealed record GitHubDeviceUiSnapshot(
    string UserCode,
    int IntervalSec,
    int ExpiresInSec,
    bool HasDeviceCode);

public sealed record GitHubRotationState(
    IReadOnlyList<string> Masters,
    IReadOnlyList<(string AccountKey, string TokenValue)> SharedAccess,
    IReadOnlyList<string> InFlightRefresh);

public sealed record GitHubPointerInfo(string Owner, string Repo, string Kind, int Number);

public enum GitHubRepoVisibility { Public, Private, Internal, Unknown }

public enum GitHubSensitivityLevel { Public = 0, Internal = 1, Confidential = 2, Secret = 3 }

public enum GitHubActionKind { Comment, ReviewComment, CreateIssue, SetIssueState, AddLabels, RemoveLabel, SubmitReview }

public enum GitHubActionCaller { GitHubAppPage, AgentPropose, OrdinaryRequestBridge }

public enum GitHubActionTicketState { Pending, Confirmed, Consumed, Invalidated, UnknownOutcome, Settled, NotFoundUncertain }

public sealed record GitHubActionTicketSpec(
    GitHubActionTicketState State,
    string AccountSubject,
    string TargetId,
    GitHubActionKind Action,
    int Digest,
    string? HeadSha);

public sealed record GitHubActionCheckRequest(
    GitHubActionCaller Caller,
    bool AppActive,
    string ActiveAccountSubject,
    string RequestAccountSubject,
    string TargetId,
    GitHubActionKind Action,
    bool IsSelfAuthoredIssue,
    bool IsPullRequest,
    int Digest,
    string? LiveHeadSha,
    GitHubActionTicketSpec? Ticket);

public enum CalendarVibeSourceKind { GhCli, GitHubAppCache, Unavailable }

/// <summary>R-112..R-116, Workbench R-77, Calendar R-8. Pure deterministic functions mirrored 1:1 with
/// <c>formal/Formal/GitHubApp.lean</c> and replayed by <c>GitHubAppFormalVectorTests</c>.</summary>
public static class GitHubAppPolicy
{
    public static string AdmitBuiltInProvider(GitHubProviderBindRequest req)
    {
        if (req.LoopbackOrigin is { } orig)
        {
            if (!AppNetworkPolicy.IsLoopbackOrigin(orig)) return "reject:BAD_PACKAGE";
            if (!(req.DevMode && req.Signer == Signer.Local && req.AllowedLoopback.Contains(orig)))
                return "reject:NETWORK_LOOPBACK_NOT_ALLOWED";
            return "allowDevLoopback:" + orig;
        }
        if (!WellKnownAccountProviders.IsBuiltInIssuer(req.Issuer)) return "allowStandardOidc";
        if (string.IsNullOrEmpty(req.OfficialClientId)) return "reject:GITHUB_APP_UNCONFIGURED";
        if (!string.Equals(req.PackageId, WellKnownAccountProviders.OfficialGitHubPackageId, StringComparison.Ordinal) ||
            !string.Equals(req.PublisherFingerprint, req.OfficialFingerprint, StringComparison.Ordinal) ||
            string.IsNullOrEmpty(req.PublisherFingerprint) ||
            !string.Equals(req.ClientId, req.OfficialClientId, StringComparison.Ordinal))
            return "reject:ACCOUNT_PROVIDER_APP_FORBIDDEN";
        return "allowBuiltInGitHub";
    }

    public static string ValidateProviderEndpoints(GitHubDiscoveryCheck d)
    {
        if (WellKnownAccountProviders.IsBuiltInIssuer(d.Issuer))
        {
            return string.Equals(d.DeviceAuthEndpoint, WellKnownAccountProviders.GitHubDeviceAuthEndpoint, StringComparison.Ordinal) &&
                   string.Equals(d.VerificationUri, WellKnownAccountProviders.GitHubVerificationUri, StringComparison.Ordinal) &&
                   string.Equals(d.TokenEndpoint, WellKnownAccountProviders.GitHubTokenEndpoint, StringComparison.Ordinal) &&
                   string.Equals(d.UserInfoEndpoint, WellKnownAccountProviders.GitHubUserInfoEndpoint, StringComparison.Ordinal)
                ? "valid"
                : "invalid:ACCOUNT_DISCOVERY_INVALID";
        }
        return d.AllEndpointsSameOriginAsIssuer ? "valid" : "invalid:ACCOUNT_DISCOVERY_INVALID";
    }

    public static int ClampDeviceInterval(int sec) => sec < 5 ? 5 : sec;
    public static int ClampDeviceExpiry(int sec) => sec > 900 ? 900 : sec;

    public static int NextSlowDownInterval(int current, int? serverInterval)
    {
        var minNext = current + 5;
        return serverInterval is { } s && s > minNext ? s : minNext;
    }

    public static bool IsNumericSubject(string? s) =>
        !string.IsNullOrEmpty(s) && s.All(char.IsAsciiDigit);

    public static GitHubDeviceUiSnapshot UiSnapshot(GitHubDeviceFlowState s) =>
        new(s.UserCode, s.IntervalSec, s.ExpiresInSec, HasDeviceCode: false);

    public static GitHubDeviceFlowState StepDeviceFlow(
        GitHubDeviceFlowState s,
        string ev,
        int? serverInterval = null,
        string? subject = null,
        bool hasRefreshToken = false,
        bool hasExpiresIn = false)
    {
        if (s.Phase != "polling") return s;
        return ev switch
        {
            "authorization_pending" => s,
            "slow_down" => s with { IntervalSec = NextSlowDownInterval(s.IntervalSec, serverInterval) },
            "access_denied" or "user_cancel" => s with { Phase = "cancelled" },
            "expired_token" or "timeout" => s with { Phase = "timedOut" },
            "unverified_user_email" => s with { Phase = "failed:ACCOUNT_EMAIL_UNVERIFIED" },
            "authorized" => hasRefreshToken && hasExpiresIn && IsNumericSubject(subject)
                ? s with
                {
                    Phase = "completed:" + subject!,
                    PersistedMasters = [.. s.PersistedMasters.Where(x => x != subject!), subject!]
                }
                : s with { Phase = "failed:ACCOUNT_LOGIN_FAILED" },
            _ => s with { Phase = "failed:ACCOUNT_LOGIN_FAILED" }
        };
    }

    public static (GitHubRotationState State, string Code) ApplyRefreshOutcome(
        GitHubRotationState s, string accountKey, string outcome, string? newAccess = null)
    {
        var clearedFlight = s.InFlightRefresh.Where(x => x != accountKey).ToArray();
        return outcome switch
        {
            "rotated" => (
                new GitHubRotationState(
                    s.Masters,
                    [.. s.SharedAccess.Where(e => e.AccountKey != accountKey), (accountKey, newAccess ?? "")],
                    clearedFlight),
                "OK"),
            "bad_refresh_token" or "invalid_grant" => (
                new GitHubRotationState(
                    s.Masters.Where(x => x != accountKey).ToArray(),
                    s.SharedAccess.Where(e => e.AccountKey != accountKey).ToArray(),
                    clearedFlight),
                "ACCOUNT_SIGNIN_REQUIRED"),
            "network_error" => (s with { InFlightRefresh = clearedFlight }, "NETWORK_UNREACHABLE"),
            "incorrect_client_credentials" => (s with { InFlightRefresh = clearedFlight }, "ACCOUNT_LOGIN_FAILED"),
            "keychain_write_failed" => (
                new GitHubRotationState(
                    s.Masters,
                    [.. s.SharedAccess.Where(e => e.AccountKey != accountKey), (accountKey, newAccess ?? "")],
                    clearedFlight),
                "ACCOUNT_VAULT_UNAVAILABLE"),
            _ => (s with { InFlightRefresh = clearedFlight }, "ACCOUNT_LOGIN_FAILED")
        };
    }

    public static string ReadPartitionCache(IReadOnlyDictionary<string, string> partitions, string partitionId) =>
        partitions.TryGetValue(partitionId, out var status)
            ? status switch
            {
                "active" => "allow",
                "pendingErase" => "refused:GITHUB_CACHE_ERASING",
                _ => "refused:NO_DATA"
            }
            : "refused:NO_DATA";

    public static GitHubPointerInfo? ParseGitHubPointer(string? raw)
    {
        const string prefix = "longe://github/";
        if (string.IsNullOrEmpty(raw) || !raw.StartsWith(prefix, StringComparison.Ordinal)) return null;
        if (raw.Any(c => c < 0x20 || c == 0x7f)) return null;
        var rest = raw[prefix.Length..];
        if (rest.Any(c => c is '?' or '#' or '\\' or '%' or '@' || char.IsWhiteSpace(c))) return null;
        var parts = rest.Split('/');
        if (parts.Length != 4) return null;
        static bool ValidSeg(string seg) =>
            seg.Length is >= 1 and <= 128 && seg is not ("." or "..") &&
            seg.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');
        if (!ValidSeg(parts[0]) || !ValidSeg(parts[1])) return null;
        if (parts[2] is not ("pull" or "issues")) return null;
        if (!IsNumericSubject(parts[3]) || !int.TryParse(parts[3], System.Globalization.CultureInfo.InvariantCulture, out var num) || num <= 0)
            return null;
        return new GitHubPointerInfo(parts[0], parts[1], parts[2], num);
    }

    public static GitHubSensitivityLevel HostSensitivity(GitHubRepoVisibility vis) => vis switch
    {
        GitHubRepoVisibility.Public => GitHubSensitivityLevel.Public,
        GitHubRepoVisibility.Private => GitHubSensitivityLevel.Confidential,
        GitHubRepoVisibility.Internal => GitHubSensitivityLevel.Confidential,
        _ => GitHubSensitivityLevel.Secret
    };

    public static GitHubSensitivityLevel EffectiveSensitivity(GitHubRepoVisibility vis, GitHubSensitivityLevel pageClaimed)
    {
        var host = HostSensitivity(vis);
        return (int)pageClaimed >= (int)host ? pageClaimed : host;
    }

    public static bool CanEgressGitHubMaterial(
        GitHubRepoVisibility vis, GitHubSensitivityLevel pageClaimed, GitHubSensitivityLevel modelMaxSens) =>
        (int)EffectiveSensitivity(vis, pageClaimed) <= (int)modelMaxSens;

    public static bool CanPersistBodyToDisk(GitHubRepoVisibility vis, bool isUserDraft) =>
        isUserDraft || vis == GitHubRepoVisibility.Public;

    public static bool ActionRequiresHostConfirm(
        GitHubActionCaller caller, GitHubActionKind action, bool isSelfAuthoredIssue, bool isPullRequest) =>
        caller switch
        {
            GitHubActionCaller.AgentPropose => true,
            GitHubActionCaller.OrdinaryRequestBridge => true,
            GitHubActionCaller.GitHubAppPage => action switch
            {
                GitHubActionKind.SubmitReview => true,
                GitHubActionKind.SetIssueState => isPullRequest || !isSelfAuthoredIssue,
                _ => false
            },
            _ => true
        };

    public static string AdmitGitHubAction(GitHubActionCheckRequest req)
    {
        if (req.Caller == GitHubActionCaller.OrdinaryRequestBridge)
            return "deny:NETWORK_CONFIRMATION_REQUIRED";
        if (!req.AppActive) return "deny:NO_APP";
        if (string.IsNullOrEmpty(req.ActiveAccountSubject) ||
            !string.Equals(req.RequestAccountSubject, req.ActiveAccountSubject, StringComparison.Ordinal))
            return "deny:DENIED";
        if (!ActionRequiresHostConfirm(req.Caller, req.Action, req.IsSelfAuthoredIssue, req.IsPullRequest))
            return "allow";
        if (req.Ticket is not { } t) return "deny:GITHUB_CONFIRMATION_REQUIRED";
        if (t.State == GitHubActionTicketState.UnknownOutcome) return "deny:GITHUB_WRITE_OUTCOME_UNKNOWN";
        var matches = t.State == GitHubActionTicketState.Confirmed &&
                      string.Equals(t.AccountSubject, req.ActiveAccountSubject, StringComparison.Ordinal) &&
                      string.Equals(t.TargetId, req.TargetId, StringComparison.Ordinal) &&
                      t.Action == req.Action &&
                      t.Digest == req.Digest &&
                      (req.Action != GitHubActionKind.SubmitReview ||
                       (!string.IsNullOrEmpty(t.HeadSha) && string.Equals(t.HeadSha, req.LiveHeadSha, StringComparison.Ordinal)));
        return matches ? "allow" : "deny:GITHUB_CONFIRMATION_INVALID";
    }

    public static CalendarVibeSourceKind SelectVibeSource(bool ghAvailable, bool githubAppAvailable) =>
        ghAvailable ? CalendarVibeSourceKind.GhCli :
        githubAppAvailable ? CalendarVibeSourceKind.GitHubAppCache :
        CalendarVibeSourceKind.Unavailable;
}
