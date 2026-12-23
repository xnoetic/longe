using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Xunit;

namespace Longe.Host.Tests;

// Direct integration, no stubbed verifier, plugin implementation, or effect disposer.
public sealed partial class CenterScenarios : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-center-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa author = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public CenterScenarios()
    {
        DevelopmentProfile.InitializeHost(home);
        File.WriteAllBytes(Path.Combine(home,VerifiedPackage.TrustFile),author.ExportSubjectPublicKeyInfo());
        // R-22. These scenarios install packages signed by the profile's development key, so the owner
        // has opened developer mode in an earlier session. Scenarios about the switch itself reset it.
        DevelopmentProfile.Store(home,DeveloperModeRecord.File,new DeveloperModeRecord(true,[]));
    }

    // R-14. The former api/data pairs as contract ranges; any other pair has no supported contract.
    internal static string Range(int api, int data) => (api,data) switch
    {
        (1,1) => ">=1.0.0 <2.0.0",
        (2,2) => ">=2.0.0 <3.0.0",
        _ => ">=3.0.0 <4.0.0"
    };

    public void Dispose()
    {
        author.Dispose();
        if (Directory.Exists(home)) Directory.Delete(home,true);
    }

    private SignedBundle Make(string id, string version = "1.0.0", string[]? scopes = null, int api = 1,
        string? html = null, ECDsa? other = null, bool extra = false, int data = 1, string? contract = null,
        Dependency[]? dependencies = null, string[]? experimental = null, string? package = null)
    {
        var app = new ApplicationManifest(package ?? "test." + id,id,version,"bundle",id + ".html",contract ?? Range(api,data),
            scopes ?? ["data.read","data.write"],dependencies,experimental);
        var json = JsonSerializer.Serialize(app,DevelopmentProfile.Json);
        var files = new Dictionary<string,byte[]>
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(json),
            [app.Entry] = Encoding.UTF8.GetBytes(html ?? "<!doctype html><html><body>" + id + "</body></html>")
        };
        if (extra) files.Add("hidden.dll", [1,2,3]);
        var bytes = PluginArtifactArchive.Encode(LocalContentSnapshot.FromFiles(files));
        var signature = (other ?? author).SignData(bytes,HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new SignedBundle(json,Convert.ToBase64String(signature),Archive:Convert.ToBase64String(bytes));
    }

    private static Decision Choose(ApplicationCenter center, SignedBundle package)
    {
        var view = center.Inspect(package);
        var chosen = new Decision(view.Key,new Command(Guid.NewGuid().ToString("N"),view.Action,
            view.Revision,view.Generation,view.Digest),package,view.Seal);
        return Report(center,chosen);
    }

    // Transport-level peer. Actual script execution is verified in tests/browser/entry.test.mjs.
    private static Decision Report(ApplicationCenter center, Decision input)
    {
        if (input.Change.Digest == null) return input;
        var trial = center.PrepareTrial(input);
        return input with { Trial=new TrialResult(trial.Stamp,true) };
    }

    private static Decision Request(ApplicationCenter center, string key, string action)
    {
        var state = Assert.Single(center.State().Applications,x => x.Key == key).Installation;
        var choice = Assert.Single(state.Actions,x => x.Action == action && x.Allowed);
        return Report(center,new Decision(key,new Command(Guid.NewGuid().ToString("N"),action,
            state.Revision!.Value,state.Generation!.Value,choice.Digest)));
    }

    [Fact]
    public async Task A33_FibersAndListenersHaveExactlyOneLifetimeEach()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home,runtime);
        await center.StartAsync();
        var empty = center.State();
        Assert.True(empty.Runtime.Ready);
        Assert.Contains("ILifecycleSupervisor",empty.Runtime.Services);
        Assert.Empty(empty.Applications);
        var a = Choose(center,Make("a"));
        var b = Choose(center,Make("b"));
        Assert.Empty(center.State().Runtime.Applications);
        var receipt = await center.ApplyAsync(a);
        Assert.Equal("applied",receipt.Phase);
        Assert.Equal(receipt,await center.ApplyAsync(a));
        await center.ApplyAsync(b);
        var state = center.State().Runtime;
        Assert.Equal(empty.Runtime.Active+2,state.Active);
        Assert.Equal(2,state.Applications.Count);
        var first = Assert.Single(state.Applications,x => x.Key == a.Key);
        var second = Assert.Single(state.Applications,x => x.Key == b.Key);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(state.Revision,center.State().Runtime.Revision);
            Assert.Equal(1,await runtime.ListenersAsync(a.Key));
            Assert.Equal(1,await runtime.ListenersAsync(b.Key));
        }

        await center.ApplyAsync(Request(center,a.Key,"disable"));
        Assert.Null(runtime.Lookup(a.Key));
        Assert.Equal(0,await runtime.ListenersAsync(a.Key));
        Assert.Equal(second,Assert.Single(center.State().Runtime.Applications));
        Assert.Equal(1,await runtime.ListenersAsync(b.Key));
        await center.ApplyAsync(Request(center,a.Key,"enable"));
        Assert.Equal(1,await runtime.ListenersAsync(a.Key));
        Assert.NotEqual(first.Fiber,runtime.Lookup(a.Key)!.Info.Fiber);
        Assert.Equal(second,runtime.Lookup(b.Key)!.Info);
        await center.ApplyAsync(Request(center,a.Key,"uninstall"));
        Assert.Equal(0,await runtime.ListenersAsync(a.Key));
        Assert.Equal(second,Assert.Single(center.State().Runtime.Applications));
    }

    // S-3, A-32, A-36. App access and owner export have different lifetimes.
    [Fact]
    public async Task A36_DeclaredCapabilitiesAreIndependentOfTheLiveProvider()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home,runtime);
        await center.StartAsync();
        var install = Choose(center,Make("notes"));
        await center.ApplyAsync(install);
        var key = install.Key;
        AppSummary Summary() => Assert.Single(center.State().Applications);
        var opened = await center.OpenAsync(key);
        var save = new AppCall(key,opened.Generation,opened.Token,"data.write",
            new DraftEdit("第一章",0,opened.Generation));
        await center.CallAsync(save);
        var live = Summary();
        Assert.Equal(new[] { "data.read","data.write" },live.Capabilities);
        Assert.Equal(live.Capabilities,live.AvailableCapabilities);
        await center.ApplyAsync(Request(center,key,"disable"));
        var disabled = Summary();
        Assert.False(disabled.Running);
        Assert.Equal(live.Capabilities,disabled.Capabilities);
        Assert.Empty(disabled.AvailableCapabilities);
        Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.CallAsync(save))).Code);
        Assert.Equal("第一章",center.Export(key).Text);
        await center.ApplyAsync(Request(center,key,"uninstall"));
        var removed = Summary();
        Assert.Empty(removed.Capabilities);
        Assert.Empty(removed.AvailableCapabilities);
        Assert.Null(removed.Installation.Digest);
        Assert.Equal("第一章",center.Export(key).Text);
        Assert.Equal(removed.Installation.ReceiptCount,Summary().Installation.ReceiptCount);

        await center.ApplyAsync(Choose(center,Make("notes","1.1.0",scopes:["data.read"])));
        var again = Summary();
        Assert.Equal(new[] { "data.read" },again.AvailableCapabilities);
        var reader = await center.OpenAsync(key);
        Assert.Equal("第一章",(await center.CallAsync(new AppCall(key,reader.Generation,reader.Token,"data.read"))).Text);
        var denied = new AppCall(key,reader.Generation,reader.Token,"data.write",
            new DraftEdit("第二章",1,reader.Generation));
        Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.CallAsync(denied))).Code);
        await center.ApplyAsync(Choose(center,Make("notes","1.2.0",scopes:[])));
        var noScopes = Summary();
        Assert.True(noScopes.Running);
        Assert.NotNull(noScopes.Installation.Digest);
        Assert.Empty(noScopes.Capabilities);
        Assert.Empty(noScopes.AvailableCapabilities);
        Assert.Equal("第一章",center.Export(key).Text);
    }

    [Fact]
    public async Task A35A36_AuthorityNeverFollowsTheEpochAlone()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home,runtime);
        await center.StartAsync();
        var a = Choose(center,Make("alpha"));
        var b = Choose(center,Make("beta",scopes:["data.read"]));
        await center.ApplyAsync(a);
        await center.ApplyAsync(b);
        var alice = await center.OpenAsync(a.Key);
        var bob = await center.OpenAsync(b.Key);
        Assert.Equal(alice.Generation,bob.Generation);
        Assert.NotEqual(alice.Token,bob.Token);
        var save = new AppCall(a.Key,alice.Generation,alice.Token,"data.write",new DraftEdit("第一章",0,alice.Generation));
        Assert.Equal(1L,(await center.CallAsync(save)).Revision);
        var read = save with { Operation="data.read",Edit=null };
        Assert.Equal("第一章",(await center.CallAsync(read)).Text);
        Assert.Equal("",(await center.CallAsync(read with { Key=b.Key,Token=bob.Token })).Text);
        foreach (var wrong in new[] {
            read with { Key=b.Key }, read with { Token=bob.Token }, read with { Generation=2 },
            save with { Key=b.Key,Token=bob.Token }, read with { Operation="host.install" }
        })
            Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.CallAsync(wrong))).Code);
        await center.ApplyAsync(Request(center,a.Key,"uninstall"));
        Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.CallAsync(read))).Code);
        Assert.Equal("第一章",center.Export(a.Key).Text);
        await center.ApplyAsync(Choose(center,a.Package!));
        var again = await center.OpenAsync(a.Key);
        Assert.Equal(alice.Generation+1,again.Generation);
        Assert.NotEqual(alice.Token,again.Token);
        var forged = read with { Generation=again.Generation };
        Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.CallAsync(forged))).Code);
        Assert.Equal("第一章",(await center.CallAsync(forged with { Token=again.Token })).Text);
        Assert.Equal(bob.Token,(await center.OpenAsync(b.Key)).Token);
    }

    [Fact]
    public async Task A37_AdmissionAndConfirmationAreIndependentOfTheFileName()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home,runtime);
        await center.StartAsync();
        using var impostor = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var a = Make("first");
        var b = Make("second");
        foreach (var (file,code) in new[] {
            (Make("first",other:impostor),"BAD_SIGNATURE"),
            (Make("first",api:2),"INCOMPATIBLE"),
            (Make("first",scopes:["data.read","data.read"]),"UNSUPPORTED_PERMISSION"),
            (Make("first",scopes:["host.admin"]),"UNSUPPORTED_PERMISSION"),
            (Make("first",extra:true),"BAD_PACKAGE"),
            (a with { Manifest=b.Manifest },"BAD_PACKAGE"),
            (a with { Runtime="unwanted" },"BAD_PACKAGE")
        }) Assert.Equal(code,Assert.Throws<HostError>(() => center.Inspect(file)).Code);

        var original = Choose(center,a);
        foreach (var attempt in new[] {
            original with { Package=b }, original with { Seal=null },
            original with { Change=original.Change with { Action="upgrade" } }
        })
            Assert.Equal("STALE",(await Assert.ThrowsAsync<HostError>(() => center.ApplyAsync(attempt))).Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(home,"applications")));
        Assert.Empty(center.State().Runtime.Applications);
        await center.ApplyAsync(original);
        Assert.Equal("VERSION_CONFLICT",Assert.Throws<HostError>(() => center.Inspect(a)).Code);
        var first = await center.OpenAsync(original.Key);
        var bad = Choose(center,Make("first","1.1.0",html:"<title>invalid entry</title>"));
        Assert.Equal("NOT_READY",(await center.ApplyAsync(bad)).Code);
        Assert.Equal(first.Token,(await center.OpenAsync(original.Key)).Token);
        Assert.Equal(1,await runtime.ListenersAsync(original.Key));
    }

    [Fact]
    public async Task A12_ReadinessIsForTheExactRequestAndOriginalDataOnly()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home,runtime);
        await center.StartAsync();
        var original = Choose(center,Make("trial"));
        foreach (var invalid in new[] {
            original with { Trial=null },
            original with { Change=original.Change with { RequestId=Guid.NewGuid().ToString("N") } },
            original with { Trial=new TrialResult(new string('0',64),true) }
        })
            Assert.Equal("STALE",(await Assert.ThrowsAsync<HostError>(() => center.ApplyAsync(invalid))).Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(home,"applications")));
        await center.ApplyAsync(original);
        var older = await center.OpenAsync(original.Key);
        var update = Choose(center,Make("trial","1.1.0"));
        var edit = new AppCall(older.Key,older.Generation,older.Token,"data.write",new DraftEdit("第一章",0,1));
        await center.CallAsync(edit);
        Assert.Equal("STALE",(await Assert.ThrowsAsync<HostError>(() => center.ApplyAsync(update))).Code);
        Assert.Equal("第一章",center.Export(original.Key).Text);
        var restricted = Choose(center,Make("trial","1.2.0",scopes:[]));
        var page = center.PrepareTrial(restricted with { Trial=null });
        Assert.Null(page.Text);
        var failed = restricted with { Trial=new TrialResult(page.Stamp,false) };
        var receipt = await center.ApplyAsync(failed);
        Assert.Equal("NOT_READY",receipt.Code);
        Assert.Equal(receipt,await center.ApplyAsync(failed));
        Assert.Equal(older.Token,(await center.OpenAsync(original.Key)).Token);
        Assert.Equal(1,await runtime.ListenersAsync(original.Key));
    }

    [Fact]
    public async Task A13_AnOtherwiseValidButUnacceptedRecoveryCopyIsNeverOffered()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        string path;
        await using (var center = new ApplicationCenter(home,runtime))
        {
            await center.StartAsync();
            var a = Choose(center,Make("first"));
            await center.ApplyAsync(a);
            path = Path.Combine(home,"applications",a.Key);
        }
        var record = DevelopmentProfile.Load<Registry>(path,DevelopmentProfile.Registry,4194304);
        DevelopmentProfile.Store(path,DevelopmentProfile.Registry,record with {
            Active=Make("first","1.5.0"), Recovery=Make("first","1.4.0")
        });
        await using var restarted = new ApplicationCenter(home,runtime);
        await restarted.StartAsync();
        var status = Assert.Single(restarted.State().Applications).Installation;
        Assert.Equal("repair",status.State);
        Assert.DoesNotContain(status.Actions,a => a.Action == "restore" && a.Allowed);
        Assert.Empty(restarted.State().Runtime.Applications);
    }

    // A-38-4, R-10. A first install that never arrived has no journal. Its void is kept by this
    // process, checked under the lock that creates journals, so it can never create one later.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A38_VoidedFirstInstallCannotCreateTheApplicationLater(bool lateFirst)
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home,runtime);
        await center.StartAsync();
        var package = Make("a");
        var lost = Choose(center,package);
        Assert.Equal("NO_APP",Assert.Throws<HostError>(() => center.Find(lost.Key,lost.Change.RequestId)).Code);

        var voided = await center.VoidAsync(new VoidRequest(lost.Key,lost.Change));
        Assert.Equal(("voided","VOIDED","install"),(voided.Phase,voided.Code,voided.Action));
        Assert.Equal(voided,await center.VoidAsync(new VoidRequest(lost.Key,lost.Change)));
        Assert.Equal(voided,center.Find(lost.Key,lost.Change.RequestId));
        Assert.Equal("CONFLICT",(await Assert.ThrowsAsync<HostError>(() => center.VoidAsync(
            new VoidRequest(lost.Key,lost.Change with { Digest=new string('0',64) })))).Code);
        Assert.Empty(center.State().Applications);
        Assert.False(Directory.Exists(Path.Combine(home,"applications",lost.Key)));

        var again = Choose(center,package);
        Receipt late, confirmed;
        if (lateFirst)
        {
            late = await center.ApplyAsync(lost);
            Assert.Empty(center.State().Applications);
            confirmed = await center.ApplyAsync(again);
        }
        else
        {
            confirmed = await center.ApplyAsync(again);
            late = await center.ApplyAsync(lost);
        }
        Assert.Equal(voided,late);
        Assert.Equal("applied",confirmed.Phase);
        var app = Assert.Single(center.State().Applications);
        Assert.Equal(("active",1L,1),(app.Installation.State,app.Installation.Generation!.Value,app.Installation.ReceiptCount));
        Assert.Equal(1,await runtime.ListenersAsync(lost.Key));
    }

    // R-10. A void needs a journal or a first install at revision 0. After a restart the voided
    // install's seal and trial stamp no longer verify, so it cannot run there either.
    [Fact]
    public async Task A38_VoidedFirstInstallStaysUnrunnableAcrossRestart()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        Decision lost;
        await using (var center = new ApplicationCenter(home,runtime))
        {
            await center.StartAsync();
            lost = Choose(center,Make("a"));
            await center.VoidAsync(new VoidRequest(lost.Key,lost.Change));
            Assert.Equal("NO_APP",(await Assert.ThrowsAsync<HostError>(() => center.VoidAsync(new VoidRequest(
                lost.Key,lost.Change with { RequestId=Guid.NewGuid().ToString("N"),Action="disable",Revision=1 })))).Code);
        }
        await using var restarted = new ApplicationCenter(home,runtime);
        await restarted.StartAsync();
        Assert.Equal("STALE",(await Assert.ThrowsAsync<HostError>(() => restarted.ApplyAsync(lost))).Code);
        Assert.Empty(restarted.State().Applications);
    }
}
