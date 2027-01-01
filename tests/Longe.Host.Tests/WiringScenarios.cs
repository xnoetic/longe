using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Xunit;

namespace Longe.Host.Tests;

// M4 interfaces and wiring, A-64..A-69 and A-71..A-79, on real signatures, journals and runtime. Pages are
// transport-level peers here; the script half runs in tests/browser. A-70 needs key rotation (D-15), which
// does not exist yet: only the model covers it.
public sealed partial class CenterScenarios
{
    private const string Reading = "test.notes.read@1";
    private const string Models = "test.workbench.models@1";

    private static ProvidedInterface Opens(string name = Reading, params string[] more) => new(name,
        [new("list","read",["query"],["items"]),..more.Select(m => new InterfaceOperation(m,"read",[],["items"]))]);
    private static ConsumedInterface Wants(string name = Reading, bool many = false, params string[] scope) =>
        new(name,scope.Length == 0 ? ["list"] : scope,many ? "many" : "one");

    private SignedBundle Wired(string id, string version = "1.0.0", ProvidedInterface[]? provides = null,
        ConsumedInterface[]? consumes = null, string[]? supersedes = null, string[]? scopes = null,
        Dependency[]? dependencies = null, ECDsa? key = null)
    {
        var app = new ApplicationManifest("test." + id,id,version,"bundle",id + ".html",">=1.0.0 <2.0.0",
            scopes ?? ["data.read"],dependencies,null,provides,consumes,supersedes);
        return Raw(JsonSerializer.Serialize(app,DevelopmentProfile.Json),app.Entry,key,
            "<!doctype html><html><body>" + id + version + "</body></html>");
    }

    private SignedBundle NotesApp(string version = "1.0.0", string[]? scopes = null, ProvidedInterface[]? provides = null) =>
        Wired("notes",version,provides ?? [Opens()],scopes:scopes);
    private SignedBundle UserApp(string id = "tasks", string version = "1.0.0", string[]? scopes = null, params string[] scope) =>
        Wired(id,version,consumes:[Wants(scope:scope)],scopes:scopes);
    private SignedBundle MemoApp(string version = "1.0.0", bool taking = true, ProvidedInterface? opens = null) =>
        Wired("memo",version,[opens ?? Opens()],supersedes:taking ? [Reading] : null);

    // The owner confirms exactly the takeover list the preview shows.
    private static Decision Agree(ApplicationCenter center, SignedBundle package)
    {
        var view = center.Inspect(package);
        return Report(center,new Decision(view.Key,new Command(Guid.NewGuid().ToString("N"),view.Action,view.Revision,
            view.Generation,view.Digest),package,view.Seal,Takeover:view.Takeover.Select(l => new WiringMark(l.User,l.Interface)).ToArray()));
    }

    private static async Task<string> Put(ApplicationCenter center, SignedBundle package)
    {
        var choice = Agree(center,package);
        Assert.Equal("applied",(await center.ApplyAsync(choice)).Phase);
        return choice.Key;
    }

    private static Task<Receipt> Do(ApplicationCenter center, string key, string action) => center.ApplyAsync(Request(center,key,action));

    // One open page. `answer` null: it does not answer by itself, and the test releases the request.
    private sealed class Peer(ApplicationCenter center, Func<WiringRequest,object?>? answer)
    {
        internal WiringPage Page = null!;
        internal readonly List<WiringRequest> Received = [];
        internal readonly TaskCompletionSource<WiringRequest> First = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Deliver(WiringRequest request)
        {
            lock (Received) Received.Add(request);
            First.TrySetResult(request);
            if (answer != null) _ = Task.Run(() => Release(request,answer(request)));
        }
        internal void Release(WiringRequest request, object? output) =>
            center.AnswerWiring(Page,request.Id,output == null ? null : output is JsonElement given ? given : JsonSerializer.SerializeToElement(output));
        internal int Count { get { lock (Received) return Received.Count; } }
    }

    private static async Task<Peer> Visit(ApplicationCenter center, string key, Func<WiringRequest,object?>? answer = null, bool ready = true)
    {
        var opened = await center.OpenAsync(key);
        Assert.True(opened.Wired);
        var peer = new Peer(center,answer);
        peer.Page = center.AttendWiring(key,opened.Generation,opened.Token,peer.Deliver);
        if (ready) center.ReadyWiring(peer.Page);
        return peer;
    }

    private static Func<WiringRequest,object?> Says(string text) => _ => new { items=new[] { text } };

    // The first item of the answer, or the refusal. A refusal never carries anything else (A-64).
    private static async Task<string> Ask(ApplicationCenter center, Peer user, string operation = "list",
        string name = Reading, object? input = null, string? connection = null)
    {
        try
        {
            var output = await center.CallWiringAsync(user.Page,name,operation,
                input is JsonElement given ? given : JsonSerializer.SerializeToElement(input ?? new { }),connection);
            return output.GetProperty("items")[0].GetString()!;
        }
        catch (HostError error)
        {
            Assert.Null(error.Detail);
            return error.Code;
        }
    }

    private static WiringChange Between(ApplicationCenter center, string user, string provider, string name = Reading) =>
        new(user,provider,name,App(center,user).Installation.Revision!.Value,App(center,provider).Installation.Revision!.Value);
    private static void Confirm(ApplicationCenter center, string user, string provider, string name = Reading) =>
        center.ConfirmWiring(Between(center,user,provider,name));
    private static WiringRow Row(ApplicationCenter center, string user) =>
        Assert.Single(center.WiringState().Rows,r => r.User.Key == user);
    private static string[] Why(WiringRow row) => row.Reasons.Select(r =>
        r.Side + ":" + r.Reason + (r.Items.Length == 0 ? "" : "=" + string.Join("+",r.Items))).ToArray();

    private WiringLedger Kept() => DevelopmentProfile.Load<WiringLedger>(home,WiringLedger.File,1 << 22);
    private string RegistryPath(string key) => Path.Combine(home,"applications",key,DevelopmentProfile.Registry);

    [Fact]
    public async Task A64_NothingReachesTheProviderBeforeTheOwnerConfirms()
    {
        var host = await Open();
        var center = host.Center;
        var tasks = await Put(center,UserApp());
        var user = await Visit(center,tasks);
        Assert.Equal("WIRING_MISSING",await Ask(center,user));
        // Not installed: there is nothing to confirm it with.
        Assert.Equal("INTERFACE_NOT_DECLARED",Refused(() => center.ConfirmWiring(new(tasks,AppKey("test.notes@" + Fp(author)),Reading,1,1))).Code);
        var notes = await Put(center,NotesApp(provides:[new(Reading,[Opens().Operations[0],new("clear","write",[],[])])]));
        var provider = await Visit(center,notes,Says("随记"));
        Assert.Equal("WIRING_MISSING",await Ask(center,user));
        Assert.Equal(0,provider.Count);
        var row = Row(center,tasks);
        Assert.Equal(("WIRING_MISSING",(WiringParty?)null,false),(row.Code,row.Provider,row.Own));
        // R-29. Before agreeing, the owner reads which operations of the real provider change data.
        Assert.Equal(notes,Assert.Single(row.Candidates).Key);
        Assert.Equal(["clear"],row.Candidates[0].Changes!);
        Assert.False(File.Exists(Path.Combine(home,WiringLedger.File)));

        // Confirmed on a screen that showed an older record, or for something neither side declares.
        var seen = Between(center,tasks,notes);
        Assert.Equal("STALE",Refused(() => center.ConfirmWiring(seen with { ProviderRevision=seen.ProviderRevision + 1 })).Code);
        Assert.Equal("INTERFACE_NOT_DECLARED",Refused(() => center.ConfirmWiring(seen with { Interface=Models })).Code);
        Assert.Equal("INTERFACE_NOT_DECLARED",Refused(() => center.ConfirmWiring(new(notes,tasks,Reading,1,1))).Code);
        Assert.Equal("BAD_INPUT",Refused(() => center.ConfirmWiring(seen with { User="notes" })).Code);
        Assert.Equal("WIRING_MISSING",await Ask(center,user));

        center.ConfirmWiring(seen);
        Assert.Equal("随记",await Ask(center,user,input:new { query="今天" }));
        Assert.Equal(1,provider.Count);
        Assert.Equal("今天",provider.Received[0].Input.GetProperty("query").GetString());
        // R-30. By identity, with both keys and revisions. Never a generation.
        var kept = Assert.Single(Kept().Consents);
        Assert.Equal(("test.tasks@" + Fp(author),"test.notes@" + Fp(author),Reading,0L),(kept.User,kept.Provider,kept.Interface,kept.Serial));
        Assert.DoesNotContain("eneration",File.ReadAllText(Path.Combine(home,WiringLedger.File)));

        // R-36. Outside the declaration, or outside the agreed structure.
        Assert.Equal("INTERFACE_NOT_DECLARED",await Ask(center,user,"erase"));
        Assert.Equal("INTERFACE_NOT_DECLARED",await Ask(center,user,name:Models));
        Assert.Equal("INTERFACE_NOT_DECLARED",await Ask(center,provider));
        Assert.Equal("BAD_INPUT",await Ask(center,user,input:new { query="x",who="tasks" }));
        Assert.Equal("BAD_INPUT",await Ask(center,user,input:new { query=new string('x',70_000) }));
        Assert.Equal(1,provider.Count);
        // A credential from another application or an earlier generation opens nothing.
        var page = await center.OpenAsync(tasks);
        Assert.Equal("DENIED",Refused(() => center.AttendWiring(notes,page.Generation,page.Token,_ => { })).Code);
        Assert.Equal("DENIED",Refused(() => center.AttendWiring(tasks,page.Generation + 1,page.Token,_ => { })).Code);
        // A third application needs no change to the Host.
        var reader = await Put(center,UserApp("reader"));
        Confirm(center,reader,notes);
        Assert.Equal("随记",await Ask(center,await Visit(center,reader)));
        await Close(host);
    }

    [Fact]
    public async Task A64_ProvidersThatFailOrAnswerOutsideTheStructureGiveOneCode()
    {
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home,runtime) { WiringLimit=TimeSpan.FromMilliseconds(300) };
        await center.StartAsync();
        var (tasks,notes) = (await Put(center,UserApp()),await Put(center,NotesApp()));
        Confirm(center,tasks,notes);
        var user = await Visit(center,tasks);
        foreach (var output in new object?[] { null,new { items=new[] { "x" },secret=1 },new[] { "x" },new { items=new[] { new string('x',70_000) } } })
        {
            var provider = await Visit(center,notes,_ => output);
            Assert.Equal("PROVIDER_FAILED",await Ask(center,user));
            center.LeaveWiring(provider.Page);
        }
        // It never answers. The late answer reaches nobody and the next call works.
        var slow = await Visit(center,notes);
        Assert.Equal("PROVIDER_FAILED",await Ask(center,user));
        slow.Release(slow.Received[0],new { items=new[] { "迟到" } });
        center.LeaveWiring(slow.Page);
        await Visit(center,notes,Says("随记"));
        Assert.Equal("随记",await Ask(center,user));
        await Close((runtime,center));
    }

    [Fact]
    public async Task A65_AStoppedProviderIsRefusedAndNeverBlocked()
    {
        var host = await Open();
        var center = host.Center;
        var (tasks,notes) = (await Put(center,UserApp(scopes:["data.read","data.write"])),await Put(center,NotesApp()));
        Confirm(center,tasks,notes);
        var user = await Visit(center,tasks);
        // Enabled, with no page that answers.
        Assert.Equal("PROVIDER_STOPPED",await Ask(center,user));
        Assert.Equal(["provider:closed"],Why(Row(center,tasks)));
        var provider = await Visit(center,notes,Says("随记"),ready:false);
        Assert.Equal("PROVIDER_STOPPED",await Ask(center,user));
        center.ReadyWiring(provider.Page);
        Assert.Equal("随记",await Ask(center,user));
        center.LeaveWiring(provider.Page);
        Assert.Equal("PROVIDER_STOPPED",await Ask(center,user));
        await Visit(center,notes,Says("随记"));
        Assert.Equal("随记",await Ask(center,user));

        Assert.Equal("applied",(await Do(center,notes,"disable")).Phase);
        Assert.Equal("PROVIDER_STOPPED",await Ask(center,user));
        Assert.Equal(["provider:disabled"],Why(Row(center,tasks)));
        var page = await center.OpenAsync(tasks);
        Assert.Equal(1,(await center.CallAsync(new AppCall(tasks,page.Generation,page.Token,"data.write",new DraftEdit("清单",0,page.Generation)))).Revision);
        await Do(center,notes,"enable");
        await Visit(center,notes,Says("随记"));
        Assert.Equal("随记",await Ask(center,user));
        await Close(host);

        Damage(notes);
        host = await Open();
        center = host.Center;
        user = await Visit(center,tasks);
        Assert.Equal("PROVIDER_STOPPED",await Ask(center,user));
        Assert.Equal(["provider:repair"],Why(Row(center,tasks)));
        await Put(center,NotesApp("1.0.1"));
        await Visit(center,notes,Says("随记"));
        Assert.Equal("随记",await Ask(center,user));
        // Confirmed once, whatever happened since.
        Assert.Equal(0,Assert.Single(Kept().Consents).Serial);

        // Naming the provider is a dependency. That refusal says nothing about wiring.
        await Put(center,Wired("tasks","1.1.0",consumes:[Wants()],scopes:["data.read","data.write"],dependencies:[Dep("notes",">=1.0.0 <2.0.0")]));
        var refused = Offered(center,notes,"disable");
        Assert.Equal("DEPENDED_ON",refused.Code);
        Assert.DoesNotContain(Reading,JsonSerializer.Serialize(Issues(refused)));
        await Close(host);
    }

    [Fact]
    public async Task A66_A67_UpgradesCarryOnUntilSomethingBecomesWider()
    {
        var host = await Open();
        var center = host.Center;
        var (tasks,notes) = (await Put(center,UserApp()),await Put(center,NotesApp(provides:[Opens(more:"find")])));
        Confirm(center,tasks,notes);
        async Task<string> Now() => await Ask(center,await Visit(center,tasks));
        async Task Serve() => await Visit(center,notes,Says("随记"));
        var opens = new[] { Opens(more:"find") };

        // A-66. Nothing wider: not asked again, and the wiring is there to withdraw.
        await Put(center,NotesApp("1.3.0",provides:opens));
        await Serve();
        Assert.Equal("随记",await Now());
        Assert.Equal((notes,"OK"),(Row(center,tasks).Provider!.Key,Row(center,tasks).Code));
        center.RevokeWiring(Between(center,tasks,notes));
        Assert.Equal("WIRING_MISSING",await Now());
        Assert.Equal("WIRING_MISSING",Refused(() => center.RevokeWiring(Between(center,tasks,notes))).Code);
        Confirm(center,tasks,notes);

        // A-67. One more operation, one more capability on either side.
        var serial = Assert.Single(Kept().Consents).Serial;
        foreach (var (wider,why,back) in new[]
        {
            (UserApp(version:"2.0.0",scope:["list","find"]),"user:scope=find",UserApp(version:"2.0.1")),
            (UserApp(version:"3.0.0",scopes:["data.read","data.write"]),"user:capabilities=data.write",UserApp(version:"3.0.1")),
            (NotesApp("4.0.0",["data.read","data.write"],opens),"provider:capabilities=data.write",NotesApp("4.0.1",provides:opens))
        })
        {
            await Put(center,wider);
            for (var start = 0; start < 3; start++)
            {
                if (start > 0)
                {
                    await Close(host);
                    host = await Open();
                    center = host.Center;
                }
                await Serve();
                Assert.Equal("WIRING_RECONFIRM",await Now());
                Assert.Equal([why],Why(Row(center,tasks)));
            }
            // D-92 fifth point. Back within what the owner agreed to: usable again, same consent.
            await Put(center,back);
            await Serve();
            Assert.Equal("随记",await Now());
            Assert.Equal(serial,Assert.Single(Kept().Consents).Serial);
        }
        await Put(center,UserApp(version:"5.0.0",scope:["list","find"]));
        await Serve();
        Assert.Equal("WIRING_RECONFIRM",await Now());
        Confirm(center,tasks,notes);
        Assert.Equal("随记",await Now());
        // Fewer operations than agreed.
        await Put(center,UserApp(version:"5.1.0"));
        Assert.Equal("随记",await Now());
        await Close(host);
    }

    [Fact]
    public async Task A68_WithdrawingOrChangingAnInterfaceEndsTheConsentForGood()
    {
        var host = await Open();
        var center = host.Center;
        var (tasks,notes) = (await Put(center,UserApp()),await Put(center,NotesApp()));
        Confirm(center,tasks,notes);
        async Task<string> Now()
        {
            if (App(center,notes).Installation.State == "active" && (await center.OpenAsync(notes)).Wired) await Visit(center,notes,Says("随记"));
            return await Ask(center,await Visit(center,tasks));
        }

        // The trial of 2.0.0 fails: the old version stays, with its consent.
        var withdrawn = Wired("notes","2.0.0");
        var view = center.Inspect(withdrawn);
        var losing = Assert.Single(view.Losing);
        Assert.Equal((tasks,Reading,"withdrawn"),(losing.User.Key,losing.Interface,Assert.Single(losing.Reasons).Reason));
        var failing = Agree(center,withdrawn);
        Assert.Equal("failed",(await center.ApplyAsync(failing with { Trial=failing.Trial! with { Ready=false } })).Phase);
        Assert.Equal("随记",await Now());
        Assert.Equal(0,Assert.Single(Kept().Consents).Serial);

        await Put(center,withdrawn);
        Assert.Equal("WIRING_MISSING",await Now());
        Assert.Equal(["provider:withdrawn"],Why(Row(center,tasks)));
        Assert.Empty(center.Inspect(NotesApp("2.1.0")).Losing);
        await Put(center,NotesApp("2.1.0"));
        Assert.Equal("WIRING_MISSING",await Now());
        Assert.Equal(["provider:withdrawn"],Why(Row(center,tasks)));
        Confirm(center,tasks,notes);
        Assert.Equal("随记",await Now());

        // The interface stays, its structure does not.
        var changed = NotesApp("3.0.0",provides:[Opens(more:"find")]);
        Assert.Equal("changed",Assert.Single(Assert.Single(center.Inspect(changed).Losing).Reasons).Reason);
        await Put(center,changed);
        Assert.Equal("WIRING_MISSING",await Now());
        Assert.Equal(["provider:changed"],Why(Row(center,tasks)));
        await Put(center,NotesApp("3.1.0"));
        Assert.Equal("WIRING_MISSING",await Now());
        Confirm(center,tasks,notes);
        Assert.Equal("随记",await Now());
        // The order operations are written in is not the structure.
        await Put(center,NotesApp("3.2.0",provides:[new(Reading,[new("list","read",["query"],["items"])])]));
        Assert.Equal("随记",await Now());
        await Close(host);
    }

    [Theory]
    [InlineData("notes",false)]
    [InlineData("tasks",false)]
    [InlineData("notes",true)]
    [InlineData("tasks",true)]
    public async Task A69_UninstallingEitherSideEndsTheConsentEvenWhenInterrupted(string side, bool interrupted)
    {
        var host = await Open();
        var center = host.Center;
        var (tasks,notes) = (await Put(center,UserApp()),await Put(center,NotesApp()));
        Confirm(center,tasks,notes);
        var key = side == "notes" ? notes : tasks;
        var before = DevelopmentProfile.Load<Registry>(Path.Combine(home,"applications",key),DevelopmentProfile.Registry,1 << 24);
        await Do(center,key,"uninstall");
        await Close(host);
        if (interrupted)
        {
            // The uninstall has two writes. Stopped after the first: it never took effect, and the retry does.
            var after = DevelopmentProfile.Load<Registry>(Path.Combine(home,"applications",key),DevelopmentProfile.Registry,1 << 24);
            var done = after.Receipts[^1];
            var draft = DevelopmentProfile.Load<Draft>(Path.Combine(home,"applications",key),DevelopmentProfile.Draft,1 << 20);
            var pending = new Intent(done with { Phase="draining",Code="PENDING",Revision=before.Revision },"active",
                Registry.HashCopy(before.Active),VerifiedPackage.Hash(JsonSerializer.SerializeToUtf8Bytes(draft,DevelopmentProfile.Json)));
            var slot = Path.Combine(home,"applications",key);
            DevelopmentProfile.Store(slot,DevelopmentProfile.Registry,before with { Pending=pending });
            // R-5, R-22. A pre-D-131 unresolved operation carried an extra "dev" field. Read the
            // original wire shape here, without depending on its compatibility member in the reader.
            var file = Path.Combine(slot,DevelopmentProfile.Registry);
            var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            legacy["pending"]!["dev"] = true;
            File.WriteAllText(file,legacy.ToJsonString());
        }
        host = await Open();
        center = host.Center;
        if (interrupted)
        {
            Assert.Equal("active",App(center,key).Installation.State);
            await Visit(center,notes,Says("随记"));
            Assert.Equal("随记",await Ask(center,await Visit(center,tasks)));
            await Do(center,key,"uninstall");
        }
        await Put(center,side == "notes" ? NotesApp() : UserApp());
        for (var start = 0; start < 2; start++)
        {
            await Visit(center,notes,Says("随记"));
            Assert.Equal("WIRING_MISSING",await Ask(center,await Visit(center,tasks)));
            Assert.Equal([(side == "notes" ? "provider" : "user") + ":uninstalled"],Why(Row(center,tasks)));
            await Close(host);
            host = await Open();
            center = host.Center;
        }
        Confirm(center,tasks,notes);
        await Visit(center,notes,Says("随记"));
        Assert.Equal("随记",await Ask(center,await Visit(center,tasks)));
        await Close(host);
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.0.1")]
    public async Task A71_A74_OneConfirmationTakesOverEveryListedUserAndNothingGoesBackByItself(string retry)
    {
        var host = await Open();
        var center = host.Center;
        var notes = await Put(center,NotesApp());
        var (tasks,reader) = (await Put(center,UserApp()),await Put(center,UserApp("reader")));
        Confirm(center,tasks,notes);
        Confirm(center,reader,notes);
        var ledger = File.ReadAllBytes(Path.Combine(home,WiringLedger.File));

        // Previewing and cancelling writes nothing.
        var view = center.Inspect(MemoApp());
        Assert.Equal(new[] { reader,tasks }.Order(),view.Takeover.Select(l => l.By.Key!).Order());
        Assert.All(view.Takeover,l => Assert.Equal((notes,false,Reading),(l.From.Key,l.Own,l.Interface)));
        // Another structure cannot take over, and installing it changes nothing.
        Assert.Empty(center.Inspect(MemoApp(opens:Opens(more:"find"))).Takeover);
        // The page crashes before it is ready.
        var crash = Agree(center,MemoApp());
        Assert.Equal("failed",(await center.ApplyAsync(crash with { Trial=crash.Trial! with { Ready=false } })).Phase);
        Assert.Equal(ledger,File.ReadAllBytes(Path.Combine(home,WiringLedger.File)));

        // D-93. It was never installed, so trying again is still an install, recorded as a restore: the same list,
        // for the same package and for a newer one, and it is refused without that list.
        var memo = crash.Key;
        foreach (var again in new[] { MemoApp(),MemoApp("1.0.1") })
            Assert.Equal(("restore",2),(center.Inspect(again).Action,center.Inspect(again).Takeover.Length));
        Assert.Equal("TAKEOVER_CHANGED",(await Assert.ThrowsAsync<HostError>(() =>
            center.ApplyAsync(Agree(center,MemoApp(retry)) with { Takeover=[] }))).Code);
        Assert.Equal(ledger,File.ReadAllBytes(Path.Combine(home,WiringLedger.File)));
        var generation = App(center,notes).Installation.Generation;
        await Put(center,MemoApp(retry));
        // The receipt that took over is read again by every start.
        await Close(host);
        host = await Open();
        center = host.Center;
        await Visit(center,memo,Says("便签"));
        await Visit(center,notes,Says("随记"));
        Assert.Equal("便签",await Ask(center,await Visit(center,tasks)));
        Assert.Equal("便签",await Ask(center,await Visit(center,reader)));
        Assert.Equal(("active",generation),(App(center,notes).Installation.State,App(center,notes).Installation.Generation));
        Assert.Equal(2,Kept().Consents.Length);

        // A-74. The owner changes one of them back. Upgrading, stopping and restarting take nothing again.
        Confirm(center,tasks,notes);
        Assert.Equal("随记",await Ask(center,await Visit(center,tasks)));
        await Put(center,MemoApp("1.1.0"));
        await Do(center,memo,"disable");
        await Do(center,memo,"enable");
        for (var start = 0; start < 2; start++)
        {
            await Close(host);
            host = await Open();
            center = host.Center;
        }
        await Visit(center,notes,Says("随记"));
        Assert.Equal("随记",await Ask(center,await Visit(center,tasks)));
        // The other one still has the new provider. When that stops, nobody is chosen for it.
        await Do(center,memo,"disable");
        Assert.Equal("PROVIDER_STOPPED",await Ask(center,await Visit(center,reader)));
        await Do(center,memo,"uninstall");
        Assert.Equal("WIRING_MISSING",await Ask(center,await Visit(center,reader)));
        Assert.Contains(Row(center,reader).Candidates,c => c.Key == notes);
        await Close(host);
    }

    // R-34. The receipt is the commit. Whatever the interruption leaves of the consent file, the next start agrees.
    [Theory]
    [InlineData("before")]
    [InlineData("damaged")]
    [InlineData("missing")]
    public async Task A71_AnInterruptedTakeoverIsCompletedFromItsReceipt(string left)
    {
        var host = await Open();
        var center = host.Center;
        var (tasks,notes) = (await Put(center,UserApp()),await Put(center,NotesApp()));
        Confirm(center,tasks,notes);
        var file = Path.Combine(home,WiringLedger.File);
        var before = File.ReadAllBytes(file);
        var memo = await Put(center,MemoApp());
        await Close(host);
        if (left == "before") File.WriteAllBytes(file,before);
        else if (left == "damaged") File.WriteAllText(file,"{");
        else File.Delete(file);

        host = await Open();
        center = host.Center;
        await Visit(center,memo,Says("便签"));
        await Visit(center,notes,Says("随记"));
        var user = await Visit(center,tasks);
        if (left == "before")
        {
            Assert.Equal("便签",await Ask(center,user));
            // Written with the next decision. A decision after the takeover is not undone by the receipt.
            Confirm(center,tasks,notes);
            await Close(host);
            host = await Open();
            await Visit(host.Center,notes,Says("随记"));
            Assert.Equal("随记",await Ask(host.Center,await Visit(host.Center,tasks)));
        }
        else
        {
            // Nothing is guessed and nothing is overwritten. The applications themselves are not affected.
            var evidence = File.Exists(file) ? File.ReadAllText(file) : null;
            Assert.False(center.WiringState().Readable);
            Assert.Equal("UNAVAILABLE",await Ask(center,user));
            Assert.Equal("READ_ONLY",Refused(() => center.ConfirmWiring(Between(center,tasks,notes))).Code);
            await Put(center,NotesApp("1.0.1"));
            Assert.Equal(evidence,File.Exists(file) ? File.ReadAllText(file) : null);
        }
        await Close(host);
    }

    [Fact]
    public async Task A72_AListThatMovedSincePreviewInstallsNothing()
    {
        var host = await Open();
        var center = host.Center;
        var notes = await Put(center,NotesApp());
        var (tasks,reader) = (await Put(center,UserApp()),await Put(center,UserApp("reader")));
        Confirm(center,tasks,notes);
        Confirm(center,reader,notes);
        var choice = Agree(center,MemoApp());
        Assert.Equal(2,choice.Takeover!.Length);
        center.RevokeWiring(Between(center,reader,notes));
        var (files,ledger) = (Written(),File.ReadAllBytes(Path.Combine(home,WiringLedger.File)));
        // An older page that does not know the list is refused the same way.
        foreach (var stale in new[] { choice,Agree(center,MemoApp()) with { Takeover=null } })
        {
            var refused = await Assert.ThrowsAsync<HostError>(() => center.ApplyAsync(stale));
            Assert.Equal("TAKEOVER_CHANGED",refused.Code);
            Assert.Equal(tasks,Assert.Single((TakeoverLine[])refused.Detail!).By.Key);
        }
        Assert.Equal(files,Written());
        Assert.Equal(ledger,File.ReadAllBytes(Path.Combine(home,WiringLedger.File)));
        Assert.DoesNotContain(center.State().Applications,a => a.Key == choice.Key);
        var memo = await Put(center,MemoApp());
        Assert.Equal(1,App(center,memo).Installation.ReceiptCount);
        Assert.Equal("test.tasks@" + Fp(author),Assert.Single(Kept().Consents).User);
        await Close(host);
    }

    [Fact]
    public async Task A73_OnlyAnInstallThatSaysSoTakesOver()
    {
        var host = await Open();
        var center = host.Center;
        var (tasks,notes) = (await Put(center,UserApp()),await Put(center,NotesApp()));
        Confirm(center,tasks,notes);
        var ledger = File.ReadAllBytes(Path.Combine(home,WiringLedger.File));
        void Same() => Assert.Equal(ledger,File.ReadAllBytes(Path.Combine(home,WiringLedger.File)));
        Assert.Empty(center.Inspect(MemoApp(taking:false)).Takeover);
        var memo = await Put(center,MemoApp(taking:false));
        Same();
        // Upgrading to a version that says so, stopping, enabling and reinstalling the same version.
        Assert.Empty(center.Inspect(MemoApp("1.1.0")).Takeover);
        await Put(center,MemoApp("1.1.0"));
        await Do(center,memo,"disable");
        await Do(center,memo,"enable");
        await Put(center,Raw(Assert.IsType<string>(MemoApp("1.1.0").Manifest),"memo.html",html:"<!doctype html><html><body>again</body></html>"));
        // D-93. It has been installed once. Damaged and restored, it takes nothing.
        Damage(memo);
        await Close(host);
        host = await Open();
        center = host.Center;
        var repair = center.Inspect(MemoApp("1.1.0"));
        Assert.Equal(("restore",0),(repair.Action,repair.Takeover.Length));
        await Put(center,MemoApp("1.1.0"));
        Same();
        Assert.Equal(notes,Row(center,tasks).Provider!.Key);
        // Installed again after an uninstall, it does.
        await Do(center,memo,"uninstall");
        Assert.Equal(tasks,Assert.Single(center.Inspect(MemoApp("1.1.0")).Takeover).By.Key);
        await Put(center,MemoApp("1.1.0"));
        Assert.Equal(memo,Row(center,tasks).Provider!.Key);

        Assert.Equal("BAD_PACKAGE",Refused(() => center.Inspect(Wired("odd",provides:[Opens()],supersedes:[Models]))).Code);
        Assert.Equal("UNSUPPORTED_DECLARATION",Refused(() => center.Inspect(Raw(Manifest("odd",",\"replaces\":[\"editor\"]"),"odd.html"))).Code);
        await Close(host);
    }

    // A-74, R-34, D-71 second point. The application that took over a part its user carries itself goes out.
    [Theory]
    [InlineData("disable")]
    [InlineData("damage")]
    [InlineData("uninstall")]
    public async Task A74_AnApplicationUsesItsOwnPartWhileTheOneThatTookItOverIsOut(string how)
    {
        var host = await Open();
        var center = host.Center;
        var bench = await Put(center,Wired("workbench",provides:[Opens(Models)],consumes:[Wants(Models)]));
        var writer = await Put(center,Wired("writer",consumes:[Wants(Models)]));
        var models = await Put(center,Wired("models",provides:[Opens(Models)],supersedes:[Models]));
        Confirm(center,writer,models,Models);
        var consents = Kept().Consents.Length;
        var own = await Visit(center,bench,Says("自带"));
        // Open or not, it is in place: a closed page is opened by the user, not replaced.
        Assert.Equal("PROVIDER_STOPPED",await Ask(center,own,name:Models));
        await Visit(center,models,Says("模型"));
        Assert.Equal("模型",await Ask(center,own,name:Models));

        if (how == "damage")
        {
            Damage(models);
            await Close(host);
            host = await Open();
            center = host.Center;
            own = await Visit(center,bench,Says("自带"));
        }
        else await Do(center,models,how);
        Assert.Equal("自带",await Ask(center,own,name:Models));
        // One without a part of its own gets nobody else's.
        Assert.Equal(how == "uninstall" ? "WIRING_MISSING" : "PROVIDER_STOPPED",await Ask(center,await Visit(center,writer),name:Models));
        var row = Row(center,bench);
        Assert.Equal((true,"OK",bench),(row.Own,row.Code,row.Provider!.Key));
        // D-71 second point. Only it can go back to a part of its own.
        Assert.Equal((true,false),(row.Carries,center.WiringState().Rows.Any(r => r.User.Key == writer && r.Carries)));
        Assert.Equal(how == "uninstall" ? null : models,row.Idle?.Key);
        if (how != "uninstall") Assert.Equal(["provider:" + (how == "disable" ? "disabled" : "repair")],Why(row));
        // Nothing was decided again: the same consents are on disk.
        Assert.Equal(consents,Kept().Consents.Length);

        if (how == "disable")
        {
            // Back in place without asking. What its own part was still answering is dropped.
            var slow = await Visit(center,bench);
            var waiting = Ask(center,slow,name:Models);
            var request = await slow.First.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Do(center,models,"enable");
            slow.Release(request,new { items=new[] { "迟到" } });
            Assert.Equal("WIRING_ENDED",await waiting);
            Assert.Equal(("user","replaced"),(Row(center,bench).Ended!.Side,Row(center,bench).Ended!.Reason));
            await Visit(center,models,Says("模型"));
            Assert.Equal("模型",await Ask(center,slow,name:Models));
            Assert.Null(Row(center,bench).Idle);
        }
        await Close(host);
    }

    // A-78. How the three fields are written. Every refusal comes before anything is written.
    [Fact]
    public async Task A78_AManifestThatWritesItsInterfacesWrongIsRefusedAndNothingIsWritten()
    {
        var host = await Open();
        const string shape = "\"operations\":[{\"name\":\"list\",\"effect\":\"read\",\"input\":[],\"output\":[\"items\"]}]";
        string Provide(string name, string body = shape, string more = "") => $",\"provides\":[{{\"interface\":\"{name}\",{body}{more}}}]";
        string Consume(string name, string scope = "\"list\"", string more = "") =>
            $",\"consumes\":[{{\"interface\":\"{name}\",\"scope\":[{scope}],\"providers\":\"one\"{more}}}]";
        string Refusal(string fields) => Refused(() => host.Center.Inspect(Raw(Manifest("odd",fields),"odd.html"))).Code;
        string[] Written() => Directory.EnumerateFiles(home,"*",SearchOption.AllDirectories)
            .Select(f => f + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))).Order(StringComparer.Ordinal).ToArray();
        // The same manifest written right is accepted, so each refusal below is about its one mistake.
        Assert.Equal("install",host.Center.Inspect(Raw(Manifest("odd",Provide(Reading) + Consume(Models)),"odd.html")).Action);
        var before = Written();
        foreach (var name in new[] { "read@1","notes.read@1","test.notes.read","test.notes.read@0","test.notes.read@01" })
        {
            Assert.Equal((name,"BAD_PACKAGE"),(name,Refusal(Provide(name))));
            Assert.Equal((name,"BAD_PACKAGE"),(name,Refusal(Consume(name))));
        }
        var (offer,use) = ($"{{\"interface\":\"{Reading}\",{shape}}}",$"{{\"interface\":\"{Reading}\",\"scope\":[\"list\"],\"providers\":\"one\"}}");
        foreach (var fields in new[]
        {
            $",\"provides\":[{offer},{offer}]",$",\"consumes\":[{use},{use}]",Provide(Reading) + $",\"supersedes\":[\"{Reading}\",\"{Reading}\"]",
            Provide(Reading,"\"operations\":[]"),Provide(Reading,more:",\"digest\":\"" + new string('a',64) + "\""),
            Consume(Reading,more:",\"provider\":\"test.notes\""),Consume(Reading,scope:"")
        })
            Assert.Equal((fields,"BAD_PACKAGE"),(fields,Refusal(fields)));
        foreach (var fields in new[] { Provide("longe.files@1"),Consume("longe.files@1") })
            Assert.Equal((fields,"UNSUPPORTED_PERMISSION"),(fields,Refusal(fields)));
        Assert.Equal(before,Written());
        Assert.Empty(host.Center.State().Applications);
        await Close(host);
    }

    // A-79. Several providers: each wiring stands alone, nothing takes over, and going to one ends them all.
    [Fact]
    public async Task A79_SeveralProvidersStandAloneUntilTheirUserTakesOnlyOne()
    {
        var host = await Open();
        var center = host.Center;
        SignedBundle Agent(string version, bool many) => Wired("agent",version,consumes:[Wants(many:many)]);
        var (agent,notes) = (await Put(center,Agent("1.0.0",true)),await Put(center,NotesApp()));
        Confirm(center,agent,notes);
        var first = Kept().Consents;
        Assert.Empty(center.Inspect(MemoApp()).Takeover);
        var memo = await Put(center,MemoApp());
        Assert.Equal(first.Select(c => (c.Provider,c.Serial)),Kept().Consents.Select(c => (c.Provider,c.Serial)));

        Confirm(center,agent,memo);
        await Visit(center,notes,Says("随记"));
        await Visit(center,memo,Says("便签"));
        var user = await Visit(center,agent);
        async Task<string[]> Answers()
        {
            var found = new List<string>();
            foreach (var c in center.WiringConnections(user.Page,Reading)) found.Add(await Ask(center,user,connection:c.Connection));
            return found.Order(StringComparer.Ordinal).ToArray();
        }
        Assert.Equal(new[] { "随记","便签" }.Order(StringComparer.Ordinal),await Answers());
        center.RevokeWiring(Between(center,agent,notes));
        Assert.Equal(["便签"],await Answers());

        Confirm(center,agent,notes);
        await Put(center,Agent("1.1.0",false));
        user = await Visit(center,agent);
        Assert.Equal("WIRING_MISSING",await Ask(center,user));
        Assert.Equal(["user:narrowed","user:narrowed"],center.WiringState().Rows.Where(r => r.User.Key == agent).SelectMany(Why));
        await Put(center,Agent("1.2.0",true));
        user = await Visit(center,agent);
        Assert.Empty(center.WiringConnections(user.Page,Reading));
        Assert.Equal("WIRING_MISSING",await Ask(center,user));
        await Close(host);
    }

    private sealed class Defaults(params WiringLink[] plan) : IApplicationServices
    {
        public IReadOnlyList<BundledPackage> Included => [];
        public IReadOnlyList<WiringLink> DefaultWirings => plan;
        public IScopedServices Bind(ServiceBinding binding) => new ExampleScope(binding);
        public string? Export(AppOwner owner) => null;
    }

    [Fact]
    public async Task A75_ADefaultWiringIsGivenOnceAndTheOwnersDecisionStays()
    {
        string Id(string id) => "test." + id + "@" + Fp(author);
        var plan = new Defaults(new WiringLink(Id("tasks"),Id("notes"),Reading));
        var host = await Open(plan);
        var center = host.Center;
        var tasks = await Put(center,UserApp());
        Assert.Equal("WIRING_MISSING",Row(center,tasks).Code);
        var notes = await Put(center,NotesApp());
        await Visit(center,notes,Says("随记"));
        Assert.Equal("随记",await Ask(center,await Visit(center,tasks)));
        Assert.True(Row(center,tasks).Default);
        center.RevokeWiring(Between(center,tasks,notes));
        async Task Again()
        {
            await Close(host);
            host = await Open(plan);
            center = host.Center;
        }
        await Again();
        await Again();
        Assert.Equal("WIRING_MISSING",Row(center,tasks).Code);
        // T-48. The same wiring, now the owner's own decision, is not a default any more.
        Confirm(center,tasks,notes);
        Assert.Equal((notes,false),(Row(center,tasks).Provider!.Key,Row(center,tasks).Default));
        var memo = await Put(center,MemoApp(taking:false));
        Confirm(center,tasks,memo);
        await Again();
        Assert.Equal(memo,Row(center,tasks).Provider!.Key);
        await Do(center,memo,"uninstall");
        await Do(center,notes,"uninstall");
        await Put(center,NotesApp());
        await Again();
        Assert.Equal("WIRING_MISSING",Row(center,tasks).Code);
        await Close(host);
    }

    [Theory]
    [InlineData("disable provider","generation")]
    [InlineData("disable and enable provider","generation")]
    [InlineData("disable user","generation")]
    [InlineData("upgrade provider","generation")]
    [InlineData("upgrade user","generation")]
    [InlineData("damage provider","stopped")]
    [InlineData("uninstall provider","uninstalled")]
    [InlineData("revoke","revoked")]
    [InlineData("revoke and confirm","revoked")]
    [InlineData("confirm again","reconfirmed")]
    [InlineData("takeover","replaced")]
    [InlineData("unrelated","")]
    public async Task A76_ACallThatOutlivesItsWiringIsNotDelivered(string during, string why)
    {
        var host = await Open();
        var center = host.Center;
        var (tasks,notes) = (await Put(center,UserApp()),await Put(center,NotesApp()));
        Confirm(center,tasks,notes);
        var provider = await Visit(center,notes);
        var user = await Visit(center,tasks);
        var call = Ask(center,user);
        var request = await provider.First.Task.WaitAsync(TimeSpan.FromSeconds(10));
        switch (during)
        {
            case "disable provider": await Do(center,notes,"disable"); break;
            case "disable and enable provider":
                await Do(center,notes,"disable");
                await Do(center,notes,"enable");
                await Visit(center,notes,Says("新的一代"));
                break;
            case "disable user": await Do(center,tasks,"disable"); break;
            case "upgrade provider": await Put(center,NotesApp("1.1.0")); break;
            case "upgrade user": await Put(center,UserApp(version:"1.1.0")); break;
            // A record is only checked at a start, so the way into repair passes through one.
            case "damage provider":
                Damage(notes);
                await Close(host);
                break;
            case "uninstall provider": await Do(center,notes,"uninstall"); break;
            case "revoke": center.RevokeWiring(Between(center,tasks,notes)); break;
            case "revoke and confirm":
                center.RevokeWiring(Between(center,tasks,notes));
                Confirm(center,tasks,notes);
                break;
            case "confirm again": Confirm(center,tasks,notes); break;
            case "takeover": await Put(center,MemoApp()); break;
            default: await Put(center,Make("other")); break;
        }
        provider.Release(request,new { items=new[] { "随记" } });
        Assert.Equal(why == "" ? "随记" : "WIRING_ENDED",await call.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1,provider.Count);
        // Answering twice, or for someone else's request, changes nothing.
        provider.Release(request,new { items=new[] { "再来" } });
        if (during == "damage provider") return;
        var ended = center.WiringState().Rows.SingleOrDefault(r => r.User.Key == tasks)?.Ended;
        if (why == "") Assert.Null(ended);
        else Assert.NotNull(ended);
        if (why is "revoked" or "reconfirmed" or "replaced") Assert.Equal(why,ended!.Reason);
        if (during is "upgrade provider" or "upgrade user") Assert.Equal("generation",ended!.Reason);
        await Close(host);
    }

    [Fact]
    public async Task A77_TwoApplicationsCallingEachOtherNeverWaitForEachOthersLocks()
    {
        var host = await Open();
        var center = host.Center;
        const string listing = "test.tasks.read@1";
        var tasks = await Put(center,Wired("tasks",provides:[Opens(listing)],consumes:[Wants()]));
        var notes = await Put(center,Wired("notes",provides:[Opens()],consumes:[Wants(listing)]));
        var other = await Put(center,Make("other"));
        Confirm(center,tasks,notes);
        Confirm(center,notes,tasks,listing);
        // Every one of the 200 requests is held until all have arrived, so all are in flight at once.
        var arrived = new CountdownEvent(200);
        var gate = new ManualResetEventSlim();
        Func<WiringRequest,object?> Hold(string text) => request =>
        {
            arrived.Signal();
            gate.Wait(TimeSpan.FromSeconds(20));
            return new { items=new[] { text + request.Input.GetProperty("query").GetString() } };
        };
        ThreadPool.GetMinThreads(out var workers,out var ports);
        ThreadPool.SetMinThreads(Math.Max(workers,240),ports);
        try
        {
            var (a,b) = (await Visit(center,tasks,Hold("待办")),await Visit(center,notes,Hold("随记")));
            var calls = Enumerable.Range(0,100).SelectMany(i => new[]
            {
                Ask(center,a,input:new { query=i.ToString() }),Ask(center,b,name:listing,input:new { query=i.ToString() })
            }).ToArray();
            Assert.True(arrived.Wait(TimeSpan.FromSeconds(15)));
            var clock = Stopwatch.StartNew();
            Assert.Equal(other,(await center.OpenAsync(other)).Key);
            await Do(center,other,"disable");
            Assert.Equal("disabled",App(center,other).Installation.State);
            Assert.Equal(2,center.WiringState().Rows.Length);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5),clock.Elapsed.ToString());
            Assert.DoesNotContain(calls,c => c.IsCompleted);
            gate.Set();
            var results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(20));
            for (var i = 0; i < 100; i++) Assert.Equal(("随记" + i,"待办" + i),(results[2 * i],results[2 * i + 1]));
        }
        finally
        {
            gate.Set();
            ThreadPool.SetMinThreads(workers,ports);
        }
        await Close(host);
    }

    // T-43, T-45. An application's own interface needs no wiring; one that takes several says which.
    [Fact]
    public async Task R31_R36_OwnInterfacesAndSeveralProviders()
    {
        var host = await Open();
        var center = host.Center;
        var bench = await Put(center,Wired("workbench",provides:[Opens(Models)],consumes:[Wants(Models)]));
        var own = await Visit(center,bench,Says("自带"));
        Assert.Equal("自带",await Ask(center,own,name:Models));
        Assert.True(Row(center,bench).Own);
        var models = await Put(center,Wired("models",provides:[Opens(Models)],supersedes:[Models]));
        await Visit(center,models,Says("模型"));
        Assert.Equal("模型",await Ask(center,own,name:Models));

        var (notes,memo) = (await Put(center,NotesApp()),await Put(center,MemoApp()));
        var agent = await Put(center,Wired("agent",consumes:[Wants(many:true)]));
        Confirm(center,agent,notes);
        Confirm(center,agent,memo);
        await Visit(center,notes,Says("随记"));
        var many = await Visit(center,agent);
        Assert.Equal("BAD_INPUT",await Ask(center,many));
        var list = center.WiringConnections(many.Page,Reading);
        Assert.Equal([false,true],list.Select(c => c.Usable).Order());
        // The handle says nothing about who it is.
        Assert.All(list,c => Assert.Matches("^[0-9a-f]{32}$",c.Connection));
        Assert.Equal("随记",await Ask(center,many,connection:list.Single(c => c.Usable).Connection));
        Assert.Equal("PROVIDER_STOPPED",await Ask(center,many,connection:list.Single(c => !c.Usable).Connection));
        Assert.Equal("WIRING_MISSING",await Ask(center,many,connection:new string('0',32)));
        Assert.Equal("INTERFACE_NOT_DECLARED",Refused(() => center.WiringConnections(many.Page,Models)).Code);
        await Close(host);
    }

    public static IEnumerable<object[]> Plays() => Vectors().Select(v => new object[] { v.GetProperty("name").GetString()! });

    private static IEnumerable<JsonElement> Vectors()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName,"formal","vectors","wiring-vectors.json"))) root = root.Parent!;
        using var file = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root.FullName,"formal","vectors","wiring-vectors.json")));
        // D-15 is not implemented: an installed application cannot change its key, so those sequences stay in the model.
        return file.RootElement.GetProperty("vectors").EnumerateArray().Where(v => v.GetProperty("op").GetString() == "play" &&
            v.GetProperty("name").GetString() is not ("provider-rekeyed" or "user-rekeyed")).Select(v => v.Clone()).ToArray();
    }

    // Formal.Wiring's whole sequences on real packages: every activation is a signed install or upgrade with its
    // own journal, a damage is a damaged record found by the next start, and the plan is the bundled catalogue's.
    [Theory]
    [MemberData(nameof(Plays))]
    public async Task FormalSequencesHoldOnRealInstallations(string name)
    {
        var vector = Vectors().Single(v => v.GetProperty("name").GetString() == name);
        var capabilities = new[] { "","data.read","data.write" };
        var operations = new[] { "","list","find" };
        string[] Texts(JsonElement value, string field, string[] words) =>
            value.GetProperty(field).EnumerateArray().Select(i => words[i.GetInt32()]).ToArray();
        var versions = new Dictionary<string,int>();
        var open = new HashSet<string>();
        string Identity(string app) => "dev." + app + ".app@" + Fp(author);
        SignedBundle Package(string app, JsonElement p) => Raw(JsonSerializer.Serialize(new ApplicationManifest("dev." + app + ".app",app,
            "1." + (versions[app] = versions.GetValueOrDefault(app) + 1) + ".0","bundle",app + ".html",">=1.0.0 <2.0.0",Texts(p,"caps",capabilities),null,null,
            p.GetProperty("offers").EnumerateArray().Select(o => new ProvidedInterface(o.GetProperty("interface").GetString()!,
                [new("list","read",[],["items"]),new("find","read",[],["d" + o.GetProperty("digest").GetInt32()])])).ToArray() is { Length: > 0 } offers ? offers : null,
            p.GetProperty("uses").EnumerateArray().Select(u => new ConsumedInterface(u.GetProperty("interface").GetString()!,
                Texts(u,"scope",operations),u.GetProperty("many").GetBoolean() ? "many" : "one")).ToArray() is { Length: > 0 } uses ? uses : null,
            p.GetProperty("supersedes").EnumerateArray().Select(s => s.GetString()!).ToArray() is { Length: > 0 } takes ? takes : null),DevelopmentProfile.Json),app + ".html");

        var host = await Open();
        async Task Restart(IApplicationServices? services = null)
        {
            await Close(host);
            host = await Open(services);
            foreach (var app in open.Where(a => App(host.Center,AppKey(Identity(a))).Installation.State == "active")) await Visit(host.Center,AppKey(Identity(app)));
        }
        var peers = new Dictionary<string,Peer>();
        var outcomes = new List<string>();
        foreach (var act in vector.GetProperty("actions").EnumerateArray())
        {
            var app = act.TryGetProperty("app",out var id) ? id.GetString()! : "";
            var key = AppKey(Identity(app));
            WiringLink Link(JsonElement l) => new(Identity(l.GetProperty("user").GetString()!),Identity(l.GetProperty("provider").GetString()!),l.GetProperty("interface").GetString()!);
            try
            {
                switch (act.GetProperty("act").GetString())
                {
                    case "activate":
                        open.Remove(app);
                        // A stopped application is enabled as it is. Another version waits until it runs again.
                        if (host.Center.State().Applications.Any(a => a.Key == key && a.Installation.State == "disabled"))
                        {
                            await Do(host.Center,key,"enable");
                            break;
                        }
                        var decision = Agree(host.Center,Package(app,act.GetProperty("package")));
                        Assert.Equal(act.GetProperty("how").GetString(),decision.Change.Action);
                        await host.Center.ApplyAsync(decision with
                        {
                            Takeover=act.GetProperty("seen").EnumerateArray().Select(m =>
                                new WiringMark(Identity(m.GetProperty("user").GetString()!),m.GetProperty("interface").GetString()!)).ToArray()
                        });
                        break;
                    case "deactivate":
                        open.Remove(app);
                        await Do(host.Center,key,act.GetProperty("removed").GetBoolean() ? "uninstall" : "disable");
                        break;
                    // Never installed: its first trial fails. Its next package is a newer one.
                    case "damage" when host.Center.State().Applications.All(a => a.Key != key):
                        using (var bare = JsonDocument.Parse("{\"caps\":[1],\"offers\":[],\"uses\":[],\"supersedes\":[]}"))
                        {
                            var first = Agree(host.Center,Package(app,bare.RootElement));
                            Assert.Equal("failed",(await host.Center.ApplyAsync(first with { Trial=first.Trial! with { Ready=false } })).Phase);
                        }
                        break;
                    case "damage":
                        open.Remove(app);
                        Damage(key);
                        await Restart();
                        break;
                    case "page" when act.GetProperty("open").GetBoolean():
                        // A package that declares nothing has no page in wiring.
                        if (host.Center.State().Applications.Any(a => a.Key == key && a.Installation.State == "active") &&
                            (await host.Center.OpenAsync(key)).Wired)
                        {
                            peers[app] = await Visit(host.Center,key);
                            open.Add(app);
                        }
                        break;
                    case "page":
                        host.Center.LeaveWiring(peers[app].Page);
                        open.Remove(app);
                        break;
                    case "boot":
                        await Restart(new Defaults(act.GetProperty("plan").EnumerateArray().Select(Link).ToArray()));
                        await Restart();
                        break;
                    default:
                        var link = Link(act.GetProperty("link"));
                        long Revision(string identity) => host.Center.State().Applications.SingleOrDefault(a => a.Key == AppKey(identity))?.Installation.Revision ?? 0;
                        var change = new WiringChange(AppKey(link.User),AppKey(link.Provider),link.Interface,Revision(link.User),Revision(link.Provider));
                        if (act.GetProperty("act").GetString() == "confirm") host.Center.ConfirmWiring(change);
                        else host.Center.RevokeWiring(change);
                        break;
                }
                outcomes.Add("OK");
            }
            catch (HostError error) { outcomes.Add(error.Code); }
        }
        var expected = vector.GetProperty("expected").GetString()!.Split('|');
        Assert.Equal(expected[0],string.Join(",",outcomes));
        // Rows taken over together are numbered in the order of the applications, which here is that of their keys.
        static string Unnumbered(string text) => text[..text.IndexOf('#')] + text[text.IndexOf('=')..];
        var rows = host.Center.WiringState().Rows.ToArray();
        string State(WiringRow r) => r.Code switch
        {
            "OK" => "usable", "WIRING_RECONFIRM" => "reconfirm", "WIRING_MISSING" => "void", _ => "stopped"
        };
        string ConsentState(WiringConsent c)
        {
            if (rows.SingleOrDefault(r => !r.Own && r.Provider?.Key == AppKey(c.Provider) &&
                r.User.Key == AppKey(c.User) && r.Interface == c.Interface) is { } direct) return State(direct);
            if (rows.SingleOrDefault(r => r.Own && r.Idle?.Key == AppKey(c.Provider) &&
                r.User.Key == AppKey(c.User) && r.Interface == c.Interface) is { } idle)
                return idle.Reasons.Any(x => x.Reason is "key" or "capabilities" or "scope") ? "reconfirm" : "stopped";
            return "void";
        }
        var consents = File.Exists(Path.Combine(home,WiringLedger.File)) ? Kept().Consents : [];
        // An application that is gone has no row of its own. Its consents still end as the model says.
        string Name(string identity) => identity.Split('.')[1];
        Assert.Equal(expected[1].Split(',',StringSplitOptions.RemoveEmptyEntries).Select(Unnumbered).Order(StringComparer.Ordinal),
            consents.Select(c => $"{Name(c.User)}>{Name(c.Provider)}:{c.Interface}={ConsentState(c)}").Order(StringComparer.Ordinal));
        if (expected[1].Split(',') is [{ Length: > 0 } single])
            Assert.Equal(single[(single.IndexOf('#') + 1)..single.IndexOf('=')],Assert.Single(consents).Serial.ToString());
        await Close(host);
    }

    [Fact]
    public async Task R27_RevokeWiringWorksWhileStoragePausedAndEndsInFlightCalls()
    {
        var disk = new FakeVolume();
        await using var storage = new StorageHealth(home,disk);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home,runtime,storage:storage);
        await center.StartAsync();
        var (tasks,notes) = (await Put(center,UserApp()),await Put(center,NotesApp()));
        var reader = await Put(center,UserApp("reader"));
        Confirm(center,tasks,notes);
        var provider = await Visit(center,notes);
        var user = await Visit(center,tasks);
        var pending = Ask(center,user);
        await provider.First.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Inject ENOSPC -> STORAGE_PAUSED. Confirming a new wiring is blocked, but revoking is allowed (R-27).
        storage.Report(new DiskFull(),"applications");
        Assert.True(storage.Snapshot.AdmissionPaused);
        Assert.Equal("STORAGE_PAUSED",Refused(() => center.ConfirmWiring(Between(center,reader,notes))).Code);
        center.RevokeWiring(Between(center,tasks,notes));
        Assert.Equal("WIRING_ENDED",await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("WIRING_MISSING",await Ask(center,user));
        await Close((runtime,center));
    }

    [Fact]
    public async Task R36_OwnPartInFlightEndsImmediatelyWhenTakerReenabledOrUserUpgraded()
    {
        var host = await Open();
        var center = host.Center;
        var bench = await Put(center,Wired("workbench",provides:[Opens(Models)],consumes:[Wants(Models)]));
        var models = await Put(center,Wired("models",provides:[Opens(Models)],supersedes:[Models]));
        await Do(center,models,"disable");
        var slow = await Visit(center,bench);
        var waiting = Ask(center,slow,name:Models);
        await slow.First.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Re-enabling the taker ends the in-flight own-part call right away, without waiting for a late answer or timeout.
        await Do(center,models,"enable");
        Assert.Equal("WIRING_ENDED",await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(("user","replaced"),(Row(center,bench).Ended!.Side,Row(center,bench).Ended!.Reason));

        // Own-part in-flight call during user upgrade is also ended and late answer is dropped.
        await Do(center,models,"uninstall");
        var own = await Visit(center,bench);
        var call = Ask(center,own,name:Models);
        var req = await own.First.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Put(center,Wired("workbench","1.1.0",provides:[Opens(Models)],consumes:[Wants(Models)]));
        own.Release(req,new { items=new[] { "旧代次" } });
        Assert.Equal("WIRING_ENDED",await call.WaitAsync(TimeSpan.FromSeconds(5)));
        await Close(host);
    }

    [Fact]
    public async Task R31_OwnMeanwhileExplainsDisabledTakerEvenWhenAlsoWidened()
    {
        var host = await Open();
        var center = host.Center;
        var bench = await Put(center,Wired("workbench",provides:[Opens(Models)],consumes:[Wants(Models)]));
        var models = await Put(center,Wired("models",provides:[Opens(Models)],supersedes:[Models]));
        await Put(center,Wired("models","1.1.0",provides:[Opens(Models)],supersedes:[Models],scopes:["data.read","data.write"]));
        await Do(center,models,"disable");
        var row = Row(center,bench);
        Assert.Equal((true,"OK",bench,models),(row.Own,row.Code,row.Provider!.Key,row.Idle?.Key));
        var why = Why(row);
        Assert.Contains("provider:disabled",why);
        Assert.Contains("provider:capabilities=data.write",why);
        await Close(host);
    }

    [Fact]
    public async Task R29_BodyLimitCountsUtf8Bytes()
    {
        var host = await Open();
        var center = host.Center;
        var (tasks,notes) = (await Put(center,UserApp()),await Put(center,NotesApp()));
        Confirm(center,tasks,notes);
        // 30,000 CJK characters = 30,000 UTF-16 code units (< 65,536), but 90,000 UTF-8 bytes (> 64 KiB).
        var cjk = new string('记',30_000);
        var provider = await Visit(center,notes,_ => new { items=new[] { cjk } });
        var user = await Visit(center,tasks);
        Assert.Equal("BAD_INPUT",await Ask(center,user,input:new { query=cjk }));
        Assert.Equal(0,provider.Count);
        Assert.Equal("PROVIDER_FAILED",await Ask(center,user,input:new { query="小" }));
        Assert.Equal(1,provider.Count);
        // A field name that is not text is not one the manifest lists. It ends that call and nothing else.
        var odd = JsonDocument.Parse("""{"\ud83d":1}""").RootElement;
        Assert.Equal("BAD_INPUT",await Ask(center,user,input:odd));
        center.LeaveWiring(provider.Page);
        provider = await Visit(center,notes,_ => odd);
        Assert.Equal("PROVIDER_FAILED",await Ask(center,user,input:new { query="小" }).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1,provider.Count);
        await Close(host);
    }

    [Fact]
    public async Task R34_UnreadableLedgerHidesOwnRowsAndSettledSelfUserStillTakesOver()
    {
        var host = await Open();
        var center = host.Center;
        var notes = await Put(center,NotesApp());
        var tasks = await Put(center,UserApp());
        var bench = await Put(center,Wired("workbench",provides:[Opens()],consumes:[Wants()]));
        var alt = await Put(center,Wired("alt",provides:[Opens()]));
        Confirm(center,tasks,notes);
        var memoPkg = MemoApp();
        var choice = Agree(center,memoPkg);
        Assert.Equal(2,choice.Takeover!.Length);
        await Close(host);

        // Unreadable wiring.json exposes Readable=false and empty rows (never an own code="OK" row).
        var ledgerPath = Path.Combine(home,WiringLedger.File);
        var backup = File.ReadAllBytes(ledgerPath);
        File.WriteAllText(ledgerPath,"{");
        host = await Open();
        Assert.False(host.Center.WiringState().Readable);
        Assert.Empty(host.Center.WiringState().Rows);
        await Close(host);
        File.WriteAllBytes(ledgerPath,backup);

        // After confirming alt and revoking alt (Settled changes while Latest returns to null),
        // bench uses its own part and a fresh install of memo still previews and takes over both.
        host = await Open();
        center = host.Center;
        Confirm(center,bench,alt);
        center.RevokeWiring(Between(center,bench,alt));
        Assert.Equal("OK",Row(center,bench).Code);
        Assert.True(Row(center,bench).Own);
        var memo = await Put(center,memoPkg);
        Assert.Equal(memo,Row(center,bench).Provider!.Key);
        Assert.Equal(memo,Row(center,tasks).Provider!.Key);
        await Close(host);
    }
}
