using System.Collections.Frozen;
using System.Text;
using System.Text.Json;

namespace Longe.Core;

/// <summary>Host R-100 · D-122 · #381. Closed set of eight structured, content-free event kinds.</summary>
public enum HostEventKind
{
    TurnCompleted,
    TurnWaiting,
    ProjectFilesChanged,
    CheckCompleted,
    AppObjectChanged,
    PublishCompleted,
    TaskboardChanged,
    WakeScheduled,
}

public enum ProposalDestinationKind
{
    CreateBoardCard,
    OpenNewSession,
    StartColdReview,
    StartHostVerify,
    OpenPointer,
}

public enum ProposalValidationOutcome
{
    Accepted,
    RejectedInvalid,
    RejectedDuplicate,
    RejectedLoopLimitWithAlert,
}

public sealed record EventConsentModel(
    bool AppActive,
    bool Revoked,
    bool NeedsReconfirm,
    IReadOnlyCollection<HostEventKind> ConsentedKinds,
    IReadOnlyCollection<string> ExcludedProjects);

public sealed record ProposalCandidateModel(
    bool HasIdentityKey,
    int TitleLen,
    int EvidenceCount,
    bool AllPointersAuthorized,
    int DraftLen,
    int ConsequenceLen,
    int ExpiryDays,
    bool ValidDestination,
    bool AlreadyRejectedSameKey,
    int OriginRound);

public sealed record RuleSilenceModel(int ConsecutiveRejects, bool Muted);

/// <summary>Pure decision core mirroring <c>Formal.EventCatalog</c> 1:1.</summary>
public static class EventCatalogDecisions
{
    public static readonly FrozenDictionary<string, HostEventKind> NameToKind = new Dictionary<string, HostEventKind>(StringComparer.Ordinal)
    {
        ["turn.completed"] = HostEventKind.TurnCompleted,
        ["turn.waiting"] = HostEventKind.TurnWaiting,
        ["project.files_changed"] = HostEventKind.ProjectFilesChanged,
        ["check.completed"] = HostEventKind.CheckCompleted,
        ["app.object_changed"] = HostEventKind.AppObjectChanged,
        ["publish.completed"] = HostEventKind.PublishCompleted,
        ["taskboard.changed"] = HostEventKind.TaskboardChanged,
        ["wake.scheduled"] = HostEventKind.WakeScheduled,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static readonly FrozenDictionary<HostEventKind, string> KindToName =
        NameToKind.ToDictionary(kv => kv.Value, kv => kv.Key).ToFrozenDictionary();

    public static readonly FrozenDictionary<string, ProposalDestinationKind> NameToDestination = new Dictionary<string, ProposalDestinationKind>(StringComparer.Ordinal)
    {
        ["create_board_card"] = ProposalDestinationKind.CreateBoardCard,
        ["open_new_session"] = ProposalDestinationKind.OpenNewSession,
        ["start_cold_review"] = ProposalDestinationKind.StartColdReview,
        ["start_host_verify"] = ProposalDestinationKind.StartHostVerify,
        ["open_pointer"] = ProposalDestinationKind.OpenPointer,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static bool IsValidEventName(string? name) => name != null && NameToKind.ContainsKey(name);

    public static bool CanDeliver(EventConsentModel consent, HostEventKind kind, string? projectKey, bool isIncognito)
    {
        if (!consent.AppActive || consent.Revoked || isIncognito) return false;
        if (consent.NeedsReconfirm) return false;
        if (!consent.ConsentedKinds.Contains(kind)) return false;
        if (!string.IsNullOrEmpty(projectKey) && consent.ExcludedProjects.Contains(projectKey)) return false;
        return true;
    }

    public static bool AcceptEventId(HashSet<long> seenIds, long eventId) => seenIds.Add(eventId);

    public static ProposalValidationOutcome ValidateProposal(ProposalCandidateModel p)
    {
        if (p.OriginRound >= 3) return ProposalValidationOutcome.RejectedLoopLimitWithAlert;
        if (!p.HasIdentityKey) return ProposalValidationOutcome.RejectedInvalid;
        if (p.TitleLen <= 0 || p.TitleLen > 80) return ProposalValidationOutcome.RejectedInvalid;
        if (p.EvidenceCount <= 0 || p.EvidenceCount > 8) return ProposalValidationOutcome.RejectedInvalid;
        if (!p.AllPointersAuthorized) return ProposalValidationOutcome.RejectedInvalid;
        if (p.DraftLen < 0 || p.DraftLen > 4000) return ProposalValidationOutcome.RejectedInvalid;
        if (p.ConsequenceLen <= 0 || p.ConsequenceLen > 200) return ProposalValidationOutcome.RejectedInvalid;
        if (p.ExpiryDays <= 0 || p.ExpiryDays > 30) return ProposalValidationOutcome.RejectedInvalid;
        if (!p.ValidDestination) return ProposalValidationOutcome.RejectedInvalid;
        if (p.AlreadyRejectedSameKey) return ProposalValidationOutcome.RejectedDuplicate;
        return ProposalValidationOutcome.Accepted;
    }

    public static RuleSilenceModel RecordRejection(RuleSilenceModel st)
    {
        var next = st.ConsecutiveRejects + 1;
        return new(next, st.Muted || next >= 2);
    }

    public static RuleSilenceModel UnmuteRule(RuleSilenceModel _) => new(0, false);
}

// ===== Wire & persisted DTOs (strictly content-free: no titles, paths, commands or body text) =====

/// <summary>R-100. Content-free event envelope delivered to consented bundled worker apps.</summary>
public sealed record HostEventEnvelope(
    string EventId,
    string Kind,
    long OccurredAtMs,
    string Pointer,
    string? ProjectKey = null,
    string? TerminalState = null,
    bool? ChangedFiles = null,
    bool? RanCheckAfterWrite = null,
    string? WaitingKind = null,
    int? ChangedFileCount = null,
    string? ChangeSource = null, // "workbench_turn" | "external_git"
    string? CheckKind = null,    // "host_verify" | "cold_review" | "typeset"
    bool? CheckPassed = null,
    int? UnresolvedFindingCount = null,
    string? ObjectChangeKind = null, // "added" | "updated" | "deleted"
    string? PublishStatus = null,    // "succeeded" | "failed" | "unknown"
    string? BoardColumn = null,
    string? BoardDeadline = null,
    string? BoardOwner = null,       // "user" | "agent" | "external"
    bool? BoardReminded = null,
    bool? BoardOverdue = null,
    string? OriginProposalId = null,
    int OriginRound = 0);

public sealed record EventSnapshotState(
    long GeneratedAtMs,
    HostEventEnvelope[] OpenBoardCards,
    HostEventEnvelope[] WaitingSessions,
    HostEventEnvelope[] UncheckedEditedSessions,
    HostEventEnvelope[] UnresolvedChecks);

public sealed record WorkerEventBatchPayload(
    string BatchId,
    long SentAtMs,
    int DroppedCount,
    EventSnapshotState? Snapshot,
    HostEventEnvelope[] Events);

public sealed record ProposalSubmission(
    string RuleId,
    string TargetPointer,
    string LastEventId,
    string Title,
    string[] EvidencePointers,
    string Draft,
    string Consequence,
    int ExpiryDays,
    string Destination,
    string? OfficeId = null,
    string? OriginProposalId = null,
    int OriginRound = 0);

public sealed record WakeScheduleRequest(
    string WakeId,
    long FireAtMs,
    string Pointer,
    string? ReasonTag = null);

public sealed record ObjectChangeReport(
    string Pointer,
    string ChangeKind); // "added" | "updated" | "deleted"

public sealed record WorkerEventReply(
    ProposalSubmission[]? Proposals = null,
    string[]? WithdrawProposalKeys = null,
    WakeScheduleRequest[]? ScheduleWakes = null,
    ObjectChangeReport[]? ChangedObjects = null);

public sealed record PersistedEventConsent(
    string AppKey,
    string AppName,
    string PackageId,
    string[] DeclaredKinds,
    string[] ConsentedKinds,
    string[] ExcludedProjects,
    bool Revoked,
    bool NeedsReconfirm,
    string[] PendingNewKinds,
    long UpdatedAtMs,
    long LastWakeAtMs,
    long[] RecentWakeTimestampsMs,
    int SubmittedProposalCount,
    int RejectedProposalCount,
    Dictionary<string, RuleSilenceModel> RuleSilences);

public sealed record PersistedWakeRecord(
    string AppKey,
    string WakeId,
    long FireAtMs,
    string Pointer,
    string? ReasonTag,
    long CreatedAtMs);

public sealed record PersistedProposal(
    string ProposalId,
    string IdentityKey,
    string AppKey,
    string AppName,
    string RuleId,
    string TargetPointer,
    string LastEventId,
    string Title,
    string[] EvidencePointers,
    string Draft,
    string Consequence,
    long CreatedAtMs,
    long ExpiresAtMs,
    string Destination,
    string? OfficeId,
    string Status, // "open" | "approved" | "rejected" | "withdrawn" | "expired"
    string? OriginProposalId,
    int OriginRound,
    bool MutedNotification);

public sealed record LoopAlertRecord(
    string AlertId,
    string AppKey,
    string AppName,
    string OriginProposalId,
    string TargetPointer,
    long CreatedAtMs);

public sealed record EventCatalogLedger(
    int Schema,
    long Revision,
    long NextEventSeq,
    PersistedEventConsent[] Consents,
    Dictionary<string, HostEventEnvelope[]> Outbox,
    Dictionary<string, string[]> DeliveredPointers,
    PersistedWakeRecord[] Wakes,
    PersistedProposal[] Proposals,
    string[] RejectedIdentityKeys,
    LoopAlertRecord[] LoopAlerts);

public sealed record EventConsentInput(
    string AppKey,
    string[] ConsentedKinds,
    string[]? ExcludedProjects = null);

public sealed record EventRevokeInput(string AppKey);

public sealed record EventUnmuteRuleInput(string AppKey, string RuleId);

public sealed record ProposalApproveInput(string? EditedDraft = null);

public sealed record ProposalDecisionResult(
    bool Ok,
    string Status,
    string ProposalId,
    string Destination,
    string? TargetPointer,
    string? Draft,
    string? OriginProposalId,
    int NextOriginRound,
    string? ErrorCode = null);

public sealed record AppEventDiagnosticsView(
    string AppKey,
    string AppName,
    string PackageId,
    string[] DeclaredKinds,
    string[] ConsentedKinds,
    string[] ExcludedProjects,
    bool Revoked,
    bool NeedsReconfirm,
    string[] PendingNewKinds,
    int OutboxCount,
    int ScheduledWakeCount,
    int OpenProposalCount,
    int WakesLast7Days,
    int SubmittedProposalCount,
    int RejectedProposalCount,
    string[] MutedRules,
    string? WhyNotWoken);

/// <summary>Host R-100 &amp; R-101 · D-122 · #381. Manages event consent, snapshot bootstrapping, durable outbox
/// with 7d/1000 cap, 1m batch / 5m wake cooldown / 100 events / 64 KiB cap, idempotent redelivery,
/// persistent scheduled wakes, strict 7-field proposal validation, atomic approve CAS, and 2-round loop guard.</summary>
public sealed class EventCatalogCenter
{
    public const string LedgerFile = "event-catalog-v1.json";
    public const int MaxBatchEvents = 100;
    public const int MaxBatchBytes = 64 * 1024;
    public const int MaxOutboxPerApp = 1000;
    public const long OutboxTtlMs = 7L * 24 * 60 * 60 * 1000;
    public const long BatchWindowMs = 60_000;
    public const long WakeCooldownMs = 5 * 60_000;
    public const int MaxOpenProposalsPerApp = 20;
    public const int MaxWakesPerApp = 100;
    public const long MinWakeDelayMs = 5 * 60_000;
    public const long MaxWakeDelayMs = 30L * 24 * 60 * 60 * 1000;
    public const long SevenDaysMs = 7L * 24 * 60 * 60 * 1000;

    private readonly Lock gate = new();
    private readonly string home;
    private readonly TimeProvider clock;
    private readonly StorageHealth? storage;
    private readonly NotificationCenter? notifications;
    private EventCatalogLedger ledger;
    private bool readable = true;
    private Func<string, WorkerEventBatchPayload, CancellationToken, Task<WorkerEventReply?>>? workerInvoker;
    private Func<string, string[], EventSnapshotState>? snapshotBuilder;
    private Func<string, string, bool>? appOwnsPointer;
    private Func<string, (bool Active, string? WorkerState)>? appRuntimeCheck;

    public EventCatalogCenter(
        string home,
        TimeProvider? clock = null,
        StorageHealth? storage = null,
        NotificationCenter? notifications = null)
    {
        this.home = home;
        this.clock = clock ?? TimeProvider.System;
        this.storage = storage;
        this.notifications = notifications;
        ledger = LoadLedger();
    }

    public bool IsReadable { get { lock (gate) return readable; } }

    public void BindRuntime(
        Func<string, WorkerEventBatchPayload, CancellationToken, Task<WorkerEventReply?>> invoker,
        Func<string, string[], EventSnapshotState> snapshotProvider,
        Func<string, string, bool> pointerOwnerCheck,
        Func<string, (bool Active, string? WorkerState)> runtimeCheck)
    {
        lock (gate)
        {
            workerInvoker = invoker;
            snapshotBuilder = snapshotProvider;
            appOwnsPointer = pointerOwnerCheck;
            appRuntimeCheck = runtimeCheck;
        }
    }

    /// <summary>Registers or updates an app's declared event kinds (e.g. on install/upgrade). Widening pauses delivery until reconfirmed.</summary>
    public PersistedEventConsent SyncAppDeclaration(string appKey, string appName, string packageId, IReadOnlyList<string> declaredKinds)
    {
        lock (gate)
        {
            var valid = declaredKinds.Where(EventCatalogDecisions.IsValidEventName).Distinct(StringComparer.Ordinal).ToArray();
            var list = ledger.Consents.ToList();
            var idx = list.FindIndex(c => c.AppKey == appKey);
            var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            PersistedEventConsent updated;
            if (idx < 0)
            {
                updated = new PersistedEventConsent(
                    AppKey: appKey, AppName: appName, PackageId: packageId,
                    DeclaredKinds: valid, ConsentedKinds: [], ExcludedProjects: [],
                    Revoked: false, NeedsReconfirm: false, PendingNewKinds: [],
                    UpdatedAtMs: nowMs, LastWakeAtMs: 0, RecentWakeTimestampsMs: [],
                    SubmittedProposalCount: 0, RejectedProposalCount: 0,
                    RuleSilences: new(StringComparer.Ordinal));
                list.Add(updated);
            }
            else
            {
                var cur = list[idx];
                var added = valid.Where(k => !cur.DeclaredKinds.Contains(k, StringComparer.Ordinal)).ToArray();
                var stillDeclaredConsented = cur.ConsentedKinds.Where(k => valid.Contains(k, StringComparer.Ordinal)).ToArray();
                var needsReconfirm = cur.ConsentedKinds.Length > 0 && added.Length > 0;
                updated = cur with
                {
                    AppName = appName,
                    PackageId = packageId,
                    DeclaredKinds = valid,
                    ConsentedKinds = stillDeclaredConsented,
                    NeedsReconfirm = needsReconfirm || cur.NeedsReconfirm,
                    PendingNewKinds = needsReconfirm ? added : cur.PendingNewKinds,
                    UpdatedAtMs = nowMs,
                };
                list[idx] = updated;
            }
            ledger = ledger with { Consents = [.. list] };
            SaveLedgerLocked();
            return updated;
        }
    }

    /// <summary>Owner grants or updates event consent in trusted UI; delivers an immediate state snapshot (no backfill during disabled period).</summary>
    public async Task<(PersistedEventConsent Consent, bool SnapshotDelivered)> GrantConsentAsync(
        string appKey, string appName, string packageId, IReadOnlyList<string> declaredKinds,
        IReadOnlyList<string> consentedKinds, IReadOnlyList<string>? excludedProjects,
        CancellationToken token = default)
    {
        PersistedEventConsent consent;
        EventSnapshotState? snap = null;
        lock (gate)
        {
            SyncAppDeclaration(appKey, appName, packageId, declaredKinds);
            var list = ledger.Consents.ToList();
            var idx = list.FindIndex(c => c.AppKey == appKey);
            var cur = list[idx];
            var allowed = consentedKinds.Where(k => cur.DeclaredKinds.Contains(k, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal).ToArray();
            var excluded = (excludedProjects ?? []).Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.Ordinal).ToArray();
            var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            consent = cur with
            {
                ConsentedKinds = allowed,
                ExcludedProjects = excluded,
                Revoked = false,
                NeedsReconfirm = false,
                PendingNewKinds = [],
                UpdatedAtMs = nowMs,
            };
            list[idx] = consent;
            ledger = ledger with { Consents = [.. list] };
            if (allowed.Length > 0 && snapshotBuilder != null)
                snap = snapshotBuilder(appKey, excluded);
            SaveLedgerLocked();
        }

        if (snap != null && consent.ConsentedKinds.Length > 0)
        {
            var delivered = await DeliverBatchInternalAsync(appKey, [], snap, droppedCount: 0, bypassCooldown: true, token).ConfigureAwait(false);
            return (consent, delivered);
        }
        return (consent, false);
    }

    /// <summary>R-100. Revokes consent immediately, voids undelivered outbox, cancels wakes and voids open proposals.</summary>
    public PersistedEventConsent? RevokeConsent(string appKey, bool voidOpenProposals = false)
    {
        lock (gate)
        {
            var list = ledger.Consents.ToList();
            var idx = list.FindIndex(c => c.AppKey == appKey);
            if (idx < 0) return null;
            var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var updated = list[idx] with
            {
                Revoked = true,
                ConsentedKinds = [],
                NeedsReconfirm = false,
                PendingNewKinds = [],
                UpdatedAtMs = nowMs,
            };
            list[idx] = updated;
            var outbox = new Dictionary<string, HostEventEnvelope[]>(ledger.Outbox, StringComparer.Ordinal);
            outbox.Remove(appKey);
            var wakes = ledger.Wakes.Where(w => w.AppKey != appKey).ToArray();
            var proposals = voidOpenProposals
                ? ledger.Proposals.Select(p => p.AppKey == appKey && p.Status == "open" ? p with { Status = "withdrawn" } : p).ToArray()
                : ledger.Proposals;
            ledger = ledger with { Consents = [.. list], Outbox = outbox, Wakes = wakes, Proposals = proposals };
            SaveLedgerLocked();
            return updated;
        }
    }

    /// <summary>Called when an app is disabled or uninstalled: immediately stops waking and voids open proposals.</summary>
    public void OnAppStopped(string appKey, bool uninstalled)
    {
        lock (gate)
        {
            var outbox = new Dictionary<string, HostEventEnvelope[]>(ledger.Outbox, StringComparer.Ordinal);
            outbox.Remove(appKey);
            var wakes = uninstalled ? ledger.Wakes.Where(w => w.AppKey != appKey).ToArray() : ledger.Wakes;
            var proposals = ledger.Proposals
                .Select(p => p.AppKey == appKey && p.Status == "open" ? p with { Status = "withdrawn" } : p)
                .ToArray();
            ledger = ledger with { Outbox = outbox, Wakes = wakes, Proposals = proposals };
            SaveLedgerLocked();
        }
    }

    /// <summary>R-100. Publishes one content-free event derived from authoritative records to all eligible consented apps.
    /// Incognito sessions produce zero events.</summary>
    public string? EmitEvent(HostEventEnvelope envelope, bool isIncognito, string? targetAppKey = null)
    {
        if (isIncognito) return null;
        if (!EventCatalogDecisions.NameToKind.TryGetValue(envelope.Kind, out var kind)) return null;

        lock (gate)
        {
            var seq = ledger.NextEventSeq;
            var eventId = string.IsNullOrWhiteSpace(envelope.EventId) ? $"evt-{seq}" : envelope.EventId;
            var normalized = envelope with
            {
                EventId = eventId,
                OccurredAtMs = envelope.OccurredAtMs > 0 ? envelope.OccurredAtMs : clock.GetUtcNow().ToUnixTimeMilliseconds(),
            };
            var outbox = new Dictionary<string, HostEventEnvelope[]>(ledger.Outbox, StringComparer.Ordinal);
            var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var enqueued = false;

            foreach (var c in ledger.Consents)
            {
                if (targetAppKey != null && c.AppKey != targetAppKey) continue;
                var runtime = appRuntimeCheck?.Invoke(c.AppKey) ?? (true, "idle");
                var kinds = c.ConsentedKinds
                    .Select(k => EventCatalogDecisions.NameToKind.TryGetValue(k, out var ek) ? (HostEventKind?)ek : null)
                    .OfType<HostEventKind>()
                    .ToHashSet();
                var model = new EventConsentModel(runtime.Active, c.Revoked, c.NeedsReconfirm, kinds,
                    new HashSet<string>(c.ExcludedProjects, StringComparer.Ordinal));
                if (!EventCatalogDecisions.CanDeliver(model, kind, normalized.ProjectKey, isIncognito: false))
                    continue;

                var list = outbox.TryGetValue(c.AppKey, out var existing)
                    ? existing.Where(e => nowMs - e.OccurredAtMs <= OutboxTtlMs).ToList()
                    : [];
                list.Add(normalized);
                outbox[c.AppKey] = [.. list];
                enqueued = true;
            }

            ledger = ledger with { NextEventSeq = seq + 1, Outbox = outbox };
            if (enqueued) SaveLedgerLocked();
            return eventId;
        }
    }

    /// <summary>Fires due scheduled wakes and flushes eligible outbox batches to workers (respecting 1m batch / 5m cooldown unless forced).</summary>
    public async Task<int> FlushDueAsync(bool ignoreTimingWindows = false, CancellationToken token = default)
    {
        var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        // 1. Convert due scheduled wakes into wake.scheduled events.
        List<PersistedWakeRecord> dueWakes;
        lock (gate)
        {
            dueWakes = ledger.Wakes.Where(w => w.FireAtMs <= nowMs).ToList();
            if (dueWakes.Count > 0)
            {
                var remaining = ledger.Wakes.Where(w => w.FireAtMs > nowMs).ToArray();
                ledger = ledger with { Wakes = remaining };
                SaveLedgerLocked();
            }
        }
        foreach (var wake in dueWakes)
        {
            EmitEvent(new HostEventEnvelope(
                EventId: $"wake-{wake.WakeId}-{wake.FireAtMs}",
                Kind: "wake.scheduled",
                OccurredAtMs: nowMs,
                Pointer: wake.Pointer), isIncognito: false, targetAppKey: wake.AppKey);
        }

        // 2. Expire old proposals.
        ExpireProposals(nowMs);

        // 3. Deliver due outboxes per app.
        string[] candidateApps;
        lock (gate)
        {
            candidateApps = ledger.Outbox.Where(kv => kv.Value.Length > 0).Select(kv => kv.Key).ToArray();
        }
        var deliveredBatches = 0;
        foreach (var appKey in candidateApps)
        {
            List<HostEventEnvelope> batch;
            int dropped = 0;
            EventSnapshotState? overflowSnapshot = null;
            lock (gate)
            {
                var consent = ledger.Consents.FirstOrDefault(c => c.AppKey == appKey);
                if (consent == null || consent.Revoked || consent.NeedsReconfirm) continue;
                if (!ledger.Outbox.TryGetValue(appKey, out var queue) || queue.Length == 0) continue;

                // Enforce 7-day TTL and 1000-item retention cap.
                var fresh = queue.Where(e => nowMs - e.OccurredAtMs <= OutboxTtlMs).ToList();
                dropped += queue.Length - fresh.Count;
                if (fresh.Count > MaxOutboxPerApp)
                {
                    var overflow = fresh.Count - MaxOutboxPerApp;
                    dropped += overflow;
                    fresh.RemoveRange(0, overflow);
                }
                if (dropped > 0 && snapshotBuilder != null)
                    overflowSnapshot = snapshotBuilder(appKey, consent.ExcludedProjects);

                if (!ignoreTimingWindows)
                {
                    if (consent.LastWakeAtMs > 0 && nowMs - consent.LastWakeAtMs < WakeCooldownMs) continue;
                    if (fresh.Count > 0 && nowMs - fresh[0].OccurredAtMs < BatchWindowMs) continue;
                }

                // Cap single batch to 100 events and 64 KiB serialized payload.
                batch = [];
                var approxBytes = 512;
                foreach (var item in fresh)
                {
                    if (batch.Count >= MaxBatchEvents) break;
                    var itemBytes = JsonSerializer.SerializeToUtf8Bytes(item, CoreJsonContext.Strict.HostEventEnvelope).Length + 4;
                    if (batch.Count > 0 && approxBytes + itemBytes > MaxBatchBytes) break;
                    batch.Add(item);
                    approxBytes += itemBytes;
                }
            }

            if (batch.Count == 0 && overflowSnapshot == null) continue;
            var ok = await DeliverBatchInternalAsync(appKey, [.. batch], overflowSnapshot, dropped, ignoreTimingWindows, token).ConfigureAwait(false);
            if (ok) deliveredBatches++;
        }
        return deliveredBatches;
    }

    private async Task<bool> DeliverBatchInternalAsync(
        string appKey,
        HostEventEnvelope[] events,
        EventSnapshotState? snapshot,
        int droppedCount,
        bool bypassCooldown,
        CancellationToken token)
    {
        Func<string, WorkerEventBatchPayload, CancellationToken, Task<WorkerEventReply?>>? invoker;
        lock (gate) invoker = workerInvoker;
        if (invoker == null) return false;

        var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var batchPayload = new WorkerEventBatchPayload(
            BatchId: $"batch-{nowMs}-{events.FirstOrDefault()?.EventId ?? "snap"}",
            SentAtMs: nowMs,
            DroppedCount: droppedCount,
            Snapshot: snapshot,
            Events: events);

        // Record pointers sent to this app BEFORE invoking (so worker reply referencing them passes R-101 check).
        lock (gate)
        {
            var ptrMap = new Dictionary<string, string[]>(ledger.DeliveredPointers, StringComparer.Ordinal);
            var ptrSet = ptrMap.TryGetValue(appKey, out var existing)
                ? new HashSet<string>(existing, StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in events) if (!string.IsNullOrWhiteSpace(e.Pointer)) ptrSet.Add(e.Pointer);
            if (snapshot != null)
            {
                foreach (var e in snapshot.OpenBoardCards.Concat(snapshot.WaitingSessions)
                             .Concat(snapshot.UncheckedEditedSessions).Concat(snapshot.UnresolvedChecks))
                    if (!string.IsNullOrWhiteSpace(e.Pointer)) ptrSet.Add(e.Pointer);
            }
            ptrMap[appKey] = ptrSet.Take(2048).ToArray();
            ledger = ledger with { DeliveredPointers = ptrMap };
            SaveLedgerLocked();
        }

        WorkerEventReply? reply;
        try
        {
            reply = await invoker(appKey, batchPayload, token).ConfigureAwait(false);
        }
        catch
        {
            // R-40 exception: leave events in outbox so they will be redelivered with the exact same eventIds!
            return false;
        }

        // Remove acknowledged events from outbox and process the 3 allowed reply kinds (R-39 exception).
        var newProposalsForNotify = new List<(NotificationKind, string?)>();
        var objectChangesToEmit = new List<HostEventEnvelope>();
        lock (gate)
        {
            var deliveredIds = events.Select(e => e.EventId).ToHashSet(StringComparer.Ordinal);
            var outbox = new Dictionary<string, HostEventEnvelope[]>(ledger.Outbox, StringComparer.Ordinal);
            if (outbox.TryGetValue(appKey, out var curQueue))
                outbox[appKey] = curQueue.Where(e => !deliveredIds.Contains(e.EventId)).ToArray();

            var consents = ledger.Consents.ToList();
            var cIdx = consents.FindIndex(c => c.AppKey == appKey);
            if (cIdx >= 0)
            {
                var c = consents[cIdx];
                var recent = c.RecentWakeTimestampsMs.Where(ts => nowMs - ts <= SevenDaysMs).Append(nowMs).ToArray();
                consents[cIdx] = c with { LastWakeAtMs = nowMs, RecentWakeTimestampsMs = recent };
            }
            ledger = ledger with { Outbox = outbox, Consents = [.. consents] };

            if (reply != null)
            {
                ProcessReplyLocked(appKey, reply, nowMs, newProposalsForNotify, objectChangesToEmit);
            }
            SaveLedgerLocked();
        }

        // Re-emit authorized app.object_changed events reported by worker (e.g. Shiye manuscripts/notes).
        foreach (var chg in objectChangesToEmit)
            EmitEvent(chg, isIncognito: false);

        if (notifications != null && newProposalsForNotify.Count > 0)
            await notifications.NotifyBatchAsync(newProposalsForNotify, token).ConfigureAwait(false);

        return true;
    }

    private void ProcessReplyLocked(
        string appKey,
        WorkerEventReply reply,
        long nowMs,
        List<(NotificationKind, string?)> notifyList,
        List<HostEventEnvelope> objectChangesToEmit)
    {
        var consents = ledger.Consents.ToList();
        var cIdx = consents.FindIndex(c => c.AppKey == appKey);
        if (cIdx < 0) return;
        var consent = consents[cIdx];

        // 1. Withdraw proposals the app reports are already resolved.
        var proposals = ledger.Proposals.ToList();
        if (reply.WithdrawProposalKeys is { Length: > 0 })
        {
            var keys = reply.WithdrawProposalKeys
                .Select(k => k.StartsWith("*|", StringComparison.Ordinal) ? appKey + k[1..] : k)
                .ToHashSet(StringComparer.Ordinal);
            for (var i = 0; i < proposals.Count; i++)
            {
                if (proposals[i].AppKey == appKey && proposals[i].Status == "open" &&
                    (keys.Contains(proposals[i].IdentityKey) || keys.Contains(proposals[i].ProposalId)))
                {
                    proposals[i] = proposals[i] with { Status = "withdrawn" };
                }
            }
        }

        // 2. Validate and accept/reject submitted proposals (R-101).
        var loopAlerts = ledger.LoopAlerts.ToList();
        var deliveredPtrs = ledger.DeliveredPointers.TryGetValue(appKey, out var dp)
            ? new HashSet<string>(dp, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var rejectedKeys = ledger.RejectedIdentityKeys.ToHashSet(StringComparer.Ordinal);

        if (reply.Proposals is { Length: > 0 })
        {
            foreach (var sub in reply.Proposals)
            {
                var idKey = string.IsNullOrWhiteSpace(sub.RuleId) || string.IsNullOrWhiteSpace(sub.TargetPointer) || string.IsNullOrWhiteSpace(sub.LastEventId)
                    ? ""
                    : $"{appKey}|{sub.RuleId}|{sub.TargetPointer}|{sub.LastEventId}";

                // Dedup already-open proposal with identical identity key (R-40 redelivery idempotency).
                if (!string.IsNullOrEmpty(idKey) && proposals.Any(p => p.IdentityKey == idKey && p.Status == "open"))
                    continue;

                var openCount = proposals.Count(p => p.AppKey == appKey && p.Status == "open");
                var pointers = sub.EvidencePointers ?? [];
                var allPtrsOk = pointers.Length is >= 1 and <= 8 &&
                    pointers.All(ptr => !string.IsNullOrWhiteSpace(ptr) &&
                        (deliveredPtrs.Contains(ptr) || (appOwnsPointer?.Invoke(appKey, ptr) ?? false)));
                var validDest = EventCatalogDecisions.NameToDestination.ContainsKey(sub.Destination ?? "");

                var candidate = new ProposalCandidateModel(
                    HasIdentityKey: !string.IsNullOrEmpty(idKey),
                    TitleLen: (sub.Title ?? "").Trim().Length,
                    EvidenceCount: pointers.Length,
                    AllPointersAuthorized: allPtrsOk,
                    DraftLen: (sub.Draft ?? "").Length,
                    ConsequenceLen: (sub.Consequence ?? "").Trim().Length,
                    ExpiryDays: sub.ExpiryDays,
                    ValidDestination: validDest,
                    AlreadyRejectedSameKey: !string.IsNullOrEmpty(idKey) && rejectedKeys.Contains(idKey),
                    OriginRound: sub.OriginRound);

                var verdict = EventCatalogDecisions.ValidateProposal(candidate);
                if (verdict == ProposalValidationOutcome.RejectedLoopLimitWithAlert)
                {
                    consent = consent with { RejectedProposalCount = consent.RejectedProposalCount + 1 };
                    var alertId = $"loop-{appKey}-{sub.OriginProposalId ?? sub.TargetPointer}";
                    if (loopAlerts.All(a => a.AlertId != alertId))
                    {
                        loopAlerts.Add(new LoopAlertRecord(
                            alertId, appKey, consent.AppName, sub.OriginProposalId ?? "unknown", sub.TargetPointer ?? "", nowMs));
                    }
                    continue;
                }
                if (verdict != ProposalValidationOutcome.Accepted || openCount >= MaxOpenProposalsPerApp)
                {
                    consent = consent with { RejectedProposalCount = consent.RejectedProposalCount + 1 };
                    continue;
                }

                var ruleMuted = consent.RuleSilences.TryGetValue(sub.RuleId, out var rs) && rs.Muted;
                var proposalId = $"prop-{nowMs}-{proposals.Count + 1}";
                var accepted = new PersistedProposal(
                    ProposalId: proposalId,
                    IdentityKey: idKey,
                    AppKey: appKey,
                    AppName: consent.AppName,
                    RuleId: sub.RuleId,
                    TargetPointer: sub.TargetPointer ?? "",
                    LastEventId: sub.LastEventId,
                    Title: (sub.Title ?? "").Trim(),
                    EvidencePointers: pointers,
                    Draft: sub.Draft ?? "",
                    Consequence: (sub.Consequence ?? "").Trim(),
                    CreatedAtMs: nowMs,
                    ExpiresAtMs: nowMs + sub.ExpiryDays * 86_400_000L,
                    Destination: sub.Destination ?? "",
                    OfficeId: sub.OfficeId,
                    Status: "open",
                    OriginProposalId: sub.OriginProposalId,
                    OriginRound: sub.OriginRound,
                    MutedNotification: ruleMuted);
                proposals.Add(accepted);
                consent = consent with { SubmittedProposalCount = consent.SubmittedProposalCount + 1 };
                if (!ruleMuted)
                    notifyList.Add((NotificationKind.Proposal, accepted.Title));
            }
        }

        // 3. Schedule wakes (5m..30d, max 100/app, pointer must be previously seen or owned).
        var wakes = ledger.Wakes.ToList();
        if (reply.ScheduleWakes is { Length: > 0 })
        {
            foreach (var w in reply.ScheduleWakes)
            {
                if (string.IsNullOrWhiteSpace(w.WakeId) || string.IsNullOrWhiteSpace(w.Pointer)) continue;
                var delay = w.FireAtMs - nowMs;
                if (delay < MinWakeDelayMs || delay > MaxWakeDelayMs) continue;
                if (!deliveredPtrs.Contains(w.Pointer) && !(appOwnsPointer?.Invoke(appKey, w.Pointer) ?? false)) continue;
                var existingIdx = wakes.FindIndex(x => x.AppKey == appKey && x.WakeId == w.WakeId);
                if (existingIdx >= 0)
                {
                    wakes[existingIdx] = new PersistedWakeRecord(appKey, w.WakeId, w.FireAtMs, w.Pointer, w.ReasonTag, nowMs);
                }
                else if (wakes.Count(x => x.AppKey == appKey) < MaxWakesPerApp)
                {
                    wakes.Add(new PersistedWakeRecord(appKey, w.WakeId, w.FireAtMs, w.Pointer, w.ReasonTag, nowMs));
                }
            }
        }

        // 4. App self-reported object changes (only pointers owned by this app).
        if (reply.ChangedObjects is { Length: > 0 })
        {
            foreach (var obj in reply.ChangedObjects)
            {
                if (obj.ChangeKind is not ("added" or "updated" or "deleted")) continue;
                if (string.IsNullOrWhiteSpace(obj.Pointer)) continue;
                if (!(appOwnsPointer?.Invoke(appKey, obj.Pointer) ?? false)) continue;
                objectChangesToEmit.Add(new HostEventEnvelope(
                    EventId: "",
                    Kind: "app.object_changed",
                    OccurredAtMs: nowMs,
                    Pointer: obj.Pointer,
                    ObjectChangeKind: obj.ChangeKind));
            }
        }

        consents[cIdx] = consent;
        ledger = ledger with
        {
            Consents = [.. consents],
            Proposals = [.. proposals],
            Wakes = [.. wakes],
            LoopAlerts = [.. loopAlerts],
        };
    }

    /// <summary>R-101. Atomic CAS approve: two windows clicking approve simultaneously succeed at most once.
    /// Does NOT execute directly; returns the validated destination and next origin round for trusted Host entry.</summary>
    public ProposalDecisionResult ApproveProposal(string proposalId, string? editedDraft = null)
    {
        lock (gate)
        {
            var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            ExpireProposalsLocked(nowMs);
            var list = ledger.Proposals.ToList();
            var idx = list.FindIndex(p => p.ProposalId == proposalId);
            if (idx < 0) return new(false, "missing", proposalId, "", null, null, null, 0, "NOT_FOUND");
            var cur = list[idx];
            if (cur.Status != "open") return new(false, cur.Status, proposalId, cur.Destination, cur.TargetPointer, null, cur.OriginProposalId, cur.OriginRound, "ALREADY_HANDLED");

            var draft = editedDraft != null && editedDraft.Length <= 4000 ? editedDraft : cur.Draft;
            list[idx] = cur with { Status = "approved", Draft = draft };
            // Reset consecutive rejection streak on approval.
            var consents = ledger.Consents.ToList();
            var cIdx = consents.FindIndex(c => c.AppKey == cur.AppKey);
            if (cIdx >= 0 && consents[cIdx].RuleSilences.ContainsKey(cur.RuleId))
            {
                var map = new Dictionary<string, RuleSilenceModel>(consents[cIdx].RuleSilences, StringComparer.Ordinal)
                {
                    [cur.RuleId] = new(0, consents[cIdx].RuleSilences[cur.RuleId].Muted),
                };
                consents[cIdx] = consents[cIdx] with { RuleSilences = map };
            }
            ledger = ledger with { Proposals = [.. list], Consents = [.. consents] };
            SaveLedgerLocked();
            var originId = cur.OriginProposalId ?? cur.ProposalId;
            return new(true, "approved", cur.ProposalId, cur.Destination, cur.TargetPointer, draft, originId, cur.OriginRound + 1);
        }
    }

    /// <summary>R-101. Rejects a proposal: archives identity key so same batch won't re-submit, and mutes rule after 2 consecutive rejections.</summary>
    public ProposalDecisionResult RejectProposal(string proposalId)
    {
        lock (gate)
        {
            var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            ExpireProposalsLocked(nowMs);
            var list = ledger.Proposals.ToList();
            var idx = list.FindIndex(p => p.ProposalId == proposalId);
            if (idx < 0) return new(false, "missing", proposalId, "", null, null, null, 0, "NOT_FOUND");
            var cur = list[idx];
            if (cur.Status != "open") return new(false, cur.Status, proposalId, cur.Destination, cur.TargetPointer, null, cur.OriginProposalId, cur.OriginRound, "ALREADY_HANDLED");

            list[idx] = cur with { Status = "rejected" };
            var rejectedKeys = ledger.RejectedIdentityKeys.Append(cur.IdentityKey).Distinct(StringComparer.Ordinal).ToArray();
            var consents = ledger.Consents.ToList();
            var cIdx = consents.FindIndex(c => c.AppKey == cur.AppKey);
            if (cIdx >= 0)
            {
                var map = new Dictionary<string, RuleSilenceModel>(consents[cIdx].RuleSilences, StringComparer.Ordinal);
                var prev = map.TryGetValue(cur.RuleId, out var st) ? st : new RuleSilenceModel(0, false);
                map[cur.RuleId] = EventCatalogDecisions.RecordRejection(prev);
                consents[cIdx] = consents[cIdx] with { RuleSilences = map };
            }
            ledger = ledger with { Proposals = [.. list], RejectedIdentityKeys = rejectedKeys, Consents = [.. consents] };
            SaveLedgerLocked();
            return new(true, "rejected", cur.ProposalId, cur.Destination, cur.TargetPointer, null, cur.OriginProposalId, cur.OriginRound);
        }
    }

    public bool UnmuteRule(string appKey, string ruleId)
    {
        lock (gate)
        {
            var consents = ledger.Consents.ToList();
            var idx = consents.FindIndex(c => c.AppKey == appKey);
            if (idx < 0) return false;
            var map = new Dictionary<string, RuleSilenceModel>(consents[idx].RuleSilences, StringComparer.Ordinal)
            {
                [ruleId] = new(0, false),
            };
            consents[idx] = consents[idx] with { RuleSilences = map };
            ledger = ledger with { Consents = [.. consents] };
            SaveLedgerLocked();
            return true;
        }
    }

    public PersistedProposal[] ListOpenProposals()
    {
        lock (gate)
        {
            ExpireProposalsLocked(clock.GetUtcNow().ToUnixTimeMilliseconds());
            return ledger.Proposals.Where(p => p.Status == "open").ToArray();
        }
    }

    public LoopAlertRecord[] ListLoopAlerts()
    {
        lock (gate) return [.. ledger.LoopAlerts];
    }

    public bool DismissLoopAlert(string alertId)
    {
        lock (gate)
        {
            var next = ledger.LoopAlerts.Where(a => a.AlertId != alertId).ToArray();
            if (next.Length == ledger.LoopAlerts.Length) return false;
            ledger = ledger with { LoopAlerts = next };
            SaveLedgerLocked();
            return true;
        }
    }

    /// <summary>Diagnostics for application management UI and <c>./lg why event [app]</c>.</summary>
    public AppEventDiagnosticsView[] Diagnostics()
    {
        lock (gate)
        {
            var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            ExpireProposalsLocked(nowMs);
            return ledger.Consents.Select(c =>
            {
                var rt = appRuntimeCheck?.Invoke(c.AppKey) ?? (true, "idle");
                var outboxCount = ledger.Outbox.TryGetValue(c.AppKey, out var q) ? q.Length : 0;
                var wakes7d = c.RecentWakeTimestampsMs.Count(ts => nowMs - ts <= SevenDaysMs);
                var openProps = ledger.Proposals.Count(p => p.AppKey == c.AppKey && p.Status == "open");
                var schedWakes = ledger.Wakes.Count(w => w.AppKey == c.AppKey);
                var muted = c.RuleSilences.Where(kv => kv.Value.Muted).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToArray();
                string? why = null;
                if (!rt.Active) why = "应用未在运行（已停用、需修复或已卸载）";
                else if (rt.WorkerState == "held") why = "后台程序停在「起不来」，请在应用管理点击重试";
                else if (c.Revoked) why = "用户已撤回该应用的事件订阅同意";
                else if (c.NeedsReconfirm) why = $"升级新增了事件种类（{string.Join("、", c.PendingNewKinds)}），待重新确认";
                else if (c.ConsentedKinds.Length == 0) why = "尚未同意任何事件种类";
                else if (c.LastWakeAtMs > 0 && nowMs - c.LastWakeAtMs < WakeCooldownMs) why = "仍在 5 分钟叫醒冷却期内";
                else if (outboxCount == 0) why = "当前没有待送达的事件";
                return new AppEventDiagnosticsView(
                    c.AppKey, c.AppName, c.PackageId, c.DeclaredKinds, c.ConsentedKinds, c.ExcludedProjects,
                    c.Revoked, c.NeedsReconfirm, c.PendingNewKinds, outboxCount, schedWakes, openProps,
                    wakes7d, c.SubmittedProposalCount, c.RejectedProposalCount, muted, why);
            }).ToArray();
        }
    }

    private void ExpireProposals(long nowMs)
    {
        lock (gate)
        {
            if (ExpireProposalsLocked(nowMs)) SaveLedgerLocked();
        }
    }

    private bool ExpireProposalsLocked(long nowMs)
    {
        var changed = false;
        var list = ledger.Proposals.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Status == "open" && list[i].ExpiresAtMs <= nowMs)
            {
                list[i] = list[i] with { Status = "expired" };
                changed = true;
            }
        }
        if (changed) ledger = ledger with { Proposals = [.. list] };
        return changed;
    }

    private EventCatalogLedger LoadLedger()
    {
        var path = Path.Combine(home, LedgerFile);
        if (!File.Exists(path))
            return EmptyLedger();
        try
        {
            var loaded = DevelopmentProfile.Load<EventCatalogLedger>(home, LedgerFile, 4 * 1024 * 1024);
            if (loaded.Schema == 1) { readable = true; return loaded; }
            readable = false;
            return EmptyLedger();
        }
        catch
        {
            readable = false;
            return EmptyLedger();
        }
    }

    private static EventCatalogLedger EmptyLedger() => new(
        Schema: 1, Revision: 0, NextEventSeq: 1,
        Consents: [], Outbox: new(StringComparer.Ordinal), DeliveredPointers: new(StringComparer.Ordinal),
        Wakes: [], Proposals: [], RejectedIdentityKeys: [], LoopAlerts: []);

    private void SaveLedgerLocked()
    {
        if (!readable) return; // Never overwrite a damaged file.
        ledger = ledger with { Revision = ledger.Revision + 1 };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(ledger, CoreJsonContext.Strict.EventCatalogLedger);
        if (storage != null) storage.Save(() => { DevelopmentProfile.Write(home, LedgerFile, bytes); return true; });
        else DevelopmentProfile.Write(home, LedgerFile, bytes);
    }
}
