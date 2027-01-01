using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

// M15-11 (#339 Part 2), Host R-94, Shiye R-21 / R-22, Workbench R-65.
// Host-trusted per-manuscript typeset consent ledger & file-based relay orchestration:
// - Shiye worker stays strictly offline (R-39/R-41 never loosened); it writes staged manuscript JSON into its
//   own private directory and returns `(file, digest, bytes, manuscriptDigest)`.
// - Host validates the path strictly inside the worker's private directory (no traversal/outside/symlink/hardlink,
//   bounded size, constant-time SHA-256 verification), reads bytes, deletes the temp file immediately, and sends
//   `GET /open/v1/format` + per-volume `POST /open/v1/works/check` via the app's declared network destination &
//   account slot (`dengxia` + `xnoetic`), preserving blind token injection, echo guard, 401 refresh, and rate limits.
// - Works even when Shiye's window is closed (dispatches directly to Shiye's background worker).
// - Typeset consent is strictly scoped to `(manuscriptId, destination, account)` with scope `typeset_only`,
//   completely independent of model egress and NEVER authorizes publishing.

public sealed record PersistedManuscriptTypesetConsent(
    string AppKey,
    string AppIdentity,
    string AppKeyFingerprint,
    string ManuscriptId,
    string DestinationId,
    string DestinationOrigin,
    string AccountSlotId,
    string Issuer,
    string ClientId,
    string AccountSubject,
    string Scope,
    string GrantedAt);

public sealed record ManuscriptTypesetConsentLedger(
    int Schema,
    long Revision,
    PersistedManuscriptTypesetConsent[] Consents)
{
    internal static readonly ManuscriptTypesetConsentLedger Empty = new(1, 0, []);
}

public sealed record ManuscriptTypesetStatusInput(string ManuscriptId);

public sealed record ManuscriptTypesetConsentInput(
    string ManuscriptId,
    string? DestinationId = null,
    string? AccountSlotId = null);

public sealed record ManuscriptTypesetRunInput(
    string ManuscriptId,
    bool ConfirmConsent = false,
    string? DestinationId = null,
    string? AccountSlotId = null);

public sealed record ManuscriptTypesetStatusView(
    bool Ready,
    string ManuscriptId,
    string ShiyeState,
    string? ShiyeKey,
    string DestinationId,
    string DestinationOrigin,
    string AccountSlotId,
    string Issuer,
    string ClientId,
    bool AccountSignedIn,
    bool AccountSlotConsented,
    bool NeedsBrowserLogin,
    string? AccountDisplayName,
    string? AccountSubject,
    bool ManuscriptConsented,
    string? ConsentGrantedAt,
    string? BlockingCode,
    string? BlockingMessage);

public sealed record ManuscriptTypesetIssue(
    string VolumeId,
    string VolumeTitle,
    string Volume,
    int Line,
    string Code,
    string Message,
    string Fix);

public sealed record ManuscriptTypesetPreview(
    string VolumeId,
    string VolumeTitle,
    string Title,
    string Script,
    int Page,
    int Pages,
    string Html);

public sealed record ManuscriptTypesetResult(
    bool Ok,
    string ManuscriptId,
    string ManuscriptDigest,
    bool Stale,
    string FormatVersion,
    string FormatMarkdown,
    string CheckedAt,
    string DestinationId,
    string DestinationOrigin,
    string? AccountDisplayName,
    ManuscriptTypesetIssue[] Issues,
    ManuscriptTypesetPreview[] Previews);

internal sealed record StagedManuscriptVolume(string Id, string Title, string Markdown, string Digest);

internal sealed record StagedManuscriptPayload(
    string ManuscriptId,
    string ManuscriptDigest,
    string Title,
    string Author,
    StagedManuscriptVolume[] Volumes);

internal sealed record DengxiaWorkCheckRequest(
    string Volume,
    string Title,
    string Markdown,
    bool Original,
    bool NotesInline,
    string Script,
    int Page);

internal sealed record StageManuscriptTypesetInput(string ManuscriptId);

internal sealed record SaveTypesetResultChunkInput(
    string ManuscriptId,
    string Chunk,
    int Offset,
    int Total,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UploadId,
    bool Commit);

internal sealed record PersistedTypesetResultWire(
    bool Ok,
    string ManuscriptDigest,
    string FormatVersion,
    string CheckedAt,
    string DestinationId,
    string DestinationOrigin,
    string? AccountDisplayName,
    ManuscriptTypesetIssue[] Issues,
    ManuscriptTypesetPreview[] Previews);

internal sealed record StagedTypesetFilePointer(
    string File,
    string Digest,
    int Bytes,
    string ManuscriptDigest);

public sealed partial class ApplicationCenter
{
    /// <summary>Host R-100 · #381. Notified when a manuscript typeset check completes (pointer, passed, issueCount).</summary>
    public Action<string, bool, int>? OnManuscriptTypesetOutcome { get; set; }
    public const string DefaultTypesetDestinationId = "dengxia";
    public const string DefaultTypesetAccountSlotId = "xnoetic";
    public const string TypesetFormatPath = "/open/v1/format";
    public const string TypesetCheckPath = "/open/v1/works/check";
    private const string TypesetConsentFile = "manuscript-typeset-consents.json";
    private const string TypesetScopeOnly = "typeset_only";
    private const int TypesetSaveChunkBudget = 40 * 1024;

    private readonly Lock typesetConsentGate = new();
    private bool typesetConsentsReadable = true;
    private ManuscriptTypesetConsentLedger typesetConsents = ManuscriptTypesetConsentLedger.Empty;
    private readonly List<(PersistedManuscriptTypesetConsent Consent, CancellationTokenSource Stop)> typesetFlights = [];

    /// <summary>Dev/test-only canonical-origin -> loopback-origin transport rewrite map.
    /// ALWAYS <see langword="null"/> in production mode (<c>--production</c>); active ONLY when developer mode
    /// is enabled AND the mapped target is an explicit loopback origin in <c>LoopbackOrigins</c>.
    /// All consent bindings, audiences, and ledgers stay keyed to canonical HTTPS origins.</summary>
    internal IReadOnlyDictionary<string, string>? DevOriginMap { get; init; }

    /// <summary>Internal test-only seam to simulate a misbehaving worker returning an outside path,
    /// traversal, symlink, hardlink, or tampered digest during <c>stageManuscriptTypeset</c>.</summary>
    internal Func<string, string, StagedTypesetFilePointer?>? TypesetStageOverride { get; init; }

    /// <summary>Parses <c>LONGE_DEV_ORIGIN_MAP</c> ONLY when <paramref name="productionMode"/> is false.
    /// Production mode ALWAYS returns <see langword="null"/>.</summary>
    public static IReadOnlyDictionary<string, string>? ParseDevOriginMap(bool productionMode, string? raw = null)
    {
        if (productionMode) return null;
        var text = raw ?? Environment.GetEnvironmentVariable("LONGE_DEV_ORIGIN_MAP");
        if (string.IsNullOrWhiteSpace(text)) return null;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = entry.IndexOf('=');
            if (idx <= 0 || idx >= entry.Length - 1) continue;
            var from = entry[..idx].Trim().TrimEnd('/');
            var to = entry[(idx + 1)..].Trim().TrimEnd('/');
            if (AppNetworkPolicy.IsValidOrigin(from) && AppNetworkPolicy.IsLoopbackOrigin(to))
                map[from] = to;
        }
        return map.Count > 0 ? map : null;
    }

    internal string? ResolveDevTransportOrigin(string canonicalOrigin)
    {
        var map = DevOriginMap;
        if (map == null || !map.TryGetValue(canonicalOrigin, out var target)) return null;
        var hostFacts = Facts();
        if (!hostFacts.Mode || !AppNetworkPolicy.IsLoopbackOrigin(target)) return null;
        return hostFacts.LoopbackOrigins.Contains(target, StringComparer.Ordinal) ? target : null;
    }

    internal Uri RewriteDevTransportUri(Uri canonicalUri)
    {
        var canonicalOrigin = $"{canonicalUri.Scheme}://{canonicalUri.Authority}";
        var mapped = ResolveDevTransportOrigin(canonicalOrigin);
        if (mapped == null) return canonicalUri;
        return new Uri(mapped + canonicalUri.PathAndQuery);
    }

    private void LoadManuscriptTypesetConsents()
    {
        var path = Path.Combine(home, TypesetConsentFile);
        if (!File.Exists(path))
        {
            lock (typesetConsentGate)
            {
                typesetConsentsReadable = true;
                typesetConsents = ManuscriptTypesetConsentLedger.Empty;
            }
            return;
        }
        try
        {
            var loaded = DevelopmentProfile.Load<ManuscriptTypesetConsentLedger>(home, TypesetConsentFile, 512 * 1024);
            lock (typesetConsentGate)
            {
                typesetConsentsReadable = loaded.Schema == 1;
                typesetConsents = loaded.Schema == 1 ? loaded : ManuscriptTypesetConsentLedger.Empty;
            }
        }
        catch (Exception ex) when (BadFile(ex) || ex is HostError)
        {
            lock (typesetConsentGate)
            {
                typesetConsentsReadable = false;
                typesetConsents = ManuscriptTypesetConsentLedger.Empty;
            }
        }
    }

    private void SaveTypesetConsentLedgerLocked(ManuscriptTypesetConsentLedger next)
    {
        var bumped = next with { Revision = next.Revision + 1 };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(bumped, CoreJsonContext.Strict.ManuscriptTypesetConsentLedger);
        Action write = () => DevelopmentProfile.Write(home, TypesetConsentFile, bytes);
        if (storage != null) storage.Save(() => { write(); return true; });
        else write();
        typesetConsents = bumped;
        // Host R-94. A consent that is gone stops the check it allowed: no further volume leaves this machine.
        foreach (var flight in typesetFlights)
            if (!bumped.Consents.Any(c => SameTypesetConsent(c, flight.Consent)))
                _ = flight.Stop.CancelAsync();
    }

    private static bool SameTypesetConsent(PersistedManuscriptTypesetConsent a, PersistedManuscriptTypesetConsent b) =>
        a with { GrantedAt = "" } == b with { GrantedAt = "" };

    internal void InvalidateManuscriptTypesetConsentsByApp(string appKey, string? slotId = null)
    {
        InvalidatePendingPublishTicketsByApp(appKey);
        lock (typesetConsentGate)
        {
            if (!typesetConsentsReadable) return;
            var remaining = typesetConsents.Consents
                .Where(c => !(string.Equals(c.AppKey, appKey, StringComparison.Ordinal) &&
                              (slotId == null || string.Equals(c.AccountSlotId, slotId, StringComparison.Ordinal))))
                .ToArray();
            if (remaining.Length != typesetConsents.Consents.Length)
                SaveTypesetConsentLedgerLocked(typesetConsents with { Consents = remaining });
        }
    }

    internal void InvalidateManuscriptTypesetConsentsByAccount(string issuer, string clientId)
    {
        InvalidatePendingPublishTicketsByAccount(issuer, clientId);
        lock (typesetConsentGate)
        {
            if (!typesetConsentsReadable) return;
            var remaining = typesetConsents.Consents
                .Where(c => !(string.Equals(c.Issuer, issuer, StringComparison.Ordinal) &&
                              string.Equals(c.ClientId, clientId, StringComparison.Ordinal)))
                .ToArray();
            if (remaining.Length != typesetConsents.Consents.Length)
                SaveTypesetConsentLedgerLocked(typesetConsents with { Consents = remaining });
        }
    }

    private static bool ValidManuscriptId(string? id) =>
        id is { Length: > 3 and <= 80 } &&
        id.StartsWith("ms_", StringComparison.Ordinal) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private sealed record ResolvedShiyeTypesetTarget(
        string AppKey,
        string AppIdentity,
        string AppName,
        string KeyFingerprint,
        long Generation,
        Slot Slot,
        AppLease Lease,
        NetworkDestination Destination,
        NormalizedAccountSlot AccountSlot,
        bool AccountSignedIn,
        bool AccountSlotConsented,
        bool NeedsBrowserLogin,
        string? AccountDisplayName,
        string? AccountSubject,
        PersistedAccountConsent? AccountConsent,
        PersistedManuscriptTypesetConsent? ManuscriptConsent);

    private ResolvedShiyeTypesetTarget? TryResolveShiyeTypesetTarget(
        string manuscriptId,
        string? destinationId,
        string? accountSlotId,
        out string shiyeState,
        out string? shiyeKey)
    {
        shiyeState = "unavailable";
        shiyeKey = null;
        var shiyeId = BundledShiyeIdentity();
        if (shiyeId == null) return null;
        var resolvedShiyeKey = Key(shiyeId);
        shiyeKey = resolvedShiyeKey;
        if (!slots.TryGetValue(resolvedShiyeKey, out var slot))
        {
            shiyeState = "not_installed";
            return null;
        }
        var state = slot.Service.Describe(out var meta);
        if (state.State is "fresh" or "removed")
        {
            shiyeState = "not_installed";
            return null;
        }
        if (state.State == "disabled")
        {
            shiyeState = "disabled";
            return null;
        }
        var lease = CurrentLease(resolvedShiyeKey, slot, state);
        if (lease == null || state.State != "active" || state.Pending != null)
        {
            shiyeState = "inactive";
            return null;
        }
        shiyeState = "active";

        var destId = string.IsNullOrWhiteSpace(destinationId) ? DefaultTypesetDestinationId : destinationId.Trim();
        var slotId = string.IsNullOrWhiteSpace(accountSlotId) ? DefaultTypesetAccountSlotId : accountSlotId.Trim();

        var dest = lease.Network.FirstOrDefault(d => string.Equals(d.Id, destId, StringComparison.Ordinal));
        var accountSlot = lease.Accounts.FirstOrDefault(a => string.Equals(a.Id, slotId, StringComparison.Ordinal));
        if (dest == null || accountSlot == null)
            return null;

        PersistedAccountConsent? accountConsent;
        PersistedAccountMaster? master;
        lock (accountLedgerGate)
        {
            if (!accountsReadable)
            {
                accountConsent = null;
                master = null;
            }
            else
            {
                accountConsent = FindValidConsentLocked(resolvedShiyeKey, shiyeId, lease.KeyFingerprint, accountSlot);
                master = accountLedger.Masters.FirstOrDefault(m =>
                    string.Equals(m.Issuer, accountSlot.Issuer, StringComparison.Ordinal) &&
                    string.Equals(m.ClientId, accountSlot.ClientId, StringComparison.Ordinal));
            }
        }

        var triple = TripleFor(accountSlot.Issuer, accountSlot.ClientId);
        var hasMaster = master != null && TokenExchange().HasMasterSecret(triple);
        var coveredByMaster = hasMaster &&
            master!.ApprovedAudiences.Contains(accountSlot.Audience, StringComparer.Ordinal) &&
            accountSlot.Scopes.All(sc => master.ApprovedScopes.Contains(sc, StringComparer.Ordinal));
        var accountSubject = hasMaster ? (master!.Subject ?? "") : null;

        PersistedManuscriptTypesetConsent? msConsent = null;
        if (hasMaster && accountConsent != null)
        {
            lock (typesetConsentGate)
            {
                if (typesetConsentsReadable)
                {
                    msConsent = typesetConsents.Consents.FirstOrDefault(c =>
                        string.Equals(c.AppKey, resolvedShiyeKey, StringComparison.Ordinal) &&
                        string.Equals(c.AppIdentity, shiyeId, StringComparison.Ordinal) &&
                        string.Equals(c.AppKeyFingerprint, lease.KeyFingerprint, StringComparison.Ordinal) &&
                        string.Equals(c.ManuscriptId, manuscriptId, StringComparison.Ordinal) &&
                        string.Equals(c.DestinationId, dest.Id, StringComparison.Ordinal) &&
                        string.Equals(c.DestinationOrigin, dest.Origin, StringComparison.Ordinal) &&
                        string.Equals(c.AccountSlotId, accountSlot.Id, StringComparison.Ordinal) &&
                        string.Equals(c.Issuer, accountSlot.Issuer, StringComparison.Ordinal) &&
                        string.Equals(c.ClientId, accountSlot.ClientId, StringComparison.Ordinal) &&
                        string.Equals(c.AccountSubject, accountSubject ?? "", StringComparison.Ordinal) &&
                        string.Equals(c.Scope, TypesetScopeOnly, StringComparison.Ordinal));
                }
            }
        }

        return new ResolvedShiyeTypesetTarget(
            resolvedShiyeKey, shiyeId, meta?.Name ?? slot.Label.Name, lease.KeyFingerprint,
            lease.Info.Generation, slot, lease, dest, accountSlot,
            AccountSignedIn: hasMaster,
            AccountSlotConsented: accountConsent != null,
            NeedsBrowserLogin: !coveredByMaster,
            AccountDisplayName: hasMaster ? master!.DisplayName : null,
            AccountSubject: accountSubject,
            AccountConsent: accountConsent,
            ManuscriptConsent: msConsent);
    }

    private static string BuildAccountBindingKey(string slotId, string issuer, string clientId, string? subject) =>
        $"{slotId}\0{issuer}\0{clientId}\0{subject ?? ""}";

    private static (TypesetConsentRecord? Record, TypesetConsentBinding Target) BuildPolicyConsentPair(
        ResolvedShiyeTypesetTarget target,
        string manuscriptId)
    {
        var expectedDestKey = $"{target.Destination.Id}\0{target.Destination.Origin}";
        var expectedAccountKey = BuildAccountBindingKey(
            target.AccountSlot.Id, target.AccountSlot.Issuer, target.AccountSlot.ClientId, target.AccountSubject);
        var binding = new TypesetConsentBinding(manuscriptId, expectedDestKey, expectedAccountKey);
        if (target.ManuscriptConsent == null) return (null, binding);
        var rec = new TypesetConsentRecord(
            new TypesetConsentBinding(
                target.ManuscriptConsent.ManuscriptId,
                $"{target.ManuscriptConsent.DestinationId}\0{target.ManuscriptConsent.DestinationOrigin}",
                BuildAccountBindingKey(
                    target.ManuscriptConsent.AccountSlotId,
                    target.ManuscriptConsent.Issuer,
                    target.ManuscriptConsent.ClientId,
                    target.ManuscriptConsent.AccountSubject)),
            Revoked: false);
        return (rec, binding);
    }

    /// <summary>Shiye R-21, Host R-94. Read-only status of account login and per-manuscript typeset consent.
    /// Sends ZERO network requests.</summary>
    public ManuscriptTypesetStatusView ManuscriptTypesetStatus(
        string manuscriptId,
        string? destinationId = null,
        string? accountSlotId = null)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (!ValidManuscriptId(manuscriptId)) throw new HostError("BAD_INPUT", 400);

        var target = TryResolveShiyeTypesetTarget(manuscriptId, destinationId, accountSlotId, out var shiyeState, out var shiyeKey);
        if (target == null)
        {
            return new ManuscriptTypesetStatusView(
                Ready: false,
                ManuscriptId: manuscriptId,
                ShiyeState: shiyeState,
                ShiyeKey: shiyeKey,
                DestinationId: destinationId ?? DefaultTypesetDestinationId,
                DestinationOrigin: "https://dengxia.ai",
                AccountSlotId: accountSlotId ?? DefaultTypesetAccountSlotId,
                Issuer: "https://id.xnoetic.com",
                ClientId: "longe",
                AccountSignedIn: false,
                AccountSlotConsented: false,
                NeedsBrowserLogin: true,
                AccountDisplayName: null,
                AccountSubject: null,
                ManuscriptConsented: false,
                ConsentGrantedAt: null,
                BlockingCode: "SHIYE_UNAVAILABLE",
                BlockingMessage: "拾页应用未启用或未声明试排目的地。");
        }

        string? blockingCode = null;
        string? blockingMsg = null;
        if (!target.AccountSignedIn)
        {
            blockingCode = "ACCOUNT_SIGNIN_REQUIRED";
            blockingMsg = "未登录灯下账户，可继续写作，暂不能试排。请先登录并连接灯下账户。";
        }
        else if (!target.AccountSlotConsented)
        {
            blockingCode = "ACCOUNT_CONSENT_REQUIRED";
            blockingMsg = target.NeedsBrowserLogin
                ? "当前登录账户尚未授予拾页书稿试排范围，请在登录授权后继续。"
                : "已检测到同源登录账户，请确认允许拾页使用该账户连接灯下试排。";
        }
        else if (target.ManuscriptConsent == null)
        {
            blockingCode = "TYPESET_CONSENT_REQUIRED";
            blockingMsg = "这份书稿尚未同意发到灯下试排，请先确认一次试排同意。";
        }

        return new ManuscriptTypesetStatusView(
            Ready: blockingCode == null,
            ManuscriptId: manuscriptId,
            ShiyeState: shiyeState,
            ShiyeKey: target.AppKey,
            DestinationId: target.Destination.Id,
            DestinationOrigin: target.Destination.Origin,
            AccountSlotId: target.AccountSlot.Id,
            Issuer: target.AccountSlot.Issuer,
            ClientId: target.AccountSlot.ClientId,
            AccountSignedIn: target.AccountSignedIn,
            AccountSlotConsented: target.AccountSlotConsented,
            NeedsBrowserLogin: target.NeedsBrowserLogin,
            AccountDisplayName: target.AccountDisplayName,
            AccountSubject: target.AccountSubject,
            ManuscriptConsented: target.ManuscriptConsent != null,
            ConsentGrantedAt: target.ManuscriptConsent?.GrantedAt,
            BlockingCode: blockingCode,
            BlockingMessage: blockingMsg);
    }

    /// <summary>Shiye R-21. Trusted UI only. Persists one per-manuscript typeset consent bound strictly to
    /// <c>(manuscriptId, destination, account)</c> with scope <c>typeset_only</c>. Never authorizes publishing.</summary>
    public ManuscriptTypesetStatusView GrantManuscriptTypesetConsent(ManuscriptTypesetConsentInput input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input == null || !ValidManuscriptId(input.ManuscriptId))
            throw new HostError("BAD_INPUT", 400);
        storage?.Require(StorageWork.Change);

        var target = TryResolveShiyeTypesetTarget(input.ManuscriptId, input.DestinationId, input.AccountSlotId, out _, out _)
            ?? throw new HostError("NO_APP", 409);
        if (!target.AccountSignedIn)
            throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
        if (!target.AccountSlotConsented)
            throw new HostError("ACCOUNT_CONSENT_REQUIRED", 403);

        var entry = new PersistedManuscriptTypesetConsent(
            target.AppKey,
            target.AppIdentity,
            target.KeyFingerprint,
            input.ManuscriptId,
            target.Destination.Id,
            target.Destination.Origin,
            target.AccountSlot.Id,
            target.AccountSlot.Issuer,
            target.AccountSlot.ClientId,
            target.AccountSubject ?? "",
            TypesetScopeOnly,
            NetworkClock.GetUtcNow().ToString("O"));

        lock (typesetConsentGate)
        {
            if (!typesetConsentsReadable) throw new HostError("READ_ONLY");
            var rest = typesetConsents.Consents
                .Where(c => !(string.Equals(c.AppKey, target.AppKey, StringComparison.Ordinal) &&
                              string.Equals(c.ManuscriptId, input.ManuscriptId, StringComparison.Ordinal) &&
                              string.Equals(c.DestinationId, target.Destination.Id, StringComparison.Ordinal) &&
                              string.Equals(c.AccountSlotId, target.AccountSlot.Id, StringComparison.Ordinal)))
                .ToArray();
            SaveTypesetConsentLedgerLocked(typesetConsents with { Consents = [.. rest, entry] });
        }
        return ManuscriptTypesetStatus(input.ManuscriptId, input.DestinationId, input.AccountSlotId);
    }

    /// <summary>Shiye R-21. Trusted UI only. Immediately revokes per-manuscript typeset consent.</summary>
    public ManuscriptTypesetStatusView RevokeManuscriptTypesetConsent(ManuscriptTypesetConsentInput input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input == null || !ValidManuscriptId(input.ManuscriptId))
            throw new HostError("BAD_INPUT", 400);
        storage?.Require(StorageWork.Change);

        var destId = string.IsNullOrWhiteSpace(input.DestinationId) ? null : input.DestinationId.Trim();
        var slotId = string.IsNullOrWhiteSpace(input.AccountSlotId) ? null : input.AccountSlotId.Trim();
        lock (typesetConsentGate)
        {
            if (!typesetConsentsReadable) throw new HostError("READ_ONLY");
            var remaining = typesetConsents.Consents
                .Where(c => !(string.Equals(c.ManuscriptId, input.ManuscriptId, StringComparison.Ordinal) &&
                              (destId == null || string.Equals(c.DestinationId, destId, StringComparison.Ordinal)) &&
                              (slotId == null || string.Equals(c.AccountSlotId, slotId, StringComparison.Ordinal))))
                .ToArray();
            if (remaining.Length != typesetConsents.Consents.Length)
                SaveTypesetConsentLedgerLocked(typesetConsents with { Consents = remaining });
        }
        return ManuscriptTypesetStatus(input.ManuscriptId, input.DestinationId, input.AccountSlotId);
    }

    /// <summary>Host R-94, Shiye R-21 / R-22, Workbench R-65. Executes one file-based manuscript typeset relay.
    /// Shared by both Shiye UI (<see cref="TypesetInitiator.User"/>) and Workbench Agent tool
    /// (<see cref="TypesetInitiator.Agent"/>). Works even when Shiye's window is closed.</summary>
    public async Task<ManuscriptTypesetResult> TypesetManuscriptAsync(
        string manuscriptId,
        TypesetInitiator initiator,
        bool agentHasWriteGrant,
        int agentTurnCount,
        bool confirmConsentFromTrustedUi = false,
        string? destinationId = null,
        string? accountSlotId = null,
        Func<bool>? agentStillGranted = null,
        CancellationToken cancellationToken = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (!ValidManuscriptId(manuscriptId)) throw new HostError("BAD_INPUT", 400);

        // Agent can NEVER self-grant consent.
        if (confirmConsentFromTrustedUi && initiator == TypesetInitiator.User)
            GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(manuscriptId, destinationId, accountSlotId));

        var target = TryResolveShiyeTypesetTarget(manuscriptId, destinationId, accountSlotId, out _, out _);
        if (target == null)
            throw new HostError("NO_APP", 409);

        var (consentRec, binding) = BuildPolicyConsentPair(target, manuscriptId);

        // Pre-stage gate check (fails closed BEFORE staging or touching network).
        var preVerdict = ManuscriptTypesetPolicy.AdmitAction(
            TypesetActionKind.Typeset,
            initiator,
            appActive: true,
            accountSignedIn: target.AccountSignedIn,
            accountSlotConsented: target.AccountSlotConsented,
            consent: consentRec,
            target: binding,
            agentHasWriteGrant: agentHasWriteGrant,
            turnTypesetCount: agentTurnCount,
            withinRateLimit: true,
            fileKind: TypesetStagedFileKind.RegularInPrivateDir,
            fileDigestMatches: true,
            fileWithinSize: true);
        if (preVerdict != TypesetVerdict.Allow)
            throw MapTypesetVerdictToError(preVerdict);

        // Confirm manifest permits both GET /open/v1/format and POST /open/v1/works/check,
        // and account slot strictly permits POST /open/v1/works/check on exact audience.
        if (!target.Destination.Paths.Any(p => AppNetworkPolicy.PathCovers(p, TypesetFormatPath)) ||
            !target.Destination.Methods.Contains("GET", StringComparer.Ordinal) ||
            !target.Destination.Paths.Any(p => AppNetworkPolicy.PathCovers(p, TypesetCheckPath)) ||
            !target.Destination.Methods.Contains("POST", StringComparer.Ordinal))
        {
            throw new HostError("NETWORK_PATH_REFUSED", 403);
        }

        var (authTriple, authConsent) = RequireAuthenticatedSlot(
            target.AppKey, target.AppIdentity, target.KeyFingerprint, target.Lease.Accounts,
            target.AccountSlot.Id, target.Destination, TypesetCheckPath, "POST");

        // Step 1: Ask Shiye's background worker to stage the manuscript JSON into its private directory.
        // Works with Shiye's window closed (R-39). Worker itself remains 100% offline.
        StagedTypesetFilePointer stagedPointer;
        var overrideResult = TypesetStageOverride?.Invoke(target.Slot.Worker.Home, manuscriptId);
        if (overrideResult != null)
        {
            stagedPointer = overrideResult;
        }
        else
        {
            var stagePayload = JsonSerializer.SerializeToElement(
                new StageManuscriptTypesetInput(manuscriptId),
                CoreJsonContext.Strict.StageManuscriptTypesetInput);
            var stageReply = await CallHostWorkerAsync(
                target.AppKey, target.Generation, "stageManuscriptTypeset", stagePayload, cancellationToken)
                .ConfigureAwait(false);
            if (stageReply.TryGetProperty("refused", out var refEl) && refEl.ValueKind == JsonValueKind.String)
            {
                var refCode = refEl.GetString() ?? "";
                throw refCode == "not_found"
                    ? new HostError("NOT_FOUND", 404)
                    : new HostError("PROVIDER_FAILED", 502);
            }
            var stagedFile = stageReply.TryGetProperty("file", out var fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() ?? "" : "";
            var stagedDigest = stageReply.TryGetProperty("digest", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() ?? "" : "";
            var stagedBytes = stageReply.TryGetProperty("bytes", out var bEl) && bEl.ValueKind == JsonValueKind.Number && bEl.TryGetInt32(out var bi) ? bi : 0;
            var msDigest = stageReply.TryGetProperty("manuscriptDigest", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
            stagedPointer = new StagedTypesetFilePointer(stagedFile, stagedDigest, stagedBytes, msDigest);
        }

        // Step 2: Host strictly validates staged path inside worker private dir, checks O_NOFOLLOW + st_nlink==1
        // + OwnerOnlyPath + size + SHA-256, reads bytes, and IMMEDIATELY deletes the validated regular file!
        var inspection = ManuscriptTypesetPolicy.InspectReadAndDeleteStagedFile(
            target.Slot.Worker.Home,
            stagedPointer.File,
            stagedPointer.Digest,
            ManuscriptTypesetPolicy.MaxStagedFileBytes);

        var fileDigestOk = inspection.Verdict == TypesetStagedFileVerdict.AdmitFile;
        var fileSizeOk = inspection.Verdict != TypesetStagedFileVerdict.RejectSizeLimit;

        // Final Lean-mirrored admission gate BEFORE any outbound HTTP request can ever be made.
        var finalVerdict = ManuscriptTypesetPolicy.AdmitAction(
            TypesetActionKind.Typeset,
            initiator,
            appActive: true,
            accountSignedIn: target.AccountSignedIn,
            accountSlotConsented: target.AccountSlotConsented,
            consent: consentRec,
            target: binding,
            agentHasWriteGrant: agentHasWriteGrant,
            turnTypesetCount: agentTurnCount,
            withinRateLimit: true,
            fileKind: inspection.Kind,
            fileDigestMatches: fileDigestOk,
            fileWithinSize: fileSizeOk);
        if (!ManuscriptTypesetPolicy.OutboundRequestsSent(finalVerdict) || inspection.Bytes == null)
            throw MapTypesetVerdictToError(finalVerdict);

        StagedManuscriptPayload stagedDoc;
        try
        {
            stagedDoc = JsonSerializer.Deserialize(
                inspection.Bytes,
                CoreJsonContext.Strict.StagedManuscriptPayload)
                ?? throw new HostError("TYPESET_FILE_INVALID", 400);
        }
        catch (JsonException)
        {
            throw new HostError("TYPESET_FILE_INVALID", 400);
        }

        if (!string.Equals(stagedDoc.ManuscriptId, manuscriptId, StringComparison.Ordinal))
            throw new HostError("TYPESET_FILE_INVALID", 400);
        // Nothing would be checked, so nothing may be reported as passed.
        if (stagedDoc.Volumes is not { Length: > 0 })
            throw new HostError("TYPESET_EMPTY", 409);

        // R-94. Consent, account and write grant may be withdrawn at any await below. Checked again before
        // every request and before the result is kept.
        void RequireStillAllowed()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = TryResolveShiyeTypesetTarget(manuscriptId, destinationId, accountSlotId, out _, out _);
            if (now == null || now.Generation != target.Generation || now.AppKey != target.AppKey)
                throw new HostError("NETWORK_CANCELLED", 409);
            var (nowConsent, nowBinding) = BuildPolicyConsentPair(now, manuscriptId);
            // Signing out also empties the binding. Say what the owner has to do about it.
            if (!now.AccountSignedIn)
                throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
            if (nowBinding != binding)
                throw new HostError("TYPESET_CONSENT_REQUIRED", 403);
            var verdict = ManuscriptTypesetPolicy.AdmitAction(
                TypesetActionKind.Typeset,
                initiator,
                appActive: true,
                accountSignedIn: now.AccountSignedIn,
                accountSlotConsented: now.AccountSlotConsented,
                consent: nowConsent,
                target: nowBinding,
                agentHasWriteGrant: agentHasWriteGrant && (agentStillGranted?.Invoke() ?? true),
                turnTypesetCount: agentTurnCount,
                withinRateLimit: true,
                fileKind: inspection.Kind,
                fileDigestMatches: fileDigestOk,
                fileWithinSize: fileSizeOk);
            if (!ManuscriptTypesetPolicy.OutboundRequestsSent(verdict))
                throw MapTypesetVerdictToError(verdict);
        }

        // One request for the format plus one per volume must fit the per-minute allowance, or waiting never helps.
        if (stagedDoc.Volumes.Length + 1 > NetworkCaps.MaxRequestsPerMinute)
            throw new HostError("TYPESET_TOO_MANY_VOLUMES", 413);

        // Step 3: Execute GET /open/v1/format + per-volume POST /open/v1/works/check via Host egress + account slot.
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, target.Lease.Stopping);
        var flight = new NetworkFlight(target.Generation, target.Destination.Origin, linkedCts);
        var reqCount = 1 + stagedDoc.Volumes.Length;
        ReserveTypesetRateSlots(target.AppKey, target.AppIdentity.Split('@')[0], target.AppName,
            target.Destination, reqCount, flight);

        var typesetFlight = (target.ManuscriptConsent!, linkedCts);
        lock (typesetConsentGate) typesetFlights.Add(typesetFlight);
        try
        {
            // Registered first, then checked: a revoke lands either in this check or in the cancellation.
            RequireStillAllowed();
            var client = new AppNetworkClient(NetworkEgressPolicy, NetworkEgressNetwork, ResolveDevTransportOrigin);

            // 3a. Fetch authoritative format specification (GET /open/v1/format, unauthenticated).
            var formatSent = await client.SendAsync(
                target.Destination, TypesetFormatPath, "", "GET", null, null,
                NetworkCaps, NetworkTimeout, linkedCts.Token).ConfigureAwait(false);
            if (formatSent.Response.Status == 429)
                throw new HostError("NETWORK_RATE_LIMITED", 429);
            if (formatSent.Response.Status < 200 || formatSent.Response.Status >= 300)
                throw new HostError("TYPESET_UPSTREAM_FAILED", 502);

            string formatVersion;
            string formatMarkdown;
            try
            {
                using var fDoc = JsonDocument.Parse(formatSent.Response.Body);
                formatVersion = fDoc.RootElement.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.String
                    ? vEl.GetString() ?? "" : "";
                formatMarkdown = fDoc.RootElement.TryGetProperty("markdown", out var mdEl) && mdEl.ValueKind == JsonValueKind.String
                    ? mdEl.GetString() ?? "" : "";
            }
            catch (JsonException)
            {
                throw new HostError("TYPESET_UPSTREAM_FAILED", 502);
            }

            // 3b. Acquire scoped access token for POST /open/v1/works/check (audience == dest.Origin).
            var exchange = TokenExchange();
            var acquired = await exchange.AcquireAccessTokenAsync(
                authTriple, target.AppIdentity, authConsent.SlotId, authConsent.Audience, authConsent.Scopes,
                forceRefresh: false, linkedCts.Token).ConfigureAwait(false);
            if (acquired.AccessToken == null)
            {
                if (acquired.SignedOutTriple) HandleTripleSignedOutFromInvalidGrant(authTriple);
                var errCode = acquired.ErrorCode ?? "ACCOUNT_SIGNIN_REQUIRED";
                throw new HostError(errCode, StatusForNetworkError(errCode));
            }
            var currentToken = acquired.AccessToken;

            var allIssues = new List<ManuscriptTypesetIssue>();
            var allPreviews = new List<ManuscriptTypesetPreview>();
            var allOk = true;

            foreach (var vol in stagedDoc.Volumes)
            {
                linkedCts.Token.ThrowIfCancellationRequested();
                var (dengxiaMarkdown, lineShift) = BuildDengxiaVolumeMarkdown(stagedDoc.Title, vol.Title, vol.Markdown);
                var reqBodyBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new DengxiaWorkCheckRequest(
                        Volume: vol.Title,
                        Title: stagedDoc.Title,
                        Markdown: dengxiaMarkdown,
                        Original: false,
                        NotesInline: false,
                        Script: "hans",
                        Page: 1),
                    CoreJsonContext.Strict.DengxiaWorkCheckRequest);
                if (reqBodyBytes.Length > NetworkCaps.MaxRequestBytes)
                    throw new HostError("NETWORK_REQUEST_TOO_LARGE", 413);

                RequireStillAllowed();
                var sent = await client.SendAsync(
                    target.Destination, TypesetCheckPath, "", "POST", reqBodyBytes, "application/json",
                    NetworkCaps, NetworkTimeout, linkedCts.Token,
                    authorizationBearer: currentToken,
                    echoGuard: (body, rawHeaders) => exchange.ContainsMasterOrAccessEcho(authTriple, currentToken, body, rawHeaders),
                    intercept401ForRefresh: true).ConfigureAwait(false);

                if (sent.Response.Status == 401)
                {
                    var refreshed = await exchange.AcquireAccessTokenAsync(
                        authTriple, target.AppIdentity, authConsent.SlotId, authConsent.Audience, authConsent.Scopes,
                        forceRefresh: true, linkedCts.Token, failedAccessToken: currentToken).ConfigureAwait(false);
                    if (refreshed.AccessToken == null)
                    {
                        if (refreshed.SignedOutTriple) HandleTripleSignedOutFromInvalidGrant(authTriple);
                        var errCode = refreshed.ErrorCode ?? "ACCOUNT_SIGNIN_REQUIRED";
                        throw new HostError(errCode, StatusForNetworkError(errCode));
                    }
                    currentToken = refreshed.AccessToken;
                    RequireStillAllowed();
                    sent = await client.SendAsync(
                        target.Destination, TypesetCheckPath, "", "POST", reqBodyBytes, "application/json",
                        NetworkCaps, NetworkTimeout, linkedCts.Token,
                        authorizationBearer: currentToken,
                        echoGuard: (body, rawHeaders) => exchange.ContainsMasterOrAccessEcho(authTriple, currentToken, body, rawHeaders))
                        .ConfigureAwait(false);
                }

                if (sent.Response.Status == 429)
                    throw new HostError("NETWORK_RATE_LIMITED", 429);
                if (sent.Response.Status == 401)
                    throw new HostError("ACCOUNT_SIGNIN_REQUIRED", 401);
                if (sent.Response.Status == 403)
                    throw new HostError("ACCOUNT_CONSENT_REQUIRED", 403);
                if (sent.Response.Status < 200 || sent.Response.Status >= 300)
                    throw new HostError("TYPESET_UPSTREAM_FAILED", 502);

                ParseVolumeCheckResponse(sent.Response.Body, vol, lineShift, allIssues, allPreviews, ref allOk);
            }

            // A result obtained under a withdrawn consent or an old generation is not kept.
            if (IsUnavailable || linkedCts.IsCancellationRequested ||
                !StillLiveForDelivery(target.AppKey, target.Slot, target.Generation, target.Destination.Origin))
            {
                throw new HostError("NETWORK_CANCELLED", 409);
            }
            RequireStillAllowed();

            var checkedAt = NetworkClock.GetUtcNow().ToString("O");
            var effectiveDigest = string.IsNullOrEmpty(stagedDoc.ManuscriptDigest)
                ? stagedPointer.ManuscriptDigest
                : stagedDoc.ManuscriptDigest;

            // Step 4: Save typeset result back to Shiye's background worker (chunked to stay <= 64 KiB/message).
            var persistWire = new PersistedTypesetResultWire(
                Ok: allOk && allIssues.Count == 0,
                ManuscriptDigest: effectiveDigest,
                FormatVersion: formatVersion,
                CheckedAt: checkedAt,
                DestinationId: target.Destination.Id,
                DestinationOrigin: target.Destination.Origin,
                AccountDisplayName: target.AccountDisplayName,
                Issues: allIssues.ToArray(),
                Previews: allPreviews.ToArray());
            var stale = await SaveTypesetResultToWorkerAsync(target.AppKey, target.Generation, manuscriptId, persistWire, linkedCts.Token)
                .ConfigureAwait(false);

            RecordNetworkDiagnostic(target.AppKey, target.AppIdentity.Split('@')[0], target.AppName,
                target.Destination.Id, target.Destination.Origin, TypesetCheckPath, "POST",
                "OK", "relay", $"typeset_volumes_{stagedDoc.Volumes.Length}");

            OnManuscriptTypesetOutcome?.Invoke($"longe://manuscript/{manuscriptId}", allOk && allIssues.Count == 0, allIssues.Count);
            return new ManuscriptTypesetResult(
                Ok: allOk && allIssues.Count == 0,
                ManuscriptId: manuscriptId,
                ManuscriptDigest: effectiveDigest,
                Stale: stale,
                FormatVersion: formatVersion,
                FormatMarkdown: formatMarkdown,
                CheckedAt: checkedAt,
                DestinationId: target.Destination.Id,
                DestinationOrigin: target.Destination.Origin,
                AccountDisplayName: target.AccountDisplayName,
                Issues: allIssues.ToArray(),
                Previews: allPreviews.ToArray());
        }
        catch (AppNetworkTransportException err)
        {
            RecordNetworkDiagnostic(target.AppKey, target.AppIdentity.Split('@')[0], target.AppName,
                target.Destination.Id, target.Destination.Origin, TypesetCheckPath, "POST",
                err.Code, err.Route, err.Detail);
            // Name what ended the check, not just that the connection was cut.
            if (!cancellationToken.IsCancellationRequested && linkedCts.IsCancellationRequested)
                RequireStillAllowed();
            throw new HostError(err.Code, StatusForNetworkError(err.Code));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Not the caller's own stop: consent, account or the app went away.
            RequireStillAllowed();
            throw new HostError("NETWORK_CANCELLED", 409);
        }
        finally
        {
            lock (typesetConsentGate) typesetFlights.Remove(typesetFlight);
            lock (networkGate)
            {
                if (networkFlights.TryGetValue(target.AppKey, out var list))
                {
                    list.Remove(flight);
                    if (list.Count == 0) networkFlights.Remove(target.AppKey);
                }
            }
        }
    }

    private void ReserveTypesetRateSlots(
        string appKey, string appId, string appName,
        NetworkDestination dest, int count, NetworkFlight flight)
    {
        var now = NetworkClock.GetUtcNow();
        lock (networkGate)
        {
            if (!networkRates.TryGetValue(appKey, out var q))
            {
                q = new Queue<DateTimeOffset>();
                networkRates[appKey] = q;
            }
            var cutoff = now - TimeSpan.FromMinutes(1);
            while (q.Count > 0 && q.Peek() <= cutoff) q.Dequeue();
            if (q.Count + count > NetworkCaps.MaxRequestsPerMinute)
            {
                RecordNetworkDiagnostic(appKey, appId, appName, dest.Id, dest.Origin, TypesetCheckPath, "POST",
                    "NETWORK_RATE_LIMITED", "none", "typeset_rate_limit_exceeded");
                throw new HostError("NETWORK_RATE_LIMITED", 429);
            }
            for (var i = 0; i < count; i++) q.Enqueue(now);
            if (!networkFlights.TryGetValue(appKey, out var list))
            {
                list = [];
                networkFlights[appKey] = list;
            }
            list.Add(flight);
        }
    }

    /// <summary>Returns the text as sent and how far its line numbers lie from those of the volume body.
    /// Dengxia numbers the lines it received, while the author and the Agent count lines in the body.</summary>
    internal static (string Markdown, int LineShift) BuildDengxiaVolumeMarkdown(string bookTitle, string volumeTitle, string bodyMarkdown)
    {
        var whole = (bodyMarkdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        var body = whole.TrimStart('\n');
        var trimmed = whole.Length - body.Length;
        if (body.StartsWith("# ", StringComparison.Ordinal)) return (body, -trimmed);
        var safeBook = string.Concat((string.IsNullOrWhiteSpace(bookTitle) ? "未命名书稿" : bookTitle.Trim())
            .Select(c => char.IsWhiteSpace(c) ? '·' : c));
        var safeVol = string.IsNullOrWhiteSpace(volumeTitle) ? "第一卷" : volumeTitle.Trim().Replace('\n', ' ');
        var header = $"# {safeBook} {safeVol}";
        return (string.IsNullOrWhiteSpace(body) ? header : header + "\n\n" + body, 2 - trimmed);
    }

    private static void ParseVolumeCheckResponse(
        string body,
        StagedManuscriptVolume vol,
        int lineShift,
        List<ManuscriptTypesetIssue> allIssues,
        List<ManuscriptTypesetPreview> allPreviews,
        ref bool allOk)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            // A reply without a verdict proves nothing and must not read as passed.
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("ok", out var okEl) || okEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new HostError("TYPESET_UPSTREAM_FAILED", 502);
            var before = allIssues.Count;

            if (root.TryGetProperty("issues", out var issuesEl) && issuesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in issuesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var volume = item.TryGetProperty("volume", out var vEl) && vEl.ValueKind == JsonValueKind.String ? vEl.GetString() ?? vol.Title : vol.Title;
                    var line = item.TryGetProperty("line", out var lEl) && lEl.ValueKind == JsonValueKind.Number && lEl.TryGetInt32(out var ln) ? Math.Max(1, ln - lineShift) : 1;
                    var code = item.TryGetProperty("code", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() ?? "" : "";
                    var msg = item.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
                    var fix = item.TryGetProperty("fix", out var fxEl) && fxEl.ValueKind == JsonValueKind.String ? fxEl.GetString() ?? "" : "";
                    allIssues.Add(new ManuscriptTypesetIssue(vol.Id, vol.Title, volume, line, code, msg, fix));
                }
            }

            if (okEl.ValueKind == JsonValueKind.False)
            {
                // "Not ok" with nothing to fix cannot be shown to the user as either outcome.
                if (allIssues.Count == before) throw new HostError("TYPESET_UPSTREAM_FAILED", 502);
                allOk = false;
            }

            if (root.TryGetProperty("preview", out var prevEl) && prevEl.ValueKind == JsonValueKind.Object)
            {
                var pTitle = prevEl.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? vol.Title : vol.Title;
                var pScript = prevEl.TryGetProperty("script", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "zh-Hans" : "zh-Hans";
                var pPage = prevEl.TryGetProperty("page", out var pgEl) && pgEl.ValueKind == JsonValueKind.Number && pgEl.TryGetInt32(out var pg) ? pg : 1;
                var pPages = prevEl.TryGetProperty("pages", out var pgsEl) && pgsEl.ValueKind == JsonValueKind.Number && pgsEl.TryGetInt32(out var pgs) ? pgs : 1;
                var pHtml = prevEl.TryGetProperty("html", out var hEl) && hEl.ValueKind == JsonValueKind.String ? hEl.GetString() ?? "" : "";
                allPreviews.Add(new ManuscriptTypesetPreview(vol.Id, vol.Title, pTitle, pScript, pPage, pPages, pHtml));
            }
        }
        catch (JsonException)
        {
            throw new HostError("TYPESET_UPSTREAM_FAILED", 502);
        }
    }

    private async Task<bool> SaveTypesetResultToWorkerAsync(
        string appKey,
        long generation,
        string manuscriptId,
        PersistedTypesetResultWire wire,
        CancellationToken cancellationToken)
    {
        var jsonText = JsonSerializer.Serialize(wire, CoreJsonContext.Strict.PersistedTypesetResultWire);
        var offset = 0;
        string? uploadId = null;
        while (true)
        {
            var (chunk, next) = SliceTypesetChunk(jsonText, offset);
            var commit = next == null;
            var payload = JsonSerializer.SerializeToElement(
                new SaveTypesetResultChunkInput(manuscriptId, chunk, offset, jsonText.Length, uploadId, commit),
                CoreJsonContext.Strict.SaveTypesetResultChunkInput);
            var reply = await CallHostWorkerAsync(appKey, generation, "saveTypesetResult", payload, cancellationToken)
                .ConfigureAwait(false);
            if (reply.TryGetProperty("refused", out var refEl) && refEl.ValueKind == JsonValueKind.String)
                throw new HostError("PROVIDER_FAILED", 502);
            if (commit)
                return reply.TryGetProperty("stale", out var staleEl) && staleEl.ValueKind == JsonValueKind.True;
            uploadId = reply.GetProperty("uploadId").GetString();
            offset = next!.Value;
        }
    }

    private static (string Chunk, int? Next) SliceTypesetChunk(string text, int from)
    {
        from = Math.Min(Math.Max(from, 0), text.Length);
        if (from < text.Length && char.IsLowSurrogate(text[from])) from++;
        var at = from;
        var room = TypesetSaveChunkBudget;
        for (; at < text.Length; at++)
        {
            room -= text[at] switch
            {
                '"' or '\\' or '\n' or '\r' or '\t' or '\b' or '\f' => 2,
                < ' ' => 6,
                < (char)0x80 => 1,
                < (char)0x800 => 2,
                _ => 3
            };
            if (room < 0) break;
        }
        if (at < text.Length && char.IsLowSurrogate(text[at])) at--;
        if (at == from && from < text.Length)
            at = char.IsHighSurrogate(text[from]) && from + 1 < text.Length ? from + 2 : from + 1;
        return (text[from..at], at < text.Length ? at : null);
    }

    private static HostError MapTypesetVerdictToError(TypesetVerdict verdict) => verdict switch
    {
        TypesetVerdict.DenyPublishNotAllowed => new HostError("TYPESET_PUBLISH_NOT_ALLOWED", 403),
        TypesetVerdict.DenyAppInactive => new HostError("NO_APP", 409),
        TypesetVerdict.DenyAccountNotSignedIn => new HostError("ACCOUNT_SIGNIN_REQUIRED", 401),
        TypesetVerdict.DenyAccountSlotNotConsented => new HostError("ACCOUNT_CONSENT_REQUIRED", 403),
        TypesetVerdict.DenyConsentMissingOrMismatch => new HostError("TYPESET_CONSENT_REQUIRED", 403),
        TypesetVerdict.DenyAgentWriteGrantMissing => new HostError("TYPESET_WRITE_GRANT_REQUIRED", 403),
        TypesetVerdict.DenyTurnLimitExceeded => new HostError("TYPESET_TURN_LIMIT_EXCEEDED", 429),
        TypesetVerdict.DenyRateLimited => new HostError("NETWORK_RATE_LIMITED", 429),
        TypesetVerdict.DenyDigestMismatch => new HostError("TYPESET_DIGEST_MISMATCH", 403),
        TypesetVerdict.DenySizeLimit => new HostError("NETWORK_REQUEST_TOO_LARGE", 413),
        _ => new HostError("TYPESET_FILE_INVALID", 403)
    };
}
