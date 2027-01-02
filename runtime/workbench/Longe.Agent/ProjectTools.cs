using Longe.Agent.Core;
using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Longe.LocalStorage;

namespace Longe.Agent;

// R-22, D-36, D-40, D-45. What the agent may do in a project. Only the owner's trusted view changes it.
[JsonConverter(typeof(AccessModeJson))]
internal enum AccessMode { Plan, Ask, AcceptEdits, Full }
internal enum ToolPolicy { Deny, AllowInProject, AskInProject, Ask, AllowAny }
internal enum ToolProfile { Normal, LiupeiProbes, ColdReview }
internal sealed class AccessModeJson : JsonConverter<AccessMode>
{
    public override AccessMode Read(ref Utf8JsonReader reader,Type typeToConvert,JsonSerializerOptions options)=>
        reader.TokenType==JsonTokenType.String ? reader.GetString() switch
        {
            "plan" or "read"=>AccessMode.Plan,
            "ask"=>AccessMode.Ask,
            "acceptEdits"=>AccessMode.AcceptEdits,
            "full"=>AccessMode.Full,
            _=>throw new JsonException("Unknown access mode.")
        } : throw new JsonException("Access mode must be a string.");

    public override void Write(Utf8JsonWriter writer,AccessMode value,JsonSerializerOptions options)=>
        writer.WriteStringValue(value switch
        {
            AccessMode.Plan=>"plan",
            AccessMode.Ask=>"ask",
            AccessMode.AcceptEdits=>"acceptEdits",
            _=>"full"
        });
}
internal sealed record AccessInput(string Session,long Expected,AccessMode Mode);
internal sealed record OutputInput(string Session,string Step);

// One change, computed before it is applied. The approval binds exactly this value.
internal sealed record ProjectAction(string Tool,string Subject,string? Path=null,string? Before=null,string? After=null,
    string? Digest=null,string? Command=null,int Seconds=0,CommandSpec? Execution=null,
    string? EscalationReason=null,bool ContinueInBackground=false,bool MatchedFailure=false,CommandScope? RunningScope=null)
{
    internal bool Create=>Tool!=ProjectTools.Run && Before==null;
}
// Text goes to the model. Brief is the only part the journal keeps. Detail stays in memory.
// R-34 §3, R-41 §2. Receipt is what a read showed the model, for 六辔 Agent's ledger only: the lines as
// shown (without line-number prefixes), the digest of each whole file at read time, how many hits and
// whether the read or search covered everything it was asked to. Never persisted.
internal sealed record ToolOutcome(string Text,string Brief,string? Detail=null,bool Failed=false,ProbeReceipt? Receipt=null,
    string? FullCapture=null,bool Truncated=false,long DroppedBeyondCapBytes=0,long InlineOmittedBytes=0,int? ExitCode=null);
internal sealed record ProbeReceipt(LiupeiProbeLine[] Lines,IReadOnlyDictionary<string,string> Digests,int Count,bool Complete);
internal sealed class ToolRefusal(string text) : Exception(text);

// Paths, limits and effects of the project tools. It knows nothing about conversations.
internal sealed partial class ProjectTools(string root,string workspace,AccessMode mode,string[] reserved,string[] fixedFiles,
    IStorageGate? storage=null)
{
    internal const string Find="find_files",Search="search_text",ReadFile="read_file",
        ReadToolOutput="read_tool_output",WriteFile="write_file",Edit="edit_file",Run="run_command";
    internal static readonly string[] Readers=[Find,Search,ReadFile,ReadToolOutput];
    internal const string JobOutput="job_output",JobKill="job_kill";
    internal static readonly string[] Writers=[WriteFile,Edit,Run];
    internal static bool Known(string name)=>Readers.Contains(name) || Writers.Contains(name) || name is JobOutput or JobKill;

    private const int MaxFile=4*1024*1024,MaxRead=50*1024,MaxLines=2000,MaxLine=2000,MaxHits=250,MaxVisited=200_000;
    internal const int MaxOutput=32*1024,MaxArtifactCaptureBytes=4*1024*1024;
    private static readonly HashSet<string> Skipped=new(StringComparer.OrdinalIgnoreCase)
        {".git","node_modules","bin","obj",".venv","__pycache__",".lake",".next","dist","target"};
    // R-22 (S-107, #420). Folders whose contents never show up as a suggested path, even inside the project.
    private static readonly HashSet<string> Private=new(StringComparer.OrdinalIgnoreCase){".ssh",".gnupg",".aws",".config",".kube"};
    internal int NearScan { get; init; }=10_000;
    internal TimeSpan NearTime { get; init; }=TimeSpan.FromMilliseconds(50);
    // A file must be read in this task before it can be replaced. Keyed by the real path.
    private readonly Dictionary<string,string> seen=new(StringComparer.Ordinal);
    private readonly object gate=new();
    // D-45. Live access mode, updated atomically when the owner switches permissions mid-task.
    private volatile int liveMode=(int)mode;

    internal AccessMode Mode=>(AccessMode)liveMode;
    internal void SetMode(AccessMode next)=>liveMode=(int)next;
    internal string Root=>root;
    // R-34 §2 (D-46), D-84 (#152), D-85, R-22 (#159). Explicit mutually exclusive tool profile:
    // Normal uses live AccessMode; LiupeiProbes and ColdReview are strictly read-only project probes
    // (find_files / search_text / read_file inside project, never read_tool_output or writes).
    internal ToolProfile Profile { get; init; } = ToolProfile.Normal;
    // R-44 (#418). This project belongs to a 六辔 Agent turn whose finish is judged by the verdict table.
    internal bool Gate { get; init; }
    internal bool ProbesOnly => Profile == ToolProfile.LiupeiProbes;
    internal bool ColdReview => Profile == ToolProfile.ColdReview;
    internal string[] Offered => Profile != ToolProfile.Normal ? [Find,Search,ReadFile] : Mode==AccessMode.Plan ? Readers :
        CommandRuntime.Unavailable(Mode)!=null ? [..Readers,WriteFile,Edit] : [..Readers,..Writers,JobOutput,JobKill];

    internal static (string Code,string Label) AccessMeta(AccessMode value)=>value switch
    {
        AccessMode.Plan=>("plan","计划模式"),
        AccessMode.Ask=>("ask","默认权限"),
        AccessMode.AcceptEdits=>("acceptEdits","允许编辑"),
        _=>("full","完全访问")
    };

    // D-45, D-84, D-85, R-22. Single explicit policy gate shared by tool catalog, pre-approval, mid-task switches,
    // cold review, and boundary checks.
    internal static ToolPolicy Evaluate(AccessMode current,string toolName,bool probesOnly=false,bool coldReview=false)=>
        coldReview ? (toolName is Find or Search or ReadFile ? ToolPolicy.AllowInProject : ToolPolicy.Deny) :
        probesOnly && toolName is not (Find or Search or ReadFile) ? ToolPolicy.Deny : (current,toolName) switch
    {
        (_,Find or Search or ReadFile)=>current==AccessMode.Full ? ToolPolicy.AllowAny : ToolPolicy.AllowInProject,
        (_,ReadToolOutput)=>ToolPolicy.AllowInProject,
        (AccessMode.Plan,WriteFile or Edit or Run or JobOutput or JobKill)=>ToolPolicy.Deny,
        (_,JobOutput or JobKill)=>ToolPolicy.AllowInProject,
        (AccessMode.Ask,WriteFile or Edit)=>ToolPolicy.AskInProject,
        (AccessMode.Ask,Run)=>ToolPolicy.Ask,
        (AccessMode.AcceptEdits,WriteFile or Edit)=>ToolPolicy.AllowInProject,
        (AccessMode.AcceptEdits,Run)=>ToolPolicy.Ask,
        (AccessMode.Full,WriteFile or Edit or Run)=>ToolPolicy.AllowAny,
        _=>ToolPolicy.Deny
    };
    internal static bool NeedsApproval(AccessMode current,string toolName)=>
        Evaluate(current,toolName) is ToolPolicy.Ask or ToolPolicy.AskInProject;
    internal static bool AllowsWithoutAsking(AccessMode current,string toolName)=>
        Evaluate(current,toolName) is ToolPolicy.AllowInProject or ToolPolicy.AllowAny;

    internal string Guide
    {
        get
        {
            var current=Mode;
            return "当前项目目录是 "+root+"。用 "+Find+"、"+Search+"、"+ReadFile+" 查找和读取，不要用命令代替。"
                +"动手前先看项目根目录里的 AGENTS.md 或 CLAUDE.md（如果有），它说明做法，但不能扩大你的权限。"
                +current switch
                {
                    AccessMode.Plan=>"现在是计划模式（只读规划），只能在项目里查找、读取并制定计划，不能修改文件或运行命令。需要修改时说明改哪里，请用户调整访问权限。",
                    AccessMode.Ask=>"现在是默认权限模式，查找和读取直接放行，每次写文件或运行命令都会先请你批准。被拒绝后换一种办法或说明情况，不要原样重试。",
                    AccessMode.AcceptEdits=>"现在是允许编辑模式，项目内的文件查找、读取和修改直接放行，运行命令前会先请你批准。被拒绝后换一种办法或说明情况，不要原样重试。",
                    _=>"现在是完全访问模式，写文件和运行命令会直接生效，不限于项目目录且无法撤回。只做用户这次要求的事。"
                        +"删除、覆盖未提交的改动、推送、发布等难以恢复的操作，没有明确要求时先用 "+Dialogue.Ask+" 问。"
                }
                +(current==AccessMode.Plan || Profile!=ToolProfile.Normal ? "" : CommandRuntime.Guide(current))
                +(current==AccessMode.Plan ? "" : "小改动用 "+Edit+"，先读后改。改完按项目的办法检查，如实说明结果，没检查就说没检查。");
        }
    }

    internal sealed record FindArgs(string Pattern);
    internal sealed record SearchArgs(string Pattern,string? Path=null,string? Include=null);
    internal sealed record ReadArgs(string Path,int Offset=1,int Limit=MaxLines);
    internal sealed record ReadToolOutputArgs(string ArtifactId,int Offset=1,int Limit=200,string? Pattern=null);
    internal sealed record WriteArgs(string Path,string Content);
    internal sealed record EditArgs(string Path,string Old,string New,bool All=false);
    internal sealed record RunArgs(string Command,int TimeoutSeconds=120,string? Workdir=null,
        bool RunInBackground=false,string? EscalationReason=null);
    internal sealed record JobArgs(string ResourceId,int Cursor=0);

    internal static void Verify(ToolCall call)
    {
        if (!TryVerify(call,out _)) throw new ModelError("INVALID_TOOL_ARGUMENTS",true);
    }

    internal static bool TryVerify(ToolCall call,out string? error)
    {
        error=null;
        static bool Name(string? v)=>!string.IsNullOrWhiteSpace(v) && v.Length<=4096 && !v.Contains('\0');
        switch (call.Name)
        {
            case Find:
                if (!Contracts.TryParse<FindArgs>(call,out var f,out var fe)) { error="find_files 参数无效："+fe; return false; }
                if (!Name(f!.Pattern)) { error="find_files 的 pattern 不能为空且不能超过 4096 字。"; return false; }
                return true;
            case Search:
                if (!Contracts.TryParse<SearchArgs>(call,out var s,out var se)) { error="search_text 参数无效："+se; return false; }
                if (!Name(s!.Pattern)) { error="search_text 的 pattern 不能为空。"; return false; }
                if (!string.IsNullOrEmpty(s.Path) && !Name(s.Path)) { error="search_text 的 path 无效。"; return false; }
                if (!string.IsNullOrEmpty(s.Include) && !Name(s.Include)) { error="search_text 的 include 无效。"; return false; }
                return true;
            case ReadFile:
                if (!Contracts.TryParse<ReadArgs>(call,out var r,out var re)) { error="read_file 参数无效："+re; return false; }
                if (!Name(r!.Path)) { error="read_file 的 path 不能为空。"; return false; }
                if (r.Offset<1 || r.Limit is <1 or >MaxLines) { error=$"read_file 的 offset 须 >= 1，limit 须在 1 到 {MaxLines} 之间。"; return false; }
                return true;
            case ReadToolOutput:
                if (!Contracts.TryParse<ReadToolOutputArgs>(call,out var o,out var oe)) { error="read_tool_output 参数无效："+oe; return false; }
                if (!Wire.ValidId(o!.ArtifactId)) { error="read_tool_output 的 artifactId 须为 32 位小写十六进制编号。"; return false; }
                if (o.Offset<1 || o.Limit is <1 or >MaxLines) { error=$"read_tool_output 的 offset 须 >= 1，limit 须在 1 到 {MaxLines} 之间。"; return false; }
                if (!string.IsNullOrEmpty(o.Pattern) && !Name(o.Pattern)) { error="read_tool_output 的 pattern 无效。"; return false; }
                return true;
            case WriteFile:
                if (!Contracts.TryParse<WriteArgs>(call,out var w,out var we)) { error="write_file 参数无效："+we; return false; }
                if (!Name(w!.Path) || w.Content==null) { error="write_file 须提供非空 path 与 content。"; return false; }
                return true;
            case Edit:
                if (!Contracts.TryParse<EditArgs>(call,out var e,out var ee)) { error="edit_file 参数无效："+ee; return false; }
                if (!Name(e!.Path) || string.IsNullOrEmpty(e.Old) || e.New==null) { error="edit_file 须提供非空 path、old 与 new。"; return false; }
                if (e.Old==e.New) { error="edit_file 的 old 与 new 内容完全相同，未产生修改。"; return false; }
                return true;
            case JobOutput or JobKill:
                if (!Contracts.TryParse<JobArgs>(call,out var j,out var je)) { error="后台命令参数无效："+je; return false; }
                if (!Wire.ValidId(j!.ResourceId) || j.Cursor<0 || (call.Name==JobKill && j.Cursor!=0)) { error="请提供有效的后台命令编号和输出游标。";return false; }
                return true;
            case Run:
                if (!Contracts.TryParse<RunArgs>(call,out var c,out var ce)) { error="run_command 参数无效："+ce; return false; }
                if (string.IsNullOrWhiteSpace(c!.Command) || c.Command.Length>16000 || c.Command.Contains('\0')) { error="run_command 的 command 不能为空且不超过 16000 字。"; return false; }
                if (!CommandSpec.ValidWorkdir(c.Workdir)) { error="workdir 必须是项目的相对目录。";return false; }
                if (c.EscalationReason is { } reason && (string.IsNullOrWhiteSpace(reason) || reason.Length>500 || reason.Any(char.IsControl)))
                { error="申请放宽时请用一句话说明原因，最多 500 字。";return false; }
                if (c.TimeoutSeconds is <1 or >600) { error="run_command 的 timeoutSeconds 须在 1 到 600 秒之间。"; return false; }
                return true;
            default:
                error=$"未知的项目工具：{call.Name}。";
                return false;
        }
    }

    internal static string Describe(ToolCall call)
    {
        static string Short(string v,int max=2000)=>v.Length<=max ? v : Longe.Core.SurrogateSafeClip.KeepHead(v,max)+"…";
        return call.Name switch
        {
            Find=>"查找 "+Short(Contracts.Parse<FindArgs>(call).Pattern,300),
            Search=>Contracts.Parse<SearchArgs>(call) is var a ? "搜索 "+Short(a.Pattern,300)+(a.Path==null ? "" : "（"+Short(a.Path,300)+"）") : "",
            ReadFile=>"读取 "+Short(Contracts.Parse<ReadArgs>(call).Path,300),
            ReadToolOutput=>Contracts.Parse<ReadToolOutputArgs>(call) is var o
                ? "读取命令输出 "+o.ArtifactId[..Math.Min(8,o.ArtifactId.Length)]+(string.IsNullOrEmpty(o.Pattern) ? $"（第 {o.Offset} 行起）" : "（匹配 "+Short(o.Pattern,120)+"）")
                : "读取命令输出",
            WriteFile=>"写入 "+Short(Contracts.Parse<WriteArgs>(call).Path,300),
            Edit=>"修改 "+Short(Contracts.Parse<EditArgs>(call).Path,300),
            JobOutput or JobKill=>(call.Name==JobOutput ? "读取后台命令输出 " : "停止后台命令 ")+Short(Contracts.Parse<JobArgs>(call).ResourceId,8),
            _=>"运行 "+Short(Contracts.Parse<RunArgs>(call).Command)
        };
    }

    // D-84, #152. Format a bounded line-range or NonBacktracking regex slice from a materialized command output artifact.
    internal static ToolOutcome FormatToolOutputSlice(string artifactId,string fullText,ReadToolOutputArgs args)
    {
        var lines=fullText.Replace("\r\n","\n",StringComparison.Ordinal).Split('\n');
        var totalLines=lines.Length;
        if (!string.IsNullOrEmpty(args.Pattern))
        {
            Regex regex;
            // NonBacktracking refuses lookarounds, backreferences and similar constructs with NotSupportedException.
            try { regex=new Regex(args.Pattern,RegexOptions.NonBacktracking,TimeSpan.FromSeconds(2)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException)
            { return new("失败：正则表达式无效或使用了不支持的写法（如前后查找、反向引用）。","正则无效",Failed:true); }

            var sb=new StringBuilder();
            var hits=0;
            var clipped=false;
            for (int i=Math.Max(0,args.Offset-1);i<totalLines;i++)
            {
                bool matched;
                try { matched=regex.IsMatch(lines[i]); }
                catch (RegexMatchTimeoutException) { return new("失败：正则匹配超时，请换一个更简单的表达式。","正则超时",Failed:true); }
                if (!matched) continue;
                var line=$"{i+1}: {ClipLine(lines[i])}\n";
                if (hits>=args.Limit || sb.Length+line.Length>MaxOutput) { clipped=true;break; }
                sb.Append(line);
                hits++;
            }
            if (hits==0) return new($"产物 {artifactId}（共 {totalLines} 行）未匹配到：{args.Pattern}","0 处匹配");
            if (clipped) sb.Append("…（结果已达单次读取上限，可调整 offset/limit 继续读取）");
            return new($"产物 {artifactId} 匹配结果（共 {totalLines} 行）：\n"+sb.ToString().TrimEnd(),$"命中 {hits} 处");
        }

        if (args.Offset>totalLines)
            return new($"产物 {artifactId} 共 {totalLines} 行，起始行 {args.Offset} 超出范围。请把起始行设在 1 至 {totalLines} 之间。","超出总行数");
        var start=args.Offset-1;
        var end=Math.Min(totalLines,start+args.Limit);
        var slice=new StringBuilder();
        var actualEnd=start;
        for (int i=start;i<end;i++)
        {
            var line=$"{i+1}: {ClipLine(lines[i])}\n";
            if (slice.Length+line.Length>MaxOutput) break;
            slice.Append(line);
            actualEnd=i+1;
        }
        var header=$"产物 {artifactId} 第 {args.Offset} 至 {actualEnd} 行，共 {totalLines} 行";
        if (actualEnd<end) header+="（已达单次读取上限，可从下一行继续读取）";
        return new(header+"\n"+slice.ToString().TrimEnd(),$"第 {args.Offset}–{actualEnd} 行，共 {totalLines} 行");
    }

    // One very long line (progress bars, minified JSON) must not break the 32 KiB cap of a single read.
    private static string ClipLine(string line)=>
        line.Length<=MaxLine ? line : Longe.Core.SurrogateSafeClip.KeepHead(line,MaxLine)+$"…（本行共 {line.Length} 字符，已截断）";

    // The folder the owner chose must still be the same folder.
    internal void Check()
    {
        try
        {
            if (ProjectFile.RootPath(root)!=root || Wire.Digest(new WorkspaceScopePayload(root,LocalPathProbe.Inspect(root).Identity))!=workspace)
                throw new DeskError("FOLDER");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DeskError) { throw new DeskError("FOLDER"); }
    }

    private static bool Inside(string path,string folder)=>path==folder ||
        path.StartsWith(folder.EndsWith('/') ? folder : folder+"/",StringComparison.Ordinal);

    // Follow every link on the way, including a missing tail below an existing folder.
    internal static string Real(string path)
    {
        var current="/";
        var rest=new Stack<string>(path.Split('/',StringSplitOptions.RemoveEmptyEntries).Reverse());
        for (int hops=0;rest.TryPop(out var part);)
        {
            if (part==".") continue;
            if (part=="..") { current=Path.GetDirectoryName(current) ?? "/";continue; }
            var next=Path.Combine(current,part);
            var link=new FileInfo(next).LinkTarget;
            if (link==null) { current=next;continue; }
            if (++hops>40) throw new ToolRefusal("路径里的链接过多。");
            if (link.StartsWith('/')) current="/";
            foreach (var piece in link.Split('/',StringSplitOptions.RemoveEmptyEntries).Reverse()) rest.Push(piece);
        }
        return current;
    }

    private string Resolve(string input)=>Resolve(input,Mode);
    private string Resolve(string input,AccessMode current)
    {
        if (input=="~" || input.StartsWith("~/",StringComparison.Ordinal))
            input=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)+input[1..];
        var path=Real(Path.IsPathRooted(input) ? input : root+"/"+input);
        if ((current!=AccessMode.Full || Profile!=ToolProfile.Normal) && !Inside(path,Real(root)))
            throw new ToolRefusal(Profile switch
            {
                ToolProfile.LiupeiProbes => "六辔 Agent 只读项目目录里的文件。",
                ToolProfile.ColdReview => "独立冷复核只读项目目录里的文件。",
                _ => "这个路径在项目目录之外，当前访问模式不允许。"
            });
        if (Guarded(path)) throw new ToolRefusal("这是 Longe 保存会话和授权的目录，文件工具不能访问。");
        return path;
    }

    internal bool AllowsAction(AccessMode current,ProjectAction action)
    {
        if (Profile!=ToolProfile.Normal || Evaluate(current,action.Tool,ProbesOnly,ColdReview)==ToolPolicy.Deny) return false;
        if (action.Tool==Run) return CommandStillMatches(action,current);
        try
        {
            var path=Resolve(action.Path!,current);
            return path==action.Path && !fixedFiles.Contains(path);
        }
        catch (ToolRefusal) { return false; }
    }

    // The disk may ignore case, so compare the reserved folders without it.
    private bool Guarded(string path)=>reserved.Any(folder=>Inside(path.ToUpperInvariant(),Real(folder).ToUpperInvariant()));

    private string Label(string path)
    {
        var real=Real(root);
        return path!=real && Inside(path,real) ? Path.GetRelativePath(real,path) : path;
    }

    // R-22, S-107. Same checks as Bytes, with the requested path and a next step in the refusal.
    private byte[] Load(string path)
    {
        if (Directory.Exists(path))
            throw new ToolRefusal($"这是目录，不是文件：{Label(path)}。请用 {Find} 查看该目录下的文件，或指定具体文件路径。");
        if (!new FileInfo(path).Exists) throw Missing("文件",path,false);
        return Bytes(path);
    }

    private ToolRefusal Missing(string what,string path,bool folders)
    {
        var near=Near(path,folders);
        return new(near.Length>0
            ? $"{what}不存在：{Label(path)}。项目内近似路径：{string.Join("、",near)}（或改用 {Find} 查找）。"
            : $"{what}不存在：{Label(path)}。请先用 {Find} 按文件名模式定位。");
    }

    // R-22, S-107. At most three paths inside the project, found within a fixed budget. Links, skipped build folders,
    // Longe's own folders and private folders such as .ssh are never entered, so nothing outside is ever probed.
    private string[] Near(string path,bool folders)
    {
        var top=Real(root);
        if (path==top || !Inside(path,top)) return [];
        var want=Path.GetRelativePath(top,path);
        var clock=Stopwatch.StartNew();
        var queue=new Queue<string>([top]);
        var found=new List<(int Tier,string Path)>();
        int visited=0;
        while (queue.TryDequeue(out var folder))
        {
            // One huge folder must not outrun the budget, so it is read entry by entry, never as a whole.
            var entries=new List<FileSystemInfo>();
            var spent=false;
            try
            {
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                {
                    if (spent=++visited>NearScan || clock.Elapsed>NearTime) break;
                    entries.Add(entry);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            foreach (var entry in entries.OrderBy(e=>e.Name,StringComparer.Ordinal))
            {
                if (clock.Elapsed>NearTime) return Best(found);
                if (entry.LinkTarget!=null || Guarded(entry.FullName)) continue;
                var isFolder=entry is DirectoryInfo;
                if (isFolder)
                {
                    if (Skipped.Contains(entry.Name) || Private.Contains(entry.Name)) continue;
                    queue.Enqueue(entry.FullName);
                    if (!folders) continue;
                }
                var rel=Path.GetRelativePath(top,entry.FullName);
                if (Tier(want,rel) is int tier and >=0) found.Add((tier,rel));
            }
            if (spent) break;
        }
        return Best(found);
    }

    private static string[] Best(List<(int Tier,string Path)> found)=>found.OrderBy(f=>f.Tier).ThenBy(f=>f.Path.Length)
        .ThenBy(f=>f.Path,StringComparer.Ordinal).Select(f=>f.Path).Take(3).ToArray();

    // Lower is closer: same path in another case, same name elsewhere, then a sibling with the same stem or prefix.
    private static int Tier(string want,string have)
    {
        var ci=StringComparison.OrdinalIgnoreCase;
        if (string.Equals(want,have,ci)) return 0;
        var (wantName,haveName)=(Path.GetFileName(want),Path.GetFileName(have));
        if (wantName==haveName) return 1;
        if (string.Equals(wantName,haveName,ci)) return 2;
        var (wantStem,haveStem)=(Path.GetFileNameWithoutExtension(want),Path.GetFileNameWithoutExtension(have));
        var sameFolder=string.Equals(Path.GetDirectoryName(want),Path.GetDirectoryName(have),ci);
        if (sameFolder && string.Equals(wantStem,haveStem,ci)) return 3;
        if (sameFolder && Math.Min(wantStem.Length,haveStem.Length)>=3 &&
            (wantStem.StartsWith(haveStem,ci) || haveStem.StartsWith(wantStem,ci))) return 4;
        if (wantStem.Length>=3 && string.Equals(wantStem,haveStem,ci)) return 5;
        return -1;
    }

    private static byte[] Bytes(string path)
    {
        var info=new FileInfo(path);
        if (Directory.Exists(path)) throw new ToolRefusal("这是目录，不是文件。");
        if (!info.Exists) throw new ToolRefusal("文件不存在。");
        if (LocalPathProbe.InspectKind(path)!=LocalPathEntryKind.RegularFile) throw new ToolRefusal("这不是普通文件。");
        if (info.Length>MaxFile) throw new ToolRefusal("文件超过 4 MB，请用搜索或命令查看局部。");
        return File.ReadAllBytes(path);
    }

    private static string? Text(byte[] data)
    {
        try
        {
            var text=Wire.Utf8.GetString(data);
            return text.Contains('\0') ? null : text;
        }
        catch (DecoderFallbackException) { return null; }
    }

    // R-47 (#418). The review rounds read the same project with the cold review identity: three probes, read only.
    internal ProjectTools ForReview()=>new(root,workspace,AccessMode.Plan,reserved,fixedFiles,storage) { Profile=ToolProfile.ColdReview };

    // R-47 item 3. The current lines of a project file, for the quote check. Null when it cannot be read.
    internal string[]? Lines(string name)
    {
        try
        {
            var text=Text(Bytes(Resolve(name,AccessMode.Plan)));
            return text?.Replace("\r\n","\n",StringComparison.Ordinal).Split('\n');
        }
        catch (Exception e) when (e is ToolRefusal or IOException or UnauthorizedAccessException) { return null; }
    }

    internal ToolOutcome Read(ToolCall call,CancellationToken token)
    {
        try
        {
            return call.Name switch
            {
                Find=>FindFiles(Contracts.Parse<FindArgs>(call),token),
                Search=>SearchText(Contracts.Parse<SearchArgs>(call),token),
                _=>ReadText(Contracts.Parse<ReadArgs>(call))
            };
        }
        catch (Exception e) when (e is ToolRefusal or IOException or UnauthorizedAccessException) { return Refused(e); }
    }

    internal static ToolOutcome Refused(Exception e)
    {
        var why=e is ToolRefusal ? e.Message : e is UnauthorizedAccessException ? "没有权限访问这个路径。" : "系统拒绝了这次文件操作。";
        return new("失败："+why,why,Failed:true);
    }

    private ToolOutcome ReadText(ReadArgs args)
    {
        var path=Resolve(args.Path);
        var data=Load(path);
        var text=Text(data) ?? throw new ToolRefusal("这不是 UTF-8 文本文件。");
        var digest=Wire.Hash(data);
        lock (gate) seen[path]=digest;
        var lines=text.Split('\n');
        if (args.Offset>lines.Length)
            throw new ToolRefusal($"文件只有 {lines.Length} 行，起始行 {args.Offset} 超出范围：{Label(path)}。请把起始行设在 1 至 {lines.Length} 之间。");
        var body=new StringBuilder();
        var shown=new List<LiupeiProbeLine>();
        var name=Label(path);
        var cut=false;
        int used=0,at=args.Offset-1;
        for (;at<Math.Min(lines.Length,args.Offset-1+args.Limit);at++)
        {
            var line=lines[at].TrimEnd('\r');
            if (line.Length>MaxLine) { line=Longe.Core.SurrogateSafeClip.KeepHead(line,MaxLine)+"…（本行过长，已截断）";cut=true; }
            used+=Wire.Utf8.GetByteCount(line)+8;
            if (used>MaxRead) break;
            body.Append(CultureInfo.InvariantCulture,$"{at+1}\t{line}\n");
            shown.Add(new(name,at+1,line));
        }
        if (at<lines.Length) body.Append($"（共 {lines.Length} 行，从第 {at+1} 行继续读）");
        return new(body.ToString(),$"第 {args.Offset} 至 {at} 行，共 {lines.Length} 行",
            Receipt:new([..shown],new Dictionary<string,string>(StringComparer.Ordinal){[name]=digest},shown.Count,
                !cut && args.Offset==1 && at>=lines.Length));
    }

    // R-36 §6 察今. What a project file looks like now; null when it is gone or unreadable.
    internal string? DigestNow(string name)
    {
        try { return Wire.Hash(Bytes(Resolve(name))); }
        catch (Exception e) when (e is ToolRefusal or IOException or UnauthorizedAccessException) { return null; }
    }

    // Never descend into a linked folder, so a walk stays below its start and always ends.
    private IEnumerable<string> Walk(string start,CancellationToken token,Action? cut=null)
    {
        var folders=new Stack<string>([start]);
        int visited=0;
        while (folders.TryPop(out var folder))
        {
            FileSystemInfo[] entries;
            try { entries=new DirectoryInfo(folder).GetFileSystemInfos(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { cut?.Invoke();continue; }
            foreach (var entry in entries.OrderByDescending(e=>e.Name,StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (++visited>MaxVisited) { cut?.Invoke();yield break; }
                if (entry.LinkTarget!=null) continue;
                if (entry is DirectoryInfo)
                {
                    if (!Skipped.Contains(entry.Name) && !Guarded(entry.FullName)) folders.Push(entry.FullName);
                }
                else yield return entry.FullName;
            }
        }
    }

    private static Func<string,bool> Glob(string pattern)
    {
        pattern=pattern.StartsWith("./",StringComparison.Ordinal) ? pattern[2..] : pattern;
        var hasSlash=pattern.Contains('/');
        var hasBraces=pattern.Contains('{') && pattern.Contains('}');
        if (!hasSlash && !hasBraces) return path=>FileSystemName.MatchesSimpleExpression(pattern,Path.GetFileName(path));
        var regex=new Regex("^"+Translate(pattern)+"$",RegexOptions.NonBacktracking|RegexOptions.CultureInvariant);
        return hasSlash ? regex.IsMatch : path=>regex.IsMatch(Path.GetFileName(path));
    }

    // Alternatives may hold wildcards of their own, as in {*.ts,*.tsx}. Braces do not nest.
    private static string Translate(string pattern)
    {
        var text=new StringBuilder();
        for (int i=0;i<pattern.Length;i++)
        {
            if (string.CompareOrdinal(pattern,i,"**/",0,3)==0) { text.Append("(?:.*/)?");i+=2; }
            else if (string.CompareOrdinal(pattern,i,"**",0,2)==0) { text.Append(".*");i++; }
            else if (pattern[i]=='{' && pattern.IndexOf('}',i+1) is int close && close>i+1)
            {
                var alts=pattern[(i+1)..close].Split(',').Select(Translate);
                text.Append("(?:").AppendJoin('|',alts).Append(')');
                i=close;
            }
            else text.Append(pattern[i] switch {'*'=>"[^/]*",'?'=>"[^/]",var c=>Regex.Escape(c.ToString())});
        }
        return text.ToString();
    }

    private ToolOutcome FindFiles(FindArgs args,CancellationToken token)
    {
        var start=Resolve(".");
        var match=Glob(args.Pattern);
        var cut=false;
        var all=Walk(start,token,()=>cut=true).Select(p=>Path.GetRelativePath(start,p)).Where(match).Take(MaxHits+1).ToArray();
        var more=all.Length>MaxHits;
        return new(all.Length==0 ? "没有匹配的文件。" : string.Join('\n',all.Take(MaxHits))+(more ? "\n（结果过多，只列出前 "+MaxHits+" 个）" : ""),
            (more ? "超过 " : "")+Math.Min(all.Length,MaxHits)+" 个文件",
            Receipt:new([],new Dictionary<string,string>(StringComparer.Ordinal),Math.Min(all.Length,MaxHits),!more && !cut));
    }

    private ToolOutcome SearchText(SearchArgs args,CancellationToken token)
    {
        Regex regex;
        // No backtracking, so a pattern from a model cannot stall the task.
        try { regex=new(args.Pattern,RegexOptions.NonBacktracking|RegexOptions.CultureInvariant); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { throw new ToolRefusal("正则表达式无效或使用了不支持的写法。"); }
        var start=Resolve(string.IsNullOrWhiteSpace(args.Path) ? "." : args.Path);
        var include=string.IsNullOrWhiteSpace(args.Include) ? null : Glob(args.Include);
        var cut=false;
        var files=File.Exists(start) ? [start] : Directory.Exists(start) ? Walk(start,token,()=>cut=true) : throw Missing("路径",start,true);
        var body=new StringBuilder();
        var lines=new List<LiupeiProbeLine>();
        var digests=new Dictionary<string,string>(StringComparer.Ordinal);
        int hits=0,matched=0;
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            var name=Label(path);
            if (include?.Invoke(name)==false) continue;
            if (new FileInfo(path).Length>MaxFile) { cut=true;continue; }
            byte[] data;
            string? text;
            try { data=Bytes(path);text=Text(data); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ToolRefusal) { cut=true;continue; }
            if (text==null) continue;
            var first=true;
            foreach (var (number,rawLine) in text.Split('\n').Index())
            {
                var line=rawLine.TrimEnd('\r');
                if (!regex.IsMatch(line)) continue;
                if (first) { body.Append(name).Append('\n');first=false;matched++;digests[name]=Wire.Hash(data); }
                var shown=line.Trim();
                var trimmed=shown.Length>400 ? Longe.Core.SurrogateSafeClip.KeepHead(shown,400)+"…" : shown;
                body.Append(CultureInfo.InvariantCulture,$"  {number+1}: {trimmed}\n");
                lines.Add(new(name,number+1,trimmed));
                if (++hits==MaxHits || body.Length>MaxRead)
                    return new(body+"（结果过多，已截断，请缩小范围）",$"至少 {hits} 处，{matched} 个文件",
                        Receipt:new([..lines],digests,hits,false));
            }
        }
        return new(hits==0 ? "没有匹配的内容。" : body.ToString(),hits==0 ? "没有匹配" : $"{hits} 处，{matched} 个文件",
            Receipt:new([..lines],digests,hits,!cut));
    }

    // Compute the whole change first. Nothing is written here.
    internal ProjectAction Prepare(ToolCall call,AccessMode? overrideMode=null)
    {
        var current=overrideMode ?? Mode;
        if (Evaluate(current,call.Name)==ToolPolicy.Deny)
            throw new ToolRefusal("当前为计划模式，不能修改文件或运行命令。请保持只读规划或请用户调整访问权限。");
        if (call.Name==Run)
        {
            var run=Contracts.Parse<RunArgs>(call);
            return PrepareCommand(run,Describe(call),current);
        }
        var write=call.Name==WriteFile ? Contracts.Parse<WriteArgs>(call) : null;
        var edit=write==null ? Contracts.Parse<EditArgs>(call) : null;
        var path=Resolve(write?.Path ?? edit!.Path,current);
        if (fixedFiles.Contains(path)) throw new ToolRefusal("这份文件是本会话已选的材料。请用户撤回材料后再改。");
        if (edit==null && !File.Exists(path) && !Directory.Exists(path))
        {
            if (Wire.Utf8.GetByteCount(write!.Content)>MaxFile) throw new ToolRefusal("内容超过 4 MB。");
            return new(WriteFile,Describe(call),path,After:write.Content);
        }
        var data=Load(path);
        var digest=Wire.Hash(data);
        string? known;
        lock (gate) known=seen.GetValueOrDefault(path);
        if (known==null) throw new ToolRefusal($"请先读取这份文件再修改：先用 {ReadFile} 读取 {Label(path)}。");
        if (known!=digest) throw new ToolRefusal($"文件在读取之后被改动过：请用 {ReadFile} 重新读取 {Label(path)} 再修改。");
        var before=Text(data) ?? throw new ToolRefusal("这不是 UTF-8 文本文件。");
        var after=write?.Content;
        if (edit!=null)
        {
            var count=Count(before,edit.Old);
            // A model sees lines without CR. Match the file's own line ending.
            var (old,next)=(edit.Old,edit.New);
            if (count==0 && before.Contains("\r\n") && !old.Contains('\r'))
            {
                (old,next)=(old.Replace("\n","\r\n"),next.Replace("\r\n","\n").Replace("\n","\r\n"));
                count=Count(before,old);
            }
            if (count==0) throw new ToolRefusal("没有找到要替换的文字。");
            if (count>1 && !edit.All) throw new ToolRefusal($"要替换的文字出现了 {count} 处。请多带几行上下文，或明确全部替换。");
            after=before.Replace(old,next,StringComparison.Ordinal);
        }
        if (Wire.Utf8.GetByteCount(after!)>MaxFile) throw new ToolRefusal("内容超过 4 MB。");
        return new(call.Name,Describe(call),path,before,after,digest);
    }

    private static int Count(string text,string value)
    {
        int count=0;
        for (int at=0;(at=text.IndexOf(value,at,StringComparison.Ordinal))>=0;at+=value.Length) count++;
        return count;
    }

    // Replace through a file in the same folder. Keep the mode bits. Recheck the version last.
    internal ToolOutcome Apply(ProjectAction action)
    {
        try
        {
            var path=action.Path!;
            if (Resolve(path)!=path) throw new ToolRefusal("路径在核对之后发生了变化。");
            var bytes=Wire.Utf8.GetBytes(action.After!);
            var folder=Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(folder);
            var temporary=Path.Combine(folder,".longe-"+Wire.Id()+".tmp");
            try
            {
                using (var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    stream.Write(bytes);
                    stream.Flush(true);
                }
                if (action.Create)
                {
                    try { File.Move(temporary,path,false); }
                    catch (IOException) when (File.Exists(path)) { throw new ToolRefusal("文件已经存在，请先读取。"); }
                }
                else
                {
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary,File.GetUnixFileMode(path));
                    if (Wire.Hash(Bytes(path))!=action.Digest) throw new ToolRefusal("文件在核对之后被改动过，没有写入。请重新读取。");
                    File.Move(temporary,path,true);
                }
            }
            finally { File.Delete(temporary); }
            lock (gate) seen[path]=Wire.Hash(bytes);
            var (added,removed,detail)=LineDiff.Between(action.Before ?? "",action.After!);
            var brief=(action.Create ? "新建 " : "")+$"+{added} −{removed}";
            return new("已写入 "+Label(path)+"（"+brief+"）",brief,detail);
        }
        // Host R-26. The temporary file is gone and the target is untouched.
        catch (IOException e) when (storage?.Report(e,"publication")==true)
        { return new("失败：本机磁盘已满，没有写入。","磁盘已满，未写入",Failed:true); }
        catch (Exception e) when (e is ToolRefusal or IOException or UnauthorizedAccessException) { return Refused(e); }
    }

    // D-84, #152. Keep head+tail inline (32 KiB) AND simultaneously buffer full output up to 4 MiB for ArtifactStore.
    internal sealed class Tail
    {
        private readonly StringBuilder head=new(),tail=new(),full=new();
        private long dropped;
        private int fullBytes;
        private long droppedBeyondCap;
        internal int Length { get { lock (head) return full.Length; } }
        internal bool InlineTruncated { get { lock (head) return dropped>0; } }
        internal long DroppedBeyondCapBytes { get { lock (head) return droppedBeyondCap; } }
        internal long InlineOmittedBytes { get { lock (head) return dropped; } }
        internal async Task Pump(StreamReader reader)
        {
            var buffer=new char[4096];
            try
            {
                for (int count;(count=await reader.ReadAsync(buffer).ConfigureAwait(false))>0;)
                    lock (head)
                    {
                        var chunkBytes=Wire.Utf8.GetByteCount(buffer,0,count);
                        if (fullBytes<MaxArtifactCaptureBytes && droppedBeyondCap==0)
                        {
                            var room=MaxArtifactCaptureBytes-fullBytes;
                            if (chunkBytes<=room)
                            {
                                full.Append(buffer,0,count);
                                fullBytes+=chunkBytes;
                            }
                            else
                            {
                                var take=0;
                                var used=0;
                                while (take<count)
                                {
                                    var step=char.IsHighSurrogate(buffer[take]) && take+1<count && char.IsLowSurrogate(buffer[take+1]) ? 2 : 1;
                                    var b=Wire.Utf8.GetByteCount(buffer,take,step);
                                    if (used+b>room) break;
                                    used+=b;take+=step;
                                }
                                if (take>0) { full.Append(buffer,0,take);fullBytes+=used; }
                                droppedBeyondCap+=chunkBytes-used;
                            }
                        }
                        else droppedBeyondCap+=chunkBytes;

                        // The head closes with the first text that goes to the tail. Reopening it for one
                        // character kept back below would put later text before earlier text.
                        var first=tail.Length>0 ? 0 : Math.Min(count,MaxOutput/4-head.Length);
                        if (first>0)
                        {
                            if (first<count && char.IsHighSurrogate(buffer[first-1]) && char.IsLowSurrogate(buffer[first]))
                                first--;
                            if (first>0) head.Append(buffer,0,first);
                        }
                        first=Math.Max(0,first);
                        tail.Append(buffer,first,count-first);
                        var extra=tail.Length-MaxOutput*3/4;
                        if (extra>0)
                        {
                            if (extra<tail.Length && char.IsLowSurrogate(tail[extra])) extra++;
                            tail.Remove(0,extra);
                            dropped+=extra;
                        }
                    }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
        internal string Text()
        {
            lock (head) return (head+(dropped>0 ? $"\n…（中间省略 {dropped} 个字符）…\n" : "")+tail).Replace("\0","").TrimEnd();
        }
        internal (string Text,int Cursor,bool More) ReadFrom(int cursor)
        {
            lock (head)
            {
                if (cursor<0 || cursor>full.Length || (cursor<full.Length && char.IsLowSurrogate(full[cursor])))
                    throw new ToolRefusal($"输出游标 {cursor} 无效，有效范围是 0 至 {full.Length}。请从 0 读起，或用上次返回的游标。");
                var end=Math.Min(full.Length,cursor+MaxOutput);
                if (end>cursor && char.IsHighSurrogate(full[end-1])) end--;
                return (full.ToString(cursor,end-cursor).Replace("\0",""),end,end<full.Length);
            }
        }
        internal string FullText()
        {
            lock (head) return full.ToString().Replace("\0","").TrimEnd();
        }
    }

    internal static JsonObject? Schema(string name)
    {
        static JsonObject Field(string type,string about)=>new() { ["type"]=type, ["description"]=about };
        static JsonArray StrArr(params string[] values)=>new(values.Select(v=>(JsonNode)JsonValue.Create(v)!).ToArray());
        var (about,required,fields)=name switch
        {
            Find=>("按路径模式查找项目里的文件。不含 / 时匹配任意目录下的文件名",new[]{"pattern"},
                new JsonObject { ["pattern"]=Field("string","例如 *.cs 或 src/**/*.md") }),
            Search=>("用正则表达式逐行搜索文件内容，返回行号",["pattern"],new JsonObject
                { ["pattern"]=Field("string","正则表达式"), ["path"]=Field("string","只搜索这个文件或目录"), ["include"]=Field("string","只搜索匹配的文件，例如 *.ts") }),
            ReadFile=>("读取 UTF-8 文本文件，返回带行号的内容",["path"],new JsonObject
                { ["path"]=Field("string","相对项目目录的路径"), ["offset"]=Field("integer","从第几行开始，默认 1"), ["limit"]=Field("integer","最多几行，默认 2000") }),
            ReadToolOutput=>("按行号区间或正则片段读取被截断并落盘的命令输出受控产物（仅限当前会话有效授权内的产物）",["artifactId"],new JsonObject
                { ["artifactId"]=Field("string","32 位产物编号"), ["offset"]=Field("integer","从第几行开始，默认 1"),
                  ["limit"]=Field("integer","最多返回几行或几处匹配，默认 200"), ["pattern"]=Field("string","可选正则表达式，按行过滤") }),
            WriteFile=>("新建文件，或整体替换一份已经读过的文件",["path","content"],new JsonObject
                { ["path"]=Field("string","相对项目目录的路径"), ["content"]=Field("string","完整内容") }),
            Edit=>("在已经读过的文件里替换一段原文",["path","old","new"],new JsonObject
                { ["path"]=Field("string","相对项目目录的路径"), ["old"]=Field("string","原文，不带行号，默认须恰好出现一处"),
                  ["new"]=Field("string","替换后的文字"), ["all"]=Field("boolean","替换所有相同的原文") }),
            JobOutput=>("读取本轮后台命令从游标开始的新输出",["resourceId"],new JsonObject
                {["resourceId"]=Field("string","本轮后台命令编号"),["cursor"]=Field("integer","上次返回的游标，默认 0")}),
            JobKill=>("停止本轮的一条后台命令",["resourceId"],new JsonObject
                {["resourceId"]=Field("string","本轮后台命令编号")}),
            Run=>("用新的 bash 运行非交互命令。子目录请传 workdir，勿用 cd 或 & 保留进程",["command"],new JsonObject
                {["command"]=Field("string","完整命令"),["timeoutSeconds"]=Field("integer","前台限时秒数，默认 120，最多 600"),
                 ["workdir"]=Field("string","相对项目根的工作目录，省略时用根目录"),
                 ["runInBackground"]=Field("boolean","在本轮后台运行，回合结束自动停止"),
                 ["escalationReason"]=Field("string","仅在写入可能被挡住后，用原参数和具体理由申请一次放宽")}),
            _=>default((string,string[],JsonObject))
        };
        return about==null ? null : new JsonObject
        {
            ["type"]="function",
            ["function"]=new JsonObject
            {
                ["name"]=name,
                ["description"]=about,
                ["parameters"]=new JsonObject
                {
                    ["type"]="object",
                    ["properties"]=fields,
                    ["required"]=StrArr(required),
                    ["additionalProperties"]=false
                }
            }
        };
    }
}

// What a change does to a text, for the owner to read. Presentation only, never an input to a write or an
// approval (R-6, R-22). The chat shows Between, the trusted view shows Compare. Both come from the same rows.
internal static class LineDiff
{
    // Parts alternate: text that stays, text that changes, and so on. A line that changes as a whole starts
    // with an empty part. The two sides of an edited line have equally many parts, in the same order.
    internal sealed record Row(char Mark,string[] Parts);
    internal sealed record Spot(int Line,Row[] Rows);
    // Hidden counts the changed lines that are in no spot. The page must say so.
    internal sealed record Change(int Added,int Removed,int Hidden,Spot[] Spots);
    private sealed record Hunk(int Before,int After,List<(char Mark,string Text)> Rows);

    internal const int MaxRows=2000;
    private const int Around=3,Near=4,LineWork=4_000_000,WordWork=20_000_000;

    internal static (int Added,int Removed,string Text) Between(string before,string after)
    {
        var (added,removed,hunks)=Hunks(before,after);
        if (hunks.Count==0) return (0,0,"（内容没有变化）\n");
        var text=new StringBuilder();
        foreach (var (_,line,rows) in hunks)
        {
            text.Append($"@@ 第 {line} 行起\n");
            foreach (var (mark,row) in rows)
            {
                text.Append(mark).Append(row).Append('\n');
                if (text.Length>ProjectTools.MaxOutput) return (added,removed,text.Append("…（改动过长，已截断）\n").ToString());
            }
        }
        return (added,removed,text.ToString());
    }

    internal static Change Compare(string before,string after)
    {
        var (added,removed,hunks)=Hunks(before,after);
        var spots=new List<Spot>();
        int room=MaxRows,shown=0;
        long work=WordWork;
        foreach (var hunk in hunks)
        {
            if (room==0) break;
            Row[] rows=[..Edits(hunk.Rows,ref work).Take(room)];
            room-=rows.Length;
            shown+=rows.Count(r=>r.Mark!=' ');
            spots.Add(new(hunk.Before,rows));
        }
        return new(added,removed,added+removed-shown,[..spots]);
    }

    // Every change with the lines around it, and where it starts on both sides. The rest did not change.
    private static (int Added,int Removed,List<Hunk> Hunks) Hunks(string before,string after)
    {
        static string[] Lines(string text)=>text.Length==0 ? [] : text.Split('\n');
        long work=LineWork;
        var rows=Align(Lines(before),Lines(after),ref work);
        var hunks=new List<Hunk>();
        for (int at=0,x=1,y=1;rows.FindIndex(at,r=>r.Mark!=' ') is >=0 and var first;)
        {
            int from=Math.Max(at,first-Around),last=first;
            for (int i=first+1;i<rows.Count && i<=last+2*Around+1;i++) if (rows[i].Mark!=' ') last=i;
            var part=rows[from..Math.Min(rows.Count,last+Around+1)];
            x+=from-at;
            y+=from-at;
            hunks.Add(new(x,y,part));
            x+=part.Count(r=>r.Mark!='+');
            y+=part.Count(r=>r.Mark!='-');
            at=from+part.Count;
        }
        return (rows.Count(r=>r.Mark=='+'),rows.Count(r=>r.Mark=='-'),hunks);
    }

    // ' ' stays, '-' goes, '+' comes. Used for the lines of a text and again for the words of one line.
    private static List<(char Mark,string Text)> Align(string[] a,string[] b,ref long work)
    {
        int head=0,end=0;
        while (head<a.Length && head<b.Length && a[head]==b[head]) head++;
        while (end<a.Length-head && end<b.Length-head && a[^(end+1)]==b[^(end+1)]) end++;
        var left=a[head..^end];
        var right=b[head..^end];
        List<(char Mark,string Text)> rows=[..a[..head].Select(l=>(' ',l))];
        var cost=(long)left.Length*right.Length;
        if (cost<=work)
        {
            work-=cost;
            var common=new int[left.Length+1,right.Length+1];
            for (int i=left.Length-1;i>=0;i--)
                for (int j=right.Length-1;j>=0;j--)
                    common[i,j]=left[i]==right[j] ? common[i+1,j+1]+1 : Math.Max(common[i+1,j],common[i,j+1]);
            for (int i=0,j=0;i<left.Length || j<right.Length;)
            {
                if (i<left.Length && j<right.Length && left[i]==right[j]) { rows.Add((' ',left[i]));i++;j++; }
                else if (i<left.Length && (j==right.Length || common[i+1,j]>=common[i,j+1])) rows.Add(('-',left[i++]));
                else rows.Add(('+',right[j++]));
            }
        }
        // Too large to line up. Replacing a word all over a long file keeps every line in its place.
        else if (left.Length==right.Length)
            foreach (var (was,now) in left.Zip(right)) rows.AddRange(was==now ? [(' ',was)] : [('-',was),('+',now)]);
        else rows.AddRange([..left.Select(l=>('-',l)),..right.Select(l=>('+',l))]);
        rows.AddRange(a[^end..].Select(l=>(' ',l)));
        return rows;
    }

    // Put each edited line right after the line it replaces: the first of the next few added lines that is
    // still mostly the same text. Either side keeps its own order.
    private static List<Row> Edits(List<(char Mark,string Text)> rows,ref long work)
    {
        static Row Whole(char mark,string line)=>new(mark,mark==' ' ? [line] : ["",line]);
        var result=new List<Row>();
        for (int at=0;at<rows.Count;)
        {
            if (rows[at].Mark==' ') { result.Add(Whole(' ',rows[at++].Text));continue; }
            var run=rows.Skip(at).TakeWhile(r=>r.Mark!=' ').ToLookup(r=>r.Mark,r=>r.Text);
            string[] gone=[..run['-']],came=[..run['+']];
            at+=gone.Length+came.Length;
            int next=0;
            foreach (var line in gone)
            {
                (string[],string[])? same=null;
                int n=next;
                for (;n<Math.Min(came.Length,next+Near) && (same=Words(line,came[n],ref work))==null;) n++;
                if (same is not var (was,now)) { result.Add(Whole('-',line));continue; }
                result.AddRange([..came[next..n].Select(l=>Whole('+',l)),new('-',was),new('+',now)]);
                next=n+1;
            }
            result.AddRange(came[next..].Select(l=>Whole('+',l)));
        }
        return result;
    }

    private static (string[] Gone,string[] Came)? Words(string before,string after,ref long work)
    {
        if ((work-=before.Length+after.Length)<0) return null;
        // Where each part starts on both sides. The first part stays, so it can be empty.
        List<(int X,int Y)> cuts=[(0,0)];
        int x=0,y=0,run=0;
        var stays=true;
        foreach (var (mark,text) in Align(Tokens(before),Tokens(after),ref work))
        {
            if (stays!=(mark==' '))
            {
                // One or two characters that happen to match between two changes only make them harder to read.
                if (stays && cuts.Count>1 && run<3) cuts.RemoveAt(cuts.Count-1);
                else cuts.Add((x,y));
                (stays,run)=(!stays,0);
            }
            run++;
            if (mark!='+') x+=text.Length;
            if (mark!='-') y+=text.Length;
        }
        string[] gone=[..cuts.Select((c,i)=>before[c.X..(i+1<cuts.Count ? cuts[i+1].X : before.Length)])];
        string[] came=[..cuts.Select((c,i)=>after[c.Y..(i+1<cuts.Count ? cuts[i+1].Y : after.Length)])];
        static int Ink(string text)=>text.Count(c=>!char.IsWhiteSpace(c));
        var kept=gone.Where((_,i)=>i%2==0).Sum(Ink);
        return kept>0 && kept*2>=Math.Min(Ink(before),Ink(after)) ? (gone,came) : null;
    }

    // Latin words and numbers are compared whole, anything else one visible character at a time.
    private static string[] Tokens(string line)
    {
        var tokens=new List<string>();
        for (int at=0,end;at<line.Length;at=end)
        {
            for (end=at;end<line.Length && char.IsAsciiLetterOrDigit(line[end]);) end++;
            if (end==at) end+=StringInfo.GetNextTextElementLength(line,at);
            tokens.Add(line[at..end]);
        }
        return [..tokens];
    }
}
