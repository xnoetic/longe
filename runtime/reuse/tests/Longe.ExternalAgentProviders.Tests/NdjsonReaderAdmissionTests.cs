extern alias acp;
using System.Text.Json.Nodes;
using Longe.Subprocess;
using LongePlugins.AgentAcp;

namespace LongeExternalAgentProvidersTests;

/// <summary>真实存活子进程的 reader 故障关闭准入，同时排空已进入的 callback。</summary>
public sealed class NdjsonReaderAdmissionTests
{
    [Fact]
    public async Task Reader_fault_closes_admission_before_process_death_and_drains_callback()
    {
        var root = Directory.CreateTempSubdirectory("longe-reader-admission-").FullName;
        var audit = Path.Combine(root, "stdin.jsonl");
        var process = FakeHarness.Runtime.Spawn(new SubprocessSpawnSpec(
            [FakeHarness.DotNet, Path.GetFullPath(FakeHarness.FakeDll), "peer-reader-fault", audit], root,
            new SubprocessStdio(SubprocessStdinMode.Pipe, SubprocessOutputMode.Pipe, SubprocessOutputMode.Collect(4096)), graceMs: 1000, cancellation: default));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var peer = new acp::LongePlugins.AgentAcp.NdjsonPeer(process, async (_, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            return new JsonObject();
        }, _ => { });
        Task? closing = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await peer.NotifyAsync("fault-now", null);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(peer.ReaderFault);
            Assert.False(process.Done.IsCompleted, "fixture must still be alive after reader fault");
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => peer.RequestAsync("must-not-enter", null, budget.Token).AsTask());
            Assert.True(peer.IsDead);
            Assert.DoesNotContain("must-not-enter", await File.ReadAllTextAsync(audit));
            closing = peer.DisposeAsync().AsTask();
            Assert.False(closing.IsCompleted, "close must drain entered permission callback");
            release.TrySetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
            if (closing is not null) await closing.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
