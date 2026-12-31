using System.Security.Cryptography;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.Host;

// D-86, Host R-26..R-28 (#160). Trusted Host-only storage overview, 4-layer scan/clean with
// live-reference TOCTOU re-verification, STORAGE_PAUSED zero-new-block escape hatch, default-off
// automatic expired-artifact cleanup with preview, and read-only storage audit.
internal sealed record StorageScanInput(
    string? ArtifactScope=null,
    int? RetentionDays=null,
    bool AutoPreview=false);

internal sealed record StorageCleanInput(
    string ScanId,
    long Generation,
    bool IncludeSafeResiduals=false,
    bool IncludeArtifacts=false,
    bool IncludePractice=false,
    string[]? ArchivedAttachmentIds=null,
    bool ConfirmDestructive=false,
    string[]? WorktreeWorkspaceIds=null);

internal sealed record WorktreeCandidateView(
    string WorkspaceId,
    string WorktreePath,
    string ParentRootPath,
    string BranchName,
    bool Eligible,
    string Reason,
    long SizeBytes,
    string Detail);

internal sealed record StorageLastCleanup(
    DateTimeOffset At,
    long FreedBytes,
    int RemovedCount,
    int SkippedCount,
    string Mode);

internal sealed record StorageOverview(
    long TotalBytes,
    long ArtifactsBytes,
    int ArtifactsCount,
    long ArtifactsSoftCapBytes,
    bool ArtifactsOverSoftCap,
    long AttachmentsBytes,
    int AttachmentsCount,
    long PracticeBytes,
    int PracticeCount,
    long SessionsAndReceiptsBytes,
    long ReclaimableEstimateBytes,
    bool AutoCleanupEnabled,
    int DefaultRetentionDays,
    int AutoRetentionDays,
    StorageLastCleanup? LastCleanup,
    long RearviewBytes=0,
    long WorktreesBytes=0,
    int WorktreesCount=0,
    int WorktreesEligibleCount=0,
    bool AutoCleanupWorktrees=false,
    int WorktreeQuietMinutes=WorktreeAutoCleanup.DefaultQuietMinutes);

internal sealed record StorageCategorySummary(int Count,long Bytes);

internal sealed record ArchivedAttachmentCandidate(
    string Id,
    string Name,
    long SizeBytes,
    string SessionId,
    string SessionTitle,
    DateTimeOffset UpdatedAt);

internal sealed record StorageScanResult(
    string ScanId,
    long Generation,
    DateTimeOffset ScannedAt,
    string ArtifactScope,
    int RetentionDays,
    bool AutoPreview,
    bool Paused,
    StorageCategorySummary SafeResiduals,
    StorageCategorySummary Artifacts,
    StorageCategorySummary Practice,
    ArchivedAttachmentCandidate[] ArchivedAttachments,
    long ArchivedAttachmentsBytes,
    int ProtectedCount,
    int ProtectedForkAttachmentCount,
    long DefaultSelectedBytes,
    long TotalCandidateBytes,
    WorktreeCandidateView[]? Worktrees=null,
    long WorktreesEligibleBytes=0,
    int WorktreesEligibleCount=0,
    int WorktreesProtectedCount=0);

internal sealed record StorageCleanResult(
    long FreedBytes,
    int RemovedCount,
    int SkippedCount,
    int FailedCount,
    bool Paused,
    string Message,
    StorageOverview Overview,
    StorageHealthSnapshot Storage);

internal sealed record StorageAuditResult(
    bool Healthy,
    int IssuesCount,
    int OrphanArtifactBlobs,
    int MissingArtifactBlobs,
    int BrokenArtifactMetas,
    int OrphanAttachments,
    int MissingAttachments,
    int TempResiduals,
    DateTimeOffset AuditedAt,
    string Summary);

// D-113 (#303). Trusted Host-only single archived-session permanent deletion input & result.
internal sealed record StorageDeleteSessionInput(
    string Session,
    long Expected,
    bool Confirmed=false);

internal sealed record StorageDeleteSessionResult(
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
    long OrgRevision,
    StorageOverview Overview,
    StorageAuditResult Audit);

internal sealed class StorageCleaner : IAsyncDisposable
{
    internal const long DefaultArtifactSoftCapBytes=1_000_000_000L; // D-86: decimal 1 GB
    internal const int DefaultRetentionDays=14; // D-86: 14 days manual default
    internal const int DefaultAutoRetentionDays=30; // D-86: 30 days auto cleanup
    // D-106, R-58. Session organization metadata sits in Layer 4 alongside .events logs and is never deletable.
    internal const string ProtectedOrganizationCatalogFile="organization-v1.json";
    // Collaboration CR-28 (#234). TaskBoard single-writer state sits in Layer 4 and is never deletable.
    internal const string ProtectedTaskBoardFile="taskboard-v1.json";

    internal static bool IsLayer4ProtectedStoreFile(string path)
    {
        var name=Path.GetFileName(path);
        return string.Equals(name,ProtectedOrganizationCatalogFile,StringComparison.Ordinal) ||
            string.Equals(name,ProtectedTaskBoardFile,StringComparison.Ordinal) ||
            string.Equals(name,"writer.lock",StringComparison.Ordinal) ||
            name.EndsWith(".events",StringComparison.Ordinal) ||
            name.EndsWith(".head",StringComparison.Ordinal) ||
            name.EndsWith(".deleting",StringComparison.Ordinal);
    }

    private enum CleanerPhase { Active, Disposing, Disposed }

    private readonly string home;
    internal string Home => home;
    private readonly StorageHealth health;
    private readonly ShellSettings settings;
    private readonly Func<string> getStore;
    private readonly Func<AgentDesk?> getDesk;
    private readonly Func<(AgentDesk? Desk,IDisposable? Lease)>? borrowDesk;
    private readonly Func<IReadOnlyList<string>> getOwners;
    private readonly Func<IReadOnlyList<string>> getActiveTerminalFolders;
    private readonly IGitWorktreeRunner? worktreeRunner;
    private readonly TimeProvider time;
    private readonly long softCapBytes;
    private readonly TimeSpan tempGrace;
    private readonly TimeSpan draftGrace;
    private readonly Lock gate=new();
    // One cleanup at a time: the timer's automatic run and a manual run never delete side by side.
    private readonly Lock runGate=new();
    private readonly Dictionary<string,StagedScan> scans=new(StringComparer.Ordinal);
    private readonly ITimer? autoTimer;
    private StorageLastCleanup? memoryLastCleanup;
    private int phase=(int)CleanerPhase.Active;

    private CleanerPhase CurrentPhase=>(CleanerPhase)Volatile.Read(ref phase);

    private T WithDesk<T>(Func<AgentDesk?,T> action)
    {
        if (borrowDesk==null) return action(getDesk());
        var (desk,lease)=borrowDesk();
        using (lease) return action(desk);
    }

    private sealed record ArtifactMetaProbe(
        string ArtifactId,
        string SessionId,
        string Digest,
        string MetaPath,
        DateTimeOffset LastWriteUtc,
        long MetaSize,
        bool Cleaned);

    private sealed record SafeResidualCandidate(string Kind,string Path,long Bytes,string? AttachmentId=null,string? ArtifactId=null);
    private sealed record ArtifactCandidate(string ArtifactId,string SessionId,string Digest,string MetaPath,long EstimatedBytes,DateTimeOffset LastWriteUtc);
    private sealed record PracticeCandidate(string SessionId,string DirectoryPath,long Bytes);

    private sealed record StagedScan(
        string ScanId,
        long Generation,
        DateTimeOffset ScannedAt,
        SafeResidualCandidate[] SafeResiduals,
        ArtifactCandidate[] Artifacts,
        PracticeCandidate[] Practice,
        ArchivedAttachmentCandidate[] ArchivedAttachments);

    private sealed class LiveRefs
    {
        internal required string Store { get; init; }
        internal required HashSet<string> ActiveSessionIds { get; init; }
        internal required HashSet<string> LiveDraftAttachmentIds { get; init; }
        internal required HashSet<string> LiveUploadAttachmentIds { get; init; }
        internal required HashSet<string> UnarchivedAttachmentIds { get; init; }
        internal required HashSet<string> AllReferencedAttachmentIds { get; init; }
        internal required HashSet<string> ActiveArtifactIds { get; init; }
        internal required Dictionary<string,StorageLiveSession> Sessions { get; init; }
        // A session that cannot be read hides its attachment references, so no attachment is provably unreferenced.
        internal required bool AnyDamaged { get; init; }
    }

    internal StorageCleaner(
        string home,
        StorageHealth health,
        ShellSettings settings,
        Func<string> getStore,
        Func<AgentDesk?> getDesk,
        Func<IReadOnlyList<string>> getOwners,
        TimeProvider? time=null,
        long softCapBytes=DefaultArtifactSoftCapBytes,
        TimeSpan? tempGrace=null,
        TimeSpan? draftGrace=null,
        bool enableAutoTimer=true,
        Func<(AgentDesk? Desk,IDisposable? Lease)>? borrowDesk=null,
        Func<IReadOnlyList<string>>? getActiveTerminalFolders=null,
        IGitWorktreeRunner? worktreeRunner=null)
    {
        this.home=home;
        this.health=health;
        this.settings=settings;
        this.getStore=getStore;
        this.getDesk=getDesk;
        this.borrowDesk=borrowDesk;
        this.getOwners=getOwners;
        this.getActiveTerminalFolders=getActiveTerminalFolders ?? (()=>[]);
        this.worktreeRunner=worktreeRunner;
        this.time=time ?? TimeProvider.System;
        this.softCapBytes=softCapBytes;
        this.tempGrace=tempGrace ?? TimeSpan.FromHours(24);
        this.draftGrace=draftGrace ?? TimeSpan.FromHours(72);
        if (enableAutoTimer)
        {
            autoTimer=this.time.CreateTimer(_=>TryRunAutoCleanup(),null,
                TimeSpan.FromSeconds(45),TimeSpan.FromHours(6));
        }
    }

    internal StorageOverview GetOverview()
    {
        var store=getStore();
        var (artBytes,artCount)=MeasureArtifacts(store);
        var (attBytes,attCount)=MeasureFlatFiles(Path.Combine(store,"attachments"),".bin",nonEmptyOnly:true);
        var (pracBytes,pracCount)=MeasurePractice(store);
        var sessionsBytes=MeasureSessionsAndReceipts(store);
        var rearviewBytes=RearviewLedger.MeasureBytes(home);
        var prefs=SafeReadPrefs();
        var last=Volatile.Read(ref memoryLastCleanup) ?? (prefs is {LastCleanupAt:{} at,LastCleanupBytes:{} b}
            ? new StorageLastCleanup(at,b,0,0,"manual") : null);

        // Quick reclaimable estimate (Layer 1 + Layer 2 with default 14d retention) without caching a scanId.
        var quick=BuildScan(new StorageScanInput("expired",DefaultRetentionDays,false),cache:false);
        var reclaimable=quick.Result.SafeResiduals.Bytes+quick.Result.Artifacts.Bytes+quick.Result.Practice.Bytes+quick.Result.WorktreesEligibleBytes;
        var wtAll=quick.Result.Worktrees ?? [];
        var wtBytes=wtAll.Sum(w=>w.SizeBytes);

        return new StorageOverview(
            artBytes+attBytes+pracBytes+sessionsBytes+rearviewBytes+wtBytes,
            artBytes,artCount,softCapBytes,artBytes>=softCapBytes,
            attBytes,attCount,
            pracBytes,pracCount,
            sessionsBytes,
            reclaimable,
            prefs?.AutoCleanupArtifacts ?? false,
            DefaultRetentionDays,
            DefaultAutoRetentionDays,
            last,
            rearviewBytes,
            WorktreesBytes:wtBytes,
            WorktreesCount:wtAll.Length,
            WorktreesEligibleCount:quick.Result.WorktreesEligibleCount,
            AutoCleanupWorktrees:prefs?.AutoCleanupWorktrees ?? false,
            WorktreeQuietMinutes:prefs?.WorktreeQuietMinutes ?? WorktreeAutoCleanup.DefaultQuietMinutes);
    }

    internal StorageScanResult Scan(StorageScanInput? input=null)
    {
        if (CurrentPhase!=CleanerPhase.Active) throw new HostError("UNAVAILABLE",503);
        lock (gate)
        {
            if (CurrentPhase!=CleanerPhase.Active) throw new HostError("UNAVAILABLE",503);
            return BuildScan(input ?? new StorageScanInput(),cache:true).Result;
        }
    }

    internal StorageCleanResult Execute(StorageCleanInput input)
    {
        if (CurrentPhase!=CleanerPhase.Active) throw new HostError("UNAVAILABLE",503);
        // D-86, R-27: zero-new-block cleanup stays open even under STORAGE_PAUSED.
        health.Require(StorageWork.Cleanup);
        if (string.IsNullOrWhiteSpace(input.ScanId)) throw new HostError("BAD_INPUT");

        var wantedArchived=(input.ArchivedAttachmentIds ?? []).Where(id=>!string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal).ToArray();
        var wantedWorktrees=(input.WorktreeWorkspaceIds ?? []).Where(id=>!string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (wantedArchived.Length>0)
        {
            // Layer 3 appends an `erased` journal note (R-25), so disabled under STORAGE_PAUSED and requires explicit confirmation.
            if (health.Snapshot.AdmissionPaused) throw new HostError("STORAGE_PAUSED");
            if (!input.ConfirmDestructive) throw new HostError("BAD_INPUT");
        }

        lock (runGate)
        {
            if (CurrentPhase!=CleanerPhase.Active) throw new HostError("UNAVAILABLE",503);
            if (wantedArchived.Length>0 && health.Snapshot.AdmissionPaused) throw new HostError("STORAGE_PAUSED");
            StagedScan staged;
            lock (gate)
            {
                // A scan is spent by the first clean that uses it, so a double submit gets STALE.
                if (!scans.Remove(input.ScanId,out staged!) ||
                    staged.Generation!=health.Snapshot.OperationGeneration ||
                    input.Generation!=staged.Generation)
                    throw new HostError("STALE");
            }
            return ExecuteCore(staged,input.IncludeSafeResiduals,input.IncludeArtifacts,input.IncludePractice,
                wantedArchived,"manual",wantedWorktrees);
        }
    }

    // D-86 (Candidate B) & R-55 (#230): default-off automatic cleanup. Zero background scan or git probe when disabled.
    internal StorageCleanResult? TryRunAutoCleanup()
    {
        if (CurrentPhase!=CleanerPhase.Active) return null;
        try
        {
            var prefs=SafeReadPrefs();
            var doArtifacts=prefs is {AutoCleanupArtifacts:true};
            var doWorktrees=prefs is {AutoCleanupWorktrees:true};
            if (!doArtifacts && !doWorktrees) return null;
            if (!health.Admits(StorageWork.Automatic)) return null;
            lock (runGate)
            {
                if (CurrentPhase!=CleanerPhase.Active) return null;
                StagedScan staged;
                string[] eligibleWorktrees=[];
                lock (gate)
                {
                    var built=BuildScan(new StorageScanInput("expired",DefaultAutoRetentionDays,AutoPreview:true),cache:false,
                        includeWorktrees:doWorktrees);
                    eligibleWorktrees=doWorktrees
                        ? (built.Result.Worktrees ?? []).Where(w=>w.Eligible).Select(w=>w.WorkspaceId).ToArray()
                        : [];
                    var hasArtifacts=doArtifacts && (built.Result.SafeResiduals.Count>0 || built.Result.Artifacts.Count>0);
                    if (!hasArtifacts && eligibleWorktrees.Length==0) return null;
                    staged=built.Staged;
                }
                return ExecuteCore(staged,includeSafeResiduals:doArtifacts,includeArtifacts:doArtifacts,includePractice:false,
                    wantedArchived:[],mode:"auto",wantedWorktrees:eligibleWorktrees);
            }
        }
        // A timer callback that throws takes the whole Host down. The next tick tries again.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DeskError or
            HostError or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // R-55 (#230). Read-only dry-run preview of Longe-managed worktrees (for ./lg worktree preview).
    internal WorktreeCandidateView[] PreviewWorktrees()
    {
        var evals=EvaluateWorktrees();
        return evals.Select(ToWorktreeView).ToArray();
    }

    internal static void MapDeletionRoute(WebApplication app,StorageCleaner cleaner)
    {
        // D-113 (#303). Trusted Host-only single archived-session permanent deletion
        // (requires X-Longe-Client: ui + trusted UI bearer + explicit confirmed: true).
        app.MapPost("/api/storage/sessions/delete", (StorageDeleteSessionInput input,HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"]!="ui") throw new HostError("DENIED",403);
            return Results.Json(cleaner.DeleteArchivedSession(input), HostJsonContext.Strict.StorageDeleteSessionResult);
        });
    }

    // D-113, R-12, R-58 (#303). Trusted Host-only permanent deletion of a single archived idle session.
    // Requires explicit second confirmation (`Confirmed == true`), rejects under STORAGE_PAUSED,
    // never supports batch project deletion, and refreshes storage overview & audit afterwards.
    internal StorageDeleteSessionResult DeleteArchivedSession(StorageDeleteSessionInput input)
    {
        if (CurrentPhase!=CleanerPhase.Active) throw new HostError("UNAVAILABLE",503);
        if (input==null || !input.Confirmed || string.IsNullOrWhiteSpace(input.Session))
            throw new HostError("BAD_INPUT");
        health.Require(StorageWork.Change);

        lock (runGate)
        {
            if (CurrentPhase!=CleanerPhase.Active) throw new HostError("UNAVAILABLE",503);
            health.Require(StorageWork.Change);
            lock (gate) scans.Clear();

            var owners=getOwners();
            var store=getStore();
            var result=WithDesk(desk => desk!=null
                ? (SessionDeletionResult)desk.DeleteArchivedSession(input.Session,input.Expected)
                : AgentDesk.DeleteArchivedSessionOffline(store,input.Session,input.Expected,owners,new CleanerGate(health)));

            return new StorageDeleteSessionResult(
                result.Deleted,
                result.SessionId,
                result.RemovedAttachments,
                result.KeptSharedAttachments,
                result.RemovedArtifacts,
                result.KeptSharedArtifacts,
                result.RemovedSidecar,
                result.RemovedFromOrganization,
                result.GroupDisbanded,
                result.DisbandedGroupId,
                result.OrgRevision,
                GetOverview(),
                Audit());
        }
    }

    private sealed class CleanerGate(StorageHealth health) : IStorageGate
    {
        public bool AllowsRequest=>health.Admits(StorageWork.Request);
        public bool AllowsAutomatic=>health.Admits(StorageWork.Automatic);
        public bool AllowsChange=>health.Admits(StorageWork.Change);
        public bool Report(Exception error,string domain)=>health.Report(error,domain);
    }

    // Read-only audit: reports counts only, NEVER deletes or modifies any file.
    internal StorageAuditResult Audit()
    {
        var refs=CollectLiveRefs();
        var artDir=Path.Combine(refs.Store,"artifacts");
        var metas=ReadArtifactMetas(artDir,out var brokenMetas);
        var activeDigests=new HashSet<string>(metas.Where(m=>!m.Cleaned).Select(m=>m.Digest),StringComparer.Ordinal);
        int missingBlobs=0,orphanBlobs=0;
        foreach (var m in metas.Where(m=>!m.Cleaned))
        {
            var blob=Path.Combine(artDir,m.Digest+".blob");
            if (LocalPathProbe.InspectKind(blob)!=LocalPathEntryKind.RegularFile) missingBlobs++;
        }
        if (Directory.Exists(artDir))
        {
            foreach (var file in SafeEnumerateFiles(artDir,"*.blob"))
            {
                var digest=Path.GetFileNameWithoutExtension(file);
                if (!activeDigests.Contains(digest)) orphanBlobs++;
            }
        }

        var attDir=Path.Combine(refs.Store,"attachments");
        int orphanAtts=0,missingAtts=0;
        if (Directory.Exists(attDir))
        {
            foreach (var file in SafeEnumerateFiles(attDir,"*.bin"))
            {
                var id=Path.GetFileNameWithoutExtension(file);
                if (!refs.AllReferencedAttachmentIds.Contains(id)) orphanAtts++;
            }
        }
        foreach (var id in refs.AllReferencedAttachmentIds)
        {
            if (refs.LiveUploadAttachmentIds.Contains(id)) continue;
            var file=Path.Combine(attDir,id+".bin");
            if (LocalPathProbe.InspectKind(file)!=LocalPathEntryKind.RegularFile) missingAtts++;
        }

        var temps=FindTempResiduals(refs.Store,includeRecent:false).Count;
        var issues=orphanBlobs+missingBlobs+brokenMetas+orphanAtts+missingAtts+temps;
        var summary=issues==0
            ? "账实一致，没有发现孤儿、残留或缺失文件。"
            : $"发现 {issues} 处异常（孤儿产物块 {orphanBlobs}、缺失产物 {missingBlobs}、损坏元数据 {brokenMetas}、无主附件 {orphanAtts}、缺失附件 {missingAtts}、临时残留 {temps}）。仅报告，未自动删除。";
        return new StorageAuditResult(
            issues==0,issues,orphanBlobs,missingBlobs,brokenMetas,orphanAtts,missingAtts,temps,
            time.GetUtcNow(),summary);
    }

    private StorageCleanResult ExecuteCore(StagedScan staged,bool includeSafeResiduals,bool includeArtifacts,
        bool includePractice,string[] wantedArchived,string mode,string[]? wantedWorktrees=null)
    {
        // Cindy recycler.ts pattern: re-collect live references immediately before deleting!
        var live=CollectLiveRefs();
        var now=time.GetUtcNow();
        long freed=0;
        int removed=0,skipped=0,failed=0;

        if (includeSafeResiduals)
        {
            foreach (var item in staged.SafeResiduals)
            {
                try
                {
                    if (IsLayer4ProtectedStoreFile(item.Path)) { skipped++; continue; }
                    if (item.Kind=="draft_attachment")
                    {
                        if (live.AnyDamaged || item.AttachmentId!=null &&
                            (live.AllReferencedAttachmentIds.Contains(item.AttachmentId) ||
                             live.LiveUploadAttachmentIds.Contains(item.AttachmentId)))
                        { skipped++; continue; }
                        if (!IsRegularNotOlderBypass(item.Path,now-draftGrace)) { skipped++; continue; }
                        var sz=FileSize(item.Path);
                        File.Delete(item.Path);
                        freed+=sz; removed++;
                    }
                    else if (item.Kind=="temp_dir")
                    {
                        if (LocalPathProbe.InspectKind(item.Path)!=LocalPathEntryKind.Directory ||
                            new DirectoryInfo(item.Path).LinkTarget!=null) { skipped++; continue; }
                        if (Directory.GetLastWriteTimeUtc(item.Path)>(now-tempGrace).UtcDateTime) { skipped++; continue; }
                        var sz=DirectorySize(item.Path);
                        Directory.Delete(item.Path,recursive:true);
                        freed+=sz; removed++;
                    }
                    else if (item.Kind=="orphan_blob")
                    {
                        var digest=Path.GetFileNameWithoutExtension(item.Path);
                        var metas=ReadArtifactMetas(Path.Combine(live.Store,"artifacts"),out _);
                        if (metas.Any(m=>!m.Cleaned && m.Digest==digest)) { skipped++; continue; }
                        if (!IsRegularNotOlderBypass(item.Path,now-tempGrace)) { skipped++; continue; }
                        var sz=FileSize(item.Path);
                        File.Delete(item.Path);
                        freed+=sz; removed++;
                    }
                    else if (item.Kind=="orphan_artifact_meta")
                    {
                        if (item.ArtifactId!=null && live.ActiveArtifactIds.Contains(item.ArtifactId)) { skipped++; continue; }
                        if (!IsRegularNotOlderBypass(item.Path,now-tempGrace)) { skipped++; continue; }
                        var sz=FileSize(item.Path);
                        File.Delete(item.Path);
                        freed+=sz; removed++;
                    }
                    else
                    {
                        if (!IsRegularNotOlderBypass(item.Path,now-tempGrace)) { skipped++; continue; }
                        var sz=FileSize(item.Path);
                        File.Delete(item.Path);
                        freed+=sz; removed++;
                    }
                }
                catch { failed++; }
            }
        }

        if (includeArtifacts)
        {
            var owners=getOwners();
            var artDir=Path.Combine(live.Store,"artifacts");
            WithDesk(desk =>
            {
                foreach (var cand in staged.Artifacts)
                {
                    try
                    {
                        if (live.ActiveSessionIds.Contains(cand.SessionId) || live.ActiveArtifactIds.Contains(cand.ArtifactId))
                        { skipped++; continue; }
                        if (LocalPathProbe.InspectKind(cand.MetaPath)!=LocalPathEntryKind.RegularFile)
                        { skipped++; continue; }
                        var blobPath=Path.Combine(artDir,cand.Digest+".blob");
                        var blobBefore=LocalPathProbe.InspectKind(blobPath)==LocalPathEntryKind.RegularFile ? FileSize(blobPath) : 0;
                        var metaBefore=FileSize(cand.MetaPath);

                        if (desk!=null) desk.CleanArtifact(cand.ArtifactId);
                        else AgentDesk.CleanArtifactOffline(live.Store,cand.ArtifactId,owners);

                        var blobAfter=LocalPathProbe.InspectKind(blobPath)==LocalPathEntryKind.RegularFile ? FileSize(blobPath) : 0;
                        freed+=metaBefore+Math.Max(0,blobBefore-blobAfter);
                        removed++;
                    }
                    catch { failed++; }
                }
                return true;
            });
        }

        if (includePractice)
        {
            foreach (var cand in staged.Practice)
            {
                try
                {
                    // A practice folder is the granted project of its session; only a deleted session's is spare.
                    if (live.Sessions.ContainsKey(cand.SessionId) || live.AnyDamaged) { skipped++; continue; }
                    if (LocalPathProbe.InspectKind(cand.DirectoryPath)!=LocalPathEntryKind.Directory ||
                        new DirectoryInfo(cand.DirectoryPath).LinkTarget!=null) { skipped++; continue; }
                    var sz=DirectorySize(cand.DirectoryPath);
                    Directory.Delete(cand.DirectoryPath,recursive:true);
                    freed+=sz; removed++;
                }
                catch { failed++; }
            }
        }

        if (wantedArchived.Length>0)
        {
            var byId=staged.ArchivedAttachments.ToDictionary(a=>a.Id,StringComparer.Ordinal);
            var owners=getOwners();
            WithDesk(desk =>
            {
                foreach (var id in wantedArchived)
                {
                    if (!byId.TryGetValue(id,out var cand)) { skipped++; continue; }
                    try
                    {
                        if (live.UnarchivedAttachmentIds.Contains(id) || live.LiveDraftAttachmentIds.Contains(id) ||
                            live.LiveUploadAttachmentIds.Contains(id) || live.ActiveSessionIds.Contains(cand.SessionId))
                        { skipped++; continue; }
                        var attPath=Path.Combine(live.Store,"attachments",id+".bin");
                        var sz=LocalPathProbe.InspectKind(attPath)==LocalPathEntryKind.RegularFile ? FileSize(attPath) : 0;
                        if (sz<=0) { skipped++; continue; }
                        var erased=desk!=null
                            ? desk.EraseArchivedAttachment(cand.SessionId,id)
                            : AgentDesk.EraseArchivedAttachmentOffline(live.Store,cand.SessionId,id,owners);
                        if (!erased) { skipped++; continue; }
                        freed+=sz; removed++;
                    }
                    catch { failed++; }
                }
                return true;
            });
        }

        if (wantedWorktrees is {Length:>0})
        {
            // R-55, D-86 (#230): zero-Journal cleanup stays open under STORAGE_PAUSED. Re-verifies all 5 checks
            // immediately before non-forced `git worktree remove <path>` (NEVER --force).
            var quiet=TimeSpan.FromMinutes(SafeReadPrefs()?.WorktreeQuietMinutes ?? WorktreeAutoCleanup.DefaultQuietMinutes);
            var terminals=getActiveTerminalFolders();
            var owners=getOwners();
            var persistMeta=!health.Snapshot.AdmissionPaused;
            WithDesk(desk =>
            {
                foreach (var wsId in wantedWorktrees)
                {
                    try
                    {
                        var outcome=desk!=null
                            ? desk.CleanManagedWorktree(wsId,terminals,quiet,persistMetadata:persistMeta,now:now,runner:worktreeRunner)
                            : AgentDesk.CleanManagedWorktreeOffline(live.Store,wsId,terminals,quiet,persistMetadata:persistMeta,owners:owners,now:now,runner:worktreeRunner);
                        if (outcome.Removed) { freed+=outcome.FreedBytes; removed++; }
                        else skipped++;
                    }
                    catch { failed++; }
                }
                return true;
            });
        }

        var finishedAt=time.GetUtcNow();
        Volatile.Write(ref memoryLastCleanup,new StorageLastCleanup(finishedAt,freed,removed,skipped,mode));
        // Zero disk writes while STORAGE_PAUSED! Persist last cleanup timestamp only when not paused.
        if (!health.Snapshot.AdmissionPaused && removed>0)
        {
            try { settings.RecordCleanup(finishedAt,freed); }
            catch { }
        }
        // Refresh free-space probe numbers; per Formal.Storage.cleanup_probe_still_paused, this NEVER clears pause latch!
        try { health.Probe(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        var msg=removed==0 && skipped==0 && failed==0
            ? "没有需要清理的项目。"
            : $"清理完成，已释放 {FormatBytes(freed)}（清理 {removed} 项" +
              (skipped>0 ? $"，{skipped} 项因状态变化已安全跳过" : "") +
              (failed>0 ? $"，{failed} 项清理失败" : "") + "）。";
        if (health.Snapshot.AdmissionPaused)
            msg+=" 当前仍处于暂停保护态，请点击「重新检查」验证写入以恢复。";

        return new StorageCleanResult(freed,removed,skipped,failed,health.Snapshot.AdmissionPaused,msg,
            GetOverview(),health.Snapshot);
    }

    private (StorageScanResult Result,StagedScan Staged) BuildScan(StorageScanInput input,bool cache,bool includeWorktrees=true)
    {
        var scope=input.ArtifactScope is "archived_or_revoked" or "all_inactive" ? input.ArtifactScope : "expired";
        var retention=Math.Clamp(input.RetentionDays ?? (input.AutoPreview ? DefaultAutoRetentionDays : DefaultRetentionDays),1,365);
        var refs=CollectLiveRefs();
        var now=time.GetUtcNow();
        var artDir=Path.Combine(refs.Store,"artifacts");
        var metas=ReadArtifactMetas(artDir,out _);

        int protectedCount=0;
        int protectedForkCount=0;

        // Layer 1: safe residuals
        var safeList=new List<SafeResidualCandidate>();
        foreach (var tmp in FindTempResiduals(refs.Store,includeRecent:false))
            safeList.Add(tmp);

        var activeDigests=new HashSet<string>(metas.Where(m=>!m.Cleaned).Select(m=>m.Digest),StringComparer.Ordinal);
        if (Directory.Exists(artDir))
        {
            foreach (var blob in SafeEnumerateFiles(artDir,"*.blob"))
            {
                var digest=Path.GetFileNameWithoutExtension(blob);
                if (activeDigests.Contains(digest)) continue;
                if (IsRegularNotOlderBypass(blob,now-tempGrace))
                    safeList.Add(new("orphan_blob",blob,FileSize(blob)));
                else
                    protectedCount++;
            }
        }
        foreach (var meta in metas)
        {
            var hasSession=refs.Sessions.TryGetValue(meta.SessionId,out var sess);
            var isLiveInSession=hasSession && sess!.LiveArtifactIds.Contains(meta.ArtifactId);
            if (!hasSession || (!isLiveInSession && meta.Cleaned))
            {
                if (refs.ActiveArtifactIds.Contains(meta.ArtifactId)) { protectedCount++; continue; }
                if (IsRegularNotOlderBypass(meta.MetaPath,now-tempGrace))
                    safeList.Add(new("orphan_artifact_meta",meta.MetaPath,meta.MetaSize,ArtifactId:meta.ArtifactId));
                else
                    protectedCount++;
            }
        }
        var attDir=Path.Combine(refs.Store,"attachments");
        if (Directory.Exists(attDir))
        {
            foreach (var bin in SafeEnumerateFiles(attDir,"*.bin"))
            {
                var id=Path.GetFileNameWithoutExtension(bin);
                if (refs.LiveDraftAttachmentIds.Contains(id) || refs.LiveUploadAttachmentIds.Contains(id))
                {
                    protectedCount++;
                    continue;
                }
                if (!refs.AllReferencedAttachmentIds.Contains(id))
                {
                    if (!refs.AnyDamaged && IsRegularNotOlderBypass(bin,now-draftGrace))
                        safeList.Add(new("draft_attachment",bin,FileSize(bin),AttachmentId:id));
                    else
                        protectedCount++;
                }
            }
        }

        // Layer 2a: recoverable non-active artifacts
        var orphanMetaPaths=new HashSet<string>(safeList.Where(s=>s.Kind=="orphan_artifact_meta").Select(s=>s.Path),StringComparer.Ordinal);
        var uncleanedMetas=metas.Where(m=>!m.Cleaned && !orphanMetaPaths.Contains(m.MetaPath)).ToArray();
        var refCountByDigest=uncleanedMetas.GroupBy(m=>m.Digest,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.Ordinal);
        var blobSizes=new Dictionary<string,long>(StringComparer.Ordinal);
        foreach (var digest in refCountByDigest.Keys)
        {
            var blob=Path.Combine(artDir,digest+".blob");
            blobSizes[digest]=LocalPathProbe.InspectKind(blob)==LocalPathEntryKind.RegularFile ? FileSize(blob) : 0;
        }

        var selectedMetas=new List<ArtifactMetaProbe>();
        var eligibleForAutoOverCap=new List<ArtifactMetaProbe>();
        var cutoff=now-TimeSpan.FromDays(retention);
        foreach (var m in uncleanedMetas)
        {
            if (refs.ActiveSessionIds.Contains(m.SessionId) || refs.ActiveArtifactIds.Contains(m.ArtifactId))
            {
                protectedCount++;
                continue;
            }
            var sess=refs.Sessions.GetValueOrDefault(m.SessionId);
            var isArchivedOrRevoked=sess==null || sess.Archived || !sess.LiveArtifactIds.Contains(m.ArtifactId);
            var match=scope switch
            {
                "archived_or_revoked"=>isArchivedOrRevoked,
                "all_inactive"=>true,
                _=>m.LastWriteUtc<=cutoff
            };
            if (match) selectedMetas.Add(m);
            else if (input.AutoPreview) eligibleForAutoOverCap.Add(m);
        }

        // D-86 auto-cleanup soft cap enforcement: if remaining artifacts still exceed 1 GB, pick oldest non-active artifacts first.
        if (input.AutoPreview && eligibleForAutoOverCap.Count>0)
        {
            var selectedDigests=selectedMetas.GroupBy(m=>m.Digest,StringComparer.Ordinal)
                .ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.Ordinal);
            long remainingBytes=0;
            foreach (var (digest,totalCount) in refCountByDigest)
            {
                if (selectedDigests.GetValueOrDefault(digest)<totalCount)
                    remainingBytes+=blobSizes.GetValueOrDefault(digest);
            }
            if (remainingBytes>softCapBytes)
            {
                foreach (var old in eligibleForAutoOverCap.OrderBy(m=>m.LastWriteUtc))
                {
                    if (remainingBytes<=softCapBytes) break;
                    selectedMetas.Add(old);
                    selectedDigests[old.Digest]=selectedDigests.GetValueOrDefault(old.Digest)+1;
                    if (selectedDigests[old.Digest]>=refCountByDigest[old.Digest])
                        remainingBytes-=blobSizes.GetValueOrDefault(old.Digest);
                }
            }
        }

        var selectedPerDigest=selectedMetas.GroupBy(m=>m.Digest,StringComparer.Ordinal)
            .ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.Ordinal);
        var countedBlobs=new HashSet<string>(StringComparer.Ordinal);
        var artifactCandidates=new List<ArtifactCandidate>();
        long totalArtifactCandidateBytes=0;
        foreach (var m in selectedMetas)
        {
            long est=m.MetaSize;
            if (selectedPerDigest.GetValueOrDefault(m.Digest)>=refCountByDigest.GetValueOrDefault(m.Digest) &&
                countedBlobs.Add(m.Digest))
            {
                est+=blobSizes.GetValueOrDefault(m.Digest);
            }
            totalArtifactCandidateBytes+=est;
            artifactCandidates.Add(new(m.ArtifactId,m.SessionId,m.Digest,m.MetaPath,est,m.LastWriteUtc));
        }

        // Layer 2b: idle practice copies
        var practiceCandidates=new List<PracticeCandidate>();
        var pracDir=Path.Combine(refs.Store,"practice");
        if (!input.AutoPreview && Directory.Exists(pracDir))
        {
            foreach (var dir in SafeEnumerateDirectories(pracDir))
            {
                var sid=Path.GetFileName(dir);
                // The folder is the session's granted practice project, edits included. Only a folder whose
                // session no longer exists is spare; an archived session can still be restored.
                if (refs.Sessions.ContainsKey(sid) || refs.AnyDamaged) { protectedCount++; continue; }
                practiceCandidates.Add(new(sid,dir,DirectorySize(dir)));
            }
        }

        // Layer 3: archived session attachments (default unchecked, fork-protected, disabled in autoPreview)
        var archivedAttachments=new List<ArchivedAttachmentCandidate>();
        var seenArchivedAtt=new HashSet<string>(StringComparer.Ordinal);
        if (!input.AutoPreview)
        {
            foreach (var sess in refs.Sessions.Values.Where(s=>s.Archived && !s.ReadOnly && !s.Busy))
            {
                foreach (var att in sess.SentAttachments)
                {
                    if (!seenArchivedAtt.Add(att.Id)) continue;
                    var path=Path.Combine(attDir,att.Id+".bin");
                    if (LocalPathProbe.InspectKind(path)!=LocalPathEntryKind.RegularFile) continue;
                    var sz=FileSize(path);
                    if (sz<=0) continue; // Already erased (D-39)
                    if (refs.UnarchivedAttachmentIds.Contains(att.Id))
                    {
                        protectedCount++;
                        protectedForkCount++;
                        continue;
                    }
                    if (refs.LiveDraftAttachmentIds.Contains(att.Id) || refs.LiveUploadAttachmentIds.Contains(att.Id))
                    {
                        protectedCount++;
                        continue;
                    }
                    archivedAttachments.Add(new(att.Id,att.Name,sz,sess.SessionId,sess.Title,
                        new DateTimeOffset(File.GetLastWriteTimeUtc(path),TimeSpan.Zero)));
                }
            }
            archivedAttachments.Sort((a,b)=>b.SizeBytes.CompareTo(a.SizeBytes));
        }

        var scanId=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var gen=health.Snapshot.OperationGeneration;
        var staged=new StagedScan(scanId,gen,now,[..safeList],[..artifactCandidates],[..practiceCandidates],[..archivedAttachments]);
        if (cache)
        {
            while (scans.Count>=12)
            {
                var oldest=scans.Values.OrderBy(s=>s.ScannedAt).First().ScanId;
                scans.Remove(oldest);
            }
            scans[scanId]=staged;
        }

        var wtViews=includeWorktrees ? EvaluateWorktrees().Select(ToWorktreeView).ToArray() : [];
        var wtEligible=wtViews.Where(w=>w.Eligible).ToArray();
        var wtEligibleBytes=wtEligible.Sum(w=>w.SizeBytes);
        var wtProtected=wtViews.Count(w=>!w.Eligible && w.Reason!=nameof(WorktreeBlockReason.AlreadyCleaned));

        var safeBytes=safeList.Sum(x=>x.Bytes);
        var pracBytes=practiceCandidates.Sum(x=>x.Bytes);
        var archBytes=archivedAttachments.Sum(x=>x.SizeBytes);
        var defaultSel=safeBytes+totalArtifactCandidateBytes+pracBytes;
        var result=new StorageScanResult(
            scanId,gen,now,scope,retention,input.AutoPreview,health.Snapshot.AdmissionPaused,
            new(safeList.Count,safeBytes),
            new(artifactCandidates.Count,totalArtifactCandidateBytes),
            new(practiceCandidates.Count,pracBytes),
            [..archivedAttachments],
            archBytes,
            protectedCount,
            protectedForkCount,
            defaultSel,
            defaultSel+archBytes,
            wtViews,
            wtEligibleBytes,
            wtEligible.Length,
            wtProtected);
        return (result,staged);
    }

    private WorktreeEvaluation[] EvaluateWorktrees()
    {
        var store=getStore();
        var quiet=TimeSpan.FromMinutes(SafeReadPrefs()?.WorktreeQuietMinutes ?? WorktreeAutoCleanup.DefaultQuietMinutes);
        var terminals=getActiveTerminalFolders();
        var owners=getOwners();
        var now=time.GetUtcNow();
        return WithDesk(desk => desk!=null
            ? desk.ScanManagedWorktrees(terminals,quiet,now,worktreeRunner)
            : AgentDesk.ScanManagedWorktreesOffline(store,terminals,quiet,owners,now,worktreeRunner));
    }

    private static WorktreeCandidateView ToWorktreeView(WorktreeEvaluation eval)=>new(
        eval.Entry.WorkspaceId,
        eval.Entry.WorktreePath,
        eval.Entry.ParentRootPath,
        eval.CurrentBranch ?? eval.Entry.BranchName,
        eval.Eligible,
        eval.Reason.ToString(),
        eval.EstimatedBytes,
        eval.Detail);

    private LiveRefs CollectLiveRefs()
    {
        var live=WithDesk(desk => desk!=null
            ? desk.InspectLiveStorage()
            : AgentDesk.InspectStoreOffline(getStore(),getOwners()));
        var activeSessions=new HashSet<string>(live.ActiveSessionIds,StringComparer.Ordinal);
        var drafts=new HashSet<string>(StringComparer.Ordinal);
        var unarchived=new HashSet<string>(StringComparer.Ordinal);
        var allAtt=new HashSet<string>(live.LiveUploadAttachmentIds,StringComparer.Ordinal);
        var activeArtifacts=new HashSet<string>(StringComparer.Ordinal);
        var byId=new Dictionary<string,StorageLiveSession>(StringComparer.Ordinal);

        foreach (var s in live.Sessions)
        {
            byId[s.SessionId]=s;
            if (s.Busy) activeSessions.Add(s.SessionId);
            foreach (var d in s.DraftAttachmentIds) { drafts.Add(d); allAtt.Add(d); }
            foreach (var a in s.SentAttachmentIds)
            {
                allAtt.Add(a);
                if (!s.Archived || s.Busy) unarchived.Add(a);
            }
            if (s.Busy || activeSessions.Contains(s.SessionId))
            {
                foreach (var art in s.AllArtifactIds) activeArtifacts.Add(art);
            }
        }
        return new LiveRefs
        {
            Store=live.StoreDirectory,
            ActiveSessionIds=activeSessions,
            LiveDraftAttachmentIds=drafts,
            LiveUploadAttachmentIds=new HashSet<string>(live.LiveUploadAttachmentIds,StringComparer.Ordinal),
            UnarchivedAttachmentIds=unarchived,
            AllReferencedAttachmentIds=allAtt,
            ActiveArtifactIds=activeArtifacts,
            Sessions=byId,
            AnyDamaged=live.Sessions.Any(s=>s.Damaged)
        };
    }

    private List<SafeResidualCandidate> FindTempResiduals(string store,bool includeRecent)
    {
        var list=new List<SafeResidualCandidate>();
        var cutoff=time.GetUtcNow()-tempGrace;
        // Host home staging dirs / storage check temp
        if (Directory.Exists(home))
        {
            foreach (var dir in SafeEnumerateDirectories(home))
            {
                var name=Path.GetFileName(dir);
                if (!name.StartsWith(".workbench-sessions-v1.new-",StringComparison.Ordinal)) continue;
                if (includeRecent || Directory.GetLastWriteTimeUtc(dir)<=cutoff.UtcDateTime)
                    list.Add(new("temp_dir",dir,DirectorySize(dir)));
            }
            var checkTmp=Path.Combine(home,"storage-check.tmp");
            if (LocalPathProbe.InspectKind(checkTmp)==LocalPathEntryKind.RegularFile &&
                (includeRecent || IsRegularNotOlderBypass(checkTmp,cutoff)))
                list.Add(new("temp_file",checkTmp,FileSize(checkTmp)));
            // Issue #280. Only stale compaction staging files are residuals; host.lifecycle itself is never removed.
            foreach (var file in SafeEnumerateFiles(home,HostLifecycleLog.TempPrefix+"*"))
            {
                if (includeRecent || IsRegularNotOlderBypass(file,cutoff))
                    list.Add(new("temp_file",file,FileSize(file)));
            }
        }
        // Store leftover .longe-*.tmp (never Layer 4 journals, heads, locks or organization-v1.json)
        if (Directory.Exists(store))
        {
            foreach (var file in SafeEnumerateFiles(store,".longe-*.tmp"))
            {
                if (IsLayer4ProtectedStoreFile(file)) continue;
                if (includeRecent || IsRegularNotOlderBypass(file,cutoff))
                    list.Add(new("temp_file",file,FileSize(file)));
            }
        }
        return list;
    }

    private static List<ArtifactMetaProbe> ReadArtifactMetas(string artDir,out int broken)
    {
        broken=0;
        var list=new List<ArtifactMetaProbe>();
        if (!Directory.Exists(artDir)) return list;
        foreach (var file in SafeEnumerateFiles(artDir,"*.meta"))
        {
            try
            {
                var info=new FileInfo(file);
                if (info.LinkTarget!=null) continue;
                using var doc=JsonDocument.Parse(File.ReadAllBytes(file));
                var root=doc.RootElement;
                var id=root.GetProperty("artifactId").GetString() ?? "";
                var sid=root.GetProperty("sessionId").GetString() ?? "";
                var digest=root.GetProperty("digest").GetString() ?? "";
                var cleaned=root.TryGetProperty("cleaned",out var c) && c.ValueKind==JsonValueKind.True;
                if (id.Length==0 || digest.Length==0) { broken++; continue; }
                list.Add(new(id,sid,digest,file,new DateTimeOffset(info.LastWriteTimeUtc,TimeSpan.Zero),info.Length,cleaned));
            }
            catch { broken++; }
        }
        return list;
    }

    private static (long Bytes,int Count) MeasureArtifacts(string store)
    {
        var dir=Path.Combine(store,"artifacts");
        if (!Directory.Exists(dir)) return (0,0);
        long bytes=0;
        int count=0;
        foreach (var f in SafeEnumerateFiles(dir,"*"))
        {
            bytes+=FileSize(f);
            if (f.EndsWith(".meta",StringComparison.Ordinal)) count++;
        }
        return (bytes,count);
    }

    private static (long Bytes,int Count) MeasureFlatFiles(string dir,string suffix,bool nonEmptyOnly=false)
    {
        if (!Directory.Exists(dir)) return (0,0);
        long bytes=0;
        int count=0;
        foreach (var f in SafeEnumerateFiles(dir,"*"+suffix))
        {
            var sz=FileSize(f);
            if (nonEmptyOnly && sz<=0) continue;
            bytes+=sz;
            count++;
        }
        return (bytes,count);
    }

    private static (long Bytes,int Count) MeasurePractice(string store)
    {
        var dir=Path.Combine(store,"practice");
        if (!Directory.Exists(dir)) return (0,0);
        long bytes=0;
        int count=0;
        foreach (var sub in SafeEnumerateDirectories(dir))
        {
            bytes+=DirectorySize(sub);
            count++;
        }
        return (bytes,count);
    }

    private long MeasureSessionsAndReceipts(string store)
    {
        long total=0;
        if (Directory.Exists(store))
        {
            foreach (var f in SafeEnumerateFiles(store,"*"))
                total+=FileSize(f);
        }
        foreach (var sub in new[]{"document-receipts-v1","model-providers-v1","usage"})
        {
            var p=Path.Combine(home,sub);
            if (Directory.Exists(p)) total+=DirectorySize(p);
        }
        total+=MeasureAppScratchpads();
        return total;
    }

    // D-127, R-103. Include per-application temporary UI scratchpads (applications/*/scratchpad.json and
    // bundled-*/scratchpad.json) in Layer 4 overview bytes, skipping symlinks.
    private long MeasureAppScratchpads()
    {
        long total=0;
        var appsDir=Path.Combine(home,"applications");
        if (Directory.Exists(appsDir))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(appsDir))
                {
                    if (LocalPathProbe.InspectKind(dir)!=LocalPathEntryKind.Directory) continue;
                    var f=Path.Combine(dir,DevelopmentProfile.Scratchpad);
                    if (LocalPathProbe.InspectKind(f)==LocalPathEntryKind.RegularFile) total+=FileSize(f);
                }
            }
            catch { }
        }
        if (Directory.Exists(home))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(home,"bundled-*"))
                {
                    if (LocalPathProbe.InspectKind(dir)!=LocalPathEntryKind.Directory) continue;
                    var f=Path.Combine(dir,DevelopmentProfile.Scratchpad);
                    if (LocalPathProbe.InspectKind(f)==LocalPathEntryKind.RegularFile) total+=FileSize(f);
                }
            }
            catch { }
        }
        return total;
    }

    private ShellPreferences? SafeReadPrefs()
    {
        try { return settings.Read(); }
        catch { return null; }
    }

    private static bool IsRegularNotOlderBypass(string path,DateTimeOffset cutoff)
    {
        if (LocalPathProbe.InspectKind(path)!=LocalPathEntryKind.RegularFile) return false;
        var info=new FileInfo(path);
        return info.LinkTarget==null && info.LastWriteTimeUtc<=cutoff.UtcDateTime;
    }

    private static long FileSize(string path)
    {
        try
        {
            var info=new FileInfo(path);
            return info.Exists && info.LinkTarget==null ? info.Length : 0;
        }
        catch { return 0; }
    }

    private static long DirectorySize(string path)
    {
        long total=0;
        try
        {
            var stack=new Stack<string>();
            stack.Push(path);
            while (stack.Count>0)
            {
                var cur=stack.Pop();
                if (LocalPathProbe.InspectKind(cur)!=LocalPathEntryKind.Directory) continue;
                foreach (var f in SafeEnumerateFiles(cur,"*")) total+=FileSize(f);
                foreach (var d in SafeEnumerateDirectories(cur)) stack.Push(d);
            }
        }
        catch { }
        return total;
    }

    private static IEnumerable<string> SafeEnumerateFiles(string dir,string pattern)
    {
        try { return Directory.EnumerateFiles(dir,pattern,SearchOption.TopDirectoryOnly).Where(p=>LocalPathProbe.InspectKind(p)==LocalPathEntryKind.RegularFile).ToArray(); }
        catch { return []; }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string dir)
    {
        try { return Directory.EnumerateDirectories(dir,"*",SearchOption.TopDirectoryOnly).Where(p=>LocalPathProbe.InspectKind(p)==LocalPathEntryKind.Directory).ToArray(); }
        catch { return []; }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes>=1_000_000_000L) return $"{bytes/1_000_000_000.0:0.##} GB";
        if (bytes>=1_000_000L) return $"{bytes/1_000_000.0:0.#} MB";
        if (bytes>=1_000L) return $"{bytes/1_000.0:0.#} KB";
        return $"{bytes} B";
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref phase,(int)CleanerPhase.Disposing,(int)CleanerPhase.Active)!=(int)CleanerPhase.Active)
            return;
        if (autoTimer!=null) await autoTimer.DisposeAsync().ConfigureAwait(false);
        lock (runGate)
        {
            lock (gate) scans.Clear();
            Volatile.Write(ref phase,(int)CleanerPhase.Disposed);
        }
    }
}
