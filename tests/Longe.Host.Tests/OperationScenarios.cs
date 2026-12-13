using System.Security.Cryptography;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>
/// A-27..A-32 use the real writer, signature checker, files, and operation identity.
/// A controllable replacement for the external process holds the ready event, never a sleep.
/// </summary>
public sealed class OperationScenarios : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-tests-" + Guid.NewGuid().ToString("N"));
    private static string Bundles => Path.Combine(AppContext.BaseDirectory, "packages");
    private readonly ControlledProbe probe = new();
    private readonly HostService service;

    public OperationScenarios()
    {
        DevelopmentProfile.Initialize(home, Registry.NewProfile(TestPackages.Identity), Draft.Empty(TestPackages.Identity));
        service = new HostService(home,TestPackages.From(Bundles), probe);
    }

    public void Dispose()
    {
        if (Directory.Exists(home)) Directory.Delete(home, true);
    }

    private sealed class ControlledProbe : IStartupProbe
    {
        public readonly TaskCompletionSource Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Hold { get; set; }
        public int Calls { get; private set; }

        public Task<bool> StartAsync(VerifiedPackage candidate, Draft copy)
        {
            Calls++;
            if (!Hold) return Task.FromResult(true);
            Arrived.TrySetResult();
            return Resume.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private static Command For(HostState snapshot, string kind)
    {
        var offer = Assert.Single(snapshot.Actions, a => a.Action == kind && a.Allowed);
        return new Command(Guid.NewGuid().ToString("N"), kind, snapshot.Revision!.Value,
            snapshot.Generation!.Value, offer.Digest);
    }

    private async Task<HostState> AtEight(string example)
    {
        var definitions = SemanticExamples.Spec("cases.json").GetProperty("raceCases");
        var row = definitions.EnumerateArray().Single(entry => entry.GetProperty("id").GetString() == example);
        var generation = row.GetProperty("initialGeneration").GetInt64();
        await service.StartAsync();
        await service.ApplyAsync(For(service.State(),"install"));
        service.Save(new DraftEdit("第一章", 0, 1));
        for (long i = 1; i < generation; i++)
        {
            await service.ApplyAsync(For(service.State(),"disable"));
            await service.ApplyAsync(For(service.State(),"enable"));
        }
        var original = service.State();
        Assert.Equal(8L, original.Generation);
        return original;
    }

    // A-12. Only the historical signed test fixture uses this process adapter. The application
    // manager does not ship NodeProbe, a demo key, or the synthetic upgrade.
    [Fact]
    public async Task A12_ChildExitingBeforeReadyLeavesVersionAndDraftAlone()
    {
        var failing = TestPackages.Read(Path.Combine(AppContext.BaseDirectory,"fixtures"),
            "exits-before-ready.json","2.0");
        Assert.NotNull(failing);
        var subject = new HostService(home,TestPackages.From(Bundles),new NodeProbe());
        await subject.StartAsync();
        var installed = await subject.ApplyAsync(For(subject.State(),"install"));
        Assert.Equal("applied",installed.Phase);
        var original = subject.Save(new DraftEdit("第一章",0,1));
        var offer = For(subject.State(failing),"upgrade");
        var result = await subject.ApplyAsync(offer,failing);
        Assert.Equal("failed",result.Phase);
        Assert.Equal("NOT_READY",result.Code);
        Assert.Equal("1.0",subject.State().Version);
        Assert.Equal(1,subject.State().Generation);
        Assert.Equal(original,subject.Export());
        Assert.Equal(result,subject.Find(offer.RequestId));
    }

    [Fact]
    public async Task A27_ResponseLostReplayIsDurable()
    {
        var initial = await AtEight("A-27");
        var request = For(initial,"upgrade");
        var starts = probe.Calls;
        var receipt = await service.ApplyAsync(request);
        var reopened = new HostService(home,TestPackages.From(Bundles),probe);
        Assert.Equal(receipt, reopened.Find(request.RequestId));
        Assert.Equal(receipt, await reopened.ApplyAsync(request));
        Assert.Equal(starts+1,probe.Calls);
        Assert.Equal(9L, reopened.State().Generation);
        Assert.Equal(initial.ReceiptCount+1,reopened.State().ReceiptCount);
    }

    [Fact]
    public async Task A28_SecondWindowCannotDeactivateTheNewGeneration()
    {
        var initial = await AtEight("A-28");
        var old = For(initial,"disable");
        await service.ApplyAsync(For(initial,"upgrade"));
        var error = await Assert.ThrowsAsync<HostError>(() => service.ApplyAsync(old));
        Assert.Equal("STALE",error.Code);
        Assert.Equal(("active",9L), (service.State().State,service.State().Generation!.Value));
    }

    [Fact]
    public async Task A29_DisconnectedWhileProbingOnlyQueriesAreAllowed()
    {
        var initial = await AtEight("A-29");
        var request = For(initial,"upgrade");
        var starts = probe.Calls;
        probe.Hold = true;
        var inFlight = service.ApplyAsync(request);
        try
        {
            await probe.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pending = service.Find(request.RequestId);
            Assert.Equal("PENDING", pending.Code);
            Assert.Equal(pending,await service.ApplyAsync(request));
            var busy = await Assert.ThrowsAsync<HostError>(() => service.ApplyAsync(For(initial,"disable")));
            Assert.Equal("PENDING",busy.Code);
            Assert.Equal(8L,service.State().Generation);
            Assert.Equal(initial.ReceiptCount,service.State().ReceiptCount);
            Assert.Equal(starts+1,probe.Calls);
            Assert.DoesNotContain(service.State().Actions,offer => offer.Allowed);
            Assert.Equal("PENDING", Assert.Throws<HostError>(() =>
                service.Save(new DraftEdit("未决时写入",1,8))).Code);
        }
        finally { probe.Resume.TrySetResult(true); }
        Assert.Equal("applied",(await inFlight).Phase);
        Assert.Equal(9L,service.State().Generation);
        Assert.Equal(starts+1,probe.Calls);
        Assert.Equal("第一章",service.Export().Text);
    }

    [Fact]
    public async Task A29_DivergentDraftDoesNotTurnUncertainOutcomeIntoAReceiptOnRestart()
    {
        var before = await AtEight("A-29");
        var request = For(before,"upgrade");
        probe.Hold = true;
        var attempt = service.ApplyAsync(request);
        await probe.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var registryFile = Path.Combine(home,DevelopmentProfile.Registry);
        var observed = File.ReadAllBytes(registryFile);

        // Model an inconsistent backup restored by the user at the point of interruption.
        // Without a matching snapshot, neither a retry nor a failed receipt is justified.
        var different = service.Export() with { Revision=2, Text="来自另一份备份" };
        DevelopmentProfile.Store(home,DevelopmentProfile.Draft,different);
        var recoveryProbe = new ControlledProbe();
        var restarted = new HostService(home,TestPackages.From(Bundles),recoveryProbe);
        await restarted.StartAsync();
        await restarted.StartAsync();
        var pending = restarted.Find(request.RequestId);
        Assert.Equal(("PENDING","reconciling"),(pending.Code,pending.Phase));
        Assert.Equal(pending,restarted.State().Pending);
        Assert.Equal(pending,await restarted.ApplyAsync(request));
        var busy = await Assert.ThrowsAsync<HostError>(() => restarted.ApplyAsync(For(before,"disable")));
        Assert.Equal("PENDING",busy.Code);
        Assert.DoesNotContain(restarted.State().Actions,a => a.Allowed);
        Assert.Equal(0,recoveryProbe.Calls);
        Assert.Equal(before.ReceiptCount,restarted.State().ReceiptCount);
        Assert.Equal(before.Generation,restarted.State().Generation);
        probe.Resume.SetResult(true);
        var stale = await Assert.ThrowsAsync<HostError>(() => attempt);
        Assert.Equal("STALE",stale.Code);
        Assert.Equal(different,restarted.Export());
        Assert.Equal(observed,File.ReadAllBytes(registryFile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A30_LateProbeResultAfterRestartCannotPublishAcrossGenerations(bool ready)
    {
        var before = await AtEight("A-30");
        var request = For(before,"upgrade");
        probe.Hold = true;
        var inFlight = service.ApplyAsync(request);
        await probe.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Recreate a process at the last persisted intent. The old process is represented only by its delayed callback.
        // Production holds the outer process lease. Here two writer objects isolate the check at the final file write.
        var restarted = new HostService(home,TestPackages.From(Bundles),new ControlledProbe());
        await restarted.StartAsync();
        Assert.Equal("failed",restarted.Find(request.RequestId).Phase);
        Assert.Equal(8L,restarted.State().Generation);
        await restarted.ApplyAsync(For(restarted.State(),"uninstall"));
        await restarted.ApplyAsync(For(restarted.State(),"reinstall"));
        var final = File.ReadAllBytes(Path.Combine(home,DevelopmentProfile.Registry));
        probe.Resume.SetResult(ready);
        var failed = await Assert.ThrowsAsync<HostError>(() => inFlight);
        Assert.Equal("STALE",failed.Code);
        Assert.Equal(9L,restarted.State().Generation);
        Assert.Equal("第一章",restarted.Export().Text);
        Assert.Equal(final,File.ReadAllBytes(Path.Combine(home,DevelopmentProfile.Registry)));
        Assert.Equal("STALE",Assert.Throws<HostError>(() => restarted.Save(new DraftEdit("旧窗",1,8))).Code);
    }

    [Fact]
    public async Task A31_RequestIdCollisionWithOtherArtifactNeverStartsAnotherProbe()
    {
        var before = await AtEight("A-31");
        var request = For(before,"upgrade");
        var starts = probe.Calls;
        await service.ApplyAsync(request);
        var other = request with { Digest = new string('9',64) };
        var failed = await Assert.ThrowsAsync<HostError>(() => service.ApplyAsync(other));
        Assert.Equal("CONFLICT",failed.Code);
        Assert.Equal(starts+1,probe.Calls);
    }

    [Fact]
    public async Task A32_InspectDiagnoseAndInspectHaveNoBusinessWrites()
    {
        var before = await AtEight("A-32");
        var starts = probe.Calls;
        var files = new[] { DevelopmentProfile.Registry, DevelopmentProfile.Draft };
        string Evidence(string name)
        {
            var file = Path.Combine(home,name);
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) + File.GetLastWriteTimeUtc(file).Ticks;
        }
        var fingerprints = files.Select(Evidence).ToArray();
        var view = new HostService(home,TestPackages.From(Bundles),probe);
        for (var i=0; i<5; i++)
        {
            Assert.Equal(8L,view.State().Generation);
            Assert.Equal(before.Latest,service.Find(before.Latest!.RequestId));
            Assert.Equal("第一章",view.Export().Text);
        }
        Assert.Equal(starts,probe.Calls);
        Assert.Equal(fingerprints,files.Select(Evidence).ToArray());
        Assert.Equal(before.ReceiptCount,view.State().ReceiptCount);
    }

    [Fact]
    public async Task SignerChangeCannotTakeDataEvenWithTheSameApplicationName()
    {
        await service.StartAsync();
        await service.ApplyAsync(For(service.State(),"install"));
        service.Save(new DraftEdit("第一章",0,1));
        await service.ApplyAsync(For(service.State(),"uninstall"));
        var draft = service.Export() with { Identity = new string('f',64) };
        DevelopmentProfile.Store(home,DevelopmentProfile.Draft,draft);
        var hash = File.ReadAllBytes(Path.Combine(home,DevelopmentProfile.Draft));
        Assert.DoesNotContain(service.State().Actions,a => a.Allowed);
        Assert.Throws<HostError>(() => service.Export());
        Assert.Equal(hash,File.ReadAllBytes(Path.Combine(home,DevelopmentProfile.Draft)));
    }
}
