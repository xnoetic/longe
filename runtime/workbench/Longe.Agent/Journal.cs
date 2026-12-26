using System.Text;
using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

// Format 1, one private directory per installation identity. No paths, credentials or provider
// envelopes in the public export. A single writer owns the partition, including recovery.
internal sealed class Journal(string root, string identity, TimeProvider clock,
    IReadOnlyList<string>? owners=null,IStorageGate? storage=null) : IDisposable
{
    private const int MaxBytes=32*1024*1024, MaxEntry=512*1024;
    private sealed record Envelope(int Version, string Owner, string Session, string Previous, Entry Event);
    private sealed record Frame(string Hash, byte[] Payload);
    private sealed record Cursor(int Version,string Owner,string Session,long Seq,string Hash);
    private enum JournalState { ReadOnly, WriterOwned, Disposed }
    private readonly string directory=Wire.Absolute(root);
    private readonly HashSet<string> accepted=new(owners ?? new[]{identity},StringComparer.Ordinal){identity};
    private readonly Dictionary<string,(Conversation Projection,long Size,LocalPathIdentity File,LocalFileContentVersion Version)> cache=[];
    private FileStream? writer;
    private JournalState state=JournalState.ReadOnly;
    internal Action<string>? Fault { get; init; }

    private string FileAt(string id)=>Path.Combine(directory,Wire.RequireId(id)+".events");
    private string HeadAt(string id)=>Path.Combine(directory,Wire.RequireId(id)+".head");
    internal string DirectoryPath=>directory;
    private static DeskError Broken()=>new("HISTORY_BROKEN");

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

    internal void Own()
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
            return;
        }
        OwnerOnlyPath.ValidateFile(writer!,OwnerOnlyPath.CaptureFile(Path.Combine(directory,"writer.lock"),false),false);
    }

    internal string[] List()
    {
        RequireOpen();
        if (!Present()) return [];
        return Directory.EnumerateFiles(directory,"*.events").Select(Path.GetFileNameWithoutExtension)
            .OfType<string>().Where(Wire.ValidId).Order(StringComparer.Ordinal).ToArray();
    }

    private static T Decode<T>(ReadOnlySpan<byte> data) where T:class =>
        JsonSerializer.Deserialize<T>(data,Wire.Json) ?? throw Broken();

    // Reads never truncate or repair. An unterminated tail is not a committed event. An invalid
    // complete record cannot be skipped; a head ahead of the trusted prefix is corruption too.
    internal Conversation Read(string id)
    {
        RequireOpen();
        var path=FileAt(id);
        if (!Present() || LocalPathProbe.InspectKind(path)==null) throw new DeskError("NO_SESSION");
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

    internal bool Exists(string id)=>LocalPathProbe.InspectKind(FileAt(id))!=null;

    // #224 / #160: Clean up session-owned sidecar files alongside the session lifecycle.
    internal void DeleteSession(string id)
    {
        Own();
        Wire.RequireId(id);
        cache.Remove(id);
        ActiveWorkSidecar.Delete(directory,id);
        var head=HeadAt(id);
        var events=FileAt(id);
        if (LocalPathProbe.InspectKind(head)==LocalPathEntryKind.RegularFile) File.Delete(head);
        if (LocalPathProbe.InspectKind(events)==LocalPathEntryKind.RegularFile) File.Delete(events);
    }

    internal Conversation Create(string id,bool tutorial=false,Conversation? project=null,bool incognito=false)
    {
        Own();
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

    // D-28. Seal one verified, inclusive turn boundary. Publish once, so no partial
    // prefix can become a sendable conversation, even if the projection write is lost.
    internal Conversation Fork(Conversation source,string id,long through)
    {
        Own();
        Wire.RequireId(id);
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
            var payload=JsonSerializer.SerializeToUtf8Bytes(new Envelope(1,identity,id,child.Head,entry),Wire.Json);
            var hash=Wire.Hash(payload);
            var frame=Wire.Utf8.GetBytes(Wire.Text(new Frame(hash,payload))+"\n");
            if (frame.Length>MaxEntry || output.Length+frame.Length>MaxBytes) throw new DeskError("LIMIT");
            output.Write(frame);
            child.Apply(entry,hash);
        }
        if (Read(source.Id).Head!=source.Head) throw new DeskError("STALE");
        Wire.Write(FileAt(id),output.ToArray(),true);
        Wire.Write(HeadAt(id),JsonSerializer.SerializeToUtf8Bytes(new Cursor(1,identity,id,child.Seq,child.Head),Wire.Json),true);
        return Read(id);
    }

    // Every dispatch, decision and receipt is durable BEFORE its effect is allowed to proceed.
    internal Entry Append(Conversation session, Note item)
    {
        Own();
        if (session.ReadOnly) throw new DeskError("READ_ONLY");
        var path=FileAt(session.Id);
        var entry=new Entry(session.Seq+1,clock.GetUtcNow(),item);
        // #60: Validate state transition BEFORE writing to disk so a rejected note never bricks the log.
        session.Validate(entry);
        var payload=JsonSerializer.SerializeToUtf8Bytes(new Envelope(1,identity,session.Id,session.Head,entry),Wire.Json);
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
                new Cursor(1,identity,session.Id,session.Seq,hash),Wire.Json));
            Fault?.Invoke("projected:"+item.Kind);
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

    internal void Recover(Conversation session)
    {
        if (!session.Busy || session.ReadOnly) return;
        var steps=session.Events.Where(e=>e.Item.Task==session.Task && !string.IsNullOrEmpty(e.Item.Step))
            .GroupBy(e=>e.Item.Step).Select(g=>(Step:g.Key,Items:g.Select(e=>e.Item.Kind).ToHashSet())).ToArray();
        foreach (var (step,kinds) in steps)
        {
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
            .Where(st=>st.TaskId==session.Task && st.Status=="queued")
            .OrderBy(st=>st.AcceptedSeq)
            .ToArray();
        foreach (var st in pendingSteers)
        {
            Append(session,new Note("steerNotDelivered",st.Text,session.Task,Request:st.RequestId,
                Code:"RESTART",Attachments:st.Attachments.Length==0 ? null : st.Attachments,
                References:[st.AcceptedSeq]));
        }
        var next=Decisions.Advance(session.Phase!.Value,JobSignal.Interrupt) ?? throw Broken();
        Append(session,new Note("interrupt","上次执行已中断。请先核对原操作。",session.Task,next,
            Code:"RESTART",Document:session.RecoveredDocument()));
        if (pendingSteers.Length>0 && session.Draft.Length==0 && session.DraftFiles.Length==0 &&
            (storage==null || storage.AllowsChange))
        {
            var mergedText=string.Join("\n\n",pendingSteers.Select(st=>st.Text).Where(t=>t.Length>0));
            if (mergedText.Length>32000) mergedText=mergedText[..32000];
            var mergedFiles=pendingSteers.SelectMany(st=>st.Attachments)
                .GroupBy(f=>f.Id,StringComparer.Ordinal).Select(g=>g.First())
                .Take(Attachments.MaxCount).ToArray();
            if (mergedText.Length>0 || mergedFiles.Length>0)
                Append(session,new Note("draft",mergedText,Attachments:mergedFiles.Length==0 ? null : mergedFiles));
        }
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
                var projection=new
                {
                    version=1, owner=identity, session=id, sequence=session.Seq, digest=session.Head,
                    status=session.Torn ? "incomplete-tail" : "verified",
                    session.Title, session.Draft, draftAttachments=session.DraftFiles.Length==0 ? null : session.DraftFiles, session.Model, session.Workspace, session.Project,
                    session.Origin, session.Pinned, session.Archived,
                    events=session.Events.Where(e=>e.Item.Kind is not ("draft" or "omitted")).Select(e=>new
                    {
                        e.Seq,e.Time,e.Item.Kind,e.Item.Task,e.Item.Request,e.Item.Phase,e.Item.Model,
                        e.Item.Text,e.Item.Code,e.Item.Sources,e.Item.Usage,e.Item.Document,e.Item.References,e.Item.Step,
                        e.Item.Options,e.Item.Timing,e.Item.Skill,e.Item.Method,e.Item.Finding,
                        e.Item.Todos,e.Item.Questions,e.Item.Attachments,
                        e.Item.Generation,e.Item.Capability,e.Item.Provenance,
                        e.Item.Artifacts,e.Item.Checkpoint,e.Item.Executor,e.Item.MethodOptions,e.Item.Liupei
                    })
                };
                var data=Wire.Text(projection);
                parts.AppendLine(Wire.Text(new {sha256=Wire.Hash(Wire.Utf8.GetBytes(data)),snapshot=projection}));
            }
            catch (Exception e) when (e is DeskError or IOException or JsonException or UnauthorizedAccessException)
            {
                parts.AppendLine(Wire.Text(new {version=1,session=id,error="会话校验失败，未导出该会话"}));
            }
            if (parts.Length>32*1024*1024) throw new DeskError("LIMIT");
        }
        return parts.ToString();
    }

    public void Dispose()
    {
        if (state==JournalState.Disposed) return;
        state=JournalState.Disposed;
        writer?.Dispose();
        writer=null;
        cache.Clear();
    }
}
