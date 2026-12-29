using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

// F-12, S-40..S-45, A-80..A-90, on real packages, real processes and real files. The worker is
// tests/Longe.AppWorker.Sample: it writes down every start and every request it sees, so these count what
// reached a process and not what the Host says it sent. What the model covers is in Formal.Replay.Tests; the
// meeting code, which is the boundary check itself, is in runtime/reuse/tests/Longe.Meeting.Worker.Tests.
public sealed partial class CenterScenarios
{
    [Fact]
    public void StandaloneWorkerSharesHostRuntimeAndNeverSearchesOtherFolders()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var folder = Directory.CreateTempSubdirectory("longe-worker-layout-");
        try
        {
            var root = folder.FullName;
            var binary = Path.Combine(root, "Longe.Host");
            var launcher = Path.Combine(root, "Longe.BundledWorker");
            foreach (var name in new[] { "Longe.Host", "Longe.Host.dll", "libhostfxr.dylib", "libcoreclr.dylib",
                "System.Private.CoreLib.dll", "Longe.BundledWorker", "Longe.BundledWorker.dll",
                "Longe.BundledWorker.runtimeconfig.json", "Longe.BundledWorker.deps.json" })
                File.WriteAllBytes(Path.Combine(root, name), []);
            var found = WorkerRuntime.Published(binary, root + Path.DirectorySeparatorChar);
            Assert.NotNull(found);
            Assert.Equal(launcher, found.Value.Starter);
            Assert.Equal("""{"longeWorker":1}""", Encoding.UTF8.GetString(found.Value.Settings));
            Assert.Null(WorkerRuntime.Published(binary, Path.GetTempPath()));
            Assert.Null(WorkerRuntime.Published("Longe.Host", root));
            var dev = launcher + ".runtimeconfig.dev.json";
            File.WriteAllText(dev, "{}");
            Assert.Null(WorkerRuntime.Published(binary, root));
            File.Delete(dev);
            File.Delete(launcher);
            Assert.Null(WorkerRuntime.Published(binary, root));
            File.CreateSymbolicLink(launcher, binary);
            Assert.Null(WorkerRuntime.Published(binary, root));
        }
        finally { folder.Delete(recursive:true); }
    }

    // A-88, R-41. NativeAOT cannot fall back to the system dotnet or a sibling app.
    [Fact]
    public void NativeHostRequiresItsSharedWorkerAndRuntime()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var folder = Directory.CreateTempSubdirectory("longe-native-worker-");
        try
        {
            var binary = Path.Combine(folder.FullName, "Longe.Host");
            File.WriteAllBytes(binary, []);
            Assert.Null(WorkerRuntime.Native(binary));
            var runtime = folder.CreateSubdirectory("worker");
            var extension = OperatingSystem.IsMacOS() ? ".dylib" : ".so";
            string[] components = ["libhostfxr" + extension, "libhostpolicy" + extension, "libcoreclr" + extension,
                "System.Private.CoreLib.dll", "Longe.BundledWorker", "Longe.BundledWorker.dll",
                "Longe.BundledWorker.runtimeconfig.json", "Longe.BundledWorker.deps.json"];
            foreach (var name in components) File.WriteAllBytes(Path.Combine(runtime.FullName, name), []);
            var launcher = Path.Combine(runtime.FullName, "Longe.BundledWorker");
            Assert.Equal(launcher, WorkerRuntime.Native(binary)?.Starter);
            foreach (var name in components)
            {
                var path = Path.Combine(runtime.FullName, name);
                File.Delete(path);
                Assert.Null(WorkerRuntime.Native(binary));
                File.CreateSymbolicLink(path, binary);
                Assert.Null(WorkerRuntime.Native(binary));
                File.Delete(path);
                File.WriteAllBytes(path, []);
            }
            var elsewhere = Path.Combine(folder.FullName, "other");
            Directory.Move(runtime.FullName, elsewhere);
            Directory.CreateSymbolicLink(runtime.FullName, elsewhere);
            Assert.Null(WorkerRuntime.Native(binary));
        }
        finally { folder.Delete(recursive:true); }
    }

    private const string Box = "test.box.notes@1";
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(20),TimeSpan.FromMinutes(5),TimeSpan.FromSeconds(3));
    private static readonly InterfaceOperation[] Boxed =
    [
        new("list","read",[],["items"]),new("put","write",["name","text"],["items"]),new("wait","read",["name"],["items"]),
        new("wrong","read",[],["items"]),new("large","read",[],["items"]),new("huge","read",[],["items"]),
        new("surrogate","read",[],["items"])
    ];

    // What came with Longe. The owner's own packages are signed by `author` and never carry a worker.
    private sealed class WorkerShelf(ECDsa publisher) : IApplicationServices, IDisposable
    {
        internal List<BundledPackage> Items { get; } = [];
        public IReadOnlyList<BundledPackage> Included => Items;
        public IScopedServices Bind(ServiceBinding binding) => new ExampleScope(binding);
        public string? Export(AppOwner owner) => null;
        internal ECDsa Publisher => publisher;
        public void Dispose() => publisher.Dispose();
    }

    private static WorkerShelf NewShelf() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    private static string SamplePath => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../Longe.AppWorker.Sample/bin",
        new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name,"net10.0"));

    private static byte[] Zip(IEnumerable<(string Name,byte[] Content)> files)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes,ZipArchiveMode.Create,leaveOpen:true))
            foreach (var (name,content) in files)
            {
                using var target = zip.CreateEntry(name).Open();
                target.Write(content);
            }
        return bytes.ToArray();
    }

    private static (string Name,byte[] Content)[] SampleFiles => Directory.GetFiles(SamplePath,"*.dll")
        .Select(f => (Path.GetFileName(f),File.ReadAllBytes(f))).ToArray();

    // Two assemblies, and one marker for each way this version fails.
    private static byte[] SampleProgram(params string[] modes) =>
        Zip(SampleFiles.Concat(modes.Select(m => ("mode." + m + ".dll",Encoding.UTF8.GetBytes(m)))));

    private static WorkerDeclaration Declares(byte[] program, params InterfaceOperation[] operations) =>
        new("Longe.AppWorker.Sample.dll",VerifiedPackage.Hash(program),operations);

    private SignedBundle Ship(WorkerShelf shelf, string version = "1.0.0", byte[]? program = null, string id = "box", string? worker = null)
    {
        program ??= SampleProgram();
        var app = new ApplicationManifest("test." + id,id,version,"bundle",id + ".html",">=1.0.0 <2.0.0",["data.read","data.write"],
            Provides:[new(Box,Boxed)],Consumes:[Wants(Box,scope:["list"])],Worker:Declares(program,new("facts","read",[],["items"]),new("put","write",["name","text"],["items"])));
        var manifest = JsonSerializer.Serialize(app,DevelopmentProfile.Json);
        if (worker != null) manifest = manifest[..manifest.IndexOf(",\"worker\":",StringComparison.Ordinal)] + ",\"worker\":" + worker + "}";
        var bundle = Raw(manifest,app.Entry,shelf.Publisher,"<!doctype html><html><body>" + id + version + "</body></html>");
        shelf.Items.Add(new BundledPackage(shelf.Publisher.ExportSubjectPublicKeyInfo(),"随附发布者",bundle,Program:program));
        return bundle;
    }

    private async Task<(HostRuntime Runtime, ApplicationCenter Center)> Host(WorkerShelf shelf, WorkerLimits? limits = null,
        StorageHealth? health = null, IReadOnlyCollection<string>? registered = null)
    {
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home,runtime,shelf,health)
            { WorkerLimits=limits ?? Quick,RestLimit=TimeSpan.FromMilliseconds(500),Registered=registered ?? Admission.Registered };
        await center.StartAsync();
        return (runtime,center);
    }

    private string Private(string key) => Path.Combine(home,"applications",key,"private");
    private string[] Log(string key, string name)
    {
        var path = Path.Combine(Private(key),name + ".log");
        return File.Exists(path) ? File.ReadAllLines(path) : [];
    }
    private int Starts(string key) => Log(key,"starts").Length;
    private int LastProcess(string key) => int.Parse(Log(key,"starts")[^1]);
    private void Go(string key, string name) => File.WriteAllText(Path.Combine(Private(key),name + ".go"),"");

    private static bool Alive(int process)
    {
        try
        {
            using var found = Process.GetProcessById(process);
            return !found.HasExited;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
    }

    private static async Task Eventually(Func<bool> done, string what)
    {
        for (var waited = Stopwatch.StartNew(); !done(); await Task.Delay(10))
            Assert.True(waited.Elapsed < Soon,"Still waiting: " + what);
    }

    // An application with a worker, one that is wired to it, and that one's open page.
    private async Task<(string Box,Peer User)> Pair(ApplicationCenter center, SignedBundle package)
    {
        var box = await Put(center,package);
        var tasks = await Put(center,Wired("tasks",consumes:[Wants(Box,scope:["list","put","wait","wrong","large","huge","surrogate"])]));
        Confirm(center,tasks,box,Box);
        return (box,await Visit(center,tasks,ready:false));
    }

    private static Task<string> AskBox(ApplicationCenter center, Peer user, string operation = "list", object? input = null) =>
        Ask(center,user,operation,Box,input);

    // Starts a call that stays with the worker until `Go`.
    private async Task<Task<string>> Hang(ApplicationCenter center, string box, Peer user, string name)
    {
        var call = AskBox(center,user,"wait",new { name });
        await Eventually(() => File.Exists(Path.Combine(Private(box),name + ".waiting")),"the worker took " + name);
        return call;
    }

    private static (string? State,string? Problem) Now(ApplicationCenter center, string key) =>
        (App(center,key).Worker?.State,App(center,key).Worker?.Problem);

    private Dictionary<string,string> Contents(string key) => Directory.GetFiles(Private(key),"*",SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(Private(key),f),f => Convert.ToHexString(File.ReadAllBytes(f)));

    [Fact]
    public async Task A80_AWorkerAnswersWithoutAPageAndComesAndGoesByItself()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var limits = Quick with { Idle=TimeSpan.FromMilliseconds(400) };
        var host = await Host(shelf,limits);
        var center = host.Center;
        var (box,user) = await Pair(center,package);
        // Installing, enabling and looking at it start nothing.
        await Do(center,box,"disable");
        Assert.Null(App(center,box).Worker);
        Assert.Equal("provider:disabled",Assert.Single(Why(Row(center,user.Page.Key))));
        await Do(center,box,"enable");
        Assert.Equal(("idle",null),Now(center,box));
        Assert.Equal(("OK",0),(Row(center,user.Page.Key).Code,Row(center,user.Page.Key).Reasons.Length));
        Assert.Equal(0,Starts(box));

        // S-40. The first call starts it. Its page was never opened.
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="a",text="第一篇" }));
        Assert.Equal("第一篇",await AskBox(center,user));
        Assert.Equal(1,Starts(box));
        Assert.Equal("running",Now(center,box).State);
        // Also while its page is open. What that page says it answers is never asked.
        var page = await Visit(center,box,Says("页面"));
        Assert.Equal("第一篇",await AskBox(center,user));
        Assert.Equal(0,page.Count);

        // Calls that overlap share the one process.
        Assert.All(await Task.WhenAll(Enumerable.Range(0,40).Select(_ => AskBox(center,user))),said => Assert.Equal("第一篇",said));
        Assert.Equal(1,Starts(box));

        var first = LastProcess(box);
        await Eventually(() => Now(center,box).State == "idle","it stops when nobody needs it");
        Assert.False(Alive(first));
        Assert.Equal("第一篇",await AskBox(center,user));
        Assert.Equal(2,Starts(box));

        // A restart starts nothing either, and closing waits until it is gone.
        var second = LastProcess(box);
        await Close(host);
        Assert.False(Alive(second));
        host = await Host(shelf,limits);
        center = host.Center;
        Assert.Equal(("idle",null),Now(center,box));
        Assert.Equal(2,Starts(box));
        user = await Visit(center,user.Page.Key,ready:false);
        Assert.Equal("第一篇",await AskBox(center,user));
        Assert.Equal(3,Starts(box));
        await Close(host);
    }

    [Fact]
    public async Task A81_AProcessThatIsKilledFailsOnlyWhatItHadInHand()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var host = await Host(shelf);
        var center = host.Center;
        var (box,user) = await Pair(center,package);
        var held = await Hang(center,box,user,"a");
        using (var process = Process.GetProcessById(LastProcess(box))) process.Kill();
        Assert.Equal("PROVIDER_FAILED",await held.WaitAsync(Soon));
        // Not sent again: it may have done a part of it.
        Assert.Single(Log(box,"requests"),r => r.Contains("/wait ",StringComparison.Ordinal));
        Assert.Equal(1,Starts(box));
        await Eventually(() => Now(center,box).State == "idle","the Host noticed");
        // Nothing else is affected.
        var other = await Put(center,Make("other"));
        var opened = await center.OpenAsync(other);
        await center.CallAsync(new AppCall(other,opened.Generation,opened.Token,"data.write",new DraftEdit("照常",0,opened.Generation)));
        Assert.Equal("照常",center.Export(other).Text);
        Assert.Equal("active",App(center,box).Installation.State);

        Assert.Equal("ok",await AskBox(center,user,"put",new { name="a",text="再来" }));
        Assert.Equal(2,Starts(box));
        // It answered before it died this time, so nothing counts against it.
        for (var i = 0; i < 4; i++)
        {
            using (var process = Process.GetProcessById(LastProcess(box))) process.Kill();
            await Eventually(() => Now(center,box).State == "idle","the Host noticed");
            Assert.Equal("再来",await AskBox(center,user));
        }
        Assert.Equal(6,Starts(box));
        await Close(host);
    }

    [Theory]
    [InlineData("exit","exited")]
    [InlineData("silent","late")]
    [InlineData("crash","exited")]
    public async Task A82_AfterThreeFailedStartsItWaitsForTheOwner(string mode, string problem)
    {
        using var shelf = NewShelf();
        // The trial only shows that it starts, with an empty folder. These fail with the real one.
        var bad = Ship(shelf,"1.0.0",SampleProgram(mode));
        var good = Ship(shelf,"1.1.0");
        var host = await Host(shelf,mode == "silent" ? Quick with { Ready=TimeSpan.FromSeconds(2) } : Quick);
        var center = host.Center;
        var (box,user) = await Pair(center,bad);
        // One that never gets ready is tried three times within one call. One that dies on a request took it.
        for (var i = 0; i < (mode == "crash" ? 3 : 0); i++) Assert.Equal("PROVIDER_FAILED",await AskBox(center,user));
        Assert.Equal("PROVIDER_STOPPED",await AskBox(center,user));
        Assert.Equal(3,Starts(box));
        for (var i = 0; i < 10; i++) Assert.Equal("PROVIDER_STOPPED",await AskBox(center,user));
        Assert.Equal(3,Starts(box));
        Assert.Equal(("held",problem),Now(center,box));
        var row = Row(center,user.Page.Key);
        Assert.Equal("PROVIDER_STOPPED",row.Code);
        Assert.Equal("provider:held",Assert.Single(Why(row)));
        // T-54. Still enabled, not in repair, and its page opens.
        Assert.Equal("active",App(center,box).Installation.State);
        await center.OpenAsync(box);

        // The owner's retry is one try. A process that comes up is then judged by its first answer.
        var retried = await center.RetryWorkerAsync(box);
        Assert.Equal(4,Starts(box));
        Assert.Equal(mode == "crash" ? "running" : "held",retried.State);
        if (mode == "crash") Assert.Equal("PROVIDER_FAILED",await AskBox(center,user));
        Assert.Equal("PROVIDER_STOPPED",await AskBox(center,user));
        Assert.Equal((4,"held"),(Starts(box),Now(center,box).State));

        // An upgrade that is refused leaves the same generation, and it stays held.
        await Put(center,good);
        Assert.Equal(("idle",null),Now(center,box));
        user = await Visit(center,user.Page.Key,ready:false);
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="b",text="好的" }));
        Assert.Equal(5,Starts(box));
        await Close(host);
    }

    [Fact]
    public async Task A82_AnUpgradeThatDoesNotStartChangesNothing()
    {
        using var shelf = NewShelf();
        var bad = Ship(shelf,"1.0.0",SampleProgram("exit"));
        var never = Ship(shelf,"1.1.0",SampleProgram("never"));
        var host = await Host(shelf);
        var center = host.Center;
        var (box,user) = await Pair(center,bad);
        Assert.Equal("PROVIDER_STOPPED",await AskBox(center,user));
        var before = App(center,box).Installation;
        var refused = await center.ApplyAsync(Agree(center,never));
        Assert.Equal(("failed","NOT_READY"),(refused.Phase,refused.Code));
        var after = App(center,box).Installation;
        Assert.Equal((before.Version,before.Generation),(after.Version,after.Generation));
        // R-40. Still the same generation, so it is still held.
        Assert.Equal(("held","exited"),Now(center,box));
        Assert.Equal("PROVIDER_STOPPED",await AskBox(center,user));
        Assert.Equal(3,Starts(box));
        // R-2. Settle queues removal behind the worker's exit. Observe the actual cleanup,
        // then require the complete retained set to contain only the original version.
        var programs = Path.Combine(home,"applications",box,"program");
        var rejected = VerifiedPackage.Hash(shelf.Items[1].Program!);
        await Eventually(() => !Directory.Exists(Path.Combine(programs,rejected)) &&
            !File.Exists(Path.Combine(programs,rejected + ".zip")),"the refused program is gone");
        Assert.Equal([VerifiedPackage.Hash(shelf.Items[0].Program!)],Directory.GetDirectories(programs)
            .Select(d => Path.GetFileName(d)!).ToArray());
        await Close(host);
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("uninstall")]
    [InlineData("upgrade")]
    [InlineData("replace")]
    [InlineData("close")]
    public async Task A83_WhateverEndsTheGenerationEndsItsWorkerAndKeepsItsFiles(string action)
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var next = action switch { "upgrade" => Ship(shelf,"1.1.0"),"replace" => Ship(shelf,"1.0.0",SampleProgram("other")),_ => null };
        var host = await Host(shelf);
        var center = host.Center;
        var (box,user) = await Pair(center,package);
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="a",text="留着" }));
        var held = await Hang(center,box,user,"b");
        var process = LastProcess(box);
        var kept = Contents(box);
        switch (action)
        {
            case "disable" or "uninstall": await Do(center,box,action); break;
            case "close": await Close(host); break;
            default: await Put(center,next!); break;
        }
        Assert.Equal("WIRING_ENDED",await held.WaitAsync(Soon));
        await Eventually(() => !Alive(process),"the old process is gone");
        // Its answer, if it still came, would find nobody.
        Go(box,"b");
        File.Delete(Path.Combine(Private(box),"b.go"));
        Assert.Equal(kept,Contents(box));
        Assert.Equal(1,Starts(box));

        switch (action)
        {
            case "close": (host,center) = await Again(); break;
            case "disable": await Do(center,box,"enable"); break;
            case "uninstall":
                // R-2. The program goes with the application. What it stored does not.
                await Eventually(() => !Directory.Exists(Path.Combine(home,"applications",box,"program")),"the program is removed");
                Assert.True(App(center,box).Files);
                await Put(center,package);
                Confirm(center,user.Page.Key,box,Box);
                break;
        }
        user = await Visit(center,user.Page.Key,ready:false);
        Assert.Equal("留着",await AskBox(center,user));
        Assert.Equal(2,Starts(box));
        await Close(host);

        async Task<((HostRuntime,ApplicationCenter),ApplicationCenter)> Again()
        {
            var opened = await Host(shelf);
            return (opened,opened.Center);
        }
    }

    [Fact]
    public async Task A83_AnApplicationInRepairHasNoWorker()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var host = await Host(shelf);
        var (box,user) = await Pair(host.Center,package);
        Assert.Equal("ok",await AskBox(host.Center,user,"put",new { name="a",text="留着" }));
        await Close(host);
        var kept = Contents(box);
        Damage(box);
        host = await Host(shelf);
        var center = host.Center;
        Assert.Equal("repair",App(center,box).Installation.State);
        Assert.Null(App(center,box).Worker);
        user = await Visit(center,user.Page.Key,ready:false);
        Assert.Equal("PROVIDER_STOPPED",await AskBox(center,user));
        Assert.Equal(1,Starts(box));
        Assert.Equal(kept,Contents(box));
        await Put(center,package);
        Assert.Equal("留着",await AskBox(center,user));
        await Close(host);
    }

    // The one way into repair while Longe runs (R-28): it came up with storage paused, the recorded page did not
    // pass, and the record waits for the recheck. Until then the application is enabled and answers. Nothing Longe
    // installed gets there, so the recorded copy is replaced here.
    [Fact]
    public async Task A83_OneThatEntersRepairWhileItAnswersIsStoppedAtOnce()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var host = await Host(shelf);
        var (box,user) = await Pair(host.Center,package);
        Assert.Equal("ok",await AskBox(host.Center,user,"put",new { name="a",text="留着" }));
        await Close(host);
        var path = Path.Combine(home,"applications",box);
        var record = DevelopmentProfile.Load<Registry>(path,DevelopmentProfile.Registry,1 << 24);
        var broken = Raw(package.Manifest,"box.html",shelf.Publisher,"<html><body>no doctype</body></html>");
        var digest = VerifiedPackage.Inspect(broken,shelf.Publisher.ExportSubjectPublicKeyInfo()).Digest;
        DevelopmentProfile.Store(path,DevelopmentProfile.Registry,record with
            { Active=broken,Receipts=[..record.Receipts[..^1],record.Receipts[^1] with { Digest=digest }] });

        await using var health = new StorageHealth(home,new FakeVolume());
        health.Report(new DiskFull(),"applications");
        host = await Host(shelf,health:health);
        var center = host.Center;
        Assert.Equal(("active","idle"),(App(center,box).Installation.State,Now(center,box).State));
        user = await Visit(center,user.Page.Key,ready:false);
        var held = await Hang(center,box,user,"b");
        var process = LastProcess(box);
        var kept = Contents(box);
        Assert.False((await health.RecheckAsync()).AdmissionPaused);
        await center.ResumeAsync();
        Assert.Equal("repair",App(center,box).Installation.State);
        Assert.Equal("WIRING_ENDED",await held.WaitAsync(Soon));
        await Eventually(() => !Alive(process),"the old process is gone");
        Assert.Equal("PROVIDER_STOPPED",await AskBox(center,user));
        Assert.Equal(kept,Contents(box));
        Assert.Equal(2,Starts(box));
        // Repaired, it reads what it kept.
        await Put(center,package);
        Assert.Equal("留着",await AskBox(center,user));
        await Close(host);
    }

    [Fact]
    public async Task A83_OneThatDoesNotStopIsEndedWithWhatItStartedBeforeTheNextComes()
    {
        using var shelf = NewShelf();
        var stubborn = Ship(shelf,"1.0.0",SampleProgram("stubborn"));
        var next = Ship(shelf,"1.1.0");
        var host = await Host(shelf,Quick with { Stop=TimeSpan.FromMilliseconds(600) });
        var center = host.Center;
        var (box,user) = await Pair(center,stubborn);
        Assert.Equal("stubborn",await AskBox(center,user));
        var (process,child) = (LastProcess(box),int.Parse(Assert.Single(Log(box,"children"))));
        Assert.True(Alive(process) && Alive(child));
        // A-88. The first message, as it was read. After it come only requests.
        Assert.Equal(JsonSerializer.Serialize(new { longe=1,home=Private(box) }),Assert.Single(Log(box,"told")));

        // R-38. Never two at once, the trial of the new version included. The folder of the programs is in the
        // command line of each, so the system's own list says how many there are.
        using var done = new CancellationTokenSource();
        var folder = Path.Combine(home,"applications",box,"program");
        var most = Task.Run(async () =>
        {
            var seen = 0;
            for (; !done.IsCancellationRequested; await Task.Delay(5)) seen = Math.Max(seen,await RunningAsync(folder));
            return seen;
        });
        var waited = Stopwatch.StartNew();
        await Put(center,next);
        Assert.True(waited.Elapsed >= TimeSpan.FromMilliseconds(500),"It was given time to stop.");
        Assert.False(Alive(process));
        Assert.False(Alive(child));
        user = await Visit(center,user.Page.Key,ready:false);
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="a",text="新的" }));
        await done.CancelAsync();
        Assert.Equal(1,await most);
        await Close(host);
    }

    private static async Task<int> RunningAsync(string folder)
    {
        using var list = Process.Start(new ProcessStartInfo("ps") { ArgumentList={ "-axww","-o","command=" },RedirectStandardOutput=true })!;
        var text = await list.StandardOutput.ReadToEndAsync();
        await list.WaitForExitAsync();
        return text.Split('\n').Count(line => line.Contains(folder,StringComparison.Ordinal) && line.Contains(" exec ",StringComparison.Ordinal));
    }

    [Fact]
    public async Task A84_WhileAnOlderProcessHoldsTheFilesANewOneDoesNotStart()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var host = await Host(shelf,Quick with { Ready=TimeSpan.FromSeconds(1) });
        var center = host.Center;
        var (box,user) = await Pair(center,package);
        File.WriteAllText(Path.Combine(Private(box),"a.note"),"原来的");
        // The one a killed Longe left behind, still busy with its files.
        using (DevelopmentProfile.Hold(Path.Combine(home,"applications",box,"private.lock")))
        {
            Assert.Equal("PROVIDER_STOPPED",await AskBox(center,user));
            Assert.Equal(("held","late"),Now(center,box));
            Assert.Equal(0,Starts(box));
            Assert.Equal(["a.note"],Contents(box).Keys);
            Assert.Equal("UNAVAILABLE",(await Assert.ThrowsAsync<HostError>(() => center.ExportFilesAsync(box,() => new MemoryStream()))).Code);
        }
        // Gone by itself: the owner's retry is enough.
        Assert.Equal("running",(await center.RetryWorkerAsync(box)).State);
        Assert.Equal("原来的",await AskBox(center,user));
        await Close(host);

        // One that is just stopping only delays the next. Nothing fails.
        host = await Host(shelf);
        user = await Visit(host.Center,user.Page.Key,ready:false);
        var old = DevelopmentProfile.Hold(Path.Combine(home,"applications",box,"private.lock"));
        var call = AskBox(host.Center,user);
        await Task.Delay(300);
        Assert.False(call.IsCompleted);
        await old.DisposeAsync();
        Assert.Equal("原来的",await call.WaitAsync(Soon));
        await Close(host);
    }

    private static async Task<Dictionary<string,byte[]>> Unpack(ApplicationCenter center, string key)
    {
        using var bytes = new MemoryStream();
        await center.ExportFilesAsync(key,() => bytes);
        bytes.Position = 0;
        using var zip = new ZipArchive(bytes);
        return zip.Entries.ToDictionary(e => e.FullName,e =>
        {
            using var source = e.Open();
            using var content = new MemoryStream();
            source.CopyTo(content);
            return content.ToArray();
        });
    }

    [Fact]
    public async Task A85_FilesAreExportedAsTheyAreAndNothingIsStartedForIt()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var host = await Host(shelf);
        var center = host.Center;
        var (box,user) = await Pair(center,package);
        // Nothing is offered while there is nothing in it.
        Assert.False(App(center,box).Files);
        Assert.Equal("NO_DATA",(await Assert.ThrowsAsync<HostError>(() => center.ExportFilesAsync(box,() => new MemoryStream()))).Code);
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="笔记",text="第一篇" }));
        Directory.CreateDirectory(Path.Combine(Private(box),"图","深"));
        var random = RandomNumberGenerator.GetBytes(300_000);
        File.WriteAllBytes(Path.Combine(Private(box),"图","深","a b.bin"),random);
        var outside = Path.Combine(Directory.CreateDirectory(Path.Combine(home,"outside")).FullName,"other.txt");
        File.WriteAllText(outside,"别人的");
        File.CreateSymbolicLink(Path.Combine(Private(box),"link.txt"),outside);
        Directory.CreateSymbolicLink(Path.Combine(Private(box),"folder"),Path.GetDirectoryName(outside)!);

        // S-44. While it answers: first that answer, then the files, then whoever came meanwhile.
        var held = await Hang(center,box,user,"b");
        var export = Unpack(center,box);
        var meanwhile = AskBox(center,user);
        await Task.Delay(300);
        Assert.False(export.IsCompleted || meanwhile.IsCompleted || held.IsCompleted);
        Go(box,"b");
        Assert.Equal("b",await held.WaitAsync(Soon));
        var files = await export.WaitAsync(Soon);
        Assert.Equal("第一篇",await meanwhile.WaitAsync(Soon));
        Assert.Equal(2,Starts(box));
        Assert.Equal(random,files["files/图/深/a b.bin"]);
        Assert.Equal("第一篇",Encoding.UTF8.GetString(files["files/笔记.note"]));
        Assert.Equal(["files/b.go","files/b.waiting","files/requests.log","files/starts.log","files/图/深/a b.bin","files/笔记.note"],
            files.Keys.Order(StringComparer.Ordinal));

        // The text its page saved comes along. Disabled or uninstalled makes no difference.
        var opened = await center.OpenAsync(box);
        await center.CallAsync(new AppCall(box,opened.Generation,opened.Token,"data.write",new DraftEdit("页面里的字",0,opened.Generation)));
        foreach (var action in new[] { "disable","uninstall" })
        {
            await Do(center,box,action);
            await Eventually(() => !Alive(LastProcess(box)),"it stopped");
            var kept = Contents(box).Where(f => f.Key is not ("link.txt") && !f.Key.StartsWith("folder",StringComparison.Ordinal))
                .ToDictionary(f => "files/" + f.Key,f => f.Value);
            files = await Unpack(center,box);
            Assert.Equal("页面里的字",Encoding.UTF8.GetString(files["content.txt"]));
            files.Remove("content.txt");
            Assert.Equal(kept,files.ToDictionary(f => f.Key,f => Convert.ToHexString(f.Value)));
            Assert.Equal(2,Starts(box));
        }
        Assert.Equal("别人的",File.ReadAllText(outside));

        // Its worker was never needed, but its page saved something: an archive with that alone.
        var second = await Put(center,Ship(shelf,id:"second"));
        // A folder nobody can look into does not take the application off the list. Its owner can still act on it.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Private(second),UnixFileMode.None);
            Assert.True(App(center,second).Files);
            File.SetUnixFileMode(Private(second),UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        opened = await center.OpenAsync(second);
        await center.CallAsync(new AppCall(second,opened.Generation,opened.Token,"data.write",new DraftEdit("只有字",0,opened.Generation)));
        Assert.True(App(center,second).Files);
        Assert.Equal("只有字",Encoding.UTF8.GetString(Assert.Single(await Unpack(center,second)).Value));
        Assert.Empty(Log(second,"starts"));

        // Without a worker nothing changes: there is text, and there are no files.
        var other = await Put(center,Make("other"));
        Assert.False(App(center,other).Files);
        Assert.Equal("NO_DATA",(await Assert.ThrowsAsync<HostError>(() => center.ExportFilesAsync(other,() => new MemoryStream()))).Code);
        Assert.Equal("",center.Export(other).Text);
        await Close(host);
    }

    [Fact]
    public async Task A86_OnlyApplicationsThatCameWithLongeMayBringOne()
    {
        using var shelf = NewShelf();
        var program = SampleProgram();
        var app = new ApplicationManifest("test.mine","mine","1.0.0","bundle","mine.html",">=1.0.0 <2.0.0",["data.read"],
            Worker:Declares(program));
        var manifest = JsonSerializer.Serialize(app,DevelopmentProfile.Json);
        var package = Raw(manifest,app.Entry);
        var source = Path.Combine(home,"source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source,"longe-plugin.json"),manifest);
        File.WriteAllText(Path.Combine(source,app.Entry),"<!doctype html><html><body>mine</body></html>");
        var host = await Host(shelf);
        Assert.Equal("WORKER_NOT_ALLOWED",Refused(() => host.Center.Inspect(package)).Code);
        Assert.Equal("WORKER_NOT_ALLOWED",(await Assert.ThrowsAsync<HostError>(() =>
            host.Center.PackAsync(new PackRequest(source)))).Code);
        Assert.False(File.Exists(Path.Combine(home,"author.p8")));
        await Close(host);
        Mode(false);
        host = await Host(shelf);
        Assert.Equal("BAD_SIGNATURE",Refused(() => host.Center.Inspect(package)).Code);
        Assert.Empty(Written());
        await Close(host);
    }

    [Fact]
    public async Task A87_ADeclarationOrAProgramThatIsNotRightIsNotInstalled()
    {
        using var shelf = NewShelf();
        var good = Ship(shelf);
        var program = shelf.Items[0].Program!;
        var digest = VerifiedPackage.Hash(program);
        var bad = new List<(string Case,SignedBundle Package)>();
        foreach (var (name,worker) in new (string,string)[]
        {
            ("missing",$$"""{"entry":"Longe.AppWorker.Sample.dll","digest":"{{digest}}"}"""),
            ("unknown",$$"""{"entry":"Longe.AppWorker.Sample.dll","digest":"{{digest}}","operations":[],"args":[]}"""),
            ("null","null"),
            ("list","[]"),
            ("digest",$$"""{"entry":"Longe.AppWorker.Sample.dll","digest":"{{digest.ToUpperInvariant()}}","operations":[]}"""),
            ("path",$$"""{"entry":"../Longe.AppWorker.Sample.dll","digest":"{{digest}}","operations":[]}"""),
            ("kind",$$"""{"entry":"Longe.AppWorker.Sample.exe","digest":"{{digest}}","operations":[]}"""),
            ("effect",$$"""{"entry":"Longe.AppWorker.Sample.dll","digest":"{{digest}}","operations":[{"name":"a","effect":"maybe","input":[],"output":[]}]}"""),
            ("twice",$$"""{"entry":"Longe.AppWorker.Sample.dll","digest":"{{digest}}","operations":[{"name":"a","effect":"read","input":[],"output":[]},{"name":"a","effect":"read","input":[],"output":[]}]}"""),
            ("entry",$$"""{"entry":"Other.dll","digest":"{{digest}}","operations":[]}"""),
            ("case",$$"""{"entry":"longe.appworker.sample.dll","digest":"{{digest}}","operations":[]}"""),
            ("changed",$$"""{"entry":"Longe.AppWorker.Sample.dll","digest":"{{new string('0',64)}}","operations":[]}""")
        }) bad.Add((name,Ship(shelf,"1.1.0",program,worker:worker)));
        var files = SampleFiles;
        foreach (var (name,archive) in new (string,byte[])[]
        {
            ("other file",Zip([..files,("notes.txt",[1])])),
            ("folder",Zip([..files,("inner/more.dll",[1])])),
            ("parent",Zip([..files,("../more.dll",[1])])),
            ("same name",Zip([..files,("LONGE.AppWorker.dll",[1])])),
            ("too many",Zip([..files,..Enumerable.Range(0,63).Select(i => ("more" + i + ".dll",new byte[] { 1 }))])),
            ("unpacks too large",Zip([..files,("more.dll",new byte[WorkerArchive.MaxBytes])])),
            ("too large",Zip([..files,("more.dll",RandomNumberGenerator.GetBytes(WorkerArchive.MaxBytes))])),
            ("not a zip","PK nothing"u8.ToArray())
        }) bad.Add((name,Ship(shelf,"1.1.0",archive)));
        // Without the program at all.
        Ship(shelf,"1.2.0",Zip(files.Append(("last.dll",[2]))));
        shelf.Items[^1] = shelf.Items[^1] with { Program=null };
        bad.Add(("no program",shelf.Items[^1].Bundle));

        var host = await Host(shelf);
        var center = host.Center;
        var box = await Put(center,good);
        var before = App(center,box).Installation;
        var written = Written();
        foreach (var (name,package) in bad)
        {
            var refused = Assert.Throws<HostError>(() => center.Inspect(package));
            Assert.True(refused.Code == "BAD_PACKAGE",name + ": " + refused.Code);
        }
        Assert.Equal(written,Written());
        Assert.Equal((before.Version,before.Revision),(App(center,box).Installation.Version,App(center,box).Installation.Revision));
        // The catalogue does not offer them either.
        Assert.Single(center.Catalogue());
        await Close(host);
    }

    [Fact]
    public async Task A87_ProgramFilesChangedOnDiskAreNeverStarted()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var program = shelf.Items[0].Program!;
        var host = await Host(shelf,Quick with { Idle=TimeSpan.FromMilliseconds(200) });
        var center = host.Center;
        var (box,user) = await Pair(center,package);
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="a",text="一样" }));
        var folder = Path.Combine(home,"applications",box,"program");
        var name = VerifiedPackage.Hash(program);
        var (archive,files) = (Path.Combine(folder,name + ".zip"),Path.Combine(folder,name));
        var signed = SampleFiles.ToDictionary(f => f.Name,f => Convert.ToHexString(f.Content));
        Dictionary<string,string> Unpacked() => Directory.GetFileSystemEntries(files).ToDictionary(f => Path.GetFileName(f)!,
            f => Convert.ToHexString(File.ReadAllBytes(f)));
        Assert.Equal(signed,Unpacked());
        var entry = Path.Combine(files,"Longe.AppWorker.Sample.dll");
        foreach (var change in new Action[]
        {
            () => File.WriteAllBytes(entry,[..File.ReadAllBytes(entry),0]),
            () => File.WriteAllText(Path.Combine(files,"extra.dll"),"x"),
            () => File.Delete(Path.Combine(files,"Longe.AppWorker.dll")),
            () => { Directory.Delete(files,true); Directory.CreateSymbolicLink(files,SamplePath); },
            () => File.WriteAllText(archive,"x"),
            () => { File.Delete(archive); Directory.Delete(files,true); },
            // The runtime would read this beside its settings, unasked.
            () => File.WriteAllText(Path.Combine(folder,"runtime.dev.json"),"{}")
        })
        {
            await Eventually(() => Now(center,box).State == "idle","it stopped");
            change();
            Assert.Equal("一样",await AskBox(center,user));
            Assert.Equal([name,name + ".zip","runtime.json"],Directory.GetFileSystemEntries(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
            Assert.Equal(signed,Unpacked());
            Assert.Equal(program,File.ReadAllBytes(archive));
        }
        Assert.True(File.Exists(Path.Combine(SamplePath,"Longe.AppWorker.Sample.dll")));

        // Neither the copy on disk nor what came with Longe matches: it does not start, and says why.
        await Eventually(() => Now(center,box).State == "idle","it stopped");
        var starts = Starts(box);
        File.WriteAllText(archive,"x");
        shelf.Items[0] = shelf.Items[0] with { Program=SampleProgram("other") };
        Assert.Equal("PROVIDER_STOPPED",await AskBox(center,user));
        Assert.Equal((starts,("held","program")),(Starts(box),Now(center,box)));
        shelf.Items[0] = shelf.Items[0] with { Program=program };
        Assert.Equal("running",(await center.RetryWorkerAsync(box)).State);
        Assert.Equal("一样",await AskBox(center,user));
        await Close(host);
    }

    [Fact]
    public async Task R37_ProgramsStayForThePackageInUseAndTheRecoveryCopyOnly()
    {
        using var shelf = NewShelf();
        var packages = new[] { "1.0.0","1.1.0","1.2.0" }.Select((v,i) => Ship(shelf,v,SampleProgram("kept" + i))).ToArray();
        var names = shelf.Items.Select(i => VerifiedPackage.Hash(i.Program!)).ToArray();
        var host = await Host(shelf);
        var center = host.Center;
        string box = "";
        string[] Kept() => Directory.Exists(Path.Combine(home,"applications",box,"program")) ?
            Directory.GetFiles(Path.Combine(home,"applications",box,"program"),"*.zip").Select(f => Path.GetFileNameWithoutExtension(f)!).ToArray() : [];
        foreach (var package in packages) box = await Put(center,package);
        await Eventually(() => Kept().ToHashSet().SetEquals(names[1..]),"the oldest program is removed");
        // It still starts from what is on disk when this Longe no longer comes with that version.
        shelf.Items.RemoveAll(i => i.Bundle != packages[0]);
        var opened = await center.OpenAsync(box);
        var page = new Peer(center,null);
        page.Page = center.AttendWiring(box,opened.Generation,opened.Token,page.Deliver);
        Assert.Equal(JsonValueKind.Array,(await center.CallWorkerAsync(page.Page,"facts",JsonSerializer.SerializeToElement(new { }))).GetProperty("items").ValueKind);
        await Do(center,box,"uninstall");
        await Eventually(() => Kept().Length == 0,"no program is left");
        await Close(host);
    }

    [Fact]
    public async Task A88_ItLearnsWhereItsFolderIsAndNothingElse()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var secret = "secret-" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable("LONGE_TEST_VALUE",secret);
        Environment.SetEnvironmentVariable("SOME_API_KEY",secret);
        try
        {
            var host = await Host(shelf);
            var center = host.Center;
            var box = await Put(center,package);
            var page = await Visit(center,box,ready:false);
            var facts = (await center.CallWorkerAsync(page.Page,"facts",JsonSerializer.SerializeToElement(new { })))
                .GetProperty("items").EnumerateArray().Select(i => i.GetString()!).ToArray();
            // The last one is not passed on. macOS puts it into every process itself.
            var listed = new[] { "HOME","LANG","LC_ALL","LC_CTYPE","TMPDIR","TZ","DOTNET_EnableDiagnostics","__CF_USER_TEXT_ENCODING" };
            Assert.All(facts.Where(f => f.StartsWith("env ",StringComparison.Ordinal)),f => Assert.Contains(f[4..],listed));
            Assert.Contains("env HOME",facts);
            Assert.DoesNotContain(facts,f => f.StartsWith("arg ",StringComparison.Ordinal));
            // macOS reaches the same folder through a link, and a process sees where that leads.
            static string Real(string path) => path.StartsWith("/private/",StringComparison.Ordinal) ? path["/private".Length..] : path;
            Assert.Equal(Private(box),Assert.Single(facts,f => f.StartsWith("home ",StringComparison.Ordinal))["home ".Length..]);
            Assert.Equal(Real(Private(box)),Real(Assert.Single(facts,f => f.StartsWith("cwd ",StringComparison.Ordinal))["cwd ".Length..]));
            // D-99. The runtime Longe itself is running on.
            Assert.Contains("runtime " + Environment.Version,facts);
            var told = string.Join("\n",facts);
            Assert.DoesNotContain(secret,told);
            Assert.DoesNotContain(opened(center,box).Token,told);
            // D-72. What it is made of was never loaded here.
            Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(),a => a.GetName().Name!.StartsWith("Longe.AppWorker",StringComparison.Ordinal));
            await Close(host);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LONGE_TEST_VALUE",null);
            Environment.SetEnvironmentVariable("SOME_API_KEY",null);
        }

        static OpenedApplication opened(ApplicationCenter center, string key) => center.OpenAsync(key).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task A89_OnlyItsOwnPageReachesItsOwnOperations()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var host = await Host(shelf);
        var center = host.Center;
        var (box,user) = await Pair(center,package);
        var page = await Visit(center,box,ready:false);
        async Task<string> Own(Peer from, string operation, object? input = null)
        {
            try
            {
                return (await center.CallWorkerAsync(from.Page,operation,JsonSerializer.SerializeToElement(input ?? new { })))
                    .GetProperty("items")[0].GetString()!;
            }
            catch (HostError error)
            {
                Assert.Null(error.Detail);
                return error.Code;
            }
        }
        Assert.Equal("ok",await Own(page,"put",new { name="a",text="own" }));
        // `facts` is only for its own page, `list` only for others through the interface.
        Assert.Equal("INTERFACE_NOT_DECLARED",await AskBox(center,user,"facts"));
        Assert.Equal("INTERFACE_NOT_DECLARED",await Own(page,"list"));
        Assert.Equal("INTERFACE_NOT_DECLARED",await Own(user,"facts"));
        Assert.Equal("BAD_INPUT",await Own(page,"put",new { name="a",text="x",more=1 }));
        var stolen = await center.OpenAsync(user.Page.Key);
        Assert.Equal("DENIED",Refused(() => center.AttendWiring(box,stolen.Generation,stolen.Token,_ => { })).Code);
        Assert.Equal("own",await AskBox(center,user));
        // T-43. Its own interface needs no wiring, and the worker answers that too.
        center.ReadyWiring(page.Page);
        Assert.Equal("own",await Ask(center,page,"list",Box));
        Assert.Equal(0,page.Count);

        // An answer that is not what the manifest says fails that call. The process is fine.
        Assert.Equal("PROVIDER_FAILED",await AskBox(center,user,"wrong"));
        Assert.Equal("PROVIDER_FAILED",await AskBox(center,user,"large"));
        Assert.Equal("PROVIDER_FAILED",await AskBox(center,user,"huge"));
        Assert.Equal("own",await AskBox(center,user));
        Assert.Equal(1,Starts(box));

        // What it was told: the interface or none, the operation and the input.
        var requests = Log(box,"requests");
        Assert.Equal("/put {\"name\":\"a\",\"text\":\"own\"}",requests[0]);
        Assert.Equal(Box + "/list {}",requests[1]);
        var told = string.Join("\n",requests);
        Assert.DoesNotContain("tasks",told);
        Assert.DoesNotContain(Fp(author),told);

        // The page goes away with a request of its own still open.
        center.LeaveWiring(page.Page);
        Assert.Equal("DENIED",await Own(page,"facts"));
        await Close(host);
    }

    // R-36, R-39. Both ways the same bytes are counted, so what a page could store it can also read again.
    [Fact]
    public async Task A89_WhatFitsInARequestFitsInTheAnswer()
    {
        using var shelf = NewShelf();
        var host = await Host(shelf);
        var center = host.Center;
        var (box,user) = await Pair(center,Ship(shelf));
        // Three bytes a character, four for the last one, and what JSON has to escape.
        var text = string.Concat(Enumerable.Repeat("把这周的提交　整理成周报🚀",1630)) + "\"\\\n\u0001<&>";
        var input = "{\"name\":\"a\",\"text\":\"" + text.Replace("\\","\\\\").Replace("\"","\\\"").Replace("\n","\\n").Replace("\u0001","\\u0001") + "\"}";
        Assert.InRange(Encoding.UTF8.GetByteCount(input),64 * 1024 - 1000,64 * 1024);
        Assert.Equal("ok",await AskBox(center,user,"put",JsonDocument.Parse(input).RootElement));
        Assert.Equal(text,await AskBox(center,user));

        // Half of a character cannot be written as UTF-8. It is refused before the worker hears of it.
        var waited = Stopwatch.StartNew();
        Assert.Equal("BAD_INPUT",await AskBox(center,user,"put",JsonDocument.Parse("""{"name":"b","text":"\ud83d"}""").RootElement));
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Single(Log(box,"requests"),r => r.Contains("/put ",StringComparison.Ordinal));
        await Close(host);
    }

    // R-39. Whatever a program writes, only the call it concerns fails. More than a line may hold ends the program.
    [Fact]
    public async Task A89_LinesThatAreNoAnswersFailOnlyTheirOwnCall()
    {
        using var shelf = NewShelf();
        var host = await Host(shelf);
        var center = host.Center;
        var (box,user) = await Pair(center,Ship(shelf,"1.0.0",SampleProgram("odd")));
        var waited = Stopwatch.StartNew();
        foreach (var (operation,said) in new[] { ("list","odd"),("large","PROVIDER_FAILED"),("wrong","PROVIDER_FAILED"),("list","odd") })
            Assert.Equal(said,await AskBox(center,user,operation));
        Assert.Equal(1,Starts(box));
        Assert.Equal("PROVIDER_FAILED",await AskBox(center,user,"huge"));
        Assert.Equal("odd",await AskBox(center,user));
        Assert.Equal(2,Starts(box));
        // None of them waited for a time limit.
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20));
        await Close(host);
    }

    [Fact]
    public async Task A90_WhileStorageIsPausedItOnlyReads()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var disk = new FakeVolume();
        await using var health = new StorageHealth(home,disk);
        var host = await Host(shelf,health:health);
        var center = host.Center;
        var (box,user) = await Pair(center,package);
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="a",text="早先的" }));
        health.Report(new DiskFull(),"applications");
        Assert.True(health.Snapshot.AdmissionPaused);
        Assert.Equal("STORAGE_PAUSED",await AskBox(center,user,"put",new { name="b",text="新的" }));
        Assert.Equal("早先的",await AskBox(center,user));
        Assert.Contains("files/a.note",(await Unpack(center,box)).Keys);
        Assert.False((await health.RecheckAsync()).AdmissionPaused);
        await center.ResumeAsync();
        // Nothing is made up for afterwards.
        Assert.Equal("早先的",await AskBox(center,user));
        Assert.Single(Log(box,"requests"),r => r.Contains("/put ",StringComparison.Ordinal));
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="b",text="新的" }));
        await Close(host);
    }

    // R-36, R-38, R-40. The time limit counts from the moment the call is accepted, and a late answer finds nobody.
    [Fact]
    public async Task R40_ACallThatTakesTooLongEndsAndItsLateAnswerIsDropped()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home,runtime,shelf) { WorkerLimits=Quick,WiringLimit=TimeSpan.FromSeconds(3) };
        await center.StartAsync();
        var (box,user) = await Pair(center,package);
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="a",text="一样" }));
        var held = await Hang(center,box,user,"b");
        Assert.Equal("PROVIDER_FAILED",await held.WaitAsync(Soon));
        Go(box,"b");
        Assert.Equal("一样",await AskBox(center,user));
        Assert.Equal((1,"running"),(Starts(box),Now(center,box).State));
        await Close((runtime,center));
    }

    // R-43. A failed mid-archive read never writes a valid ZIP central directory, and an unreadable private folder
    // fails before open() starts the stream.
    [Fact]
    public async Task A85_ExportMidFailureNeverWritesValidZipAndChecksDirBeforeOpening()
    {
        if (OperatingSystem.IsWindows()) return;
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var host = await Host(shelf);
        var center = host.Center;
        var (box,user) = await Pair(center,package);
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="a",text="小文件" }));
        var closed = Path.Combine(Private(box),"zzz-closed.bin");
        File.WriteAllText(closed,"secret");
        File.SetUnixFileMode(closed,UnixFileMode.None);
        try
        {
            using var bytes = new MemoryStream();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => center.ExportFilesAsync(box,() => bytes));
            bytes.Position = 0;
            // Incomplete archive: no EOCD was written, so nothing can mistake it for a whole archive.
            Assert.Throws<InvalidDataException>(() => new ZipArchive(bytes,ZipArchiveMode.Read));
        }
        finally
        {
            File.SetUnixFileMode(closed,UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(closed);
        }

        // Unreadable private directory fails before open() is invoked.
        var opened = false;
        File.SetUnixFileMode(Private(box),UnixFileMode.None);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => center.ExportFilesAsync(box,() =>
            {
                opened = true;
                return Task.FromResult<Stream>(new MemoryStream());
            }));
            Assert.False(opened);
        }
        finally
        {
            File.SetUnixFileMode(Private(box),UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        await Close(host);
    }

    // R-40, R-43. Clicking Retry while an export is in progress waits for the export to finish, then tries once.
    [Fact]
    public async Task A82_RetryDuringConcurrentExportWaitsAndActuallyTriesOnce()
    {
        using var shelf = NewShelf();
        var flaky = Ship(shelf,"1.0.0",SampleProgram("flaky"));
        var host = await Host(shelf);
        var center = host.Center;
        var (box,user) = await Pair(center,flaky);
        Assert.Equal("PROVIDER_STOPPED",await AskBox(center,user));
        Assert.Equal((3,("held","exited")),(Starts(box),Now(center,box)));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bytes = new MemoryStream();
        var export = center.ExportFilesAsync(box,async () =>
        {
            entered.TrySetResult();
            await release.Task;
            return bytes;
        });
        await entered.Task.WaitAsync(Soon);

        File.WriteAllText(Path.Combine(Private(box),"ok"),"");
        var retry = center.RetryWorkerAsync(box);
        await Task.Delay(150);
        // Still waiting for export to finish: never silently skipped as a no-op.
        Assert.False(retry.IsCompleted);
        Assert.Equal(3,Starts(box));

        release.TrySetResult();
        await export.WaitAsync(Soon);
        var view = await retry.WaitAsync(Soon);
        Assert.Equal("running",view.State);
        Assert.Equal(4,Starts(box));
        await Close(host);
    }

    // R-39. Returning a raw JsonElement with a lone surrogate fails only that call (never corrupts to U+FFFD or kills
    // the worker), while valid surrogate pairs still round-trip on the same worker.
    [Fact]
    public async Task A89_WorkerAnswerWithLoneSurrogateFailsOnlyThatCallAndKeepsWorkerAlive()
    {
        using var shelf = NewShelf();
        var package = Ship(shelf);
        var host = await Host(shelf);
        var center = host.Center;
        var (box,user) = await Pair(center,package);
        Assert.Equal("PROVIDER_FAILED",await AskBox(center,user,"surrogate"));
        Assert.Equal(1,Starts(box));
        Assert.Equal("ok",await AskBox(center,user,"put",new { name="e",text="🚀" }));
        Assert.Equal("🚀",await AskBox(center,user));
        Assert.Equal(1,Starts(box));
        await Close(host);
    }
}
