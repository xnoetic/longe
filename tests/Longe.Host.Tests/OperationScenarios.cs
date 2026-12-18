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

    // Host R-28, S05, S07. While paused, a start reads the interrupted operation and writes nothing.
    [Fact]
    public async Task A62_AnInterruptedOperationIsClosedOnceAndOnlyAfterTheCheck()
    {
        var before = await AtEight("A-30");
        var request = For(before,"upgrade");
        probe.Hold = true;
        var inFlight = service.ApplyAsync(request);
        await probe.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var file = Path.Combine(home,DevelopmentProfile.Registry);
        var held = File.ReadAllBytes(file);
        var disk = new CenterScenarios.FakeVolume();
        await using (var full = new StorageHealth(home,disk)) full.Report(new CenterScenarios.DiskFull(),"applications");
        for (var i = 0; i < 2; i++)
        {
            await using var paused = new StorageHealth(home,disk);
            var waiting = new HostService(home,TestPackages.From(Bundles),new ControlledProbe(),paused);
            Assert.False(await waiting.StartAsync());
            Assert.Equal("PENDING",waiting.Find(request.RequestId).Code);
            Assert.Equal("第一章",waiting.Export().Text);
            Assert.Equal(held,File.ReadAllBytes(file));
        }
        await using var health = new StorageHealth(home,disk);
        var restarted = new HostService(home,TestPackages.From(Bundles),new ControlledProbe(),health);
        Assert.False(await restarted.StartAsync());
        Assert.False((await health.RecheckAsync()).AdmissionPaused);
        Assert.True(await restarted.StartAsync());
        var closed = restarted.Find(request.RequestId);
        Assert.Equal("failed",closed.Phase);
        Assert.Equal(8L,restarted.State().Generation);
        // The late answer of the old process changes neither the receipt nor the open state.
        probe.Resume.SetResult(true);
        Assert.Equal("STALE",(await Assert.ThrowsAsync<HostError>(() => inFlight)).Code);
        Assert.True(await restarted.StartAsync());
        Assert.Equal(closed,restarted.Find(request.RequestId));
        Assert.False(health.Snapshot.AdmissionPaused);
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

    // A-38, R-10. The confirmation never reached the Host. Its window finds nothing and voids it.
    // The late original and the re-confirmed request then arrive in either order: one change only.
    [Theory]
    [InlineData("A-38-1", true)]
    [InlineData("A-38-2", false)]
    public async Task A38_VoidedRequestNeverRunsWhicheverArrivesFirst(string example, bool lateFirst)
    {
        var initial = await AtEight(example);
        var lost = For(initial,"disable");
        var starts = probe.Calls;
        Assert.Equal("PENDING",Assert.Throws<HostError>(() => service.Find(lost.RequestId)).Code);

        var voided = service.Void(lost);
        Assert.Equal(("voided","VOIDED",8L),(voided.Phase,voided.Code,voided.Generation));
        Assert.Equal(voided,service.Void(lost));
        Assert.Equal(voided,service.Find(lost.RequestId));
        var after = service.State();
        Assert.Equal(("active",8L,initial.Revision + 1),(after.State,after.Generation!.Value,after.Revision));
        Assert.Equal(voided,after.Latest);
        // Every other confirmation made against the same view is stale as well.
        Assert.Equal("STALE",(await Assert.ThrowsAsync<HostError>(() =>
            service.ApplyAsync(For(initial,"uninstall")))).Code);

        var again = For(after,"disable");
        Receipt late, confirmed;
        if (lateFirst)
        {
            late = await service.ApplyAsync(lost);
            confirmed = await service.ApplyAsync(again);
        }
        else
        {
            confirmed = await service.ApplyAsync(again);
            late = await service.ApplyAsync(lost);
        }
        Assert.Equal(voided,late);
        Assert.Equal(("applied","disable"),(confirmed.Phase,confirmed.Action));

        var reopened = new HostService(home,TestPackages.From(Bundles),probe);
        var final = reopened.State();
        Assert.Equal(("disabled",8L),(final.State,final.Generation!.Value));
        Assert.Equal(initial.ReceiptCount + 2,final.ReceiptCount);
        Assert.Equal(voided,reopened.Find(lost.RequestId));
        Assert.Equal(voided,await reopened.ApplyAsync(lost));
        Assert.Equal(starts,probe.Calls);
        Assert.Equal("第一章",reopened.Export().Text);
    }

    // A-38, R-10. The request reached the Host after the window's query. Voiding answers its receipt.
    [Fact]
    public async Task A38_RequestAcceptedFirstIsNeverVoided()
    {
        var initial = await AtEight("A-38-3");
        var request = For(initial,"disable");
        Assert.Equal("PENDING",Assert.Throws<HostError>(() => service.Find(request.RequestId)).Code);
        var receipt = await service.ApplyAsync(request);
        Assert.Equal(receipt,service.Void(request));
        Assert.Equal("CONFLICT",Assert.Throws<HostError>(() =>
            service.Void(request with { Action="uninstall" })).Code);
        var state = service.State();
        Assert.Equal(("disabled",8L,initial.ReceiptCount + 1),(state.State,state.Generation!.Value,state.ReceiptCount));
        Assert.Equal(receipt,state.Latest);
    }

    // A-38, R-5, R-10. An accepted request still running is reconciled, never voided. Nothing else
    // is voided while it runs, and a confirmation that can no longer execute is only answered.
    [Fact]
    public async Task A38_PendingOperationIsReconciledAndNoVoidIsRecorded()
    {
        var initial = await AtEight("A-38-3");
        var request = For(initial,"upgrade");
        var other = For(initial,"disable");
        probe.Hold = true;
        var inFlight = service.ApplyAsync(request);
        try
        {
            await probe.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pending = service.Void(request);
            Assert.Equal(("PENDING",request.RequestId),(pending.Code,pending.RequestId));
            Assert.Equal(service.Find(request.RequestId),pending);
            Assert.Equal("PENDING",Assert.Throws<HostError>(() => service.Void(other)).Code);
            Assert.Equal(initial.ReceiptCount,service.State().ReceiptCount);
        }
        finally { probe.Resume.TrySetResult(true); }
        Assert.Equal("applied",(await inFlight).Phase);
        Assert.Equal("STALE",Assert.Throws<HostError>(() => service.Void(other)).Code);
        Assert.Equal(initial.ReceiptCount + 1,service.State().ReceiptCount);
        Assert.Equal(9L,service.State().Generation);
    }

    // R-10. A void on a journal that never installed anything keeps it fresh and readable.
    [Fact]
    public async Task A38_VoidOnAFreshJournalKeepsItFresh()
    {
        await service.StartAsync();
        var lost = For(service.State(),"install");
        var voided = service.Void(lost);
        var reopened = new HostService(home,TestPackages.From(Bundles),probe);
        var state = reopened.State();
        Assert.Equal(("fresh","management",1L,0L),(state.State,state.View,state.Revision!.Value,state.Generation!.Value));
        Assert.Equal(voided,await reopened.ApplyAsync(lost));
        Assert.Equal(0,probe.Calls);
        var installed = await reopened.ApplyAsync(For(reopened.State(),"install"));
        Assert.Equal(("applied",1L),(installed.Phase,installed.Generation));
        Assert.Equal(2,reopened.State().ReceiptCount);
    }

    // A-38, R-10. Real concurrency: the void and the late original race on two threads.
    // Both answers name the same single decision.
    [Fact]
    public async Task A38_ConcurrentVoidAndLateOriginalDecideOnce()
    {
        await AtEight("A-38-1");
        var outcomes = new HashSet<string>();
        for (var i = 0; i < 40; i++)
        {
            var current = service.State();
            var lost = For(current,"disable");
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var voiding = Task.Run(async () => { await start.Task; return service.Void(lost); });
            var late = Task.Run(async () => { await start.Task; return await service.ApplyAsync(lost); });
            start.SetResult();
            var (v,l) = (await voiding,await late);
            Assert.Equal(v,l);
            Assert.Contains(v.Phase,new[] { "voided","applied" });
            outcomes.Add(v.Phase);
            Assert.Equal(current.ReceiptCount + 1,service.State().ReceiptCount);
            Assert.Equal(v.Phase == "applied" ? "disabled" : "active",service.State().State);
            if (service.State().State == "disabled") await service.ApplyAsync(For(service.State(),"enable"));
        }
        Assert.NotEmpty(outcomes);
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
