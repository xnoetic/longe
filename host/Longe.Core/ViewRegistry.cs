using System.Security.Cryptography;

namespace Longe.Core;

// Host S-10 & Workbench R-15. Single source of truth for detached system view states and transitions.
// Directly mirrors Formal.Views (formal/Formal/Views.lean) and is exhaustively replayed by Formal.Replay.Tests.
public enum ViewPhase
{
    Pending,
    Active,
    Closed,
    Revoked
}

public enum ViewAction
{
    Attach,
    Close,
    Revoke,
    Deliver
}

public enum ViewOutcome
{
    Accepted,
    AlreadyActive,
    DeniedNotAttached,
    DeniedClosed,
    DeniedRevoked,
    StaleRevoked
}

public static class ViewLifecycle
{
    public static bool IsTerminal(ViewPhase phase) => phase is ViewPhase.Closed or ViewPhase.Revoked;
    public static bool IsDisplayed(ViewPhase phase) => phase == ViewPhase.Active;

    public static string Name(ViewPhase phase) => phase switch
    {
        ViewPhase.Pending => "pending",
        ViewPhase.Active => "active",
        ViewPhase.Closed => "closed",
        ViewPhase.Revoked => "revoked",
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, null)
    };

    public static string Name(ViewOutcome outcome) => outcome switch
    {
        ViewOutcome.Accepted => "accepted",
        ViewOutcome.AlreadyActive => "alreadyActive",
        ViewOutcome.DeniedNotAttached => "deniedNotAttached",
        ViewOutcome.DeniedClosed => "deniedClosed",
        ViewOutcome.DeniedRevoked => "deniedRevoked",
        ViewOutcome.StaleRevoked => "staleRevoked",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
    };

    public static ViewPhase ParsePhase(string value) => value switch
    {
        "pending" => ViewPhase.Pending,
        "active" => ViewPhase.Active,
        "closed" => ViewPhase.Closed,
        "revoked" => ViewPhase.Revoked,
        _ => throw new HostError("BAD_INPUT", 400)
    };

    public static ViewAction ParseAction(string value) => value switch
    {
        "attach" => ViewAction.Attach,
        "close" => ViewAction.Close,
        "revoke" => ViewAction.Revoke,
        "deliver" => ViewAction.Deliver,
        _ => throw new HostError("BAD_INPUT", 400)
    };

    // Matches Formal.Views.step exactly.
    public static (ViewPhase Next, ViewOutcome Outcome) Step(ViewPhase phase, ViewAction action, bool genMatch) =>
        (phase, action) switch
        {
            (ViewPhase.Pending, ViewAction.Attach) => genMatch
                ? (ViewPhase.Active, ViewOutcome.Accepted)
                : (ViewPhase.Revoked, ViewOutcome.StaleRevoked),
            (ViewPhase.Active, ViewAction.Attach) => genMatch
                ? (ViewPhase.Active, ViewOutcome.AlreadyActive)
                : (ViewPhase.Revoked, ViewOutcome.StaleRevoked),
            (ViewPhase.Closed, ViewAction.Attach) => (ViewPhase.Closed, ViewOutcome.DeniedClosed),
            (ViewPhase.Revoked, ViewAction.Attach) => (ViewPhase.Revoked, ViewOutcome.DeniedRevoked),

            (ViewPhase.Pending, ViewAction.Close) => (ViewPhase.Closed, ViewOutcome.Accepted),
            (ViewPhase.Active, ViewAction.Close) => (ViewPhase.Closed, ViewOutcome.Accepted),
            (ViewPhase.Closed, ViewAction.Close) => (ViewPhase.Closed, ViewOutcome.Accepted),
            (ViewPhase.Revoked, ViewAction.Close) => (ViewPhase.Revoked, ViewOutcome.DeniedRevoked),

            (ViewPhase.Pending, ViewAction.Revoke) => (ViewPhase.Revoked, ViewOutcome.Accepted),
            (ViewPhase.Active, ViewAction.Revoke) => (ViewPhase.Revoked, ViewOutcome.Accepted),
            (ViewPhase.Closed, ViewAction.Revoke) => (ViewPhase.Closed, ViewOutcome.DeniedClosed),
            (ViewPhase.Revoked, ViewAction.Revoke) => (ViewPhase.Revoked, ViewOutcome.Accepted),

            (ViewPhase.Pending, ViewAction.Deliver) => (ViewPhase.Pending, ViewOutcome.DeniedNotAttached),
            (ViewPhase.Active, ViewAction.Deliver) => genMatch
                ? (ViewPhase.Active, ViewOutcome.Accepted)
                : (ViewPhase.Revoked, ViewOutcome.StaleRevoked),
            (ViewPhase.Closed, ViewAction.Deliver) => (ViewPhase.Closed, ViewOutcome.DeniedClosed),
            (ViewPhase.Revoked, ViewAction.Deliver) => (ViewPhase.Revoked, ViewOutcome.DeniedRevoked),
            _ => throw new ArgumentOutOfRangeException(nameof(phase))
        };
}

// Opaque identifiers only. Host view metadata never stores user drafts, text, paths or credentials.
public sealed record ViewOpenRequest(string AppKey, string ObjectKind, string ObjectId,
    string? Workspace = null, int? Gap = null, string? HostAppKey = null, long? ConsentSerial = null);
public sealed record ViewCloseRequest(string? Reason = null);
public sealed record ViewSummary(string ViewId, string AppKey, string AppName, string ObjectKind,
    string ObjectId, string Workspace, long Generation, string Phase, string? Reason, int? Gap,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? HostAppKey = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    long? HostGeneration = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    long? ConsentSerial = null);
public sealed record ViewsSnapshot(int Pending, int Active, int Closed, int Revoked, ViewSummary[] Views);

// S-10 / R-15, M5 R-93 (D-71 point 8). Tracks Host-issued system and embedded module views in memory.
public sealed class ViewRegistry
{
    public const string TutorialAppKey = "host:tutorial";
    public const int MaxLiveViews = 64;
    public const int MaxLiveViewsPerApp = 8;
    private const int MaxRetainedClosed = 256;

    private sealed class Record
    {
        internal required string ViewId;
        internal required string AppKey;
        internal required string AppName;
        internal required string ObjectKind;
        internal required string ObjectId;
        internal required string Workspace;
        internal long Generation;
        internal ViewPhase Phase;
        internal string? Reason;
        internal int? Gap;
        internal string? HostAppKey;
        internal long? HostGeneration;
        internal long? ConsentSerial;
        internal long Sequence;

        internal ViewSummary Summary() => new(ViewId, AppKey, AppName, ObjectKind, ObjectId,
            Workspace, Generation, ViewLifecycle.Name(Phase), Reason, Gap,
            HostAppKey, HostGeneration, ConsentSerial);
    }

    private readonly Lock sync = new();
    private readonly Dictionary<string, Record> records = new(StringComparer.Ordinal);
    private long nextSequence;

    public static bool ValidViewId(string? id) =>
        id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower);

    public static bool ValidObjectId(string kind, string? id) => kind switch
    {
        "tutorial" => id is "cover" or "start" or "update" or "access" or "data" or "pending" or "agent" or "terms" or "lesson",
        "application" => id is { Length: 64 } && id.All(char.IsAsciiHexDigitLower),
        "session" or "tools" or "review" => id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower),
        // M5 R-91, R-93. Only replaceable workbench modules may mount embedded module views; terminal never can.
        "module" => id is "models" or "usage",
        _ => false
    };

    public static bool ValidWorkspace(string? workspace) =>
        string.IsNullOrEmpty(workspace) || (workspace is { Length: 32 or 64 } && workspace.All(char.IsAsciiHexDigitLower));

    public ViewSummary Register(string appKey, string appName, string objectKind, string objectId,
        string workspace, long generation, int? gap = null,
        string? hostAppKey = null, long? hostGeneration = null, long? consentSerial = null)
    {
        if (!ValidObjectId(objectKind, objectId) || !ValidWorkspace(workspace) || generation < 0)
            throw new HostError("BAD_INPUT", 400);
        if (objectKind == "tutorial" && gap is not (null or 0 or 10))
            throw new HostError("BAD_INPUT", 400);
        if (objectKind != "tutorial" && gap != null)
            throw new HostError("BAD_INPUT", 400);
        if (objectKind == "module" && (string.IsNullOrEmpty(hostAppKey) || hostGeneration is null or < 0 || consentSerial is null or < 0))
            throw new HostError("BAD_INPUT", 400);

        lock (sync)
        {
            var live = records.Values.Count(r => !ViewLifecycle.IsTerminal(r.Phase));
            var appLive = records.Values.Count(r => !ViewLifecycle.IsTerminal(r.Phase) &&
                string.Equals(r.AppKey, appKey, StringComparison.Ordinal));
            if (!WorkbenchModuleRules.CanOpenView(appLive, live, MaxLiveViewsPerApp, MaxLiveViews))
                throw new HostError("UNAVAILABLE", 429);
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var entry = new Record
            {
                ViewId = id,
                AppKey = appKey,
                AppName = appName,
                ObjectKind = objectKind,
                ObjectId = objectId,
                Workspace = workspace,
                Generation = generation,
                Phase = ViewPhase.Pending,
                Gap = gap,
                HostAppKey = hostAppKey,
                HostGeneration = hostGeneration,
                ConsentSerial = consentSerial,
                Sequence = ++nextSequence
            };
            records.Add(id, entry);
            TrimLocked();
            return entry.Summary();
        }
    }

    public (ViewSummary View, ViewOutcome Outcome) Attach(string viewId, Func<string, long?> liveGeneration,
        Func<ViewSummary, bool>? moduleAlive = null)
    {
        if (!ValidViewId(viewId)) throw new HostError("BAD_INPUT", 400);
        lock (sync)
        {
            if (!records.TryGetValue(viewId, out var entry)) throw new HostError("NO_VIEW", 404);
            var genMatch = MatchesLive(entry, liveGeneration, moduleAlive);
            var (next, outcome) = ViewLifecycle.Step(entry.Phase, ViewAction.Attach, genMatch);
            entry.Phase = next;
            if (outcome == ViewOutcome.StaleRevoked && entry.Reason == null)
                entry.Reason = entry.ObjectKind == "module" ? "module_binding_changed" : "generation_changed";
            return (entry.Summary(), outcome);
        }
    }

    public (ViewSummary View, ViewOutcome Outcome) Close(string viewId, string reason = "window_closed")
    {
        if (!ValidViewId(viewId)) throw new HostError("BAD_INPUT", 400);
        var cleanReason = reason is "window_closed" or "reattached" or "popup_blocked" or "ticket_limit" or "shutdown"
            ? reason : "window_closed";
        lock (sync)
        {
            if (!records.TryGetValue(viewId, out var entry)) throw new HostError("NO_VIEW", 404);
            var previous = entry.Phase;
            var (next, outcome) = ViewLifecycle.Step(entry.Phase, ViewAction.Close, true);
            entry.Phase = next;
            if (previous != ViewPhase.Closed && next == ViewPhase.Closed && entry.Reason == null)
                entry.Reason = cleanReason;
            return (entry.Summary(), outcome);
        }
    }

    public (ViewSummary View, ViewOutcome Outcome) Check(string viewId, Func<string, long?> liveGeneration,
        Func<ViewSummary, bool>? moduleAlive = null)
    {
        if (!ValidViewId(viewId)) throw new HostError("BAD_INPUT", 400);
        lock (sync)
        {
            if (!records.TryGetValue(viewId, out var entry)) throw new HostError("NO_VIEW", 404);
            var genMatch = MatchesLive(entry, liveGeneration, moduleAlive);
            var (next, outcome) = ViewLifecycle.Step(entry.Phase, ViewAction.Deliver, genMatch);
            entry.Phase = next;
            if (outcome == ViewOutcome.StaleRevoked && entry.Reason == null)
                entry.Reason = entry.ObjectKind == "module" ? "module_binding_changed" : "generation_changed";
            return (entry.Summary(), outcome);
        }
    }

    public int RevokeModuleViews(Func<ViewSummary, bool> stillValid, string reason = "module_binding_changed")
    {
        lock (sync)
        {
            var changed = 0;
            foreach (var entry in records.Values)
            {
                if (entry.ObjectKind != "module" || ViewLifecycle.IsTerminal(entry.Phase)) continue;
                if (stillValid(entry.Summary())) continue;
                var previous = entry.Phase;
                var (next, _) = ViewLifecycle.Step(entry.Phase, ViewAction.Revoke, false);
                entry.Phase = next;
                if (previous != ViewPhase.Revoked && next == ViewPhase.Revoked)
                {
                    entry.Reason ??= reason;
                    changed++;
                }
            }
            return changed;
        }
    }

    public int RevokeApp(string appKey, long? liveGeneration, string reason = "revoked")
    {
        lock (sync)
        {
            var changed = 0;
            foreach (var entry in records.Values)
            {
                if (!string.Equals(entry.AppKey, appKey, StringComparison.Ordinal)) continue;
                if (liveGeneration != null && entry.Generation == liveGeneration.Value) continue;
                var previous = entry.Phase;
                var (next, _) = ViewLifecycle.Step(entry.Phase, ViewAction.Revoke, false);
                entry.Phase = next;
                if (previous != ViewPhase.Revoked && next == ViewPhase.Revoked)
                {
                    entry.Reason ??= reason;
                    changed++;
                }
            }
            return changed;
        }
    }

    public void RevokeAll(string reason = "shutdown")
    {
        lock (sync)
        {
            foreach (var entry in records.Values)
            {
                var previous = entry.Phase;
                var (next, _) = ViewLifecycle.Step(entry.Phase, ViewAction.Revoke, false);
                entry.Phase = next;
                if (previous != ViewPhase.Revoked && next == ViewPhase.Revoked)
                    entry.Reason ??= reason;
            }
        }
    }

    public ViewSummary? Get(string viewId)
    {
        if (!ValidViewId(viewId)) throw new HostError("BAD_INPUT", 400);
        lock (sync) return records.TryGetValue(viewId, out var entry) ? entry.Summary() : null;
    }

    public ViewsSnapshot Snapshot()
    {
        lock (sync)
        {
            int pending = 0, active = 0, closed = 0, revoked = 0;
            foreach (var entry in records.Values)
            {
                switch (entry.Phase)
                {
                    case ViewPhase.Pending: pending++; break;
                    case ViewPhase.Active: active++; break;
                    case ViewPhase.Closed: closed++; break;
                    case ViewPhase.Revoked: revoked++; break;
                }
            }
            var live = records.Values
                .Where(r => !ViewLifecycle.IsTerminal(r.Phase))
                .OrderBy(r => r.Sequence)
                .Select(r => r.Summary())
                .ToArray();
            return new ViewsSnapshot(pending, active, closed, revoked, live);
        }
    }

    private static bool MatchesLive(Record entry, Func<string, long?> liveGeneration,
        Func<ViewSummary, bool>? moduleAlive = null)
    {
        if (entry.AppKey == TutorialAppKey) return entry.Generation == 0;
        var current = liveGeneration(entry.AppKey);
        if (current == null || current.Value != entry.Generation) return false;
        if (entry.ObjectKind == "module")
        {
            if (string.IsNullOrEmpty(entry.HostAppKey) || entry.HostGeneration == null || entry.ConsentSerial == null)
                return false;
            var hostGen = liveGeneration(entry.HostAppKey);
            if (hostGen == null || hostGen.Value != entry.HostGeneration.Value) return false;
            if (moduleAlive != null && !moduleAlive(entry.Summary())) return false;
        }
        return true;
    }

    private void TrimLocked()
    {
        var ended = records.Values.Where(r => ViewLifecycle.IsTerminal(r.Phase))
            .OrderBy(r => r.Sequence).ToArray();
        var overflow = ended.Length - MaxRetainedClosed;
        for (var i = 0; i < overflow; i++) records.Remove(ended[i].ViewId);
    }
}
