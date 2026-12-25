using System.Text;
using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

internal sealed record DocumentBytes(byte[] Data,string Original,string Proposed,string Format)
{
    private static (string Text,string Ending,bool Bom) Inspect(byte[] bytes)
    {
        if (bytes.Length>256*1024) throw new DeskError("LIMIT");
        var bom=bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        string text;
        try { text=Wire.Utf8.GetString(bytes.AsSpan(bom ? Encoding.UTF8.Preamble.Length : 0)); }
        catch (DecoderFallbackException) { throw new DeskError("NOT_TEXT"); }
        if (text.StartsWith('\ufeff') || text.Any(c=>char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw new DeskError("NOT_TEXT");
        var stripped=text.Replace("\r\n","",StringComparison.Ordinal);
        if (stripped.Contains('\r') || stripped.Length!=text.Length && stripped.Contains('\n'))
            throw new DeskError("MIXED_LINES");
        return (text,text.Contains('\r') ? "\r\n" : "\n",bom);
    }

    internal static DocumentBytes Prepare(byte[]? original,string candidate)
    {
        Wire.Plain(candidate,128*1024);
        var proposed=Inspect(Wire.Utf8.GetBytes(candidate));
        var before=original==null ? proposed : Inspect(original);
        var text=proposed.Text.Replace("\r\n","\n",StringComparison.Ordinal);
        if (original!=null)
        {
            if (before.Text.EndsWith('\n') && !text.EndsWith('\n')) text+="\n";
            if (!before.Text.EndsWith('\n')) text=text.TrimEnd('\n');
        }
        if (before.Ending=="\r\n") text=text.Replace("\n","\r\n",StringComparison.Ordinal);
        var data=Wire.Utf8.GetBytes((before.Bom ? "\ufeff" : "")+text);
        if (data.Length>256*1024) throw new DeskError("LIMIT");
        if (original!=null && data.AsSpan().SequenceEqual(original)) throw new DeskError("UNCHANGED");
        var format=(before.Bom ? "UTF-8 BOM" : "UTF-8")+" · "+(before.Ending=="\n" ? "LF" : "CRLF")+
            (text.EndsWith('\n') ? " · 末尾换行" : " · 末尾无换行");
        return new(data,original==null ? "" : before.Text,text,format);
    }
}

internal sealed record Proposal(ProjectFile File,DocumentBytes Bytes,DocumentFact Fact,DateTimeOffset Until)
{
    internal static Proposal Review(DeskBinding app,Conversation session,AccessGrant grant,string target,
        string text,DateTimeOffset now)
    {
        if (grant.Target is not { } file || target!=grant.TargetId || !app.Services.Contains("documents@1") ||
            app.EditorVersion.Length==0 || session.Workspace!=grant.Workspace) throw new DeskError("DENIED");
        grant.Check();
        file.Check();
        var bytes=DocumentBytes.Prepare(file.Exists ? file.Bytes : null,text);
        var id=Wire.Id();
        var until=now.AddMinutes(10);
        var digest=Wire.Hash(bytes.Data);
        var binding=Stamp(app,session,grant,id,file,digest,until);
        var fact=new DocumentFact(id,file.Name,file.Key,file.Digest,digest,binding,bytes.Format,OperationState.Review);
        return new(file,bytes,fact,until);
    }

    private static string Stamp(DeskBinding app,Conversation s,AccessGrant grant,string operation,
        ProjectFile file,string digest,DateTimeOffset until)=>Wire.Digest(new ProposalStampPayload(
        "local-owner",app.Identity,app.Generation,app.PackageHash,app.EditorVersion,s.Workspace,
        grant.Revision,s.Id,s.Task,operation,grant.TargetId,file.Name,file.RootIdentity,file.Parent,
        file.Version,file.Digest,digest,until));

    internal void Verify(DeskBinding app,Conversation session,AccessGrant grant,DateTimeOffset now)
    {
        if (now>=Until || session.Document?.Id!=Fact.Id || grant.Target?.Version!=File.Version ||
            Stamp(app,session,grant,Fact.Id,File,Wire.Hash(Bytes.Data),Until)!=Fact.Binding)
            throw new DeskError("STALE");
        grant.Check();
        File.Check();
    }
}

// Persist uncertainty before entering the filesystem. A receipt can resolve a lost reply,
// identical file contents cannot. Different sessions share the exclusion record for the target.
internal sealed class DocumentService(string store,string identity,TimeProvider time)
{
    internal sealed record Reservation(int Format,string Owner,string Operation,string Binding,string Target);
    internal sealed record Proof(Reservation Claim,string Before,string After,string PublishedIdentity,DateTimeOffset At);
    internal sealed record SealedProof(Proof Proof,string Digest);
    private readonly string root=Wire.Absolute(store);
    internal Action<string>? Fault { get; init; }

    private string Pending(DocumentFact f)=>Path.Combine(root,f.TargetKey+".pending");
    private string Receipt(DocumentFact f)=>Path.Combine(root,f.Id+".proof");
    private Reservation Claim(DocumentFact f)=>new(1,identity,f.Id,f.Binding,f.TargetKey);
    private static bool Valid(DocumentFact f)=>Wire.ValidId(f.Id) && f.TargetKey.Length==64 &&
        f.TargetKey.All(char.IsAsciiHexDigitLower);

    internal void Available(DocumentFact fact)
    {
        if (!Valid(fact)) throw new DeskError("BAD_INPUT");
        if (LocalPathProbe.InspectKind(root)==null) return;
        OwnerOnlyPath.ValidateDirectory(root,false);
        var path=Pending(fact);
        var kind=LocalPathProbe.InspectKind(path);
        if (kind==null) return;
        if (kind!=LocalPathEntryKind.RegularFile) throw new DeskError("RESULT_UNKNOWN");
        var held=OwnerOnlyPath.CaptureFile(path,false);
        if (!Finished(path,fact.TargetKey)) throw new DeskError("RESULT_UNKNOWN");
        OwnerOnlyPath.DeleteFileStrict(path,held);
    }

    // R-7, D-25. A claim stops freezing its target only when its own operation left a valid
    // publish receipt. Matching contents, elapsed time, a restart or a new id never release it.
    private bool Finished(string path,string target)
    {
        try
        {
            var claim=JsonSerializer.Deserialize(Wire.Read(path,4096),AgentJsonContext.Strict.Reservation);
            if (claim is not {Format:1} || claim.Owner!=identity || claim.Target!=target ||
                !Wire.ValidId(claim.Operation)) return false;
            var receipt=Path.Combine(root,claim.Operation+".proof");
            if (LocalPathProbe.InspectKind(receipt)!=LocalPathEntryKind.RegularFile) return false;
            var data=JsonSerializer.Deserialize(Wire.Read(receipt,8192),AgentJsonContext.Strict.SealedProof);
            return data?.Proof?.Claim==claim && data.Proof.PublishedIdentity is {Length:64} &&
                Wire.Digest(data.Proof)==data.Digest;
        }
        catch (Exception e) when (e is JsonException or DeskError) { return false; }
    }

    private void ClaimOnce(DocumentFact fact)
    {
        OwnerOnlyPath.EnsureDirectory(root);
        Available(fact);
        try { Wire.Write(Pending(fact),JsonSerializer.SerializeToUtf8Bytes(Claim(fact),AgentJsonContext.Strict.Reservation),true); }
        catch (AtomicFileExpectationException) { throw new DeskError("RESULT_UNKNOWN"); }
    }

    private void Release(DocumentFact fact)
    {
        if (!Valid(fact)) throw new DeskError("BAD_INPUT");
        var path=Pending(fact);
        if (LocalPathProbe.InspectKind(path)==null) return;
        var original=OwnerOnlyPath.CaptureFile(path,false);
        if (JsonSerializer.Deserialize(Wire.Read(path,4096),AgentJsonContext.Strict.Reservation)!=Claim(fact)) return;
        OwnerOnlyPath.DeleteFileStrict(path,original);
    }

    internal bool Proven(DocumentFact fact)
    {
        if (!Valid(fact) || LocalPathProbe.InspectKind(Receipt(fact))!=LocalPathEntryKind.RegularFile) return false;
        var data=JsonSerializer.Deserialize(Wire.Read(Receipt(fact),8192),AgentJsonContext.Strict.SealedProof);
        return data?.Proof?.Claim==Claim(fact) && data.Proof.After==fact.After && data.Proof.Before==fact.Before &&
            data.Proof.PublishedIdentity.Length==64 && Wire.Digest(data.Proof)==data.Digest;
    }

    // Called only on an explicit recovery action, never from a history query.
    internal void Reconcile(Journal log,Conversation session)
    {
        foreach (var record in session.OwnEvents.Where(e=>e.Item.Document!=null)
            .GroupBy(e=>e.Item.Document!.Id).Select(g=>g.Last().Item).ToArray())
        {
            var fact=record.Document!;
            if (fact.State==OperationState.Unknown && Proven(fact))
            {
                var published=Change(fact,OperationCommand.ProvePublished);
                log.Append(session,new Note("receipt","已核对发布回执。",record.Task,Document:published));
                Release(fact);
            }
            else if (fact.State is OperationState.Published or OperationState.NotExecuted) Release(fact);
        }
    }

    internal static DocumentFact Change(DocumentFact fact,OperationCommand command) =>
        fact with { State=Decisions.Step(fact.State,command,true) ?? throw new DeskError("STALE") };

    // Called while holding this application's generation gate and its authority lock. No
    // user thinking, model I/O or unconstrained callback takes place in this critical section.
    internal DocumentFact Commit(DeskBinding app,Journal log,Conversation session,AccessGrant grant,Proposal proposal)
    {
        if (session.Document is not {State:OperationState.Review} fact || fact!=proposal.Fact)
            throw new DeskError("STALE");
        void Move(OperationCommand command,string kind)
        {
            var next=Change(fact,command);
            log.Append(session,new Note(kind,Task:session.Task,Document:next));
            fact=next;
        }
        var capture=new AtomicFilePublicationCapture();
        bool reserved=false;
        try
        {
            proposal.Verify(app,session,grant,time.GetUtcNow());
            Move(OperationCommand.Approve,"approved");
            Move(OperationCommand.Prepare,"intent");
            ClaimOnce(fact);
            reserved=true;
            Fault?.Invoke("reserved");
            proposal.Verify(app,session,grant,time.GetUtcNow());
            var file=proposal.File;
            var expectation=file.Entry==null ? AtomicFileTargetExpectation.Missing :
                AtomicFileTargetExpectation.Existing(file.Entry,path=>
                    File.GetLastWriteTimeUtc(path).Ticks==file.Modified &&
                    Wire.Hash(Wire.Read(path,256*1024))==file.Digest);
            Move(OperationCommand.Dispatch,"issuing");
            Fault?.Invoke("issuing");
            proposal.Verify(app,session,grant,time.GetUtcNow());
            AtomicFile.WriteAsync(file.Path,(s,ct)=>
            {
                if (LocalPathProbe.Inspect(Path.GetDirectoryName(file.Path)!).Identity!=file.Parent ||
                    LocalPathProbe.Inspect(file.Root).Identity!=file.RootIdentity) throw new DeskError("CHANGED");
                return s.WriteAsync(proposal.Bytes.Data,ct);
            },AtomicFilePermissions.PreserveExisting,expectation,capture).AsTask().GetAwaiter().GetResult();
            Fault?.Invoke("published");
            if (capture.Receipt==null || Wire.Hash(Wire.Read(file.Path,256*1024))!=fact.After)
                throw new DeskError("RESULT_UNKNOWN");
            OwnerOnlyPath.ValidateFile(file.Path,capture.Receipt.Identity,false);
            var proof=new Proof(Claim(fact),fact.Before,fact.After,
                OwnerOnlyPath.DescribeIdentity(capture.Receipt.Identity),time.GetUtcNow());
            Wire.Write(Receipt(fact),JsonSerializer.SerializeToUtf8Bytes(new SealedProof(proof,Wire.Digest(proof)),AgentJsonContext.Strict.SealedProof),true);
            Fault?.Invoke("receipt");
            Move(OperationCommand.ProvePublished,"receipt");
            Release(fact);
            return fact;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var full=app.Space.Report(ex,"publication");
            if (session.Broken) throw;
            if (fact.State==OperationState.Published) return fact;
            if (fact.State==OperationState.Issuing)
            {
                if (capture.PublicationStarted && ex is not AtomicFileExpectationException)
                {
                    Move(OperationCommand.Lost,"unknown");
                    throw new DeskError("RESULT_UNKNOWN");
                }
                Move(OperationCommand.ProveAbsent,"notExecuted");
            }
            // A prepared operation that is withdrawn ends as not executed. Label it as such.
            else Move(OperationCommand.Revoke,fact.State==OperationState.Prepared ? "notExecuted" : "expired");
            if (reserved) Release(fact);
            if (ex is DeskError) throw;
            throw new DeskError(full ? "STORAGE_PAUSED" : "CHANGED");
        }
    }
}
