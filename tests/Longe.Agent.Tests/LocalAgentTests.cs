using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// Workbench R-50..R-53, S-85..S-88 (D-101). Stand-in programs take the place of Codex, Claude Code and pi. They show what
// Longe starts, with which rights and surroundings, and what it makes of the output. No real account is used here.
public sealed class LocalAgentTests
{
    private sealed class Bench : IDisposable
    {
        internal readonly string Root=Directory.CreateTempSubdirectory("longe-stand-in-").FullName;
        internal string At(string name)=>Path.Combine(Root,name);
        internal string Read(string name)=>File.ReadAllText(At(name));
        internal bool Has(string name)=>File.Exists(At(name));

        // A script that first writes down how it was started.
        internal LocalAgent Agent(string id,string body,TimeSpan? limit=null,string? folder=null)
        {
            var kind=LocalAgents.Named(id)!;
            File.WriteAllText(At(id),"#!/bin/sh\n: >'"+At("args")+"'\nfor a in \"$@\"; do printf '%s\\n' \"$a\" >>'"+At("args")+"'; done\n"+
                "pwd >'"+At("cwd")+"'\nenv >'"+At("env")+"'\n"+body+"\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(At(id),(UnixFileMode)0b111_000_000);
            return new(kind,()=>[kind.Package],_=>File.Exists(At(id)) ? At(id) : null,folder,limit);
        }
        public void Dispose()=>Directory.Delete(Root,true);
    }

    private static Turn Ask(params Line[] lines)=>new(Wire.Id(),Wire.Id(),"1/1/"+Wire.Id(),Stage.Answer,"",lines,[],null,[]);
    private static string Card(string id,[CallerFilePath] string here="")=>File.ReadAllText(
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!,"..","..","web","shelf",id,"card.html")));

    private static async Task<(Completion? Said,string? Code,string Shown)> Run(LocalAgent agent,Turn? turn=null,CancellationToken token=default)
    {
        var shown="";
        try { return (await agent.BeginAsync(turn ?? Ask(new("system","规则"),new("user","看看这里")),t=>shown+=t,token),null,shown); }
        catch (ModelError e) { Assert.True(e.Settled); return (null,e.Code,shown); }
    }

    // R-50, R-52. The exact arguments. Reading only holds because of them, so a change here is a change of the rule.
    [Theory]
    [InlineData("codex","exec --json --ephemeral --skip-git-repo-check -s read-only --ignore-user-config --ignore-rules "+
        "--disable apps --disable plugins --disable hooks --disable browser_use --disable computer_use -")]
    [InlineData("claude","-p --output-format stream-json --verbose --include-partial-messages --no-session-persistence "+
        "--restricted --strict-mcp-config --tools Read,Grep,Glob")]
    [InlineData("pi","--mode json --no-session --no-extensions --no-mcp --no-approve --tools read,grep,find,ls --print")]
    public async Task R52_StartsEachProgramWithFixedReadOnlyArguments(string id,string expected)
    {
        using var bench=new Bench();
        await Run(bench.Agent(id,"cat >/dev/null"));
        Assert.Equal(expected.Split(' '),bench.Read("args").TrimEnd('\n').Split('\n'));
        // S-86. The card shows the owner the same line.
        Assert.Contains("<code>"+id+" "+expected+"</code>",Card(id));
    }

    [Fact]
    public async Task R52_PassesTheQuestionOnInputAndOnlyNamedSurroundings()
    {
        using var bench=new Bench();
        Environment.SetEnvironmentVariable("LONGE_LOCAL_AGENT_PROBE","not for them");
        try { await Run(bench.Agent("codex","cat >'"+bench.At("asked")+"'"),
            Ask(new("system","内部规则"),new("user","先前的话"),new("assistant","先前的答复"),new("user","这次的话 $(id)"))); }
        finally { Environment.SetEnvironmentVariable("LONGE_LOCAL_AGENT_PROBE",null); }
        var asked=bench.Read("asked");
        Assert.Contains("只看不写",asked);
        Assert.Contains("用户之前说：\n先前的话",asked);
        Assert.Contains("之前的答复：\n先前的答复",asked);
        Assert.EndsWith("用户这次说：\n这次的话 $(id)\n",asked);
        Assert.DoesNotContain("内部规则",asked);
        // What was said never becomes an argument, where other local users could read it.
        Assert.DoesNotContain("这次的话",bench.Read("args"));
        var allowed=new HashSet<string>(["HOME","USER","LOGNAME","SHELL","LANG","LC_ALL","LC_CTYPE","TMPDIR","HTTP_PROXY","HTTPS_PROXY",
            "ALL_PROXY","NO_PROXY","http_proxy","https_proxy","all_proxy","no_proxy","CODEX_HOME","CLAUDE_CONFIG_DIR","PI_CODING_AGENT_DIR","PATH",
            // Written by the shell of this stand-in itself, and by macOS.
            "PWD","OLDPWD","SHLVL","_","__CF_USER_TEXT_ENCODING"]);
        Assert.All(bench.Read("env").TrimEnd('\n').Split('\n').Where(l=>l.Contains('=')),l=>Assert.Contains(l.Split('=')[0],allowed));
    }

    [Fact]
    public async Task R52_WorksInTheProjectOrInAnEmptyFolderThatIsDeleted()
    {
        using var bench=new Bench();
        await Run(bench.Agent("codex","cat >/dev/null; ls -A >'"+bench.At("held")+"'"));
        var spare=bench.Read("cwd").Trim();
        Assert.Contains("longe-agent-",spare);
        Assert.Equal("",bench.Read("held"));
        Assert.False(Directory.Exists(spare));
        var project=Directory.CreateDirectory(bench.At("project")).FullName;
        await Run(bench.Agent("codex","cat >/dev/null").In(project));
        Assert.EndsWith("/project",bench.Read("cwd").Trim());
        Assert.True(Directory.Exists(project));
    }

    [Theory]
    [InlineData("codex","""
        {"type":"thread.started","thread_id":"t"}
        {"type":"item.started","item":{"type":"command_execution","command":"rg 会议室"}}
        {"type":"item.completed","item":{"type":"agent_message","text":"找到了"}}
        {"type":"turn.completed","usage":{"input_tokens":12,"cached_input_tokens":4,"output_tokens":3,"reasoning_output_tokens":1}}
        ""","› 在看 rg 会议室")]
    [InlineData("claude","""
        {"type":"system","subtype":"init"}
        {"type":"assistant","message":{"content":[{"type":"tool_use","name":"Read","input":{"file_path":"/some/where/rules.md"}}]}}
        {"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"找到了"}}}
        {"type":"result","is_error":false,"result":"找到了","usage":{"input_tokens":6,"cache_read_input_tokens":4,"cache_creation_input_tokens":2,"output_tokens":3}}
        ""","› 在看 rules.md")]
    [InlineData("pi","""
        {"type":"tool_execution_start","toolName":"read","args":{"path":"rules.md"}}
        {"type":"message_end","message":{"role":"assistant","content":[],"errorMessage":"overloaded"}}
        {"type":"message_update","assistantMessageEvent":{"type":"text_delta","delta":"找到了"}}
        {"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"找到了"}],"usage":{"input":12,"output":3,"cacheRead":4}}}
        ""","› 在看 rules.md")]
    public async Task R50_ShowsWhatItReadsAndKeepsItsLastAnswer(string id,string output,string look)
    {
        using var bench=new Bench();
        File.WriteAllText(bench.At("lines"),output+"\nnot json\n");
        var (said,code,shown)=await Run(bench.Agent(id,"cat >/dev/null; cat '"+bench.At("lines")+"'"));
        Assert.Null(code);
        Assert.Equal("找到了",said!.Text);
        Assert.Contains(look,shown);
        Assert.Contains("找到了",shown);
        Assert.Equal((12,3,4),(said.Usage.Input,said.Usage.Output,said.Usage.CacheRead));
    }

    // R-52. Each way it can fail has its own next step, and its own words never reach the owner.
    [Theory]
    [InlineData("codex","echo \"error: unexpected argument '--ignore-rules' found\" >&2; exit 2","AGENT_VERSION")]
    [InlineData("codex","echo 'Unknown feature flag: hooks' >&2; exit 1","AGENT_VERSION")]
    [InlineData("claude","echo \"error: unknown option '--restricted'\" >&2; exit 1","AGENT_VERSION")]
    [InlineData("claude","echo '{\"type\":\"result\",\"is_error\":true,\"result\":\"Not logged in · Please run /login\"}'; exit 1","AGENT_LOGIN")]
    [InlineData("codex","echo '{\"type\":\"thread.started\"}'; echo '{\"type\":\"turn.failed\",\"error\":{\"message\":\"unexpected status 401 Unauthorized\"}}'; exit 1","AGENT_LOGIN")]
    [InlineData("pi","echo 'No API key found' >&2; exit 1","AGENT_LOGIN")]
    [InlineData("codex","echo '{\"type\":\"thread.started\"}'; echo 'unknown option in a tool' >&2; exit 1","AGENT_FAILED")]
    [InlineData("claude","exit 0","AGENT_FAILED")]
    [InlineData("pi","kill -9 $$","AGENT_FAILED")]
    public async Task R52_TellsTheFailuresApart(string id,string body,string expected)
    {
        using var bench=new Bench();
        var (said,code,_)=await Run(bench.Agent(id,"cat >/dev/null; "+body));
        Assert.Null(said);
        Assert.Equal(expected,code);
    }

    [Fact]
    public async Task R52_MissingOrUnusableProgramIsNotAFailureOfTheAgent()
    {
        using var bench=new Bench();
        var gone=bench.Agent("codex","exit 0");
        File.Delete(bench.At("codex"));
        Assert.False(gone.Found);
        Assert.Equal("AGENT_MISSING",(await Run(gone)).Code);
        var closed=bench.Agent("codex","exit 0");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(bench.At("codex"),UnixFileMode.UserRead);
        Assert.Equal("AGENT_MISSING",(await Run(closed)).Code);
    }

    // R-52. Neither a stop nor the time limit leaves a program behind, including one it started itself.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R52_StoppingEndsEverythingItStarted(bool byOwner)
    {
        using var bench=new Bench();
        var agent=bench.Agent("codex","[ -e '"+bench.At("warm")+"' ] || exit 0\nsleep 300 &\necho $! >'"+bench.At("child")+"'\necho $$ >'"+bench.At("self")+
            "'\n: >'"+bench.At("ready")+"'\nwait",byOwner ? null : TimeSpan.FromSeconds(6));
        // The system looks at a new program before its first start. That must not eat the time measured here.
        await Run(agent);
        File.WriteAllText(bench.At("warm"),"");
        using var stop=new CancellationTokenSource();
        var running=Run(agent,token:stop.Token);
        for (var i=0;i<3000 && !bench.Has("ready") && !running.IsCompleted;i++) await Task.Delay(10);
        if (byOwner) { stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>running); }
        else Assert.Equal("AGENT_SLOW",(await running).Code);
        foreach (var name in new[]{"self","child"})
        {
            var id=int.Parse(bench.Read(name));
            var over=false;
            for (var i=0;i<300 && !over;i++)
            {
                try { using var p=Process.GetProcessById(id); over=p.HasExited; }
                catch (ArgumentException) { over=true; }
                if (!over) await Task.Delay(10);
            }
            Assert.True(over,name+" is still running");
        }
        Assert.False(Directory.Exists(bench.Read("cwd").Trim()));
    }

    // S-85, S-87, R-51. The page of the workbench cannot hand content to a local agent by itself.
    [Fact]
    public async Task R51_OnlyTheOwnerHandsAConversationOver()
    {
        using var bench=new Bench();
        var agent=bench.Agent("codex","cat >/dev/null; echo '{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"好\"}}'");
        await Run(agent);
        await using var t=new TestSession([new PracticeModel(),agent]);
        var id=Wire.Id();
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Call("create",new {session=id,agent="codex"})).Code);
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("nod",new {agent="codex"})).Code);
        Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>t.Call("nod",new {agent="liupei"},true)).Code);
        Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>t.Call("create",new {session=id,agent="someone"})).Code);
        // R-51. The tutorial stays on this computer. Its practice files go to nobody.
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Route("agent:codex",[],true)).Code);
        t.Call("nod",new {agent="codex"},true);
        t.Call("create",new {session=id,agent="codex"});
        // A repeated create after a lost answer finds the same conversation, and does not need another nod.
        t.Call("create",new {session=id,agent="codex"});
        t.Id=id;
        var opened=t.Snapshot();
        Assert.Equal("codex",opened.GetProperty("agent").GetString());
        Assert.True(opened.GetProperty("authorized").GetBoolean());
        Assert.False(opened.GetProperty("canWrite").GetBoolean());
        t.Send("你好");
        await t.Wait();
        Assert.Equal("好",Assert.Single(t.Notes("answer")).GetProperty("text").GetString());
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Call("create",new {session=Wire.Id(),agent="codex"})).Code);
    }

    // S-88. Going back needs no confirmation, keeps the conversation and leaves no consent behind.
    [Fact]
    public async Task S88_TakingItBackKeepsWhatWasSaid()
    {
        using var bench=new Bench();
        var agent=bench.Agent("claude","cat >/dev/null; echo '{\"type\":\"result\",\"is_error\":false,\"result\":\"好\"}'");
        await Run(agent);
        await using var t=new TestSession([new PracticeModel(),agent]);
        t.Call("nod",new {agent="claude"},true);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id,agent="claude"});
        var sent=t.Send("你好");
        await t.Wait();
        t.Call("organize",new {session=t.Id,expected=t.Seq,action="agent",text="longe"});
        var back=t.Snapshot();
        Assert.Equal(("longe","",false),(back.GetProperty("agent").GetString(),back.GetProperty("model").GetString(),
            back.GetProperty("authorized").GetBoolean()));
        Assert.Equal("好",Assert.Single(t.Notes("answer")).GetProperty("text").GetString());
        // A repeated request is still answered from the journal, whoever sits there now.
        Assert.Equal("accepted",t.Call("submit",sent).GetProperty("state").GetString());
    }
}
