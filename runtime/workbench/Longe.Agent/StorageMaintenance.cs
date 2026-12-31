using Longe.Agent.Core;
using Longe.LocalStorage;

namespace Longe.Agent;

// D-113, R-12, R-58 (#303). Result of trusted Host-only permanent deletion of a single archived idle session.
public sealed record SessionDeletionResult(
    bool Deleted,
    string SessionId,
    int RemovedAttachments,
    int KeptSharedAttachments,
    int RemovedArtifacts,
    int KeptSharedArtifacts,
    bool RemovedSidecar,
    bool RemovedFromOrganization,
    bool GroupDisbanded,
    string? DisbandedGroupId,
    long OrgRevision);

// D-86 (#160). Trusted Host-only runtime maintenance snapshots and safe archived-attachment erasure.
// Never exposed through Invoke() / /api/service / /api/authority so signed pages and Agents have zero access.
public sealed record StorageLiveSession(
    string SessionId,
    string Title,
    bool Archived,
    bool ReadOnly,
    bool Busy,
    bool Tutorial,
    string[] DraftAttachmentIds,
    string[] SentAttachmentIds,
    StorageAttachmentEntry[] SentAttachments,
    string[] LiveArtifactIds,
    string[] AllArtifactIds,
    bool Damaged=false,
    string[]? CompanionFiles=null);

public sealed record StorageAttachmentEntry(string Id,string Name,long Size);

public sealed record StorageLiveState(
    string StoreDirectory,
    string[] ActiveSessionIds,
    string[] LiveUploadAttachmentIds,
    StorageLiveSession[] Sessions);

internal sealed record WorktreeChoiceInput(string Session,long Expected,string Choice);

public sealed partial class AgentDesk
{
    // Issue #280. Read-only, non-blocking-bounded snapshot of opaque in-flight task/job IDs
    // for host.lifecycle quit attribution only. Never exposes prompts, titles or paths.
    public string[] SnapshotInFlightTaskIds()
    {
        var entered = false;
        try
        {
            Monitor.TryEnter(sync, TimeSpan.FromMilliseconds(200), ref entered);
            if (!entered || deskState == DeskState.Disposed) return [];
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var job in active.Values)
                if (!string.IsNullOrEmpty(job.Id)) ids.Add(job.Id);
            foreach (var review in activeColdReviews.Values)
                if (!string.IsNullOrEmpty(review.ReviewId)) ids.Add(review.ReviewId);
            foreach (var verify in activeHostVerifies.Values)
                if (!string.IsNullOrEmpty(verify.RunId)) ids.Add(verify.RunId);
            return ids.Count == 0 ? [] : [.. ids.Order(StringComparer.Ordinal)];
        }
        finally
        {
            if (entered) Monitor.Exit(sync);
        }
    }

    private readonly ManagedWorktreeStore managedWorktrees;

    public ManagedWorktreeStore ManagedWorktrees=>managedWorktrees;

    public void RegisterManagedWorktree(ManagedWorktreeEntry entry)=>managedWorktrees.Upsert(entry,persist:true);

    public IReadOnlyList<string> ActiveToolDirectories()
    {
        lock (sync)
        {
            if (closed) return [];
            return active.Values
                .Select(j=>j.Project?.Root)
                .Where(p=>!string.IsNullOrWhiteSpace(p))
                .Select(p=>p!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
    }

    // The original .events workspace never changes. A choice is scoped to exactly one
    // session, and expires when that session is archived again or access is withdrawn.
    private bool ChoseParent(Conversation s,ManagedWorktreeEntry entry) =>
        entry.ParentConsentSessions?.TryGetValue(s.Id,out var accepted)==true &&
        accepted>0 && accepted<=s.Seq &&
        !s.Events.Any(e=>e.Seq>accepted && e.Item.Kind is "archive" or "revoke");

    private ManagedWorktreeEntry? NeedsWorktreeChoice(Conversation s)
    {
        if (s.Workspace.Length==0 || !workspaces.ContainsKey((s.Workspace,false))) return null;
        var wt=managedWorktrees.FindByWorkspace(s.Workspace);
        return wt?.CleanedAt!=null && !ChoseParent(s,wt) ? wt : null;
    }

    private bool TryResolveManagedWorktree(Conversation s,out string root,out string effectiveWorkspace)
    {
        root="";
        effectiveWorkspace="";
        var wt=managedWorktrees.FindByWorkspace(s.Workspace);
        if (wt==null) return false;
        if (!workspaces.ContainsKey((s.Workspace,false))) throw new DeskError("FOLDER");
        if (ChoseParent(s,wt))
        {
            root=WorktreeAutoCleanup.Normalize(wt.ParentRootPath);
            effectiveWorkspace=wt.ParentWorkspaceId;
        }
        else if (wt.CleanedAt!=null) throw new DeskError("WORKTREE_CLEANED");
        else if (wt.EffectiveWorkspaceId!=null)
        {
            root=WorktreeAutoCleanup.Normalize(wt.WorktreePath);
            effectiveWorkspace=wt.EffectiveWorkspaceId;
        }
        else return false;
        if (!WorktreeAutoCleanup.TrustedRoot(root,effectiveWorkspace)) throw new DeskError("FOLDER");
        return true;
    }

    private object WorktreePreview(SessionInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        var wt=NeedsWorktreeChoice(s) ?? throw new DeskError("STALE");
        return new WorktreeResumeView(s.Seq, wt.ParentWorkspaceId, wt.ParentRootPath, wt.BranchName);
    }

    private object ChooseWorktreeResume(WorktreeChoiceInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        Fresh(s,input.Expected);
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        if (s.Busy || IsSessionBusy(s.Id)) throw new DeskError("BUSY");
        var wt=NeedsWorktreeChoice(s) ?? throw new DeskError("STALE");
        if (!WorktreeAutoCleanup.TrustedRoot(wt.ParentRootPath,wt.ParentWorkspaceId)) throw new DeskError("FOLDER");
        switch (input.Choice)
        {
            case "rebuild":
                if (!WorktreeAutoCleanup.RebuildFromBranch(wt,managedWorktrees))
                    throw new DeskError("WORKTREE_REBUILD_FAILED");
                var rebuilt=managedWorktrees.FindByWorkspace(s.Workspace)!;
                Remember(rebuilt.EffectiveWorkspaceId ?? rebuilt.WorkspaceId,WorktreeAutoCleanup.Normalize(rebuilt.WorktreePath));
                return new WorktreeChoiceView(true, "rebuild", rebuilt.BranchName, rebuilt.WorktreePath);
            case "parent":
                var consent=new Dictionary<string,long>(wt.ParentConsentSessions ?? [],StringComparer.Ordinal) {[s.Id]=s.Seq};
                managedWorktrees.Upsert(wt with {ParentConsentSessions=consent});
                return new WorktreeChoiceView(true, "parent", ParentWorkspace: wt.ParentWorkspaceId);
            default:
                throw new DeskError("BAD_INPUT");
        }
    }

    public WorktreeEvaluation[] ScanManagedWorktrees(
        IReadOnlyCollection<string> activeTerminalFolders,
        TimeSpan quietPeriod,
        DateTimeOffset? now=null,
        IGitWorktreeRunner? runner=null)
    {
        WorktreeEvaluationContext ctx;
        ManagedWorktreeEntry[] entries;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            entries=managedWorktrees.Load().ToArray();
            if (entries.Length==0) return [];
            ctx=BuildWorktreeContextLocked(activeTerminalFolders,quietPeriod,now ?? Now);
        }
        return entries.Select(e=>WorktreeAutoCleanup.Evaluate(e,ctx,runner)).ToArray();
    }

    public WorktreeCleanOutcome CleanManagedWorktree(
        string workspaceId,
        IReadOnlyCollection<string> activeTerminalFolders,
        TimeSpan quietPeriod,
        bool persistMetadata=true,
        DateTimeOffset? now=null,
        IGitWorktreeRunner? runner=null)
    {
        WorktreeEvaluationContext ctx;
        ManagedWorktreeEntry? entry;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            entry=managedWorktrees.FindByWorkspace(workspaceId);
            if (entry==null)
                return new(workspaceId,"","",false,true,WorktreeBlockReason.NotManaged,0,"未找到托管工作树登记。",[]);
            ctx=BuildWorktreeContextLocked(activeTerminalFolders,quietPeriod,now ?? Now);
            // Keep new work, restores, and changes to this binding out of the removal window.
            return WorktreeAutoCleanup.CleanOne(entry,ctx,managedWorktrees,runner,persistMetadata);
        }
    }

    private WorktreeEvaluationContext BuildWorktreeContextLocked(
        IReadOnlyCollection<string> activeTerminalFolders,
        TimeSpan quietPeriod,
        DateTimeOffset now)
    {
        var activeIds=active.Keys
            .Concat(activeColdReviews.Keys)
            .Concat(activeHostVerifies.Keys)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var toolFolders=active.Values
            .Select(j=>j.Project?.Root)
            .Where(p=>!string.IsNullOrWhiteSpace(p))
            .Select(p=>p!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var list=new List<WorktreeSessionSnapshot>();
        var anyDamaged=false;
        foreach (var id in log.List())
        {
            try
            {
                var s=log.Read(id);
                var last=s.Events.Count>0 ? s.Events[^1].Time : now;
                list.Add(new(s.Id,s.Workspace,s.Archived,s.Busy || IsSessionBusy(s.Id),last));
            }
            catch
            {
                anyDamaged=true;
            }
        }
        return new WorktreeEvaluationContext(now,quietPeriod,list,activeIds,activeTerminalFolders,toolFolders,anyDamaged);
    }

    public static WorktreeEvaluation[] ScanManagedWorktreesOffline(
        string storeDirectory,
        IReadOnlyCollection<string> activeTerminalFolders,
        TimeSpan quietPeriod,
        IReadOnlyList<string>? owners=null,
        DateTimeOffset? now=null,
        IGitWorktreeRunner? runner=null)
    {
        var store=new ManagedWorktreeStore(storeDirectory);
        var entries=store.Load();
        if (entries.Count==0) return [];
        var ctx=BuildWorktreeContextOffline(storeDirectory,activeTerminalFolders,quietPeriod,owners,now ?? DateTimeOffset.UtcNow);
        return entries.Select(e=>WorktreeAutoCleanup.Evaluate(e,ctx,runner)).ToArray();
    }

    public static WorktreeCleanOutcome CleanManagedWorktreeOffline(
        string storeDirectory,
        string workspaceId,
        IReadOnlyCollection<string> activeTerminalFolders,
        TimeSpan quietPeriod,
        bool persistMetadata=true,
        IReadOnlyList<string>? owners=null,
        DateTimeOffset? now=null,
        IGitWorktreeRunner? runner=null)
    {
        var store=new ManagedWorktreeStore(storeDirectory);
        var entry=store.FindByWorkspace(workspaceId);
        if (entry==null)
            return new(workspaceId,"","",false,true,WorktreeBlockReason.NotManaged,0,"未找到托管工作树登记。",[]);
        var ctx=BuildWorktreeContextOffline(storeDirectory,activeTerminalFolders,quietPeriod,owners,now ?? DateTimeOffset.UtcNow);
        return WorktreeAutoCleanup.CleanOne(entry,ctx,store,runner,persistMetadata);
    }

    private static WorktreeEvaluationContext BuildWorktreeContextOffline(
        string storeDirectory,
        IReadOnlyCollection<string> activeTerminalFolders,
        TimeSpan quietPeriod,
        IReadOnlyList<string>? owners,
        DateTimeOffset now)
    {
        var list=new List<WorktreeSessionSnapshot>();
        var anyDamaged=false;
        if (Directory.Exists(storeDirectory))
        {
            var identity=owners is {Count:>0} ? owners[0] : "offline";
            using var reader=new Journal(storeDirectory,identity,TimeProvider.System,owners);
            foreach (var id in reader.List())
            {
                try
                {
                    var s=reader.Read(id);
                    var last=s.Events.Count>0 ? s.Events[^1].Time : now;
                    list.Add(new(s.Id,s.Workspace,s.Archived,s.Busy,last));
                }
                catch
                {
                    anyDamaged=true;
                }
            }
        }
        return new WorktreeEvaluationContext(now,quietPeriod,list,[],activeTerminalFolders,[],anyDamaged);
    }

    public StorageLiveState InspectLiveStorage()
    {
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var activeIds=active.Keys
                .Concat(activeColdReviews.Keys)
                .Concat(activeHostVerifies.Keys)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var uploadIds=uploads.Keys.ToArray();
            var list=new List<StorageLiveSession>();
            foreach (var id in log.List())
            {
                try
                {
                    var s=log.Read(id);
                    list.Add(ProjectLiveSession(s,IsSessionBusy(id),log.DirectoryPath));
                }
                catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException)
                {
                    // An unreadable session is busy and damaged: its artifacts stay, and since its attachment
                    // references cannot be read, no attachment anywhere counts as unreferenced (see StorageCleaner).
                    list.Add(new StorageLiveSession(id,"（已受损会话）",false,true,true,false,[],[],[],[],[],Damaged:true));
                }
            }
            return new StorageLiveState(log.DirectoryPath,activeIds,uploadIds,[..list]);
        }
    }

    public void CleanArtifact(string artifactId)
    {
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            // The in-memory output cache is bounded and ReadOutput checks IsCleaned before serving it,
            // so there is no need to re-read every journal here under the desk lock.
            artifacts.MarkCleaned(artifactId);
        }
    }

    // D-39, D-86 (#160). Trusted Host-only erasure of an archived session's attachment bytes.
    // Re-verifies under lock that the attachment is NOT used by any active job, live draft/upload,
    // or non-archived fork/branch. Returns false (safely skipped) if live references changed.
    public bool EraseArchivedAttachment(string sessionId,string attachmentId)
    {
        lock (sync)
        {
            if (closed) return false;
            binding.Space.RequireChange();
            var s=log.Read(Wire.RequireId(sessionId));
            if (!s.Archived || s.ReadOnly || s.Busy || IsSessionBusy(s.Id)) return false;
            var stamp=Sent(s).FirstOrDefault(f=>f.Id==attachmentId);
            if (stamp==null) return false;
            if (IsErased(stamp.Id)) return false;
            if (uploads.ContainsKey(stamp.Id)) return false;
            // Re-verify across ALL sessions: never erase if any unarchived session or any live draft/active job refers to it.
            foreach (var otherId in log.List())
            {
                Conversation other;
                try { other=log.Read(otherId); }
                catch { return false; }
                if (other.DraftFiles.Any(f=>f.Id==stamp.Id)) return false;
                if ((!other.Archived || other.Busy || IsSessionBusy(other.Id)) &&
                    Sent(other).Any(f=>f.Id==stamp.Id))
                    return false;
            }
            log.Own();
            var path=AttachmentFile(stamp.Id);
            if (LocalPathProbe.InspectKind(path)!=LocalPathEntryKind.RegularFile) return false;
            OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(path)!);
            // D-39 order: replace content bytes first, then append journal erasure record.
            Wire.Write(path,[]);
            erasedIds.Add(stamp.Id);
            log.Append(s,new Note("erased","已删除附件「"+stamp.Name+"」的内容",Attachments:[stamp]));
            return true;
        }
    }

    private static StorageLiveSession ProjectLiveSession(Conversation s,bool isActive,string directoryPath)
    {
        var revokeSeq=Math.Max(s.Origin?.RedactedThrough ?? 0,
            s.Events.LastOrDefault(e=>e.Item.Kind=="revoke")?.Seq ?? 0);
        var sent=Sent(s).GroupBy(f=>f.Id,StringComparer.Ordinal).Select(g=>g.First()).ToArray();
        var liveArtifacts=s.Events
            .Where(e=>e.Seq>revokeSeq && e.Item.Artifacts is {Length:>0})
            .SelectMany(e=>e.Item.Artifacts!)
            .Select(a=>a.ArtifactId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var allArtifacts=s.Events
            .Where(e=>e.Item.Artifacts is {Length:>0})
            .SelectMany(e=>e.Item.Artifacts!)
            .Select(a=>a.ArtifactId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var draftAndQueuedAttachmentIds=s.DraftFiles.Select(f=>f.Id)
            .Concat(s.Steers.Values.Where(st=>st.Status=="queued").SelectMany(st=>st.Attachments).Select(f=>f.Id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var companion=File.Exists(Path.Combine(directoryPath,ActiveWorkSidecar.FileName(s.Id)))
            ? new[]{ActiveWorkSidecar.FileName(s.Id)} : Array.Empty<string>();
        return new StorageLiveSession(
            s.Id,
            s.ListTitle,
            s.Archived,
            s.ReadOnly,
            isActive || s.Busy,
            s.Tutorial,
            draftAndQueuedAttachmentIds,
            sent.Select(f=>f.Id).ToArray(),
            sent.Select(f=>new StorageAttachmentEntry(f.Id,f.Name,f.Size)).ToArray(),
            liveArtifacts,
            allArtifacts,
            CompanionFiles:companion);
    }

    // Read-only fallback when the workbench AgentDesk is not currently bound in Host memory.
    public static StorageLiveState InspectStoreOffline(string storeDirectory,IReadOnlyList<string>? owners=null)
    {
        if (!Directory.Exists(storeDirectory))
            return new StorageLiveState(storeDirectory,[],[],[]);
        var identity=owners is {Count:>0} ? owners[0] : "offline";
        using var reader=new Journal(storeDirectory,identity,TimeProvider.System,owners);
        var list=new List<StorageLiveSession>();
        foreach (var id in reader.List())
        {
            try
            {
                    var s=reader.Read(id);
                    list.Add(ProjectLiveSession(s,false,storeDirectory));
            }
            catch
            {
                list.Add(new StorageLiveSession(id,"（已受损会话）",false,true,true,false,[],[],[],[],[],Damaged:true));
            }
        }
        return new StorageLiveState(storeDirectory,[],[],[..list]);
    }

    public static void CleanArtifactOffline(string storeDirectory,string artifactId,IReadOnlyList<string>? owners=null)
    {
        var identity=owners is {Count:>0} ? owners[0] : "offline";
        var store=new ArtifactStore(Path.Combine(storeDirectory,"artifacts"),identity,owners);
        store.MarkCleaned(artifactId);
    }

    public static bool EraseArchivedAttachmentOffline(string storeDirectory,string sessionId,string attachmentId,
        IReadOnlyList<string>? owners=null)
    {
        var identity=owners is {Count:>0} ? owners[0] : "offline";
        using var journal=new Journal(storeDirectory,identity,TimeProvider.System,owners);
        var s=journal.Read(Wire.RequireId(sessionId));
        if (!s.Archived || s.ReadOnly || s.Busy) return false;
        var stamp=Sent(s).FirstOrDefault(f=>f.Id==attachmentId);
        if (stamp==null) return false;
        var path=Path.Combine(storeDirectory,"attachments",Wire.RequireId(attachmentId)+".bin");
        if (LocalPathProbe.InspectKind(path)!=LocalPathEntryKind.RegularFile) return false;
        if (new FileInfo(path).Length==0) return false;
        foreach (var otherId in journal.List())
        {
            Conversation other;
            try { other=journal.Read(otherId); }
            catch { return false; }
            if (other.DraftFiles.Any(f=>f.Id==stamp.Id)) return false;
            if ((!other.Archived || other.Busy) && Sent(other).Any(f=>f.Id==stamp.Id)) return false;
        }
        journal.Own();
        OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(path)!);
        Wire.Write(path,[]);
        journal.Append(s,new Note("erased","已删除附件「"+stamp.Name+"」的内容",Attachments:[stamp]));
        return true;
    }

    // D-113, R-12, R-58 (#303). Trusted Host-only permanent deletion of a single archived idle session.
    // NEVER added to AgentDesk.Invoke(), ServiceProtocol.Operations, DesktopOperationPolicy, or model tools.
    public object DeleteArchivedSession(string sessionId,long expectedSeq)
    {
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            Wire.RequireId(sessionId);

            // Step 1: Pre-read gate via Formal.SessionDeletion model (storage pause, existence, reservation state).
            var preOutcome=SessionDeletionCore.DecideReserve(
                log.DeletionLife(sessionId),
                new SessionDeletionReserveRequest(
                    TrustedEntry:true,
                    Archived:true,
                    StoragePaused:!binding.Space.AllowsChange,
                    Busy:false,
                    HasUnresolvedOp:false,
                    HasPendingDecision:false));
            if (preOutcome!=SessionDeletionReserveOutcome.Allow)
                throw new DeskError(SessionDeletionCore.ErrorCodeFor(preOutcome)!);

            var s=log.Read(sessionId);
            Fresh(s,expectedSeq);

            // Step 2: Full precondition gate (archived, idle, no unresolved Issuing/Unknown op, no pending decision).
            var busy=s.Busy || IsSessionBusy(s.Id);
            var hasUnresolvedOp=s.Document?.State is OperationState.Issuing or OperationState.Unknown ||
                s.UnresolvedFor(null).Length>0;
            var hasPendingDecision=
                (active.TryGetValue(s.Id,out var activeJob) && activeJob.Pending!=null) ||
                s.Phase==JobState.Waiting ||
                s.Document?.State is OperationState.Review or OperationState.Approved or OperationState.Prepared;
            var outcome=SessionDeletionCore.DecideReserve(
                SessionDeletionLife.Present,
                new SessionDeletionReserveRequest(
                    TrustedEntry:true,
                    Archived:s.Archived,
                    StoragePaused:!binding.Space.AllowsChange,
                    Busy:busy,
                    HasUnresolvedOp:hasUnresolvedOp,
                    HasPendingDecision:hasPendingDecision));
            if (outcome!=SessionDeletionReserveOutcome.Allow)
                throw new DeskError(SessionDeletionCore.ErrorCodeFor(outcome)!);

            // Step 3: Reserve deletion in Journal (writes durable <id>.deleting; auto-releases on throw before Commit).
            using var reservation=log.ReserveDeletion(s.Id);

            // Step 4: Collect all attachment/artifact refs of this session and all surviving sessions under lock.
            var deletedAttachments=s.DraftFiles.Select(f=>f.Id)
                .Concat(s.Events.SelectMany(e=>e.Item.Attachments ?? []).Select(f=>f.Id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var deletedArtifacts=s.Events
                .SelectMany(e=>e.Item.Artifacts ?? [])
                .Select(a=>a.ArtifactId)
                .Concat(artifacts.ListSessionArtifactIds(s.Id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var hadSidecar=LocalPathProbe.InspectKind(ActiveWorkSidecar.PathFor(log.DirectoryPath,s.Id))
                ==LocalPathEntryKind.RegularFile;

            var otherAttachments=new HashSet<string>(StringComparer.Ordinal);
            var otherArtifacts=new HashSet<string>(StringComparer.Ordinal);
            var remainingFacts=new Dictionary<string,OrganizationSessionFact>(StringComparer.Ordinal);
            var otherDamaged=false;
            foreach (var (uploadId,upload) in uploads)
            {
                if (!string.Equals(upload.Session,s.Id,StringComparison.Ordinal))
                    otherAttachments.Add(uploadId);
            }
            foreach (var otherId in log.List())
            {
                if (string.Equals(otherId,s.Id,StringComparison.Ordinal)) continue;
                try
                {
                    var other=log.Read(otherId);
                    foreach (var f in other.DraftFiles) otherAttachments.Add(f.Id);
                    foreach (var e in other.Events)
                    {
                        if (e.Item.Attachments is {Length:>0} atts)
                            foreach (var f in atts) otherAttachments.Add(f.Id);
                        if (e.Item.Artifacts is {Length:>0} arts)
                            foreach (var a in arts) otherArtifacts.Add(a.ArtifactId);
                    }
                    remainingFacts[otherId]=FactFrom(otherId,other);
                }
                catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or DeskError or UnauthorizedAccessException)
                {
                    otherDamaged=true;
                    remainingFacts[otherId]=new OrganizationSessionFact(
                        otherId,"",false,false,Broken:true,Blank:false,Busy:false,Pending:false,DateTimeOffset.MinValue);
                }
            }

            // Step 5: Remove membership, tags, and pendingIntents from organization-v1.json (auto-disbanding empty groups).
            var (orgRev,orgRemoved,orgDisbanded,orgGroupId)=org.RemoveDeletedSession(s.Id,remainingFacts);

            // Step 6: M11 boundary — DesktopSessionArchiveSource queries live Journal so committing deletes
            // this session from past-session search automatically while DesktopSqliteMemoryStore retains
            // all independent personal memories (including those with SourceSessionId == s.Id).

            // Step 7: Commit two-phase journal deletion (sidecar -> .head -> .events -> .deleting).
            reservation.Commit();

            // Step 8: Clean exclusive attachments, exclusive controlled artifacts, practice copy, and in-memory maps.
            var removedAtt=0;
            var keptSharedAtt=0;
            foreach (var attId in deletedAttachments)
            {
                var action=SessionDeletionCore.DecideAttachmentCleanup(
                    referencedByDeletedSession:true,
                    sharedByOtherSession:otherDamaged || otherAttachments.Contains(attId));
                if (action==SessionDeletionAttachmentAction.DeleteExclusive)
                {
                    var path=AttachmentFile(attId);
                    if (LocalPathProbe.InspectKind(path)==LocalPathEntryKind.RegularFile)
                    {
                        Discard(attId);
                        removedAtt++;
                    }
                    erasedIds.Remove(attId);
                }
                else
                {
                    keptSharedAtt++;
                }
            }

            var removedArt=0;
            var keptSharedArt=0;
            foreach (var artId in deletedArtifacts)
            {
                var action=SessionDeletionCore.DecideAttachmentCleanup(
                    referencedByDeletedSession:true,
                    sharedByOtherSession:otherDamaged || otherArtifacts.Contains(artId));
                if (action==SessionDeletionAttachmentAction.DeleteExclusive)
                {
                    if (artifacts.DeleteExclusiveArtifact(artId))
                        removedArt++;
                }
                else
                {
                    keptSharedArt++;
                }
            }

            DeletePracticeDirectoryIfPresent(log.DirectoryPath,s.Id);
            ClearDeletedSessionMemoryState(s.Id);

            return new SessionDeletionResult(
                Deleted:true,
                SessionId:s.Id,
                RemovedAttachments:removedAtt,
                KeptSharedAttachments:keptSharedAtt,
                RemovedArtifacts:removedArt,
                KeptSharedArtifacts:keptSharedArt,
                RemovedSidecar:hadSidecar,
                RemovedFromOrganization:orgRemoved,
                GroupDisbanded:orgDisbanded,
                DisbandedGroupId:orgDisbanded ? orgGroupId : null,
                OrgRevision:orgRev);
        }
    }

    private void ClearDeletedSessionMemoryState(string sessionId)
    {
        // S-13 / D-113. Archive normally did this already. Do not retain authorization for a reused id.
        RevokeWeb(sessionId);
        ClearUploadsForSession(sessionId);
        access.Remove(sessionId);
        freshGroups.Remove(sessionId);
        lockedInstructions.Remove(sessionId);
        turnCheckCache.Remove(sessionId);
        instructionHealthCache.Remove(sessionId);
        foreach (var key in outputs.Keys.Where(k=>string.Equals(k.Session,sessionId,StringComparison.Ordinal)).ToArray())
            outputs.Remove(key);
        ForgetChoices(sessionId);
        lock (resourceSync)
        {
            if (resourceGrants.Remove(sessionId,out var grants))
                foreach (var g in grants)
                    if (!g.Revoked) g.MarkRevoked(0,Now);
        }
        ForgetWriteChoices(sessionId);
        lock (resourceWriteSync)
        {
            if (resourceWriteGrants.Remove(sessionId,out var wGrants))
                foreach (var g in wGrants)
                    if (!g.Revoked) g.MarkRevoked(0);
            resourceWriteCards.Remove(sessionId);
        }
    }

    private static void DeletePracticeDirectoryIfPresent(string storeDirectory,string sessionId)
    {
        try
        {
            var pracDir=Path.Combine(Wire.Absolute(storeDirectory),"practice",Wire.RequireId(sessionId));
            if (LocalPathProbe.InspectKind(pracDir)==LocalPathEntryKind.Directory &&
                new DirectoryInfo(pracDir).LinkTarget==null)
                Directory.Delete(pracDir,recursive:true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError) { }
    }

    // D-113 (#303). Offline fallback when workbench AgentDesk is not currently mounted in Host memory.
    public static SessionDeletionResult DeleteArchivedSessionOffline(
        string storeDirectory,
        string sessionId,
        long expectedSeq,
        IReadOnlyList<string>? owners=null,
        IStorageGate? storage=null)
    {
        Wire.RequireId(sessionId);
        var gate=storage ?? OpenStorage.Instance;
        var identity=owners is {Count:>0} ? owners[0] : "offline";
        using var journal=new Journal(storeDirectory,identity,TimeProvider.System,owners,gate);
        var preOutcome=SessionDeletionCore.DecideReserve(
            journal.DeletionLife(sessionId),
            new SessionDeletionReserveRequest(
                TrustedEntry:true,
                Archived:true,
                StoragePaused:!gate.AllowsChange,
                Busy:false,
                HasUnresolvedOp:false,
                HasPendingDecision:false));
        if (preOutcome!=SessionDeletionReserveOutcome.Allow)
            throw new DeskError(SessionDeletionCore.ErrorCodeFor(preOutcome)!);

        var s=journal.Read(sessionId);
        Fresh(s,expectedSeq);

        var hasUnresolvedOp=s.Document?.State is OperationState.Issuing or OperationState.Unknown ||
            s.UnresolvedFor(null).Length>0;
        var hasPendingDecision=s.Phase==JobState.Waiting ||
            s.Document?.State is OperationState.Review or OperationState.Approved or OperationState.Prepared;
        var outcome=SessionDeletionCore.DecideReserve(
            SessionDeletionLife.Present,
            new SessionDeletionReserveRequest(
                TrustedEntry:true,
                Archived:s.Archived,
                StoragePaused:!gate.AllowsChange,
                Busy:s.Busy,
                HasUnresolvedOp:hasUnresolvedOp,
                HasPendingDecision:hasPendingDecision));
        if (outcome!=SessionDeletionReserveOutcome.Allow)
            throw new DeskError(SessionDeletionCore.ErrorCodeFor(outcome)!);

        using var reservation=journal.ReserveDeletion(s.Id);
        var artStore=new ArtifactStore(Path.Combine(storeDirectory,"artifacts"),identity,owners);
        var orgStore=new SessionOrganization(journal.DirectoryPath,journal.Own,gate,TimeProvider.System);

        var deletedAttachments=s.DraftFiles.Select(f=>f.Id)
            .Concat(s.Events.SelectMany(e=>e.Item.Attachments ?? []).Select(f=>f.Id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var deletedArtifacts=s.Events
            .SelectMany(e=>e.Item.Artifacts ?? [])
            .Select(a=>a.ArtifactId)
            .Concat(artStore.ListSessionArtifactIds(s.Id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var hadSidecar=LocalPathProbe.InspectKind(ActiveWorkSidecar.PathFor(journal.DirectoryPath,s.Id))
            ==LocalPathEntryKind.RegularFile;

        var otherAttachments=new HashSet<string>(StringComparer.Ordinal);
        var otherArtifacts=new HashSet<string>(StringComparer.Ordinal);
        var remainingFacts=new Dictionary<string,OrganizationSessionFact>(StringComparer.Ordinal);
        var otherDamaged=false;
        foreach (var otherId in journal.List())
        {
            if (string.Equals(otherId,s.Id,StringComparison.Ordinal)) continue;
            try
            {
                var other=journal.Read(otherId);
                foreach (var f in other.DraftFiles) otherAttachments.Add(f.Id);
                foreach (var e in other.Events)
                {
                    if (e.Item.Attachments is {Length:>0} atts)
                        foreach (var f in atts) otherAttachments.Add(f.Id);
                    if (e.Item.Artifacts is {Length:>0} arts)
                        foreach (var a in arts) otherArtifacts.Add(a.ArtifactId);
                }
                var stamp=other.Events.Last(e=>e.Item.Kind is not ("read" or "unread")).Time;
                var boundAt=other.OwnEvents.FirstOrDefault(e=>e.Item.Kind=="project")?.Time;
                remainingFacts[otherId]=new OrganizationSessionFact(
                    otherId,other.Workspace,other.Archived,other.Tutorial,false,other.Blank,other.Busy,false,stamp,boundAt);
            }
            catch
            {
                otherDamaged=true;
                remainingFacts[otherId]=new OrganizationSessionFact(
                    otherId,"",false,false,Broken:true,Blank:false,Busy:false,Pending:false,DateTimeOffset.MinValue);
            }
        }

        var (orgRev,orgRemoved,orgDisbanded,orgGroupId)=orgStore.RemoveDeletedSession(s.Id,remainingFacts);
        reservation.Commit();

        var removedAtt=0;
        var keptSharedAtt=0;
        foreach (var attId in deletedAttachments)
        {
            var action=SessionDeletionCore.DecideAttachmentCleanup(
                referencedByDeletedSession:true,
                sharedByOtherSession:otherDamaged || otherAttachments.Contains(attId));
            if (action==SessionDeletionAttachmentAction.DeleteExclusive)
            {
                var path=Path.Combine(journal.DirectoryPath,"attachments",Wire.RequireId(attId)+".bin");
                if (LocalPathProbe.InspectKind(path)==LocalPathEntryKind.RegularFile)
                {
                    try
                    {
                        OwnerOnlyPath.DeleteFile(path,OwnerOnlyPath.CaptureFile(path,false));
                        removedAtt++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            else keptSharedAtt++;
        }

        var removedArt=0;
        var keptSharedArt=0;
        foreach (var artId in deletedArtifacts)
        {
            var action=SessionDeletionCore.DecideAttachmentCleanup(
                referencedByDeletedSession:true,
                sharedByOtherSession:otherDamaged || otherArtifacts.Contains(artId));
            if (action==SessionDeletionAttachmentAction.DeleteExclusive)
            {
                if (artStore.DeleteExclusiveArtifact(artId)) removedArt++;
            }
            else keptSharedArt++;
        }

        DeletePracticeDirectoryIfPresent(journal.DirectoryPath,s.Id);

        return new SessionDeletionResult(
            Deleted:true,
            SessionId:s.Id,
            RemovedAttachments:removedAtt,
            KeptSharedAttachments:keptSharedAtt,
            RemovedArtifacts:removedArt,
            KeptSharedArtifacts:keptSharedArt,
            RemovedSidecar:hadSidecar,
            RemovedFromOrganization:orgRemoved,
            GroupDisbanded:orgDisbanded,
            DisbandedGroupId:orgDisbanded ? orgGroupId : null,
            OrgRevision:orgRev);
    }
}
