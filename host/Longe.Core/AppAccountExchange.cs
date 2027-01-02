using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.Core;

/// <summary>R-83. Result captured by one temporary Kestrel loopback OAuth callback listener.</summary>
public sealed record OAuthCallbackResult(
    bool Succeeded,
    string? Code,
    string? Error,
    string? ErrorDescription,
    bool Cancelled = false,
    bool TimedOut = false);

/// <summary>R-83. One ephemeral loopback OAuth callback listener session bound to an OS-assigned random port.
/// Closes immediately upon receiving the first matching callback, cancellation, or timeout.</summary>
public interface IOAuthLoopbackSession : IAsyncDisposable
{
    string RedirectUri { get; }
    int Port { get; }
    Task<OAuthCallbackResult> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>R-83. Factory for ephemeral Kestrel <c>Listen(IPAddress.Loopback, 0)</c> / <c>[::1]:0</c>
/// OAuth callback listeners (per #329 empirical verification, never <c>HttpListener :0</c>).</summary>
public interface IOAuthLoopbackListener
{
    Task<IOAuthLoopbackSession> StartAsync(string expectedState, bool preferIpv6 = false, CancellationToken cancellationToken = default);
}

/// <summary>R-83. Launches the OS default browser directly from the Host process (per #329 empirical
/// verification, never loosening macOS <c>NavigationGate</c>).</summary>
public interface ISystemBrowserLauncher
{
    Task LaunchAsync(Uri authorizeUri, CancellationToken cancellationToken = default);
}

internal sealed record CodeExchangeOutcome(
    string? AccessToken,
    DateTimeOffset? AccessExpiresAt,
    string? Subject,
    string? DisplayName,
    string[] ApprovedAudiences,
    string[] ApprovedScopes);

internal sealed record AccessTokenAcquireResult(
    string? AccessToken,
    AccountExchangeErrorKind? ErrorKind,
    string? ErrorCode,
    bool SignedOutTriple = false);

internal sealed record DeviceAuthorizationStartResult(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    int ExpiresInSec,
    int IntervalSec);

internal enum DevicePollKind { Pending, SlowDown, Completed, Cancelled, TimedOut, UnverifiedEmail, Failed }

internal sealed record DevicePollStepResult(
    DevicePollKind Kind,
    int? ServerIntervalSec = null,
    CodeExchangeOutcome? Outcome = null,
    string? ErrorCode = null);

/// <summary>R-83, R-84, R-85, R-86, R-112, R-113, D-118, D-119, D-144. SOLE component permitted to read/write
/// master refresh tokens in <see cref="ChunkedAccountSecretStore"/>. The business egress proxy NEVER reads master
/// refresh tokens. All exchanges, refreshes, and revocations serialize through a per-<c>(profile, issuer, clientId)</c>
/// single-flight mutex and carry that triple's exact <c>client_id</c>.</summary>
internal sealed class TokenExchangeClient
{
    private readonly record struct AccessCacheKey(
        AccountTriple Triple,
        string AppIdentity,
        string SlotId,
        string Audience,
        string CanonicalScopes);

    private sealed record CachedAccessToken(string Token, DateTimeOffset ExpiresAtUtc);

    private readonly ChunkedAccountSecretStore secretStore;
    private readonly Func<AppNetworkClient> clientFactory;
    private readonly TimeProvider clock;
    private readonly TimeSpan timeout;
    private readonly Func<string, WellKnownAccountProvider?> builtInProviderResolver;
    private readonly ConcurrentDictionary<AccountTriple, SemaphoreSlim> tripleLocks = new();
    private readonly ConcurrentDictionary<AccessCacheKey, CachedAccessToken> accessCache = new();
    // R-113: Built-in GitHub provider shares at most ONE live in-memory ghu_ per signed-in account triple.
    private readonly ConcurrentDictionary<AccountTriple, CachedAccessToken> sharedBuiltInAccess = new();
    private readonly ConcurrentDictionary<string, (AccountDiscoveryDocument Doc, DateTimeOffset FetchedAt)> discoveryCache = new(StringComparer.Ordinal);
    private static readonly TimeSpan DiscoveryTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ExpiryLeeway = TimeSpan.FromSeconds(15);

    internal TokenExchangeClient(
        ChunkedAccountSecretStore secretStore,
        Func<AppNetworkClient> clientFactory,
        TimeProvider clock,
        TimeSpan timeout,
        Func<string, WellKnownAccountProvider?>? builtInProviderResolver = null)
    {
        this.secretStore = secretStore;
        this.clientFactory = clientFactory;
        this.clock = clock;
        this.timeout = timeout;
        this.builtInProviderResolver = builtInProviderResolver ?? WellKnownAccountProviders.TryGet;
    }

    internal bool VaultAvailable => secretStore.IsAvailable();

    internal bool HasMasterSecret(AccountTriple triple) =>
        secretStore.TryResolve(triple, out _);

    private SemaphoreSlim GateFor(AccountTriple triple) =>
        tripleLocks.GetOrAdd(triple with { CredentialId = null }, _ => new SemaphoreSlim(1, 1));

    /// <summary>R-83. Fetches and validates <c>issuer/.well-known/openid-configuration</c> without following
    /// redirects; rejects if any endpoint leaves <paramref name="issuer"/>'s exact origin.</summary>
    internal async Task<AccountDiscoveryDocument> FetchDiscoveryAsync(
        string issuer,
        bool isLoopback,
        CancellationToken cancellationToken,
        bool bypassCache = false)
    {
        var now = clock.GetUtcNow();
        if (!bypassCache && discoveryCache.TryGetValue(issuer, out var cached) && now - cached.FetchedAt < DiscoveryTtl)
            return cached.Doc;

        if (!Uri.TryCreate(issuer.TrimEnd('/') + "/.well-known/openid-configuration", UriKind.Absolute, out var uri))
            throw new HostError("ACCOUNT_DISCOVERY_INVALID", 502);

        IssuerHttpResult res;
        try
        {
            res = await clientFactory().SendIssuerHttpAsync(
                uri, isLoopback, HttpMethod.Get, formFields: null, bearerToken: null, timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AppNetworkTransportException ex) when (ex.Code == "NETWORK_REDIRECT_REFUSED")
        {
            throw new HostError("ACCOUNT_DISCOVERY_INVALID", 502);
        }
        catch (AppNetworkTransportException ex)
        {
            throw new HostError(ex.Code, 502);
        }

        if (res.Status < 200 || res.Status >= 300)
            throw new HostError("ACCOUNT_DISCOVERY_INVALID", 502);

        try
        {
            using var doc = JsonDocument.Parse(res.Body);
            var validated = AppAccountPolicy.ValidateDiscoveryDocument(issuer, doc.RootElement);
            if (validated == null) throw new HostError("ACCOUNT_DISCOVERY_INVALID", 502);
            discoveryCache[issuer] = (validated, now);
            return validated;
        }
        catch (JsonException)
        {
            throw new HostError("ACCOUNT_DISCOVERY_INVALID", 502);
        }
    }

    /// <summary>R-83, R-84, D-119. Exchanges an OAuth authorization code + PKCE S256 verifier at the issuer's
    /// <c>token_endpoint</c>, persists the master refresh token under <c>(profile, issuer, clientId)</c>,
    /// and caches the scoped access token in memory only.</summary>
    internal async Task<CodeExchangeOutcome> ExchangeAuthorizationCodeAsync(
        AccountTriple triple,
        AccountDiscoveryDocument discovery,
        string code,
        string redirectUri,
        string codeVerifier,
        string appIdentity,
        string slotId,
        string audience,
        string[] requestedScopes,
        string[] requestedResources,
        CancellationToken cancellationToken)
    {
        var gate = GateFor(triple);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var isLoopback = AppNetworkPolicy.IsLoopbackOrigin(triple.Issuer);
            var form = new List<KeyValuePair<string, string>>
            {
                new("grant_type", "authorization_code"),
                new("code", code),
                new("redirect_uri", redirectUri),
                new("client_id", triple.ClientId),
                new("code_verifier", codeVerifier),
            };
            if (!string.IsNullOrEmpty(audience))
                form.Add(new("resource", audience));

            IssuerHttpResult res;
            try
            {
                res = await clientFactory().SendIssuerHttpAsync(
                    new Uri(discovery.TokenEndpoint), isLoopback, HttpMethod.Post, form, null, timeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AppNetworkTransportException ex)
            {
                throw new HostError(ex.Code, 502);
            }

            if (res.Status < 200 || res.Status >= 300)
                throw new HostError("ACCOUNT_LOGIN_FAILED", 502);

            string? refreshToken;
            string? accessToken;
            int expiresIn;
            string? scopeStr;
            string? subject;
            string? displayName;
            string[] approvedResources;
            try
            {
                using var doc = JsonDocument.Parse(res.Body);
                var root = doc.RootElement;
                refreshToken = ReadStr(root, "refresh_token");
                accessToken = ReadStr(root, "access_token");
                expiresIn = root.TryGetProperty("expires_in", out var expEl) && expEl.ValueKind == JsonValueKind.Number && expEl.TryGetInt32(out var secs)
                    ? Math.Clamp(secs, 5, 86400) : 300;
                scopeStr = ReadStr(root, "scope");
                subject = ReadStr(root, "sub") ?? ReadStr(root, "subject");
                displayName = ReadStr(root, "name") ?? ReadStr(root, "display_name");
                approvedResources = ReadStringArray(root, "approved_resources")
                    ?? (ReadStr(root, "aud") is { Length: > 0 } singleAud ? [singleAud] : requestedResources);
                if (string.IsNullOrEmpty(subject) || string.IsNullOrEmpty(displayName))
                {
                    var idClaims = TryDecodeJwtPayloadClaims(ReadStr(root, "id_token"));
                    subject ??= idClaims.Subject;
                    displayName ??= idClaims.Name;
                }
            }
            catch (JsonException)
            {
                throw new HostError("ACCOUNT_LOGIN_FAILED", 502);
            }

            if (string.IsNullOrEmpty(refreshToken))
                throw new HostError("ACCOUNT_LOGIN_FAILED", 502);

            // Optionally fetch userinfo if displayName missing and endpoint available + access token issued.
            if (string.IsNullOrEmpty(displayName) && !string.IsNullOrEmpty(accessToken) &&
                !string.IsNullOrEmpty(discovery.UserInfoEndpoint))
            {
                var fetched = await TryFetchUserInfoAsync(discovery.UserInfoEndpoint, isLoopback, accessToken, cancellationToken)
                    .ConfigureAwait(false);
                subject ??= fetched.Subject;
                displayName ??= fetched.Name;
            }

            var approvedScopes = !string.IsNullOrWhiteSpace(scopeStr)
                ? scopeStr.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Except(ApplicationCenter.ProtocolScopes, StringComparer.Ordinal)
                    .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray()
                : requestedScopes.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();

            var finalAudiences = approvedResources
                .Concat([audience])
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();

            // R-84. Each authorization is staged in its own partition. The ledger activates it
            // only after the callback, subject check and persistence have all succeeded.
            cancellationToken.ThrowIfCancellationRequested();
            secretStore.Save(triple, refreshToken);
            DateTimeOffset? expiresAt = null;
            if (!string.IsNullOrEmpty(accessToken) && !string.IsNullOrEmpty(audience))
            {
                // Only cache the initial access token if its audience matches this slot (otherwise exchange on first use).
                var atAud = TryDecodeJwtAudience(accessToken);
                if (atAud == null || string.Equals(atAud, audience, StringComparison.Ordinal))
                {
                    expiresAt = clock.GetUtcNow().AddSeconds(expiresIn);
                    var key = new AccessCacheKey(triple, appIdentity, slotId, audience, AppAccountPolicy.CanonicalScopeKey(requestedScopes));
                    accessCache[key] = new CachedAccessToken(accessToken, expiresAt.Value);
                }
            }

            return new CodeExchangeOutcome(accessToken, expiresAt, subject, displayName, finalAudiences, approvedScopes);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>R-112, D-144 Q5. Initiates RFC 8628 device authorization against a built-in GitHub provider.
    /// Sends ONLY <c>client_id</c> and <c>scope=offline_access</c> (zero <c>client_secret</c>, never manifest scopes),
    /// rejects phishing <c>verification_uri</c>, and clamps expiry to <= 900s and interval to >= 5s.</summary>
    internal async Task<DeviceAuthorizationStartResult> StartDeviceAuthorizationAsync(
        WellKnownAccountProvider provider,
        string clientId,
        CancellationToken cancellationToken)
    {
        var isLoopback = AppNetworkPolicy.IsLoopbackOrigin(provider.WebOrigin);
        var form = new List<KeyValuePair<string, string>>
        {
            new("client_id", clientId),
            new("scope", "offline_access"),
        };

        IssuerHttpResult res;
        try
        {
            res = await clientFactory().SendIssuerHttpAsync(
                new Uri(provider.DeviceAuthorizationEndpoint), isLoopback, HttpMethod.Post, form, null, timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AppNetworkTransportException ex) when (ex.Code == "NETWORK_REDIRECT_REFUSED")
        {
            throw new HostError("ACCOUNT_DISCOVERY_INVALID", 502);
        }
        catch (AppNetworkTransportException ex)
        {
            throw new HostError(ex.Code, 502);
        }

        if (res.Status < 200 || res.Status >= 300)
            throw new HostError("ACCOUNT_LOGIN_FAILED", 502);

        try
        {
            using var doc = JsonDocument.Parse(res.Body);
            var root = doc.RootElement;
            if (ReadStr(root, "error") is { Length: > 0 })
                throw new HostError("ACCOUNT_LOGIN_FAILED", 502);

            var deviceCode = ReadStr(root, "device_code");
            var userCode = ReadStr(root, "user_code");
            var verificationUri = ReadStr(root, "verification_uri");
            if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode) || string.IsNullOrWhiteSpace(verificationUri))
                throw new HostError("ACCOUNT_LOGIN_FAILED", 502);

            // R-112: Strictly pin verification_uri to the provider's exact origin and /login/device path.
            if (!WellKnownAccountProviders.IsValidVerificationUri(provider, verificationUri))
                throw new HostError("ACCOUNT_DISCOVERY_INVALID", 502);

            var rawExpires = ReadInt(root, "expires_in") is { } exp && exp > 0 ? exp : 900;
            var rawInterval = ReadInt(root, "interval") is { } iv && iv > 0 ? iv : 5;
            return new DeviceAuthorizationStartResult(
                deviceCode,
                userCode,
                verificationUri.Trim(),
                GitHubAppPolicy.ClampDeviceExpiry(rawExpires),
                GitHubAppPolicy.ClampDeviceInterval(rawInterval));
        }
        catch (HostError) { throw; }
        catch (JsonException)
        {
            throw new HostError("ACCOUNT_LOGIN_FAILED", 502);
        }
    }

    /// <summary>R-112, D-144 Q5. Executes one RFC 8628 device token poll against <c>TokenEndpoint</c>.
    /// Inspects HTTP 2xx JSON <c>error</c> fields first; fetches immutable numeric <c>id</c> + <c>@login</c> from
    /// <c>/user</c> before persisting <c>ghr_</c> into the vault or caching the single shared <c>ghu_</c>.</summary>
    internal async Task<DevicePollStepResult> PollDeviceTokenOnceAsync(
        WellKnownAccountProvider provider,
        AccountTriple triple,
        string deviceCode,
        string[] manifestScopes,
        CancellationToken cancellationToken)
    {
        var isLoopback = AppNetworkPolicy.IsLoopbackOrigin(provider.WebOrigin);
        var form = new List<KeyValuePair<string, string>>
        {
            new("client_id", triple.ClientId),
            new("device_code", deviceCode),
            new("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
        };

        IssuerHttpResult res;
        try
        {
            res = await clientFactory().SendIssuerHttpAsync(
                new Uri(provider.TokenEndpoint), isLoopback, HttpMethod.Post, form, null, timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AppNetworkTransportException ex) when (ex.Code is "NETWORK_CANCELLED")
        {
            return new DevicePollStepResult(DevicePollKind.Cancelled, ErrorCode: "ACCOUNT_LOGIN_CANCELLED");
        }
        catch (AppNetworkTransportException)
        {
            // Transient network error during device polling keeps polling until deadline/cancel (never writes secrets).
            return new DevicePollStepResult(DevicePollKind.Pending);
        }

        // GitHub returns HTTP 200 with JSON {"error": "..."} for authorization_pending, slow_down, etc.
        if (TryParseOAuthError(res.Body, out var oauthErr, out var serverInterval))
        {
            return oauthErr switch
            {
                "authorization_pending" => new DevicePollStepResult(DevicePollKind.Pending),
                "slow_down" => new DevicePollStepResult(DevicePollKind.SlowDown, ServerIntervalSec: serverInterval),
                "access_denied" => new DevicePollStepResult(DevicePollKind.Cancelled, ErrorCode: "ACCOUNT_LOGIN_CANCELLED"),
                "expired_token" => new DevicePollStepResult(DevicePollKind.TimedOut, ErrorCode: "ACCOUNT_LOGIN_TIMEOUT"),
                "unverified_user_email" => new DevicePollStepResult(DevicePollKind.UnverifiedEmail, ErrorCode: "ACCOUNT_EMAIL_UNVERIFIED"),
                _ => new DevicePollStepResult(DevicePollKind.Failed, ErrorCode: "ACCOUNT_LOGIN_FAILED")
            };
        }

        if (res.Status < 200 || res.Status >= 300)
        {
            return res.Status >= 500
                ? new DevicePollStepResult(DevicePollKind.Pending)
                : new DevicePollStepResult(DevicePollKind.Failed, ErrorCode: "ACCOUNT_LOGIN_FAILED");
        }

        string? accessToken;
        string? refreshToken;
        int? expiresIn;
        try
        {
            using var doc = JsonDocument.Parse(res.Body);
            var root = doc.RootElement;
            accessToken = ReadStr(root, "access_token");
            refreshToken = ReadStr(root, "refresh_token");
            expiresIn = ReadInt(root, "expires_in");
        }
        catch (JsonException)
        {
            return new DevicePollStepResult(DevicePollKind.Failed, ErrorCode: "ACCOUNT_LOGIN_FAILED");
        }

        // R-112: GitHub App user-to-server tokens MUST return refresh_token and positive expires_in.
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(refreshToken) || expiresIn is not > 0)
            return new DevicePollStepResult(DevicePollKind.Failed, ErrorCode: "ACCOUNT_LOGIN_FAILED");

        // R-112: Fetch immutable numeric GitHub user id + @login from /user BEFORE persisting anything.
        var (subject, displayName) = await FetchGitHubUserIdentityAsync(provider, accessToken, cancellationToken)
            .ConfigureAwait(false);
        if (!GitHubAppPolicy.IsNumericSubject(subject))
            return new DevicePollStepResult(DevicePollKind.Failed, ErrorCode: "ACCOUNT_LOGIN_FAILED");

        var gate = GateFor(triple);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            secretStore.Save(triple, refreshToken);
            var expiresAt = clock.GetUtcNow().AddSeconds(Math.Clamp(expiresIn.Value, 5, 86400));
            sharedBuiltInAccess[triple] = new CachedAccessToken(accessToken, expiresAt);
            var canonicalScopes = manifestScopes
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();
            var outcome = new CodeExchangeOutcome(
                accessToken, expiresAt, subject!, displayName,
                [provider.ExpectedApiAudience], canonicalScopes);
            return new DevicePollStepResult(DevicePollKind.Completed, Outcome: outcome);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>R-112. Queries GitHub <c>/user/installations</c> using the account's single shared <c>ghu_</c>
    /// to support 0-installation onboarding and <c>X-GitHub-SSO</c> authorization prompts.</summary>
    internal async Task<GitHubInstallationsView> FetchGitHubInstallationsAsync(
        WellKnownAccountProvider provider,
        AccountTriple triple,
        CancellationToken cancellationToken)
    {
        var acquired = await AcquireBuiltInGitHubAccessTokenAsync(
            provider, triple, forceRefresh: false, cancellationToken, failedAccessToken: null)
            .ConfigureAwait(false);
        if (acquired.AccessToken == null)
            throw new HostError(acquired.ErrorCode ?? "ACCOUNT_SIGNIN_REQUIRED",
                acquired.ErrorCode == "ACCOUNT_SIGNIN_REQUIRED" ? 401 : 502);

        var isLoopback = AppNetworkPolicy.IsLoopbackOrigin(provider.ApiOrigin);
        var url = new Uri(provider.ApiOrigin.TrimEnd('/') + "/user/installations?per_page=100");
        var headers = new (string, string)[]
        {
            ("Accept", WellKnownAccountProviders.GitHubAcceptHeader),
            ("X-GitHub-Api-Version", WellKnownAccountProviders.GitHubApiVersion),
        };

        IssuerHttpResult res;
        try
        {
            res = await clientFactory().SendIssuerHttpAsync(
                url, isLoopback, HttpMethod.Get, null, acquired.AccessToken, timeout, cancellationToken, headers)
                .ConfigureAwait(false);
        }
        catch (AppNetworkTransportException ex)
        {
            throw new HostError(ex.Code, 502);
        }

        if (res.Status == 403 && !string.IsNullOrWhiteSpace(res.SsoHeader))
        {
            var ssoUrl = TryExtractSsoUrl(res.SsoHeader);
            return new GitHubInstallationsView(
                Available: true,
                InstallationCount: 0,
                SamlSsoRequired: true,
                SamlSsoUrl: ssoUrl,
                Installations: [],
                InstallUrl: WellKnownAccountProviders.GitHubInstallUrl,
                Warning: "该组织启用了 SAML SSO，请在浏览器完成 SSO 授权后再刷新。");
        }
        if (res.Status < 200 || res.Status >= 300)
            throw new HostError("NETWORK_UNREACHABLE", 502);

        try
        {
            using var doc = JsonDocument.Parse(res.Body);
            var root = doc.RootElement;
            var list = new List<GitHubInstallationSummary>();
            if (root.TryGetProperty("installations", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var l) ? l : 0;
                    var acct = item.TryGetProperty("account", out var acctEl) && acctEl.ValueKind == JsonValueKind.Object ? acctEl : default;
                    var login = acct.ValueKind == JsonValueKind.Object ? ReadStr(acct, "login") ?? "" : "";
                    var repoSel = ReadStr(item, "repository_selection") ?? "selected";
                    var perms = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (item.TryGetProperty("permissions", out var permsEl) && permsEl.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in permsEl.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { } val)
                                perms[prop.Name] = val;
                        }
                    }
                    list.Add(new GitHubInstallationSummary(id, login, repoSel, perms));
                }
            }
            var total = ReadInt(root, "total_count") ?? list.Count;
            return new GitHubInstallationsView(
                Available: true,
                InstallationCount: total,
                SamlSsoRequired: false,
                SamlSsoUrl: null,
                Installations: list.ToArray(),
                InstallUrl: total == 0 ? WellKnownAccountProviders.GitHubInstallUrl : null);
        }
        catch (JsonException)
        {
            throw new HostError("NETWORK_UNREACHABLE", 502);
        }
    }

    /// <summary>R-84, R-86, R-113, D-119. Returns a valid in-memory scoped access token for
    /// <c>(profile, issuer, clientId, appIdentity, slotId, audience, scopes)</c>, or acquires one via
    /// single-flight refresh token exchange carrying <c>client_id</c> + RFC 8707 <c>resource=audience</c>
    /// (for built-in GitHub, shares a single <c>ghu_</c> per signed-in account triple with zero-secret rotation).</summary>
    internal async Task<AccessTokenAcquireResult> AcquireAccessTokenAsync(
        AccountTriple triple,
        string appIdentity,
        string slotId,
        string audience,
        string[] scopes,
        bool forceRefresh,
        CancellationToken cancellationToken,
        string? failedAccessToken = null)
    {
        if (builtInProviderResolver(triple.Issuer) is { } builtInProvider)
        {
            return await AcquireBuiltInGitHubAccessTokenAsync(
                builtInProvider, triple, forceRefresh, cancellationToken, failedAccessToken)
                .ConfigureAwait(false);
        }

        var canonicalScopes = AppAccountPolicy.CanonicalScopeKey(scopes);
        var cacheKey = new AccessCacheKey(triple, appIdentity, slotId, audience, canonicalScopes);

        if (!forceRefresh && TryGetFreshCached(cacheKey, out var cached))
            return new AccessTokenAcquireResult(cached, null, null);

        var gate = GateFor(triple);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Double-check after acquiring single-flight lock (another concurrent caller may have already refreshed
            // past the rejected token, deduplicating concurrent 401 refreshes safely).
            if (TryGetFreshCached(cacheKey, out var nowCached) &&
                (!forceRefresh || (failedAccessToken != null && !string.Equals(nowCached, failedAccessToken, StringComparison.Ordinal))))
                return new AccessTokenAcquireResult(nowCached, null, null);

            if (forceRefresh) accessCache.TryRemove(cacheKey, out _);

            if (!secretStore.TryResolve(triple, out var refreshToken))
            {
                ClearTripleCache(triple);
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.InvalidGrant, "ACCOUNT_SIGNIN_REQUIRED", SignedOutTriple: true);
            }

            var isLoopback = AppNetworkPolicy.IsLoopbackOrigin(triple.Issuer);
            AccountDiscoveryDocument discovery;
            try
            {
                discovery = await FetchDiscoveryAsync(triple.Issuer, isLoopback, cancellationToken).ConfigureAwait(false);
            }
            catch (HostError err) when (err.Code is "ACCOUNT_DISCOVERY_INVALID")
            {
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, err.Code);
            }
            catch (HostError err)
            {
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, err.Code);
            }

            var form = new List<KeyValuePair<string, string>>
            {
                new("grant_type", "refresh_token"),
                new("refresh_token", refreshToken),
                new("client_id", triple.ClientId),
                new("resource", audience),
                new("scope", canonicalScopes),
            };

            IssuerHttpResult res;
            try
            {
                res = await clientFactory().SendIssuerHttpAsync(
                    new Uri(discovery.TokenEndpoint), isLoopback, HttpMethod.Post, form, null, timeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AppNetworkTransportException ex)
            {
                // Pure network / transport error NEVER signs out the master credential (R-86).
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, ex.Code);
            }

            if (res.Status < 200 || res.Status >= 300)
            {
                var oauthError = TryReadOAuthError(res.Body);
                // Strictly align with OAuth2/OIDC RFC 8707 & RFC 9700 token exchange error codes:
                // invalid_target -> incremental consent (keep master),
                // invalid_scope  -> incremental consent (keep master),
                // invalid_grant  -> revoked/expired/replayed/wrong client_id -> sign out triple!
                if (string.Equals(oauthError, "invalid_target", StringComparison.Ordinal))
                    return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.InvalidTarget, "ACCOUNT_CONSENT_REQUIRED");
                if (string.Equals(oauthError, "invalid_scope", StringComparison.Ordinal))
                    return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.InvalidScope, "ACCOUNT_CONSENT_REQUIRED");
                if (string.Equals(oauthError, "invalid_grant", StringComparison.Ordinal))
                {
                    secretStore.Clear(triple);
                    ClearTripleCache(triple);
                    return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.InvalidGrant, "ACCOUNT_SIGNIN_REQUIRED", SignedOutTriple: true);
                }
                // Treat 5xx / transient server errors as network/service failure (do NOT falsely sign out).
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError,
                    res.Status >= 500 ? "NETWORK_UNREACHABLE" : "ACCOUNT_LOGIN_FAILED");
            }

            try
            {
                using var doc = JsonDocument.Parse(res.Body);
                var root = doc.RootElement;
                var newAccess = ReadStr(root, "access_token");
                var rotatedRefresh = ReadStr(root, "refresh_token");
                var expiresIn = root.TryGetProperty("expires_in", out var expEl) && expEl.ValueKind == JsonValueKind.Number && expEl.TryGetInt32(out var secs)
                    ? Math.Clamp(secs, 5, 86400) : 300;

                if (!string.IsNullOrEmpty(rotatedRefresh) && !string.Equals(rotatedRefresh, refreshToken, StringComparison.Ordinal))
                {
                    // RFC 9700 single-use rotation: atomically save rotated master refresh token under the lock.
                    secretStore.Save(triple, rotatedRefresh);
                }
                if (string.IsNullOrEmpty(newAccess))
                    return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, "ACCOUNT_LOGIN_FAILED");

                var expiresAt = clock.GetUtcNow().AddSeconds(expiresIn);
                accessCache[cacheKey] = new CachedAccessToken(newAccess, expiresAt);
                return new AccessTokenAcquireResult(newAccess, null, null);
            }
            catch (JsonException)
            {
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, "ACCOUNT_LOGIN_FAILED");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>R-113, D-144 Q5. Single-flight zero-secret refresh for built-in GitHub provider.
    /// Shares ONE in-memory <c>ghu_</c> per signed-in account across business egress, slot checks, and account switch;
    /// persists rotated <c>ghr_</c> before updating memory; treats HTTP 200 <c>bad_refresh_token</c>/<c>invalid_grant</c>
    /// as InvalidGrant while preserving master credentials on network/5xx/<c>incorrect_client_credentials</c>.</summary>
    private async Task<AccessTokenAcquireResult> AcquireBuiltInGitHubAccessTokenAsync(
        WellKnownAccountProvider provider,
        AccountTriple triple,
        bool forceRefresh,
        CancellationToken cancellationToken,
        string? failedAccessToken)
    {
        if (!forceRefresh && TryGetFreshSharedBuiltIn(triple, out var cached))
            return new AccessTokenAcquireResult(cached, null, null);

        var gate = GateFor(triple);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Single-flight deduplication: if another concurrent caller just refreshed past failedAccessToken, reuse it.
            if (TryGetFreshSharedBuiltIn(triple, out var nowCached) &&
                (!forceRefresh || (failedAccessToken != null && !string.Equals(nowCached, failedAccessToken, StringComparison.Ordinal))))
                return new AccessTokenAcquireResult(nowCached, null, null);

            if (forceRefresh) sharedBuiltInAccess.TryRemove(triple, out _);

            if (!secretStore.TryResolve(triple, out var refreshToken))
            {
                ClearTripleCache(triple);
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.InvalidGrant, "ACCOUNT_SIGNIN_REQUIRED", SignedOutTriple: true);
            }

            var isLoopback = AppNetworkPolicy.IsLoopbackOrigin(provider.WebOrigin);
            // R-113: Zero client_secret, no resource, no scope.
            var form = new List<KeyValuePair<string, string>>
            {
                new("grant_type", "refresh_token"),
                new("client_id", triple.ClientId),
                new("refresh_token", refreshToken),
            };

            IssuerHttpResult res;
            try
            {
                res = await clientFactory().SendIssuerHttpAsync(
                    new Uri(provider.TokenEndpoint), isLoopback, HttpMethod.Post, form, null, timeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AppNetworkTransportException ex)
            {
                // Pure network / timeout / response-lost error NEVER clears the master credential (R-113).
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, ex.Code);
            }

            // GitHub may return HTTP 200 with {"error":"bad_refresh_token"} or {"error":"incorrect_client_credentials"}!
            if (TryParseOAuthError(res.Body, out var oauthError, out _))
            {
                if (oauthError is "bad_refresh_token" or "invalid_grant")
                {
                    secretStore.Clear(triple);
                    ClearTripleCache(triple);
                    return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.InvalidGrant, "ACCOUNT_SIGNIN_REQUIRED", SignedOutTriple: true);
                }
                if (oauthError == "incorrect_client_credentials")
                {
                    // Config mismatch: NEVER erase user's master credential.
                    return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, "ACCOUNT_LOGIN_FAILED");
                }
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, "ACCOUNT_LOGIN_FAILED");
            }

            if (res.Status < 200 || res.Status >= 300)
            {
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError,
                    res.Status >= 500 ? "NETWORK_UNREACHABLE" : "ACCOUNT_LOGIN_FAILED");
            }

            try
            {
                using var doc = JsonDocument.Parse(res.Body);
                var root = doc.RootElement;
                var newAccess = ReadStr(root, "access_token");
                var rotatedRefresh = ReadStr(root, "refresh_token");
                var expiresIn = ReadInt(root, "expires_in") is { } secs && secs > 0
                    ? Math.Clamp(secs, 5, 86400) : 300;

                if (string.IsNullOrEmpty(newAccess))
                    return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, "NETWORK_UNREACHABLE");

                var expiresAt = clock.GetUtcNow().AddSeconds(expiresIn);

                // R-113: Persist rotated ghr_ FIRST before updating in-memory ghu_.
                if (!string.IsNullOrEmpty(rotatedRefresh) && !string.Equals(rotatedRefresh, refreshToken, StringComparison.Ordinal))
                {
                    try
                    {
                        secretStore.Save(triple, rotatedRefresh);
                    }
                    catch
                    {
                        // Keep newly acquired ghu_ in memory and surface explicit vault failure so user knows to re-sign-in after restart.
                        sharedBuiltInAccess[triple] = new CachedAccessToken(newAccess, expiresAt);
                        return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, "ACCOUNT_VAULT_UNAVAILABLE");
                    }
                }

                sharedBuiltInAccess[triple] = new CachedAccessToken(newAccess, expiresAt);
                return new AccessTokenAcquireResult(newAccess, null, null);
            }
            catch (JsonException)
            {
                // Truncated/lost response: preserve master credential until next refresh clarifies.
                return new AccessTokenAcquireResult(null, AccountExchangeErrorKind.NetworkError, "NETWORK_UNREACHABLE");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>R-86, R-113, D-119. Signs out one <c>(profile, issuer, clientId)</c> triple:
    /// clears local master refresh token and ALL derived cached access tokens FIRST, then best-effort calls
    /// <c>revocation_endpoint</c> carrying <c>client_id</c>. Never affects other <c>clientId</c> on same issuer.</summary>
    internal async Task<AccountSignOutResult> RevokeAndClearTripleAsync(AccountTriple triple, CancellationToken cancellationToken)
    {
        var gate = GateFor(triple);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? refreshToken = null;
        try
        {
            if (secretStore.IsAvailable())
            {
                if (secretStore.TryResolve(triple, out var found)) refreshToken = found;
                // Clear local secrets FIRST so local sign-out succeeds even if remote is offline.
                secretStore.Clear(triple);
            }
            ClearTripleCache(triple);
        }
        finally
        {
            gate.Release();
        }

        if (builtInProviderResolver(triple.Issuer) is { } builtInProvider &&
            string.IsNullOrEmpty(builtInProvider.RevocationEndpoint))
        {
            return new AccountSignOutResult(
                LocalCleared: true,
                RemoteRevoked: false,
                RemoteNote: "已清除本机登录凭据。GitHub 不提供无密钥远端吊销接口；如需从 GitHub 彻底撤销授权，请打开 GitHub 授权管理页。",
                RevokeUrl: builtInProvider.RevokeSettingsUrl);
        }

        if (string.IsNullOrEmpty(refreshToken))
            return new AccountSignOutResult(LocalCleared: true, RemoteRevoked: true);

        try
        {
            var isLoopback = AppNetworkPolicy.IsLoopbackOrigin(triple.Issuer);
            var discovery = await FetchDiscoveryAsync(triple.Issuer, isLoopback, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(discovery.RevocationEndpoint))
                return new AccountSignOutResult(LocalCleared: true, RemoteRevoked: false,
                    RemoteNote: "身份提供方未声明吊销端点；本机已退出，远端会话可能仍有效。");

            var form = new List<KeyValuePair<string, string>>
            {
                new("token", refreshToken),
                new("token_type_hint", "refresh_token"),
                new("client_id", triple.ClientId),
            };
            var res = await clientFactory().SendIssuerHttpAsync(
                new Uri(discovery.RevocationEndpoint), isLoopback, HttpMethod.Post, form, null,
                TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            if (res.Status is >= 200 and < 300)
                return new AccountSignOutResult(LocalCleared: true, RemoteRevoked: true);
            return new AccountSignOutResult(LocalCleared: true, RemoteRevoked: false,
                RemoteNote: "远端吊销未确认；本机已退出，远端会话可能仍有效，请在身份提供方账户页确认断开。");
        }
        catch
        {
            return new AccountSignOutResult(LocalCleared: true, RemoteRevoked: false,
                RemoteNote: "远端未应答；本机已退出，远端会话可能仍有效，请在身份提供方账户页确认断开。");
        }
    }

    /// <summary>R-85. Checks response body and all raw headers against BOTH the injected access token
    /// AND the triple's master refresh token without exposing the master refresh token to the egress proxy.</summary>
    internal bool ContainsMasterOrAccessEcho(
        AccountTriple triple,
        string accessToken,
        string? body,
        IReadOnlyList<(string Name, string Value)> rawHeaders)
    {
        var secrets = new List<string>(2) { accessToken };
        try
        {
            if (secretStore.TryResolve(triple, out var master) && !string.IsNullOrEmpty(master))
                secrets.Add(master);
        }
        catch
        {
            // Still check the access token even if the vault temporarily fails.
        }
        return AppAccountPolicy.ContainsTokenLeak(secrets, body, rawHeaders);
    }

    internal void EvictAppTokens(string appIdentity, string? slotId = null)
    {
        foreach (var key in accessCache.Keys)
        {
            if (string.Equals(key.AppIdentity, appIdentity, StringComparison.Ordinal) &&
                (slotId == null || string.Equals(key.SlotId, slotId, StringComparison.Ordinal)))
            {
                accessCache.TryRemove(key, out _);
            }
        }
    }

    // R-84. A late refresh must finish before retiring the old partition so that it cannot undo cleanup.
    internal async Task DiscardCredentialAsync(AccountTriple triple)
    {
        var gate = GateFor(triple);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ClearTripleCache(triple);
            secretStore.Clear(triple);
        }
        finally { gate.Release(); }
    }

    internal void ClearTripleCache(AccountTriple triple)
    {
        sharedBuiltInAccess.TryRemove(triple, out _);
        foreach (var key in accessCache.Keys)
        {
            if (key.Triple == triple) accessCache.TryRemove(key, out _);
        }
    }

    internal void ClearAllInMemoryCaches()
    {
        sharedBuiltInAccess.Clear();
        accessCache.Clear();
        discoveryCache.Clear();
    }

    private bool TryGetFreshSharedBuiltIn(AccountTriple triple, out string token)
    {
        token = "";
        if (!sharedBuiltInAccess.TryGetValue(triple, out var entry)) return false;
        if (entry.ExpiresAtUtc <= clock.GetUtcNow().Add(ExpiryLeeway))
        {
            sharedBuiltInAccess.TryRemove(triple, out _);
            return false;
        }
        token = entry.Token;
        return true;
    }

    private async Task<(string? Subject, string? DisplayName)> FetchGitHubUserIdentityAsync(
        WellKnownAccountProvider provider, string accessToken, CancellationToken ct)
    {
        try
        {
            var isLoopback = AppNetworkPolicy.IsLoopbackOrigin(provider.ApiOrigin);
            var headers = new (string, string)[]
            {
                ("Accept", WellKnownAccountProviders.GitHubAcceptHeader),
                ("X-GitHub-Api-Version", WellKnownAccountProviders.GitHubApiVersion),
            };
            var res = await clientFactory().SendIssuerHttpAsync(
                new Uri(provider.UserInfoEndpoint), isLoopback, HttpMethod.Get, null, accessToken,
                TimeSpan.FromSeconds(10), ct, headers).ConfigureAwait(false);
            if (res.Status < 200 || res.Status >= 300) return (null, null);
            using var doc = JsonDocument.Parse(res.Body);
            var root = doc.RootElement;
            string? subject = null;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var idEl))
            {
                if (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var numId) && numId > 0)
                    subject = numId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                else if (idEl.ValueKind == JsonValueKind.String && GitHubAppPolicy.IsNumericSubject(idEl.GetString()))
                    subject = idEl.GetString();
            }
            var login = ReadStr(root, "login");
            var displayName = !string.IsNullOrWhiteSpace(login) ? "@" + login.Trim().TrimStart('@') : ReadStr(root, "name");
            return (subject, displayName);
        }
        catch
        {
            return (null, null);
        }
    }

    private static int? ReadInt(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) &&
        el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val)
            ? val : null;

    private static bool TryParseOAuthError(string body, out string error, out int? interval)
    {
        error = "";
        interval = null;
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var err = ReadStr(doc.RootElement, "error");
            if (string.IsNullOrEmpty(err)) return false;
            error = err;
            interval = ReadInt(doc.RootElement, "interval");
            return true;
        }
        catch { return false; }
    }

    private static string? TryExtractSsoUrl(string ssoHeader)
    {
        foreach (var part in ssoHeader.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("url=", StringComparison.OrdinalIgnoreCase))
            {
                var candidate = part[4..].Trim();
                if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                    string.Equals(uri.Scheme, "https", StringComparison.Ordinal) &&
                    string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                    return uri.AbsoluteUri;
            }
        }
        return null;
    }

    private bool TryGetFreshCached(AccessCacheKey key, out string token)
    {
        token = "";
        if (!accessCache.TryGetValue(key, out var entry)) return false;
        if (entry.ExpiresAtUtc <= clock.GetUtcNow().Add(ExpiryLeeway))
        {
            accessCache.TryRemove(key, out _);
            return false;
        }
        token = entry.Token;
        return true;
    }

    private async Task<(string? Subject, string? Name)> TryFetchUserInfoAsync(
        string endpoint, bool isLoopback, string accessToken, CancellationToken ct)
    {
        try
        {
            var res = await clientFactory().SendIssuerHttpAsync(
                new Uri(endpoint), isLoopback, HttpMethod.Get, null, accessToken, TimeSpan.FromSeconds(5), ct)
                .ConfigureAwait(false);
            if (res.Status is < 200 or >= 300) return (null, null);
            using var doc = JsonDocument.Parse(res.Body);
            var root = doc.RootElement;
            return (ReadStr(root, "sub"), ReadStr(root, "name") ?? ReadStr(root, "preferred_username"));
        }
        catch
        {
            return (null, null);
        }
    }

    private static string? ReadStr(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() : null;

    private static string[]? ReadStringArray(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return null;
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s) list.Add(s);
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    private static string? TryReadOAuthError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return ReadStr(doc.RootElement, "error");
        }
        catch { return null; }
    }

    private static (string? Subject, string? Name) TryDecodeJwtPayloadClaims(string? jwt)
    {
        if (string.IsNullOrEmpty(jwt)) return (null, null);
        var parts = jwt.Split('.');
        if (parts.Length != 3) return (null, null);
        try
        {
            var padded = parts[1].Replace('-', '+').Replace('_', '/');
            var mod = padded.Length % 4;
            if (mod == 2) padded += "==";
            else if (mod == 3) padded += "=";
            var json = Convert.FromBase64String(padded);
            using var doc = JsonDocument.Parse(json);
            return (ReadStr(doc.RootElement, "sub"), ReadStr(doc.RootElement, "name") ?? ReadStr(doc.RootElement, "preferred_username"));
        }
        catch { return (null, null); }
    }

    private static string? TryDecodeJwtAudience(string? jwt)
    {
        if (string.IsNullOrEmpty(jwt)) return null;
        var parts = jwt.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            var padded = parts[1].Replace('-', '+').Replace('_', '/');
            var mod = padded.Length % 4;
            if (mod == 2) padded += "==";
            else if (mod == 3) padded += "=";
            var json = Convert.FromBase64String(padded);
            using var doc = JsonDocument.Parse(json);
            return ReadStr(doc.RootElement, "aud");
        }
        catch { return null; }
    }
}
