using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

// D-106, R-56, R-57, R-58 (#261). Pure decision rules mirrored in Formal/SessionOrganization.lean
// and replayed directly by Formal.Replay.Tests/SessionOrganizationFormalVectorTests.cs.
internal sealed record PreferredCandidate(
    string SessionId,
    bool Archived,
    bool Broken,
    bool Busy,
    bool Pending,
    DateTimeOffset Updated,
    bool HasPreferredTag,
    bool Visible = true);

internal static class SessionOrganizationRules
{
    /// <summary>R-56 §2. Single-workspace invariant with broken-member protection.</summary>
    internal static bool TryAcceptWorkspace(
        string? anchoredWorkspace,
        bool hasBrokenMember,
        string candidateWorkspace,
        out string? nextAnchored)
    {
        var anchored = string.IsNullOrEmpty(anchoredWorkspace) ? null : anchoredWorkspace;
        if (string.IsNullOrEmpty(candidateWorkspace))
        {
            nextAnchored = anchored;
            return true;
        }
        if (anchored != null)
        {
            if (string.Equals(anchored, candidateWorkspace, StringComparison.Ordinal))
            {
                nextAnchored = anchored;
                return true;
            }
            nextAnchored = anchored;
            return false;
        }
        if (hasBrokenMember)
        {
            nextAnchored = null;
            return false;
        }
        nextAnchored = candidateWorkspace;
        return true;
    }

    /// <summary>R-56 §5 (D-106). Backend enforcement for `@` session excerpt quoting.</summary>
    internal static bool CanReference(
        bool sourceTutorial,
        bool currentTutorial,
        bool sourceArchived,
        bool sourceReadOnly,
        bool currentArchived,
        bool currentReadOnly,
        string sourceWorkspace,
        string currentWorkspace,
        bool sameGroup,
        bool organizationBroken)
    {
        if (sourceTutorial != currentTutorial ||
            sourceArchived || sourceReadOnly ||
            currentArchived || currentReadOnly)
            return false;

        if (string.Equals(sourceWorkspace, currentWorkspace, StringComparison.Ordinal))
            return true;

        var sourceUnbound = string.IsNullOrEmpty(sourceWorkspace);
        var currentUnbound = string.IsNullOrEmpty(currentWorkspace);
        return !organizationBroken && sameGroup && (sourceUnbound != currentUnbound);
    }

    /// <summary>R-57 §3. Deterministic target resolution when clicking a collapsed group.</summary>
    internal static string? ResolvePreferredTarget(
        string? preferredTagId,
        IReadOnlyList<PreferredCandidate> members)
    {
        var active = members.Where(m => !m.Archived && !m.Broken).ToList();
        List<PreferredCandidate> pool;
        if (!string.IsNullOrEmpty(preferredTagId))
        {
            var preferred = active.Where(m => m.HasPreferredTag).ToList();
            pool = preferred.Count > 0 ? preferred : active;
        }
        else
        {
            pool = active;
        }

        if (pool.Count == 0)
            pool = members.Where(m => m.Visible && !m.Broken).ToList();

        if (pool.Count == 0)
            return null;

        var best = pool[0];
        for (var i = 1; i < pool.Count; i++)
        {
            if (IsBetter(pool[i], best))
                best = pool[i];
        }
        return best.SessionId;
    }

    private static bool IsBetter(PreferredCandidate a, PreferredCandidate b)
    {
        var aUrgent = a.Busy || a.Pending;
        var bUrgent = b.Busy || b.Pending;
        if (aUrgent != bUrgent) return aUrgent;
        if (a.Updated != b.Updated) return a.Updated > b.Updated;
        return string.CompareOrdinal(a.SessionId, b.SessionId) < 0;
    }
}

internal sealed record SessionTagRecord(string Id, string Name, int Order);

internal sealed record SessionGroupRecord(
    string Id,
    string Name,
    string? AnchoredWorkspace = null,
    string? PreferredTagId = null,
    bool Pinned = false,
    DateTimeOffset CreatedAt = default,
    DateTimeOffset UpdatedAt = default);

internal sealed record PendingIntentRecord(string GroupId, string[] TagIds);

internal sealed record OrganizationCatalogFile(
    int Version,
    long Revision,
    SessionTagRecord[] Tags,
    SessionGroupRecord[] Groups,
    Dictionary<string, string> Memberships,
    Dictionary<string, string[]> SessionTags,
    Dictionary<string, PendingIntentRecord> PendingIntents);

internal sealed record OrganizationSessionFact(
    string SessionId,
    string Workspace,
    bool Archived,
    bool Tutorial,
    bool Broken,
    bool Blank,
    bool Busy,
    bool Pending,
    DateTimeOffset Updated,
    DateTimeOffset? WorkspaceBoundAt = null);

internal sealed record ReconciledDetachment(string SessionId, string GroupId, string GroupName);

internal sealed record OrganizationSnapshot(
    long OrgRevision,
    bool OrganizationBroken,
    ReconciledDetachment[] ReconciledDetachments,
    SessionTagRecord[] Tags,
    SessionGroupRecord[] Groups,
    IReadOnlyDictionary<string, string> Memberships,
    IReadOnlyDictionary<string, string[]> SessionTags,
    IReadOnlyDictionary<string, PendingIntentRecord> PendingIntents);

internal sealed record GroupDisbandSnapshot(
    string GroupId,
    string Name,
    string? PreferredTagId = null,
    bool Pinned = false,
    string[]? MemberSessionIds = null,
    DateTimeOffset CreatedAt = default);

internal sealed record LinkProjectOrgSyncResult(
    bool Detached,
    string? DetachedFromGroupId,
    string? DetachedFromGroupName,
    bool GroupDisbanded,
    bool OrganizationSyncPending,
    long OrgRevision);

internal sealed record ForkOrgSyncResult(
    bool Attached,
    string? GroupId,
    string? GroupAttachSkipped,
    long OrgRevision);

internal sealed record SubmitOrgSyncResult(
    bool Promoted,
    string? GroupId,
    string[] TagsApplied,
    string? GroupAttachSkipped,
    long OrgRevision);

internal sealed record ArchiveMemberExpectation(string Session, long Expected);

internal sealed record ArchiveGroupValidation(
    bool Ok,
    string? ErrorCode,
    string[] BusySessions,
    string[] TargetSessions);

// D-106, R-56..R-58 (#261). Single-writer atomic catalog in <workbench-sessions-v1>/organization-v1.json.
// Never modifies .events logs; shares Journal's writer.lock and IStorageGate; distinguishes structural
// file corruption (read-only fallback without overwriting) from cross-file .events drift (deterministic reconcile).
internal sealed class SessionOrganization
{
    internal const string FileName = "organization-v1.json";
    internal const int CurrentVersion = 1;
    internal const int MaxFileBytes = 4 * 1024 * 1024;
    internal const int MaxTags = 64;
    internal const int MaxTagNameRunes = 24;
    internal const int MaxGroups = 500;
    internal const int MaxGroupNameRunes = 128;
    internal const int MaxMembersPerGroup = 50;
    internal const int MaxTagsPerSession = 5;
    private const long MaxRevision = 9007199254740991L;

    private readonly string directory;
    private readonly string filePath;
    private readonly Action ownWriter;
    private readonly IStorageGate storage;
    private readonly TimeProvider clock;
    private readonly HashSet<ReconciledDetachment> pendingNoticeDetachments = [];

    internal Action<string>? Fault { get; init; }
    internal string FilePath => filePath;

    internal SessionOrganization(string directory, Action ownWriter, IStorageGate storage, TimeProvider clock)
    {
        this.directory = Wire.Absolute(directory);
        this.filePath = Path.Combine(this.directory, FileName);
        this.ownWriter = ownWriter ?? throw new ArgumentNullException(nameof(ownWriter));
        this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
        this.clock = clock ?? TimeProvider.System;
    }

    internal static bool ValidOrgId(string? id) =>
        id is { Length: >= 16 and <= 64 } && id.All(char.IsAsciiHexDigitLower);

    internal static bool ValidWorkspaceId(string? ws) =>
        ws is { Length: >= 1 and <= 128 } && !ws.Any(char.IsControl);

    internal static string NormalizeTagName(string? raw)
    {
        if (raw == null) throw new DeskError("BAD_INPUT");
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Any(char.IsControl)) throw new DeskError("BAD_INPUT");
        var runes = trimmed.EnumerateRunes().Count();
        if (runes is < 1 or > MaxTagNameRunes) throw new DeskError("BAD_INPUT");
        _ = Wire.Utf8.GetByteCount(trimmed);
        return trimmed;
    }

    internal static string NormalizeGroupName(string? raw)
    {
        if (raw == null) throw new DeskError("BAD_INPUT");
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Any(char.IsControl)) throw new DeskError("BAD_INPUT");
        var runes = trimmed.EnumerateRunes().Count();
        if (runes is < 1 or > MaxGroupNameRunes) throw new DeskError("BAD_INPUT");
        _ = Wire.Utf8.GetByteCount(trimmed);
        return trimmed;
    }

    internal OrganizationSnapshot ReadSnapshot(
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions,
        bool persistReconcile = true,
        bool consumeDetachNotice = false)
    {
        var state = LoadAndReconcile(liveSessions, persistReconcile, excludePendingSession: null, out var detachments);
        if (detachments.Count > 0)
            pendingNoticeDetachments.UnionWith(detachments);

        ReconciledDetachment[] notice;
        if (consumeDetachNotice)
        {
            notice = pendingNoticeDetachments.ToArray();
            pendingNoticeDetachments.Clear();
        }
        else
        {
            notice = detachments.ToArray();
        }

        return ToSnapshot(state, notice);
    }

    internal bool CanReference(
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions,
        OrganizationSessionFact source,
        OrganizationSessionFact current)
    {
        var state = LoadAndReconcile(liveSessions, persistReconcile: false, excludePendingSession: null, out _);
        var sameGroup = !state.Broken &&
            state.Memberships.TryGetValue(source.SessionId, out var sg) &&
            state.Memberships.TryGetValue(current.SessionId, out var cg) &&
            string.Equals(sg, cg, StringComparison.Ordinal);

        return SessionOrganizationRules.CanReference(
            source.Tutorial,
            current.Tutorial,
            source.Archived,
            source.Broken,
            current.Archived,
            current.Broken,
            source.Workspace,
            current.Workspace,
            sameGroup,
            state.Broken);
    }

    internal string? ResolvePreferred(
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions,
        string groupId,
        Func<OrganizationSessionFact, bool>? visiblePredicate = null)
    {
        var state = LoadAndReconcile(liveSessions, persistReconcile: false, excludePendingSession: null, out _);
        if (state.Broken) return null;
        var group = state.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (group == null) return null;

        var candidates = new List<PreferredCandidate>();
        foreach (var (sid, gid) in state.Memberships)
        {
            if (!string.Equals(gid, groupId, StringComparison.Ordinal)) continue;
            if (!liveSessions.TryGetValue(sid, out var fact)) continue;
            var hasPref = group.PreferredTagId != null &&
                state.SessionTags.TryGetValue(sid, out var tids) &&
                tids.Contains(group.PreferredTagId, StringComparer.Ordinal);
            var visible = visiblePredicate?.Invoke(fact) ?? !fact.Archived;
            candidates.Add(new PreferredCandidate(
                fact.SessionId, fact.Archived, fact.Broken, fact.Busy, fact.Pending, fact.Updated, hasPref, visible));
        }
        return SessionOrganizationRules.ResolvePreferredTarget(group.PreferredTagId, candidates);
    }

    internal (SessionTagRecord Tag, long OrgRevision) CreateTag(
        long expectedRevision,
        string name,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions,
        string? explicitId = null)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        var clean = NormalizeTagName(name);
        if (state.Tags.Count >= MaxTags) throw new DeskError("LIMIT");
        if (state.Tags.Any(t => string.Equals(t.Name, clean, StringComparison.OrdinalIgnoreCase)))
            throw new DeskError("CONFLICT");

        var id = explicitId ?? Wire.Id();
        if (!ValidOrgId(id)) throw new DeskError("BAD_INPUT");
        if (state.Tags.Any(t => string.Equals(t.Id, id, StringComparison.Ordinal)))
            throw new DeskError("CONFLICT");

        var created = new SessionTagRecord(id, clean, state.Tags.Count);
        state.Tags.Add(created);
        Save(state);
        return (created, state.Revision);
    }

    internal (SessionTagRecord Tag, long OrgRevision) RenameTag(
        long expectedRevision,
        string tagId,
        string name,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        var idx = state.Tags.FindIndex(t => string.Equals(t.Id, tagId, StringComparison.Ordinal));
        if (idx < 0) throw new DeskError("BAD_INPUT");
        var clean = NormalizeTagName(name);
        if (state.Tags.Any(t => !string.Equals(t.Id, tagId, StringComparison.Ordinal) &&
            string.Equals(t.Name, clean, StringComparison.OrdinalIgnoreCase)))
            throw new DeskError("CONFLICT");

        var updated = state.Tags[idx] with { Name = clean };
        state.Tags[idx] = updated;
        Save(state);
        return (updated, state.Revision);
    }

    internal long ReorderTags(
        long expectedRevision,
        string[] tagIds,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        if (tagIds == null || tagIds.Length != state.Tags.Count) throw new DeskError("BAD_INPUT");
        var byId = state.Tags.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var reordered = new List<SessionTagRecord>(tagIds.Length);
        for (var i = 0; i < tagIds.Length; i++)
        {
            var id = tagIds[i];
            if (!byId.TryGetValue(id, out var tag) || !seen.Add(id))
                throw new DeskError("BAD_INPUT");
            reordered.Add(tag with { Order = i });
        }
        state.Tags.Clear();
        state.Tags.AddRange(reordered);
        NormalizeAllSessionTagOrder(state);
        Save(state);
        return state.Revision;
    }

    internal (long OrgRevision, int AffectedSessions) DeleteTag(
        long expectedRevision,
        string tagId,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        var removed = state.Tags.RemoveAll(t => string.Equals(t.Id, tagId, StringComparison.Ordinal));
        if (removed == 0) throw new DeskError("BAD_INPUT");

        ReindexTags(state);
        for (var i = 0; i < state.Groups.Count; i++)
        {
            if (string.Equals(state.Groups[i].PreferredTagId, tagId, StringComparison.Ordinal))
                state.Groups[i] = state.Groups[i] with { PreferredTagId = null, UpdatedAt = clock.GetUtcNow() };
        }

        var affected = 0;
        foreach (var sid in state.SessionTags.Keys.ToArray())
        {
            var list = state.SessionTags[sid];
            var next = list.Where(t => !string.Equals(t, tagId, StringComparison.Ordinal)).ToArray();
            if (next.Length != list.Length)
            {
                affected++;
                if (next.Length == 0) state.SessionTags.Remove(sid);
                else state.SessionTags[sid] = next;
            }
        }

        foreach (var sid in state.PendingIntents.Keys.ToArray())
        {
            var intent = state.PendingIntents[sid];
            var next = intent.TagIds.Where(t => !string.Equals(t, tagId, StringComparison.Ordinal)).ToArray();
            if (next.Length != intent.TagIds.Length)
                state.PendingIntents[sid] = intent with { TagIds = next };
        }

        Save(state);
        return (state.Revision, affected);
    }

    internal long SetSessionTags(
        long expectedRevision,
        string sessionId,
        string[] tagIds,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        Wire.RequireId(sessionId);
        if (!liveSessions.TryGetValue(sessionId, out var fact)) throw new DeskError("NO_SESSION");
        if (fact.Archived || fact.Tutorial || fact.Broken || fact.Blank)
            throw new DeskError("READ_ONLY");

        var ordered = ValidateAndOrderTagIds(state, tagIds);
        if (ordered.Length == 0) state.SessionTags.Remove(sessionId);
        else state.SessionTags[sessionId] = ordered;

        Save(state);
        return state.Revision;
    }

    internal long SetPendingIntent(
        long expectedRevision,
        string sessionId,
        string? groupId,
        string[]? tagIds,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        Wire.RequireId(sessionId);
        if (!liveSessions.TryGetValue(sessionId, out var fact)) throw new DeskError("NO_SESSION");
        if (!fact.Blank || fact.Tutorial || fact.Broken || fact.Archived)
            throw new DeskError("BAD_INPUT");

        if (string.IsNullOrEmpty(groupId))
        {
            state.PendingIntents.Remove(sessionId);
            Save(state);
            return state.Revision;
        }

        var group = state.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal))
            ?? throw new DeskError("BAD_INPUT");

        var hasBroken = GroupHasBrokenMember(state, group.Id, liveSessions);
        if (!SessionOrganizationRules.TryAcceptWorkspace(group.AnchoredWorkspace, hasBroken, fact.Workspace, out _))
            throw new DeskError("CROSS_PROJECT");

        var orderedTags = ValidateAndOrderTagIds(state, tagIds ?? []);
        state.PendingIntents[sessionId] = new PendingIntentRecord(group.Id, orderedTags);
        Save(state);
        return state.Revision;
    }

    internal (SessionGroupRecord Group, long OrgRevision) CreateGroup(
        long expectedRevision,
        string name,
        string[] sessionIds,
        string? preferredTagId,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions,
        string? explicitGroupId = null)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        var cleanName = NormalizeGroupName(name);
        var uniqueSessions = DeduplicateSessionIds(sessionIds);
        if (uniqueSessions.Length == 0) throw new DeskError("BAD_INPUT");
        if (uniqueSessions.Length > MaxMembersPerGroup) throw new DeskError("LIMIT");

        if (preferredTagId != null && !state.Tags.Any(t => string.Equals(t.Id, preferredTagId, StringComparison.Ordinal)))
            throw new DeskError("BAD_INPUT");

        var groupId = explicitGroupId ?? Wire.Id();
        if (!ValidOrgId(groupId)) throw new DeskError("BAD_INPUT");
        if (state.Groups.Any(g => string.Equals(g.Id, groupId, StringComparison.Ordinal)))
            throw new DeskError("CONFLICT");

        string? anchored = null;
        foreach (var sid in uniqueSessions)
        {
            if (!liveSessions.TryGetValue(sid, out var fact) ||
                fact.Archived || fact.Tutorial || fact.Broken || fact.Blank)
                throw new DeskError("BAD_INPUT");
            if (!SessionOrganizationRules.TryAcceptWorkspace(anchored, hasBrokenMember: false, fact.Workspace, out anchored))
                throw new DeskError("CROSS_PROJECT");
        }

        var touchedOldGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sid in uniqueSessions)
        {
            if (state.Memberships.TryGetValue(sid, out var oldGid))
                touchedOldGroups.Add(oldGid);
        }

        var now = clock.GetUtcNow();
        var group = new SessionGroupRecord(groupId, cleanName, anchored, preferredTagId, false, now, now);
        state.Groups.Add(group);
        foreach (var sid in uniqueSessions)
            state.Memberships[sid] = groupId;

        foreach (var oldGid in touchedOldGroups)
            RefreshOrDisbandGroup(state, oldGid, liveSessions, now);

        if (state.Groups.Count > MaxGroups) throw new DeskError("LIMIT");

        Save(state);
        return (group, state.Revision);
    }

    internal (SessionGroupRecord Group, long OrgRevision) RenameGroup(
        long expectedRevision,
        string groupId,
        string name,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        var idx = state.Groups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (idx < 0) throw new DeskError("BAD_INPUT");
        var clean = NormalizeGroupName(name);
        var updated = state.Groups[idx] with { Name = clean, UpdatedAt = clock.GetUtcNow() };
        state.Groups[idx] = updated;
        Save(state);
        return (updated, state.Revision);
    }

    internal (SessionGroupRecord Group, long OrgRevision) PinGroup(
        long expectedRevision,
        string groupId,
        bool pinned,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        var idx = state.Groups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (idx < 0) throw new DeskError("BAD_INPUT");
        var updated = state.Groups[idx] with { Pinned = pinned, UpdatedAt = clock.GetUtcNow() };
        state.Groups[idx] = updated;
        Save(state);
        return (updated, state.Revision);
    }

    internal (SessionGroupRecord Group, long OrgRevision) SetPreferredTag(
        long expectedRevision,
        string groupId,
        string? tagId,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        var idx = state.Groups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (idx < 0) throw new DeskError("BAD_INPUT");
        if (!string.IsNullOrEmpty(tagId) &&
            !state.Tags.Any(t => string.Equals(t.Id, tagId, StringComparison.Ordinal)))
            throw new DeskError("BAD_INPUT");

        var nextPref = string.IsNullOrEmpty(tagId) ? null : tagId;
        var updated = state.Groups[idx] with { PreferredTagId = nextPref, UpdatedAt = clock.GetUtcNow() };
        state.Groups[idx] = updated;
        Save(state);
        return (updated, state.Revision);
    }

    internal (SessionGroupRecord Group, long OrgRevision) AddToGroup(
        long expectedRevision,
        string groupId,
        string[] sessionIds,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        var idx = state.Groups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (idx < 0) throw new DeskError("BAD_INPUT");

        var uniqueSessions = DeduplicateSessionIds(sessionIds);
        if (uniqueSessions.Length == 0) throw new DeskError("BAD_INPUT");

        var existingMembers = MembersOf(state, groupId).ToHashSet(StringComparer.Ordinal);
        var combinedCount = existingMembers.Count + uniqueSessions.Count(sid => !existingMembers.Contains(sid));
        if (combinedCount > MaxMembersPerGroup) throw new DeskError("LIMIT");

        var group = state.Groups[idx];
        var anchored = group.AnchoredWorkspace;
        var hasBroken = GroupHasBrokenMember(state, groupId, liveSessions);
        foreach (var sid in uniqueSessions)
        {
            if (!liveSessions.TryGetValue(sid, out var fact) ||
                fact.Archived || fact.Tutorial || fact.Broken || fact.Blank)
                throw new DeskError("BAD_INPUT");
            if (!SessionOrganizationRules.TryAcceptWorkspace(anchored, hasBroken, fact.Workspace, out anchored))
                throw new DeskError("CROSS_PROJECT");
        }

        var touchedOldGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sid in uniqueSessions)
        {
            if (state.Memberships.TryGetValue(sid, out var oldGid) &&
                !string.Equals(oldGid, groupId, StringComparison.Ordinal))
                touchedOldGroups.Add(oldGid);
            state.Memberships[sid] = groupId;
        }

        var now = clock.GetUtcNow();
        var updated = group with { AnchoredWorkspace = anchored, UpdatedAt = now };
        state.Groups[idx] = updated;

        foreach (var oldGid in touchedOldGroups)
            RefreshOrDisbandGroup(state, oldGid, liveSessions, now);

        Save(state);
        return (updated, state.Revision);
    }

    internal (long OrgRevision, bool Disbanded, string GroupId) RemoveFromGroup(
        long expectedRevision,
        string sessionId,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        Wire.RequireId(sessionId);
        if (liveSessions.TryGetValue(sessionId, out var fact) && fact.Archived)
            throw new DeskError("READ_ONLY");
        if (!state.Memberships.TryGetValue(sessionId, out var groupId))
            throw new DeskError("BAD_INPUT");

        state.Memberships.Remove(sessionId);
        var disbanded = RefreshOrDisbandGroup(state, groupId, liveSessions, clock.GetUtcNow());
        Save(state);
        return (state.Revision, disbanded, groupId);
    }

    /// <summary>D-113, R-58 §5 (#303). Atomically removes a deleted session's membership, tags and
    /// pendingIntents from organization-v1.json, auto-disbanding any group emptied to 0 members (R-56 §4).
    /// Preserves structurally broken catalog bytes untouched.</summary>
    internal (long OrgRevision, bool Removed, bool GroupDisbanded, string? GroupId) RemoveDeletedSession(
        string sessionId,
        IReadOnlyDictionary<string, OrganizationSessionFact> remainingLiveSessions)
    {
        Wire.RequireId(sessionId);
        storage.RequireChange();
        var state = LoadRaw(out var broken);
        if (broken) return (0, false, false, null);

        var changed = false;
        string? oldGroupId = null;
        var disbanded = false;
        if (state.Memberships.Remove(sessionId, out oldGroupId))
        {
            changed = true;
            disbanded = RefreshOrDisbandGroup(state, oldGroupId, remainingLiveSessions, clock.GetUtcNow());
        }
        if (state.SessionTags.Remove(sessionId))
            changed = true;
        if (state.PendingIntents.Remove(sessionId))
            changed = true;

        if (!changed) return (state.Revision, false, false, null);

        ownWriter();
        Save(state);
        return (state.Revision, true, disbanded, oldGroupId);
    }

    internal (long OrgRevision, GroupDisbandSnapshot Snapshot) DisbandGroup(
        long expectedRevision,
        string groupId,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        var idx = state.Groups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (idx < 0) throw new DeskError("BAD_INPUT");

        var group = state.Groups[idx];
        var members = MembersOf(state, groupId).Order(StringComparer.Ordinal).ToArray();
        var snapshot = new GroupDisbandSnapshot(
            group.Id, group.Name, group.PreferredTagId, group.Pinned, members, group.CreatedAt);

        state.Groups.RemoveAt(idx);
        foreach (var sid in members)
            state.Memberships.Remove(sid);
        RemovePendingIntentsForGroup(state, groupId);

        Save(state);
        return (state.Revision, snapshot);
    }

    internal (SessionGroupRecord Group, long OrgRevision) RestoreGroup(
        long expectedRevision,
        GroupDisbandSnapshot snapshot,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        var state = BeginWrite(expectedRevision, liveSessions);
        if (snapshot == null || !ValidOrgId(snapshot.GroupId)) throw new DeskError("BAD_INPUT");
        var cleanName = NormalizeGroupName(snapshot.Name);
        var uniqueMembers = DeduplicateSessionIds(snapshot.MemberSessionIds);
        if (uniqueMembers.Length == 0) throw new DeskError("BAD_INPUT");
        if (uniqueMembers.Length > MaxMembersPerGroup) throw new DeskError("LIMIT");
        if (state.Groups.Count >= MaxGroups) throw new DeskError("LIMIT");
        if (state.Groups.Any(g => string.Equals(g.Id, snapshot.GroupId, StringComparison.Ordinal)))
            throw new DeskError("CONFLICT");

        string? anchored = null;
        foreach (var sid in uniqueMembers)
        {
            if (state.Memberships.ContainsKey(sid))
                throw new DeskError("CONFLICT");
            if (!liveSessions.TryGetValue(sid, out var fact) ||
                fact.Tutorial || fact.Broken || fact.Blank)
                throw new DeskError("BAD_INPUT");
            if (!SessionOrganizationRules.TryAcceptWorkspace(anchored, hasBrokenMember: false, fact.Workspace, out anchored))
                throw new DeskError("CROSS_PROJECT");
        }

        var pref = snapshot.PreferredTagId != null &&
            state.Tags.Any(t => string.Equals(t.Id, snapshot.PreferredTagId, StringComparison.Ordinal))
            ? snapshot.PreferredTagId : null;

        var now = clock.GetUtcNow();
        var created = snapshot.CreatedAt == default ? now : snapshot.CreatedAt;
        var restored = new SessionGroupRecord(snapshot.GroupId, cleanName, anchored, pref, snapshot.Pinned, created, now);
        state.Groups.Add(restored);
        foreach (var sid in uniqueMembers)
            state.Memberships[sid] = restored.Id;

        Save(state);
        return (restored, state.Revision);
    }

    /// <summary>R-58 §3. Pre-flight validation for archiveGroup before any .events write occurs.</summary>
    internal ArchiveGroupValidation ValidateArchiveGroup(
        long expectedRevision,
        string groupId,
        ArchiveMemberExpectation[] requestedMembers,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions,
        IReadOnlyDictionary<string, long> sessionSeqs,
        IReadOnlySet<string> orphanSessions)
    {
        if (!storage.AllowsChange) throw new DeskError(StorageRules.Code);
        var state = LoadAndReconcile(liveSessions, persistReconcile: false, excludePendingSession: null, out _);
        if (state.Broken) throw new DeskError("READ_ONLY");
        if (state.Revision != expectedRevision)
            return new ArchiveGroupValidation(false, "STALE", [], []);

        if (!state.Groups.Any(g => string.Equals(g.Id, groupId, StringComparison.Ordinal)))
            throw new DeskError("BAD_INPUT");

        var activeMembers = MembersOf(state, groupId)
            .Where(sid => liveSessions.TryGetValue(sid, out var f) && !f.Archived && !f.Broken)
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (activeMembers.Length == 0)
            return new ArchiveGroupValidation(false, "STALE", [], []);

        if (requestedMembers == null || requestedMembers.Length != activeMembers.Length)
            return new ArchiveGroupValidation(false, "STALE", [], []);

        var requestedMap = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var item in requestedMembers)
        {
            if (item == null || !Wire.ValidId(item.Session) || !requestedMap.TryAdd(item.Session, item.Expected))
                throw new DeskError("BAD_INPUT");
        }

        foreach (var sid in activeMembers)
        {
            if (!requestedMap.TryGetValue(sid, out var expectedSeq) ||
                !sessionSeqs.TryGetValue(sid, out var actualSeq) ||
                expectedSeq != actualSeq)
                return new ArchiveGroupValidation(false, "STALE", [], []);
        }

        var busy = activeMembers
            .Where(sid => liveSessions[sid].Busy || orphanSessions.Contains(sid))
            .ToArray();
        if (busy.Length > 0)
            return new ArchiveGroupValidation(false, "BUSY", busy, []);

        return new ArchiveGroupValidation(true, null, [], activeMembers);
    }

    /// <summary>R-56 §3, R-58 §4. Secondary catalog update after LinkProject has already persisted .events.
    /// Never fails the already-persisted primary operation.</summary>
    internal LinkProjectOrgSyncResult SyncAfterLinkProject(
        string sessionId,
        string newWorkspace,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        try
        {
            var raw = LoadRaw(out var broken);
            if (broken)
                return new LinkProjectOrgSyncResult(false, null, null, false, true, 0);

            if (!storage.AllowsChange)
                return new LinkProjectOrgSyncResult(false, null, null, false, true, raw.Revision);

            // Check membership BEFORE generic reconcile so we can report the exact detachment cleanly.
            var state = raw;
            if (!state.Memberships.TryGetValue(sessionId, out var groupId))
            {
                ReconcileInPlace(state, liveSessions, excludePendingSession: null, out _);
                return new LinkProjectOrgSyncResult(false, null, null, false, false, state.Revision);
            }

            var groupIdx = state.Groups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
            if (groupIdx < 0)
            {
                ReconcileInPlace(state, liveSessions, excludePendingSession: null, out _);
                return new LinkProjectOrgSyncResult(false, null, null, false, false, state.Revision);
            }

            var group = state.Groups[groupIdx];
            var hasBroken = GroupHasBrokenMember(state, groupId, liveSessions);
            var now = clock.GetUtcNow();

            if (SessionOrganizationRules.TryAcceptWorkspace(group.AnchoredWorkspace, hasBroken, newWorkspace, out var nextAnchor))
            {
                if (!string.Equals(group.AnchoredWorkspace, nextAnchor, StringComparison.Ordinal))
                {
                    state.Groups[groupIdx] = group with { AnchoredWorkspace = nextAnchor, UpdatedAt = now };
                    ReconcileInPlace(state, liveSessions, excludePendingSession: null, out _);
                    ownWriter();
                    Save(state);
                }
                return new LinkProjectOrgSyncResult(false, null, null, false, false, state.Revision);
            }

            // Cross-project rebind: detach session while preserving its sessionTags.
            state.Memberships.Remove(sessionId);
            var disbanded = RefreshOrDisbandGroup(state, groupId, liveSessions, now);
            ReconcileInPlace(state, liveSessions, excludePendingSession: null, out _);
            ownWriter();
            Save(state);
            return new LinkProjectOrgSyncResult(true, group.Id, group.Name, disbanded, false, state.Revision);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError or JsonException)
        {
            if (ex is IOException or UnauthorizedAccessException)
                storage.Report(ex, "sessions");
            return new LinkProjectOrgSyncResult(false, null, null, false, true, 0);
        }
    }

    /// <summary>R-56 §4, R-58 §4. Secondary catalog update after Fork has already published child .events.
    /// Inherits parent's group when healthy and under 50 members; never copies sessionTags; never fails Fork.</summary>
    internal ForkOrgSyncResult SyncAfterFork(
        string parentSessionId,
        string childSessionId,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        try
        {
            var state = LoadAndReconcile(liveSessions, persistReconcile: false, excludePendingSession: null, out _);
            if (state.Broken)
                return new ForkOrgSyncResult(false, null, "ORGANIZATION_BROKEN", 0);
            if (!storage.AllowsChange)
                return new ForkOrgSyncResult(false, null, StorageRules.Code, state.Revision);

            if (!state.Memberships.TryGetValue(parentSessionId, out var groupId))
                return new ForkOrgSyncResult(false, null, null, state.Revision);

            var groupIdx = state.Groups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
            if (groupIdx < 0)
                return new ForkOrgSyncResult(false, null, null, state.Revision);

            if (MembersOf(state, groupId).Count >= MaxMembersPerGroup)
                return new ForkOrgSyncResult(false, null, "LIMIT", state.Revision);

            if (!liveSessions.TryGetValue(childSessionId, out var childFact) || childFact.Broken || childFact.Tutorial)
                return new ForkOrgSyncResult(false, null, "BAD_INPUT", state.Revision);

            var group = state.Groups[groupIdx];
            var hasBroken = GroupHasBrokenMember(state, groupId, liveSessions);
            if (!SessionOrganizationRules.TryAcceptWorkspace(group.AnchoredWorkspace, hasBroken, childFact.Workspace, out var nextAnchor))
                return new ForkOrgSyncResult(false, null, "CROSS_PROJECT", state.Revision);

            state.Memberships[childSessionId] = groupId;
            state.Groups[groupIdx] = group with { AnchoredWorkspace = nextAnchor, UpdatedAt = clock.GetUtcNow() };
            ownWriter();
            Save(state);
            return new ForkOrgSyncResult(true, groupId, null, state.Revision);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError or JsonException)
        {
            if (ex is IOException or UnauthorizedAccessException)
                storage.Report(ex, "sessions");
            return new ForkOrgSyncResult(false, null, "STORAGE", 0);
        }
    }

    // On a first submit, most conversations have no group intent. Under AgentDesk's
    // single-writer lock we can rule those out before opening any other session's journal.
    internal SubmitOrgSyncResult PromotePendingIntentOnSubmit(
        string sessionId, Func<IReadOnlyDictionary<string, OrganizationSessionFact>> liveSessions)
    {
        var raw = LoadRaw(out var broken);
        if (broken) return new(false, null, [], "ORGANIZATION_BROKEN", 0);
        if (!raw.PendingIntents.ContainsKey(sessionId)) return new(false, null, [], null, raw.Revision);
        return PromotePendingIntentOnSubmit(sessionId, liveSessions());
    }

    /// <summary>R-58 §3 &amp; §4. Promotes pendingIntents on initial blank -> first accepted transition.
    /// Must NOT be invoked on idempotent Submit replay; never fails an already-persisted Submit.</summary>
    internal SubmitOrgSyncResult PromotePendingIntentOnSubmit(
        string sessionId,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        try
        {
            var state = LoadAndReconcile(liveSessions, persistReconcile: false, excludePendingSession: sessionId, out _);
            if (state.Broken)
                return new SubmitOrgSyncResult(false, null, [], "ORGANIZATION_BROKEN", 0);
            if (!state.PendingIntents.TryGetValue(sessionId, out var intent))
                return new SubmitOrgSyncResult(false, null, [], null, state.Revision);
            if (!storage.AllowsChange)
                return new SubmitOrgSyncResult(false, null, [], StorageRules.Code, state.Revision);

            state.PendingIntents.Remove(sessionId);
            var groupIdx = state.Groups.FindIndex(g => string.Equals(g.Id, intent.GroupId, StringComparison.Ordinal));
            if (groupIdx < 0)
            {
                ownWriter();
                Save(state);
                return new SubmitOrgSyncResult(false, null, [], "GROUP_GONE", state.Revision);
            }

            if (!liveSessions.TryGetValue(sessionId, out var fact) || fact.Archived || fact.Tutorial || fact.Broken)
            {
                ownWriter();
                Save(state);
                return new SubmitOrgSyncResult(false, null, [], "READ_ONLY", state.Revision);
            }

            if (!state.Memberships.TryGetValue(sessionId, out var curGid) || !string.Equals(curGid, intent.GroupId, StringComparison.Ordinal))
            {
                if (MembersOf(state, intent.GroupId).Count >= MaxMembersPerGroup)
                {
                    ownWriter();
                    Save(state);
                    return new SubmitOrgSyncResult(false, null, [], "LIMIT", state.Revision);
                }
            }

            var group = state.Groups[groupIdx];
            var hasBroken = GroupHasBrokenMember(state, group.Id, liveSessions);
            if (!SessionOrganizationRules.TryAcceptWorkspace(group.AnchoredWorkspace, hasBroken, fact.Workspace, out var nextAnchor))
            {
                ownWriter();
                Save(state);
                return new SubmitOrgSyncResult(false, null, [], "CROSS_PROJECT", state.Revision);
            }

            state.Memberships[sessionId] = group.Id;
            state.Groups[groupIdx] = group with { AnchoredWorkspace = nextAnchor, UpdatedAt = clock.GetUtcNow() };

            var validTags = FilterAndOrderExistingTags(state, intent.TagIds);
            if (validTags.Length > 0)
                state.SessionTags[sessionId] = validTags;

            ownWriter();
            Save(state);
            return new SubmitOrgSyncResult(true, group.Id, validTags, null, state.Revision);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError or JsonException)
        {
            if (ex is IOException or UnauthorizedAccessException)
                storage.Report(ex, "sessions");
            return new SubmitOrgSyncResult(false, null, [], "STORAGE", 0);
        }
    }

    private sealed class MutableCatalog
    {
        public long Revision;
        public bool Broken;
        public List<SessionTagRecord> Tags = [];
        public List<SessionGroupRecord> Groups = [];
        public Dictionary<string, string> Memberships = new(StringComparer.Ordinal);
        public Dictionary<string, string[]> SessionTags = new(StringComparer.Ordinal);
        public Dictionary<string, PendingIntentRecord> PendingIntents = new(StringComparer.Ordinal);
    }

    private MutableCatalog BeginWrite(
        long expectedRevision,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions)
    {
        storage.RequireChange();
        ownWriter();
        var state = LoadAndReconcile(liveSessions, persistReconcile: false, excludePendingSession: null, out _);
        if (state.Broken) throw new DeskError("READ_ONLY");
        if (state.Revision != expectedRevision) throw new DeskError("STALE");
        return state;
    }

    private MutableCatalog LoadAndReconcile(
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions,
        bool persistReconcile,
        string? excludePendingSession,
        out List<ReconciledDetachment> detachments)
    {
        detachments = [];
        var state = LoadRaw(out var broken);
        if (broken) return state;

        var changed = ReconcileInPlace(state, liveSessions, excludePendingSession, out detachments);
        if (changed && persistReconcile && storage.AllowsChange)
        {
            try
            {
                ownWriter();
                Save(state);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError)
            {
                if (ex is IOException or UnauthorizedAccessException)
                    storage.Report(ex, "sessions");
            }
        }
        return state;
    }

    private MutableCatalog LoadRaw(out bool broken)
    {
        broken = false;
        try
        {
            if (LocalPathProbe.InspectKind(directory) == null || LocalPathProbe.InspectKind(filePath) == null)
                return new MutableCatalog();

            OwnerOnlyPath.ValidateDirectory(directory, false);
            LocalPathProbe.RequireOwnerControlledDirectoryChain(directory);
            var bytes = Wire.Read(filePath, MaxFileBytes);
            var parsed = JsonSerializer.Deserialize(bytes, AgentJsonContext.Strict.OrganizationCatalogFile);
            if (parsed == null || !ValidateStructural(parsed, out var state))
            {
                broken = true;
                return new MutableCatalog { Broken = true };
            }
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DeskError or ArgumentException)
        {
            broken = true;
            return new MutableCatalog { Broken = true };
        }
    }

    private static bool ValidateStructural(OrganizationCatalogFile file, out MutableCatalog state)
    {
        state = new MutableCatalog();
        if (file.Version != CurrentVersion || file.Revision is < 0 or >= MaxRevision)
            return false;
        if (file.Tags == null || file.Groups == null || file.Memberships == null ||
            file.SessionTags == null || file.PendingIntents == null)
            return false;
        if (file.Tags.Length > MaxTags || file.Groups.Length > MaxGroups)
            return false;

        var tagIds = new HashSet<string>(StringComparer.Ordinal);
        var tagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Null elements are legal JSON even with strict constructor binding. Never sort or
        // repair a structurally invalid catalogue. R-58 requires the exact bytes to survive.
        if (file.Tags.Any(tag => tag is null)) return false;
        var orderedTags = file.Tags.OrderBy(t => t.Order).ToList();
        for (var i = 0; i < orderedTags.Count; i++)
        {
            var tag = orderedTags[i];
            if (tag.Order != i || !ValidOrgId(tag.Id) || !tagIds.Add(tag.Id)) return false;
            try
            {
                var clean = NormalizeTagName(tag.Name);
                if (!string.Equals(clean, tag.Name, StringComparison.Ordinal)) return false;
                if (!tagNames.Add(clean)) return false;
            }
            catch (DeskError) { return false; }
        }

        var groupIds = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<SessionGroupRecord>(file.Groups.Length);
        foreach (var g in file.Groups)
        {
            if (g == null || !ValidOrgId(g.Id) || !groupIds.Add(g.Id)) return false;
            try
            {
                var clean = NormalizeGroupName(g.Name);
                if (!string.Equals(clean, g.Name, StringComparison.Ordinal)) return false;
            }
            catch (DeskError) { return false; }
            if (g.AnchoredWorkspace != null && !ValidWorkspaceId(g.AnchoredWorkspace)) return false;
            if (g.PreferredTagId != null && !tagIds.Contains(g.PreferredTagId)) return false;
            groups.Add(g);
        }

        var memberCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var memberships = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (sid, gid) in file.Memberships)
        {
            if (!Wire.ValidId(sid) || !groupIds.Contains(gid)) return false;
            memberships[sid] = gid;
            memberCounts[gid] = memberCounts.GetValueOrDefault(gid) + 1;
            if (memberCounts[gid] > MaxMembersPerGroup) return false;
        }

        var sessionTags = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (sid, tids) in file.SessionTags)
        {
            if (!Wire.ValidId(sid) || tids == null || tids.Length > MaxTagsPerSession) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tid in tids)
            {
                if (!tagIds.Contains(tid) || !seen.Add(tid)) return false;
            }
            if (tids.Length > 0) sessionTags[sid] = tids;
        }

        var pendingIntents = new Dictionary<string, PendingIntentRecord>(StringComparer.Ordinal);
        foreach (var (sid, intent) in file.PendingIntents)
        {
            if (!Wire.ValidId(sid) || intent == null || !groupIds.Contains(intent.GroupId) ||
                intent.TagIds == null || intent.TagIds.Length > MaxTagsPerSession)
                return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tid in intent.TagIds)
            {
                if (!tagIds.Contains(tid) || !seen.Add(tid)) return false;
            }
            pendingIntents[sid] = intent;
        }

        state = new MutableCatalog
        {
            Revision = file.Revision,
            Broken = false,
            Tags = orderedTags,
            Groups = groups,
            Memberships = memberships,
            SessionTags = sessionTags,
            PendingIntents = pendingIntents
        };
        return true;
    }

    private bool ReconcileInPlace(
        MutableCatalog state,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions,
        string? excludePendingSession,
        out List<ReconciledDetachment> detachments)
    {
        detachments = [];
        var changed = false;

        // 1. Drop entries referencing sessions that no longer exist on disk.
        foreach (var sid in state.Memberships.Keys.ToArray())
        {
            if (!liveSessions.ContainsKey(sid))
            {
                state.Memberships.Remove(sid);
                changed = true;
            }
        }
        foreach (var sid in state.SessionTags.Keys.ToArray())
        {
            if (!liveSessions.ContainsKey(sid))
            {
                state.SessionTags.Remove(sid);
                changed = true;
            }
        }
        foreach (var sid in state.PendingIntents.Keys.ToArray())
        {
            if (string.Equals(sid, excludePendingSession, StringComparison.Ordinal))
                continue;
            if (!liveSessions.TryGetValue(sid, out var fact))
            {
                state.PendingIntents.Remove(sid);
                changed = true;
            }
            else if (!fact.Blank)
            {
                // Self-heal pending intent if crash occurred after Submit persisted accepted.
                var intent = state.PendingIntents[sid];
                state.PendingIntents.Remove(sid);
                changed = true;
                if (!fact.Archived && !fact.Tutorial && !fact.Broken &&
                    !state.Memberships.ContainsKey(sid))
                {
                    var gIdx = state.Groups.FindIndex(g => string.Equals(g.Id, intent.GroupId, StringComparison.Ordinal));
                    if (gIdx >= 0 && MembersOf(state, intent.GroupId).Count < MaxMembersPerGroup)
                    {
                        var g = state.Groups[gIdx];
                        var hasBroken = GroupHasBrokenMember(state, g.Id, liveSessions);
                        if (SessionOrganizationRules.TryAcceptWorkspace(g.AnchoredWorkspace, hasBroken, fact.Workspace, out var nextAnchor))
                        {
                            state.Memberships[sid] = g.Id;
                            state.Groups[gIdx] = g with { AnchoredWorkspace = nextAnchor };
                            var validTags = FilterAndOrderExistingTags(state, intent.TagIds);
                            if (validTags.Length > 0 && !state.SessionTags.ContainsKey(sid))
                                state.SessionTags[sid] = validTags;
                        }
                    }
                }
            }
        }

        // 2. Per-group deterministic single-workspace reconciliation.
        var survivingGroups = new List<SessionGroupRecord>(state.Groups.Count);
        foreach (var g in state.Groups)
        {
            var members = MembersOf(state, g.Id);
            if (members.Count == 0)
            {
                RemovePendingIntentsForGroup(state, g.Id);
                changed = true;
                continue;
            }

            string? anchor = g.AnchoredWorkspace;
            if (string.IsNullOrEmpty(anchor))
            {
                var boundFacts = members
                    .Select(sid => liveSessions[sid])
                    .Where(f => !f.Broken && !string.IsNullOrEmpty(f.Workspace))
                    .OrderBy(f => f.WorkspaceBoundAt ?? f.Updated)
                    .ThenBy(f => f.SessionId, StringComparer.Ordinal)
                    .ToList();
                anchor = boundFacts.Count > 0 ? boundFacts[0].Workspace : null;
            }

            if (!string.IsNullOrEmpty(anchor))
            {
                foreach (var sid in members.ToArray())
                {
                    var fact = liveSessions[sid];
                    if (!fact.Broken && !string.IsNullOrEmpty(fact.Workspace) &&
                        !string.Equals(fact.Workspace, anchor, StringComparison.Ordinal))
                    {
                        state.Memberships.Remove(sid);
                        detachments.Add(new ReconciledDetachment(sid, g.Id, g.Name));
                        changed = true;
                    }
                }
            }

            var remaining = MembersOf(state, g.Id);
            if (remaining.Count == 0)
            {
                RemovePendingIntentsForGroup(state, g.Id);
                changed = true;
                continue;
            }

            var remBroken = remaining.Any(sid => liveSessions[sid].Broken);
            var remHasBound = remaining.Any(sid => !liveSessions[sid].Broken && !string.IsNullOrEmpty(liveSessions[sid].Workspace));
            var finalAnchor = (remHasBound || remBroken) ? anchor : null;

            if (!string.Equals(finalAnchor, g.AnchoredWorkspace, StringComparison.Ordinal))
                changed = true;

            survivingGroups.Add(g with { AnchoredWorkspace = finalAnchor });
        }

        state.Groups = survivingGroups;

        var survivingIds = state.Groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var sid in state.PendingIntents.Keys.ToArray())
        {
            if (!survivingIds.Contains(state.PendingIntents[sid].GroupId))
            {
                state.PendingIntents.Remove(sid);
                changed = true;
            }
        }

        return changed;
    }

    private void Save(MutableCatalog state)
    {
        if (state.Revision >= MaxRevision - 1) throw new DeskError("LIMIT");
        Fault?.Invoke("before-org-write");
        var nextRevision = state.Revision + 1;
        var file = new OrganizationCatalogFile(
            CurrentVersion,
            nextRevision,
            state.Tags.ToArray(),
            state.Groups.ToArray(),
            new Dictionary<string, string>(state.Memberships, StringComparer.Ordinal),
            new Dictionary<string, string[]>(state.SessionTags, StringComparer.Ordinal),
            new Dictionary<string, PendingIntentRecord>(state.PendingIntents, StringComparer.Ordinal));

        var bytes = JsonSerializer.SerializeToUtf8Bytes(file, AgentJsonContext.Strict.OrganizationCatalogFile);
        if (bytes.Length > MaxFileBytes) throw new DeskError("LIMIT");

        OwnerOnlyPath.EnsureDirectory(directory);
        Wire.Write(filePath, bytes);
        state.Revision = nextRevision;
    }

    private static OrganizationSnapshot ToSnapshot(MutableCatalog state, ReconciledDetachment[] detachments) =>
        new(
            state.Revision,
            state.Broken,
            detachments,
            state.Tags.ToArray(),
            state.Groups.ToArray(),
            new Dictionary<string, string>(state.Memberships, StringComparer.Ordinal),
            state.SessionTags.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal),
            state.PendingIntents.ToDictionary(kv => kv.Key, kv => kv.Value with { TagIds = kv.Value.TagIds.ToArray() }, StringComparer.Ordinal));

    private static List<string> MembersOf(MutableCatalog state, string groupId) =>
        state.Memberships
            .Where(kv => string.Equals(kv.Value, groupId, StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .ToList();

    private static bool GroupHasBrokenMember(
        MutableCatalog state,
        string groupId,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions) =>
        state.Memberships.Any(kv =>
            string.Equals(kv.Value, groupId, StringComparison.Ordinal) &&
            liveSessions.TryGetValue(kv.Key, out var f) &&
            f.Broken);

    private static bool RefreshOrDisbandGroup(
        MutableCatalog state,
        string groupId,
        IReadOnlyDictionary<string, OrganizationSessionFact> liveSessions,
        DateTimeOffset now)
    {
        var idx = state.Groups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (idx < 0) return false;

        var remaining = MembersOf(state, groupId);
        if (remaining.Count == 0)
        {
            state.Groups.RemoveAt(idx);
            RemovePendingIntentsForGroup(state, groupId);
            return true;
        }

        var group = state.Groups[idx];
        var boundWs = remaining
            .Where(sid => liveSessions.TryGetValue(sid, out var f) && !f.Broken && !string.IsNullOrEmpty(f.Workspace))
            .Select(sid => liveSessions[sid].Workspace)
            .FirstOrDefault();

        string? nextAnchor = boundWs != null
            ? boundWs
            : GroupHasBrokenMember(state, groupId, liveSessions) ? group.AnchoredWorkspace : null;

        state.Groups[idx] = group with { AnchoredWorkspace = nextAnchor, UpdatedAt = now };
        return false;
    }

    private static void RemovePendingIntentsForGroup(MutableCatalog state, string groupId)
    {
        foreach (var sid in state.PendingIntents.Keys.ToArray())
        {
            if (string.Equals(state.PendingIntents[sid].GroupId, groupId, StringComparison.Ordinal))
                state.PendingIntents.Remove(sid);
        }
    }

    private static string[] DeduplicateSessionIds(string[]? raw)
    {
        if (raw == null) throw new DeskError("BAD_INPUT");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>(raw.Length);
        foreach (var sid in raw)
        {
            Wire.RequireId(sid);
            if (seen.Add(sid)) list.Add(sid);
        }
        return list.ToArray();
    }

    private static string[] ValidateAndOrderTagIds(MutableCatalog state, string[]? raw)
    {
        if (raw == null) throw new DeskError("BAD_INPUT");
        var orderMap = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < state.Tags.Count; i++)
            orderMap[state.Tags[i].Id] = i;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tid in raw)
        {
            if (string.IsNullOrEmpty(tid) || !orderMap.ContainsKey(tid))
                throw new DeskError("BAD_INPUT");
            seen.Add(tid);
        }
        if (seen.Count > MaxTagsPerSession) throw new DeskError("LIMIT");
        return seen.OrderBy(t => orderMap[t]).ToArray();
    }

    private static string[] FilterAndOrderExistingTags(MutableCatalog state, string[] raw)
    {
        var orderMap = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < state.Tags.Count; i++)
            orderMap[state.Tags[i].Id] = i;

        return raw.Where(t => orderMap.ContainsKey(t))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(t => orderMap[t])
            .Take(MaxTagsPerSession)
            .ToArray();
    }

    private static void ReindexTags(MutableCatalog state)
    {
        for (var i = 0; i < state.Tags.Count; i++)
            state.Tags[i] = state.Tags[i] with { Order = i };
    }

    private static void NormalizeAllSessionTagOrder(MutableCatalog state)
    {
        foreach (var sid in state.SessionTags.Keys.ToArray())
            state.SessionTags[sid] = FilterAndOrderExistingTags(state, state.SessionTags[sid]);
        foreach (var sid in state.PendingIntents.Keys.ToArray())
        {
            var intent = state.PendingIntents[sid];
            state.PendingIntents[sid] = intent with { TagIds = FilterAndOrderExistingTags(state, intent.TagIds) };
        }
    }
}
