using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Longe.TestSupport;

namespace Longe.Meeting.Worker.Tests;

/// <summary>
/// The boundary check of M8 (D-72 first point, D-99). The moved meeting code answers for a test application, on the
/// real Host core, a signed package and a real process. Three things have to hold: nothing of the meeting is loaded
/// in Longe's process, ending the worker leaves Longe and other applications alone, and taking the files out starts
/// nothing. How starts, stops and failures are handled in general is in tests/Longe.Host.Tests/AppWorkerScenarios.cs.
/// </summary>
public sealed class BoundaryTests : IDisposable
{
    private const string State = "dev.longe.meeting.state@1";
    private static readonly string[] Shown = ["title","startedAt","outputDir","phase","materials","agenda","items","outputs"];

    private readonly string home = Path.Combine(Path.GetTempPath(),"longe-meeting-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Dictionary<string,byte[]> program;
    private readonly HostRuntime runtime = new();
    private readonly Shelf shelf = new();

    public BoundaryTests()
    {
        DevelopmentProfile.InitializeHost(home);
        // What the build of the moved code and its thin adapter puts out. No Cordis, and nothing of Longe's Host.
        program = Directory.GetFiles(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "../../../../../src/Longe.Meeting.Worker/bin",TestBuildConfiguration.Name,"net10.0")),"*.dll")
            .ToDictionary(f => Path.GetFileName(f),File.ReadAllBytes);
        Assert.Equal(["Longe.AppWorker.dll","Longe.Core.Contracts.dll","Longe.Meeting.Contracts.dll","Longe.Meeting.Worker.dll",
            "Longe.Session.Projection.dll","Microsoft.Extensions.AI.Abstractions.dll"],program.Keys.Order(StringComparer.Ordinal));
    }

    public void Dispose()
    {
        publisher.Dispose();
        if (Directory.Exists(home)) Directory.Delete(home,recursive:true);
    }

    // What came with Longe: the meeting check, and an application that reads from it.
    private sealed class Shelf : IApplicationServices
    {
        internal List<BundledPackage> Items { get; } = [];
        public IReadOnlyList<BundledPackage> Included => Items;
        public IScopedServices Bind(ServiceBinding binding) => throw new InvalidOperationException("No application here has services.");
        public string? Export(AppOwner owner) => null;
    }

    private SignedBundle Ship(ApplicationManifest app, byte[]? archive = null)
    {
        var manifest = JsonSerializer.Serialize(app,DevelopmentProfile.Json);
        var bytes = PluginArtifactArchive.Encode(LocalContentSnapshot.FromFiles(new Dictionary<string,byte[]>
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(manifest),
            [app.Entry] = "<!doctype html><html><body></body></html>"u8.ToArray()
        }));
        var signature = publisher.SignData(bytes,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var bundle = new SignedBundle(manifest,Convert.ToBase64String(signature),Archive:Convert.ToBase64String(bytes));
        shelf.Items.Add(new BundledPackage(publisher.ExportSubjectPublicKeyInfo(),"Longe",bundle,Program:archive));
        return bundle;
    }

    // Both installed and wired. Nobody has opened a page of the meeting check.
    private async Task<(ApplicationCenter Center,string Meeting,string Reader)> Open()
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes,ZipArchiveMode.Create,leaveOpen:true))
            foreach (var (name,content) in program)
            {
                using var target = zip.CreateEntry(name).Open();
                target.Write(content);
            }
        var archive = bytes.ToArray();
        var meeting = Ship(new ApplicationManifest("dev.longe.meeting.check","会议边界验证","1.0.0","bundle","meeting.html",">=1.0.0 <2.0.0",
            ["data.read"],Provides:[new(State,[new("read","read",[],Shown)])],
            Worker:new("Longe.Meeting.Worker.dll",Convert.ToHexStringLower(SHA256.HashData(archive)),
                [new("record","write",["type","data"],["count"])])),archive);
        var reader = Ship(new ApplicationManifest("dev.longe.meeting.reader","会议读者","1.0.0","bundle","reader.html",">=1.0.0 <2.0.0",
            ["data.read","data.write"],Consumes:[new(State,["read"],"one")]));
        await runtime.StartAsync();
        var center = new ApplicationCenter(home,runtime,shelf);
        await center.StartAsync();
        var keys = new List<string>();
        foreach (var package in new[] { meeting,reader })
        {
            var view = center.Inspect(package);
            var choice = new Decision(view.Key,new Command(Guid.NewGuid().ToString("N"),view.Action,view.Revision,view.Generation,view.Digest),package,view.Seal);
            Assert.Equal("applied",(await center.ApplyAsync(choice with { Trial=new TrialResult(center.PrepareTrial(choice).Stamp,true) })).Phase);
            keys.Add(view.Key);
        }
        center.ConfirmWiring(new WiringChange(keys[1],keys[0],State,Installed(center,keys[1]).Revision!.Value,Installed(center,keys[0]).Revision!.Value));
        return (center,keys[0],keys[1]);
    }

    private static HostState Installed(ApplicationCenter center, string key) =>
        Assert.Single(center.State().Applications,a => a.Key == key).Installation;

    private static async Task Do(ApplicationCenter center, string key, string action)
    {
        var now = Installed(center,key);
        var choice = Assert.Single(now.Actions,a => a.Action == action && a.Allowed);
        var receipt = await center.ApplyAsync(new Decision(key,new Command(Guid.NewGuid().ToString("N"),action,now.Revision!.Value,now.Generation!.Value,choice.Digest)));
        Assert.Equal("applied",receipt.Phase);
    }

    private static async Task<WiringPage> Visit(ApplicationCenter center, string key)
    {
        var opened = await center.OpenAsync(key);
        return center.AttendWiring(key,opened.Generation,opened.Token,_ => Assert.Fail("Its page was asked."));
    }

    private static Task<JsonElement> Read(ApplicationCenter center, WiringPage reader) =>
        center.CallWiringAsync(reader,State,"read",JsonSerializer.SerializeToElement(new { }),null);

    private static Task<JsonElement> Record(ApplicationCenter center, WiringPage meeting, string type, object data) =>
        center.CallWorkerAsync(meeting,"record",JsonSerializer.SerializeToElement(new { type,data }));

    // An agenda with two items, agreed to. One is voted on and passed, the other stays open.
    private static async Task Meet(ApplicationCenter center, WiringPage meeting)
    {
        await Record(center,meeting,"meeting/agenda",new { revision=1,title="评审会",outputDir="meetings/review",
            materials=new[] { new { @ref="docs/plan.md",title="方案" } },
            items=new[] { new { id="i1",title="目标",source="§1" },new { id="i2",title="排期",source="§2" } } });
        await Record(center,meeting,"meeting/vote",new { target="agenda",round=1,motion="按此议程进行",stance="agree",text=(string?)null,callId="c1" });
        await Record(center,meeting,"meeting/vote",new { target="i1",round=1,motion="按方案做",stance="agree",text="没有意见",callId="c2" });
        var last = await Record(center,meeting,"meeting/resolution",new { itemId="i1",outcome="passed",note=(string?)null });
        Assert.Equal(4,last.GetProperty("count").GetInt32());
    }

    private static void Met(JsonElement view)
    {
        Assert.Equal(Shown,view.EnumerateObject().Select(p => p.Name));
        Assert.Equal("评审会",view.GetProperty("title").GetString());
        Assert.Equal("deliberating",view.GetProperty("phase").GetString());
        Assert.True(view.GetProperty("agenda").GetProperty("approved").GetBoolean());
        var items = view.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(["passed","pending"],items.Select(i => i.GetProperty("status").GetString()));
        Assert.Equal("没有意见",Assert.Single(items[0].GetProperty("rounds").EnumerateArray()).GetProperty("text").GetString());
        Assert.Equal("passed",items[0].GetProperty("resolution").GetProperty("outcome").GetString());
    }

    // What the system says is running below this process, not what the Host says.
    private static int[] Children()
    {
        using var list = Process.Start(new ProcessStartInfo("ps") { ArgumentList={ "-A","-o","pid=,ppid=" },RedirectStandardOutput=true })!;
        var rows = list.StandardOutput.ReadToEnd();
        list.WaitForExit();
        return rows.Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(r => r.Split(' ',StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray())
            .Where(r => r[1] == Environment.ProcessId && r[0] != list.Id).Select(r => r[0]).ToArray();
    }

    private static async Task Gone()
    {
        for (var waited = Stopwatch.StartNew(); Children().Length > 0; await Task.Delay(20))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20),"The worker is still there.");
    }

    // The process being gone and Longe having handled its exit are two moments. A call between them belongs to the
    // old process and fails with it, so a test about the next process has to wait for the second.
    private static async Task Idle(ApplicationCenter center, string key)
    {
        for (var waited = Stopwatch.StartNew(); View()?.State != "idle"; await Task.Delay(20))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20),$"The worker is still {View()?.State}.");
        WorkerView? View() => Assert.Single(center.State().Applications,a => a.Key == key).Worker;
    }

    [Fact]
    public async Task A80_A88_The_meeting_answers_from_a_process_of_its_own_and_none_of_it_is_loaded_here()
    {
        var (center,meeting,reader) = await Open();
        await using var close = center;
        Assert.Empty(Children());

        // Its page is closed. A meeting nothing was said about yet, as the moved code describes it.
        var user = await Visit(center,reader);
        var empty = await Read(center,user);
        Assert.Equal(("","studying"),(empty.GetProperty("title").GetString(),empty.GetProperty("phase").GetString()));
        var worker = Assert.Single(Children());

        await Meet(center,await Visit(center,meeting));
        Met(await Read(center,user));
        // The moved code does not know this one, and nothing is written down.
        Assert.Equal("PROVIDER_FAILED",(await Assert.ThrowsAsync<HostError>(async () =>
            await Record(center,await Visit(center,meeting),"meeting/lunch",new { }))).Code);
        Met(await Read(center,user));
        // A-89. Writing is for its own page. Nobody can be wired to it.
        Assert.Equal("INTERFACE_NOT_DECLARED",(await Assert.ThrowsAsync<HostError>(() =>
            center.CallWiringAsync(user,State,"record",JsonSerializer.SerializeToElement(new { type="",data="" }),null))).Code);
        Assert.Equal([worker],Children());

        // A-88. Loaded in any context of this process, and not only what a project refers to.
        var loaded = AssemblyLoadContext.All.SelectMany(c => c.Assemblies).Select(a => a.GetName().Name).ToHashSet();
        Assert.Contains("Longe.Core",loaded);
        Assert.DoesNotContain(program.Keys,name => loaded.Contains(Path.GetFileNameWithoutExtension(name)));
    }

    [Fact]
    public async Task A81_Ending_the_worker_leaves_Longe_and_other_applications_alone()
    {
        var (center,meeting,reader) = await Open();
        await using var close = center;
        var user = await Visit(center,reader);
        await Meet(center,await Visit(center,meeting));
        var worker = Assert.Single(Children());
        using (var process = Process.GetProcessById(worker)) process.Kill();
        await Gone();
        await Idle(center,meeting);

        var opened = await center.OpenAsync(reader);
        await center.CallAsync(new AppCall(reader,opened.Generation,opened.Token,"data.write",new DraftEdit("照常",0,opened.Generation)));
        Assert.Equal("照常",center.Export(reader).Text);
        Assert.Equal(["active","active"],new[] { meeting,reader }.Select(k => Installed(center,k).State));
        // Asked again, another process finds the meeting where the first one left it.
        Met(await Read(center,user));
        Assert.NotEqual(worker,Assert.Single(Children()));

        // Longe does not close before it is gone.
        await center.DisposeAsync();
        Assert.Empty(Children());
    }

    [Fact]
    public async Task A85_Taking_the_files_out_starts_nothing()
    {
        var (center,meeting,_) = await Open();
        await using var close = center;
        await Meet(center,await Visit(center,meeting));
        var kept = File.ReadAllBytes(Path.Combine(home,"applications",meeting,"private","meeting.json"));
        foreach (var action in new[] { "disable","uninstall" })
        {
            await Do(center,meeting,action);
            await Gone();
            using var bytes = new MemoryStream();
            await center.ExportFilesAsync(meeting,() => bytes);
            Assert.Empty(Children());
            using var zip = new ZipArchive(new MemoryStream(bytes.ToArray()));
            var entry = Assert.Single(zip.Entries);
            Assert.Equal("files/meeting.json",entry.FullName);
            using var content = new MemoryStream();
            using (var source = entry.Open()) source.CopyTo(content);
            Assert.Equal(kept,content.ToArray());
        }
    }
}
