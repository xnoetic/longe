using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Longe.Core;

// R-82..R-86, D-118, D-119. Remote account slots: decoupled (issuer, clientId) master credentials,
// audience-isolated in-memory access tokens, Kestrel ephemeral loopback OAuth callback, PKCE S256,
// passwordless incremental consent, trusted UI grouping, single-app revoke, sign-out, and uninstall/upgrade cleanup.
public sealed partial class ApplicationCenter
{
    public static readonly TimeSpan DefaultAccountLoginTimeout = TimeSpan.FromMinutes(5);
    private const int MaxFinishedLoginEntries = 32;
    internal static readonly string[] ProtocolScopes = ["openid", "offline_access"];

    private readonly Lock accountLedgerGate = new();
    private readonly ConcurrentDictionary<string, PendingAccountLogin> pendingLogins = new(StringComparer.Ordinal);
    private bool accountsReadable = true;
    // The formerly authorized slot should be prompted to sign in again, without keeping its grant.
    private readonly HashSet<(string Key, string Slot, string Fingerprint, string Issuer, string ClientId)> signedOutSlots = [];
    private AccountLedgerRecord accountLedger = AccountLedgerRecord.Empty;
    private TokenExchangeClient? tokenExchangeClient;
    private readonly Lock tokenExchangeInitGate = new();

    private sealed class PendingAccountLogin(
        string loginId, string issuer, string clientId, string appKey, string slotId,
        bool reusedSession, CancellationTokenSource cts, string authFlow = "oidc_pkce")
    {
        internal string LoginId { get; } = loginId;
        internal string Issuer { get; } = issuer;
        internal string ClientId { get; } = clientId;
        internal string AppKey { get; } = appKey;
        internal string SlotId { get; } = slotId;
        internal bool ReusedSession { get; } = reusedSession;
        internal CancellationTokenSource Cts { get; } = cts;
        internal string AuthFlow { get; } = authFlow;
        internal IOAuthLoopbackSession? Listener { get; set; }
        // R-112: RFC 8628 device_code stays strictly in Host memory; NEVER exported by View().
        internal string? DeviceCode { get; set; }
        internal string? UserCode { get; set; }
        internal string? VerificationUri { get; set; }
        internal string? ExpiresAt { get; set; }
        internal int? IntervalSec { get; set; }
        internal bool SlowedDown { get; set; }
        internal string Phase { get; set; } = "pending";
        internal string? ErrorCode { get; set; }
        internal DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
        internal Task? BackgroundTask { get; set; }

        internal AccountLoginStatusView View() =>
            new(LoginId, Phase, Issuer, ClientId, AppKey, SlotId, ReusedSession, ErrorCode,
                AuthFlow, UserCode, VerificationUri, ExpiresAt, IntervalSec, SlowedDown);
    }

    /// <summary>R-84. Platform secret-slot factory (<c>DeviceKeychain</c> / <c>LinuxSecretService</c>, 4,096 B cap).
    /// Must be wired by <c>Longe.Host</c> or test fixture; defaults fail-closed (unavailable).</summary>
    internal Func<string, IAccountSecretEntry>? AccountSecretEntryFactory { get; init; }

    /// <summary>R-83. Ephemeral Kestrel loopback OAuth callback listener factory.</summary>
    internal IOAuthLoopbackListener? AccountLoopbackListener { get; init; }

    /// <summary>R-83. Direct Host-process system browser launcher (never loosens NavigationGate).</summary>
    internal ISystemBrowserLauncher? AccountBrowserLauncher { get; init; }

    /// <summary>R-83. Login callback timeout (5 minutes in production; configurable in tests).</summary>
    internal TimeSpan AccountLoginTimeout { get; init; } = DefaultAccountLoginTimeout;

    /// <summary>R-112. Official Longe GitHub App clientId registered under xnoetic; overridable via LONGE_GITHUB_CLIENT_ID.</summary>
    internal string OfficialGitHubClientId { get; init; } = Environment.GetEnvironmentVariable("LONGE_GITHUB_CLIENT_ID") ?? WellKnownAccountProviders.OfficialGitHubClientId;

    /// <summary>R-112. Loopback GitHub provider registry for local mock servers. Never registered by the production entry; each origin must also be on the allowlist.</summary>
    internal IReadOnlyDictionary<string, WellKnownAccountProvider>? DevGitHubProviders { get; init; }

    /// <summary>Test-only override for RFC 8628 poll wait delay while keeping reported <c>IntervalSec</c> exact.</summary>
    internal TimeSpan? AccountDeviceFlowPollIntervalOverride { get; init; }

    /// <summary>Test-only override for RFC 8628 login timeout cap.</summary>
    internal TimeSpan? AccountDeviceFlowTimeoutOverride { get; init; }

    internal WellKnownAccountProvider? ResolveBuiltInProvider(string? issuer)
    {
        if (WellKnownAccountProviders.TryGet(issuer) is { } prod) return prod;
        if (string.IsNullOrEmpty(issuer) || DevGitHubProviders == null) return null;
        var hostFacts = Facts();
        if (!hostFacts.LoopbackOrigins.Contains(issuer)) return null;
        return DevGitHubProviders.TryGetValue(issuer, out var dev) ? dev : null;
    }

    internal WellKnownAccountProvider? ResolveBuiltInProviderByApiOrigin(string? origin)
    {
        if (WellKnownAccountProviders.IsBuiltInApiOrigin(origin)) return WellKnownAccountProviders.GitHub;
        if (string.IsNullOrEmpty(origin) || DevGitHubProviders == null) return null;
        var hostFacts = Facts();
        if (!hostFacts.LoopbackOrigins.Contains(origin)) return null;
        return DevGitHubProviders.Values.FirstOrDefault(p => string.Equals(p.ApiOrigin, origin, StringComparison.Ordinal));
    }

    /// <summary>Notified when a triple signs out or is remotely revoked (<c>invalid_grant</c>) or an app's consent changes.</summary>
    public Action<string, string>? OnAccountStateChanged { get; set; }

    internal string ProfileId => VerifiedPackage.Hash(Encoding.UTF8.GetBytes(Path.GetFullPath(home)));

    private AccountTriple TripleFor(string issuer, string clientId, string? credentialId) => new(ProfileId, issuer, clientId, credentialId);

    private static PersistedAccountMaster? ActiveMaster(AccountLedgerRecord ledger, string issuer, string clientId) =>
        ledger.Masters.FirstOrDefault(m => !m.Dormant && m.InGroup(issuer, clientId));

    private static bool Owns(PersistedAccountMaster master, PersistedAccountConsent consent) =>
        master.InGroup(consent.Issuer, consent.ClientId) && master.CredentialId == consent.CredentialId;

    // S-81. An in-flight request is bound to the exact consent object that started it.
    // A late reply, including one arriving after A → B → A, cannot be delivered to a new selection.
    private void RequireCurrentConsent(PersistedAccountConsent consent)
    {
        lock (accountLedgerGate)
        {
            var current = ActiveMaster(accountLedger, consent.Issuer, consent.ClientId);
            if (current == null || !Owns(current, consent) || !accountLedger.Consents.Any(c => ReferenceEquals(c, consent)))
                throw new HostError("NETWORK_CANCELLED", 409);
        }
    }

    internal TokenExchangeClient TokenExchange()
    {
        var existing = Volatile.Read(ref tokenExchangeClient);
        if (existing != null) return existing;
        lock (tokenExchangeInitGate)
        {
            if (tokenExchangeClient != null) return tokenExchangeClient;
            var factory = AccountSecretEntryFactory ?? (_ => UnavailableAccountSecretEntry.Instance);
            var store = new ChunkedAccountSecretStore(factory);
            tokenExchangeClient = new TokenExchangeClient(
                store,
                () => new AppNetworkClient(NetworkEgressPolicy, NetworkEgressNetwork, ResolveDevTransportOrigin),
                NetworkClock,
                NetworkTimeout,
                ResolveBuiltInProvider);
            return tokenExchangeClient;
        }
    }

    private sealed class UnavailableAccountSecretEntry : IAccountSecretEntry
    {
        internal static readonly UnavailableAccountSecretEntry Instance = new();
        public bool Available => false;
        public void Save(byte[] value) => throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);
        public byte[]? TryResolve() => throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);
        public void Clear() { }
    }

    private void LoadAccounts()
    {
        var (readable, loaded) = AccountLedgerStore.Read(home);
        lock (accountLedgerGate)
        {
            accountsReadable = readable;
            accountLedger = loaded;
        }
    }

    private void SaveAccountLedgerLocked(AccountLedgerRecord next)
    {
        var bumped = next with { Revision = next.Revision + 1 };
        AccountLedgerStore.Write(home, bumped, storage);
        accountLedger = bumped;
        foreach (var c in bumped.Consents) signedOutSlots.Remove((c.AppKey, c.SlotId, c.AppKeyFingerprint, c.Issuer, c.ClientId));
    }

    // R-82. Computes account widening for upgrade / replace previews and verifies confirmation digest on commit.
    private AccountWidening? AccountWideningFor(string key, string action, VerifiedPackage candidate)
    {
        if (action is not ("upgrade" or "replace") || !slots.TryGetValue(key, out var slot)) return null;
        var current = slot.Service.ActiveAccounts();
        var cand = AppAccountPolicy.NormalizeAll(candidate.Application?.Network, candidate.Application?.Accounts);
        return AppAccountPolicy.ComputeAccountsWidening(current, cand);
    }

    private HostError? CheckAccountReconfirm(string key, string action, VerifiedPackage? candidate, string? confirmedDigest)
    {
        if (candidate == null || action is not ("upgrade" or "replace")) return null;
        var widening = AccountWideningFor(key, action, candidate);
        if (widening == null) return null;
        if (string.Equals(confirmedDigest, widening.Digest, StringComparison.Ordinal)) return null;
        return new HostError("ACCOUNT_RECONFIRM", 409, widening);
    }

    /// <summary>R-86, D-119 #3. Trusted「账户」page snapshot grouped by <c>(issuer, clientId)</c>.
    /// Shows <c>clientId</c> alongside <c>issuer</c> iff the same <c>issuer</c> has more than one <c>clientId</c>.</summary>
    public AccountsStateView AccountsState()
    {
        if (unavailable) throw new HostError("READ_ONLY");
        var exchange = TokenExchange();

        // Collect all declared account slots from installed (non-removed) applications.
        var declared = new List<(string AppKey, string AppId, string AppName, string Publisher, string Fingerprint, string AppState, NormalizedAccountSlot Slot)>();
        foreach (var pair in slots.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            try
            {
                var slot = Resolve(pair.Key);
                var state = slot.Service.Describe(out var meta);
                if (state.State is "removed" or "fresh" or "diagnostics") continue;
                var norm = AppAccountPolicy.NormalizeAll(meta?.Network, meta?.Accounts);
                if (norm.Length == 0) continue;
                var appId = slot.Label.Identity.Split('@')[0];
                var appName = meta?.Name ?? slot.Label.Name;
                var publisher = state.Publisher ?? VerifiedPackage.LocalPublisher;
                var fp = state.Fingerprint ?? "";
                foreach (var acc in norm)
                    declared.Add((pair.Key, appId, appName, publisher, fp, state.State, acc));
            }
            catch (Exception ex) when (BadFile(ex) || ex is HostError) { }
        }

        bool readable;
        AccountLedgerRecord ledger;
        lock (accountLedgerGate)
        {
            readable = accountsReadable;
            ledger = accountLedger;
        }

        var groupKeys = new HashSet<(string Issuer, string ClientId)>();
        foreach (var d in declared) groupKeys.Add((d.Slot.Issuer, d.Slot.ClientId));
        foreach (var m in ledger.Masters) groupKeys.Add((m.Issuer, m.ClientId));

        var clientCountByIssuer = groupKeys
            .GroupBy(k => k.Issuer, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.ClientId).Distinct(StringComparer.Ordinal).Count(), StringComparer.Ordinal);

        var groups = new List<AccountGroupView>();
        foreach (var (issuer, clientId) in groupKeys.OrderBy(k => k.Issuer, StringComparer.Ordinal).ThenBy(k => k.ClientId, StringComparer.Ordinal))
        {
            var master = ActiveMaster(ledger, issuer, clientId);
            var triple = TripleFor(issuer, clientId, master?.CredentialId);
            var signedIn = master != null && exchange.HasMasterSecret(triple);
            var approvedAudiences = signedIn ? master!.ApprovedAudiences : [];
            var approvedScopes = signedIn ? master!.ApprovedScopes : [];

            var appGrants = new List<AccountAppGrantView>();
            foreach (var d in declared.Where(x =>
                string.Equals(x.Slot.Issuer, issuer, StringComparison.Ordinal) &&
                string.Equals(x.Slot.ClientId, clientId, StringComparison.Ordinal)))
            {
                var consent = ledger.Consents.FirstOrDefault(c => signedIn && Owns(master!, c) &&
                    string.Equals(c.AppKey, d.AppKey, StringComparison.Ordinal) &&
                    string.Equals(c.SlotId, d.Slot.Id, StringComparison.Ordinal) &&
                    string.Equals(c.AppKeyFingerprint, d.Fingerprint, StringComparison.Ordinal) &&
                    string.Equals(c.Issuer, issuer, StringComparison.Ordinal) &&
                    string.Equals(c.ClientId, clientId, StringComparison.Ordinal) &&
                    string.Equals(c.DestinationId, d.Slot.Destination, StringComparison.Ordinal) &&
                    string.Equals(c.Audience, d.Slot.Audience, StringComparison.Ordinal) &&
                    d.Slot.Scopes.All(sc => c.Scopes.Contains(sc, StringComparer.Ordinal)) &&
                    d.Slot.Paths.All(np => c.Paths.Any(op => AppNetworkPolicy.PathCovers(op, np))) &&
                    d.Slot.Methods.All(m => c.Methods.Contains(m, StringComparer.Ordinal)));

                var coveredByMaster = signedIn &&
                    approvedAudiences.Contains(d.Slot.Audience, StringComparer.Ordinal) &&
                    d.Slot.Scopes.All(sc => approvedScopes.Contains(sc, StringComparer.Ordinal));

                appGrants.Add(new AccountAppGrantView(
                    d.AppKey, d.AppId, d.AppName, d.Publisher, d.Fingerprint, d.AppState,
                    d.Slot.Id, d.Slot.Destination, d.Slot.Audience, d.Slot.Scopes, d.Slot.Paths, d.Slot.Methods,
                    Consented: consent != null,
                    NeedsIncrementalConsent: signedIn && !coveredByMaster,
                    GrantedAt: consent?.GrantedAt));
            }

            groups.Add(new AccountGroupView(
                issuer,
                clientId,
                ShowClientId: clientCountByIssuer.GetValueOrDefault(issuer, 1) > 1,
                SignedIn: signedIn,
                DisplayName: signedIn ? master!.DisplayName : null,
                Subject: signedIn ? master!.Subject : null,
                ApprovedAudiences: approvedAudiences,
                ApprovedScopes: approvedScopes,
                SignedInAt: signedIn ? master!.SignedInAt : null,
                Apps: appGrants.ToArray(),
                SavedAccounts: ledger.Masters.Where(m => m.InGroup(issuer, clientId))
                    .Select(m => new SavedAccountView(m.LocalId, m.Subject, m.DisplayName, !m.Dormant && signedIn)).ToArray()));
        }

        var pending = pendingLogins.Values
            .Where(p => p.Phase == "pending")
            .OrderBy(p => p.CreatedAt)
            .Select(p => p.View())
            .ToArray();

        return new AccountsStateView(readable, exchange.VaultAvailable, ledger.Revision, groups.ToArray(), pending);
    }

    /// <summary>R-83, D-119 #5. Computes the trusted consent preview for one app slot.
    /// Explicitly reveals whether an existing signed-in <c>(issuer, clientId)</c> master credential will be borrowed.</summary>
    public AccountConsentPromptView AccountConsentPreview(AccountTargetRequest input)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || !IsKey(input.AppKey) || !AppNetworkPolicy.IsValidDestId(input.SlotId))
            throw new HostError("BAD_INPUT", 400);

        var (appId, appName, publisher, fp, _, declaredSlot) = ResolveDeclaredAccountSlot(input.AppKey, input.SlotId);
        var exchange = TokenExchange();

        PersistedAccountMaster? master;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            master = ActiveMaster(accountLedger, declaredSlot.Issuer, declaredSlot.ClientId);
        }

        var borrowing = !input.ChooseAccount && master != null &&
            exchange.HasMasterSecret(TripleFor(master.Issuer, master.ClientId, master.CredentialId));
        var missingAud = borrowing && master!.ApprovedAudiences.Contains(declaredSlot.Audience, StringComparer.Ordinal)
            ? Array.Empty<string>()
            : [declaredSlot.Audience];
        var missingScopes = borrowing
            ? declaredSlot.Scopes.Where(s => !master!.ApprovedScopes.Contains(s, StringComparer.Ordinal)).ToArray()
            : declaredSlot.Scopes;
        var needsBrowser = !borrowing || missingAud.Length > 0 || missingScopes.Length > 0;

        var builtInProvider = ResolveBuiltInProvider(declaredSlot.Issuer);
        var authFlow = builtInProvider?.Flow == AccountAuthFlow.GitHubDeviceCode ? "github_device_code" : "oidc_pkce";
        var scopesNotice = builtInProvider?.Flow == AccountAuthFlow.GitHubDeviceCode
            ? "上述范围仅表示 Longe 内允许本应用使用的路径与能力，不会作为 OAuth 范围发送给 GitHub；实际仓库权限以你在 GitHub 上为官方应用授权的仓库为准。"
            : null;

        return new AccountConsentPromptView(
            input.AppKey, appId, appName, publisher, fp, declaredSlot.Id,
            declaredSlot.Issuer, declaredSlot.ClientId, declaredSlot.Destination, declaredSlot.Audience,
            declaredSlot.Scopes, declaredSlot.Paths, declaredSlot.Methods,
            BorrowingExistingLogin: borrowing,
            AccountDisplayName: borrowing ? master!.DisplayName : null,
            AccountSubject: borrowing ? master!.Subject : null,
            NeedsBrowserConsent: needsBrowser,
            MissingAudiences: missingAud,
            MissingScopes: missingScopes,
            AuthFlow: authFlow,
            ScopesNotice: scopesNotice);
    }

    /// <summary>R-83, D-118, D-119. Trusted UI only. Grants consent directly if the <c>(profile, issuer, clientId)</c>
    /// master already covers the slot's audience and scopes; otherwise opens an ephemeral Kestrel loopback listener
    /// and launches the system browser directly from Host for PKCE S256 login or passwordless incremental consent.</summary>
    public async Task<AccountLoginStartResponse> StartAccountConnectAsync(
        AccountTargetRequest input,
        CancellationToken cancellationToken = default)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input == null || !IsKey(input.AppKey) || !AppNetworkPolicy.IsValidDestId(input.SlotId))
            throw new HostError("BAD_INPUT", 400);
        storage?.Require(StorageWork.Change);

        var (appId, _, _, fp, signer, declaredSlot) = ResolveDeclaredAccountSlot(input.AppKey, input.SlotId);
        var appIdentity = Resolve(input.AppKey).Label.Identity;
        var exchange = TokenExchange();
        if (!exchange.VaultAvailable) throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);

        var isLoopbackIssuer = AppNetworkPolicy.IsLoopbackOrigin(declaredSlot.Issuer);
        if (isLoopbackIssuer)
        {
            var hostFacts = Facts();
            if (signer != Signer.Local || !hostFacts.LoopbackOrigins.Contains(declaredSlot.Issuer))
                throw new HostError("NETWORK_LOOPBACK_NOT_ALLOWED", 403, new[] { declaredSlot.Issuer });
        }

        PersistedAccountMaster? existingMaster;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            existingMaster = ActiveMaster(accountLedger, declaredSlot.Issuer, declaredSlot.ClientId);
        }

        if (input.SavedAccountId != null)
        {
            if (input.ChooseAccount) throw new HostError("BAD_INPUT", 400);
            await SelectSavedAccountAsync(declaredSlot, input.SavedAccountId, existingMaster, cancellationToken).ConfigureAwait(false);
            return new AccountLoginStartResponse(null, "completed", ReusedSession: true, BrowserOpened: false);
        }
        var hasMaster = !input.ChooseAccount && existingMaster != null &&
            exchange.HasMasterSecret(TripleFor(existingMaster.Issuer, existingMaster.ClientId, existingMaster.CredentialId));
        var coveredByMaster = hasMaster &&
            existingMaster!.ApprovedAudiences.Contains(declaredSlot.Audience, StringComparer.Ordinal) &&
            declaredSlot.Scopes.All(sc => existingMaster.ApprovedScopes.Contains(sc, StringComparer.Ordinal));

        if (coveredByMaster)
        {
            // Case A: Same (issuer, clientId) already signed in & covers audience + scopes -> local trusted confirmation suffices!
            RecordAppConsent(input.AppKey, appIdentity, fp, declaredSlot, existingMaster!);
            OnAccountStateChanged?.Invoke(declaredSlot.Issuer, declaredSlot.ClientId);
            return new AccountLoginStartResponse(null, "completed", ReusedSession: true, BrowserOpened: false);
        }

        // Case A2 (R-112): Built-in GitHub provider uses RFC 8628 Device Flow (no ephemeral callback port, no OIDC discovery).
        if (ResolveBuiltInProvider(declaredSlot.Issuer) is { Flow: AccountAuthFlow.GitHubDeviceCode } builtInGitHub)
        {
            return await StartGitHubDeviceFlowAsync(
                builtInGitHub, input, appIdentity, fp, declaredSlot, existingMaster, hasMaster, cancellationToken)
                .ConfigureAwait(false);
        }

        // Case B: Fresh login OR passwordless incremental consent via system browser + ephemeral Kestrel loopback listener.
        var listenerFactory = AccountLoopbackListener ?? throw new HostError("UNAVAILABLE", 503);
        var browserLauncher = AccountBrowserLauncher ?? throw new HostError("UNAVAILABLE", 503);

        // Fetch & validate same-origin discovery document BEFORE binding callback port.
        var discovery = await exchange.FetchDiscoveryAsync(declaredSlot.Issuer, isLoopbackIssuer, cancellationToken)
            .ConfigureAwait(false);

        var state = RandomBase64Url(32);
        var codeVerifier = RandomBase64Url(32);
        var codeChallenge = ComputePkceS256Challenge(codeVerifier);

        var unionAudiences = (hasMaster ? existingMaster!.ApprovedAudiences : [])
            .Concat([declaredSlot.Audience])
            .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var unionScopes = (hasMaster ? existingMaster!.ApprovedScopes : [])
            .Concat(declaredSlot.Scopes)
            .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        var session = await listenerFactory.StartAsync(state, preferIpv6: false, cancellationToken).ConfigureAwait(false);
        var authorizeUri = BuildAuthorizeUri(
            discovery.AuthorizationEndpoint,
            declaredSlot.ClientId,
            session.RedirectUri,
            state,
            codeChallenge,
            unionScopes,
            unionAudiences,
            isIncremental: hasMaster);

        var triple = TripleFor(declaredSlot.Issuer, declaredSlot.ClientId, Guid.NewGuid().ToString("N"));
        var loginId = Guid.NewGuid().ToString("N");
        var loginCts = new CancellationTokenSource();
        var pending = new PendingAccountLogin(loginId, declaredSlot.Issuer, declaredSlot.ClientId,
            input.AppKey, declaredSlot.Id, reusedSession: hasMaster, loginCts)
        {
            Listener = session,
            CreatedAt = NetworkClock.GetUtcNow()
        };
        PruneFinishedLogins();
        pendingLogins[loginId] = pending;

        try
        {
            await browserLauncher.LaunchAsync(RewriteDevTransportUri(authorizeUri), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            pending.Phase = "failed";
            pending.ErrorCode = "ACCOUNT_LOGIN_FAILED";
            pending.Listener = null;
            await session.DisposeAsync().ConfigureAwait(false);
            loginCts.Dispose();
            throw new HostError("ACCOUNT_LOGIN_FAILED", 502);
        }

        pending.BackgroundTask = Task.Run(async () =>
        {
            try
            {
                var callback = await session.WaitAsync(AccountLoginTimeout, loginCts.Token).ConfigureAwait(false);
                // Immediately release the loopback port once callback/cancel/timeout resolves!
                pending.Listener = null;
                await session.DisposeAsync().ConfigureAwait(false);

                if (callback.Cancelled)
                {
                    pending.Phase = "cancelled";
                    pending.ErrorCode = "ACCOUNT_LOGIN_CANCELLED";
                    return;
                }
                if (callback.TimedOut)
                {
                    pending.Phase = "timeout";
                    pending.ErrorCode = "ACCOUNT_LOGIN_TIMEOUT";
                    return;
                }
                if (!callback.Succeeded || string.IsNullOrEmpty(callback.Code))
                {
                    pending.Phase = "failed";
                    pending.ErrorCode = "ACCOUNT_LOGIN_FAILED";
                    return;
                }

                var exchanged = await exchange.ExchangeAuthorizationCodeAsync(
                    triple, discovery, callback.Code, session.RedirectUri, codeVerifier,
                    appIdentity, declaredSlot.Id, declaredSlot.Audience, declaredSlot.Scopes, unionAudiences,
                    loginCts.Token).ConfigureAwait(false);

                PersistedAccountMaster? replaced;
                try
                {
                    loginCts.Token.ThrowIfCancellationRequested();
                    replaced = RecordMasterAndConsent(triple, existingMaster, hasMaster, exchanged,
                        unionAudiences, unionScopes, input.AppKey, appIdentity, fp, declaredSlot);
                }
                catch
                {
                    await exchange.DiscardCredentialAsync(triple).ConfigureAwait(false);
                    throw;
                }
                if (replaced != null)
                    await exchange.DiscardCredentialAsync(TripleFor(replaced.Issuer, replaced.ClientId, replaced.CredentialId)).ConfigureAwait(false);
                if (existingMaster != null)
                {
                    exchange.ClearTripleCache(TripleFor(existingMaster.Issuer, existingMaster.ClientId, existingMaster.CredentialId));
                    if (existingMaster != replaced)
                        InvalidateManuscriptTypesetConsentsByAccount(triple.Issuer, triple.ClientId);
                }

                pending.Phase = "completed";
                pending.ErrorCode = null;
                OnAccountStateChanged?.Invoke(declaredSlot.Issuer, declaredSlot.ClientId);
            }
            catch (HostError err)
            {
                pending.Phase = "failed";
                pending.ErrorCode = err.Code;
            }
            catch (OperationCanceledException)
            {
                pending.Phase = "cancelled";
                pending.ErrorCode = "ACCOUNT_LOGIN_CANCELLED";
            }
            catch
            {
                pending.Phase = "failed";
                pending.ErrorCode = "ACCOUNT_LOGIN_FAILED";
            }
            finally
            {
                var remaining = pending.Listener;
                pending.Listener = null;
                if (remaining != null)
                {
                    try { await remaining.DisposeAsync().ConfigureAwait(false); }
                    catch { }
                }
                loginCts.Dispose();
            }
        });

        return new AccountLoginStartResponse(loginId, "pending", ReusedSession: hasMaster, BrowserOpened: true);
    }

    /// <summary>R-112, D-144 Q5. Starts an RFC 8628 device authorization flow for the built-in GitHub provider.</summary>
    private async Task<AccountLoginStartResponse> StartGitHubDeviceFlowAsync(
        WellKnownAccountProvider provider,
        AccountTargetRequest input,
        string appIdentity,
        string fp,
        NormalizedAccountSlot declaredSlot,
        PersistedAccountMaster? existingMaster,
        bool hasMaster,
        CancellationToken cancellationToken)
    {
        var isProdGitHub = WellKnownAccountProviders.IsBuiltInIssuer(declaredSlot.Issuer);
        var devMapped = isProdGitHub && ResolveDevTransportOrigin(WellKnownAccountProviders.GitHubIssuer) != null;
        if (isProdGitHub && !devMapped)
        {
            if (string.IsNullOrWhiteSpace(OfficialGitHubClientId) ||
                string.Equals(declaredSlot.ClientId, WellKnownAccountProviders.UnconfiguredClientIdPlaceholder, StringComparison.Ordinal))
                throw new HostError("GITHUB_APP_UNCONFIGURED", 503);
            // R-112: one client id for the whole life of the login. Asking with one id and polling or refreshing
            // with another would leave a credential that can never be renewed.
            if (!string.Equals(declaredSlot.ClientId, OfficialGitHubClientId, StringComparison.Ordinal))
                throw new HostError("ACCOUNT_PROVIDER_APP_FORBIDDEN", 403);
        }

        var exchange = TokenExchange();
        var device = await exchange.StartDeviceAuthorizationAsync(provider, declaredSlot.ClientId, cancellationToken)
            .ConfigureAwait(false);

        var now = NetworkClock.GetUtcNow();
        var expiresAt = now.AddSeconds(device.ExpiresInSec);
        var triple = TripleFor(declaredSlot.Issuer, declaredSlot.ClientId, Guid.NewGuid().ToString("N"));
        var loginId = Guid.NewGuid().ToString("N");
        var loginCts = new CancellationTokenSource();
        var pending = new PendingAccountLogin(loginId, declaredSlot.Issuer, declaredSlot.ClientId,
            input.AppKey, declaredSlot.Id, reusedSession: hasMaster, loginCts, authFlow: "github_device_code")
        {
            DeviceCode = device.DeviceCode,
            UserCode = device.UserCode,
            VerificationUri = device.VerificationUri,
            ExpiresAt = expiresAt.ToString("O"),
            IntervalSec = device.IntervalSec,
            SlowedDown = false,
            CreatedAt = now
        };
        PruneFinishedLogins();
        pendingLogins[loginId] = pending;

        // R-112: never hijack window focus by launching the OS browser before the trusted UI shows the
        // 8-character user_code. The user reads or copies user_code first and explicitly opens the
        // host-validated verification_uri via POST /api/accounts/login/{loginId}/open-browser.
        const bool browserOpened = false;

        var unionAudiences = (hasMaster ? existingMaster!.ApprovedAudiences : [])
            .Concat([declaredSlot.Audience])
            .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var unionScopes = (hasMaster ? existingMaster!.ApprovedScopes : [])
            .Concat(declaredSlot.Scopes)
            .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        var timeoutSpan = AccountDeviceFlowTimeoutOverride is { } ov && ov < TimeSpan.FromSeconds(device.ExpiresInSec)
            ? ov
            : TimeSpan.FromSeconds(device.ExpiresInSec);
        var deadline = now + timeoutSpan;

        pending.BackgroundTask = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var remaining = deadline - NetworkClock.GetUtcNow();
                    if (remaining <= TimeSpan.Zero)
                    {
                        pending.Phase = "timeout";
                        pending.ErrorCode = "ACCOUNT_LOGIN_TIMEOUT";
                        return;
                    }
                    var wait = AccountDeviceFlowPollIntervalOverride ?? TimeSpan.FromSeconds(pending.IntervalSec ?? 5);
                    if (wait > remaining) wait = remaining;
                    await Task.Delay(wait, loginCts.Token).ConfigureAwait(false);

                    if (NetworkClock.GetUtcNow() >= deadline)
                    {
                        pending.Phase = "timeout";
                        pending.ErrorCode = "ACCOUNT_LOGIN_TIMEOUT";
                        return;
                    }

                    var code = pending.DeviceCode;
                    if (string.IsNullOrEmpty(code))
                    {
                        pending.Phase = "cancelled";
                        pending.ErrorCode = "ACCOUNT_LOGIN_CANCELLED";
                        return;
                    }

                    var step = await exchange.PollDeviceTokenOnceAsync(
                        provider, triple, code, declaredSlot.Scopes, loginCts.Token).ConfigureAwait(false);

                    switch (step.Kind)
                    {
                        case DevicePollKind.Pending:
                            continue;
                        case DevicePollKind.SlowDown:
                            pending.IntervalSec = GitHubAppPolicy.NextSlowDownInterval(pending.IntervalSec ?? 5, step.ServerIntervalSec);
                            pending.SlowedDown = true;
                            continue;
                        case DevicePollKind.Cancelled:
                            pending.Phase = "cancelled";
                            pending.ErrorCode = step.ErrorCode ?? "ACCOUNT_LOGIN_CANCELLED";
                            return;
                        case DevicePollKind.TimedOut:
                            pending.Phase = "timeout";
                            pending.ErrorCode = step.ErrorCode ?? "ACCOUNT_LOGIN_TIMEOUT";
                            return;
                        case DevicePollKind.UnverifiedEmail:
                            pending.Phase = "failed";
                            pending.ErrorCode = "ACCOUNT_EMAIL_UNVERIFIED";
                            return;
                        case DevicePollKind.Failed:
                            pending.Phase = "failed";
                            pending.ErrorCode = step.ErrorCode ?? "ACCOUNT_LOGIN_FAILED";
                            return;
                        case DevicePollKind.Completed when step.Outcome is { } outcome:
                            PersistedAccountMaster? replaced;
                            try
                            {
                                loginCts.Token.ThrowIfCancellationRequested();
                                replaced = RecordMasterAndConsent(triple, existingMaster, hasMaster, outcome,
                                    unionAudiences, unionScopes, input.AppKey, appIdentity, fp, declaredSlot);
                            }
                            catch
                            {
                                await exchange.DiscardCredentialAsync(triple).ConfigureAwait(false);
                                throw;
                            }
                            if (replaced != null)
                                await exchange.DiscardCredentialAsync(TripleFor(replaced.Issuer, replaced.ClientId, replaced.CredentialId)).ConfigureAwait(false);
                            if (existingMaster != null)
                            {
                                exchange.ClearTripleCache(TripleFor(existingMaster.Issuer, existingMaster.ClientId, existingMaster.CredentialId));
                                if (existingMaster != replaced)
                                    InvalidateManuscriptTypesetConsentsByAccount(triple.Issuer, triple.ClientId);
                            }
                            pending.Phase = "completed";
                            pending.ErrorCode = null;
                            OnAccountStateChanged?.Invoke(declaredSlot.Issuer, declaredSlot.ClientId);
                            return;
                    }
                }
            }
            catch (HostError err)
            {
                pending.Phase = "failed";
                pending.ErrorCode = err.Code;
            }
            catch (OperationCanceledException)
            {
                pending.Phase = "cancelled";
                pending.ErrorCode = "ACCOUNT_LOGIN_CANCELLED";
            }
            catch
            {
                pending.Phase = "failed";
                pending.ErrorCode = "ACCOUNT_LOGIN_FAILED";
            }
            finally
            {
                pending.DeviceCode = null;
                loginCts.Dispose();
            }
        });

        return new AccountLoginStartResponse(
            loginId, "pending", ReusedSession: hasMaster, BrowserOpened: browserOpened,
            AuthFlow: "github_device_code", UserCode: device.UserCode,
            VerificationUri: device.VerificationUri, ExpiresAt: expiresAt.ToString("O"),
            IntervalSec: device.IntervalSec);
    }

    /// <summary>R-112. Trusted UI action "复制验证码并打开 GitHub": opens the already-validated pinned
    /// verification URI in the OS browser without ever accepting a URL from the page.</summary>
    public async Task OpenAccountLoginBrowserAsync(string loginId, CancellationToken cancellationToken = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (string.IsNullOrEmpty(loginId) || !pendingLogins.TryGetValue(loginId, out var pending))
            throw new HostError("BAD_INPUT", 404);
        if (pending.Phase != "pending" || string.IsNullOrEmpty(pending.VerificationUri))
            throw new HostError("BAD_INPUT", 409);
        var provider = ResolveBuiltInProvider(pending.Issuer)
            ?? throw new HostError("ACCOUNT_DISCOVERY_INVALID", 400);
        if (!WellKnownAccountProviders.IsValidVerificationUri(provider, pending.VerificationUri))
            throw new HostError("ACCOUNT_DISCOVERY_INVALID", 400);
        var launcher = AccountBrowserLauncher ?? throw new HostError("UNAVAILABLE", 503);
        await launcher.LaunchAsync(RewriteDevTransportUri(new Uri(pending.VerificationUri)), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>R-112. Trusted UI / onboarding helper: inspects GitHub App installations for the active account.</summary>
    public async Task<GitHubInstallationsView> GetGitHubInstallationsAsync(
        AccountTargetRequest input, CancellationToken cancellationToken = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || !IsKey(input.AppKey) || !AppNetworkPolicy.IsValidDestId(input.SlotId))
            throw new HostError("BAD_INPUT", 400);
        var (_, _, _, _, _, declaredSlot) = ResolveDeclaredAccountSlot(input.AppKey, input.SlotId);
        var provider = ResolveBuiltInProvider(declaredSlot.Issuer)
            ?? throw new HostError("BAD_INPUT", 400);
        PersistedAccountMaster? master;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            master = ActiveMaster(accountLedger, declaredSlot.Issuer, declaredSlot.ClientId);
        }
        if (master == null) throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
        var triple = TripleFor(master.Issuer, master.ClientId, master.CredentialId);
        return await TokenExchange().FetchGitHubInstallationsAsync(provider, triple, cancellationToken)
            .ConfigureAwait(false);
    }

    public AccountLoginStatusView GetAccountLoginStatus(string loginId)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (string.IsNullOrEmpty(loginId) || !pendingLogins.TryGetValue(loginId, out var pending))
            throw new HostError("BAD_INPUT", 404);
        return pending.View();
    }

    public async Task<AccountLoginStatusView> CancelAccountLoginAsync(string loginId)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (string.IsNullOrEmpty(loginId) || !pendingLogins.TryGetValue(loginId, out var pending))
            throw new HostError("BAD_INPUT", 404);
        try { pending.Cts.Cancel(); }
        catch (ObjectDisposedException) { }
        if (pending.BackgroundTask != null)
        {
            try { await pending.BackgroundTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch { }
        }
        return pending.View();
    }

    /// <summary>R-86, D-8. Ends logins whose slot is going away before its consents are cleared; a late callback
    /// would otherwise write the consent back and a reinstall would find it.</summary>
    private async Task CancelPendingLoginsAsync(string appKey, IReadOnlySet<string>? slotIds = null)
    {
        foreach (var pending in pendingLogins.Values.Where(p => p.Phase == "pending" &&
            string.Equals(p.AppKey, appKey, StringComparison.Ordinal) && slotIds?.Contains(p.SlotId) != false).ToArray())
            await CancelAccountLoginAsync(pending.LoginId).ConfigureAwait(false);
    }

    /// <summary>Awaits completion of one pending login flow (internal helper for deterministic tests).</summary>
    internal async Task<AccountLoginStatusView> WaitAccountLoginAsync(string loginId, TimeSpan timeout)
    {
        if (!pendingLogins.TryGetValue(loginId, out var pending))
            throw new HostError("BAD_INPUT", 404);
        if (pending.BackgroundTask != null)
            await pending.BackgroundTask.WaitAsync(timeout).ConfigureAwait(false);
        return pending.View();
    }

    /// <summary>R-86. Trusted UI only. Revokes one app slot's consent and evicts its cached access tokens.
    /// Does NOT affect other apps sharing the same <c>(issuer, clientId)</c> or the master credential.</summary>
    public AccountsStateView RevokeAppAccount(AccountTargetRequest input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input == null || !IsKey(input.AppKey) || !AppNetworkPolicy.IsValidDestId(input.SlotId))
            throw new HostError("BAD_INPUT", 400);
        storage?.Require(StorageWork.Change);

        string? evictedIdentity = null;
        string? affectedIssuer = null;
        string? affectedClientId = null;
        string? affectedSubject = null;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            var existing = accountLedger.Consents.FirstOrDefault(c =>
                ActiveMaster(accountLedger, c.Issuer, c.ClientId) is { } current && Owns(current, c) &&
                string.Equals(c.AppKey, input.AppKey, StringComparison.Ordinal) &&
                string.Equals(c.SlotId, input.SlotId, StringComparison.Ordinal));
            if (existing != null)
            {
                evictedIdentity = existing.AppIdentity;
                affectedIssuer = existing.Issuer;
                affectedClientId = existing.ClientId;
                affectedSubject = ActiveMaster(accountLedger, existing.Issuer, existing.ClientId)?.Subject;
                var nextConsents = accountLedger.Consents
                    .Where(c => !ReferenceEquals(c, existing))
                    .ToArray();
                SaveAccountLedgerLocked(accountLedger with { Consents = nextConsents });
            }
        }
        if (evictedIdentity != null)
        {
            TokenExchange().EvictAppTokens(evictedIdentity, input.SlotId);
            InvalidateManuscriptTypesetConsentsByApp(input.AppKey, input.SlotId);
            if (string.Equals(evictedIdentity.Split('@')[0], WellKnownAccountProviders.OfficialGitHubPackageId, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(affectedSubject))
            {
                EraseGitHubPartitionAsync(affectedIssuer!, affectedClientId!, affectedSubject, CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
            OnAccountStateChanged?.Invoke(affectedIssuer!, affectedClientId!);
        }
        else if (slots.TryGetValue(input.AppKey, out var slot))
        {
            TokenExchange().EvictAppTokens(slot.Label.Identity, input.SlotId);
            InvalidateManuscriptTypesetConsentsByApp(input.AppKey, input.SlotId);
        }
        return AccountsState();
    }

    /// <summary>R-86, D-119. Trusted UI only. Signs out one <c>(profile, issuer, clientId)</c> triple:
    /// clears local master refresh token, ledger master entry, and ALL derived cached access tokens FIRST,
    /// then requests remote revocation. Does NOT affect other <c>clientId</c> on the same <c>issuer</c>.</summary>
    public async Task<AccountSignOutResult> SignOutAccountAsync(
        AccountSignOutRequest input,
        CancellationToken cancellationToken = default)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input == null || !AppNetworkPolicy.IsValidOrigin(input.Issuer) || !AppAccountPolicy.IsValidClientId(input.ClientId))
            throw new HostError("BAD_INPUT", 400);
        storage?.Require(StorageWork.Change);

        PersistedAccountMaster? removed;
        string? githubPartition = null;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            removed = accountLedger.Masters.FirstOrDefault(m => m.InGroup(input.Issuer, input.ClientId) &&
                (input.AccountId == null ? !m.Dormant : m.LocalId == input.AccountId));
            if (removed == null) return new AccountSignOutResult(true, true);
            // R-116, S-121. Closed before the account is gone: a crash between the two must not leave the data readable.
            if (ResolveBuiltInProvider(input.Issuer) != null && !string.IsNullOrEmpty(removed.Subject))
                githubPartition = MarkGitHubPartitionErasing(input.Issuer, input.ClientId, removed.Subject);
            RemoveMasterLocked(removed);
        }
        if (githubPartition != null) ForgetGitHubActionsFor(input.Issuer, input.ClientId, removed.Subject!);
        var triple = TripleFor(input.Issuer, input.ClientId, removed.CredentialId);
        try
        {
            var result = await TokenExchange().RevokeAndClearTripleAsync(triple, CancellationToken.None).ConfigureAwait(false);
            return result;
        }
        finally
        {
            if (githubPartition != null)
            {
                // The account is already signed out. Files that cannot be deleted now stay closed and go at the next start.
                try { await CompleteGitHubPartitionEraseAsync(githubPartition, CancellationToken.None).ConfigureAwait(false); }
                catch { }
            }
            if (!removed.Dormant) InvalidateManuscriptTypesetConsentsByAccount(input.Issuer, input.ClientId);
            OnAccountStateChanged?.Invoke(input.Issuer, input.ClientId);
        }
    }

    /// <summary>R-85. Minimal slot status exposed to an active application page.
    /// Unconsented apps ALWAYS receive <c>(false, null, [])</c> identically whether signed in or not.</summary>
    public AccountStatusView QueryAppAccountStatus(AccountStatusRequest input)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || !IsKey(input.Key) || !AppNetworkPolicy.IsValidDestId(input.Slot))
            throw new HostError("BAD_INPUT", 400);

        var slot = Resolve(input.Key);
        var state = slot.Service.State();
        var lease = CurrentLease(input.Key, slot, state);
        var tokenOk = lease != null && input.Token is { Length: 64 } &&
            CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(lease.Token),
                Encoding.ASCII.GetBytes(input.Token));
        if (lease == null || state.State != "active" || state.Pending != null ||
            lease.Info.Generation != input.Generation || state.Generation != input.Generation)
            throw new HostError("NETWORK_CANCELLED", 409);
        if (!tokenOk) throw new HostError("DENIED", 403);

        var declared = lease.Accounts.FirstOrDefault(a => string.Equals(a.Id, input.Slot, StringComparison.Ordinal));
        if (declared == null) throw new HostError("ACCOUNT_SLOT_UNDECLARED", 403);

        PersistedAccountConsent? consent;
        PersistedAccountMaster? master;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) return new AccountStatusView(false, null, []);
            consent = FindValidConsentLocked(input.Key, slot.Label.Identity, lease.KeyFingerprint, declared);
            master = consent == null ? null : ActiveMaster(accountLedger, consent.Issuer, consent.ClientId);
        }

        if (consent == null || master == null) return new AccountStatusView(false, null, []);
        var triple = TripleFor(consent.Issuer, consent.ClientId, consent.CredentialId);
        if (!TokenExchange().HasMasterSecret(triple)) return new AccountStatusView(false, null, []);

        var hasProfile = consent.Scopes.Contains("profile", StringComparer.Ordinal);
        return new AccountStatusView(true, hasProfile ? master.DisplayName : null, consent.Scopes);
    }

    /// <summary>R-86, D-119 #4. Called after upgrade/replace commits: drops consents for changed/removed slots
    /// and cleans up + remotely revokes any old <c>(profile, issuer, clientId)</c> no longer declared by any app.</summary>
    internal async Task OnAccountUpgradeCommittedAsync(
        string appKey,
        string appIdentity,
        IReadOnlyList<NormalizedAccountSlot> previousAccounts,
        IReadOnlyList<NormalizedAccountSlot> nextAccounts)
    {
        if (previousAccounts.Count == 0) return;

        var droppedOrChangedSlots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prev in previousAccounts)
        {
            var next = nextAccounts.FirstOrDefault(a => string.Equals(a.Id, prev.Id, StringComparison.Ordinal));
            if (next == null || !AppAccountPolicy.AccountCoveredBy(prev, next))
                droppedOrChangedSlots.Add(prev.Id);
        }

        if (droppedOrChangedSlots.Count > 0)
        {
            await CancelPendingLoginsAsync(appKey, droppedOrChangedSlots).ConfigureAwait(false);
            lock (accountLedgerGate)
            {
                if (accountsReadable)
                {
                    var remaining = accountLedger.Consents
                        .Where(c => !(string.Equals(c.AppKey, appKey, StringComparison.Ordinal) &&
                                      droppedOrChangedSlots.Contains(c.SlotId)))
                        .ToArray();
                    if (remaining.Length != accountLedger.Consents.Length)
                        SaveAccountLedgerLocked(accountLedger with { Consents = remaining });
                }
            }
            foreach (var slotId in droppedOrChangedSlots)
            {
                TokenExchange().EvictAppTokens(appIdentity, slotId);
                InvalidateManuscriptTypesetConsentsByApp(appKey, slotId);
            }
        }

        await CleanupOrphanedTriplesAsync(previousAccounts).ConfigureAwait(false);
    }

    /// <summary>R-86, D-8, D-118, D-119. Called after uninstall commits: clears ALL consents and cached access tokens
    /// for this app (reinstall never restores consent), and if no remaining app declares an <c>(issuer, clientId)</c>,
    /// deletes that triple's master credential and requests remote revocation.</summary>
    internal async Task OnAccountAppUninstalledAsync(
        string appKey,
        string appIdentity,
        IReadOnlyList<NormalizedAccountSlot> previousAccounts)
    {
        await CancelPendingLoginsAsync(appKey).ConfigureAwait(false);
        lock (accountLedgerGate) signedOutSlots.RemoveWhere(s => s.Key == appKey);
        lock (accountLedgerGate)
        {
            if (accountsReadable)
            {
                var remaining = accountLedger.Consents
                    .Where(c => !string.Equals(c.AppKey, appKey, StringComparison.Ordinal))
                    .ToArray();
                if (remaining.Length != accountLedger.Consents.Length)
                    SaveAccountLedgerLocked(accountLedger with { Consents = remaining });
            }
        }
        TokenExchange().EvictAppTokens(appIdentity);
        InvalidateManuscriptTypesetConsentsByApp(appKey);

        if (previousAccounts.Count > 0)
            await CleanupOrphanedTriplesAsync(previousAccounts).ConfigureAwait(false);
    }

    /// <summary>R-86. Clears consents and cached access tokens for an application whose publisher key rotated,
    /// without affecting any other application sharing the same <c>(issuer, clientId)</c>.</summary>
    public void RevokeAppConsentsForKeyRotation(string appKey, string appIdentity)
    {
        lock (accountLedgerGate)
        {
            if (accountsReadable)
            {
                var remaining = accountLedger.Consents
                    .Where(c => !string.Equals(c.AppKey, appKey, StringComparison.Ordinal))
                    .ToArray();
                if (remaining.Length != accountLedger.Consents.Length)
                    SaveAccountLedgerLocked(accountLedger with { Consents = remaining });
            }
        }
        TokenExchange().EvictAppTokens(appIdentity);
        InvalidateManuscriptTypesetConsentsByApp(appKey);
    }

    private bool IsAdmittedBundledIdentity(string identity) =>
        extensions?.Included.Any(p => Admitted(p)?.Owner is { } owner &&
            string.Equals(owner, identity, StringComparison.Ordinal)) == true;

    /// <summary>R-45. To its owner, a bundled application with a rotated development signing key is the same
    /// application. Carries over active account consents (including dormant saved accounts, S-81) from an active
    /// retired development predecessor to the currently bundled active installation when every declared slot
    /// permission is equal or narrower (R-82), and atomically prunes the retired predecessor's stale consents.
    /// Never applies to file-installed packages, disabled/uninstalled/repair/revoked predecessors, or widened slots.</summary>
    private void CarryOverBundledAccountConsents()
    {
        if (unavailable || extensions == null || storage?.Snapshot.AdmissionPaused == true) return;
        if (!PrivateDirectory(directory)) return;

        // Fast path: skip slot inspection entirely when no consent in the ledger belongs to a retired bundled key.
        lock (accountLedgerGate)
        {
            if (!accountsReadable || !accountLedger.Consents.Any(c => extensions.Retired(c.AppIdentity)))
                return;
        }

        // Snapshot active, admitted bundled applications outside accountLedgerGate to preserve lock ordering.
        var activeBundled = new List<(string AppKey, string AppIdentity, string Fingerprint, NormalizedAccountSlot[] Slots)>();
        foreach (var pair in slots.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            try
            {
                var slot = pair.Value;
                var identity = slot.Label.Identity;
                if (!IsAdmittedBundledIdentity(identity)) continue;
                var state = slot.Service.Describe(out var meta);
                if (state.State != "active" || state.Pending != null || meta == null) continue;
                var fp = state.Fingerprint ?? "";
                if (fp.Length != 64) continue;
                var norm = AppAccountPolicy.NormalizeAll(meta.Network, meta.Accounts);
                activeBundled.Add((pair.Key, identity, fp, norm));
            }
            catch (Exception ex) when (BadFile(ex) || ex is HostError) { }
        }

        if (activeBundled.Count == 0) return;

        var changedGroups = new HashSet<(string Issuer, string ClientId)>();
        lock (accountLedgerGate)
        {
            if (!accountsReadable || accountLedger.Consents.Length == 0) return;

            var consents = accountLedger.Consents;
            var toRemove = new HashSet<PersistedAccountConsent>(ReferenceEqualityComparer.Instance);
            var toAdd = new List<PersistedAccountConsent>();

            foreach (var target in activeBundled)
            {
                var retiredForPkg = consents
                    .Where(c => !string.Equals(c.AppKey, target.AppKey, StringComparison.Ordinal) &&
                                SamePackage(c.AppIdentity, target.AppIdentity) &&
                                extensions.Retired(c.AppIdentity))
                    .ToList();

                if (retiredForPkg.Count == 0) continue;

                // Once the new bundled key is active, every retired predecessor consent for this package is obsolete;
                // prune atomically so stale entries never linger or silently resurrect after a future revoke.
                foreach (var old in retiredForPkg) toRemove.Add(old);

                // D-8, R-44, R-45: if any retired predecessor of this package was stopped/uninstalled/repair,
                // never carry over account consents (mirrors Plan()'s auto-install guard).
                if (retired.Values.Any(r =>
                        SamePackage(r.Label.Identity, target.AppIdentity) &&
                        !string.Equals(r.Node.State, "active", StringComparison.Ordinal)))
                    continue;

                var activeRetired = retiredForPkg
                    .Where(c => string.Equals(c.AppKey, Key(c.AppIdentity), StringComparison.Ordinal) &&
                                c.AppIdentity.EndsWith("@" + c.AppKeyFingerprint, StringComparison.Ordinal) &&
                                retired.TryGetValue(c.AppKey, out var pred) &&
                                string.Equals(pred.Label.Identity, c.AppIdentity, StringComparison.Ordinal) &&
                                string.Equals(pred.Node.State, "active", StringComparison.Ordinal))
                    .ToList();

                if (activeRetired.Count == 0 || target.Slots.Length == 0) continue;

                foreach (var slot in target.Slots)
                {
                    foreach (var master in accountLedger.Masters.Where(m => m.InGroup(slot.Issuer, slot.ClientId)))
                    {
                        var alreadyExists = consents.Any(c => Owns(master, c) &&
                                string.Equals(c.AppKey, target.AppKey, StringComparison.Ordinal) &&
                                string.Equals(c.SlotId, slot.Id, StringComparison.Ordinal)) ||
                            toAdd.Any(c => Owns(master, c) &&
                                string.Equals(c.AppKey, target.AppKey, StringComparison.Ordinal) &&
                                string.Equals(c.SlotId, slot.Id, StringComparison.Ordinal));
                        if (alreadyExists) continue;

                        // R-82 zero-widening invariant: reuse canonical AppAccountPolicy.AccountCoveredBy.
                        var source = activeRetired
                            .Where(c => Owns(master, c) &&
                                AppAccountPolicy.AccountCoveredBy(
                                    new NormalizedAccountSlot(
                                        c.SlotId, c.Issuer, c.ClientId, c.DestinationId, c.Audience,
                                        c.Scopes, c.Paths, c.Methods),
                                    slot))
                            .OrderBy(c => c.GrantedAt, StringComparer.Ordinal)
                            .LastOrDefault();

                        if (source == null) continue;

                        toAdd.Add(new PersistedAccountConsent(
                            target.AppKey,
                            target.AppIdentity,
                            target.Fingerprint,
                            slot.Id,
                            slot.Issuer,
                            slot.ClientId,
                            slot.Destination,
                            slot.Audience,
                            slot.Scopes,
                            slot.Paths,
                            slot.Methods,
                            source.GrantedAt,
                            source.CredentialId));
                        changedGroups.Add((slot.Issuer, slot.ClientId));
                    }
                }
            }

            if (toRemove.Count == 0 && toAdd.Count == 0) return;

            var nextConsents = consents.Where(c => !toRemove.Contains(c)).Concat(toAdd).ToArray();
            try
            {
                SaveAccountLedgerLocked(accountLedger with { Consents = nextConsents });
            }
            catch (Exception ex) when (BadFile(ex) || ex is HostError)
            {
                // Never block startup or bundled install on a transient storage error; next Start/Resume retries.
                return;
            }
        }

        foreach (var (issuer, clientId) in changedGroups)
            OnAccountStateChanged?.Invoke(issuer, clientId);
    }

    private async Task CleanupOrphanedTriplesAsync(IReadOnlyList<NormalizedAccountSlot> candidateRemoved)
    {
        var stillDeclared = CollectAllDeclaredTriples();
        var orphaned = candidateRemoved
            .Select(a => (a.Issuer, a.ClientId))
            .Distinct()
            .Where(pair => !stillDeclared.Contains(pair))
            .ToArray();

        foreach (var (issuer, clientId) in orphaned)
        {
            PersistedAccountMaster[] removed;
            lock (accountLedgerGate)
            {
                if (!accountsReadable) continue;
                removed = accountLedger.Masters.Where(m => m.InGroup(issuer, clientId)).ToArray();
                foreach (var m in removed) RemoveMasterLocked(m);
            }
            foreach (var m in removed)
                await TokenExchange().RevokeAndClearTripleAsync(TripleFor(issuer, clientId, m.CredentialId), CancellationToken.None)
                    .ConfigureAwait(false);
            OnAccountStateChanged?.Invoke(issuer, clientId);
        }
    }

    private HashSet<(string Issuer, string ClientId)> CollectAllDeclaredTriples()
    {
        var result = new HashSet<(string Issuer, string ClientId)>();
        foreach (var pair in slots)
        {
            try
            {
                var s = pair.Value.Service.State();
                if (s.State is "removed" or "fresh" or "diagnostics") continue;
                foreach (var acc in pair.Value.Service.ActiveAccounts())
                    result.Add((acc.Issuer, acc.ClientId));
            }
            catch { }
        }
        return result;
    }

    // ---- Internal helpers used by AppNetworkCenter for blind injection ----

    internal (AccountTriple Triple, PersistedAccountConsent Consent) RequireAuthenticatedSlot(
        string appKey,
        string appIdentity,
        string keyFingerprint,
        IReadOnlyList<NormalizedAccountSlot> declaredAccounts,
        string slotId,
        NetworkDestination dest,
        string rawPath,
        string method)
    {
        var declared = declaredAccounts.FirstOrDefault(a => string.Equals(a.Id, slotId, StringComparison.Ordinal))
            ?? throw new HostError("ACCOUNT_SLOT_UNDECLARED", 403);
        if (!string.Equals(declared.Destination, dest.Id, StringComparison.Ordinal) ||
            !string.Equals(declared.Audience, dest.Origin, StringComparison.Ordinal))
            throw new HostError("ACCOUNT_AUDIENCE_MISMATCH", 403);

        // Enforce slot-level path/method subset BEFORE checking consent/token so read-only apps are rejected immediately!
        if (!AppNetworkPolicy.IsValidPath(AppNetworkPolicy.MaxRequestPathLength, rawPath) ||
            !declared.Paths.Any(pref => AppNetworkPolicy.PathCovers(pref, rawPath)))
            throw new HostError("NETWORK_PATH_REFUSED", 403);
        if (!declared.Methods.Contains(method, StringComparer.Ordinal))
            throw new HostError("NETWORK_METHOD_REFUSED", 403);

        PersistedAccountConsent? consent;
        PersistedAccountMaster? master;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            consent = FindValidConsentLocked(appKey, appIdentity, keyFingerprint, declared);
            if (consent == null && signedOutSlots.Contains((appKey, slotId, keyFingerprint, declared.Issuer, declared.ClientId)))
                throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
            master = consent == null ? null : ActiveMaster(accountLedger, consent.Issuer, consent.ClientId);
        }

        if (consent == null)
            throw new HostError("ACCOUNT_CONSENT_REQUIRED", 403);

        // Re-verify path/method against the exact consented allowlist.
        if (!consent.Paths.Any(pref => AppNetworkPolicy.PathCovers(pref, rawPath)))
            throw new HostError("NETWORK_PATH_REFUSED", 403);
        if (!consent.Methods.Contains(method, StringComparer.Ordinal))
            throw new HostError("NETWORK_METHOD_REFUSED", 403);

        var triple = TripleFor(consent.Issuer, consent.ClientId, consent.CredentialId);
        if (master == null || !TokenExchange().HasMasterSecret(triple))
            throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);

        return (triple, consent);
    }

    internal void HandleTripleSignedOutFromInvalidGrant(AccountTriple triple)
    {
        PersistedAccountMaster? removed;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) return;
            removed = accountLedger.Masters.FirstOrDefault(m => m.InGroup(triple.Issuer, triple.ClientId) &&
                m.CredentialId == triple.CredentialId);
            if (removed == null) return;
            RemoveMasterLocked(removed);
        }
        if (!removed.Dormant) InvalidateManuscriptTypesetConsentsByAccount(triple.Issuer, triple.ClientId);
        OnAccountStateChanged?.Invoke(triple.Issuer, triple.ClientId);
    }

    private void RemoveMasterLocked(PersistedAccountMaster removed)
    {
        var prior = accountLedger.Consents.Where(c => Owns(removed, c)).ToArray();
        SaveAccountLedgerLocked(accountLedger with
        {
            Masters = accountLedger.Masters.Where(m => m != removed).ToArray(),
            Consents = accountLedger.Consents.Where(c => !Owns(removed, c)).ToArray()
        });
        if (!removed.Dormant)
            foreach (var c in prior) signedOutSlots.Add((c.AppKey, c.SlotId, c.AppKeyFingerprint, c.Issuer, c.ClientId));
    }

    // R-84, S-81. A saved login is only a candidate. Refresh it against the issuer before changing
    // the active account; a transient failure leaves the previous selection and its grants intact.
    private async Task SelectSavedAccountAsync(NormalizedAccountSlot slot, string id,
        PersistedAccountMaster? previous, CancellationToken cancellationToken)
    {
        PersistedAccountMaster selected;
        PersistedAccountConsent? grant;
        lock (accountLedgerGate)
        {
            selected = accountLedger.Masters.FirstOrDefault(m => m.InGroup(slot.Issuer, slot.ClientId) && m.LocalId == id)
                ?? throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
            if (!selected.Dormant) return;
            grant = accountLedger.Consents.FirstOrDefault(c => Owns(selected, c));
        }
        // Refresh only a single previously granted resource and its scopes, never combine scopes
        // from several services into one request. If no local grant remains, use only the master.
        var audience = grant?.Audience ?? selected.ApprovedAudiences.FirstOrDefault()
            ?? throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
        var triple = TripleFor(selected.Issuer, selected.ClientId, selected.CredentialId);
        var exchange = TokenExchange();
        var isBuiltInGitHub = ResolveBuiltInProvider(selected.Issuer)?.Flow == AccountAuthFlow.GitHubDeviceCode;
        var check = await exchange.AcquireAccessTokenAsync(triple, "", "", audience, grant?.Scopes ?? selected.ApprovedScopes,
            forceRefresh: true, cancellationToken).ConfigureAwait(false);
        // R-113: Built-in GitHub shares a single ghu_ across account switch and subsequent API requests;
        // do not discard the freshly rotated ghu_ for the newly selected GitHub account.
        if (!isBuiltInGitHub) exchange.ClearTripleCache(triple);
        if (check.SignedOutTriple)
        {
            HandleTripleSignedOutFromInvalidGrant(triple);
            throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
        }
        cancellationToken.ThrowIfCancellationRequested();
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            var current = ActiveMaster(accountLedger, slot.Issuer, slot.ClientId);
            if (!ReferenceEquals(current, previous) || !accountLedger.Masters.Any(m => ReferenceEquals(m, selected)))
                throw new HostError("NETWORK_CANCELLED", 409);
            var group = accountLedger.Masters.Where(m => m.InGroup(slot.Issuer, slot.ClientId));
            var choice = AppAccountPolicy.SelectedAccount(current?.LocalId ?? "", id, group.Select(m => m.LocalId),
                check.AccessToken != null);
            if (choice != selected.LocalId) throw new HostError(check.ErrorCode ?? "ACCOUNT_SIGNIN_REQUIRED", 409);
            SaveAccountLedgerLocked(accountLedger with
            {
                Masters = accountLedger.Masters.Select(m => m.InGroup(slot.Issuer, slot.ClientId)
                    ? m with { Dormant = m.LocalId != choice } : m).ToArray(),
                Consents = accountLedger.Consents.Select(c => Owns(selected, c) ? c with { } : c).ToArray()
            });
        }
        if (previous != null) exchange.ClearTripleCache(TripleFor(previous.Issuer, previous.ClientId, previous.CredentialId));
        InvalidateManuscriptTypesetConsentsByAccount(slot.Issuer, slot.ClientId);
        OnAccountStateChanged?.Invoke(slot.Issuer, slot.ClientId);
    }

    private void RecordAppConsent(string appKey, string appIdentity, string keyFp, NormalizedAccountSlot slot,
        PersistedAccountMaster expected)
    {
        var now = NetworkClock.GetUtcNow().ToString("O");
        var entry = new PersistedAccountConsent(
            appKey, appIdentity, keyFp, slot.Id, slot.Issuer, slot.ClientId,
            slot.Destination, slot.Audience, slot.Scopes, slot.Paths, slot.Methods, now, expected.CredentialId);
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            if (!ReferenceEquals(ActiveMaster(accountLedger, slot.Issuer, slot.ClientId), expected))
                throw new HostError("NETWORK_CANCELLED", 409);
            var rest = accountLedger.Consents.Where(c => !(Owns(expected, c) && c.AppKey == appKey && c.SlotId == slot.Id));
            SaveAccountLedgerLocked(accountLedger with { Consents = [.. rest, entry] });
        }
    }

    private PersistedAccountMaster? RecordMasterAndConsent(AccountTriple triple, PersistedAccountMaster? expected,
        bool incremental, CodeExchangeOutcome outcome, string[] requestedAudiences, string[] requestedScopes,
        string appKey, string appIdentity, string keyFp, NormalizedAccountSlot slot)
    {
        var now = NetworkClock.GetUtcNow().ToString("O");
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            var previous = ActiveMaster(accountLedger, triple.Issuer, triple.ClientId);
            if (!ReferenceEquals(previous, expected)) throw new HostError("NETWORK_CANCELLED", 409);
            if (incremental && (previous == null || previous.Subject != outcome.Subject))
                throw new HostError("ACCOUNT_LOGIN_FAILED", 409);
            var same = incremental ? previous : accountLedger.Masters.FirstOrDefault(m =>
                m.InGroup(triple.Issuer, triple.ClientId) && outcome.Subject is { Length: > 0 } && m.Subject == outcome.Subject);
            var next = new PersistedAccountMaster(triple.Issuer, triple.ClientId, outcome.Subject,
                outcome.DisplayName ?? same?.DisplayName, requestedAudiences, requestedScopes, same?.SignedInAt ?? now,
                triple.CredentialId);
            var masters = accountLedger.Masters.Where(m => m != same)
                .Select(m => m == previous ? m with { Dormant = true } : m);
            var consent = new PersistedAccountConsent(appKey, appIdentity, keyFp, slot.Id, slot.Issuer, slot.ClientId,
                slot.Destination, slot.Audience, slot.Scopes, slot.Paths, slot.Methods, now, next.CredentialId);
            // A login without an identity must never inherit an unrelated user's grants.
            var rest = accountLedger.Consents
                .Where(c => same == null || !Owns(same, c) || (incremental && (c.AppKey != appKey || c.SlotId != slot.Id)))
                .Select(c => same != null && Owns(same, c) ? c with { CredentialId = next.CredentialId } : c);
            SaveAccountLedgerLocked(accountLedger with { Masters = [.. masters, next], Consents = [.. rest, consent] });
            return same;
        }
    }

    private PersistedAccountConsent? FindValidConsentLocked(
        string appKey, string appIdentity, string keyFp, NormalizedAccountSlot declared)
    {
        var master = ActiveMaster(accountLedger, declared.Issuer, declared.ClientId);
        if (master == null) return null;
        return accountLedger.Consents.FirstOrDefault(c => Owns(master, c) &&
            string.Equals(c.AppKey, appKey, StringComparison.Ordinal) &&
            string.Equals(c.AppIdentity, appIdentity, StringComparison.Ordinal) &&
            string.Equals(c.AppKeyFingerprint, keyFp, StringComparison.Ordinal) &&
            string.Equals(c.SlotId, declared.Id, StringComparison.Ordinal) &&
            string.Equals(c.Issuer, declared.Issuer, StringComparison.Ordinal) &&
            string.Equals(c.ClientId, declared.ClientId, StringComparison.Ordinal) &&
            string.Equals(c.DestinationId, declared.Destination, StringComparison.Ordinal) &&
            string.Equals(c.Audience, declared.Audience, StringComparison.Ordinal) &&
            declared.Scopes.All(sc => c.Scopes.Contains(sc, StringComparer.Ordinal)) &&
            declared.Paths.All(np => c.Paths.Any(op => AppNetworkPolicy.PathCovers(op, np))) &&
            declared.Methods.All(m => c.Methods.Contains(m, StringComparer.Ordinal)));
    }

    private (string AppId, string AppName, string Publisher, string Fingerprint, Signer Signer, NormalizedAccountSlot Slot)
        ResolveDeclaredAccountSlot(string appKey, string slotId)
    {
        var slot = Resolve(appKey);
        var state = slot.Service.Describe(out var meta);
        if (state.State is "removed" or "fresh" or "diagnostics" || meta == null)
            throw new HostError("NO_APP", 404);
        var norm = AppAccountPolicy.NormalizeAll(meta.Network, meta.Accounts);
        var found = norm.FirstOrDefault(a => string.Equals(a.Id, slotId, StringComparison.Ordinal))
            ?? throw new HostError("ACCOUNT_SLOT_UNDECLARED", 404);
        var signer = Included(slot.Label.Identity) != null ? Signer.Bundled : Signer.Local;
        return (slot.Label.Identity.Split('@')[0], meta.Name, state.Publisher ?? VerifiedPackage.LocalPublisher,
            state.Fingerprint ?? "", signer, found);
    }

    private async Task DisposeAccountsAsync()
    {
        foreach (var pending in pendingLogins.Values)
        {
            try { pending.Cts.Cancel(); }
            catch (ObjectDisposedException) { }
            if (pending.BackgroundTask != null)
            {
                try { await pending.BackgroundTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch { }
            }
            var listener = pending.Listener;
            pending.Listener = null;
            if (listener != null)
            {
                try { await listener.DisposeAsync().ConfigureAwait(false); }
                catch { }
            }
        }
        pendingLogins.Clear();
        tokenExchangeClient?.ClearAllInMemoryCaches();
    }

    private void PruneFinishedLogins()
    {
        var finished = pendingLogins.Values
            .Where(p => p.Phase != "pending")
            .OrderBy(p => p.CreatedAt)
            .ToArray();
        if (finished.Length <= MaxFinishedLoginEntries) return;
        foreach (var old in finished.Take(finished.Length - MaxFinishedLoginEntries))
            pendingLogins.TryRemove(old.LoginId, out _);
    }

    private static string RandomBase64Url(int byteCount) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteCount))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string ComputePkceS256Challenge(string codeVerifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static Uri BuildAuthorizeUri(
        string authorizationEndpoint,
        string clientId,
        string redirectUri,
        string state,
        string codeChallenge,
        string[] scopes,
        string[] resources,
        bool isIncremental)
    {
        var parts = new List<string>
        {
            "response_type=code",
            "client_id=" + Uri.EscapeDataString(clientId),
            "redirect_uri=" + Uri.EscapeDataString(redirectUri),
            "state=" + Uri.EscapeDataString(state),
            "code_challenge=" + Uri.EscapeDataString(codeChallenge),
            "code_challenge_method=S256",
            // The slot scopes alone get no refresh token and no account identity from an OpenID provider:
            // `offline_access` asks for the former, `openid` for the latter. Neither is an application permission.
            "scope=" + Uri.EscapeDataString(string.Join(' ', ProtocolScopes.Union(scopes, StringComparer.Ordinal))),
        };
        foreach (var res in resources)
            parts.Add("resource=" + Uri.EscapeDataString(res));
        parts.Add(isIncremental ? "prompt=consent" : "prompt=select_account");
        var sep = authorizationEndpoint.Contains('?') ? '&' : '?';
        return new Uri(authorizationEndpoint + sep + string.Join('&', parts));
    }
}
