using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Longe.LocalStorage;

namespace Longe.Agent;

// S-54 to S-57, R-25, T-54 to T-56. Images and text files handed over with one message, ported
// from longe-legacy 7d9f6a6 (Longe.Attachment, RequestAttachmentMaterializer). The journal keeps a
// reference only. The bytes live beside it, one owner-only file per attachment, never rewritten
// except to empty it when the user deletes the content (D-39).
internal sealed record AttachmentStamp(string Id,string Name,string Type,long Size,string Digest)
{
    [JsonIgnore] internal bool Image=>Type!=Attachments.Text;
}
/// <summary>One piece of a message. Only the reference takes part in a digest, never the bytes.</summary>
internal sealed record LineFile(AttachmentStamp Stamp,[property:JsonIgnore] byte[]? Data=null);
internal sealed record AttachInput(string Session,string Id,long Version,string Name,string Type,long Size,long Offset,string Data);
internal sealed record DetachInput(string Session,long Version,string Id);
internal sealed record AttachmentRef(string Session,string Id,long Offset=0);
internal sealed record EraseInput(string Session,string Id);

internal static class Attachments
{
    internal const string Text="text/plain";
    internal const int MaxCount=10,MaxTotal=16*1024*1024,MaxImage=3584*1024,MaxText=256*1024;
    internal const int MaxSide=8192,MaxPixels=2048*2048,Chunk=513*1024;
    // A multiple of three, so that the base64 pieces of one file can simply be joined.
    // One request, history included. Older images become names first.
    internal const int MaxImages=20;

    internal static int Limit(string type)=>type switch
    {
        "image/png" or "image/jpeg" or "image/webp"=>MaxImage, Text=>MaxText,
        _=>throw new DeskError("ATTACHMENT_TYPE")
    };

    // A leaf name for display. No path, control or direction-changing character survives.
    internal static string Leaf(string? name)
    {
        var leaf=(name ?? "").Split('/','\\')[^1];
        var kept=new StringBuilder();
        foreach (var rune in leaf.EnumerateRunes().Where(r=>!Rune.IsControl(r) &&
            Rune.GetUnicodeCategory(r) is not (System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)).Take(120))
            kept.Append(rune.ToString());
        return kept.ToString().Trim() is {Length:>0} text ? text : "附件";
    }

    internal static string Names(IEnumerable<AttachmentStamp> files)=>string.Join("、",files.Select(f=>f.Name));

    /// <summary>The type is whatever the bytes are. Names and declarations only have to agree.</summary>
    internal static void Verify(byte[] data,string type)
    {
        if (data.Length==0) throw new DeskError("ATTACHMENT_BROKEN");
        var actual=Sniff(data);
        if (type==Text)
        {
            if (actual!=null || data.AsSpan().StartsWith("%PDF-"u8) || data.Contains((byte)0)) throw new DeskError("ATTACHMENT_TYPE");
            try { _=Wire.Utf8.GetCharCount(data); }
            catch (DecoderFallbackException) { throw new DeskError("ATTACHMENT_TYPE"); }
            return;
        }
        if (actual!=type) throw new DeskError("ATTACHMENT_TYPE");
        var (width,height)=Measure(data);
        if (width>MaxSide || height>MaxSide || (long)width*height>MaxPixels) throw new DeskError("ATTACHMENT_LIMIT");
    }

    private static string? Sniff(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(PngMark)) return "image/png";
        if (data.StartsWith((ReadOnlySpan<byte>)[0xff,0xd8,0xff])) return "image/jpeg";
        if (data.Length>=12 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        return data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8) ? "image/gif" : null;
    }
    private static ReadOnlySpan<byte> PngMark=>[0x89,(byte)'P',(byte)'N',(byte)'G',13,10,26,10];

    /// <summary>
    /// Pixel size from a structurally complete container. The page has already decoded the picture;
    /// this walk only refuses what is cut short, padded with something else or mislabelled.
    /// </summary>
    internal static (int Width,int Height) Measure(byte[] data)
    {
        try
        {
            var size=Sniff(data) switch
            {
                "image/png"=>Png(data),"image/jpeg"=>Jpeg(data),"image/webp"=>Webp(data),_=>(0,0)
            };
            if (size is {Item1:>0,Item2:>0}) return size;
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException) { }
        throw new DeskError("ATTACHMENT_BROKEN");
    }

    private static (int,int) Png(ReadOnlySpan<byte> data)
    {
        (int,int) size=default;
        var pixels=false;
        for (var at=8;;)
        {
            var length=checked((int)BinaryPrimitives.ReadUInt32BigEndian(data[at..]));
            var name=data.Slice(at+4,4);
            var body=data.Slice(at+8,length);
            if (at==8)
            {
                if (!name.SequenceEqual("IHDR"u8) || length!=13) return default;
                size=(checked((int)BinaryPrimitives.ReadUInt32BigEndian(body)),checked((int)BinaryPrimitives.ReadUInt32BigEndian(body[4..])));
            }
            pixels|=name.SequenceEqual("IDAT"u8);
            at=checked(at+12+length);
            if (name.SequenceEqual("IEND"u8)) return pixels && at==data.Length ? size : default;
        }
    }

    private static (int,int) Jpeg(ReadOnlySpan<byte> data)
    {
        if (data[^2]!=0xff || data[^1]!=0xd9) return default;
        (int,int) size=default;
        for (var at=2;;)
        {
            if (data[at]!=0xff) return default;
            var kind=data[at+1];
            if (kind==0xff) { at++; continue; }
            var length=BinaryPrimitives.ReadUInt16BigEndian(data[(at+2)..]);
            if (length<2) return default;
            // Start of scan. The frame header always comes before it.
            if (kind==0xda) return size;
            if (kind is >=0xc0 and <=0xcf and not (0xc4 or 0xc8 or 0xcc))
                size=(BinaryPrimitives.ReadUInt16BigEndian(data[(at+7)..]),BinaryPrimitives.ReadUInt16BigEndian(data[(at+5)..]));
            at+=2+length;
        }
    }

    private static (int,int) Webp(ReadOnlySpan<byte> data)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[4..])+8L!=data.Length) return default;
        var body=data[20..];
        // The first chunk has to be whole, so a cut file with a patched length is still refused.
        if (20L+BinaryPrimitives.ReadUInt32LittleEndian(data[16..])>data.Length) return default;
        if (data[12..16].SequenceEqual("VP8X"u8))
            return (1+(body[4]|body[5]<<8|body[6]<<16),1+(body[7]|body[8]<<8|body[9]<<16));
        if (data[12..16].SequenceEqual("VP8L"u8))
        {
            if (body[0]!=0x2f) return default;
            var bits=BinaryPrimitives.ReadUInt32LittleEndian(body[1..]);
            return ((int)(bits&0x3fff)+1,(int)(bits>>14&0x3fff)+1);
        }
        if (!data[12..16].SequenceEqual("VP8 "u8) || !body[3..6].SequenceEqual((ReadOnlySpan<byte>)[0x9d,1,0x2a])) return default;
        return (BinaryPrimitives.ReadUInt16LittleEndian(body[6..])&0x3fff,BinaryPrimitives.ReadUInt16LittleEndian(body[8..])&0x3fff);
    }

    // Providers count pixels, not base64. 750 pixels a token follows Anthropic's published formula;
    // the floor is longe-legacy's flat estimate for one picture.
    internal static int Tokens(byte[] image)
    {
        var (width,height)=Measure(image);
        return Math.Max(1372,(int)((long)width*height/750)+1);
    }

    /// <summary>The same turn without image bytes, for a size estimate, and what the images add.</summary>
    internal static (Turn Turn,int Tokens) Outline(Turn turn)
    {
        if (!turn.Messages.Any(m=>m.Files!=null)) return (turn,0);
        var tokens=turn.Messages.SelectMany(m=>m.Files ?? []).Sum(f=>Tokens(f.Data!));
        return (turn with {Messages=turn.Messages.Select(m=>m.Files==null ? m :
            m with {Files=m.Files.Select(f=>f with {Data=[]}).ToArray()}).ToArray()},tokens);
    }

    // The label keeps names readable when several pictures arrive together.
    private static string Caption(LineFile file)=>"图片「"+file.Stamp.Name+"」";

    /// <summary>OpenAI Chat Completions. A line without images keeps its plain string content.</summary>
    internal static JsonNode ChatContent(Line line)
    {
        if (line.Files is not {Length:>0} files) return line.Content;
        var parts=new JsonArray();
        if (line.Content.Length>0) parts.Add(new JsonObject {["type"]="text",["text"]=line.Content});
        foreach (var f in files)
        {
            parts.Add(new JsonObject {["type"]="text",["text"]=Caption(f)});
            parts.Add(new JsonObject {["type"]="image_url",["image_url"]=new JsonObject
                {["url"]="data:"+f.Stamp.Type+";base64,"+Convert.ToBase64String(f.Data!)}});
        }
        return parts;
    }

    /// <summary>Anthropic Messages content blocks of one user line.</summary>
    internal static IEnumerable<JsonNode> MessageBlocks(Line line)
    {
        if (line.Files is not {Length:>0} || line.Content.Length>0)
            yield return new JsonObject {["type"]="text",["text"]=line.Content};
        foreach (var f in line.Files ?? [])
        {
            yield return new JsonObject {["type"]="text",["text"]=Caption(f)};
            yield return new JsonObject {["type"]="image",["source"]=new JsonObject
                {["type"]="base64",["media_type"]=f.Stamp.Type,["data"]=Convert.ToBase64String(f.Data!)}};
        }
    }

    /// <summary>A text file inside the user's message, fenced so that its own backticks cannot end it.</summary>
    internal static string Quote(AttachmentStamp stamp,byte[] data)
    {
        var text=Wire.Utf8.GetString(data).TrimStart('﻿');
        int run=0,longest=2;
        foreach (var c in text) longest=Math.Max(longest,run=c=='`' ? run+1 : 0);
        var fence=new string('`',longest+1);
        return "附件「"+stamp.Name+"」\n"+fence+"\n"+text+(text.EndsWith('\n') ? "" : "\n")+fence;
    }
}

public sealed partial class AgentDesk
{
    private sealed class Upload(AttachInput first,string name,DateTimeOffset updatedAt)
    {
        internal readonly string Session=first.Session,Name=name,Type=first.Type;
        internal readonly byte[] Data=new byte[first.Size];
        internal int Filled;
        internal DateTimeOffset UpdatedAt=updatedAt;
    }
    private const int MaxUploads=4;
    private static readonly TimeSpan UploadTtl=TimeSpan.FromMinutes(10);
    // Unfinished uploads stay in memory. A closed page, draft change, or TTL expiry clears them.
    private readonly Dictionary<string,Upload> uploads=new(StringComparer.Ordinal);

    private void PruneExpiredUploads()
    {
        var cutoff=Now-UploadTtl;
        foreach (var (id,entry) in uploads.ToArray())
            if (entry.UpdatedAt<=cutoff) uploads.Remove(id);
    }

    private void ClearUploadsForSession(string sessionId)
    {
        foreach (var (id,entry) in uploads.ToArray())
            if (entry.Session==sessionId) uploads.Remove(id);
    }

    private string AttachmentFile(string id)=>Path.Combine(log.DirectoryPath,"attachments",Wire.RequireId(id)+".bin");

    private static void Room(Conversation s,string type,long size)
    {
        if (size>Attachments.Limit(type) || s.DraftFiles.Length>=Attachments.MaxCount ||
            s.DraftFiles.Sum(f=>f.Size)+size>Attachments.MaxTotal) throw new DeskError("ATTACHMENT_LIMIT");
        if (size<=0) throw new DeskError("ATTACHMENT_BROKEN");
    }

    private static object DraftState(Conversation s)=>new {s.DraftVersion,s.Seq,attachments=s.DraftFiles};

    // S-54. One file arrives in order, in pieces that fit the ordinary request limit. Only the last
    // piece touches the disk: content first, then the draft record that refers to it.
    private object Attach(AttachInput input)
    {
        var s=log.Read(input.Session);
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        Wire.RequireId(input.Id);
        // A lost reply to the last piece. The attachment is already in the draft.
        if (s.DraftFiles.Any(f=>f.Id==input.Id)) return DraftState(s);
        if (input.Version!=s.DraftVersion) { uploads.Remove(input.Id); throw new DeskError("DRAFT_CHANGED"); }
        PruneExpiredUploads();
        if (input.Offset==0)
        {
            Room(s,input.Type,input.Size);
            uploads.Remove(input.Id);
            if (uploads.Count>=MaxUploads) throw new DeskError("BUSY");
            uploads[input.Id]=new(input,Attachments.Leaf(input.Name),Now);
        }
        if (!uploads.TryGetValue(input.Id,out var upload)) throw new DeskError("STALE");
        try
        {
            if (upload.Session!=s.Id || upload.Type!=input.Type || upload.Data.Length!=input.Size || upload.Filled!=input.Offset)
                throw new DeskError("BAD_INPUT");
            byte[] piece;
            try { piece=Convert.FromBase64String(input.Data); }
            catch (FormatException) { throw new DeskError("BAD_INPUT"); }
            if (piece.Length is 0 or >Attachments.Chunk || piece.Length>upload.Data.Length-upload.Filled) throw new DeskError("BAD_INPUT");
            piece.CopyTo(upload.Data,upload.Filled);
            upload.Filled+=piece.Length;
            upload.UpdatedAt=Now;
            if (upload.Filled<upload.Data.Length) return new {received=upload.Filled};
        }
        catch { uploads.Remove(input.Id); throw; }
        uploads.Remove(input.Id);
        Room(s,upload.Type,upload.Data.Length);
        Attachments.Verify(upload.Data,upload.Type);
        log.Own();
        var path=AttachmentFile(input.Id);
        if (LocalPathProbe.InspectKind(path)!=null) throw new DeskError("CONFLICT");
        OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(path)!);
        Wire.Write(path,upload.Data,true);
        try
        {
            log.Append(s,new Note("draft",s.Draft,Attachments:[..s.DraftFiles,
                new(input.Id,upload.Name,upload.Type,upload.Data.Length,Wire.Hash(upload.Data))]));
        }
        catch (Exception ex) { if (!Journal.Landed(ex)) Discard(input.Id); throw; }
        return DraftState(s);
    }

    private object Detach(DetachInput input)
    {
        var s=log.Read(input.Session);
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        if (input.Version!=s.DraftVersion) throw new DeskError("DRAFT_CHANGED");
        uploads.Remove(input.Id);
        var rest=s.DraftFiles.Where(f=>f.Id!=input.Id).ToArray();
        if (rest.Length==s.DraftFiles.Length) return DraftState(s);
        log.Append(s,new Note("draft",s.Draft,Attachments:rest.Length==0 ? null : rest));
        ClearUploadsForSession(s.Id);
        // Nothing else can refer to an attachment that was never sent.
        Discard(input.Id);
        return DraftState(s);
    }

    private void Discard(string id)
    {
        var path=AttachmentFile(id);
        try { if (LocalPathProbe.InspectKind(path)!=null) OwnerOnlyPath.DeleteFile(path,OwnerOnlyPath.CaptureFile(path,false)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* unreferenced, unreadable from any session */ }
    }

    // An attachment is never empty, so an empty file says that the user deleted the content. Forks
    // share the file, so one atomic replacement settles it for every conversation that refers to it.
    // Erasure is monotonic (once erased, never un-erased), so only confirmed erased IDs are cached.
    private readonly HashSet<string> erasedIds=new(StringComparer.Ordinal);
    private bool IsErased(string id)
    {
        if (erasedIds.Contains(id)) return true;
        var gone=new FileInfo(AttachmentFile(id)) is {Exists:true,Length:0};
        if (gone) erasedIds.Add(id);
        return gone;
    }
    private static IEnumerable<AttachmentStamp> Sent(Conversation s)=>
        s.Events.Where(e=>e.Item.Kind is "accepted" or "steerDelivered").SelectMany(e=>e.Item.Attachments ?? []);
    private string[] ErasedIn(Conversation s)=>Sent(s).Select(f=>f.Id).Where(IsErased).Distinct().ToArray();

    // S-56, D-39. The message and its reference stay. A running task may still hold the bytes, so
    // nothing is deleted until every conversation that refers to them is idle.
    private object Erase(EraseInput input)
    {
        var s=log.Read(input.Session);
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        var stamp=Sent(s).FirstOrDefault(f=>f.Id==input.Id) ?? throw new DeskError("DENIED");
        if (!IsErased(stamp.Id))
        {
            if (active.Values.Any(job=>Sent(job.Session).Any(f=>f.Id==stamp.Id) ||
                job.SteerQueue.Any(st=>st.Attachments.Any(f=>f.Id==stamp.Id))))
                throw new DeskError("BUSY");
            log.Own();
            var path=AttachmentFile(stamp.Id);
            OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(path)!);
            // Content first. A record that claims a deletion must never outrun it.
            Wire.Write(path,[]);
            erasedIds.Add(stamp.Id);
            log.Append(s,new Note("erased","已删除附件「"+stamp.Name+"」的内容",Attachments:[stamp]));
        }
        return new {s.Seq,erased=ErasedIn(s)};
    }

    // S-56. Only a conversation that refers to the attachment can show it, forks included.
    private object ReadAttachment(AttachmentRef input)
    {
        var s=log.Read(input.Session);
        var stamp=s.DraftFiles.Concat(s.Events.SelectMany(e=>e.Item.Attachments ?? []))
            .FirstOrDefault(f=>f.Id==input.Id) ?? throw new DeskError("DENIED");
        // The draft history still lists what the user has removed. The content is gone by then.
        var data=Load(stamp);
        if (input.Offset<0 || input.Offset>=data.Length) throw new DeskError("BAD_INPUT");
        var end=Math.Min(data.Length,input.Offset+Attachments.Chunk);
        return new {stamp.Type,stamp.Size,data=Convert.ToBase64String(data,(int)input.Offset,(int)(end-input.Offset)),
            next=end<data.Length ? end : (long?)null};
    }

    private byte[] Load(AttachmentStamp stamp)
    {
        if (IsErased(stamp.Id)) throw new DeskError("ERASED");
        try
        {
            var data=Wire.Read(AttachmentFile(stamp.Id),Attachments.MaxImage);
            if (data.Length==stamp.Size && Wire.Hash(data)==stamp.Digest) return data;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DeskError) { }
        throw new DeskError("ATTACHMENT");
    }

    // R-25, R-10. Called once the visible history is chosen. The newest images win; whatever no
    // longer fits, or cannot be read any more, is named instead. The message being sent is never
    // trimmed: it goes out whole or the submission is refused with the draft intact.
    private void Materialize(Job job)
    {
        var profile=job.Model.Profile;
        int images=0;
        long bytes=0,tokens=0;
        var full=false;
        for (var i=job.Messages.Count-1;i>=0;i--)
        {
            var line=job.Messages[i];
            if (line.Files is not {Length:>0} files) continue;
            var current=i==job.Messages.Count-1;
            var text=new StringBuilder(line.Content);
            void Say(string part)=>text.Append(text.Length==0 ? "" : "\n\n").Append(part);
            List<LineFile> kept=[];
            foreach (var stamp in files.Select(f=>f.Stamp))
            {
                byte[] data;
                try { data=Load(stamp); }
                catch (DeskError e) when (!current)
                {
                    Say("（附件「"+stamp.Name+(e.Code=="ERASED" ? "」的内容已由用户删除）" : "」已无法读取）"));
                    continue;
                }
                if (!stamp.Image) { Say(Attachments.Quote(stamp,data)); continue; }
                if (!profile.Images && current) throw new DeskError("NO_IMAGES");
                var cost=Attachments.Tokens(data);
                full|=!profile.Images || !current && (images+1>Attachments.MaxImages ||
                    bytes+data.Length>Attachments.MaxTotal || tokens+cost>profile.MaxInput/2);
                if (full) { Say("（较早的图片「"+stamp.Name+"」未重发，需要时请用户重新附上）"); continue; }
                images++;
                bytes+=data.Length;
                tokens+=cost;
                kept.Add(new(stamp,data));
            }
            job.Messages[i]=line with {Content=text.ToString(),Files=kept.Count==0 ? null : kept.ToArray()};
        }
    }

    // R-25, R-51, D-109 (#278). Purely constructs the candidate message list with the merged FIFO
    // steering batch materialized (UTF-8 text quoting + image bytes loaded so images always reach the
    // model wire — preventing Alma #588). Never mutates job.Messages before preflight succeeds.
    private List<Line> BuildMessagesWithSteers(Job job,IReadOnlyList<QueuedSteer> batch,long firstDeliveredSeq)
    {
        var profile=job.Model.Profile;
        var mergedText=new StringBuilder();
        var steerImages=new List<LineFile>();
        for (int i=0;i<batch.Count;i++)
        {
            var st=batch[i];
            var part=new StringBuilder();
            if (!string.IsNullOrEmpty(st.Text))
            {
                if (job.MemoryToolsEnabled && firstDeliveredSeq>0)
                    part.Append($"[sourceSeq={firstDeliveredSeq+i}]\n");
                part.Append(st.Text);
            }
            foreach (var stamp in st.Attachments)
            {
                var data=Load(stamp);
                if (!stamp.Image)
                {
                    if (part.Length>0) part.Append("\n\n");
                    part.Append(Attachments.Quote(stamp,data));
                }
                else
                {
                    if (!profile.Images) throw new DeskError("NO_IMAGES");
                    steerImages.Add(new(stamp,data));
                }
            }
            if (part.Length>0)
            {
                if (mergedText.Length>0) mergedText.Append("\n\n");
                mergedText.Append(part);
            }
        }
        var steerLine=new Line("user",mergedText.ToString(),
            Files:steerImages.Count==0 ? null : steerImages.ToArray());
        var candidate=new List<Line>(job.Messages.Count+1);
        candidate.AddRange(job.Messages);
        candidate.Add(steerLine);
        if (steerImages.Count>0)
        {
            int images=0;
            long bytes=0,tokens=0;
            foreach (var f in steerImages)
            {
                images++;
                bytes+=f.Data!.Length;
                tokens+=Attachments.Tokens(f.Data!);
            }
            if (images>Attachments.MaxImages || bytes>Attachments.MaxTotal)
                throw new DeskError("ATTACHMENT_LIMIT");
            var full=false;
            for (int i=candidate.Count-2;i>=0;i--)
            {
                var line=candidate[i];
                if (line.Files is not {Length:>0} files) continue;
                var text=new StringBuilder(line.Content);
                void Say(string p)=>text.Append(text.Length==0 ? "" : "\n\n").Append(p);
                List<LineFile> kept=[];
                foreach (var f in files)
                {
                    var cost=f.Data is {Length:>0} d ? Attachments.Tokens(d) : 0;
                    var len=f.Data?.Length ?? 0;
                    full|=images+1>Attachments.MaxImages ||
                          bytes+len>Attachments.MaxTotal ||
                          tokens+cost>profile.MaxInput/2;
                    if (full)
                    {
                        Say("（较早的图片「"+f.Stamp.Name+"」未重发，需要时请用户重新附上）");
                        continue;
                    }
                    images++;
                    bytes+=len;
                    tokens+=cost;
                    kept.Add(f);
                }
                candidate[i]=line with {Content=text.ToString(),Files=kept.Count==0 ? null : kept.ToArray()};
            }
        }
        return candidate;
    }
}
