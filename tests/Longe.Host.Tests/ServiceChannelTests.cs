using System.Text.Json;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

public sealed partial class CenterScenarios
{
    private sealed class ExampleProvider : IApplicationServices
    {
        public IReadOnlyList<BundledPackage> Included { get; init; } = [];
        public List<ExampleScope> Instances { get; } = [];
        public IScopedServices Bind(ServiceBinding binding)
        {
            var scoped = new ExampleScope(binding);
            Instances.Add(scoped);
            return scoped;
        }
        public string? Export(AppOwner owner) => owner.Identity;
    }

    private sealed class ExampleScope(ServiceBinding binding) : IScopedServices
    {
        internal ServiceBinding Binding => binding;
        internal bool Closed { get; private set; }
        internal int Calls { get; private set; }
        internal TaskCompletionSource<object> Model { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<object> ConsolidateMemoryAsync(JsonElement input, CancellationToken token)
        {
            Started.TrySetResult();
            return Model.Task.WaitAsync(token);
        }
        public object Invoke(string operation, JsonElement input, bool trusted)
        {
            Assert.False(Closed);
            Calls++;
            return binding.Owner.Identity;
        }
        public ValueTask DisposeAsync()
        {
            Closed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static ServiceRequest Message(OpenedApplication page, string name = "list") =>
        new(page.Key,page.Generation,page.Token,name,JsonSerializer.SerializeToElement(new {}));

    // Memory R-7 / #284. A model wait must leave the same slot callable.
    [Fact]
    public async Task Consolidation_ReleasesHostLeaseButRetainsCapabilityAndCancellation()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var provider = new ExampleProvider();
        await using var center = new ApplicationCenter(home, runtime, provider);
        await center.StartAsync();
        var desk = Choose(center, Make("desk", api: 2, data: 2, scopes: ["sessions@1", "agent@1"]));
        var listOnly = Choose(center, Make("readonly", api: 2, data: 2, scopes: ["sessions@1"]));
        await center.ApplyAsync(desk);
        await center.ApplyAsync(listOnly);
        var page = await center.OpenAsync(desk.Key);
        var other = await center.OpenAsync(listOnly.Key);
        var input = JsonSerializer.SerializeToElement(new { action = "consolidate" });
        var request = Message(page, "memoryMaintain") with { Input = input };
        await Assert.ThrowsAsync<HostError>(() => center.InvokeAsync(request with { Token = other.Token }));
        await Assert.ThrowsAsync<HostError>(() => center.InvokeAsync(Message(other, "memoryMaintain") with { Input = input }));
        await Assert.ThrowsAsync<HostError>(() => center.DecideAsync(request));
        await center.InvokeAsync(Message(page));
        var scope = Assert.Single(provider.Instances);
        using var cancel = new CancellationTokenSource();
        var pending = center.InvokeAsync(request, cancel.Token);
        try
        {
            await scope.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await center.InvokeAsync(Message(page, "snapshot")).WaitAsync(TimeSpan.FromSeconds(3));
            await scope.Binding.AtBoundary(() => { }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(pending.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally { scope.Model.TrySetResult("synthetic"); }
    }

    [Fact]
    public async Task T01_T06_T19_ServicesRequireTheirLiveChannelAndDeclaredVersion()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var provider = new ExampleProvider();
        await using var center = new ApplicationCenter(home,runtime,provider);
        await center.StartAsync();
        var a = Choose(center,Make("desk",api:2,data:2,scopes:["sessions@1","agent@1"]));
        var b = Choose(center,Make("library",api:2,data:2,scopes:["sessions@1"]));
        Assert.Empty(provider.Instances); // includes both admission trials
        Assert.Empty(center.State().Applications);
        await center.ApplyAsync(a);
        await center.ApplyAsync(b);
        var first = Message(await center.OpenAsync(a.Key));
        var second = Message(await center.OpenAsync(b.Key));
        Assert.NotEqual(await center.InvokeAsync(first),await center.InvokeAsync(second));
        var scope = provider.Instances[0];
        foreach (var invalid in new[]{first with { Token=second.Token },first with { Key=b.Key },
            first with { Generation=first.Generation+1 },first with { Operation="decide" },
            first with { Operation="data.read" },second with { Operation="submit" }})
            Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.InvokeAsync(invalid))).Code);
        await Assert.ThrowsAsync<HostError>(() => center.DecideAsync(second with { Operation="editor" }));
        Assert.Equal(1,scope.Calls);
        var bad = Choose(center,Make("desk",version:"2.0.0",api:2,data:2,scopes:["sessions@1","agent@1"]));
        var failed = await center.ApplyAsync(bad with { Trial=bad.Trial! with { Ready=false } });
        Assert.Equal("failed",failed.Phase);
        Assert.False(scope.Closed);
        await center.InvokeAsync(first);
        var launches = 0;
        await scope.Binding.AtBoundary(() => launches++,CancellationToken.None);
        await center.ApplyAsync(Request(center,a.Key,"disable"));
        Assert.True(scope.Closed);
        await Assert.ThrowsAsync<HostError>(() => scope.Binding.AtBoundary(() => launches++,CancellationToken.None));
        Assert.Equal(1,launches);
        await Assert.ThrowsAsync<HostError>(() => center.InvokeAsync(first));
        await center.InvokeAsync(second);
        await center.ApplyAsync(Request(center,a.Key,"enable"));
        await Assert.ThrowsAsync<HostError>(() => center.InvokeAsync(first));
        await center.InvokeAsync(Message(await center.OpenAsync(a.Key)));
        Assert.Equal(3,provider.Instances.Count);
        Assert.Equal(2,provider.Instances[1].Calls);
        Assert.False(provider.Instances[1].Closed);
    }

    [Fact]
    public async Task T01_IncludedAuthorityDoesNotChangeProfileTrustOrStartAnApp()
    {
        var bundle = Make("example",api:2,data:2,scopes:["sessions@1"]);
        File.Delete(Path.Combine(home,VerifiedPackage.TrustFile));
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var provider = new ExampleProvider
        {
            Included = [new BundledPackage(author.ExportSubjectPublicKeyInfo(),"开发版",bundle)]
        };
        await using var center = new ApplicationCenter(home,runtime,provider);
        await center.StartAsync();
        Assert.Single(center.Catalogue());
        Assert.Empty(center.State().Applications);
        Assert.Equal("开发版",center.Inspect(bundle).Publisher);
        Assert.Throws<HostError>(() => center.Inspect(Make("unrelated")));
        var choice = Choose(center,bundle);
        await center.ApplyAsync(choice);
        var call = Message(await center.OpenAsync(choice.Key));
        var identity = await center.InvokeAsync(call);
        await center.ApplyAsync(Request(center,choice.Key,"uninstall"));
        Assert.Equal(identity,await center.ExportSessionsAsync(choice.Key));
        Assert.Empty(center.State().Runtime.Applications);
        Assert.True(Assert.Single(provider.Instances).Closed);
        Assert.False(File.Exists(Path.Combine(home,VerifiedPackage.TrustFile)));
    }

    [Fact]
    public void T19_OnlyDeclaredChannelsCanReachTheExactOperationSet()
    {
        var expected = new (bool Owner, string Service, string Methods)[]
        {
            (true, "sessions@1", "resolveReference"),
            (false, "sessions@1", "list create snapshot draft attach detach attachment erase lookup search organize organization fork reference"),
            (false, "agent@1", "submit steer void stop answer output compress reconcile skills reattach materialCard resourceState resourceWriteState noteReferences coldReviewStop attributeDeviation triageColdReview memoryList memorySave memoryDelete memoryMaintain taskBoard leadState legionState externalAgUiList liupeiJob"),
            (false, "materials@1", "files find"),
            (true, "agent@1", "review decide access coldReviewPreview coldReviewStart background stopBackground hostVerifyPreview hostVerify liupeiIrreversiblePreview liupeiIrreversibleConfirm normsCheckupPreview normsCheckupStart resourceProviders resourceContainers resourceGrant resourceRevoke resourceStatus resourceWriteProviders resourceWriteContainers resourceWriteGrant resourceWriteRevoke resourceWriteStatus resourceWriteCard resourceWriteDecide resourceWriteReconcile taskBoardAuth leadConfigure leadDispatch leadStop externalAgUiRegister externalAgUiSend externalAgUiStop legionScan legionConfirm legionVerify legionAdopt"),
            (true, "materials@1", "select grant revoke picker practice project folder worktreePreview worktreeChoice material artifact preview"),
            (true, "documents@1", "editor publication"),
            (true, "models@1", "providers provider handoff route suggest usage nod webSettings webSettingsChange"),
        };
        var count = 0;
        foreach (var (owner, service, methods) in expected)
            foreach (var method in methods.Split(' '))
            {
                Assert.Equal(service, ServiceProtocol.Required(method, owner));
                Assert.Null(ServiceProtocol.Required(method, !owner));
                count++;
            }
        Assert.Equal(count, ServiceProtocol.Operations.Count);
        foreach (var method in new[] { "Decide", "decide ", "filesystem", "extension", "shell", "agent@2" })
        {
            Assert.Null(ServiceProtocol.Required(method, false));
            Assert.Null(ServiceProtocol.Required(method, true));
        }
    }

    [Fact]
    public void T19_EnvelopeDoesNotWidenV1OrAcceptUnknownOrDuplicateServices()
    {
        foreach (var invalid in new[] {
            Make("v1",scopes:["sessions@1"]), Make("v2",api:2,data:2,scopes:["data.write"]),
            Make("v2",api:2,data:2,scopes:["sessions@1","sessions@1"]),
            Make("v2",api:2,data:2,scopes:["sessions@1","documents@1"]),
            Make("v2",api:2,data:2,scopes:["sessions@1","agent@2"]),
            Make("v2",api:2,data:2,scopes:["sessions@1","shell"]),
            Make("v2",api:2,data:2,scopes:["sessions@1"],extra:true)
        })
            Assert.Throws<HostError>(() => VerifiedPackage.Inspect(invalid,author.ExportSubjectPublicKeyInfo()));
    }
}
