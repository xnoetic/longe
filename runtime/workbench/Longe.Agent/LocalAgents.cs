using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Longe.Agent;

/// <summary>D-101, R-50..R-53. The person's own Codex, Claude Code or pi, seated as the Agent of a conversation.
/// They read and answer and never write: Longe cannot yet ask before each of their changes (#125). Longe neither
/// reads nor keeps their sign-in.</summary>
public static class LocalAgents
{
    public const string Prefix="agent:";
    public sealed record Kind(string Id,string Package,string Label,string Program,string Destination,string Description);
    public static readonly Kind[] All=
    [
        new("codex","ai.longe.agent.codex","Codex","codex","OpenAI，经你本机登录的 Codex","用你本机登录的 Codex，只看不写"),
        new("claude","ai.longe.agent.claude","Claude Code","claude","Anthropic，经你本机登录的 Claude Code","用你本机登录的 Claude Code，只看不写"),
        new("pi","ai.longe.agent.pi","pi","pi","你在 pi 里选定的模型提供方","用你本机装好的 pi，只看不写")
    ];
    /// <summary>The local agent a conversation's destination names, or null for Longe's own agents.</summary>
    public static string? Seat(string? model)=>model?.StartsWith(Prefix,StringComparison.Ordinal)==true ? model[Prefix.Length..] : null;
    public static Kind? Named(string? id)=>All.FirstOrDefault(k=>k.Id==id);

    // R-22, #306. Launches from a desktop icon and run_command use exactly the same ordered paths.
    internal static string SearchPath=>CommandRuntime.Environment.Managed["PATH"];
    public static string? Find(string program)=>CommandRuntime.Environment.SearchPath
        .Select(f=>Path.Combine(f.Path,program)).FirstOrDefault(File.Exists);
}

/// <summary>R-50, R-51, R-53. Who does a message or a new conversation, as pure decisions. Modelled in
/// <c>formal/Formal/LocalAgent.lean</c>; the vectors replay on these two functions and on the desk itself.</summary>
public static class LocalAgentRules
{
    private static bool Local(string? id)=>LocalAgents.Named(id)!=null;

    /// <summary>R-50. Null when the message may go ahead: to the local agent in the seat, or, without one, to the
    /// rules of Longe's own agents. Otherwise the first reason it may not.</summary>
    public static string? Judge(string? seat,string? consent,string? named,bool write,bool skill,bool rules,bool plan,
        Func<string,bool> running,Func<string,bool> found)
    {
        if (seat==null) return Local(named) ? "BAD_INPUT" : null;
        if (named!=null && named!=seat || write || skill || rules || plan) return "BAD_INPUT";
        if (consent!=seat) return "NO_ROUTE";
        return !running(seat) ? "AGENT_AWAY" : !found(seat) ? "AGENT_MISSING" : null;
    }

    /// <summary>R-51, R-53. Who does a new conversation. Naming a local agent only counts when the owner has just
    /// named it on the trusted surface, or chose it to keep the desk.</summary>
    public static (string? Seat,string? Refused) Open(string? steward,string? nod,string? named,Func<string,bool> running)
    {
        if (named is "longe" or "liupei") return (null,null);
        if (named!=null)
            return named!=nod && named!=steward ? (null,"NO_ROUTE") : running(named) ? (named,null) : (null,"AGENT_AWAY");
        return (Local(steward) && running(steward!) ? steward : null,null);
    }

    /// <summary>R-53. Changing who keeps the desk requires the owner's explicit confirmation on the trusted surface.</summary>
    public static (string? Steward,string? Refused) Choose(string? current,bool owner,bool confirmed,string? agent)
    {
        if (agent is not null and not "longe" && !Local(agent)) return (current,"BAD_INPUT");
        if (!owner || !confirmed) return (current,"DENIED");
        return (agent=="longe" ? null : agent,null);
    }
}

internal sealed class LocalAgent(LocalAgents.Kind kind,Func<IReadOnlyCollection<string>>? present,
    Func<string,string?>? find=null,string? folder=null,TimeSpan? limit=null,string? textOnly=null) : IModel
{
    private const int MaxOutputLineChars=2*1024*1024;
    private readonly Func<string,string?> locate=find ?? LocalAgents.Find;
    internal LocalAgents.Kind Kind=>kind;
    public ModelProfile Profile { get; }=new(LocalAgents.Prefix+kind.Id,kind.Label,kind.Destination,true,200000,16384,
        SupportsTools:false,MaxInput:512*1024);
    // R-9. It has already used the person's own account. Longe never repeats the call by itself.
    public bool AllowRetry=>false;
    internal bool Running=>present?.Invoke().Contains(kind.Package)==true;
    internal bool Found=>locate(kind.Program)!=null;
    internal LocalAgent In(string? root)=>new(kind,present,find,root,limit,textOnly);
    // R-50. Re-check shell liveness at task execution boundary (Route uses task == null and may still confirm).
    public void Check(string session,string? task)
    {
        if (task!=null && !Running) throw new DeskError("AGENT_AWAY");
    }

    // R-52. Fixed here: an installed application, a message or a project cannot change what is started or with which
    // rights. None of the three loads the settings, hooks, rules, extensions or outside tools written for it elsewhere:
    // those run commands of their own, and then reading only would not hold. A version that does not know one of these
    // arguments stops at once, and Longe reports AGENT_VERSION instead of trying with fewer.
    internal static string[] Arguments(string id)=>id switch
    {
        "codex"=>["exec","--json","--ephemeral","--skip-git-repo-check","-s","read-only","--ignore-user-config","--ignore-rules",
            "--disable","apps","--disable","plugins","--disable","hooks","--disable","browser_use","--disable","computer_use","-"],
        "claude"=>["-p","--output-format","stream-json","--verbose","--include-partial-messages","--no-session-persistence",
            "--restricted","--safe-mode","--permission-prompts","none","--strict-mcp-config","--tools","Read,Grep,Glob"],
        _=>["--mode","json","--no-session","--no-extensions","--no-skills","--no-prompt-templates","--no-context-files",
            "--no-mcp","--no-approve","--tools","read,grep,find,ls","--print"]
    };

    // Shiye R-25. Text in, text out: the material may be pasted from anywhere, so nothing in it may reach a file.
    // Claude Code and pi have a switch for no tools at all. Codex has none, so each tool is turned off by name and
    // the read-only sandbox stays behind it.
    internal static string[] TextOnlyArguments(string id)=>id switch
    {
        "codex"=>[..Arguments(id)[..^1],"--disable","shell_tool","--disable","unified_exec","--disable","view_image",
            "--disable","multi_agent","--disable","goals","--disable","image_generation","-c","web_search=\"disabled\"","-"],
        "claude"=>[..Arguments(id)[..^1],""],
        _=>[..Arguments(id).TakeWhile(a=>a!="--tools"),"--no-tools","--print"]
    };

    private static readonly string[] Passed=["HOME","USER","LOGNAME","SHELL","LANG","LC_ALL","LC_CTYPE","TMPDIR",
        "HTTP_PROXY","HTTPS_PROXY","ALL_PROXY","NO_PROXY","http_proxy","https_proxy","all_proxy","no_proxy",
        "CODEX_HOME","CLAUDE_CONFIG_DIR","PI_CODING_AGENT_DIR"];

    // R-59 (#231). Dual-budget replay (25% token share + 160 KB UTF-8 bytes) keeping the latest
    // user message verbatim, trimming old oversized tool outputs first, and dropping earliest whole
    // user-message boundaries so long histories never blow the external CLI window.
    internal static string Prompt(Turn turn, AcpReplayBudgetOptions? options = null, string? textOnly = null)
    {
        // The system line is never replayed below, so the rules of a text-only run travel in its header.
        if (textOnly != null)
            return AcpReplayBudget.Fit(AcpReplayBudget.TextOnlyHeader + textOnly + "\n", turn.Messages, options).Prompt;
        var systemReserve = turn.Messages.Length > 0 && turn.Messages[0].Role == "system"
            ? Wire.Utf8.GetByteCount(AcpReplayBudget.LocalAgentHeader) + Wire.Utf8.GetByteCount(turn.Messages[0].Content)
            : Wire.Utf8.GetByteCount(AcpReplayBudget.LocalAgentHeader);
        return AcpReplayBudget.Fit(
            AcpReplayBudget.LocalAgentHeader,
            turn.Messages,
            options ?? new AcpReplayBudgetOptions(ContextWindowTokens: 200_000),
            includeHeaderInPrompt: true,
            systemPromptReserveBytes: systemReserve).Prompt;
    }

    public async Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
    {
        var program=locate(kind.Program) ?? throw new ModelError("AGENT_MISSING",true);
        if (folder!=null && !Directory.Exists(folder)) throw new DeskError("FOLDER");
        // Without a project it works in a new empty folder, not in the person's home folder.
        var spare=folder==null ? Directory.CreateTempSubdirectory("longe-agent-") : null;
        var start=new ProcessStartInfo(program)
        {
            WorkingDirectory=folder ?? spare!.FullName,UseShellExecute=false,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardInputEncoding=Wire.Utf8,StandardOutputEncoding=Wire.Utf8,StandardErrorEncoding=Wire.Utf8
        };
        foreach (var item in textOnly==null ? Arguments(kind.Id) : TextOnlyArguments(kind.Id)) start.ArgumentList.Add(item);
        start.Environment.Clear();
        foreach (var name in Passed)
            if (Environment.GetEnvironmentVariable(name) is { Length:>0 } value) start.Environment[name]=value;
        start.Environment["PATH"]=LocalAgents.SearchPath;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(limit ?? TimeSpan.FromMinutes(15));
        Process? process=null;
        try
        {
            try { process=Process.Start(start); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
            {
                if (folder!=null && !Directory.Exists(folder)) throw new DeskError("FOLDER");
                throw new ModelError("AGENT_MISSING",true);
            }
            if (process==null) throw new ModelError("AGENT_MISSING",true);
            using var stopping=stop.Token.Register(()=>Kill(process));
            var stderr=new StderrTail();
            var problem=stderr.DrainAsync(process.StandardError);
            var stdinTask=WriteInputAsync(process.StandardInput,Prompt(turn,textOnly:textOnly),stop.Token);
            var reading=new Reading(onText);
            await ReadJsonLinesAsync(process.StandardOutput,line=>reading.Take(kind.Id,line),stop.Token).ConfigureAwait(false);
            await stdinTask.ConfigureAwait(false);
            await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
            var answer=reading.Answer.Trim();
            if (reading.Failed==null && process.ExitCode==0 && answer.Length>0)
                return new(answer,[],reading.Used ?? new(0,0));
            // A program it left behind may still hold stderr open. Wait briefly so normal stderr flushes, then move on.
            await Task.WhenAny(problem,Task.Delay(TimeSpan.FromMilliseconds(500),stop.Token)).ConfigureAwait(false);
            throw new ModelError(Cause(reading.Failed+"\n"+stderr.Value,reading.Started),true,usage:reading.Used);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ModelError("AGENT_SLOW",true); }
        finally
        {
            try
            {
                if (process!=null)
                {
                    Kill(process);
                    try { process.WaitForExit(1000); }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    process.Dispose();
                }
            }
            finally
            {
                try { spare?.Delete(true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    // R-52. The program's own words only tell the cases apart. They are never shown, logged or stored.
    private static string Cause(string text,bool started)=>
        !started && Says(text,"unknown option","unexpected argument","unknown feature flag","unrecognized option","unknown argument") ? "AGENT_VERSION" :
        Says(text,"not logged in","please log in","/login","login required","codex login",
        "unauthorized","401","no api key","authentication") ? "AGENT_LOGIN" : "AGENT_FAILED";

    private static bool Says(string text,params string[] words)=>words.Any(w=>text.Contains(w,StringComparison.OrdinalIgnoreCase));

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree:true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException) { }
    }

    private static async Task WriteInputAsync(StreamWriter stdin,string prompt,CancellationToken token)
    {
        try
        {
            await stdin.WriteAsync(prompt.AsMemory(),token).ConfigureAwait(false);
            stdin.Close();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    private static async Task ReadJsonLinesAsync(StreamReader reader,Action<string> onLine,CancellationToken token)
    {
        var buffer=new char[8192];
        var line=new StringBuilder();
        var skip=false;
        while (true)
        {
            var count=await reader.ReadAsync(buffer.AsMemory(),token).ConfigureAwait(false);
            if (count==0)
            {
                if (!skip && line.Length>1 && line[0]=='{') onLine(line.ToString().TrimEnd('\r'));
                return;
            }
            var start=0;
            for (var i=0;i<count;i++)
            {
                if (buffer[i]!='\n') continue;
                if (!skip)
                {
                    var len=i-start;
                    if (line.Length==0 && (len<=1 || buffer[start]!='{')) { }
                    else if (line.Length+len<=MaxOutputLineChars)
                    {
                        line.Append(buffer,start,len);
                        if (line.Length>1 && line[0]=='{') onLine(line.ToString().TrimEnd('\r'));
                    }
                }
                line.Clear();
                skip=false;
                start=i+1;
            }
            if (start<count && !skip)
            {
                var rem=count-start;
                if (line.Length==0 && buffer[start]!='{') skip=true;
                else if (line.Length+rem>MaxOutputLineChars) { line.Clear(); skip=true; }
                else line.Append(buffer,start,rem);
            }
        }
    }

    private sealed class StderrTail
    {
        private readonly Lock gate=new();
        private string kept="";
        internal string Value { get { lock (gate) return kept; } }
        internal async Task DrainAsync(StreamReader from)
        {
            var buffer=new char[2048];
            try
            {
                for (int n;(n=await from.ReadAsync(buffer).ConfigureAwait(false))>0;)
                {
                    var chunk=new string(buffer,0,n);
                    lock (gate)
                    {
                        var all=kept+chunk;
                        kept=all.Length>8192 ? all[^8192..] : all;
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }

    // The three programs report one JSON object per line. Unknown lines are skipped.
    private sealed class Reading(Action<string> onText)
    {
        // A line in its own format means it accepted the arguments and began.
        internal bool Started { get; private set; }
        internal string Answer { get; private set; }="";
        internal string? Failed { get; private set; }
        internal Usage? Used { get; private set; }
        private bool fresh=true;

        private void Say(string text) { if (text.Length==0) return; onText(text); fresh=text[^1]=='\n'; }
        private static string Clip(string text,int max)
        {
            if (text.Length<=max) return text;
            var cut=max;
            if (cut>0 && char.IsHighSurrogate(text[cut-1])) cut--;
            return text[..cut]+"…";
        }
        private void Look(string text)
        {
            text=string.Join(' ',text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
            Say((fresh ? "" : "\n\n")+"› 在看 "+Clip(text,96)+"\n\n");
        }
        private static string Text(JsonElement e,string name)=>e.ValueKind==JsonValueKind.Object &&
            e.TryGetProperty(name,out var v) && v.ValueKind==JsonValueKind.String ? v.GetString()! : "";
        private static JsonElement Part(JsonElement e,string name)=>e.ValueKind==JsonValueKind.Object &&
            e.TryGetProperty(name,out var v) ? v : default;
        private static int Count(JsonElement e,params string[] names)
        {
            foreach (var name in names)
                if (Part(e,name) is {ValueKind:JsonValueKind.Number} v && v.TryGetInt32(out var n) && n>=0) return n;
            return 0;
        }

        internal void Take(string agent,string line)
        {
            JsonDocument document;
            try { document=JsonDocument.Parse(line); }
            catch (JsonException) { return; }
            using (document)
            {
                var e=document.RootElement;
                Started=true;
                if (agent=="codex") Codex(e);
                else if (agent=="claude") Claude(e);
                else Pi(e);
            }
        }

        private void Codex(JsonElement e)
        {
            var item=Part(e,"item");
            switch (Text(e,"type"),Text(item,"type"))
            {
                case ("item.started","command_execution"): Look(Text(item,"command")); break;
                case ("item.completed","agent_message"):
                    Answer=Text(item,"text");
                    Say(Answer+"\n\n");
                    break;
                case ("turn.completed",_):
                    var used=Part(e,"usage");
                    Used=new(Count(used,"input_tokens"),Count(used,"output_tokens"),Count(used,"reasoning_output_tokens"),
                        CacheRead:Count(used,"cached_input_tokens"));
                    break;
                case ("turn.failed",_): Failed=Text(Part(e,"error"),"message")+" "; break;
            }
        }

        private void Claude(JsonElement e)
        {
            switch (Text(e,"type"))
            {
                case "stream_event":
                    if (Text(Part(Part(e,"event"),"delta"),"type")=="text_delta") Say(Text(Part(Part(e,"event"),"delta"),"text"));
                    break;
                case "assistant":
                    if (Part(Part(e,"message"),"content") is {ValueKind:JsonValueKind.Array} parts)
                        foreach (var part in parts.EnumerateArray())
                            if (Text(part,"type")=="tool_use")
                            {
                                var asked=Part(part,"input");
                                Look(Text(asked,"file_path") is {Length:>0} path ? Path.GetFileName(path) : Text(asked,"pattern"));
                            }
                    break;
                case "result":
                    var used=Part(e,"usage");
                    var read=Count(used,"cache_read_input_tokens");
                    Used=new(Count(used,"input_tokens")+read+Count(used,"cache_creation_input_tokens"),Count(used,"output_tokens"),CacheRead:read);
                    if (Part(e,"is_error").ValueKind==JsonValueKind.True) Failed=Text(e,"result")+" ";
                    else Answer=Text(e,"result");
                    break;
            }
        }

        private void Pi(JsonElement e)
        {
            switch (Text(e,"type"))
            {
                case "message_update":
                    var update=Part(e,"assistantMessageEvent");
                    if (Text(update,"type")=="text_delta") Say(Text(update,"delta"));
                    break;
                case "tool_execution_start":
                    var asked=Part(e,"args");
                    Look(Text(asked,"path") is {Length:>0} path ? path : Text(asked,"pattern"));
                    break;
                case "message_end":
                    var message=Part(e,"message");
                    if (Text(message,"role")!="assistant") break;
                    // It may try again by itself. Only how the last message ended counts.
                    Failed=Text(message,"errorMessage") is {Length:>0} error ? error : null;
                    if (Part(message,"content") is {ValueKind:JsonValueKind.Array} parts &&
                        string.Concat(parts.EnumerateArray().Where(p=>Text(p,"type")=="text").Select(p=>Text(p,"text"))) is {Length:>0} said)
                        Answer=said;
                    var used=Part(message,"usage");
                    Used=new(Count(used,"input"),Count(used,"output"),CacheRead:Count(used,"cacheRead"));
                    break;
            }
        }
    }
}
