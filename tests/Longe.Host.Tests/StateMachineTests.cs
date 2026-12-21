using Longe.Core;
using Longe.Host;
using Longe.Terminal;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>
/// Targeted regression tests for explicit state machines across HostRuntime, LocalAccess,
/// StorageHealth, and TerminalHub (lifecycle transitions, ticket liveness, idempotent draining).
/// </summary>
public sealed class StateMachineTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-sm-" + Guid.NewGuid().ToString("N"));

    public StateMachineTests()
    {
        DevelopmentProfile.InitializeHost(home);
    }

    public void Dispose()
    {
        if (Directory.Exists(home)) Directory.Delete(home, true);
    }

    private sealed class FakeVolume : IStorageVolume
    {
        public (long Free, long Total)? Space { get; set; } = (500_000_000_000, 1_000_000_000_000);
        public (long Free, long Total)? Measure() => Space;
        public void TryWrite() { }
    }

    [Fact]
    public async Task HostRuntime_StartTwiceThrowsAndDisposeIsIdempotent()
    {
        var runtime = new HostRuntime();
        await runtime.StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StartAsync());

        // Concurrent and repeated DisposeAsync calls share clean draining without throwing.
        await Task.WhenAll(runtime.DisposeAsync().AsTask(), runtime.DisposeAsync().AsTask());
        await runtime.DisposeAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StartAsync());
    }

    [Fact]
    public void LocalAccess_ViewBoundTicketsEnforceLivenessAndRevocation()
    {
        var access = new LocalAccess(home, TimeProvider.System);
        var liveViews = new HashSet<string>(StringComparer.Ordinal) { "view-live" };
        access.BindViewLiveness(id => liveViews.Contains(id));

        var revokedTicket = access.IssueForView("view-live");
        Assert.NotNull(revokedTicket);
        access.RevokeViewTickets("view-live");
        Assert.Null(access.Exchange(revokedTicket));

        var deadTicket = access.IssueForView("view-closed");
        Assert.NotNull(deadTicket);
        Assert.Null(access.Exchange(deadTicket));
        // Ticket was consumed on failed exchange; even if view ID later appeared, replay fails.
        liveViews.Add("view-closed");
        Assert.Null(access.Exchange(deadTicket));

        var liveTicket = access.IssueForView("view-live");
        Assert.NotNull(liveTicket);
        var session = access.Exchange(liveTicket);
        Assert.NotNull(session);
        Assert.Equal(64, session!.Length);
        // Single-use ticket cannot be exchanged a second time.
        Assert.Null(access.Exchange(liveTicket));
    }

    [Fact]
    public async Task StorageHealth_DisposeIsIdempotentAndPostDisposeOperationsAreSafe()
    {
        var volume = new FakeVolume();
        var health = new StorageHealth(home, volume);
        var before = health.Snapshot;
        Assert.Equal(StorageStatus.Normal, before.Status);

        await Task.WhenAll(health.DisposeAsync().AsTask(), health.DisposeAsync().AsTask());
        await health.DisposeAsync();

        // Post-dispose probe/recheck must not throw ObjectDisposedException or mutate state.
        volume.Space = (100, 1_000_000_000_000);
        health.Probe();
        var after = await health.RecheckAsync();
        Assert.Equal(before.SnapshotRevision, after.SnapshotRevision);
        Assert.Equal(StorageStatus.Normal, after.Status);
    }

    [Fact]
    public async Task TerminalHub_DisposeIsIdempotentAndRejectsSubsequentOpen()
    {
        var hub = new TerminalHub(["/usr/bin/false"]);
        await Task.WhenAll(hub.DisposeAsync().AsTask(), hub.DisposeAsync().AsTask());
        await hub.DisposeAsync();

        var err = Assert.Throws<TerminalError>(() => hub.Open("client-1", null, home, 80, 24));
        Assert.False(string.IsNullOrEmpty(err.Code));
    }

    [Fact]
    public async Task TerminalHub_ConcurrentCloseAndDisposeDrainsWithoutDeadlock()
    {
        for (int round = 0; round < 3; round++)
        {
            var hub = new TerminalHub(["/usr/bin/false"]);
            var shell = hub.Shells.First(s => s.Name == "bash").Path;
            await using var window = new TerminalWindow(hub);
            var view = hub.Open(window.Client, shell, home, 80, 24);
            var closeTask = hub.CloseAsync(view.Id);
            var disposeTask = hub.DisposeAsync().AsTask();
            await Task.WhenAll(closeTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(15));
        }
    }
}
