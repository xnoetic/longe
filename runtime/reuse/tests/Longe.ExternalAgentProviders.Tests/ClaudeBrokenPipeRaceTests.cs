using System.Text.Json;
using Longe.ExternalAgents;
using Longe.Subprocess;
using LongePlugins.AgentClaude;

namespace LongeExternalAgentProvidersTests;

/// <summary>真实 fake 子进程 exit42；只 gate exit 通知的观察时机，不替代物理 stdin 或进程结果。</summary>
public sealed class ClaudeBrokenPipeRaceTests
{
    [Fact]
    public async Task Exit_before_stdin_write_is_a_domain_error_and_cleanup_is_joined_before_prompt_returns()
    {
        var root = Directory.CreateTempSubdirectory("longe-claude-write-race-").FullName;
        var receiptPath = Path.Combine(root, "receipt.json");
        var subprocess = new DelayedExitRuntime();
        var runtime = new ClaudeRuntime("claude", subprocess, new FakeHarness.RecordingApprovalBridge(),
            new AgentClaudeOptions { Argv = [.. FakeHarness.Argv("fake-claude", "mcp-start-crash")] },
            new Dictionary<string, string> { ["LONGE_FAKE_MCP_RECEIPT"] = receiptPath });
        var spec = FakeHarness.Spec(root) with
        {
            McpServers =
            [
                new ExternalMcpServerRef
                {
                    Name = "room", Url = new Uri("http://127.0.0.1:34560/mcp"),
                    Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer fixture-write-race-secret" }
                }
            ]
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        IExternalAgentSessionHandle? session = null;
        try
        {
            session = await runtime.StartSessionAsync(spec, budget.Token);
            var failure = await Assert.ThrowsAsync<ExternalAgentsException>(async () =>
            {
                await foreach (var _ in runtime.PromptAsync(session, "fixture body", budget.Token)) { }
            });
            Assert.Equal(ExternalAgentErrorCodes.Dead, failure.Code);
            Assert.True(subprocess.Handle!.WriteAttempted);
            Assert.Equal(42, (await subprocess.Handle.PhysicalDone).ExitCode);
            Assert.True(subprocess.Handle.Done.IsCompleted);
            Assert.False(session.IsAlive);
            using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(receiptPath, budget.Token));
            Assert.False(File.Exists(receipt.RootElement.GetProperty("configPath").GetString()));
            Assert.DoesNotContain("fixture-write-race-secret", failure.ToString());
        }
        finally
        {
            subprocess.Handle?.ReleaseExitNotice();
            if (session is not null) await runtime.CloseSessionAsync(session);
            Directory.Delete(root, true);
        }
    }

    private sealed class DelayedExitRuntime : ISubprocessRuntime
    {
        public DelayedExitHandle? Handle { get; private set; }
        public ValueTask<string> ResolveExecutableAsync(string command, IReadOnlyDictionary<string, string?>? environment = null,
            CancellationToken cancellation = default) => FakeHarness.Runtime.ResolveExecutableAsync(command, environment, cancellation);
        public ISubprocessHandle Spawn(SubprocessSpawnSpec spec)
            => Handle = new DelayedExitHandle(FakeHarness.Runtime.Spawn(spec));
    }

    private sealed class DelayedExitHandle : ISubprocessHandle
    {
        private readonly ISubprocessHandle _physical;
        private readonly TaskCompletionSource _notice = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DelayedExitHandle(ISubprocessHandle physical)
        {
            _physical = physical;
            StandardInput = new AfterPhysicalExitStream(physical.StandardInput!, this);
            Done = ObserveExitAsync();
        }
        public bool WriteAttempted { get; set; }
        public Task<SubprocessOutcome> PhysicalDone => _physical.Done;
        public int ProcessId => _physical.ProcessId;
        public Stream? StandardInput { get; }
        public Stream? StandardOutput => _physical.StandardOutput;
        public Stream? StandardError => _physical.StandardError;
        public Stream? Control => _physical.Control;
        public ISubprocessOutputReader? CollectedStdout => _physical.CollectedStdout;
        public ISubprocessOutputReader? CollectedStderr => _physical.CollectedStderr;
        public Task<SubprocessOutcome> Done { get; }
        public void ReleaseExitNotice() => _notice.TrySetResult();
        public void Terminate() { ReleaseExitNotice(); _physical.Terminate(); }
        public ValueTask<bool> WaitForExitAsync(CancellationToken cancellation = default) => _physical.WaitForExitAsync(cancellation);
        private async Task<SubprocessOutcome> ObserveExitAsync()
        {
            var outcome = await PhysicalDone;
            await _notice.Task;
            return outcome;
        }
    }

    private sealed class AfterPhysicalExitStream(Stream physical, DelayedExitHandle owner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => physical.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await owner.PhysicalDone.WaitAsync(cancellationToken);
            owner.WriteAttempted = true;
            try { await physical.WriteAsync(buffer, cancellationToken); }
            finally { owner.ReleaseExitNotice(); }
        }
    }
}
