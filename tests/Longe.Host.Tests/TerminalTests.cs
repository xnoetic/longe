using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Longe.Terminal;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>One trusted window: it follows the hub and types like the panel does.</summary>
internal sealed class TerminalWindow : IAsyncDisposable
{
    private readonly TerminalHub hub;
    private readonly CancellationTokenSource stop=new();
    private readonly TaskCompletionSource<string> hello=new();
    private readonly Dictionary<string,StringBuilder> text=[];
    private readonly Lock gate=new();
    private readonly Task loop;
    internal IReadOnlyList<TerminalView> Terminals { get; private set; }=[];
    internal AssistView? Assist { get; private set; }
    internal int Resets { get; private set; }
    internal string Client=>hello.Task.Result;

    internal TerminalWindow(TerminalHub source,Task? pause=null)
    {
        hub=source;
        loop=Task.Run(async()=>
        {
            await foreach (var frame in hub.FollowAsync(stop.Token))
            {
                if (frame.Kind=="hello") hello.SetResult(frame.Client!);
                else if (frame.Kind=="state") { Terminals=frame.Terminals!; Assist=frame.Assist; }
                else lock (gate)
                {
                    if (frame.Reset) { text[frame.Id!]=new(); Resets++; }
                    text[frame.Id!].Append(Encoding.UTF8.GetString(frame.Data!));
                }
                // Closing also ends the pause. A failed check must be reported, not wait here for ever.
                if (pause!=null && frame.Kind=="data")
                    await pause.WaitAsync(stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        });
        hello.Task.Wait(TimeSpan.FromSeconds(5));
    }

    internal string Text(string id) { lock (gate) return text.GetValueOrDefault(id)?.ToString() ?? ""; }
    internal bool Ends(string id,string word)
    {
        lock (gate) return text.TryGetValue(id,out var all) &&
            all.ToString(Math.Max(0,all.Length-600),Math.Min(600,all.Length)).Contains(word);
    }
    internal void Type(string id,string keys)=>hub.Input(Client,id,Encoding.UTF8.GetBytes(keys));

    internal static async Task Until(Func<bool> done,string what,int seconds=20)
    {
        var clock=Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed<TimeSpan.FromSeconds(seconds),"Timed out: "+what);
            await Task.Delay(20);
        }
    }
    internal Task Sees(string id,string pattern)=>Until(()=>Regex.IsMatch(Text(id),pattern,RegexOptions.Singleline),pattern+" in "+
        Regex.Escape(Text(id)[Math.Max(0,Text(id).Length-400)..]));

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await loop;
    }
}

// S-45, S-46, R-23. Real pseudo-terminals and real shells. Every process here is the test's own.
public sealed class TerminalTests : IAsyncLifetime
{
    private readonly string folder=Directory.CreateTempSubdirectory("longe-terminal-test-").FullName;
    private TerminalHub hub=new(["/usr/bin/false"]);

    public Task InitializeAsync()=>Task.CompletedTask;
    public async Task DisposeAsync()
    {
        await hub.DisposeAsync();
        Directory.Delete(folder,true);
    }

    private static bool Alive(int pid)
    {
        using var probe=Process.Start(new ProcessStartInfo("/bin/ps",["-o","stat=","-p",pid.ToString()]) {RedirectStandardOutput=true})!;
        var state=probe.StandardOutput.ReadToEnd().Trim();
        probe.WaitForExit();
        return state.Length>0 && !state.StartsWith('Z');
    }

    private ShellChoice Shell(string name)=>hub.Shells.First(s=>s.Name==name);

    [Fact]
    public async Task S45_ShellRunsInTheChosenFolderWithTheExactWindowSize()
    {
        await using var window=new TerminalWindow(hub);
        var view=hub.Open(window.Client,Shell("bash").Path,folder,91,27);
        window.Type(view.Id,"printf 'at:%s size:%s tty:%s\\n' \"$(pwd -P)\" \"$(stty size)\" \"$(test -t 0 && : </dev/tty && echo yes)\"\r");
        // /var is a link to /private/var on macOS, so compare the unique last part.
        await window.Sees(view.Id,"at:[^ ]*"+Path.GetFileName(folder)+" size:27 91 tty:yes");
        foreach (var (cols,rows) in new[]{(111,42),(57,13)})
        {
            hub.Resize(window.Client,view.Id,cols,rows);
            window.Type(view.Id,"echo now:$(stty size)\r");
            await window.Sees(view.Id,"now:"+rows+" "+cols);
        }
        window.Type(view.Id,"exit 7\r");
        await TerminalWindow.Until(()=>window.Terminals.Single().State=="exited","exit");
        Assert.Equal(7,window.Terminals.Single().ExitCode);
        Assert.Contains("now:13 57",window.Text(view.Id));
        Assert.Equal("TERMINAL_ENDED",Assert.Throws<TerminalError>(()=>window.Type(view.Id,"x")).Code);
    }

    [Fact]
    public async Task S45_ClosingATabEndsItsOwnProcessesAndNoOthers()
    {
        using var bystander=Process.Start("/bin/sleep","300");
        try
        {
            await using var window=new TerminalWindow(hub);
            var first=hub.Open(window.Client,Shell("bash").Path,folder,80,24);
            var second=hub.Open(window.Client,Shell("bash").Path,folder,80,24);
            window.Type(first.Id,"(trap '' HUP; echo stubborn; exec sleep 301) & sleep 302 & echo plain:$!\r");
            await window.Sees(first.Id,"plain:\\d+");
            window.Type(first.Id,"jobs -p | tr '\\n' ' ' | sed 's/^/jobs:/'; echo; sleep 303\r");
            await window.Sees(first.Id,"jobs:\\d+ \\d+");
            var pids=Regex.Match(window.Text(first.Id),"jobs:(\\d+) (\\d+)").Groups.Values.Skip(1)
                .Select(g=>int.Parse(g.Value)).Append(hub.Pid(first.Id)).ToArray();
            Assert.All(pids,pid=>Assert.True(Alive(pid)));
            var other=hub.Pid(second.Id);
            await hub.CloseAsync(first.Id);
            Assert.All(pids,pid=>Assert.False(Alive(pid)));
            Assert.True(Alive(other));
            Assert.False(bystander.HasExited);
            await TerminalWindow.Until(()=>window.Terminals.Select(t=>t.Id).SequenceEqual([second.Id]),"one tab");
        }
        finally { bystander.Kill(); }
    }

    // The owner decided on 2026-12-15: nothing outlives its shell, also with nohup.
    [Fact]
    public async Task S45_LeavingTheShellEndsWhatNohupKept()
    {
        await using var window=new TerminalWindow(hub);
        var view=hub.Open(window.Client,Shell("bash").Path,folder,80,24);
        window.Type(view.Id,"nohup sleep 304 >/dev/null 2>&1 & echo kept:$!\r");
        await window.Sees(view.Id,"kept:\\d+");
        var pid=int.Parse(Regex.Match(window.Text(view.Id),"kept:(\\d+)").Groups[1].Value);
        Assert.True(Alive(pid));
        // Some shells first warn about running jobs. A second exit then leaves.
        window.Type(view.Id,"exit 0\rexit 0\r");
        await TerminalWindow.Until(()=>window.Terminals.Single().State=="exited","exit");
        await TerminalWindow.Until(()=>!Alive(pid),"the nohup command to end");
        Assert.Equal(view.Id,window.Terminals.Single().Id);
    }

    [Fact]
    public async Task S45_StoppingTheHostEndsEveryTerminalAndItsPrivateFiles()
    {
        var own=new TerminalHub(["/usr/bin/false"]);
        await using var window=new TerminalWindow(own);
        var pids=Enumerable.Range(0,2).Select(_=>own.Pid(own.Open(window.Client,Shell("bash").Path,folder,80,24).Id)).ToArray();
        var root=own.RunDirectory!;
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute,File.GetUnixFileMode(root));
        var clock=Stopwatch.StartNew();
        await own.DisposeAsync();
        Assert.InRange(clock.Elapsed.TotalSeconds,0,6);
        Assert.All(pids,pid=>Assert.False(Alive(pid)));
        Assert.False(Directory.Exists(root));
        Assert.Throws<TerminalError>(()=>own.Open(window.Client,null,folder,80,24));
    }

    [Fact]
    public async Task S45_HostCredentialsAndSettingsNeverReachTheShell()
    {
        var env=ShellCatalog.Environments(new Dictionary<string,string>
        {
            ["PATH"]="/bin",["MY_API_KEY"]="k",["session_token"]="t",["DB_PASSWORD"]="p",["LONGE_DEV_HOME"]="/x",
            ["ASPNETCORE_ENVIRONMENT"]="Development",["EDITOR"]="vi"
        });
        Assert.Equal(["COLORTERM","EDITOR","LANG","PATH","TERM","TERM_PROGRAM"],env.Keys.Order(StringComparer.Ordinal));
        await using var window=new TerminalWindow(hub);
        var view=hub.Open(window.Client,Shell("bash").Path,folder,80,24);
        window.Type(view.Id,"echo \"seen:$(env | grep -c ^LONGE_)\"\r");
        await window.Sees(view.Id,"seen:0");
        Assert.Throws<TerminalError>(()=>hub.Open(window.Client,"/bin/echo",folder,80,24));
        Assert.Equal("NO_FOLDER",Assert.Throws<TerminalError>(()=>hub.Open(window.Client,null,"relative",80,24)).Code);
        Assert.Equal("NO_FOLDER",Assert.Throws<TerminalError>(()=>hub.Open(window.Client,null,Path.Combine(folder,"gone"),80,24)).Code);
        Assert.Equal("BAD_INPUT",Assert.Throws<TerminalError>(()=>hub.Resize(window.Client,view.Id,501,20)).Code);
    }

    [Fact]
    public async Task S46_OneWindowTypesAndAReloadKeepsTheSameShell()
    {
        var first=new TerminalWindow(hub);
        var view=hub.Open(first.Client,Shell("bash").Path,folder,80,24);
        var pid=hub.Pid(view.Id);
        first.Type(view.Id,"echo kept-$((40+2))\r");
        await first.Sees(view.Id,"kept-42");
        await using var second=new TerminalWindow(hub);
        await second.Sees(view.Id,"kept-42");
        Assert.Equal("TERMINAL_READONLY",Assert.Throws<TerminalError>(()=>second.Type(view.Id,"x")).Code);
        Assert.Equal("TERMINAL_READONLY",Assert.Throws<TerminalError>(()=>hub.Resize(second.Client,view.Id,70,20)).Code);
        hub.Claim(second.Client,view.Id,false);
        Assert.Throws<TerminalError>(()=>second.Type(view.Id,"x"));
        hub.Claim(second.Client,view.Id,true);
        second.Type(view.Id,"echo moved-$((1+1))\r");
        await first.Sees(view.Id,"moved-2");
        Assert.Throws<TerminalError>(()=>first.Type(view.Id,"x"));
        await second.DisposeAsync();
        await TerminalWindow.Until(()=>first.Terminals.Single().Control==null,"released");
        hub.Claim(first.Client,view.Id,false);
        first.Type(view.Id,"echo back-$((2+1))\r");
        await first.Sees(view.Id,"back-3");
        Assert.Equal(pid,hub.Pid(view.Id));
        await first.DisposeAsync();
        Assert.Equal("TERMINAL_WINDOW",Assert.Throws<TerminalError>(()=>hub.Claim(first.Client,view.Id,true)).Code);
    }

    [Fact]
    public async Task S46_ASlowWindowGetsTheLatestScreenInsteadOfAnEndlessQueue()
    {
        var resume=new TaskCompletionSource();
        await using var slow=new TerminalWindow(hub,resume.Task);
        var view=hub.Open(slow.Client,Shell("bash").Path,folder,80,24);
        await using var quick=new TerminalWindow(hub);
        slow.Type(view.Id,"seq 1 400000 | sed s/^/line-/; echo flood-$((6*7))\r");
        await TerminalWindow.Until(()=>quick.Ends(view.Id,"flood-42"),"the flood",60);
        // Its one frame may already hold the echoed command, but never the end of the output.
        Assert.DoesNotContain("flood-42",slow.Text(view.Id));
        resume.SetResult();
        await TerminalWindow.Until(()=>slow.Ends(view.Id,"flood-42"),"the slow window",30);
        Assert.True(slow.Resets>=2);
        Assert.InRange(slow.Text(view.Id).Length,1,3*1024*1024);
        // The retained screen begins at a whole line, never inside a control sequence.
        Assert.Matches("^line-\\d+\r\n",slow.Text(view.Id)[..Math.Min(40,slow.Text(view.Id).Length)]);
    }

    [Fact]
    public void S46_TheRingKeepsOnlyTheNewestBytes()
    {
        var ring=new OutputRing(64);
        ring.Append("first\n"u8);
        Assert.Equal(("first\n",6L,true),Show(ring.Read(-1,100)));
        ring.Append(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(10,20).Select(i=>"row"+i+"\n"))));
        var (text,next,reset)=Show(ring.Read(6,1000));
        Assert.True(reset);
        Assert.StartsWith("row",text);
        Assert.EndsWith("row29\n",text);
        Assert.Equal(("",next,false),Show(ring.Read(next,10)));
        ring.Append(new byte[500]);
        Assert.Equal(64,ring.Read(next+500-64,1000).Bytes.Length);

        static (string,long,bool) Show((byte[] Bytes,long Next,bool Reset) r)=>(Encoding.ASCII.GetString(r.Bytes),r.Next,r.Reset);
    }

    private sealed class ManualClock : TimeProvider
    {
        internal TimeSpan Now;
        public override long GetTimestamp()=>Now.Ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan dueTime,TimeSpan period)=>new Never();
        private sealed class Never : ITimer
        {
            public bool Change(TimeSpan dueTime,TimeSpan period)=>true;
            public void Dispose() { }
            public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task S46_OnlyAnIdleShellNobodyWatchesIsRetired()
    {
        var clock=new ManualClock();
        await using var own=new TerminalHub(["/usr/bin/false"],clock);
        var window=new TerminalWindow(own);
        var idle=own.Open(window.Client,Shell("bash").Path,folder,80,24);
        var busy=own.Open(window.Client,Shell("bash").Path,folder,80,24);
        window.Type(busy.Id,"echo ready-$((3*3)); sleep 304\r");
        window.Type(idle.Id,"echo ready-$((3*3))\r");
        await window.Sees(busy.Id,"ready-9");
        await window.Sees(idle.Id,"ready-9.*\\$ ?$");
        await Task.Delay(200);
        clock.Now=TimeSpan.FromHours(3);
        own.Sweep();
        Assert.Equal(2,window.Terminals.Count);
        await window.DisposeAsync();
        own.Sweep();
        clock.Now+=TimeSpan.FromHours(1.9);
        own.Sweep();
        clock.Now+=TimeSpan.FromHours(.2);
        own.Sweep();
        await using var later=new TerminalWindow(own);
        await TerminalWindow.Until(()=>later.Terminals.Select(t=>t.Id).SequenceEqual([busy.Id]),"only the busy one");
    }
}

// S-47 to S-49, R-23. A real zsh with its own empty configuration, never the developer's.
public sealed class SuggestionTests : IAsyncLifetime
{
    private static readonly string? Zsh=new[]{"/bin/zsh","/usr/bin/zsh"}.FirstOrDefault(File.Exists);
    private readonly string home=Directory.CreateTempSubdirectory("longe-suggest-test-").FullName;
    private readonly List<string> asked=[];
    private TerminalHub hub=null!;
    private TerminalWindow window=null!;
    private string id="";
    private int from;

    public async Task InitializeAsync()
    {
        Assert.True(Zsh!=null,"zsh is required for the suggestion checks");
        Directory.CreateDirectory(Path.Combine(home,"work","alpha-notes"));
        Directory.CreateDirectory(Path.Combine(home,"bin"));
        var tool=Path.Combine(home,"bin","longeqxcmd");
        File.WriteAllText(tool,"#!/bin/sh\necho ran-tool\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tool,UnixFileMode.UserRead|UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(home,".zshrc"),"HISTFILE=$ZDOTDIR/history\nHISTSIZE=100\nSAVEHIST=100\n"+
            "PROMPT='> '\nalias mine='echo from-user-file'\n");
        File.WriteAllText(Path.Combine(home,"history"),"echo status-done\necho one two three\n");
        hub=new(["/usr/bin/false"]) {Inherited=new Dictionary<string,string>
            {["PATH"]=Path.Combine(home,"bin")+":/usr/bin:/bin",["HOME"]=home,["ZDOTDIR"]=home}};
        window=new(hub);
        id=hub.Open(window.Client,hub.Shells.First(s=>s.Name=="zsh").Path,Path.Combine(home,"work"),100,30).Id;
        await Prompts(1);
    }
    public async Task DisposeAsync()
    {
        await window.DisposeAsync();
        await hub.DisposeAsync();
        Directory.Delete(home,true);
    }

    private static string Plain(string raw)=>Regex.Replace(raw,"\u001b(\\[[0-9;?]*[A-Za-z]|\\][^\u0007]*\u0007)","");
    private Task Prompts(int count)=>TerminalWindow.Until(()=>
        Regex.Matches(window.Text(id),"\u001b\\]133;A\u0007").Count>=count &&
        window.Text(id).TrimEnd().EndsWith("\u001b[?2004h",StringComparison.Ordinal),"prompt "+count+Tail(),30);
    private string Tail()=>" in "+Regex.Escape(window.Text(id)[Math.Max(0,window.Text(id).Length-300)..]);
    private string Fresh=>window.Text(id)[from..];
    private int PromptCount=>Regex.Matches(window.Text(id),"\u001b\\]133;A\u0007").Count;
    private void Press(string keys)
    {
        from=window.Text(id).Length;
        window.Type(id,keys);
    }
    private async Task Ghost(string typed,string expected)
    {
        Press(typed);
        // Grey text is drawn after the typed part, then the cursor moves back over it.
        await TerminalWindow.Until(()=>Regex.Matches(Fresh,"\u001b\\[90m([^\u001b\b]*)").Aggregate("",(a,m)=>a+m.Groups[1].Value)
            .EndsWith(expected,StringComparison.Ordinal),"grey "+expected+" after "+typed+Tail());
    }
    private async Task<string> Run(string keys)
    {
        var count=PromptCount;
        Press(keys);
        await Prompts(count+1);
        return Plain(Fresh);
    }

    [Fact]
    public async Task S47_HistoryIsGreyUntilAcceptedWholeByWordOrNotAtAll()
    {
        await Ghost("echo st","atus-done");
        Press("\u001b[C");
        Assert.Contains("\nstatus-done",await Run("\r"));
        await Ghost("echo o","ne two three");
        Press("\u001b[1;3C");
        await Task.Delay(150);
        Press("\u001bf");
        await Task.Delay(150);
        Assert.Contains("\none two\r",await Run("\r"));
        // Enter runs what was typed. The rest of the suggestion leaves the screen with it.
        await Ghost("echo on","e two");
        var ran=await Run("\r");
        Assert.Contains("\non\r",ran);
        Assert.DoesNotContain("two",ran);
        // An emptied line and a recalled one have no leftover suggestion to accept.
        await Ghost("echo o","n");
        Press("\u0015x\u007f");
        await Task.Delay(300);
        Assert.DoesNotContain("\u001b[90m",Fresh);
        await Ghost("echo st","atus-done");
        Press("\u001b[A");
        await Task.Delay(300);
        Press("\u001b[C");
        await Task.Delay(150);
        Assert.DoesNotContain("done",await Run("\u0005\r"));
        Assert.Contains("from-user-file",await Run("mine\r"));
        Assert.Contains("rc:"+home+" dir:0",await Run("echo rc:$ZDOTDIR dir:$(env | grep -c LONGE_)\r"));
    }

    [Fact]
    public async Task S47_CommandsAndPathsCompleteInTheBackgroundAndCanBeTurnedOff()
    {
        await Ghost("longeqx","cmd");
        Press("\u001b[C");
        Assert.Contains("ran-tool",await Run("\r"));
        await Ghost("ls alp","ha-notes/");
        // A long burst of keys is answered once, at its end.
        Press("\u0015"+new string('q',200));
        var clock=Stopwatch.StartNew();
        await TerminalWindow.Until(()=>Plain(Fresh).Count(c=>c=='q')>=200,"typing");
        Assert.InRange(clock.ElapsedMilliseconds,0,5000);
        hub.Choose(false,false);
        await Run("\u0015\r");
        Press("echo status-d");
        await Task.Delay(900);
        Assert.DoesNotContain("\u001b[90m",Fresh);
        Assert.Contains("\nstatus-d\r",await Run("\r"));
    }

    [Fact]
    public async Task S48_TheModelIsLastAndOnlyWhileTurnedOn()
    {
        Press("zz-none -q");
        await Task.Delay(1200);
        Assert.DoesNotContain("\u001b[90m",Fresh);
        hub.EnableModel("模型","目的地",(line,_)=>
        {
            lock (asked) asked.Add(line);
            return Task.FromResult<string?>(line.EndsWith("-q",StringComparison.Ordinal) ? " --from-model" : null);
        });
        await Run("\u0015\r");
        await Ghost("zz-none -q"," --from-model");
        Press("\u0015");
        // A local answer never reaches the model.
        await Ghost("echo one","two three");
        await Run("\u0015\r");
        lock (asked) Assert.Equal(["zz-none -q"],asked);
        hub.DisableModel();
        Press("zz-none -q");
        await Task.Delay(1200);
        Assert.DoesNotContain("\u001b[90m",Fresh);
        lock (asked) Assert.Single(asked);
        Assert.Null(window.Assist!.Label);
    }

    [Fact]
    public async Task S48_ARevokedModelTurnsItselfOffAndOtherFailuresAreShown()
    {
        var code="TIMEOUT";
        hub.EnableModel("模型","目的地",(_,_)=>throw new TerminalError(code));
        await Run("\r");
        Press("zz-none -a");
        await TerminalWindow.Until(()=>window.Assist!.Issue=="TIMEOUT","issue");
        Assert.Equal("目的地",window.Assist!.Destination);
        code="REVOKED";
        Press("b");
        await TerminalWindow.Until(()=>window.Assist!.Label==null,"off");
        Assert.Equal("REVOKED",window.Assist!.Issue);
    }

    [Fact]
    public async Task S49_AHiddenAnswerIsNeverSuggestedRecordedOrSent()
    {
        hub.EnableModel("模型","目的地",(line,_)=>
        {
            lock (asked) asked.Add(line);
            return Task.FromResult<string?>("LEAK");
        });
        await Run("\r");
        const string secret="synthetic-pass-phrase";
        Press("read -s answer\r");
        await TerminalWindow.Until(()=>Fresh.Contains("133;C",StringComparison.Ordinal),"reading");
        window.Type(id,secret);
        await Task.Delay(900);
        Assert.DoesNotContain("\u001b[90m",Fresh[Fresh.IndexOf("133;C",StringComparison.Ordinal)..]);
        await Run("\r");
        Assert.Contains("length:21",await Run("echo length:${#answer}; fc -W\r"));
        Assert.DoesNotContain(secret,window.Text(id));
        Assert.DoesNotContain(secret,File.ReadAllText(Path.Combine(home,"history")));
        lock (asked) Assert.DoesNotContain(asked,line=>line.Contains("synthetic",StringComparison.Ordinal));
    }

    [Fact]
    public async Task S49_TheSuggestionSocketOnlyAnswersOneLineToTheOwner()
    {
        var own=Directory.GetDirectories(hub.RunDirectory!).Single(d=>File.Exists(Path.Combine(d,"sources")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute,File.GetUnixFileMode(own));
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(Path.Combine(own,"s")));
        }
        async Task<string> Ask(string line)
        {
            var answer=new MemoryStream();
            Assert.Equal(0,await SuggestionClient.RunAsync(own,new MemoryStream(Encoding.UTF8.GetBytes(line)),answer));
            return Encoding.UTF8.GetString(answer.ToArray());
        }
        Assert.Equal("",await Ask("git st"));
        hub.EnableModel("模型","目的地",(line,_)=>Task.FromResult<string?>("["+line+"]"));
        Assert.Equal("[git st]",await Ask("git st"));
        Assert.Equal("",await Ask(new string('x',9000)));
    }

    private static string Reported(TerminalView view,string line)=>"\u001b]133;L;"+view.Mark+";"+line+"\u0007";

    // S-45, R-23, D-42. The panel offers to run a command again, so the report has to be the exact line
    // and has to come from the shell itself.
    [Fact]
    public async Task R23_ZshReportsTheWholeTypedLineUnderAMarkThatProgramsCannotSee()
    {
        var view=hub.Open(window.Client,hub.Shells.First(s=>s.Name=="zsh").Path,Path.Combine(home,"work"),100,30,"ws-alpha",fallbackHome:true);
        Assert.Equal(("ws-alpha",true),(view.Workspace,view.FallbackHome));
        Assert.Matches("^[0-9a-f]{32}$",view.Mark);
        Assert.NotEqual(view.Mark,window.Terminals.First(t=>t.Id==id).Mark);
        await TerminalWindow.Until(()=>window.Text(view.Id).Contains("\u001b]7;file:///",StringComparison.Ordinal),"first folder",30);
        window.Type(view.Id,"cd alpha-notes && echo osc-$((40+2))\r");
        await window.Sees(view.Id,"osc-42");
        await TerminalWindow.Until(()=>window.Text(view.Id).Contains(Reported(view,"cd alpha-notes && echo osc-$((40+2))"),StringComparison.Ordinal) &&
            Regex.IsMatch(window.Text(view.Id),"\u001b\\]7;file://[^\u0007]*/alpha-notes\u0007"),"line and new folder",30);
        // Longer than any label, with characters the report has to carry unchanged.
        var long_=new string('y',600);
        window.Type(view.Id,"printf '%s\\n' 100%25 "+long_+" | wc -c\r");
        await TerminalWindow.Until(()=>window.Text(view.Id).Contains(Reported(view,"printf '%25s\\n' 100%2525 "+long_+" | wc -c"),StringComparison.Ordinal),"long line",30);
        window.Type(view.Id,"for n in 1 2; do\recho loop-$n\rdone\r");
        await window.Sees(view.Id,"loop-2");
        await TerminalWindow.Until(()=>window.Text(view.Id).Contains(Reported(view,"for n in 1 2; do%0Aecho loop-$n%0Adone"),StringComparison.Ordinal),"several lines",30);
        window.Type(view.Id,"echo seen:$(env | grep -c LONGE_TERMINAL)\r");
        await window.Sees(view.Id,"seen:0");
        await hub.CloseAsync(view.Id);
    }

    // bash has no hook for the typed line. $BASH_COMMAND alone would report `cd alpha-notes` here.
    [Fact]
    public async Task R23_BashReportsTheTypedLineOrNothing()
    {
        File.WriteAllText(Path.Combine(home,".bashrc"),"PS1='$ '\nHISTCONTROL=ignoreboth\nHISTFILE=\"$HOME/bash_history\"\n");
        File.WriteAllText(Path.Combine(home,"bash_history"),"echo from-last-time\n");
        var view=hub.Open(window.Client,hub.Shells.First(s=>s.Name=="bash").Path,Path.Combine(home,"work"),100,30);
        await TerminalWindow.Until(()=>window.Text(view.Id).Contains("\u001b]133;A\u0007",StringComparison.Ordinal),"first prompt",30);
        // Not recorded by bash, so the newest entry is another command. It must not be reported.
        window.Type(view.Id," echo quiet-$((1+1))\r");
        await window.Sees(view.Id,"quiet-2");
        window.Type(view.Id,"cd alpha-notes && echo whole-$((1+2))\r");
        await window.Sees(view.Id,"whole-3");
        await TerminalWindow.Until(()=>window.Text(view.Id).Contains(Reported(view,"cd alpha-notes && echo whole-$((1+2))"),StringComparison.Ordinal),"typed line",30);
        // What the hooks run between two commands must not disturb what the second one reads.
        window.Type(view.Id,"[[ abc =~ (b) ]]\r");
        window.Type(view.Id,"echo kept:${BASH_REMATCH[1]} status:$?\r");
        await window.Sees(view.Id,"kept:b status:0");
        window.Type(view.Id,"echo seen:$(env | grep -c LONGE_TERMINAL)\r");
        await window.Sees(view.Id,"seen:0");
        Assert.DoesNotContain("from-last-time",window.Text(view.Id));
        Assert.DoesNotContain(";L;"+view.Mark+"; echo quiet",window.Text(view.Id));
        Assert.Equal(4,Regex.Count(window.Text(view.Id),"\u001b\\]133;L;"));
        await hub.CloseAsync(view.Id);
    }
}
