using System.ComponentModel;
using System.Text.Json;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

// Host R-26 to R-28, A-59 to A-62, issue vectors S01 to S07. Every full disk here is an injected error.
// Nothing fills the real one.
public sealed partial class CenterScenarios
{
    private const long TB = 1_000_000_000_000;

    // .NET reports the raw errno as the HResult of an IOException. 28 is ENOSPC on Linux and macOS.
    internal sealed class DiskFull() : IOException("/Users/someone/private: No space left on device", 28);

    internal sealed class FakeVolume : IStorageVolume
    {
        internal (long Free, long Total)? Space = (TB / 2, TB);
        internal Exception? WriteError;
        internal Action? Writing;
        internal int Writes;
        public (long Free, long Total)? Measure() => Space;
        public void TryWrite()
        {
            Writes++;
            Writing?.Invoke();
            if (WriteError != null) throw WriteError;
        }
    }

    [Theory]
    [InlineData(TB, 10_000_000_000, 2_000_000_000)]
    [InlineData(64_000_000_000, 3_200_000_000, 640_000_000)]
    public async Task A59_EachLineIsEnteredOnlyBelowIt(long total, long notice, long severe)
    {
        var disk = new FakeVolume();
        await using var health = new StorageHealth(home, disk);
        StorageStatus At(long free) { disk.Space = (free, total); health.Probe(); return health.Snapshot.Status; }
        Assert.Equal(StorageStatus.Normal, At(notice));
        Assert.Equal(StorageStatus.Notice, At(notice - 1));
        Assert.Equal(StorageStatus.Notice, At(severe));
        Assert.Equal(StorageStatus.Severe, At(severe - 1));
        Assert.Equal(StorageStatus.Severe, At(64_000_000));
        Assert.False(health.Snapshot.AdmissionPaused);
        Assert.True(health.Snapshot.AutomaticPaused);
        Assert.Equal(StorageStatus.Paused, At(63_999_999));
        // Space that comes back by itself does not lift the pause.
        Assert.Equal(StorageStatus.Paused, At(total / 2));
        Assert.True(health.Snapshot.AdmissionPaused);
    }

    [Fact]
    public async Task A59_AnUnreadableDiskIsUnknownAndNeverShownAsZeroOrNormal()
    {
        var disk = new FakeVolume { Space = null };
        await using var health = new StorageHealth(home, disk);
        foreach (var bad in new (long, long)?[] { null, (0, 0), (10, 5), (-1, TB) })
        {
            disk.Space = bad;
            health.Probe();
            var now = health.Snapshot;
            Assert.Equal((StorageStatus.Unknown, (long?)null, (long?)null, "probeFailed"),
                (now.Status, now.FreeBytes, now.TotalBytes, now.Reason));
        }
        Assert.True(health.Admits(StorageWork.Request));
    }

    [Fact]
    public async Task A60_S01_AFullWritePausesAtOnceAndTheSnapshotGivesNothingAway()
    {
        await using var health = new StorageHealth(home, new FakeVolume());
        Assert.Equal(StorageStatus.Normal, health.Snapshot.Status);
        var before = health.Snapshot.SnapshotRevision;
        var error = new InvalidOperationException("outer", new DiskFull());
        Assert.True(health.Report(error, "sessions"));
        Assert.True(health.Report(error, "applications")); // The same failure on its way out.
        var now = health.Snapshot;
        Assert.Equal((StorageStatus.Paused, "writeFailed", "sessions", true), (now.Status, now.Reason, now.FailureDomain, now.AdmissionPaused));
        Assert.Equal(before + 1, now.SnapshotRevision);
        // The disk still looks roomy. The write knows better than the reading.
        health.Probe();
        Assert.Equal(StorageStatus.Paused, health.Snapshot.Status);
        Assert.Equal("sessions", health.Snapshot.FailureDomain);
        foreach (var work in new[] { StorageWork.Request, StorageWork.Change, StorageWork.Automatic })
            Assert.Equal(("STORAGE_PAUSED", 409), Code(() => health.Require(work)));
        health.Require(StorageWork.Read);
        health.Require(StorageWork.Settle);
        var wire = JsonSerializer.Serialize(health.Snapshot, DevelopmentProfile.Json);
        Assert.DoesNotContain("someone", wire);
        Assert.DoesNotContain(home, wire);
        Assert.Contains("\"paused\"", wire);
    }

    private static (string, int) Code(Action act)
    {
        var error = Assert.Throws<HostError>(act);
        return (error.Code, error.HttpStatus);
    }

    [Fact]
    public void R26_OnlyAFullDiskOrQuotaCountsAsFull()
    {
        Assert.True(StorageHealth.IsFull(new Win32Exception(28)));
        Assert.True(StorageHealth.IsFull(new IOException("quota", OperatingSystem.IsMacOS() ? 69 : 122)));
        Assert.True(StorageHealth.IsFull(new AggregateException(new TimeoutException(), new DiskFull())));
        Assert.False(StorageHealth.IsFull(new IOException("Permission denied", 13)));
        Assert.False(StorageHealth.IsFull(new UnauthorizedAccessException()));
        Assert.False(StorageHealth.IsFull(new IOException()));
        Assert.False(StorageHealth.IsFull(null));
    }

    [Fact]
    public async Task A62_S04_S06_S07_OnlyACheckTheUserAskedForLiftsThePauseAcrossRestarts()
    {
        var disk = new FakeVolume();
        var stale = default(StorageHealthSnapshot);
        await using (var first = new StorageHealth(home, disk))
        {
            first.Report(new DiskFull(), "sessions");
            stale = first.Snapshot;
        }
        for (var i = 0; i < 2; i++)
        {
            await using var again = new StorageHealth(home, disk);
            for (var n = 0; n < 3; n++) again.Probe();
            Assert.Equal((StorageStatus.Paused, "restored"), (again.Snapshot.Status, again.Snapshot.Reason));
            Assert.False(again.Admits(StorageWork.Request));
            Assert.Equal(0, disk.Writes);
        }
        await using var health = new StorageHealth(home, disk);
        // Still full: the trial write fails, so the pause stays.
        disk.WriteError = new DiskFull();
        Assert.Equal(StorageStatus.Paused, (await health.RecheckAsync()).Status);
        // Room but no permission is not proof either.
        disk.WriteError = new UnauthorizedAccessException();
        Assert.Equal(StorageStatus.Paused, (await health.RecheckAsync()).Status);
        disk.WriteError = null;
        disk.Space = null;
        Assert.Equal(StorageStatus.Paused, (await health.RecheckAsync()).Status);
        disk.Space = (TB / 2, TB);
        var open = await health.RecheckAsync();
        Assert.Equal((StorageStatus.Normal, false, "recheck"), (open.Status, open.AdmissionPaused, open.Reason));
        Assert.True(StorageDecisions.Newer(stale!.OperationGeneration, stale.SnapshotRevision, open.OperationGeneration, open.SnapshotRevision));
        Assert.False(StorageDecisions.Newer(open.OperationGeneration, open.SnapshotRevision, stale.OperationGeneration, stale.SnapshotRevision));
        await using var later = new StorageHealth(home, disk);
        Assert.Equal(StorageStatus.Normal, later.Snapshot.Status);
    }

    // R-26, R-28. A late wrapper carries the original failure, even in a batch.
    [Fact]
    public async Task A62_S05_ALateFailureCannotReplaceRecoveryButANewFailureCan()
    {
        await using var health = new StorageHealth(home, new FakeVolume());
        var original = new DiskFull();
        Assert.True(health.Report(new IOException("first", original), "sessions"));
        var recovered = await health.RecheckAsync();
        Assert.False(recovered.AdmissionPaused);
        var late = new IOException("late", original);
        Assert.True(health.Report(late, "sessions"));
        Assert.True(health.Report(new AggregateException(late, original), "sessions"));
        Assert.Equal(recovered, health.Snapshot);
        health.Require(StorageWork.Request);
        Assert.True(health.Report(new AggregateException(late, new DiskFull()), "publication"));
        Assert.True(health.Snapshot.AdmissionPaused);
        Assert.Equal("publication", health.Snapshot.FailureDomain);
    }

    // R-28. A later ordinary probe cannot erase exhaustion during the trial write.
    [Fact]
    public async Task A62_S06_ExhaustionThenRoomStillRequiresAnotherCheck()
    {
        var disk = new FakeVolume();
        await using var health = new StorageHealth(home, disk);
        disk.Writing = () =>
        {
            disk.Space = (63_999_999, TB);
            health.Probe();
            disk.Space = (TB / 2, TB);
            health.Probe();
        };
        var result = await health.RecheckAsync();
        Assert.True(result.AdmissionPaused);
        Assert.Equal(TB / 2, result.FreeBytes);
        disk.Writing = null;
        Assert.False((await health.RecheckAsync()).AdmissionPaused);
    }

    [Fact]
    public async Task A62_S05_AFailureDuringTheCheckIsNotClearedByIt()
    {
        var disk = new FakeVolume();
        await using var health = new StorageHealth(home, disk);
        health.Report(new DiskFull(), "sessions");
        disk.Writing = () => health.Report(new DiskFull(), "publication");
        Assert.True((await health.RecheckAsync()).AdmissionPaused);
        Assert.Equal("publication", health.Snapshot.FailureDomain);
        disk.Writing = null;
        Assert.False((await health.RecheckAsync()).AdmissionPaused);
    }

    // R-28. The disk fills up while an older check is still running. That check read the disk before.
    [Fact]
    public async Task A62_ANewerExhaustedReadingDuringTheCheckIsNotClearedByIt()
    {
        var disk = new FakeVolume();
        await using var health = new StorageHealth(home, disk);
        disk.Writing = () => { disk.Space = (63_999_999, TB); health.Probe(); disk.Space = (TB / 2, TB); };
        var now = await health.RecheckAsync();
        Assert.Equal((StorageStatus.Paused, "threshold", "STORAGE_PAUSED"), (now.Status, now.Reason, now.DiagnosticCode));
        // Space that comes back by itself does not lift the pause, here or after a restart.
        health.Probe();
        Assert.True(health.Snapshot.AdmissionPaused);
        await using (var again = new StorageHealth(home, disk)) Assert.True(again.Snapshot.AdmissionPaused);
        disk.Writing = null;
        Assert.False((await health.RecheckAsync()).AdmissionPaused);
    }

    // R-23, R-28. The start was read-only, so the interrupted close is finished after the recheck. When the
    // switch itself cannot be written, an application already disabled on disk must not stay running.
    [Fact]
    public async Task A52_AResumedCloseStopsTheApplicationEvenIfTheSwitchCannotBeWritten()
    {
        if (OperatingSystem.IsWindows()) return;
        var app = Make("diary");
        string key;
        await using (var runtime = new HostRuntime())
        {
            await runtime.StartAsync();
            await using var center = new ApplicationCenter(home, runtime);
            await center.StartAsync();
            var install = Choose(center, app);
            key = install.Key;
            await center.ApplyAsync(install);
        }
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(true, [key]));
        {
            await using var runtime = new HostRuntime();
            await runtime.StartAsync();
            var disk = new FakeVolume();
            await using var health = new StorageHealth(home, disk);
            health.Report(new DiskFull(), "sessions");
            await using var center = new ApplicationCenter(home, runtime, storage: health);
            await center.StartAsync();
            Assert.True(Assert.Single(center.State().Applications).Running);
            Assert.False((await health.RecheckAsync()).AdmissionPaused);
            var mode = File.GetUnixFileMode(home);
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try { await center.ResumeAsync(); }
            finally { File.SetUnixFileMode(home, mode); }
            Assert.Equal("disabled", Assert.Single(center.State().Applications).Installation.State);
            // The page already calls it stopped. Its provider and services must really be gone too.
            Assert.Empty(runtime.View().Applications);
            Assert.True(center.DeveloperState().Closing);
            await center.ResumeAsync();
            Assert.False(center.DeveloperState().Enabled);
        }
    }

    // R-22. The stored switch holds only its two fields, and a file that also carries the derived phase still opens.
    [Fact]
    public void R22_TheStoredSwitchCarriesNoDerivedPhase()
    {
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(true, []));
        var path = Path.Combine(home, DeveloperModeRecord.File);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("phase", text, StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(path, text.TrimEnd()[..^1] + ",\"phase\":\"on\"}");
        Assert.Equal(DeveloperModePhase.On, DeveloperModeRecord.Read(home).Phase);
    }

    [Fact]
    public async Task R28_TheRealTrialWriteLeavesNothingBehind()
    {
        await using var health = new StorageHealth(home);
        var before = Directory.GetFiles(home).Order().ToArray();
        var now = await health.RecheckAsync();
        Assert.Equal(before, Directory.GetFiles(home).Order().ToArray());
        // The test machine's own free space decides between these. A failed check would be unknown.
        Assert.NotEqual(StorageStatus.Unknown, now.Status);
        Assert.True(now.FreeBytes <= now.TotalBytes);
    }

    [Fact]
    public async Task A60_S03_PausedApplicationsRefuseEveryChangeButStillReplayReadAndExport()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var health = new StorageHealth(home, new FakeVolume());
        await using var center = new ApplicationCenter(home, runtime, storage: health);
        await center.StartAsync();
        var first = Choose(center, Make("kept"));
        var receipt = await center.ApplyAsync(first);
        var opened = await center.OpenAsync(first.Key);
        await center.CallAsync(new(first.Key, opened.Generation, opened.Token, "data.write", new DraftEdit("已保存", 0, opened.Generation)));
        var second = Choose(center, Make("never"));
        var disable = Request(center, first.Key, "disable");

        health.Report(new DiskFull(), "sessions");
        var records = Directory.GetFiles(home, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);
        // Two windows and several kinds of work get one and the same answer.
        foreach (var act in new Func<Task>[]
        {
            () => center.ApplyAsync(second), () => center.ApplyAsync(second), () => center.ApplyAsync(disable),
            () => center.CallAsync(new(first.Key, opened.Generation, opened.Token, "data.write", new DraftEdit("新内容", 1, opened.Generation))),
            () => center.VoidAsync(new(disable.Key, disable.Change)),
            () => center.SwitchDeveloperModeAsync(new(true, true))
        })
            Assert.Equal("STORAGE_PAUSED", (await Assert.ThrowsAsync<HostError>(act)).Code);
        var shown = Assert.Single(center.State().Applications).Installation;
        Assert.DoesNotContain(shown.Actions, a => a.Allowed);
        Assert.Contains(shown.Actions, a => a.Code == "STORAGE_PAUSED");
        // R-10 comes first: the original request still has its original receipt.
        Assert.Equal(receipt, await center.ApplyAsync(first));
        Assert.Equal(receipt, center.Find(first.Key, first.Change.RequestId));
        Assert.Equal("已保存", center.Export(first.Key).Text);
        Assert.Equal("已保存", (await center.CallAsync(new(first.Key, opened.Generation, opened.Token, "data.read"))).Text);
        Assert.Equal(records.Keys.Order(), Directory.GetFiles(home, "*", SearchOption.AllDirectories).Order());
        Assert.All(records, r => Assert.Equal(r.Value, File.ReadAllBytes(r.Key)));

        Assert.False((await health.RecheckAsync()).AdmissionPaused);
        await center.ResumeAsync();
        // Nothing was queued. The user acts again, and only then something happens.
        Assert.Equal("active", Assert.Single(center.State().Applications).Installation.State);
        Assert.Equal("applied", (await center.ApplyAsync(disable)).Phase);
    }

    [Fact]
    public async Task D87_179_BuiltinServicesForProductionRequiresLiveStorageHealth()
    {
        Assert.Throws<ArgumentNullException>(() => Longe.Host.BuiltinServices.ForProduction(home, null!));
        await using var health = new StorageHealth(home, new FakeVolume());
        var services = Longe.Host.BuiltinServices.ForProduction(home, health);
        Assert.True(services.HasStorageGate);
    }
}
