using System.Text.Json;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Agent.Ports;

namespace Longe.Agent;

/// <summary>M18 (D-141, #426). Explicit contract limits for remote streaming, attachments and slow-client isolation.</summary>
public static class RemoteStreamLimits
{
    public const int MaxFrameBytes = 256 * 1024;          // 256 KiB per WS/NDJSON frame
    public const int MaxAttachmentBytes = 10 * 1024 * 1024; // 10 MiB per attachment
    public const int MaxPendingQueueFrames = 128;         // Max queued outbound frames per slow connection
    public const int MaxDeltaBufferChunks = 256;          // Bounded in-flight delta ring window before snapshot resync
}

public sealed record RemoteCallerContext(
    string DeviceId,
    string DeviceName,
    long SessionGen,
    bool IsOperator,
    string EffectiveCap,
    string[]? AllowedWorkspaces);

public sealed record RemoteProjectSummary(
    string WorkspaceId,
    string Name,
    string Status);

public sealed record RemoteDeltaChunk(
    string SessionId,
    string TaskId,
    long StreamEpoch,
    long DeltaSeq,
    string Delta,
    string? AccumulatedText,
    bool IsSnapshotResync = false);

public sealed record RemoteCommittedEvent(
    string SessionId,
    long CommittedSeq,
    string Kind,
    string? TaskId,
    string? Phase,
    string? Text,
    string? Code,
    string? PendingKind,
    string? PendingDecisionId);

public sealed record RemoteStreamCatchup(
    string SessionId,
    long CurrentCommittedSeq,
    RemoteCommittedEvent[] CommittedEvents,
    long ActiveStreamEpoch,
    long ActiveDeltaSeq,
    RemoteDeltaChunk[] Deltas);

public sealed record RemoteTurnClampView(
    string StoredMode,
    string EffectiveAccessMode,
    string TurnState,
    string? ClampReason,
    string? SourceDeviceId,
    string? SourceDeviceName,
    long LatestRemoteSeq);

internal sealed record RemoteCreateSessionInput(
    string Session,
    string? WorkspaceId = null,
    string? ProjectSession = null,
    string? Agent = null);

public sealed partial class AgentDesk
{
    private RemoteCallerContext? currentRemoteCaller;
    private long streamEpochCounter;

    /// <summary>M18 (#426). Real-time model delta chunks emitted while a task is streaming.</summary>
    public event Action<RemoteDeltaChunk>? OnRemoteDelta;

    /// <summary>M18 (#426). Committed journal events emitted immediately after durable append.</summary>
    public event Action<RemoteCommittedEvent>? OnRemoteCommitted;

    /// <summary>M18 (#426/#427). Host-supplied predicate checking whether a remote device has been revoked.</summary>
    public Func<string, bool>? IsRemoteDeviceRevoked { get; set; }

    private void OnJournalAppended(Conversation s, Entry entry)
    {
        var handler = OnRemoteCommitted;
        if (handler is null) return;
        string? pendingKind = null;
        string? pendingDecisionId = null;
        if (active.TryGetValue(s.Id, out var job) && job.Pending is { } wait)
        {
            pendingKind = wait.Kind;
            pendingDecisionId = wait.Id;
        }
        var ev = new RemoteCommittedEvent(
            SessionId: s.Id,
            CommittedSeq: entry.Seq,
            Kind: entry.Item.Kind,
            TaskId: entry.Item.Task,
            Phase: entry.Item.Phase?.ToString(),
            Text: entry.Item.Kind is "answer" or "accepted" or "steerAccepted" or "answered" or "access"
                or "actionApproved" or "actionDenied" or "stopped" or "failed" or "interrupt" or "tool" or "toolResult"
                ? entry.Item.Text
                : null,
            Code: entry.Item.Code,
            PendingKind: pendingKind,
            PendingDecisionId: pendingDecisionId);
        handler.Invoke(ev);
    }

    private void ResetStreamEpochLocked(Job job)
    {
        job.StreamEpoch = ++streamEpochCounter;
        job.DeltaSeq = 0;
        job.FirstBufferedDeltaSeq = 1;
        job.DeltaRing.Clear();
    }

    private void RecordStreamDeltaLocked(Job job, string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        if (job.StreamEpoch == 0) job.StreamEpoch = ++streamEpochCounter;
        job.DeltaSeq++;
        job.DeltaRing.Enqueue((job.DeltaSeq, delta));
        while (job.DeltaRing.Count > RemoteStreamLimits.MaxDeltaBufferChunks)
        {
            job.DeltaRing.Dequeue();
            job.FirstBufferedDeltaSeq = job.DeltaRing.Peek().DeltaSeq;
        }
        var handler = OnRemoteDelta;
        if (handler is null) return;
        // R-73 (D-141, #426): Incremental deltas omit AccumulatedText to avoid O(n^2) string copies under sync;
        // full accumulated text is materialized only for snapshot resync in ReadStreamCatchup.
        handler.Invoke(new RemoteDeltaChunk(
            SessionId: job.Session.Id,
            TaskId: job.Id,
            StreamEpoch: job.StreamEpoch,
            DeltaSeq: job.DeltaSeq,
            Delta: delta,
            AccumulatedText: null,
            IsSnapshotResync: false));
    }

    private static int AccessRank(AccessMode m) => m switch
    {
        AccessMode.Plan => 0,
        AccessMode.Ask => 1,
        AccessMode.AcceptEdits => 2,
        AccessMode.Full => 3,
        _ => 1
    };

    private static AccessMode ParseCapMode(string? cap) => cap switch
    {
        "acceptEdits" => AccessMode.AcceptEdits,
        "full" => AccessMode.Full,
        _ => AccessMode.Ask
    };

    private static string FormatAccessMode(AccessMode mode) => mode switch
    {
        AccessMode.Plan => "plan",
        AccessMode.Ask => "ask",
        AccessMode.AcceptEdits => "acceptEdits",
        AccessMode.Full => "full",
        _ => "ask"
    };

    internal static AccessMode EffectiveModeFor(AccessMode stored, RemoteTurnStamp? turn)
    {
        if (turn is not { Kind: "clamped" }) return stored;
        var cap = ParseCapMode(turn.Cap);
        return AccessRank(stored) <= AccessRank(cap) ? stored : cap;
    }

    internal AccessMode EffectiveModeForSession(Conversation s) => EffectiveModeFor(s.Mode, s.RemoteTurn);

    private static RemoteTurnStamp ComputeClampedStamp(Conversation s, RemoteCallerContext caller, long seq)
    {
        var nextCap = ParseCapMode(caller.EffectiveCap);
        if (s.RemoteTurn is { Kind: "clamped" } prev)
        {
            var prevCap = ParseCapMode(prev.Cap);
            var strictest = AccessRank(prevCap) <= AccessRank(nextCap) ? prevCap : nextCap;
            return new RemoteTurnStamp("clamped", caller.DeviceId, caller.DeviceName, caller.SessionGen,
                FormatAccessMode(strictest), seq);
        }
        return new RemoteTurnStamp("clamped", caller.DeviceId, caller.DeviceName, caller.SessionGen,
            FormatAccessMode(nextCap), seq);
    }

    /// <summary>M18 (#426). Register an already-validated local folder root as an authorized project.</summary>
    public string AuthorizeProjectFolder(string folderPath)
    {
        var root = ProjectFile.RootPath(folderPath);
        var identity = Longe.LocalStorage.LocalPathProbe.Inspect(root).Identity;
        var workspaceId = Wire.Digest(new WorkspaceScopePayload(root, identity));
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            Remember(workspaceId, root);
            return workspaceId;
        }
    }

    /// <summary>M18 (#426/#428). Remove a project root from authorized projects.</summary>
    public bool RemoveAuthorizedProject(string idOrPath)
    {
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            string? targetId = null;
            if (workspaces.ContainsKey((idOrPath, false)))
            {
                targetId = idOrPath;
            }
            else
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(idOrPath));
                targetId = workspaces
                    .Where(kv => !kv.Key.Tutorial && string.Equals(kv.Value.Root, full, StringComparison.Ordinal))
                    .Select(kv => kv.Key.Id)
                    .FirstOrDefault();
            }
            if (targetId is null) return false;
            return ForgetRoot(targetId);
        }
    }

    /// <summary>M18 (#426). Pure read of authorized project list filtered by device allowedWorkspaces.</summary>
    public RemoteProjectSummary[] ListAuthorizedProjects(string[]? allowedWorkspaces)
    {
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var allowedSet = allowedWorkspaces is { Length: > 0 }
                ? new HashSet<string>(allowedWorkspaces, StringComparer.Ordinal)
                : null;
            var list = new List<RemoteProjectSummary>();
            foreach (var ((id, tutorial), bindingEntry) in workspaces)
            {
                if (tutorial) continue;
                if (allowedSet != null && !allowedSet.Contains(id)) continue;
                var present = new ProjectBrowser(bindingEntry.Root, id).Present();
                list.Add(new RemoteProjectSummary(
                    WorkspaceId: id,
                    Name: Path.GetFileName(bindingEntry.Root),
                    Status: present ? "Present" : "Moved"));
            }
            return list.OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>M18 (#426). Pure-read check of a session's workspace &amp; Q7 visibility without mutating any state.</summary>
    public bool TryInspectSessionScope(
        string sessionId,
        out string workspaceId,
        out bool incognito,
        out bool tutorial,
        out bool isLocalAgent)
    {
        workspaceId = "";
        incognito = false;
        tutorial = false;
        isLocalAgent = false;
        lock (sync)
        {
            if (closed || !Wire.ValidId(sessionId) || !log.Exists(sessionId)) return false;
            var s = log.Read(sessionId);
            workspaceId = s.Workspace;
            incognito = s.Incognito;
            tutorial = s.Tutorial;
            isLocalAgent = LocalAgents.Seat(s.Model) != null;
            return true;
        }
    }

    /// <summary>M18 (#426/#427). Pure read of remote turn clamping status for a session.</summary>
    public RemoteTurnClampView GetRemoteTurnView(string sessionId)
    {
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(Wire.RequireId(sessionId));
            var eff = EffectiveModeForSession(s);
            var clamped = s.IsRemoteTurnClamped;
            string? reason = clamped && eff != s.Mode ? "REMOTE_FULL_ACCESS_CLAMPED" : null;
            return new RemoteTurnClampView(
                StoredMode: FormatAccessMode(s.Mode),
                EffectiveAccessMode: FormatAccessMode(eff),
                TurnState: s.RemoteTurn?.Kind ?? "localOnly",
                ClampReason: reason,
                SourceDeviceId: s.RemoteTurn?.DeviceId,
                SourceDeviceName: s.RemoteTurn?.DeviceName,
                LatestRemoteSeq: s.LatestRemoteSeq);
        }
    }

    /// <summary>M18 (#426). Pure-read three-cursor catchup for WS / HTTPS stream reconnection.</summary>
    public RemoteStreamCatchup ReadStreamCatchup(
        string sessionId,
        long afterCommittedSeq,
        long lastStreamEpoch,
        long lastDeltaSeq,
        RemoteCallerContext caller,
        Action<RemoteStreamCatchup>? onLocked = null)
    {
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(Wire.RequireId(sessionId));
            RequireRemoteSessionVisibleLocked(s, caller);
            var start = Math.Max(0, afterCommittedSeq);
            active.TryGetValue(s.Id, out var job);
            var pendingKind = job?.Pending?.Kind;
            var pendingId = job?.Pending?.Id;

            var committed = s.Events
                .Where(e => e.Seq > start && e.Item.Kind is not ("draft" or "omitted"))
                .Select(e => new RemoteCommittedEvent(
                    SessionId: s.Id,
                    CommittedSeq: e.Seq,
                    Kind: e.Item.Kind,
                    TaskId: e.Item.Task,
                    Phase: e.Item.Phase?.ToString(),
                    Text: e.Item.Kind is "answer" or "accepted" or "steerAccepted" or "answered" or "access"
                        or "actionApproved" or "actionDenied" or "stopped" or "failed" or "interrupt" or "tool" or "toolResult"
                        ? e.Item.Text
                        : null,
                    Code: e.Item.Code,
                    PendingKind: e.Seq == s.Seq ? pendingKind : null,
                    PendingDecisionId: e.Seq == s.Seq ? pendingId : null))
                .ToArray();

            var deltas = new List<RemoteDeltaChunk>();
            long activeEpoch = 0;
            long activeDeltaSeq = 0;
            if (job is not null && (job.Streaming || job.Visible.Length > 0))
            {
                activeEpoch = job.StreamEpoch;
                activeDeltaSeq = job.DeltaSeq;
                if (lastStreamEpoch == job.StreamEpoch &&
                    lastDeltaSeq >= job.FirstBufferedDeltaSeq - 1 &&
                    lastDeltaSeq <= job.DeltaSeq)
                {
                    // R-73 (D-141, #426): In-window catchup replays only incremental deltas without copying full Visible text.
                    foreach (var (dSeq, chunk) in job.DeltaRing)
                    {
                        if (dSeq > lastDeltaSeq)
                        {
                            deltas.Add(new RemoteDeltaChunk(
                                s.Id, job.Id, job.StreamEpoch, dSeq, chunk, AccumulatedText: null, IsSnapshotResync: false));
                        }
                    }
                }
                else if (job.Visible.Length > 0)
                {
                    // Ring window slid past client cursor or new streamEpoch -> emit snapshot alignment chunk.
                    var fullText = job.Visible.ToString();
                    deltas.Add(new RemoteDeltaChunk(
                        s.Id, job.Id, job.StreamEpoch, job.DeltaSeq, fullText, fullText, IsSnapshotResync: true));
                }
            }

            var catchup = new RemoteStreamCatchup(
                SessionId: s.Id,
                CurrentCommittedSeq: s.Seq,
                CommittedEvents: committed,
                ActiveStreamEpoch: activeEpoch,
                ActiveDeltaSeq: activeDeltaSeq,
                Deltas: deltas.ToArray());
            onLocked?.Invoke(catchup);
            return catchup;
        }
    }

    private void RequireRemoteSessionVisibleLocked(Conversation s, RemoteCallerContext caller)
    {
        // Q7: incognito, tutorial, and unbound sessions are excluded from remote access.
        if (s.Incognito || s.Tutorial || string.IsNullOrEmpty(s.Workspace))
            throw new DeskError("REMOTE_CONTENT_FORBIDDEN");
        if (caller.AllowedWorkspaces is { } allowed &&
            !allowed.Contains(s.Workspace, StringComparer.Ordinal))
            throw new DeskError("REMOTE_WORKSPACE_FORBIDDEN");
    }

    private void RequireRemoteWorkspaceAllowedLocked(string workspaceId, RemoteCallerContext caller)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || !workspaces.ContainsKey((workspaceId, false)))
            throw new DeskError("REMOTE_WORKSPACE_FORBIDDEN");
        if (caller.AllowedWorkspaces is { } allowed &&
            !allowed.Contains(workspaceId, StringComparer.Ordinal))
            throw new DeskError("REMOTE_WORKSPACE_FORBIDDEN");
    }

    private void AuthorizeRemoteOperation(string operation, RemoteCallerContext caller)
    {
        if (!DesktopOperationPolicy.TryMapRemote(operation, caller.IsOperator, out var actor, out var opKind))
            throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
        if (!operationAuthorizer.IsAllowed(actor, opKind))
            throw new DeskError(caller.IsOperator ? "REMOTE_CAPABILITY_FORBIDDEN" : "REMOTE_ROLE_FORBIDDEN");
    }

    /// <summary>M18 (#426). Pure-read remote query endpoint (zero journal/org/receipt side effects).</summary>
    public JsonElement InvokeRemoteQuery(string operation, JsonElement input, RemoteCallerContext caller)
    {
        if (operation is not ("list" or "snapshot" or "lookup" or "search" or "files" or "attachment" or "materialCard" or "memoryList" or "output"))
            throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
        AuthorizeRemoteOperation(operation, caller);

        if (operation == "files")
        {
            var req = input.Input<FilesInput>();
            lock (sync)
            {
                if (closed) throw new DeskError("DENIED");
                var s = log.Read(Wire.RequireId(req.Session));
                RequireRemoteSessionVisibleLocked(s, caller);
            }
            return Browse("files", input);
        }

        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            object result = operation switch
            {
                "list" => RemoteListSessionsPureReadLocked(caller),
                "snapshot" => RemoteSnapshotLocked(input.Input<PageInput>(), caller),
                "lookup" => RemoteLookupLocked(input.Input<RequestRef>(), caller),
                "search" => RemoteSearchLocked(input.Input<SearchInput>(), caller),
                "attachment" => RemoteAttachmentLocked(input.Input<AttachmentRef>(), caller),
                "materialCard" => RemoteMaterialCardLocked(input.Input<MaterialQuery>(), caller),
                "memoryList" => RemoteMemoryListLocked(input.Input<MemoryListInput>(), caller),
                "output" => RemoteOutputLocked(input.Input<OutputInput>(), caller),
                _ => throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN")
            };
            return JsonSerializer.SerializeToElement(result, AgentJsonContext.GetStrictTypeInfo(result.GetType()));
        }
    }

    /// <summary>M18 (#426). Operator-only remote command execution without going through loopback HTTP.</summary>
    public JsonElement InvokeRemoteCommand(
        string operation,
        JsonElement input,
        RemoteCallerContext caller,
        bool allowElevatedAccess = false)
    {
        if (operation is not ("create" or "fork" or "organize" or "draft" or "attach" or "detach" or "erase"
            or "submit" or "void" or "steer" or "stop" or "answer" or "route" or "access" or "compress"
            or "memorySave" or "memoryDelete"))
            throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
        AuthorizeRemoteOperation(operation, caller);

        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            currentRemoteCaller = caller;
            try
            {
                object result = operation switch
                {
                    "create" => RemoteCreateLocked(input.Input<RemoteCreateSessionInput>(), caller),
                    "fork" => RemoteForkLocked(input.Input<ForkInput>(), caller),
                    "organize" => RemoteSessionChecked(input.Input<OrganizeInput>(), x => x.Session, caller, Organize,
                        checkExecutor: input.Input<OrganizeInput>().Action == "agent"),
                    "draft" => RemoteSessionChecked(input.Input<DraftInput>(), x => x.Session, caller, Save, checkExecutor: true),
                    "attach" => RemoteSessionChecked(input.Input<AttachInput>(), x => x.Session, caller, Attach, checkExecutor: true),
                    "detach" => RemoteSessionChecked(input.Input<DetachInput>(), x => x.Session, caller, Detach, checkExecutor: true),
                    "erase" => RemoteSessionChecked(input.Input<EraseInput>(), x => x.Session, caller, Erase, checkExecutor: true),
                    "submit" => RemoteSubmitLocked(input.Input<Submission>(), retire: false, caller),
                    "void" => RemoteSubmitLocked(input.Input<Submission>(), retire: true, caller),
                    "steer" => RemoteSessionChecked(input.Input<SteerInput>(), x => x.Session, caller, Steer, checkExecutor: true),
                    "stop" => RemoteSessionChecked(input.Input<StopInput>(), x => x.Session, caller, Stop, checkExecutor: false),
                    "answer" => RemoteSessionChecked(input.Input<AnswerInput>(), x => x.Session, caller, Answer, checkExecutor: true),
                    "route" => RemoteRouteLocked(input.Input<RouteInput>(), caller),
                    "access" => RemoteChangeAccessLocked(input.Input<AccessInput>(), caller, allowElevatedAccess),
                    "compress" => RemoteSessionChecked(input.Input<SessionVersion>(), x => x.Session, caller, Compress, checkExecutor: true),
                    "memorySave" => RemoteMemorySaveLocked(input.Input<MemorySaveInput>(), caller),
                    "memoryDelete" => RemoteMemoryDeleteLocked(input.Input<MemoryDeleteInput>(), caller),
                    _ => throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN")
                };
                return JsonSerializer.SerializeToElement(result, AgentJsonContext.GetStrictTypeInfo(result.GetType()));
            }
            finally
            {
                currentRemoteCaller = null;
            }
        }
    }

    private object RemoteListSessionsPureReadLocked(RemoteCallerContext caller)
    {
        var entries = new List<(string Id, DateTimeOffset Updated, Conversation Conv, Note? Naming, DateTimeOffset? NamingTime,
            string? Grouped, DateTimeOffset? GroupTime)>();
        var facts = new Dictionary<string, OrganizationSessionFact>(StringComparer.Ordinal);
        var links = new HashSet<ProjectRelation>();
        var allowedSet = caller.AllowedWorkspaces is not null
            ? new HashSet<string>(caller.AllowedWorkspaces, StringComparer.Ordinal)
            : null;

        foreach (var id in log.List())
        {
            try
            {
                var s = log.Read(id);
                // Q7 filter: exclude incognito, tutorial, unbound, and unauthorized workspaces.
                if (s.Incognito || s.Tutorial || string.IsNullOrEmpty(s.Workspace)) continue;
                if (allowedSet != null && !allowedSet.Contains(s.Workspace)) continue;
                var stamp = s.Events.Last(e => e.Item.Kind is not ("read" or "unread")).Time;
                foreach (var entry in s.OwnEvents)
                    if (entry.Item.Links is { } edges) links.UnionWith(edges);
                var naming = s.OwnEvents.LastOrDefault(e => e.Item.Kind == "projectName");
                var grouping = s.OwnEvents.LastOrDefault(e => e.Item.Kind is "ungroup" or "group" or "project");
                facts[id] = FactFrom(id, s, stamp);
                entries.Add((id, stamp, s, naming?.Item, naming?.Time,
                    grouping == null ? null : grouping.Item.Kind == "ungroup" ? "ungroup" : "group",
                    grouping?.Time));
            }
            catch (Exception ex) when (ex is IOException or JsonException or DeskError or UnauthorizedAccessException) { }
        }

        // Pure-read invariant: NEVER persist reconcile or consume notices on remote list!
        var orgSnap = org.ReadSnapshot(facts, persistReconcile: false, consumeDetachNotice: false);
        var rows = new List<(DateTimeOffset Updated, SessionListRowView Row)>(entries.Count);
        var worktrees = new Dictionary<string, ManagedWorktreeEntry?>(StringComparer.Ordinal);
        foreach (var item in entries)
        {
            orgSnap.Memberships.TryGetValue(item.Id, out var groupId);
            var tagIds = orgSnap.SessionTags.GetValueOrDefault(item.Id) ?? [];
            var s = item.Conv;
            if (!worktrees.TryGetValue(s.Workspace, out var wt))
                worktrees.Add(s.Workspace, wt = managedWorktrees.FindByWorkspace(s.Workspace));
            orgSnap.PendingIntents.TryGetValue(item.Id, out var pendingIntent);
            rows.Add((item.Updated, new SessionListRowView(item.Id, s.ListTitle, s.ReadOnly, s.Seq, item.Updated,
                s.Events[0].Time, s.Workspace, s.Project, s.Tutorial, s.Pinned, s.Unread, s.Archived, Seated(s),
                s.Task, s.Busy && !active.ContainsKey(item.Id), s.Events.LastOrDefault(Conversation.Ended)?.Seq,
                item.Naming?.Text, item.NamingTime, item.Grouped, item.GroupTime, active.ContainsKey(item.Id),
                s.Draft.Length + s.DraftFiles.Length != 0, s.Blank, active.GetValueOrDefault(item.Id)?.Pending?.Kind,
                ParentWorkspace: wt?.CleanedAt != null ? wt.ParentWorkspaceId : null,
                ParentProject: wt?.CleanedAt != null ? Path.GetFileName(wt.ParentRootPath) : null,
                WorktreeState: wt == null ? null : wt.CleanedAt != null ? "cleaned" : "active",
                WorktreeBranch: wt?.BranchName, GroupId: groupId, TagIds: tagIds,
                PendingGroupId: pendingIntent?.GroupId, PendingTagIds: pendingIntent?.TagIds ?? [],
                ModelLabel: ModelLabelFor(s))));
        }

        return new SessionListView(
            [],
            "longe",
            null,
            rows.OrderByDescending(x => x.Updated).Select(x => x.Row).ToArray(),
            links.OrderBy(t => t.Distance).Select(t => new ProjectEdgeView(t.Parent, t.Child)).ToArray(),
            orgSnap.OrgRevision, orgSnap.OrganizationBroken,
            [],
            orgSnap.Tags, orgSnap.Groups);
    }

    private object RemoteSnapshotLocked(PageInput input, RemoteCallerContext caller)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        return Snapshot(input);
    }

    private object RemoteLookupLocked(RequestRef input, RemoteCallerContext caller)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        return Lookup(input);
    }

    private object RemoteSearchLocked(SearchInput input, RemoteCallerContext caller)
    {
        var raw = (SearchResultsView)Search(input);
        var allowedSet = caller.AllowedWorkspaces is not null
            ? new HashSet<string>(caller.AllowedWorkspaces, StringComparer.Ordinal)
            : null;
        var filtered = raw.Matches.Where(m =>
        {
            if (!log.Exists(m.Session)) return false;
            var s = log.Read(m.Session);
            if (s.Incognito || s.Tutorial || string.IsNullOrEmpty(s.Workspace)) return false;
            return allowedSet == null || allowedSet.Contains(s.Workspace);
        }).ToArray();
        return raw with { Matches = filtered };
    }

    private object RemoteAttachmentLocked(AttachmentRef input, RemoteCallerContext caller)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        return ReadAttachment(input);
    }

    private object RemoteMaterialCardLocked(MaterialQuery input, RemoteCallerContext caller)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        return InspectCard(input);
    }

    private object RemoteMemoryListLocked(MemoryListInput input, RemoteCallerContext caller)
    {
        // Q7: local-only (global) memory is forbidden remotely.
        if (string.Equals(input.Scope, "global", StringComparison.OrdinalIgnoreCase))
            throw new DeskError("REMOTE_CONTENT_FORBIDDEN");
        if (string.IsNullOrEmpty(input.Session))
            throw new DeskError("REMOTE_CONTENT_FORBIDDEN");
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        var view = (MemoryListView)MemoryList(input with { Scope = "project" });
        // The local panel lists pending proposals and archived batches of every project and of this device.
        bool Mine(string kind, string id) => kind == "project" && string.Equals(id, s.Workspace, StringComparison.Ordinal);
        return view with
        {
            Candidates = view.Candidates.Where(c => Mine(c.ScopeKind, c.ScopeId)).ToArray(),
            ArchivedBatches = view.ArchivedBatches
                .Select(b => b with { Items = b.Items.Where(m => Mine(m.ScopeKind, m.ScopeId)).ToArray() })
                .Where(b => b.Items.Length > 0)
                .Select(b => b with { Count = b.Items.Length })
                .ToArray()
        };
    }

    private object RemoteOutputLocked(OutputInput input, RemoteCallerContext caller)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        return Output(input);
    }

    private object RemoteCreateLocked(RemoteCreateSessionInput input, RemoteCallerContext caller)
    {
        if (string.IsNullOrEmpty(input.WorkspaceId) && string.IsNullOrEmpty(input.ProjectSession))
            throw new DeskError("REMOTE_CONTENT_FORBIDDEN");
        // Create answers a repeated id with the conversation that already exists. Check that one first, or a
        // guessed id would bind a private local conversation to a project the device can read.
        Conversation? existing = log.Exists(Wire.RequireId(input.Session)) ? log.Read(input.Session) : null;
        if (existing is not null) RequireRemoteSessionVisibleLocked(existing, caller);
        if (!string.IsNullOrEmpty(input.ProjectSession))
        {
            var src = log.Read(Wire.RequireId(input.ProjectSession));
            RequireRemoteSessionVisibleLocked(src, caller);
            if (existing is not null && !string.Equals(existing.Workspace, src.Workspace, StringComparison.Ordinal))
                throw new DeskError("CONFLICT");
            return Create(new CreateInput(input.Session, Tutorial: false, ProjectSession: input.ProjectSession, Agent: input.Agent, Incognito: false));
        }

        var wsId = input.WorkspaceId!;
        RequireRemoteWorkspaceAllowedLocked(wsId, caller);
        if (existing is not null && !string.Equals(existing.Workspace, wsId, StringComparison.Ordinal))
            throw new DeskError("CONFLICT");
        var created = Create(new CreateInput(input.Session, Tutorial: false, ProjectSession: null, Agent: input.Agent, Incognito: false));
        var s = log.Read(input.Session);
        if (string.IsNullOrEmpty(s.Workspace))
        {
            var root = workspaces[(wsId, false)].Root;
            var name = Path.GetFileName(root);
            log.Append(s, new Note("project", "已绑定项目 " + name, Workspace: wsId, Project: name));
            View(s).BindWorkspace(wsId);
            return new SessionSeqView(s.Id, s.Seq);
        }
        return created;
    }

    private object RemoteForkLocked(ForkInput input, RemoteCallerContext caller)
    {
        var src = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(src, caller);
        return Fork(input);
    }

    private object RemoteSessionChecked<TInput>(
        TInput input,
        Func<TInput, string> getSession,
        RemoteCallerContext caller,
        Func<TInput, object> action,
        bool checkExecutor = false)
    {
        var s = log.Read(Wire.RequireId(getSession(input)));
        RequireRemoteSessionVisibleLocked(s, caller);
        if (checkExecutor) RequireRemoteExecutor(s);
        return action(input);
    }

    /// <summary>
    /// A local agent runs outside the host sandbox. A lead conversation starts child turns on its own, and those
    /// carry no remote stamp, so a device could reach past its cap through them. Neither takes remote instructions.
    /// </summary>
    private static void RequireRemoteExecutor(Conversation s)
    {
        if (LocalAgents.Seat(s.Model) != null || IsLeadSession(s))
            throw new DeskError("REMOTE_EXECUTOR_RESTRICTED");
    }

    /// <summary>
    /// M18 (#427). The owner lowered a device while it is steering a turn: lower that turn now and judge its
    /// pending approval again. A raised cap never loosens a running turn; only the owner's own mode change does.
    /// </summary>
    public void OnRemoteDeviceCapChanged(string deviceId, string cap)
    {
        lock (sync)
        {
            if (closed) return;
            var next = ParseCapMode(cap);
            foreach (var job in active.Values.ToArray())
            {
                var s = job.Session;
                if (s.RemoteTurn is not { Kind: "clamped" } turn ||
                    !string.Equals(turn.DeviceId, deviceId, StringComparison.Ordinal) ||
                    AccessRank(next) >= AccessRank(ParseCapMode(turn.Cap))) continue;
                var stamp = turn with { Cap = FormatAccessMode(next), Seq = s.Seq + 1 };
                var effective = EffectiveModeFor(s.Mode, stamp);
                // Tighten the running tools first. They must not stay loose if the record cannot be written.
                job.Project?.SetMode(effective);
                var (code, _) = ProjectTools.AccessMeta(s.Mode);
                var label = ProjectTools.AccessMeta(effective).Label;
                log.Append(s, new Note("access",
                    $"远端设备（{turn.DeviceName ?? deviceId}）的权限已被调低，本轮按{label}执行", Code: code, RemoteTurn: stamp));
                ApplyLiveAccess(job, effective, label);
            }
        }
    }

    private object RemoteSubmitLocked(Submission input, bool retire, RemoteCallerContext caller)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        if (!retire) RequireRemoteExecutor(s);
        // Skills R-11 / R-13, Workbench R-73 (Q7): device-global local skills live outside allowedWorkspaces.
        if (input.SkillReview != null)
            throw new DeskError("REMOTE_CONTENT_FORBIDDEN");
        return LibrarySubmit(input, retire, null, null);
    }

    private object RemoteRouteLocked(RouteInput input, RemoteCallerContext caller)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        RequireRemoteExecutor(s);
        if (LocalAgents.Seat(input.Model) != null)
            throw new DeskError("REMOTE_EXECUTOR_RESTRICTED");
        return Route(input);
    }

    private object RemoteChangeAccessLocked(AccessInput input, RemoteCallerContext caller, bool allowElevatedAccess)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        RequireRemoteExecutor(s);
        if (!projectTools || !Enum.IsDefined(input.Mode))
            throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
        if (input.Mode is AccessMode.AcceptEdits or AccessMode.Full)
        {
            if (!allowElevatedAccess)
                throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
            var cap = ParseCapMode(caller.EffectiveCap);
            if (AccessRank(input.Mode) > AccessRank(cap))
                throw new DeskError("REMOTE_CAPABILITY_FORBIDDEN");
        }
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        if (input.Expected < 0 || input.Expected > s.Seq ||
            s.Events.Skip((int)input.Expected).Any(e => e.Item.Kind is "access" or "revoke" or "archive" ||
                e.Item.RemoteTurn?.Kind == "clamped"))
            throw new DeskError("STALE_DECISION");

        var (code, label) = ProjectTools.AccessMeta(input.Mode);
        // Remote mode changes NEVER release a clamped turn to LocalOnly/Released; they keep Clamped bounded by cap!
        var nextRemote = s.RemoteTurn is { Kind: "clamped" }
            ? ComputeClampedStamp(s, caller, s.Seq + 1)
            : s.RemoteTurn;
        log.Append(s, new Note("access", $"远端设备（{caller.DeviceName}）将访问权限改为{label}", Code: code, RemoteTurn: nextRemote));
        if (active.TryGetValue(s.Id, out var job))
        {
            var eff = EffectiveModeFor(input.Mode, nextRemote);
            ApplyLiveAccess(job, eff, label);
        }
        else
        {
            View(s).BumpRevision();
        }
        return new SeqView(s.Seq);
    }

    private object RemoteMemorySaveLocked(MemorySaveInput input, RemoteCallerContext caller)
    {
        if (string.Equals(input.ScopeKind, "global", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(input.Session))
            throw new DeskError("REMOTE_CONTENT_FORBIDDEN");
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        // Settings belong to the whole device, not to one project.
        if (input.Action is not ("create" or "update" or "promote"))
            throw new DeskError("REMOTE_CONTENT_FORBIDDEN");
        RequireProjectMemoryLocked(s, input.MemoryId, input.CandidateId);
        return MemorySave(input with { ScopeKind = "project", ScopeId = s.Workspace });
    }

    private object RemoteMemoryDeleteLocked(MemoryDeleteInput input, RemoteCallerContext caller)
    {
        if (string.IsNullOrEmpty(input.Session))
            throw new DeskError("REMOTE_CONTENT_FORBIDDEN");
        var s = log.Read(Wire.RequireId(input.Session));
        RequireRemoteSessionVisibleLocked(s, caller);
        RequireProjectMemoryLocked(s, input.MemoryId, input.CandidateId);
        return MemoryDelete(input);
    }

    /// <summary>Ids come from the device. Only entries of this conversation's own project may be touched.</summary>
    private void RequireProjectMemoryLocked(Conversation s, string? memoryId, string? candidateId)
    {
        if (!string.IsNullOrWhiteSpace(memoryId) &&
            Memory.Store.GetMemoryByIdAsync(memoryId).GetAwaiter().GetResult() is { } m &&
            (m.ScopeKind != MemoryScopeKind.Project || !string.Equals(m.ScopeId, s.Workspace, StringComparison.Ordinal)))
            throw new DeskError("REMOTE_CONTENT_FORBIDDEN");
        if (!string.IsNullOrWhiteSpace(candidateId) &&
            Memory.Store.GetCandidateByIdAsync(candidateId).GetAwaiter().GetResult() is { } c &&
            (c.ScopeKind != MemoryScopeKind.Project || !string.Equals(c.ScopeId, s.Workspace, StringComparison.Ordinal)))
            throw new DeskError("REMOTE_CONTENT_FORBIDDEN");
    }
}
