using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.CrashFixture;

// S-7. The parent holds the only process handle and kills this dedicated child after the
// exact durable boundary. Do not accept paths, commands, credentials, or arbitrary input.
public static class Probe
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length!=3 || !Wire.ValidId(args[0]) || !int.TryParse(args[2],out var seed)) return 2;
        var root=Path.Combine(Path.GetTempPath(),"longe-crash-"+args[0]);
        if (!Directory.Exists(root) || Directory.EnumerateFileSystemEntries(root).Any()) return 3;
        root=ProjectFile.RootPath(root);
        // S-9, R-22. A fixed command in the synthetic profile. Killing only this
        // host must end its shell and background child without any managed cleanup.
        if (args[1]=="command-group")
        {
            var info=new System.Diagnostics.ProcessStartInfo("/bin/bash")
            {
                WorkingDirectory=root,
                ArgumentList={"-c","/bin/sleep 40 & echo $$ $!; wait"}
            };
            info.Environment.Clear();
            await using var command=new CommandProcess(info,Longe.LocalStorage.LocalPathProbe.Inspect(root).Identity);
            command.Start();
            Console.WriteLine(await command.StandardOutput.ReadLineAsync());
            Console.Out.Flush();
            return await command.WaitForExitAsync();
        }
        void Pause(string at)
        {
            if (at!=args[1]) return;
            Console.WriteLine("paused");
            Console.Out.Flush();
            Thread.Sleep(TimeSpan.FromSeconds(40));
            throw new TimeoutException();
        }
        if (args[1]=="collaboration-checkpoint")
            return await InterruptAfterCheckpoint(args[0], root, Pause);
        var marker=TimeProvider.System;
        var store=Path.Combine(root,"log");
        var app=new DeskBinding("probe",store,1,"probe",["sessions@1","agent@1","materials@1","documents@1"],
            "doc", (action,token)=>{token.ThrowIfCancellationRequested(); action();return Task.CompletedTask;});
        var effects=new DocumentService(Path.Combine(root,"effects"),app.Identity,marker)
        {
            Fault=phase=>
            {
                if (phase=="published") File.AppendAllText(Path.Combine(root,"observed"),"1");
                Pause(phase);
            }
        };
        // D-109. Hold the first request until both synthetic inputs are queued.
        var steering=args[1].StartsWith("steer-",StringComparison.Ordinal);
        var probe=new ProbeAdapter(seed);
        var model=steering ? new SteerProbe(probe) : null;
        int dispatches=0;
        var log=new Journal(store,app.Identity,marker){Fault=phase=>
        {
            if (phase=="committed:dispatch" && ++dispatches==2) Pause("steer-before-start");
            if (model?.Received.Task.IsCompletedSuccessfully==true)
            {
                if (phase=="writing:steerDelivered") Pause("steer-started");
                if (phase=="committed:steerDelivered") Pause("steer-partial");
            }
            Pause(phase);
        }};
        var sid=args[0];
        await using var desk=new AgentDesk(app,[(IModel?)model ?? probe],journal:log,effects:effects);
        JsonElement Call(string op,object value,bool trusted=false)=>
            (JsonElement)desk.Invoke(op,JsonSerializer.SerializeToElement(value,Wire.Json),trusted);
        File.WriteAllText(Path.Combine(root,"rule.md"),"合成材料");
        Call("create",new CreateInput(sid,Tutorial:true));
        var e=Call("editor",new EditorInput("install",""),true);
        Call("editor",new EditorInput("enable",e.GetProperty("revision").GetString()),true);
        var select=Call("select",new ProjectInput(sid,root,["rule.md"],"result.md"),true);
        var source=select.GetProperty("sources")[0].GetProperty("source").GetProperty("id").GetString()!;
        var grant=Call("grant",new GrantInput(sid,select.GetProperty("selection").GetString()!,
            [new(source,[0])],true,false),true);
        var draft=Call("draft",new DraftInput(sid,0,"fixture"));
        var version=draft.GetProperty("seq").GetInt64();
        var accepted=Call("submit",new Submission(sid,Wire.Id(),version,version,grant.GetProperty("revision").GetString()!,
            "practice","fixture",true));
        var task=accepted.GetProperty("task").GetString()!;
        if (model!=null)
        {
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            void Queue(string message)
            {
                var state=Call("snapshot",new PageInput(sid));
                Call("draft",new DraftInput(sid,state.GetProperty("draftVersion").GetInt64(),message));
                state=Call("snapshot",new PageInput(sid));
                Call("steer",new SteerInput(sid,task,Wire.Id(),state.GetProperty("draftVersion").GetInt64(),
                    state.GetProperty("revision").GetString()!,message));
            }
            Queue("补充甲");
            Queue("补充乙");
            model.Release.SetResult();
            if (args[1]=="steer-later")
            {
                await model.Received.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Queue("补充丙");
                Pause("steer-later");
            }
        }
        for (int i=0;i<2000;i++)
        {
            var state=Call("snapshot",new PageInput(sid));
            if (!state.GetProperty("busy").GetBoolean()) return 4;
            if (state.TryGetProperty("pending",out _))
            {
                var decision=Call("review",new StopInput(sid,task),true).GetProperty("decision").GetString()!;
                Call("decide",new ReviewInput(sid,task,decision,true),true);
            }
            await Task.Delay(4);
        }
        return 5;
    }

    // CR-4 / CR-12, #71. Drive the real #64 boundary with two local reads.
    // The parent kills only this disposable process, after the journal flush.
    private static async Task<int> InterruptAfterCheckpoint(string sid, string root, Action<string> pause)
    {
        var store=Path.Combine(root,"log");
        var owner=new WorkItemOwnership(Path.Combine(root,"leases"),"probe",TimeProvider.System);
        if (!owner.Claim(sid,Wire.Digest("output"),"executor-1",true,TimeSpan.FromMinutes(2)).Accepted)
            return 6;
        var app=new DeskBinding("probe",store,1,"probe",["sessions@1","agent@1","materials@1","documents@1","models@1"],
            "doc",(action,ct)=>{ ct.ThrowIfCancellationRequested(); action(); return Task.CompletedTask; });
        var log=new Journal(store,app.Identity,TimeProvider.System)
        {
            Fault=phase=>{ if (phase=="committed:turnCheckpoint") pause("collaboration-checkpoint"); }
        };
        await using var desk=new AgentDesk(app,[new ReadPair()],journal:log,inlineToolBytes:10000,inlineToolLines:500);
        JsonElement Call(string op,object arg,bool trusted=false)=>
            (JsonElement)desk.Invoke(op,JsonSerializer.SerializeToElement(arg,Wire.Json),trusted);
        string[] files=["a.md","b.md"];
        foreach (var file in files) File.WriteAllText(Path.Combine(root,file),new string(file[0],2200));
        Call("create",new CreateInput(sid,Tutorial:true));
        var selected=Call("select",new ProjectInput(sid,root,files),true);
        var parts=selected.GetProperty("sources").EnumerateArray().Select(row=>new SelectedParts(
            row.GetProperty("source").GetProperty("id").GetString()!,
            Enumerable.Range(0,row.GetProperty("parts").GetArrayLength()).ToArray())).ToArray();
        var grant=Call("grant",new GrantInput(sid,selected.GetProperty("selection").GetString()!,parts,false,false),true);
        const string text="读取两份材料并汇总";
        Call("draft",new DraftInput(sid,0,text));
        var before=Call("snapshot",new PageInput(sid));
        Call("submit",new Submission(sid,Wire.Id(),before.GetProperty("seq").GetInt64(),
            before.GetProperty("draftVersion").GetInt64(),grant.GetProperty("revision").GetString()!,"practice",text));
        for (int step=0;step<500;step++)
        {
            await Task.Delay(20);
            if (!Call("snapshot",new PageInput(sid)).GetProperty("busy").GetBoolean()) return 7;
        }
        return 8;
    }

    private sealed class ReadPair : IModel
    {
        private int reads;
        public ModelProfile Profile { get; }=new("practice","本机检查点","本机",false,8500,1024,true,6500);
        public Task<Completion> BeginAsync(Turn turn,Action<string> display,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (reads>=2) return Task.FromResult(new Completion("unexpected continuation",[],new(1,1)));
            var id=turn.Sources[reads++].Id;
            return Task.FromResult(new Completion("",[new ToolCall("c"+reads,Contracts.Read,
                Wire.Text(new Contracts.ReadArgs(id)))],new(100,20)));
        }
    }

    private sealed class SteerProbe(ProbeAdapter inner) : IModel
    {
        public ModelProfile Profile=>inner.Profile;
        internal readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Received=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<Completion> BeginAsync(Turn turn,Action<string> display,CancellationToken token)
        {
            if (Started.TrySetResult()) await Release.Task.WaitAsync(token);
            else
            {
                var line=turn.Messages[^1].Content;
                if (!line.Contains("补充甲") || !line.Contains("补充乙")) throw new InvalidDataException();
                Received.SetResult();
                await Task.Delay(Timeout.Infinite,token);
            }
            return await inner.BeginAsync(turn,display,token);
        }
    }

    private sealed class ProbeAdapter(int seed) : IModel
    {
        public ModelProfile Profile { get; }=new("practice","probe","loopback",false,100000,1000);
        public Task<Completion> BeginAsync(Turn turn,Action<string> display,CancellationToken token)
        {
            ToolCall[] calls=[];
            if (!turn.Messages.Any(m=>m.Role=="tool"))
                calls=[new("read",Contracts.Read,Wire.Text(new Contracts.ReadArgs(turn.Sources.Single().Id)))];
            else if (turn.Stage==Stage.Propose)
                calls=[new("propose",Contracts.Propose,Wire.Text(new Contracts.ProposalArgs(turn.Target!,"verified-"+seed+"\n")))];
            return Task.FromResult(new Completion("plan",calls,new(1,2)));
        }
    }
}
