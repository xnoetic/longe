using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.LocalStorage;

namespace Longe.Agent;

// D-113, R-12 (#303). Declares journal-level deletion capability.
internal sealed record JournalCapabilities(bool CanDelete);

// D-113, R-12 (#303). Two-phase session deletion handle bound to a single SessionId and Journal instance.
// Rejects cross-session misuse, duplicate commit, and release after commit has started.
internal sealed class SessionDeletionReservation : IDisposable
{
    private enum ReservationState { Active, Committing, Committed, Released }

    private ReservationState state = ReservationState.Active;
    private bool faulted;

    internal SessionDeletionReservation(Journal owner, string sessionId)
    {
        Owner = owner ?? throw new ArgumentNullException(nameof(owner));
        SessionId = Wire.RequireId(sessionId);
    }

    internal Journal Owner { get; }
    internal string SessionId { get; }
    internal bool IsActive => state == ReservationState.Active;
    internal bool IsCommitting => state == ReservationState.Committing;
    internal bool IsCommitted => state == ReservationState.Committed;
    internal bool IsReleased => state == ReservationState.Released;
    internal bool Faulted => faulted;

    internal bool TryBeginCommit()
    {
        if (state != ReservationState.Active) return false;
        state = ReservationState.Committing;
        return true;
    }

    internal void MarkCommitted() => state = ReservationState.Committed;
    internal void MarkReleased() => state = ReservationState.Released;
    internal void MarkFaulted() => faulted = true;

    internal void Commit() => Owner.CommitDeletion(this, SessionId);
    internal void Commit(string sessionId) => Owner.CommitDeletion(this, sessionId);
    internal void Release() => Owner.ReleaseDeletion(this);

    public void Dispose()
    {
        if (state == ReservationState.Active)
            Owner.ReleaseDeletionOnDispose(this);
    }
}

// Format 1, one private directory per installation identity. No paths, credentials or provider
// envelopes in the public export. A single writer owns the partition, including recovery.
internal sealed class Journal(string root, string identity, TimeProvider clock,
    IReadOnlyList<string>? owners=null,IStorageGate? storage=null) : IDisposable
{
    private const int MaxBytes=32*1024*1024, MaxEntry=512*1024;
    private const string DeletingSuffix=".deleting";
    internal sealed record Envelope(int Version, string Owner, string Session, string Previous, Entry Event);
    internal sealed record Frame(string Hash, byte[] Payload);
    internal sealed record Cursor(int Version,string Owner,string Session,long Seq,string Hash);
    internal sealed record DeletionMarker(int Version,string Owner,string Session,DateTimeOffset ReservedAt);
    private enum JournalState { ReadOnly, WriterOwned, Disposed }
    private readonly string directory=Wire.Absolute(root);
    private readonly HashSet<string> accepted=new(owners ?? new[]{identity},StringComparer.Ordinal){identity};
    private readonly Dictionary<string,(Conversation Projection,long Size,LocalPathIdentity File,LocalFileContentVersion Version)> cache=[];
    private readonly HashSet<string> reservedDeletions=new(StringComparer.Ordinal);
    private readonly HashSet<string> committingDeletions=new(StringComparer.Ordinal);
    private readonly Dictionary<string,SessionDeletionReservation> activeReservations=new(StringComparer.Ordinal);
    private FileStream? writer;
    private JournalState state=JournalState.ReadOnly;
    internal Action<string>? Fault { get; init; }
    internal Action<Conversation, Entry>? OnAppended { get; set; }
    internal JournalCapabilities Capabilities => new(true);

    private string FileAt(string id)=>Path.Combine(directory,Wire.RequireId(id)+".events");
    private string HeadAt(string id)=>Path.Combine(directory,Wire.RequireId(id)+".head");
    private string DeletingAt(string id)=>Path.Combine(directory,Wire.RequireId(id)+DeletingSuffix);
    internal static bool IsDeletingMarker(string fileName)=>
        fileName.EndsWith(DeletingSuffix,StringComparison.Ordinal) &&
        Wire.ValidId(fileName[..^DeletingSuffix.Length]);
    internal string DirectoryPath=>directory;
    internal int ActiveReservationCount=>reservedDeletions.Count+committingDeletions.Count;
    private static DeskError Broken()=>new("HISTORY_BROKEN");

    internal bool IsDeletionReserved(string id)
    {
        if (!Wire.ValidId(id)) return false;
        if (reservedDeletions.Contains(id) || committingDeletions.Contains(id)) return true;
        return Present() && LocalPathProbe.InspectKind(DeletingAt(id))!=null;
    }

    internal SessionDeletionLife DeletionLife(string id)
    {
        if (!Wire.ValidId(id)) return SessionDeletionLife.Absent;
        if (committingDeletions.Contains(id)) return SessionDeletionLife.Committing;
        if (reservedDeletions.Contains(id) || (Present() && LocalPathProbe.InspectKind(DeletingAt(id))!=null))
            return SessionDeletionLife.Reserved;
        return Present() && LocalPathProbe.InspectKind(FileAt(id))!=null
            ? SessionDeletionLife.Present
            : SessionDeletionLife.Absent;
    }

    private void RequireWritableFor(string id, SessionDeletionConcurrentOp op)
    {
        var verdict = SessionDeletionCore.CheckConcurrentOp(DeletionLife(id), op);
        if (verdict == SessionDeletionOpVerdict.RejectDeleting)
            throw new DeskError("DELETING");
    }

    private bool Present()
    {
        if (LocalPathProbe.InspectKind(directory)==null) return false;
        OwnerOnlyPath.ValidateDirectory(directory,false);
        LocalPathProbe.RequireOwnerControlledDirectoryChain(directory);
        return true;
    }

    private void RequireOpen()
    {
        if (state==JournalState.Disposed) throw new DeskError("READ_ONLY");
    }

    internal void Own() => OwnCore(completePendingDeletions:true);

    private void OwnCore(bool completePendingDeletions)
    {
        RequireOpen();
        if (state==JournalState.ReadOnly)
        {
            if (!Present()) OwnerOnlyPath.EnsureDirectory(directory);
            FileStream lease;
            try { lease=OwnerOnlyPath.OpenExclusiveLease(Path.Combine(directory,"writer.lock")); }
            catch (IOException) { throw new DeskError("BUSY"); }
            try
            {
                OwnerOnlyPath.ValidateFile(lease,OwnerOnlyPath.CaptureFile(Path.Combine(directory,"writer.lock"),false),false);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
            writer=lease;
            state=JournalState.WriterOwned;
            cache.Clear();
            if (completePendingDeletions) CompletePendingDeletionsCore();
            return;
        }
        OwnerOnlyPath.ValidateFile(writer!,OwnerOnlyPath.CaptureFile(Path.Combine(directory,"writer.lock"),false),false);
    }

    // D-113, R-12 (#303). Scans *.deleting markers left by prior crashes and converges each to absent.
    internal int CompletePendingDeletions()
    {
        OwnCore(completePendingDeletions:false);
        return CompletePendingDeletionsCore();
    }

    private int CompletePendingDeletionsCore()
    {
        if (!Present()) return 0;
        var recovered=0;
        foreach (var markerPath in Directory.EnumerateFiles(directory,"*"+DeletingSuffix)
                     .Order(StringComparer.Ordinal).ToArray())
        {
            var fileName=Path.GetFileName(markerPath);
            if (!IsDeletingMarker(fileName)) continue;
            var id=fileName[..^DeletingSuffix.Length];
            if (reservedDeletions.Contains(id) || committingDeletions.Contains(id)) continue;
            cache.Remove(id);
            ExecuteDeletionSteps(id,injectFaults:false);
            recovered++;
        }
        return recovered;
    }

    internal string[] List()
    {
        RequireOpen();
        if (!Present()) return [];
        return Directory.EnumerateFiles(directory,"*.events").Select(Path.GetFileNameWithoutExtension)
            .OfType<string>().Where(id=>Wire.ValidId(id) && !committingDeletions.Contains(id))
            .Order(StringComparer.Ordinal).ToArray();
    }

    private static T Decode<T>(ReadOnlySpan<byte> data) where T:class =>
        JsonSerializer.Deserialize(data,AgentJsonContext.GetStrictTypeInfo<T>()) ?? throw Broken();

    // Reads never truncate or repair. An unterminated tail is not a committed event. An invalid
    // complete record cannot be skipped; a head ahead of the trusted prefix is corruption too.
    internal Conversation Read(string id)
    {
        RequireOpen();
        var path=FileAt(id);
        // D-113. Once Commit starts removing files (or a crash already removed .events leaving .deleting),
        // treat the session as absent (NO_SESSION) rather than HISTORY_BROKEN.
        if (!Present() || committingDeletions.Contains(id) || LocalPathProbe.InspectKind(path)==null)
            throw new DeskError("NO_SESSION");
        var file=OwnerOnlyPath.CaptureFile(path,false);
        using var handle=RegularFileReader.OpenRead(path);
        OwnerOnlyPath.ValidateFile(handle,file,false);
        var version=OwnerOnlyPath.CaptureContentVersion(handle);
        if (handle.Length>MaxBytes) throw Broken();
        if (cache.TryGetValue(id,out var prior) && prior.Version.Equals(version) && prior.Size==handle.Length)
        {
            OwnerOnlyPath.ValidateFile(handle,prior.File,false);
            var index=HeadAt(id);
            if (LocalPathProbe.InspectKind(index)!=null)
            {
                var seen=Decode<Cursor>(Wire.Read(index,4096));
                if (seen.Version!=1 || !accepted.Contains(seen.Owner) || seen.Session!=id ||
                    seen.Seq>prior.Projection.Seq || seen.Seq<1 ||
                    seen.Seq==prior.Projection.Seq && seen.Hash!=prior.Projection.Head) throw Broken();
                if (seen.Seq==prior.Projection.Seq) return prior.Projection;
            }
            else return prior.Projection;
        }
        var data=new byte[(int)handle.Length];
        handle.ReadExactly(data);
        if (!version.Equals(OwnerOnlyPath.CaptureContentVersion(handle))) throw Broken();
        OwnerOnlyPath.ValidateFile(handle,file,false);
        var result=new Conversation(id);
        var head=HeadAt(id);
        Cursor? sync=null;
        // A missing cursor means publication stopped before projection. Rebuild in memory.
        if (LocalPathProbe.InspectKind(head)!=null)
        {
            sync=Decode<Cursor>(Wire.Read(head,4096));
            if (sync.Version!=1 || !accepted.Contains(sync.Owner) || sync.Session!=id || sync.Seq<1) throw Broken();
        }
        for (var start=0;start<data.Length;)
        {
            var end=Array.IndexOf(data,(byte)'\n',start);
            if (end<0) { result.MarkTorn(); break; }
            if (end-start is <=0 or >MaxEntry) throw Broken();
            var f=Decode<Frame>(data.AsSpan(start,end-start));
            if (f.Payload==null || Wire.Hash(f.Payload)!=f.Hash) throw Broken();
            var body=Decode<Envelope>(f.Payload);
            if (body.Version!=1 || !accepted.Contains(body.Owner) || body.Session!=id ||
                body.Previous!=result.Head || body.Event==null) throw Broken();
            result.Apply(body.Event,f.Hash);
            if (sync?.Seq==result.Seq && sync.Hash!=f.Hash) throw Broken();
            start=end+1;
        }
        if (result.Seq==0 || sync?.Seq>result.Seq || result.Origin?.Through>result.Seq) throw Broken();
        cache[id]=(result,handle.Length,file,version);
        return result;
    }

    internal bool Exists(string id)=>!committingDeletions.Contains(id) && LocalPathProbe.InspectKind(FileAt(id))!=null;

    // D-113 / R-12. Both the caller and the final check under the writer lease use the
    // same persisted facts. Only the trusted desk also knows about in-memory jobs.
    internal static void RequireDeletable(Conversation session,bool storagePaused,
        bool liveBusy=false,bool livePending=false)
    {
        var outcome=SessionDeletionCore.DecideReserve(SessionDeletionLife.Present,
            new SessionDeletionReserveRequest(
                TrustedEntry:true,
                Archived:session.Archived,
                StoragePaused:storagePaused,
                Busy:session.Busy || liveBusy,
                HasUnresolvedOp:session.Document?.State is OperationState.Issuing or OperationState.Unknown ||
                    session.UnresolvedFor(null).Length>0,
                HasPendingDecision:livePending || session.Phase==JobState.Waiting ||
                    session.Document?.State is OperationState.Review or OperationState.Approved or OperationState.Prepared));
        if (SessionDeletionCore.ErrorCodeFor(outcome) is { } code) throw new DeskError(code);
    }

    // D-113, R-12 (#303). Phase 1: bind the durable marker to the exact history checked by the caller.
    internal SessionDeletionReservation ReserveDeletion(string id,string? expectedHead=null)
    {
        Own();
        Wire.RequireId(id);
        if (storage?.AllowsChange==false) throw new DeskError(StorageRules.Code);
        if (IsDeletionReserved(id)) throw new DeskError("DELETING");
        var session=Read(id);
        if (expectedHead!=null && session.Head!=expectedHead) throw new DeskError("STALE");
        if (session.ReadOnly) throw new DeskError("READ_ONLY");
        RequireDeletable(session,storage?.AllowsChange==false);
        var marker=DeletingAt(id);
        try
        {
            Fault?.Invoke("delete:reserve");
            var payload=JsonSerializer.SerializeToUtf8Bytes(
                new DeletionMarker(1,identity,id,clock.GetUtcNow()),AgentJsonContext.Strict.DeletionMarker);
            Wire.Write(marker,payload,newOnly:true);
            OwnerOnlyPath.SyncDirectory(directory);
            Fault?.Invoke("delete:afterReserve");
        }
        catch (AtomicFileExpectationException)
        {
            throw new DeskError("DELETING");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            storage?.Report(ex,"sessions");
            throw;
        }
        var reservation=new SessionDeletionReservation(this,id);
        reservedDeletions.Add(id);
        activeReservations[id]=reservation;
        return reservation;
    }

    // D-113, R-12 (#303). Phase 2: commit a bound reservation in fixed crash-safe order
    // (sidecar -> .head -> .events -> .deleting). Rejects cross-session or duplicate commit.
    internal void CommitDeletion(SessionDeletionReservation reservation,string sessionId)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        RequireOpen();
        Wire.RequireId(sessionId);
        if (!ReferenceEquals(reservation.Owner,this) ||
            !string.Equals(reservation.SessionId,sessionId,StringComparison.Ordinal))
            throw new DeskError("DENIED");
        Own();
        if (!activeReservations.TryGetValue(sessionId,out var active) ||
            !ReferenceEquals(active,reservation) ||
            !reservation.TryBeginCommit())
            throw new DeskError("STALE");

        reservedDeletions.Remove(sessionId);
        committingDeletions.Add(sessionId);
        cache.Remove(sessionId);
        try
        {
            ExecuteDeletionSteps(sessionId,injectFaults:true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reservation.MarkFaulted();
            storage?.Report(ex,"sessions");
            throw;
        }
        catch
        {
            reservation.MarkFaulted();
            throw;
        }
        committingDeletions.Remove(sessionId);
        activeReservations.Remove(sessionId);
        reservation.MarkCommitted();
    }

    internal void ReleaseDeletion(SessionDeletionReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        RequireOpen();
        if (!ReferenceEquals(reservation.Owner,this)) throw new DeskError("DENIED");
        if (reservation.IsCommitting || reservation.IsCommitted) throw new DeskError("DELETING");
        if (!reservation.IsActive) return;
        Own();
        ReleaseDeletionCore(reservation);
    }

    internal void ReleaseDeletionOnDispose(SessionDeletionReservation reservation)
    {
        if (state!=JournalState.WriterOwned || !reservation.IsActive) return;
        try { ReleaseDeletionCore(reservation); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError) { }
    }

    private void ReleaseDeletionCore(SessionDeletionReservation reservation)
    {
        var id=reservation.SessionId;
        var marker=DeletingAt(id);
        if (LocalPathProbe.InspectKind(marker)==LocalPathEntryKind.RegularFile)
        {
            OwnerOnlyPath.DeleteFile(marker,OwnerOnlyPath.CaptureFile(marker,false));
            OwnerOnlyPath.SyncDirectory(directory);
        }
        reservedDeletions.Remove(id);
        if (activeReservations.TryGetValue(id,out var cur) && ReferenceEquals(cur,reservation))
            activeReservations.Remove(id);
        reservation.MarkReleased();
    }

    private void ExecuteDeletionSteps(string id,bool injectFaults)
    {
        if (injectFaults) Fault?.Invoke("delete:beforeSidecar");
        var sidecar=ActiveWorkSidecar.PathFor(directory,id);
        if (LocalPathProbe.InspectKind(sidecar)==LocalPathEntryKind.RegularFile)
            OwnerOnlyPath.DeleteFile(sidecar,OwnerOnlyPath.CaptureFile(sidecar,false));

        if (injectFaults) Fault?.Invoke("delete:beforeHead");
        var head=HeadAt(id);
        if (LocalPathProbe.InspectKind(head)==LocalPathEntryKind.RegularFile)
            OwnerOnlyPath.DeleteFile(head,OwnerOnlyPath.CaptureFile(head,false));

        if (injectFaults) Fault?.Invoke("delete:beforeEvents");
        var events=FileAt(id);
        if (LocalPathProbe.InspectKind(events)==LocalPathEntryKind.RegularFile)
            OwnerOnlyPath.DeleteFile(events,OwnerOnlyPath.CaptureFile(events,false));

        // The marker is the only thing that tells a restart to finish. The removals must be durable before it goes,
        // or a power loss could bring files back with nothing left to say they were being deleted.
        OwnerOnlyPath.SyncDirectory(directory);
        if (injectFaults) Fault?.Invoke("delete:beforeMarker");
        var marker=DeletingAt(id);
        if (LocalPathProbe.InspectKind(marker)==LocalPathEntryKind.RegularFile)
            OwnerOnlyPath.DeleteFile(marker,OwnerOnlyPath.CaptureFile(marker,false));

        OwnerOnlyPath.SyncDirectory(directory);
    }

    // #224 / #160 / D-113 (#303): Two-phase deletion through ReserveDeletion + Commit.
    internal void DeleteSession(string id)
    {
        using var reservation=ReserveDeletion(id);
        reservation.Commit();
    }

    internal Conversation Create(string id,bool tutorial=false,Conversation? project=null,bool incognito=false)
    {
        Own();
        Wire.RequireId(id);
        RequireWritableFor(id,SessionDeletionConcurrentOp.Create);
        if (project!=null && IsDeletionReserved(project.Id)) throw new DeskError("DELETING");
        if (LocalPathProbe.InspectKind(FileAt(id))!=null)
        {
            var existing=Read(id);
            if (existing.Origin!=null || existing.Tutorial!=tutorial || existing.Incognito!=incognito || existing.Events[0].Item.Workspace!=project?.Workspace)
                throw new DeskError("CONFLICT");
            return existing;
        }
        if (LocalPathProbe.InspectKind(HeadAt(id))!=null) throw Broken();
        var session=new Conversation(id);
        // A project shortcut copies its opaque scope and label only. No material, model or grant.
        Append(session,new Note("created",Model:tutorial ? "practice" : "",
            Workspace:project?.Workspace,Project:project?.Project,
            Incognito:incognito ? true : null));
        return session;
    }

    internal bool Occupied(string id)=>LocalPathProbe.InspectKind(FileAt(id))!=null || LocalPathProbe.InspectKind(HeadAt(id))!=null;

    // CR-33. A Lead's child is always new. It never adopts a conversation that is already there.
    internal Conversation CreateChild(string id,string? workspace,string? project,bool incognito)
    {
        Own();
        Wire.RequireId(id);
        RequireWritableFor(id,SessionDeletionConcurrentOp.Create);
        if (Occupied(id)) throw new DeskError("CONFLICT");
        var session=new Conversation(id);
        Append(session,new Note("created",Model:"",Workspace:workspace,Project:project,Incognito:incognito ? true : null));
        return session;
    }

    // D-28. Seal one verified, inclusive turn boundary. Publish once, so no partial
    // prefix can become a sendable conversation, even if the projection write is lost.
    internal Conversation Fork(Conversation source,string id,long through)
    {
        Own();
        Wire.RequireId(id);
        RequireWritableFor(source.Id,SessionDeletionConcurrentOp.Fork);
        if (IsDeletionReserved(id)) throw new DeskError("DELETING");
        if (id==source.Id || source.ReadOnly || source.Archived || source.Seq!=Read(source.Id).Seq ||
            through<2 || through>source.Seq || !Conversation.Ended(source.Events[(int)through-1]))
            throw new DeskError("STALE");
        // #60 Invariant 10: never fork across an unclosed tool call pair.
        var prefixTools=source.Events.Take((int)through)
            .Where(e=>e.Item.Kind is "tool" or "toolResult" or "toolInterrupted")
            .Select(e=>(e.Item.Step,e.Item.Kind=="tool"));
        if (!ContextView.Balanced(prefixTools)) throw new DeskError("TOOL_OPEN");
        if (LocalPathProbe.InspectKind(FileAt(id))!=null || LocalPathProbe.InspectKind(HeadAt(id))!=null)
            throw new DeskError("CONFLICT");
        var revoked=Math.Max(source.Origin?.RedactedThrough ?? 0,
            source.Events.LastOrDefault(e=>e.Item.Kind=="revoke")?.Seq ?? 0);
        var title=string.Concat(source.Title.EnumerateRunes().Take(72))+" · 分支";
        var origin=new Branch(source.Id,through,Math.Min(through,revoked),title);
        var created=new Note("created",Model:source.Tutorial ? "practice" : "",
            Workspace:source.Workspace.Length==0 ? null : source.Workspace,Project:source.Project,Origin:origin,
            Incognito:source.Incognito ? true : null,
            Watermark:source.WatermarkLevel!=Longe.Agent.Core.Ports.SensitivityLevel.Public ? source.WatermarkLevel : null);
        using var output=new MemoryStream();
        var child=new Conversation(id);
        foreach (var e in source.Events.Take((int)through))
        {
            var note=e.Item.Kind switch
            {
                "created"=>created,
                // Preserve the sequence numbers of summaries, without copying private edits.
                "draft" or "voided" or "pin" or "unpin" or "rename" or "archive" or "restore"
                    or "feedback" or "rating" or "projectName" or "group" or "ungroup"
                    or "read" or "unread"=>new Note("omitted"),
                _=>e.Item with {Request=null,Fingerprint=null,DraftVersion=null,Provenance=null}
            };
            var entry=e with {Item=note};
            var payload=JsonSerializer.SerializeToUtf8Bytes(new Envelope(1,identity,id,child.Head,entry),AgentJsonContext.Strict.Envelope);
            var hash=Wire.Hash(payload);
            var frame=Wire.Utf8.GetBytes(Wire.Text(new Frame(hash,payload))+"\n");
            if (frame.Length>MaxEntry || output.Length+frame.Length>MaxBytes) throw new DeskError("LIMIT");
            output.Write(frame);
            child.Apply(entry,hash);
        }
        if (Read(source.Id).Head!=source.Head) throw new DeskError("STALE");
        Wire.Write(FileAt(id),output.ToArray(),true);
        Wire.Write(HeadAt(id),JsonSerializer.SerializeToUtf8Bytes(new Cursor(1,identity,id,child.Seq,child.Head),AgentJsonContext.Strict.Cursor),true);
        return Read(id);
    }

    // Every dispatch, decision and receipt is durable BEFORE its effect is allowed to proceed.
    internal Entry Append(Conversation session, Note item)
    {
        Own();
        RequireWritableFor(session.Id,SessionDeletionConcurrentOp.Append);
        if (session.ReadOnly) throw new DeskError("READ_ONLY");
        var path=FileAt(session.Id);
        var entry=new Entry(session.Seq+1,clock.GetUtcNow(),item);
        // #60: Validate state transition BEFORE writing to disk so a rejected note never bricks the log.
        session.Validate(entry);
        var payload=JsonSerializer.SerializeToUtf8Bytes(new Envelope(1,identity,session.Id,session.Head,entry),AgentJsonContext.Strict.Envelope);
        var hash=Wire.Hash(payload);
        var frame=Wire.Utf8.GetBytes(Wire.Text(new Frame(hash,payload))+"\n");
        if (frame.Length>MaxEntry) throw new DeskError("LIMIT");
        var first=session.Seq==0;
        var written=false;
        try
        {
            if (!first && Read(session.Id).Head!=session.Head) throw new DeskError("STALE");
            Fault?.Invoke("before:"+item.Kind);
            using (var output=OwnerOnlyPath.OpenFileRequiringExactCurrentOwner(path,
                first ? FileMode.CreateNew : FileMode.Open,FileAccess.ReadWrite,FileShare.Read,FileOptions.None))
            {
                if (!first)
                {
                    var previous=cache[session.Id];
                    OwnerOnlyPath.ValidateFile(output,previous.File,false);
                    if (output.Length!=previous.Size || !previous.Version.Equals(OwnerOnlyPath.CaptureContentVersion(output)))
                        throw new DeskError("STALE");
                }
                if (output.Length+frame.Length>MaxBytes) throw new DeskError("LIMIT");
                var before=output.Length;
                output.Position=before;
                try
                {
                    Fault?.Invoke("writing:"+item.Kind);
                    output.Write(frame);
                    output.Flush(true);
                }
                catch (IOException)
                {
                    // Host R-27. Only this writer knows that the frame was never committed. Take the partial
                    // tail back, so one full disk does not leave the conversation read only for good.
                    try { output.SetLength(before); output.Flush(true); }
                    catch (IOException) { }
                    throw;
                }
                written=true;
                var file=OwnerOnlyPath.CaptureFile(output,false);
                cache[session.Id]=(session,output.Length,file,OwnerOnlyPath.CaptureContentVersion(output));
            }
            if (first) OwnerOnlyPath.SyncDirectory(directory);
            Fault?.Invoke("committed:"+item.Kind);
            session.Apply(entry,hash);
            Wire.Write(HeadAt(session.Id),JsonSerializer.SerializeToUtf8Bytes(
                new Cursor(1,identity,session.Id,session.Seq,hash),AgentJsonContext.Strict.Cursor));
            Fault?.Invoke("projected:"+item.Kind);
            OnAppended?.Invoke(session,entry);
            return entry;
        }
        catch (Exception error)
        {
            storage?.Report(error,"sessions");
            if (written) error.Data[Committed]=true;
            session.MarkBroken();
            cache.Remove(session.Id);
            // A conversation whose first record never landed does not exist. An empty file would read as damage.
            if (first && !written) Discard(path);
            throw;
        }
    }

    private const string Committed="longe.journal.committed";
    // The frame is durable but a later step failed. The caller must look the result up.
    internal static bool Landed(Exception error)=>error.Data.Contains(Committed);

    private static void Discard(string path)
    {
        try { if (new FileInfo(path) is {Exists:true,Length:0}) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // D-109. The driver submits the entire queue under one lock. A delivery
    // after dispatch proves the batch started, but dispatch alone does not.
    private void RecoverSteerBatch(Conversation session)
    {
        if (session.Phase!=JobState.Running || session.Steers.Count==0) return;
        var dispatch=session.Events.FindLast(e=>e.Item.Task==session.Task && e.Item.Kind=="dispatch");
        if (dispatch==null || !session.Events.Exists(e=>e.Seq>dispatch.Seq &&
            e.Item.Task==session.Task && e.Item.Step==dispatch.Item.Step && e.Item.Kind=="steerDelivered")) return;
        var remaining=session.Steers.Values.Where(st=>st.TaskId==session.Task &&
            st.Status=="queued" && st.AcceptedSeq<dispatch.Seq).OrderBy(st=>st.AcceptedSeq);
        foreach (var st in remaining)
            Append(session,new Note("steerDelivered",st.Text,session.Task,Request:st.RequestId,
                Step:dispatch.Item.Step,Attachments:st.Attachments.Length==0 ? null : st.Attachments,
                References:[st.AcceptedSeq],Generation:dispatch.Item.Generation));
    }

    internal void Recover(Conversation session)
    {
        if (!session.Busy || session.ReadOnly) return;
        RecoverSteerBatch(session);
        var steps=session.Events.Where(e=>e.Item.Task==session.Task && !string.IsNullOrEmpty(e.Item.Step))
            .GroupBy(e=>e.Item.Step).Select(g=>(Step:g.Key,Items:g.Select(e=>e.Item.Kind).ToHashSet())).ToArray();
        foreach (var (step,kinds) in steps)
        {
            if (kinds.Contains("commandBackground") && !kinds.Contains("commandEnd"))
                Append(session,new Note("commandEnd","上次运行中断，后台命令结果未知，请核对。未重新启动。",session.Task,Step:step,Code:"UNKNOWN"));
            if (kinds.Contains("tool") && !kinds.Overlaps(["toolResult","toolInterrupted"]))
                Append(session,new Note("toolInterrupted",Task:session.Task,Step:step,
                    Code:kinds.Contains("toolStarted") ? "TOOL_OUTCOME_UNKNOWN" : "TOOL_NOT_STARTED"));
            if (kinds.Contains("modelIntent") && !kinds.Overlaps(["settled","attemptFailed","modelInterrupted"]))
                Append(session,new Note("modelInterrupted",Task:session.Task,Step:step,
                    Code:kinds.Contains("dispatch") ? "MODEL_OUTCOME_UNKNOWN" : "MODEL_NOT_STARTED"));
        }
        // R-3, D-109 (#278). Settle any queued steering inputs before recording turn interruption,
        // and restore them as draft if no newer draft has been saved (R-16).
        var pendingSteers=session.Steers.Values
            .Where(st=>st.TaskId==session.Task && st.Status is "queued" or "notDelivered")
            .OrderBy(st=>st.AcceptedSeq)
            .ToArray();
        // D-109. A crash can split the disposition batch or precede its draft write.
        foreach (var st in pendingSteers.Where(st=>st.Status=="queued"))
        {
            Append(session,new Note("steerNotDelivered",st.Text,session.Task,Request:st.RequestId,
                Code:"RESTART",Attachments:st.Attachments.Length==0 ? null : st.Attachments,
                References:[st.AcceptedSeq]));
        }
        if (pendingSteers.Length>0 && session.Draft.Length==0 && session.DraftFiles.Length==0 &&
            (storage==null || storage.AllowsChange))
        {
            var mergedText=string.Join("\n\n",pendingSteers.Select(st=>st.Text).Where(t=>t.Length>0));
            var mergedFiles=pendingSteers.SelectMany(st=>st.Attachments)
                .GroupBy(f=>f.Id,StringComparer.Ordinal).Select(g=>g.First()).ToArray();
            if (mergedText.Length>0 || mergedFiles.Length>0)
                Append(session,new Note("draft",mergedText,Attachments:mergedFiles.Length==0 ? null : mergedFiles));
        }
        var next=Decisions.Advance(session.Phase!.Value,JobSignal.Interrupt) ?? throw Broken();
        Append(session,new Note("interrupt","上次执行已中断。请先核对原操作。",session.Task,next,
            Code:"RESTART",Document:session.RecoveredDocument()));
    }

    // Rebuild from authoritative records, even if no application or live execution instance exists.
    internal string? Export()
    {
        var ids=List();
        if (ids.Length==0) return null;
        var parts=new StringBuilder();
        foreach (var id in ids)
        {
            try
            {
                var session=Read(id);
                var projection=new ExportProjection(
                    1, identity, id, session.Seq, session.Head,
                    session.Torn ? "incomplete-tail" : "verified",
                    session.Title, session.Draft, session.DraftFiles.Length==0 ? null : session.DraftFiles, session.Model, session.Workspace, session.Project,
                    session.Origin, session.Pinned, session.Archived,
                    session.Events.Where(e=>e.Item.Kind is not ("draft" or "omitted")).Select(e=>new ExportEvent(
                        e.Seq,e.Time,e.Item.Kind,e.Item.Task,e.Item.Request,e.Item.Phase,e.Item.Model,
                        e.Item.Text,e.Item.Code,e.Item.Sources,e.Item.Usage,e.Item.Document,e.Item.References,e.Item.Step,
                        e.Item.Options,e.Item.Timing,e.Item.ProviderRequestId,e.Item.ProviderTraceId,
                        e.Item.Skill,e.Item.Method,e.Item.Finding,e.Item.RuntimeContext,
                        e.Item.Todos,e.Item.Questions,e.Item.Attachments,
                        e.Item.Generation,e.Item.Capability,e.Item.Provenance,
                        e.Item.Artifacts,e.Item.Checkpoint,e.Item.Executor,e.Item.MethodOptions,e.Item.Liupei,
                        e.Item.ReferencedUris,e.Item.ReferenceWatermark,
                        e.Item.AnnouncedAction)).ToArray());
                var data=Wire.Text(projection);
                parts.AppendLine(Wire.Text(new ExportEntry(Wire.Hash(Wire.Utf8.GetBytes(data)),projection)));
            }
            catch (Exception e) when (e is DeskError or IOException or JsonException or UnauthorizedAccessException)
            {
                parts.AppendLine(Wire.Text(new ExportError(1,id,"会话校验失败，未导出该会话")));
            }
            if (parts.Length>32*1024*1024) throw new DeskError("LIMIT");
        }
        return parts.ToString();
    }

    public void Dispose()
    {
        if (state==JournalState.Disposed) return;
        // D-113, R-12 (#303). Drain all active deletion reservations before releasing writer.lock:
        // release uncommitted reservations and finish any non-faulted committing deletions.
        if (state==JournalState.WriterOwned)
        {
            foreach (var id in reservedDeletions.ToArray())
            {
                try
                {
                    if (activeReservations.TryGetValue(id,out var res))
                        ReleaseDeletionCore(res);
                    else
                    {
                        var marker=DeletingAt(id);
                        if (LocalPathProbe.InspectKind(marker)==LocalPathEntryKind.RegularFile)
                            OwnerOnlyPath.DeleteFile(marker,OwnerOnlyPath.CaptureFile(marker,false));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError) { }
            }
            foreach (var id in committingDeletions.ToArray())
            {
                if (activeReservations.TryGetValue(id,out var res) && res.Faulted) continue;
                try
                {
                    ExecuteDeletionSteps(id,injectFaults:true);
                    committingDeletions.Remove(id);
                    if (activeReservations.Remove(id,out var done)) done.MarkCommitted();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError) { }
            }
        }
        reservedDeletions.Clear();
        committingDeletions.Clear();
        activeReservations.Clear();
        state=JournalState.Disposed;
        writer?.Dispose();
        writer=null;
        cache.Clear();
    }
}
