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
    private AccountLedgerRecord accountLedger = AccountLedgerRecord.Empty;
    private TokenExchangeClient? tokenExchangeClient;
    private readonly Lock tokenExchangeInitGate = new();

    private sealed class PendingAccountLogin(
        string loginId, string issuer, string clientId, string appKey, string slotId,
        bool reusedSession, CancellationTokenSource cts)
    {
        internal string LoginId { get; } = loginId;
        internal string Issuer { get; } = issuer;
        internal string ClientId { get; } = clientId;
        internal string AppKey { get; } = appKey;
        internal string SlotId { get; } = slotId;
        internal bool ReusedSession { get; } = reusedSession;
        internal CancellationTokenSource Cts { get; } = cts;
        internal IOAuthLoopbackSession? Listener { get; set; }
        internal string Phase { get; set; } = "pending";
        internal string? ErrorCode { get; set; }
        internal DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
        internal Task? BackgroundTask { get; set; }

        internal AccountLoginStatusView View() =>
            new(LoginId, Phase, Issuer, ClientId, AppKey, SlotId, ReusedSession, ErrorCode);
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

    /// <summary>Notified when a triple signs out or is remotely revoked (<c>invalid_grant</c>) or an app's consent changes.</summary>
    public Action<string, string>? OnAccountStateChanged { get; set; }

    internal string ProfileId => VerifiedPackage.Hash(Encoding.UTF8.GetBytes(Path.GetFullPath(home)));

    private AccountTriple TripleFor(string issuer, string clientId) => new(ProfileId, issuer, clientId);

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
                NetworkTimeout);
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
            var triple = TripleFor(issuer, clientId);
            var master = ledger.Masters.FirstOrDefault(m =>
                string.Equals(m.Issuer, issuer, StringComparison.Ordinal) &&
                string.Equals(m.ClientId, clientId, StringComparison.Ordinal));
            var signedIn = master != null && exchange.HasMasterSecret(triple);
            var approvedAudiences = signedIn ? master!.ApprovedAudiences : [];
            var approvedScopes = signedIn ? master!.ApprovedScopes : [];

            var appGrants = new List<AccountAppGrantView>();
            foreach (var d in declared.Where(x =>
                string.Equals(x.Slot.Issuer, issuer, StringComparison.Ordinal) &&
                string.Equals(x.Slot.ClientId, clientId, StringComparison.Ordinal)))
            {
                var consent = ledger.Consents.FirstOrDefault(c =>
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
                Apps: appGrants.ToArray()));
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
        var triple = TripleFor(declaredSlot.Issuer, declaredSlot.ClientId);

        PersistedAccountMaster? master;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            master = accountLedger.Masters.FirstOrDefault(m =>
                string.Equals(m.Issuer, declaredSlot.Issuer, StringComparison.Ordinal) &&
                string.Equals(m.ClientId, declaredSlot.ClientId, StringComparison.Ordinal));
        }

        var borrowing = master != null && exchange.HasMasterSecret(triple);
        var missingAud = borrowing && master!.ApprovedAudiences.Contains(declaredSlot.Audience, StringComparer.Ordinal)
            ? Array.Empty<string>()
            : [declaredSlot.Audience];
        var missingScopes = borrowing
            ? declaredSlot.Scopes.Where(s => !master!.ApprovedScopes.Contains(s, StringComparer.Ordinal)).ToArray()
            : declaredSlot.Scopes;
        var needsBrowser = !borrowing || missingAud.Length > 0 || missingScopes.Length > 0;

        return new AccountConsentPromptView(
            input.AppKey, appId, appName, publisher, fp, declaredSlot.Id,
            declaredSlot.Issuer, declaredSlot.ClientId, declaredSlot.Destination, declaredSlot.Audience,
            declaredSlot.Scopes, declaredSlot.Paths, declaredSlot.Methods,
            BorrowingExistingLogin: borrowing,
            AccountDisplayName: borrowing ? master!.DisplayName : null,
            AccountSubject: borrowing ? master!.Subject : null,
            NeedsBrowserConsent: needsBrowser,
            MissingAudiences: missingAud,
            MissingScopes: missingScopes);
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
        var triple = TripleFor(declaredSlot.Issuer, declaredSlot.ClientId);
        var exchange = TokenExchange();
        if (!exchange.VaultAvailable) throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);

        var isLoopbackIssuer = AppNetworkPolicy.IsLoopbackOrigin(declaredSlot.Issuer);
        if (isLoopbackIssuer)
        {
            var hostFacts = Facts();
            if (!hostFacts.Mode || signer != Signer.Local || !hostFacts.LoopbackOrigins.Contains(declaredSlot.Issuer))
                throw new HostError("NETWORK_LOOPBACK_NOT_ALLOWED", 403, new[] { declaredSlot.Issuer });
        }

        PersistedAccountMaster? existingMaster;
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            existingMaster = accountLedger.Masters.FirstOrDefault(m =>
                string.Equals(m.Issuer, declaredSlot.Issuer, StringComparison.Ordinal) &&
                string.Equals(m.ClientId, declaredSlot.ClientId, StringComparison.Ordinal));
        }

        var hasMaster = existingMaster != null && exchange.HasMasterSecret(triple);
        var coveredByMaster = hasMaster &&
            existingMaster!.ApprovedAudiences.Contains(declaredSlot.Audience, StringComparer.Ordinal) &&
            declaredSlot.Scopes.All(sc => existingMaster.ApprovedScopes.Contains(sc, StringComparer.Ordinal));

        if (coveredByMaster)
        {
            // Case A: Same (issuer, clientId) already signed in & covers audience + scopes -> local trusted confirmation suffices!
            RecordAppConsent(input.AppKey, appIdentity, fp, declaredSlot);
            OnAccountStateChanged?.Invoke(declaredSlot.Issuer, declaredSlot.ClientId);
            return new AccountLoginStartResponse(null, "completed", ReusedSession: true, BrowserOpened: false);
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

                RecordMasterAndConsent(
                    triple,
                    exchanged.Subject,
                    exchanged.DisplayName,
                    unionAudiences.Concat(exchanged.ApprovedAudiences).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                    unionScopes.Concat(exchanged.ApprovedScopes).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                    input.AppKey, appIdentity, fp, declaredSlot);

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
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            var existing = accountLedger.Consents.FirstOrDefault(c =>
                string.Equals(c.AppKey, input.AppKey, StringComparison.Ordinal) &&
                string.Equals(c.SlotId, input.SlotId, StringComparison.Ordinal));
            if (existing != null)
            {
                evictedIdentity = existing.AppIdentity;
                affectedIssuer = existing.Issuer;
                affectedClientId = existing.ClientId;
                var nextConsents = accountLedger.Consents
                    .Where(c => !(string.Equals(c.AppKey, input.AppKey, StringComparison.Ordinal) &&
                                  string.Equals(c.SlotId, input.SlotId, StringComparison.Ordinal)))
                    .ToArray();
                SaveAccountLedgerLocked(accountLedger with { Consents = nextConsents });
            }
        }
        if (evictedIdentity != null)
        {
            TokenExchange().EvictAppTokens(evictedIdentity, input.SlotId);
            InvalidateManuscriptTypesetConsentsByApp(input.AppKey, input.SlotId);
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

        var triple = TripleFor(input.Issuer, input.ClientId);
        RemoveMasterFromLedger(input.Issuer, input.ClientId);
        AccountSignOutResult result;
        // Credentials go first: a typeset consent file that cannot be saved must not keep them on this device.
        try { result = await TokenExchange().RevokeAndClearTripleAsync(triple, cancellationToken).ConfigureAwait(false); }
        finally { InvalidateManuscriptTypesetConsentsByAccount(input.Issuer, input.ClientId); }
        OnAccountStateChanged?.Invoke(input.Issuer, input.ClientId);
        return result;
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
            master = consent == null ? null : accountLedger.Masters.FirstOrDefault(m =>
                string.Equals(m.Issuer, consent.Issuer, StringComparison.Ordinal) &&
                string.Equals(m.ClientId, consent.ClientId, StringComparison.Ordinal));
        }

        if (consent == null || master == null) return new AccountStatusView(false, null, []);
        var triple = TripleFor(consent.Issuer, consent.ClientId);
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
            RemoveMasterFromLedger(issuer, clientId);
            await TokenExchange().RevokeAndClearTripleAsync(TripleFor(issuer, clientId), CancellationToken.None)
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
            master = consent == null ? null : accountLedger.Masters.FirstOrDefault(m =>
                string.Equals(m.Issuer, consent.Issuer, StringComparison.Ordinal) &&
                string.Equals(m.ClientId, consent.ClientId, StringComparison.Ordinal));
        }

        if (consent == null)
            throw new HostError("ACCOUNT_CONSENT_REQUIRED", 403);

        // Re-verify path/method against the exact consented allowlist.
        if (!consent.Paths.Any(pref => AppNetworkPolicy.PathCovers(pref, rawPath)))
            throw new HostError("NETWORK_PATH_REFUSED", 403);
        if (!consent.Methods.Contains(method, StringComparer.Ordinal))
            throw new HostError("NETWORK_METHOD_REFUSED", 403);

        var triple = TripleFor(consent.Issuer, consent.ClientId);
        if (master == null || !TokenExchange().HasMasterSecret(triple))
            throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);

        return (triple, consent);
    }

    internal void HandleTripleSignedOutFromInvalidGrant(AccountTriple triple)
    {
        RemoveMasterFromLedger(triple.Issuer, triple.ClientId);
        InvalidateManuscriptTypesetConsentsByAccount(triple.Issuer, triple.ClientId);
        OnAccountStateChanged?.Invoke(triple.Issuer, triple.ClientId);
    }

    private void RemoveMasterFromLedger(string issuer, string clientId)
    {
        lock (accountLedgerGate)
        {
            if (!accountsReadable) return;
            var nextMasters = accountLedger.Masters
                .Where(m => !(string.Equals(m.Issuer, issuer, StringComparison.Ordinal) &&
                              string.Equals(m.ClientId, clientId, StringComparison.Ordinal)))
                .ToArray();
            if (nextMasters.Length != accountLedger.Masters.Length)
                SaveAccountLedgerLocked(accountLedger with { Masters = nextMasters });
        }
    }

    private void RecordAppConsent(string appKey, string appIdentity, string keyFp, NormalizedAccountSlot slot)
    {
        var now = NetworkClock.GetUtcNow().ToString("O");
        var entry = new PersistedAccountConsent(
            appKey, appIdentity, keyFp, slot.Id, slot.Issuer, slot.ClientId,
            slot.Destination, slot.Audience, slot.Scopes, slot.Paths, slot.Methods, now);
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            var rest = accountLedger.Consents
                .Where(c => !(string.Equals(c.AppKey, appKey, StringComparison.Ordinal) &&
                              string.Equals(c.SlotId, slot.Id, StringComparison.Ordinal)))
                .ToArray();
            SaveAccountLedgerLocked(accountLedger with { Consents = [.. rest, entry] });
        }
    }

    private void RecordMasterAndConsent(
        AccountTriple triple,
        string? subject,
        string? displayName,
        string[] approvedAudiences,
        string[] approvedScopes,
        string appKey,
        string appIdentity,
        string keyFp,
        NormalizedAccountSlot slot)
    {
        var now = NetworkClock.GetUtcNow().ToString("O");
        lock (accountLedgerGate)
        {
            if (!accountsReadable) throw new HostError("READ_ONLY");
            var prevMaster = accountLedger.Masters.FirstOrDefault(m =>
                string.Equals(m.Issuer, triple.Issuer, StringComparison.Ordinal) &&
                string.Equals(m.ClientId, triple.ClientId, StringComparison.Ordinal));
            var nextMaster = new PersistedAccountMaster(
                triple.Issuer,
                triple.ClientId,
                subject ?? prevMaster?.Subject,
                displayName ?? prevMaster?.DisplayName,
                approvedAudiences,
                approvedScopes,
                prevMaster?.SignedInAt ?? now);
            var restMasters = accountLedger.Masters
                .Where(m => !(string.Equals(m.Issuer, triple.Issuer, StringComparison.Ordinal) &&
                              string.Equals(m.ClientId, triple.ClientId, StringComparison.Ordinal)))
                .ToArray();

            var consent = new PersistedAccountConsent(
                appKey, appIdentity, keyFp, slot.Id, slot.Issuer, slot.ClientId,
                slot.Destination, slot.Audience, slot.Scopes, slot.Paths, slot.Methods, now);
            var restConsents = accountLedger.Consents
                .Where(c => !(string.Equals(c.AppKey, appKey, StringComparison.Ordinal) &&
                              string.Equals(c.SlotId, slot.Id, StringComparison.Ordinal)))
                .ToArray();

            SaveAccountLedgerLocked(accountLedger with
            {
                Masters = [.. restMasters, nextMaster],
                Consents = [.. restConsents, consent]
            });
        }
    }

    private PersistedAccountConsent? FindValidConsentLocked(
        string appKey, string appIdentity, string keyFp, NormalizedAccountSlot declared)
    {
        return accountLedger.Consents.FirstOrDefault(c =>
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
        if (isIncremental)
            parts.Add("prompt=consent");
        var sep = authorizationEndpoint.Contains('?') ? '&' : '?';
        return new Uri(authorizationEndpoint + sep + string.Join('&', parts));
    }
}
