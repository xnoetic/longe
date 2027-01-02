using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>R-82, D-118, D-119. One remote account slot declared in an application manifest.
/// <c>Issuer</c> and <c>Audience</c> are optional in JSON and default to <c>destination.origin</c>;
/// <c>ClientId</c> is mandatory (1..128 visible non-space ASCII characters).</summary>
public sealed record AccountSlot(
    string Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Issuer,
    string ClientId,
    string Destination,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Audience,
    string[] Scopes,
    string[] Paths,
    string[] Methods);

/// <summary>R-82. Canonicalized manifest account slot where omitted <c>Issuer</c> and <c>Audience</c>
/// are resolved to the referenced <c>destination.origin</c>. Mapping: Formal.Admission.AccountSlot.</summary>
public sealed record NormalizedAccountSlot(
    string Id,
    string Issuer,
    string ClientId,
    string Destination,
    string Audience,
    string[] Scopes,
    string[] Paths,
    string[] Methods);

/// <summary>R-84. Within a D-119 group each saved login gets a distinct vault partition.
/// A null partition preserves the original key for accounts saved before multi-account support.</summary>
public readonly record struct AccountTriple(string Profile, string Issuer, string ClientId, string? CredentialId = null);

/// <summary>R-82. Scopes added on an existing account slot during upgrade or replace.</summary>
public sealed record WidenedAccountScopesItem(string SlotId, string Issuer, string ClientId, string[] AddedScopes);

/// <summary>R-82. Path prefixes widened on an existing account slot during upgrade or replace.</summary>
public sealed record WidenedAccountPathsItem(string SlotId, string Issuer, string ClientId, string[] AddedPaths);

/// <summary>R-82. HTTP methods added on an existing account slot during upgrade or replace.</summary>
public sealed record WidenedAccountMethodsItem(string SlotId, string Issuer, string ClientId, string[] AddedMethods);

/// <summary>R-82, D-119 #4. Account slot whose <c>clientId</c> (or <c>issuer</c>/<c>destination</c>) changed on upgrade.</summary>
public sealed record ChangedAccountIdentityItem(
    string SlotId,
    string OldIssuer,
    string OldClientId,
    string NewIssuer,
    string NewClientId,
    string OldDestination,
    string NewDestination);

/// <summary>R-82, D-119. Itemized account widening diff shown in preview and confirmed by digest on commit.</summary>
public sealed record AccountWidening(
    string Digest,
    NormalizedAccountSlot[] AddedSlots,
    ChangedAccountIdentityItem[] ChangedIdentities,
    WidenedAccountScopesItem[] WidenedScopes,
    WidenedAccountPathsItem[] WidenedPaths,
    WidenedAccountMethodsItem[] AddedMethods);

/// <summary>R-83. Validated same-origin OIDC/OAuth discovery metadata fetched from <c>issuer</c>.</summary>
public sealed record AccountDiscoveryDocument(
    string Issuer,
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string? RevocationEndpoint,
    string? UserInfoEndpoint);

/// <summary>R-85. Minimal slot status exposed to an application page via <c>window.Longe.accountStatus</c>.
/// When unconsented, returns <c>(false, null, [])</c> identically whether signed in or not.</summary>
public sealed record AccountStatusView(bool Available, string? DisplayName, string[] Scopes);

/// <summary>R-85. Application page query for one declared account slot's minimal status.</summary>
public sealed record AccountStatusRequest(string Key, long Generation, string Token, string Slot);

/// <summary>R-83, R-112, D-119 #5. Trusted UI consent preview before connecting an app to an account slot.
/// Explicitly discloses when borrowing an already signed-in <c>(issuer, clientId)</c> master credential.</summary>
public sealed record AccountConsentPromptView(
    string AppKey,
    string AppId,
    string AppName,
    string Publisher,
    string Fingerprint,
    string SlotId,
    string Issuer,
    string ClientId,
    string Destination,
    string Audience,
    string[] Scopes,
    string[] Paths,
    string[] Methods,
    bool BorrowingExistingLogin,
    string? AccountDisplayName,
    string? AccountSubject,
    bool NeedsBrowserConsent,
    string[] MissingAudiences,
    string[] MissingScopes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AuthFlow = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ScopesNotice = null);

/// <summary>Trusted UI view of one application slot belonging to an <c>(issuer, clientId)</c> group.</summary>
public sealed record AccountAppGrantView(
    string AppKey,
    string AppId,
    string AppName,
    string Publisher,
    string Fingerprint,
    string AppState,
    string SlotId,
    string Destination,
    string Audience,
    string[] Scopes,
    string[] Paths,
    string[] Methods,
    bool Consented,
    bool NeedsIncrementalConsent,
    string? GrantedAt);

/// <summary>D-119 #3. One <c>(issuer, clientId)</c> group on the trusted「账户」page.
/// <c>ShowClientId</c> is true iff the same <c>issuer</c> appears with more than one distinct <c>clientId</c>.</summary>
public sealed record AccountGroupView(
    string Issuer,
    string ClientId,
    bool ShowClientId,
    bool SignedIn,
    string? DisplayName,
    string? Subject,
    string[] ApprovedAudiences,
    string[] ApprovedScopes,
    string? SignedInAt,
    AccountAppGrantView[] Apps,
    SavedAccountView[] SavedAccounts);

/// <summary>R-84. Local identifiers and display metadata only. No tokens leave the Host.</summary>
public sealed record SavedAccountView(string Id, string? Subject, string? DisplayName, bool Current);

/// <summary>Sanitized in-progress browser login / Device Flow state (never exposes PKCE verifier, state, device_code or tokens).</summary>
public sealed record AccountLoginStatusView(
    string LoginId,
    string Phase,
    string Issuer,
    string ClientId,
    string AppKey,
    string SlotId,
    bool ReusedSession,
    string? ErrorCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AuthFlow = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VerificationUri = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? IntervalSec = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SlowedDown = false);

/// <summary>Trusted UI snapshot of all remote account groups and active login flows.</summary>
public sealed record AccountsStateView(
    bool Readable,
    bool VaultAvailable,
    long Revision,
    AccountGroupView[] Groups,
    AccountLoginStatusView[] PendingLogins);

/// <summary>Trusted UI request naming one installed application and declared account slot.</summary>
public sealed record AccountTargetRequest(string AppKey, string SlotId, bool ChooseAccount = false, string? SavedAccountId = null);

/// <summary>Trusted UI request to sign out one <c>(issuer, clientId)</c> triple.</summary>
public sealed record AccountSignOutRequest(string Issuer, string ClientId, string? AccountId = null);

/// <summary>Result of initiating app consent/login from trusted UI (never exposes device_code).</summary>
public sealed record AccountLoginStartResponse(
    string? LoginId,
    string Phase,
    bool ReusedSession,
    bool BrowserOpened,
    string? ErrorCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AuthFlow = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VerificationUri = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? IntervalSec = null);

/// <summary>R-86, R-113. Result of signing out one <c>(issuer, clientId)</c> triple.</summary>
public sealed record AccountSignOutResult(
    bool LocalCleared,
    bool RemoteRevoked,
    string? RemoteNote = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RevokeUrl = null);

/// <summary>R-112. Read-only GitHub App installation summary for the active GitHub account.</summary>
public sealed record GitHubInstallationSummary(
    long Id,
    string AccountLogin,
    string RepositorySelection,
    Dictionary<string, string> Permissions);

/// <summary>R-112. Result of checking <c>/user/installations</c> for an active GitHub account.</summary>
public sealed record GitHubInstallationsView(
    bool Available,
    int InstallationCount,
    bool SamlSsoRequired,
    string? SamlSsoUrl,
    GitHubInstallationSummary[] Installations,
    string? InstallUrl = null,
    string? Warning = null);

// ---- Pure Formal.AppAccounts replay types ----

public enum AccountRecipientKind { AppPage, AppWorker, Agent, LogOrExport, Issuer, Business }

public sealed record AccountRecipient(AccountRecipientKind Kind, string? Issuer = null, string? ClientId = null, string? Origin = null)
{
    public static readonly AccountRecipient AppPage = new(AccountRecipientKind.AppPage);
    public static readonly AccountRecipient AppWorker = new(AccountRecipientKind.AppWorker);
    public static readonly AccountRecipient Agent = new(AccountRecipientKind.Agent);
    public static readonly AccountRecipient LogOrExport = new(AccountRecipientKind.LogOrExport);
    public static AccountRecipient IssuerEndpoint(string issuer, string clientId) => new(AccountRecipientKind.Issuer, Issuer: issuer, ClientId: clientId);
    public static AccountRecipient BusinessDestination(string origin) => new(AccountRecipientKind.Business, Origin: origin);
}

public sealed record AccountMasterRecord(
    AccountTriple Triple,
    string RefreshToken,
    string DisplayName,
    string[] ApprovedAudiences,
    string[] ApprovedScopes);

public sealed record AccountAccessTokenRecord(
    AccountTriple Triple,
    string AppId,
    string SlotId,
    string Audience,
    string[] Scopes,
    string Value);

public sealed record AccountConsentRecord(
    string AppId,
    string KeyFp,
    string SlotId,
    AccountTriple Triple,
    string DestinationId,
    string Audience,
    string[] Scopes,
    string[] Paths,
    string[] Methods);

public enum AccountOutboundKind { None, Refresh, Access }

public sealed record AccountOutboundToken(
    AccountOutboundKind Kind,
    AccountTriple? Triple = null,
    string? RefreshValue = null,
    AccountAccessTokenRecord? AccessToken = null)
{
    public static readonly AccountOutboundToken None = new(AccountOutboundKind.None);
    public static AccountOutboundToken Refresh(AccountTriple triple, string value) => new(AccountOutboundKind.Refresh, Triple: triple, RefreshValue: value);
    public static AccountOutboundToken Access(AccountAccessTokenRecord tok) => new(AccountOutboundKind.Access, AccessToken: tok);

    public string Render() => Kind switch
    {
        AccountOutboundKind.None => "none",
        AccountOutboundKind.Refresh => $"refresh:{Triple!.Value.ClientId}:{RefreshValue}",
        AccountOutboundKind.Access => $"access:{AccessToken!.Audience}:{AccessToken.Value}",
        _ => "none"
    };
}

public enum AccountExchangeErrorKind { InvalidTarget, InvalidScope, InvalidGrant, NetworkError }

public sealed record AccountEchoVerdict(int? Status, string Code)
{
    public static AccountEchoVerdict Deliver(int status) => new(status, "OK");
    public static AccountEchoVerdict Refuse(string code) => new(null, code);
    public string Render() => Status is { } st ? $"deliver:{st}" : Code;
}

public sealed record AccountMachineState(
    IReadOnlyList<AccountMasterRecord> Masters,
    IReadOnlyList<AccountConsentRecord> Consents,
    IReadOnlyList<AccountAccessTokenRecord> AccessCache);

public abstract record AccountMachineEvent
{
    public sealed record SignIn(AccountMasterRecord Master) : AccountMachineEvent;
    public sealed record GrantConsent(AccountConsentRecord Consent) : AccountMachineEvent;
    public sealed record CacheAccess(AccountAccessTokenRecord Token) : AccountMachineEvent;
    public sealed record RevokeApp(string AppId, string SlotId) : AccountMachineEvent;
    public sealed record UninstallApp(string AppId, IReadOnlyList<AccountTriple> RemainingTriples) : AccountMachineEvent;
    public sealed record RotateAppKey(string AppId) : AccountMachineEvent;
    public sealed record SignOutTriple(AccountTriple Triple) : AccountMachineEvent;
    public sealed record ExchangeFailed(AccountTriple Triple, AccountExchangeErrorKind Error) : AccountMachineEvent;
}

/// <summary>R-82..R-86, D-118, D-119. Pure manifest validation, widening diff, discovery validation,
/// token-echo guard and formal security state machine. Mapping: Formal.Admission (accounts) and Formal.AppAccounts.</summary>
public static class AppAccountPolicy
{
    // R-84, S-81. Replayed against Formal.AppAccounts.selectedAccount.
    public static string SelectedAccount(string active, string target, IEnumerable<string> saved, bool verified) =>
        verified && saved.Contains(target, StringComparer.Ordinal) ? target : active;

    public const int MaxAccountSlots = 16;
    public const int MaxScopesPerSlot = 32;
    public const int MaxClientIdLength = 128;
    public const int MaxScopeLength = 128;

    private static bool IsVisibleAsciiNoSpace(char c) => c is >= (char)0x21 and <= (char)0x7e;

    /// <summary>R-82, D-119 (validClientId). Mandatory 1..128 visible non-space ASCII characters.</summary>
    public static bool IsValidClientId(string? s) =>
        !string.IsNullOrEmpty(s) && s.Length <= MaxClientIdLength && s.All(IsVisibleAsciiNoSpace);

    /// <summary>R-82 (validScope). 1..128 visible non-space ASCII characters.</summary>
    public static bool IsValidScope(string? s) =>
        !string.IsNullOrEmpty(s) && s.Length <= MaxScopeLength && s.All(IsVisibleAsciiNoSpace);

    /// <summary>R-82. Normalizes a raw manifest <see cref="AccountSlot"/> against declared <paramref name="network"/>:
    /// omitted <c>Issuer</c> and <c>Audience</c> default to the referenced destination's <c>Origin</c>.</summary>
    public static NormalizedAccountSlot Normalize(IReadOnlyList<NetworkDestination> network, AccountSlot raw)
    {
        var dest = network.FirstOrDefault(d => string.Equals(d.Id, raw.Destination, StringComparison.Ordinal));
        var fallbackOrigin = dest?.Origin ?? "";
        var issuer = raw.Issuer ?? fallbackOrigin;
        var audience = raw.Audience ?? fallbackOrigin;
        return new NormalizedAccountSlot(
            raw.Id, issuer, raw.ClientId, raw.Destination, audience,
            raw.Scopes, raw.Paths, raw.Methods);
    }

    public static NormalizedAccountSlot[] NormalizeAll(
        IReadOnlyList<NetworkDestination>? network,
        IReadOnlyList<AccountSlot>? raw)
    {
        if (raw is null || raw.Count == 0) return [];
        var net = network ?? [];
        return raw.Select(slot => Normalize(net, slot)).ToArray();
    }

    /// <summary>R-82 (validAccountSlot). Mapping: Formal.Admission.validAccountSlot.</summary>
    public static bool IsValidAccountSlot(IReadOnlyList<NetworkDestination> network, NormalizedAccountSlot? a)
    {
        if (a == null || !AppNetworkPolicy.IsValidDestId(a.Id) ||
            !AppNetworkPolicy.IsValidOrigin(a.Issuer) || !IsValidClientId(a.ClientId))
            return false;
        if (a.Scopes is null || a.Scopes.Length is 0 or > MaxScopesPerSlot ||
            a.Scopes.Distinct(StringComparer.Ordinal).Count() != a.Scopes.Length ||
            !a.Scopes.All(IsValidScope))
            return false;
        if (a.Paths is null || a.Paths.Length is 0 or > AppNetworkPolicy.MaxPathsPerDestination ||
            a.Paths.Distinct(StringComparer.Ordinal).Count() != a.Paths.Length ||
            !a.Paths.All(p => AppNetworkPolicy.IsValidPath(AppNetworkPolicy.MaxManifestPathLength, p)))
            return false;
        if (a.Methods is null || a.Methods.Length == 0 ||
            a.Methods.Distinct(StringComparer.Ordinal).Count() != a.Methods.Length ||
            !a.Methods.All(m => AppNetworkPolicy.AllowedMethods.Contains(m, StringComparer.Ordinal)))
            return false;

        var dest = network.FirstOrDefault(d => string.Equals(d.Id, a.Destination, StringComparison.Ordinal));
        if (dest == null) return false;
        if (!string.Equals(a.Audience, dest.Origin, StringComparison.Ordinal)) return false;
        if (!a.Paths.All(p => dest.Paths.Any(dp => AppNetworkPolicy.PathCovers(dp, p)))) return false;
        return a.Methods.All(m => dest.Methods.Contains(m, StringComparer.Ordinal));
    }

    /// <summary>R-82 (accountsFormed). Mapping: Formal.Admission.accountsFormed.</summary>
    public static bool AccountsFormed(
        IReadOnlyList<NetworkDestination>? network,
        IReadOnlyList<NormalizedAccountSlot>? accounts)
    {
        if (accounts == null || accounts.Count == 0) return true;
        if (accounts.Count > MaxAccountSlots) return false;
        if (accounts.Select(a => a?.Id).Distinct(StringComparer.Ordinal).Count() != accounts.Count) return false;
        var net = network ?? [];
        return accounts.All(a => IsValidAccountSlot(net, a));
    }

    /// <summary>R-82, D-119 (accountCoveredBy). Mapping: Formal.Admission.accountCoveredBy.</summary>
    public static bool AccountCoveredBy(NormalizedAccountSlot oldA, NormalizedAccountSlot newA) =>
        string.Equals(oldA.Id, newA.Id, StringComparison.Ordinal) &&
        string.Equals(oldA.Issuer, newA.Issuer, StringComparison.Ordinal) &&
        string.Equals(oldA.ClientId, newA.ClientId, StringComparison.Ordinal) &&
        string.Equals(oldA.Destination, newA.Destination, StringComparison.Ordinal) &&
        string.Equals(oldA.Audience, newA.Audience, StringComparison.Ordinal) &&
        newA.Scopes.All(sc => oldA.Scopes.Contains(sc, StringComparer.Ordinal)) &&
        newA.Paths.All(np => oldA.Paths.Any(op => AppNetworkPolicy.PathCovers(op, np))) &&
        newA.Methods.All(m => oldA.Methods.Contains(m, StringComparer.Ordinal));

    /// <summary>R-82, D-119 (accountsWidened). True if upgrade/replace adds a slot, changes
    /// issuer/clientId/destination/audience, or widens scopes/paths/methods.</summary>
    public static bool IsAccountsWidened(
        IReadOnlyList<NormalizedAccountSlot>? current,
        IReadOnlyList<NormalizedAccountSlot>? candidate)
    {
        if (candidate is null || candidate.Count == 0) return false;
        var existing = current ?? [];
        return !candidate.All(newA => existing.Any(oldA => AccountCoveredBy(oldA, newA)));
    }

    /// <summary>R-82, D-119. Computes itemized account widening diff and canonical confirmation digest,
    /// or null when the candidate does not widen or alter account slot bindings.</summary>
    public static AccountWidening? ComputeAccountsWidening(
        IReadOnlyList<NormalizedAccountSlot>? current,
        IReadOnlyList<NormalizedAccountSlot>? candidate)
    {
        if (!IsAccountsWidened(current, candidate)) return null;
        var existing = current ?? [];
        var addedSlots = new List<NormalizedAccountSlot>();
        var changedIdentities = new List<ChangedAccountIdentityItem>();
        var widenedScopes = new List<WidenedAccountScopesItem>();
        var widenedPaths = new List<WidenedAccountPathsItem>();
        var addedMethods = new List<WidenedAccountMethodsItem>();

        foreach (var next in candidate!)
        {
            var sameId = existing.FirstOrDefault(old => string.Equals(old.Id, next.Id, StringComparison.Ordinal));
            if (sameId == null)
            {
                addedSlots.Add(next);
                continue;
            }
            if (!string.Equals(sameId.Issuer, next.Issuer, StringComparison.Ordinal) ||
                !string.Equals(sameId.ClientId, next.ClientId, StringComparison.Ordinal) ||
                !string.Equals(sameId.Destination, next.Destination, StringComparison.Ordinal) ||
                !string.Equals(sameId.Audience, next.Audience, StringComparison.Ordinal))
            {
                changedIdentities.Add(new ChangedAccountIdentityItem(
                    next.Id, sameId.Issuer, sameId.ClientId, next.Issuer, next.ClientId,
                    sameId.Destination, next.Destination));
                continue;
            }
            var newScopes = next.Scopes.Where(s => !sameId.Scopes.Contains(s, StringComparer.Ordinal)).ToArray();
            if (newScopes.Length > 0)
                widenedScopes.Add(new WidenedAccountScopesItem(next.Id, next.Issuer, next.ClientId, newScopes));
            var newPaths = next.Paths.Where(np => !sameId.Paths.Any(op => AppNetworkPolicy.PathCovers(op, np))).ToArray();
            if (newPaths.Length > 0)
                widenedPaths.Add(new WidenedAccountPathsItem(next.Id, next.Issuer, next.ClientId, newPaths));
            var newMethods = next.Methods.Where(m => !sameId.Methods.Contains(m, StringComparer.Ordinal)).ToArray();
            if (newMethods.Length > 0)
                addedMethods.Add(new WidenedAccountMethodsItem(next.Id, next.Issuer, next.ClientId, newMethods));
        }

        var sb = new StringBuilder();
        foreach (var a in candidate.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            sb.Append(a.Id).Append('|').Append(a.Issuer).Append('|').Append(a.ClientId).Append('|')
              .Append(a.Destination).Append('|').Append(a.Audience).Append('|')
              .Append(string.Join(',', a.Scopes.OrderBy(x => x, StringComparer.Ordinal))).Append('|')
              .Append(string.Join(',', a.Paths.OrderBy(x => x, StringComparer.Ordinal))).Append('|')
              .Append(string.Join(',', a.Methods.OrderBy(x => x, StringComparer.Ordinal))).Append('\n');
        }
        sb.Append("--acc--\n");
        foreach (var a in addedSlots.OrderBy(x => x.Id, StringComparer.Ordinal))
            sb.Append('+').Append(a.Id).Append('@').Append(a.Issuer).Append('/').Append(a.ClientId).Append('\n');
        foreach (var c in changedIdentities.OrderBy(x => x.SlotId, StringComparer.Ordinal))
            sb.Append('~').Append(c.SlotId).Append(':').Append(c.OldIssuer).Append('/').Append(c.OldClientId)
              .Append("->").Append(c.NewIssuer).Append('/').Append(c.NewClientId).Append('\n');
        foreach (var s in widenedScopes.OrderBy(x => x.SlotId, StringComparer.Ordinal))
            sb.Append('s').Append(s.SlotId).Append(':').Append(string.Join(',', s.AddedScopes)).Append('\n');
        foreach (var p in widenedPaths.OrderBy(x => x.SlotId, StringComparer.Ordinal))
            sb.Append('p').Append(p.SlotId).Append(':').Append(string.Join(',', p.AddedPaths)).Append('\n');
        foreach (var m in addedMethods.OrderBy(x => x.SlotId, StringComparer.Ordinal))
            sb.Append('m').Append(m.SlotId).Append(':').Append(string.Join(',', m.AddedMethods)).Append('\n');

        var digest = VerifiedPackage.Hash(Encoding.UTF8.GetBytes(sb.ToString()));
        return new AccountWidening(digest, addedSlots.ToArray(), changedIdentities.ToArray(),
            widenedScopes.ToArray(), widenedPaths.ToArray(), addedMethods.ToArray());
    }

    /// <summary>R-83. Validates an OIDC discovery JSON object fetched from <c>expectedIssuer/.well-known/openid-configuration</c>.
    /// Every parsed endpoint MUST remain strictly within <paramref name="expectedIssuer"/>'s exact origin.</summary>
    public static AccountDiscoveryDocument? ValidateDiscoveryDocument(string expectedIssuer, JsonElement doc)
    {
        if (doc.ValueKind != JsonValueKind.Object || !Uri.TryCreate(expectedIssuer, UriKind.Absolute, out var issuerUri))
            return null;

        static string? ReadString(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

        var reportedIssuer = ReadString(doc, "issuer");
        if (!string.Equals(reportedIssuer?.TrimEnd('/'), expectedIssuer.TrimEnd('/'), StringComparison.Ordinal))
            return null;

        bool SameOriginEndpoint(string? raw, out string normalized)
        {
            normalized = "";
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > 1024) return false;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)) return false;
            if (!string.Equals(uri.Scheme, issuerUri.Scheme, StringComparison.Ordinal) ||
                !string.Equals(uri.IdnHost, issuerUri.IdnHost, StringComparison.OrdinalIgnoreCase) ||
                uri.Port != issuerUri.Port)
                return false;
            if (!AppNetworkPolicy.IsValidPath(512, uri.AbsolutePath)) return false;
            normalized = uri.GetLeftPart(UriPartial.Path);
            return true;
        }

        if (!SameOriginEndpoint(ReadString(doc, "authorization_endpoint"), out var authEp)) return null;
        if (!SameOriginEndpoint(ReadString(doc, "token_endpoint"), out var tokenEp)) return null;

        string? revEp = null;
        var rawRev = ReadString(doc, "revocation_endpoint");
        if (rawRev != null)
        {
            if (!SameOriginEndpoint(rawRev, out var r)) return null;
            revEp = r;
        }

        string? userInfoEp = null;
        var rawUi = ReadString(doc, "userinfo_endpoint");
        if (rawUi != null)
        {
            if (!SameOriginEndpoint(rawUi, out var u)) return null;
            userInfoEp = u;
        }

        return new AccountDiscoveryDocument(expectedIssuer, authEp, tokenEp, revEp, userInfoEp);
    }

    /// <summary>R-85. Checks whether any secret token (raw, URL percent-encoded, Base64 or Base64Url)
    /// appears in the response body or any raw response header value.</summary>
    public static bool ContainsTokenLeak(
        IReadOnlyList<string> secrets,
        string? body,
        IEnumerable<(string Name, string Value)> headers)
    {
        var variants = new List<(string Text, StringComparison Comparison)>();
        foreach (var secret in secrets)
        {
            if (string.IsNullOrEmpty(secret)) continue;
            variants.Add((secret, StringComparison.Ordinal));
            var urlEnc = Uri.EscapeDataString(secret);
            if (!string.Equals(urlEnc, secret, StringComparison.Ordinal))
                variants.Add((urlEnc, StringComparison.OrdinalIgnoreCase));
            var rawBytes = Encoding.UTF8.GetBytes(secret);
            var b64 = Convert.ToBase64String(rawBytes);
            variants.Add((b64, StringComparison.Ordinal));
            var b64Url = b64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (!string.Equals(b64Url, b64, StringComparison.Ordinal))
                variants.Add((b64Url, StringComparison.Ordinal));
        }
        if (variants.Count == 0) return false;

        bool Matches(string? text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (var (needle, cmp) in variants)
            {
                if (text.Contains(needle, cmp)) return true;
            }
            return false;
        }

        if (Matches(body)) return true;
        foreach (var (_, value) in headers)
        {
            if (Matches(value)) return true;
        }
        return false;
    }

    /// <summary>Canonical sorted space-joined scope key for isolated access token caching.</summary>
    public static string CanonicalScopeKey(IEnumerable<string> scopes) =>
        string.Join(' ', scopes.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal));

    // ---- Pure Formal.AppAccounts replay methods ----

    /// <summary>R-84, R-85 (canSendToken). Mapping: Formal.AppAccounts.canSendToken.</summary>
    public static bool CanSendToken(AccountRecipient recipient, AccountOutboundToken token) =>
        token.Kind switch
        {
            AccountOutboundKind.None => true,
            AccountOutboundKind.Refresh =>
                recipient.Kind == AccountRecipientKind.Issuer &&
                token.Triple is { } t &&
                string.Equals(recipient.Issuer, t.Issuer, StringComparison.Ordinal) &&
                string.Equals(recipient.ClientId, t.ClientId, StringComparison.Ordinal),
            AccountOutboundKind.Access =>
                recipient.Kind == AccountRecipientKind.Business &&
                token.AccessToken is { } at &&
                string.Equals(recipient.Origin, at.Audience, StringComparison.Ordinal),
            _ => false
        };

    public static bool HasMaster(AccountMachineState state, AccountTriple triple) =>
        state.Masters.Any(m => m.Triple == triple);

    /// <summary>R-85 (statusForApp). Mapping: Formal.AppAccounts.statusForApp.</summary>
    public static AccountStatusView StatusForApp(AccountMachineState state, string appId, string keyFp, string slotId)
    {
        var consent = state.Consents.FirstOrDefault(c =>
            string.Equals(c.AppId, appId, StringComparison.Ordinal) &&
            string.Equals(c.KeyFp, keyFp, StringComparison.Ordinal) &&
            string.Equals(c.SlotId, slotId, StringComparison.Ordinal));
        if (consent == null) return new AccountStatusView(false, null, []);
        var master = state.Masters.FirstOrDefault(m => m.Triple == consent.Triple);
        if (master == null) return new AccountStatusView(false, null, []);
        var displayName = consent.Scopes.Contains("profile", StringComparer.Ordinal) ? master.DisplayName : null;
        return new AccountStatusView(true, displayName, consent.Scopes);
    }

    /// <summary>R-84, R-85 (selectInjection). Mapping: Formal.AppAccounts.selectInjection.</summary>
    public static AccountOutboundToken SelectInjection(
        AccountMachineState state,
        string appId,
        string keyFp,
        bool appActive,
        bool genMatch,
        string slotId,
        string destId,
        string destOrigin,
        string rawPath,
        string method)
    {
        if (!appActive || !genMatch || !AppNetworkPolicy.IsValidPath(AppNetworkPolicy.MaxRequestPathLength, rawPath))
            return AccountOutboundToken.None;
        var consent = state.Consents.FirstOrDefault(c =>
            string.Equals(c.AppId, appId, StringComparison.Ordinal) &&
            string.Equals(c.KeyFp, keyFp, StringComparison.Ordinal) &&
            string.Equals(c.SlotId, slotId, StringComparison.Ordinal));
        if (consent == null) return AccountOutboundToken.None;
        if (!string.Equals(consent.DestinationId, destId, StringComparison.Ordinal) ||
            !string.Equals(consent.Audience, destOrigin, StringComparison.Ordinal))
            return AccountOutboundToken.None;
        if (!consent.Paths.Any(pref => AppNetworkPolicy.PathCovers(pref, rawPath)))
            return AccountOutboundToken.None;
        if (!consent.Methods.Contains(method, StringComparer.Ordinal))
            return AccountOutboundToken.None;
        if (!HasMaster(state, consent.Triple))
            return AccountOutboundToken.None;
        var cached = state.AccessCache.FirstOrDefault(a =>
            a.Triple == consent.Triple &&
            string.Equals(a.AppId, appId, StringComparison.Ordinal) &&
            string.Equals(a.SlotId, slotId, StringComparison.Ordinal) &&
            string.Equals(a.Audience, destOrigin, StringComparison.Ordinal) &&
            a.Scopes.SequenceEqual(consent.Scopes, StringComparer.Ordinal));
        return cached == null ? AccountOutboundToken.None : AccountOutboundToken.Access(cached);
    }

    /// <summary>R-84, D-119 (selectExchange). Mapping: Formal.AppAccounts.selectExchange.</summary>
    public static AccountOutboundToken SelectExchange(
        AccountMachineState state,
        AccountTriple triple,
        string targetIssuer,
        string requestedClientId)
    {
        if (!string.Equals(triple.Issuer, targetIssuer, StringComparison.Ordinal) ||
            !string.Equals(triple.ClientId, requestedClientId, StringComparison.Ordinal))
            return AccountOutboundToken.None;
        var master = state.Masters.FirstOrDefault(m => m.Triple == triple);
        return master == null ? AccountOutboundToken.None : AccountOutboundToken.Refresh(master.Triple, master.RefreshToken);
    }

    /// <summary>R-85 (deliverCheckedResponse). Mapping: Formal.AppAccounts.deliverCheckedResponse.</summary>
    public static AccountEchoVerdict DeliverCheckedResponse(int status, bool containsAccessToken, bool containsRefreshToken) =>
        containsAccessToken || containsRefreshToken
            ? AccountEchoVerdict.Refuse("ACCOUNT_TOKEN_ECHO_REFUSED")
            : AccountEchoVerdict.Deliver(status);

    /// <summary>R-86 (revokeApp). Mapping: Formal.AppAccounts.revokeApp.</summary>
    public static AccountMachineState RevokeApp(AccountMachineState s, string appId, string slotId) =>
        s with
        {
            Consents = s.Consents.Where(c => !(c.AppId == appId && c.SlotId == slotId)).ToArray(),
            AccessCache = s.AccessCache.Where(a => !(a.AppId == appId && a.SlotId == slotId)).ToArray()
        };

    /// <summary>R-86 (uninstallApp). Mapping: Formal.AppAccounts.uninstallApp.</summary>
    public static AccountMachineState UninstallApp(AccountMachineState s, string appId, IReadOnlyList<AccountTriple> remainingTriples) =>
        new(
            s.Masters.Where(m => remainingTriples.Contains(m.Triple)).ToArray(),
            s.Consents.Where(c => c.AppId != appId).ToArray(),
            s.AccessCache.Where(a => a.AppId != appId).ToArray());

    /// <summary>R-86 (rotateAppKey). Mapping: Formal.AppAccounts.rotateAppKey.</summary>
    public static AccountMachineState RotateAppKey(AccountMachineState s, string appId) =>
        s with
        {
            Consents = s.Consents.Where(c => c.AppId != appId).ToArray(),
            AccessCache = s.AccessCache.Where(a => a.AppId != appId).ToArray()
        };

    /// <summary>R-86, D-119 (signOutTriple). Mapping: Formal.AppAccounts.signOutTriple.</summary>
    public static AccountMachineState SignOutTriple(AccountMachineState s, AccountTriple triple) =>
        s with
        {
            Masters = s.Masters.Where(m => m.Triple != triple).ToArray(),
            AccessCache = s.AccessCache.Where(a => a.Triple != triple).ToArray()
        };

    /// <summary>R-86 (handleExchangeError). Mapping: Formal.AppAccounts.handleExchangeError.</summary>
    public static (AccountMachineState State, string Code) HandleExchangeError(
        AccountMachineState s, AccountTriple triple, AccountExchangeErrorKind error) =>
        error switch
        {
            AccountExchangeErrorKind.InvalidTarget => (s, "ACCOUNT_CONSENT_REQUIRED"),
            AccountExchangeErrorKind.InvalidScope => (s, "ACCOUNT_CONSENT_REQUIRED"),
            AccountExchangeErrorKind.NetworkError => (s, "NETWORK_UNREACHABLE"),
            AccountExchangeErrorKind.InvalidGrant => (SignOutTriple(s, triple), "ACCOUNT_SIGNIN_REQUIRED"),
            _ => (s, "ACCOUNT_LOGIN_FAILED")
        };

    /// <summary>R-86 (step). Mapping: Formal.AppAccounts.step.</summary>
    public static (AccountMachineState State, string Outcome) Step(AccountMachineState s, AccountMachineEvent ev) =>
        ev switch
        {
            AccountMachineEvent.SignIn si =>
                (s with { Masters = [.. s.Masters.Where(m => m.Triple != si.Master.Triple), si.Master] }, "signedIn"),
            AccountMachineEvent.GrantConsent gc =>
                (s with { Consents = [.. s.Consents.Where(c => !(c.AppId == gc.Consent.AppId && c.SlotId == gc.Consent.SlotId)), gc.Consent] }, "consented"),
            AccountMachineEvent.CacheAccess ca =>
                (s with
                {
                    AccessCache = [.. s.AccessCache.Where(a => !(a.Triple == ca.Token.Triple && a.AppId == ca.Token.AppId &&
                        a.SlotId == ca.Token.SlotId && a.Audience == ca.Token.Audience)), ca.Token]
                }, "cached"),
            AccountMachineEvent.RevokeApp ra => (RevokeApp(s, ra.AppId, ra.SlotId), "revokedApp"),
            AccountMachineEvent.UninstallApp ua => (UninstallApp(s, ua.AppId, ua.RemainingTriples), "uninstalledApp"),
            AccountMachineEvent.RotateAppKey rk => (RotateAppKey(s, rk.AppId), "rotatedKey"),
            AccountMachineEvent.SignOutTriple so => (SignOutTriple(s, so.Triple), "signedOut"),
            AccountMachineEvent.ExchangeFailed ef => HandleExchangeError(s, ef.Triple, ef.Error),
            _ => throw new ArgumentOutOfRangeException(nameof(ev))
        };

    public static (AccountMachineState State, IReadOnlyList<string> Outcomes) Run(
        AccountMachineState initial, IEnumerable<AccountMachineEvent> events)
    {
        var state = initial;
        var outcomes = new List<string>();
        foreach (var ev in events)
        {
            var (next, outcome) = Step(state, ev);
            state = next;
            outcomes.Add(outcome);
        }
        return (state, outcomes);
    }
}
