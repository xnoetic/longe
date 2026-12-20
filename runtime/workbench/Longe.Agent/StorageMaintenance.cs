using Longe.LocalStorage;

namespace Longe.Agent;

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
    string[] AllArtifactIds);

public sealed record StorageAttachmentEntry(string Id,string Name,long Size);

public sealed record StorageLiveState(
    string StoreDirectory,
    string[] ActiveSessionIds,
    string[] LiveUploadAttachmentIds,
    StorageLiveSession[] Sessions);

public sealed partial class AgentDesk
{
    public StorageLiveState InspectLiveStorage()
    {
        lock (sync)
        {
            var activeIds=active.Keys.ToArray();
            var uploadIds=uploads.Keys.ToArray();
            var list=new List<StorageLiveSession>();
            foreach (var id in log.List())
            {
                try
                {
                    var s=log.Read(id);
                    list.Add(ProjectLiveSession(s,active.ContainsKey(id)));
                }
                catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException)
                {
                    // Treat an unreadable session conservatively as busy/protected so cleanup never deletes its files.
                    list.Add(new StorageLiveSession(id,"（已受损会话）",false,true,true,false,[],[],[],[],[]));
                }
            }
            return new StorageLiveState(log.DirectoryPath,activeIds,uploadIds,[..list]);
        }
    }

    public void CleanArtifact(string artifactId)
    {
        lock (sync)
        {
            artifacts.MarkCleaned(artifactId);
            foreach (var sid in log.List())
            {
                try
                {
                    var s=log.Read(sid);
                    foreach (var entry in s.Events)
                    {
                        if (entry.Item.Step!=null && entry.Item.Artifacts?.Any(a=>a.ArtifactId==artifactId)==true)
                            outputs.Remove((sid,entry.Item.Step));
                    }
                }
                catch { }
            }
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
            if (!s.Archived || s.ReadOnly || s.Busy || active.ContainsKey(s.Id)) return false;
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
                if ((!other.Archived || other.Busy || active.ContainsKey(other.Id)) &&
                    Sent(other).Any(f=>f.Id==stamp.Id))
                    return false;
            }
            log.Own();
            var path=AttachmentFile(stamp.Id);
            if (LocalPathProbe.InspectKind(path)!=LocalPathEntryKind.RegularFile) return false;
            OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(path)!);
            // D-39 order: replace content bytes first, then append journal erasure record.
            Wire.Write(path,[]);
            erased[stamp.Id]=true;
            log.Append(s,new Note("erased","已删除附件「"+stamp.Name+"」的内容",Attachments:[stamp]));
            return true;
        }
    }

    private static StorageLiveSession ProjectLiveSession(Conversation s,bool isActive)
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
        return new StorageLiveSession(
            s.Id,
            s.ListTitle,
            s.Archived,
            s.ReadOnly,
            isActive || s.Busy,
            s.Tutorial,
            s.DraftFiles.Select(f=>f.Id).Distinct(StringComparer.Ordinal).ToArray(),
            sent.Select(f=>f.Id).ToArray(),
            sent.Select(f=>new StorageAttachmentEntry(f.Id,f.Name,f.Size)).ToArray(),
            liveArtifacts,
            allArtifacts);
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
                list.Add(ProjectLiveSession(s,false));
            }
            catch
            {
                list.Add(new StorageLiveSession(id,"（已受损会话）",false,true,true,false,[],[],[],[],[]));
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
}
