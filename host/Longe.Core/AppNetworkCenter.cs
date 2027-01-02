using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.Core;

// R-77..R-81. Application proxied network requests, per-profile loopback allowlist,
// per-app rate limiting, in-flight lifecycle/generation cancellation, and sanitized diagnostics.
public sealed partial class ApplicationCenter
{
    private const int MaxNetworkDiagnostics = 128;
    private readonly Lock networkGate = new();
    private readonly Dictionary<string, List<NetworkFlight>> networkFlights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<DateTimeOffset>> networkRates = new(StringComparer.Ordinal);
    private readonly Queue<NetworkDiagnosticRecord> networkDiagnostics = new();
    private string[] loopbackOrigins = [];

    private sealed class NetworkFlight(long generation, string origin, CancellationTokenSource cts)
    {
        internal long Generation { get; } = generation;
        internal string Origin { get; } = origin;
        internal CancellationTokenSource Cts { get; } = cts;
    }

    /// <summary>Injectable egress policy (system default in production, deterministic in tests).</summary>
    internal AppEgressPolicy NetworkEgressPolicy { get; init; } = AppEgressPolicy.SystemDefault();

    /// <summary>Injectable DNS/socket/test-CA boundary.</summary>
    internal AppEgressNetwork NetworkEgressNetwork { get; init; } = new AppEgressNetwork();

    /// <summary>Injectable clock for per-minute rate-limit testing.</summary>
    internal TimeProvider NetworkClock { get; init; } = TimeProvider.System;

    /// <summary>Injectable timeout for single proxied request (R-80: 30 seconds by default).</summary>
    internal TimeSpan NetworkTimeout { get; init; } = AppNetworkPolicy.DefaultTimeout;

    /// <summary>Injectable caps (R-79/R-80: 1 MiB / 1 MiB / 60 rpm by default).</summary>
    internal NetworkLimits NetworkCaps { get; init; } = AppNetworkPolicy.DefaultLimits;

    private void LoadLoopbackOrigins()
    {
        Volatile.Write(ref loopbackOrigins, AppNetworkLoopbackStore.Read(home));
    }

    private readonly SemaphoreSlim loopbackGate = new(1,1);

    private string[] CurrentLoopbackOrigins() => Volatile.Read(ref loopbackOrigins);

    /// <summary>R-77. Current per-profile loopback origin allowlist.</summary>
    public LoopbackAllowlistView LoopbackOriginsState()
    {
        if (unavailable) throw new HostError("READ_ONLY");
        return new LoopbackAllowlistView(CurrentLoopbackOrigins());
    }

    /// <summary>R-77. Trusted UI only. Adds or removes one exact loopback origin.
    /// Removing an origin cancels any in-flight requests to that origin.</summary>
    public async Task<LoopbackAllowlistView> SetLoopbackOriginAsync(LoopbackAllowlistChange input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input == null || !AppNetworkPolicy.IsLoopbackOrigin(input.Origin))
            throw new HostError("BAD_INPUT", 400);
        storage?.Require(StorageWork.Change);
        string[] updated;
        List<Task> cancellations = [];
        await loopbackGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var existing = CurrentLoopbackOrigins().ToHashSet(StringComparer.Ordinal);
            if (input.Allowed) existing.Add(input.Origin);
            else existing.Remove(input.Origin);
            updated = AppNetworkLoopbackStore.Write(home, existing, storage);
            lock (networkGate)
            {
                Volatile.Write(ref loopbackOrigins, updated);
                if (!input.Allowed) CancelNetworkFlightsByOrigin(input.Origin, cancellations);
            }
        }
        finally { loopbackGate.Release(); }
        // CancelAsync marks each token before a new grant can arrive. Callbacks may reenter the host.
        await Task.WhenAll(cancellations).ConfigureAwait(false);
        return new LoopbackAllowlistView(updated);
    }

    /// <summary>R-6. Recent sanitized network diagnostics for <c>lg why request</c>.</summary>
    public NetworkDiagnosticsView NetworkDiagnostics()
    {
        if (unavailable) throw new HostError("READ_ONLY");
        lock (networkGate) return new NetworkDiagnosticsView(networkDiagnostics.ToArray());
    }

    private void RecordNetworkDiagnostic(
        string appKey, string appId, string appName,
        string? destination, string? origin, string? path, string? method,
        string code, string route, string detail)
    {
        var rec = new NetworkDiagnosticRecord(
            NetworkClock.GetUtcNow().ToString("O"),
            appKey, appId, appName,
            destination, origin, path, method,
            code, route, detail);
        lock (networkGate)
        {
            while (networkDiagnostics.Count >= MaxNetworkDiagnostics) networkDiagnostics.Dequeue();
            networkDiagnostics.Enqueue(rec);
        }
    }

    /// <summary>R-81. Cancels all in-flight network requests for an application (disable, repair, uninstall,
    /// pending operation, generation change, or shutdown).</summary>
    internal void CancelNetworkFlights(string key, long? keepGeneration = null)
    {
        List<CancellationTokenSource>? toCancel = null;
        lock (networkGate)
        {
            if (!networkFlights.TryGetValue(key, out var list) || list.Count == 0) return;
            toCancel = [];
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (keepGeneration == null || list[i].Generation != keepGeneration.Value)
                {
                    toCancel.Add(list[i].Cts);
                    list.RemoveAt(i);
                }
            }
            if (list.Count == 0) networkFlights.Remove(key);
        }
        foreach (var cts in toCancel)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    // R-81. Called with networkGate held, in the same update as the allowlist change.
    private void CancelNetworkFlightsByOrigin(string origin, List<Task> cancellations)
    {
        foreach (var (key, list) in networkFlights.ToArray())
        {
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].Origin != origin) continue;
                cancellations.Add(list[i].Cts.CancelAsync());
                list.RemoveAt(i);
            }
            if (list.Count == 0) networkFlights.Remove(key);
        }
    }

    private void CancelAllNetworkFlights()
    {
        List<CancellationTokenSource> toCancel = [];
        lock (networkGate)
        {
            foreach (var list in networkFlights.Values)
            {
                foreach (var f in list) toCancel.Add(f.Cts);
            }
            networkFlights.Clear();
        }
        foreach (var cts in toCancel)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    // R-78. Computes network widening for upgrade / replace previews and verifies confirmation digest on commit.
    private NetworkWidening? NetworkWideningFor(string key, string action, VerifiedPackage candidate)
    {
        if (action is not ("upgrade" or "replace") || !slots.TryGetValue(key, out var slot)) return null;
        var current = slot.Service.ActiveNetwork();
        return AppNetworkPolicy.ComputeWidening(current, candidate.Application?.Network);
    }

    private HostError? CheckNetworkReconfirm(string key, string action, VerifiedPackage? candidate, string? confirmedDigest)
    {
        if (candidate == null || action is not ("upgrade" or "replace")) return null;
        var widening = NetworkWideningFor(key, action, candidate);
        if (widening == null) return null;
        if (string.Equals(confirmedDigest, widening.Digest, StringComparison.Ordinal)) return null;
        return new HostError("NETWORK_RECONFIRM", 409, widening);
    }

    /// <summary>R-79..R-81. Proxies one application page HTTP/HTTPS request strictly within the manifest's
    /// declared <c>network</c> destinations, cancelling on disable/repair/uninstall/generation change.</summary>
    public async Task<AppNetworkResponse> ProxyNetworkRequestAsync(AppNetworkRequest input, CancellationToken callerToken)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || !IsKey(input.Key) || string.IsNullOrEmpty(input.Destination) || string.IsNullOrEmpty(input.Path))
            throw new HostError("BAD_INPUT", 400);

        var slot = Resolve(input.Key);
        var appId = slot.Label.Identity.Split('@')[0];
        var appName = slot.Label.Name;

        // Validate structured query, controlled If-None-Match, & optional body content-type before admitting.
        string method = input.Method ?? "GET";
        if (!AppNetworkPolicy.TryBuildQueryString(input.Query, out var encodedQuery))
        {
            RecordNetworkDiagnostic(input.Key, appId, appName, input.Destination, null, input.Path, method,
                "BAD_INPUT", "none", "invalid_query");
            throw new HostError("BAD_INPUT", 400);
        }

        // R-114: Controlled If-None-Match (GET/HEAD only, strict RFC 9110 ETag, zero CRLF/control/space).
        if (!AppNetworkPolicy.AdmitIfNoneMatch(method, input.IfNoneMatch))
        {
            RecordNetworkDiagnostic(input.Key, appId, appName, input.Destination, null, input.Path, method,
                "BAD_INPUT", "none", "invalid_if_none_match");
            throw new HostError("BAD_INPUT", 400);
        }

        string? bodyContentType = null;
        byte[]? bodyBytes = null;
        if (input.Body != null)
        {
            if (method is "GET" or "HEAD")
            {
                RecordNetworkDiagnostic(input.Key, appId, appName, input.Destination, null, input.Path, method,
                    "BAD_INPUT", "none", "body_not_allowed_for_method");
                throw new HostError("BAD_INPUT", 400);
            }
            var normalizedReqType = string.IsNullOrWhiteSpace(input.ContentType)
                ? "application/json"
                : AppNetworkPolicy.NormalizeMediaType(input.ContentType);
            if (normalizedReqType is not ("application/json" or "text/plain"))
            {
                RecordNetworkDiagnostic(input.Key, appId, appName, input.Destination, null, input.Path, method,
                    "BAD_INPUT", "none", "unsupported_request_content_type");
                throw new HostError("BAD_INPUT", 400);
            }
            bodyContentType = normalizedReqType;
            bodyBytes = Encoding.UTF8.GetBytes(input.Body);
        }

        // Authenticate caller lease, check active state + exact generation, admit against manifest & rate limit.
        AppLease lease;
        NetworkDestination dest;
        NetworkFlight flight;
        CancellationTokenSource linkedCts;
        string rawPath = input.Path;
        AccountTriple? authTriple = null;
        PersistedAccountConsent? authConsent = null;
        bool isGitHubApiDest = false;

        await slot.Gate.WaitAsync(callerToken).ConfigureAwait(false);
        try
        {
            var state = slot.Service.State();
            var liveLease = CurrentLease(input.Key, slot, state);
            var tokenOk = liveLease != null && input.Token is { Length: 64 } &&
                CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(liveLease.Token),
                    Encoding.ASCII.GetBytes(input.Token));
            if (liveLease == null || state.State != "active" || state.Pending != null)
            {
                RecordNetworkDiagnostic(input.Key, appId, appName, input.Destination, null, rawPath, method,
                    "NETWORK_CANCELLED", "none", "app_not_active");
                throw new HostError("NETWORK_CANCELLED", 409);
            }
            if (liveLease.Info.Generation != input.Generation || state.Generation != input.Generation)
            {
                RecordNetworkDiagnostic(input.Key, appId, appName, input.Destination, null, rawPath, method,
                    "NETWORK_CANCELLED", "none", "stale_generation");
                throw new HostError("NETWORK_CANCELLED", 409);
            }
            if (!tokenOk)
            {
                RecordNetworkDiagnostic(input.Key, appId, appName, input.Destination, null, rawPath, method,
                    "DENIED", "none", "invalid_token");
                throw new HostError("DENIED", 403);
            }

            lease = liveLease;
            var hostFacts = Facts();
            var now = NetworkClock.GetUtcNow();
            int recentCount;
            lock (networkGate)
            {
                if (!networkRates.TryGetValue(input.Key, out var q))
                {
                    q = new Queue<DateTimeOffset>();
                    networkRates[input.Key] = q;
                }
                var cutoff = now - TimeSpan.FromMinutes(1);
                while (q.Count > 0 && q.Peek() <= cutoff) q.Dequeue();
                recentCount = q.Count;
            }

            var check = new NetworkRequestCheck(
                NetworkRunState.Active,
                lease.Info.Generation,
                input.Generation,
                IsWorker: false,
                IsTrial: false,
                lease.Signer,
                hostFacts.LoopbackOrigins,
                lease.Network,
                recentCount,
                input.Destination,
                rawPath,
                method,
                bodyBytes?.Length ?? 0);

            var verdict = AppNetworkPolicy.AdmitRequest(NetworkCaps, check);
            if (verdict.Allowed is not { } admitted)
            {
                var matchedOrigin = lease.Network.FirstOrDefault(d => d.Id == input.Destination)?.Origin;
                RecordNetworkDiagnostic(input.Key, appId, appName, input.Destination, matchedOrigin, rawPath, method,
                    verdict.Code, "none", verdict.Code);
                throw new HostError(verdict.Code, StatusForNetworkError(verdict.Code));
            }
            dest = admitted;
            isGitHubApiDest = WellKnownAccountProviders.IsBuiltInApiOrigin(dest.Origin) ||
                              ResolveBuiltInProviderByApiOrigin(dest.Origin) != null;

            // R-114: a page may only read GitHub. The one non-GET shape it gets is a declared read-only query on
            // /graphql; every REST write has to go through the Host action channel with its own confirmation.
            if (isGitHubApiDest && method is not ("GET" or "HEAD") &&
                !string.Equals(rawPath, "/graphql", StringComparison.Ordinal))
            {
                RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                    "NETWORK_CONFIRMATION_REQUIRED", "none", "github_page_write_forbidden");
                throw new HostError("NETWORK_CONFIRMATION_REQUIRED", 403);
            }

            // R-114: Manifest read-only GraphQL query registry enforcement.
            // Any request supplying queryId/variables OR posting to a destination with declared GraphQL queries
            // on /graphql MUST resolve a declared SingleQuery by queryId and assemble the JSON body in Host.
            var hasDeclaredQueries = dest.Queries is { Length: > 0 };
            var isGraphQlCall = input.QueryId != null || input.Variables != null ||
                                ((hasDeclaredQueries || isGitHubApiDest) && string.Equals(method, "POST", StringComparison.Ordinal) &&
                                 string.Equals(rawPath, "/graphql", StringComparison.Ordinal));
            if (isGraphQlCall)
            {
                if (!hasDeclaredQueries ||
                    !string.Equals(method, "POST", StringComparison.Ordinal) ||
                    !string.Equals(rawPath, "/graphql", StringComparison.Ordinal) ||
                    input.Body != null ||
                    string.IsNullOrEmpty(input.QueryId))
                {
                    RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                        "GRAPHQL_QUERY_UNDECLARED", "none", "graphql_query_required_or_raw_body_forbidden");
                    throw new HostError("GRAPHQL_QUERY_UNDECLARED", 400);
                }
                if (input.Variables is { } vars && vars.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined))
                {
                    RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                        "BAD_INPUT", "none", "graphql_variables_not_object");
                    throw new HostError("BAD_INPUT", 400);
                }
                var declaredKinds = dest.Queries!.Select(q => (q.Id, GraphQlPolicy.ClassifyDocument(q.Document))).ToArray();
                if (!GraphQlPolicy.AdmitRuntimeRequest(declaredKinds, input.QueryId, hasRawQueryText: false, hasRawPostBody: input.Body != null))
                {
                    RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                        "GRAPHQL_QUERY_UNDECLARED", "none", "graphql_query_id_not_declared");
                    throw new HostError("GRAPHQL_QUERY_UNDECLARED", 400);
                }
                var matchedQuery = dest.Queries!.First(q => string.Equals(q.Id, input.QueryId, StringComparison.Ordinal));
                bodyBytes = BuildGraphQlBody(matchedQuery.Document, input.Variables);
                bodyContentType = "application/json";
                if (bodyBytes.Length > NetworkCaps.MaxRequestBytes)
                {
                    RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                        "NETWORK_REQUEST_TOO_LARGE", "none", "graphql_body_too_large");
                    throw new HostError("NETWORK_REQUEST_TOO_LARGE", 413);
                }
            }

            // R-85: When `account` slot is specified, verify consent, audience==dest.origin, and slot path/method subset BEFORE rate-limit/send.
            if (!string.IsNullOrEmpty(input.Account))
            {
                try
                {
                    var (triple, consent) = RequireAuthenticatedSlot(
                        input.Key, slot.Label.Identity, lease.KeyFingerprint, lease.Accounts,
                        input.Account, dest, rawPath, method);
                    authTriple = triple;
                    authConsent = consent;
                }
                catch (HostError accErr)
                {
                    RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                        accErr.Code, "none", accErr.Code);
                    throw;
                }
            }

            // Reserve rate-limit slot and register in-flight request bound to exact (key, generation, lease.Stopping).
            lock (networkGate)
            {
                // R-81. A revoke either sees this flight or has already removed its origin.
                if (AppNetworkPolicy.IsLoopbackOrigin(dest.Origin) && !CurrentLoopbackOrigins().Contains(dest.Origin))
                {
                    RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                        "NETWORK_CANCELLED", "none", "origin_revoked");
                    throw new HostError("NETWORK_CANCELLED", 409);
                }
                var q = networkRates[input.Key];
                var cutoff = now - TimeSpan.FromMinutes(1);
                while (q.Count > 0 && q.Peek() <= cutoff) q.Dequeue();
                if (q.Count >= NetworkCaps.MaxRequestsPerMinute)
                {
                    RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                        "NETWORK_RATE_LIMITED", "none", "rate_limit_exceeded");
                    throw new HostError("NETWORK_RATE_LIMITED", 429);
                }
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, lease.Stopping);
                flight = new NetworkFlight(lease.Info.Generation, dest.Origin, linkedCts);
                q.Enqueue(now);
                if (!networkFlights.TryGetValue(input.Key, out var list))
                {
                    list = [];
                    networkFlights[input.Key] = list;
                }
                list.Add(flight);
            }
        }
        finally { slot.Gate.Release(); }

        // Execute outbound single-hop request outside slot.Gate so app management stays responsive.
        try
        {
            var client = new AppNetworkClient(NetworkEgressPolicy, NetworkEgressNetwork, ResolveDevTransportOrigin);
            AppNetworkSendResult sent;

            if (authTriple is { } triple && authConsent is { } consent)
            {
                var exchange = TokenExchange();
                var acquired = await exchange.AcquireAccessTokenAsync(
                    triple, slot.Label.Identity, consent.SlotId, consent.Audience, consent.Scopes,
                    forceRefresh: false, linkedCts.Token).ConfigureAwait(false);
                if (acquired.AccessToken == null)
                {
                    if (acquired.SignedOutTriple) HandleTripleSignedOutFromInvalidGrant(triple);
                    var code = acquired.ErrorCode ?? "ACCOUNT_SIGNIN_REQUIRED";
                    RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                        code, "exchange", code);
                    throw new HostError(code, StatusForNetworkError(code));
                }

                RequireCurrentConsent(consent);
                var currentToken = acquired.AccessToken;
                sent = await client.SendAsync(
                    dest, rawPath, encodedQuery, method, bodyBytes, bodyContentType,
                    NetworkCaps, NetworkTimeout, linkedCts.Token,
                    authorizationBearer: currentToken,
                    echoGuard: (body, rawHeaders) => exchange.ContainsMasterOrAccessEcho(triple, currentToken, body, rawHeaders),
                    intercept401ForRefresh: true,
                    ifNoneMatch: input.IfNoneMatch,
                    isGitHubApiDestination: isGitHubApiDest)
                    .ConfigureAwait(false);

                // R-86, R-113: On business 401, perform one single-flight refresh and distinguish invalid_target/invalid_scope/invalid_grant/networkError!
                if (sent.Response.Status == 401)
                {
                    var refreshed = await exchange.AcquireAccessTokenAsync(
                        triple, slot.Label.Identity, consent.SlotId, consent.Audience, consent.Scopes,
                        forceRefresh: true, linkedCts.Token, failedAccessToken: currentToken).ConfigureAwait(false);
                    if (refreshed.AccessToken == null)
                    {
                        if (refreshed.SignedOutTriple) HandleTripleSignedOutFromInvalidGrant(triple);
                        var code = refreshed.ErrorCode ?? "ACCOUNT_SIGNIN_REQUIRED";
                        RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                            code, "exchange", code);
                        throw new HostError(code, StatusForNetworkError(code));
                    }

                    RequireCurrentConsent(consent);
                    var retryToken = refreshed.AccessToken;
                    sent = await client.SendAsync(
                        dest, rawPath, encodedQuery, method, bodyBytes, bodyContentType,
                        NetworkCaps, NetworkTimeout, linkedCts.Token,
                        authorizationBearer: retryToken,
                        echoGuard: (body, rawHeaders) => exchange.ContainsMasterOrAccessEcho(triple, retryToken, body, rawHeaders),
                        ifNoneMatch: input.IfNoneMatch,
                        isGitHubApiDestination: isGitHubApiDest)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                sent = await client.SendAsync(
                    dest, rawPath, encodedQuery, method, bodyBytes, bodyContentType,
                    NetworkCaps, NetworkTimeout, linkedCts.Token,
                    ifNoneMatch: input.IfNoneMatch,
                    isGitHubApiDestination: isGitHubApiDest).ConfigureAwait(false);
            }

            if (authConsent != null) RequireCurrentConsent(authConsent);
            // R-81: re-verify app is still active on the EXACT same generation and flight wasn't cancelled before delivering!
            if (IsUnavailable || linkedCts.IsCancellationRequested || !StillLiveForDelivery(input.Key, slot, input.Generation, dest.Origin))
            {
                RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                    "NETWORK_CANCELLED", sent.Route, "late_response_dropped");
                throw new HostError("NETWORK_CANCELLED", 409);
            }

            RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                "OK", sent.Route, $"status_{sent.Response.Status}");
            return sent.Response;
        }
        catch (AppNetworkTransportException err)
        {
            RecordNetworkDiagnostic(input.Key, appId, appName, dest.Id, dest.Origin, rawPath, method,
                err.Code, err.Route, err.Detail);
            throw new HostError(err.Code, StatusForNetworkError(err.Code));
        }
        finally
        {
            lock (networkGate)
            {
                if (networkFlights.TryGetValue(input.Key, out var list))
                {
                    list.Remove(flight);
                    if (list.Count == 0) networkFlights.Remove(input.Key);
                }
            }
            linkedCts.Dispose();
        }
    }

    private bool StillLiveForDelivery(string key, Slot slot, long expectedGeneration, string origin)
    {
        try
        {
            var state = slot.Service.State();
            var lease = CurrentLease(key, slot, state);
            if (lease == null || lease.Info.Generation != expectedGeneration || state.Generation != expectedGeneration)
                return false;
            if (AppNetworkPolicy.IsLoopbackOrigin(origin))
            {
                var f = Facts();
                if (lease.Signer != Signer.Local || !f.LoopbackOrigins.Contains(origin))
                    return false;
            }
            return true;
        }
        catch (Exception error) when (BadFile(error) || error is HostError)
        {
            return false;
        }
    }

    private static byte[] BuildGraphQlBody(string document, JsonElement? variables)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("query", document);
            if (variables is { ValueKind: JsonValueKind.Object } obj)
            {
                writer.WritePropertyName("variables");
                obj.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static int StatusForNetworkError(string code) => code switch
    {
        "DENIED" => 403,
        "NETWORK_DESTINATION_UNDECLARED" or "NETWORK_PATH_REFUSED" or "NETWORK_METHOD_REFUSED"
            or "NETWORK_CONFIRMATION_REQUIRED" or "NETWORK_ADDRESS_REFUSED"
            or "ACCOUNT_SLOT_UNDECLARED" or "ACCOUNT_AUDIENCE_MISMATCH"
            or "ACCOUNT_CONSENT_REQUIRED" or "ACCOUNT_PROVIDER_APP_FORBIDDEN"
            or "GITHUB_CONFIRMATION_REQUIRED" => 403,
        "ACCOUNT_SIGNIN_REQUIRED" => 401,
        "NETWORK_REQUEST_TOO_LARGE" => 413,
        "NETWORK_RATE_LIMITED" => 429,
        "NETWORK_TIMEOUT" => 504,
        "NETWORK_CANCELLED" or "GITHUB_CONFIRMATION_INVALID" or "GITHUB_CACHE_ERASING" => 409,
        "NETWORK_REDIRECT_REFUSED" or "NETWORK_CONTENT_TYPE_REFUSED" or "NETWORK_RESPONSE_TOO_LARGE"
            or "NETWORK_CERT_INVALID" or "NETWORK_PROXY_FAILED" or "NETWORK_UNREACHABLE"
            or "ACCOUNT_TOKEN_ECHO_REFUSED" or "ACCOUNT_DISCOVERY_INVALID" or "ACCOUNT_LOGIN_FAILED"
            or "GITHUB_WRITE_OUTCOME_UNKNOWN" => 502,
        "ACCOUNT_VAULT_UNAVAILABLE" or "GITHUB_APP_UNCONFIGURED" => 503,
        _ => 400
    };
}
