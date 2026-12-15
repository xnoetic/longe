using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.LocalStorage;

namespace Longe.Agent;

public sealed class DeskError(string code) : Exception(code)
{
    public string Code { get; } = code;
}

// These fields are supplied by the composition root, never by an application or a model.
public sealed record DeskBinding(string Identity, string Store, long Generation, string PackageHash,
    string[] Services, string EditorVersion, Func<Action,CancellationToken,Task> AtBoundary,
    string? EffectStore=null);

internal static class Wire
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive=false, AllowDuplicateProperties=false, MaxDepth=24,
        RespectRequiredConstructorParameters=true, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        NumberHandling=JsonNumberHandling.Strict, DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull,
        Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters={new JsonStringEnumConverter(JsonNamingPolicy.CamelCase,false)}
    };
    internal static readonly UTF8Encoding Utf8 = new(false,true);
    internal static string Text(object item) => JsonSerializer.Serialize(item,Json);
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string Digest(object item) => Hash(JsonSerializer.SerializeToUtf8Bytes(item,Json));
    internal static string Id() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    internal static bool ValidId(string? v) => v is { Length:32 } && v.All(char.IsAsciiHexDigitLower);
    internal static string RequireId(string? v) => ValidId(v) ? v! : throw new DeskError("BAD_INPUT");
    internal static T Input<T>(this JsonElement value) where T:class
    {
        try { return value.Deserialize<T>(Json) ?? throw new DeskError("BAD_INPUT"); }
        catch (JsonException) { throw new DeskError("BAD_INPUT"); }
    }
    internal static string Plain(string? text, int max, bool empty=false)
    {
        if (text == null || text.Length>max || (!empty && string.IsNullOrWhiteSpace(text)) || text.Contains('\0'))
            throw new DeskError("BAD_INPUT");
        _ = Utf8.GetByteCount(text);
        return text;
    }

    // System-owned aliases on macOS are normalized once. Do not resolve a user-selected symlink.
    internal static string Absolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.Split('/').Any(p=>p is "." or "..") || path.Any(char.IsControl))
            throw new DeskError("BAD_PATH");
        if (OperatingSystem.IsMacOS() && (path.StartsWith("/var/",StringComparison.Ordinal) ||
            path.StartsWith("/tmp/",StringComparison.Ordinal))) path="/private"+path;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    internal static void Write(string path, byte[] bytes, bool newOnly=false) =>
        AtomicFile.WriteAsync(path,(s,ct)=>s.WriteAsync(bytes,ct),
            AtomicFilePermissions.OwnerOnly,newOnly ? AtomicFileTargetExpectation.Missing :
            AtomicFileTargetExpectation.Any).AsTask().GetAwaiter().GetResult();

    internal static byte[] Read(string path, int max)
    {
        var identity=OwnerOnlyPath.CaptureFile(path,false);
        using var input=RegularFileReader.OpenRead(path);
        OwnerOnlyPath.ValidateFile(input,identity,false);
        if (input.Length>max) throw new DeskError("LIMIT");
        byte[] contents=new byte[(int)input.Length];
        input.ReadExactly(contents);
        if (input.ReadByte()!=-1) throw new DeskError("CHANGED");
        OwnerOnlyPath.ValidateFile(input,identity,false);
        return contents;
    }
}

internal sealed record SourceStamp(string Id, string Name, string Digest, bool Instruction, bool Truncated);
internal sealed record DocumentFact(string Id, string Target, string TargetKey, string Before,
    string After, string Binding, string Format, OperationState State);
internal sealed record Usage(int Input, int Output, int Reasoning=0, decimal? Allowance=null,
    int CacheRead=0,int Write5m=0,int Write1h=0,decimal? ListCost=null,string? BillingSource=null);
// S-10, S-17. Only the public, locally constructed part of a request is retained.
// In particular no tool payload, document body, credential or model-private field.
internal sealed record RequestInfo(Stage Stage, string Label, string Destination, bool External,
    string Instruction, string[] Tools, int Capacity, int Reserve, int MaxInput,
    int EstimatedInput, int MessageCount, string? TargetId=null);
internal sealed record RequestTime(long ElapsedMs, long? FirstTextMs=null);
internal sealed record Branch(string Parent,long Through,long RedactedThrough,string Title);
internal sealed record ProjectRelation(string Parent,string Child,int Distance);
internal sealed record Note(string Kind, string Text="", string? Task=null, JobState? Phase=null,
    string? Request=null, string? Fingerprint=null, string? Model=null, string? Workspace=null,
    string? Code=null, DocumentFact? Document=null, string? Step=null, Usage? Usage=null,
    SourceStamp[]? Sources=null, long[]? References=null, long? DraftVersion=null, string? Project=null,
    RequestInfo? Options=null, RequestTime? Timing=null, Branch? Origin=null, ProjectRelation[]? Links=null,
    SkillStamp? Skill=null, MethodStamp? Method=null, MethodFact? Finding=null,
    TodoItem[]? Todos=null, AskItem[]? Questions=null, string? Effort=null);
internal sealed record Entry(long Seq, DateTimeOffset Time, Note Item);

// Memory is only a projection. Monotonic sequence, workspace binding and hash chain belong to disk.
internal sealed class Conversation(string id)
{
    internal string Id { get; } = Wire.RequireId(id);
    internal string Head { get; set; } = "";
    internal List<Entry> Events { get; } = [];
    internal long Seq => Events.Count;
    internal string Title { get; private set; } = "新会话";
    internal string Workspace { get; private set; } = "";
    internal string Model { get; private set; } = "";
    /// <summary>Chosen with the model: a level, empty to follow the model, null in older records.</summary>
    internal string? Effort { get; private set; }
    internal string? Project { get; private set; }
    internal bool Tutorial { get; private set; }
    internal Branch? Origin { get; private set; }
    internal bool Pinned { get; private set; }
    internal bool Unread { get; private set; }
    internal bool Archived { get; private set; }
    // R-22, D-36. The owner's choice for this conversation. A branch keeps it.
    internal AccessMode Mode { get; private set; }=AccessMode.Full;
    internal bool Named { get; private set; }
    internal bool HasTurns=>Task!=null || Origin!=null;
    internal IEnumerable<Entry> OwnEvents=>Events.Skip((int)(Origin?.Through ?? 0));
    // R-12, D-33. Nothing was sent here yet. It is the composer's place, not history to list.
    // An archived or damaged record stays reachable, so no text is ever lost without a trace.
    internal bool Blank=>!HasTurns && !Archived && !ReadOnly;
    internal static bool Ended(Entry e)=>e.Item.Phase is JobState.Completed or JobState.Declined
        or JobState.Stopped or JobState.Interrupted or JobState.Failed;
    internal string ListTitle => !Named && Title=="新会话" && !string.IsNullOrWhiteSpace(Draft)
        ? string.Concat(Draft.Trim().Split('\n')[0].EnumerateRunes().Take(34)) : Title;
    internal string Draft { get; private set; } = "";
    internal long DraftVersion { get; private set; }
    internal string? Task { get; private set; }
    internal JobState? Phase { get; private set; }
    internal DocumentFact? Document { get; private set; }
    internal bool Busy => Phase is JobState.Accepted or JobState.Running or JobState.Waiting or JobState.Stopping;
    internal bool Torn { get; set; }
    internal bool Broken { get; set; }
    internal bool ReadOnly => Torn || Broken;
    internal readonly Dictionary<string,Note> Requests=new(StringComparer.Ordinal);

    internal void Apply(Entry frame, string hash)
    {
        var note=frame.Item;
        if (note == null || frame.Seq!=Seq+1 || string.IsNullOrWhiteSpace(note.Kind) ||
            (frame.Seq==1)!=(note.Kind=="created")) throw new DeskError("HISTORY_BROKEN");
        if (note.Kind=="access") Mode=note.Code switch
        {
            "read"=>AccessMode.Read, "ask"=>AccessMode.Ask, "full"=>AccessMode.Full,
            _=>throw new DeskError("HISTORY_BROKEN")
        };
        // D-27. Older records used the local script implicitly. No new conversation does.
        if (note.Kind=="created")
        {
            Model=note.Model ?? "practice";
            Tutorial=Model=="practice";
            Origin=note.Origin;
            if (Origin!=null)
            {
                if (Origin.Through is <2 or >int.MaxValue || !Wire.ValidId(Origin.Parent) || Origin.Parent==Id ||
                    Origin.RedactedThrough<0 || Origin.RedactedThrough>Origin.Through) throw new DeskError("HISTORY_BROKEN");
                Title=Origin.Title;
                Named=true;
            }
        }
        else if (frame.Seq<=Origin?.Through)
        {
            // S-1, S-17. An inherited prefix is evidence, never a request, grant, effect or live draft.
            if (frame.Seq==Origin.Through && !Ended(frame)) throw new DeskError("HISTORY_BROKEN");
            Events.Add(frame);
            Head=hash;
            return;
        }
        switch (note.Kind)
        {
            case "rename": Title=note.Text; Named=true; break;
            case "pin": Pinned=true; break;
            case "unpin": Pinned=false; break;
            case "unread": Unread=true; break;
            case "read": Unread=false; break;
            case "archive": Archived=true; break;
            case "restore": Archived=false; break;
        }
        if (note.Workspace != null)
        {
            if (Workspace.Length!=0 && Workspace!=note.Workspace) throw new DeskError("WORKSPACE");
            Workspace=note.Workspace;
            Project=note.Project ?? Project;
        }
        if (note.Kind=="route")
        {
            Model=note.Model ?? throw new DeskError("HISTORY_BROKEN");
            Effort=note.Effort;
        }
        if (note.Kind=="draft" || note.Kind=="accepted" && note.DraftVersion==DraftVersion && Draft==note.Text)
        {
            Draft=note.Kind=="draft" ? note.Text : "";
            DraftVersion=frame.Seq;
        }
        if (note.Kind is "accepted" or "voided")
        {
            if (!Wire.ValidId(note.Request) || !Requests.TryAdd(note.Request!,note))
                throw new DeskError("HISTORY_BROKEN");
            if (note.Kind=="accepted")
            {
                if (!Named && Title=="新会话")
                    Title=string.Concat(note.Text.Trim().Split('\n')[0].EnumerateRunes().Take(34));
                Task=note.Task;
                Document=null;
            }
        }
        if (note.Phase!=null)
        {
            if (Task==null || note.Task!=Task) throw new DeskError("HISTORY_BROKEN");
            Phase=note.Phase;
        }
        if (note.Document!=null && note.Task==Task) Document=note.Document;
        Events.Add(frame);
        Head=hash;
    }

    internal DocumentFact? RecoveredDocument()
    {
        if (Document is not { } fact) return null;
        var next=Decisions.Step(fact.State,OperationCommand.Recover,false);
        return next==null ? fact : fact with { State=next.Value };
    }
}
