using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

/// <summary>
/// R-73 (D-141, #426): Remote streaming delta chunks must omit AccumulatedText on incremental frames
/// (IsSnapshotResync == false) and materialize full text only on snapshot resync frames.
/// </summary>
public sealed class RemoteTurnBridgeTests
{
    private sealed class ScriptedModel : IModel
    {
        private readonly ConcurrentQueue<Func<Turn, Action<string>, CancellationToken, Task<Completion>>> scripts = new();

        public ModelProfile Profile { get; } = new(
            Id: "remote-bridge-test-model",
            Label: "Remote Bridge Test Model",
            Destination: "local://test",
            External: false,
            Capacity: 128 * 1024,
            Reserve: 4096,
            SupportsTools: true,
            Dialogue: true);

        public void Enqueue(Func<Turn, Action<string>, CancellationToken, Task<Completion>> handler)
            => scripts.Enqueue(handler);

        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
            => scripts.TryDequeue(out var handler)
                ? handler(turn, onText, token)
                : Task.FromResult(new Completion("ok", [], new Usage(10, 5)));
    }

    private sealed class DeskFixture : IAsyncDisposable
    {
        public string Root { get; }
        public string WorkspaceId { get; }
        public ScriptedModel Model { get; }
        public AgentDesk Desk { get; }
        public RemoteCallerContext Caller { get; }

        public DeskFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "longe-remote-bridge-" + Guid.NewGuid().ToString("N"));
            var projectDir = Path.Combine(Root, "project");
            var storeDir = Path.Combine(Root, "sessions");
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(storeDir);

            Model = new ScriptedModel();
            var binding = new DeskBinding(
                "signed@owner",
                storeDir,
                1,
                "pkg-remote-bridge-test",
                ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
                "doc-v1",
                (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });
            Desk = new AgentDesk(binding, [new PracticeModel(), Model], workspaceTools: true);
            WorkspaceId = Desk.AuthorizeProjectFolder(projectDir);
            Caller = new RemoteCallerContext(
                DeviceId: "dev-unit",
                DeviceName: "Unit Device",
                SessionGen: 1,
                IsOperator: true,
                EffectiveCap: "ask",
                AllowedWorkspaces: [WorkspaceId]);
        }

        public string CreateRoutedSessionAndSubmit(string prompt)
        {
            var sid = Guid.NewGuid().ToString("N");
            Desk.InvokeRemoteCommand("create", JsonSerializer.SerializeToElement(new
            {
                session = sid,
                workspaceId = WorkspaceId
            }, TestWire.Json), Caller);

            var snap0 = Desk.InvokeRemoteQuery("snapshot", JsonSerializer.SerializeToElement(new
            {
                session = sid,
                after = 0
            }, TestWire.Json), Caller);

            Desk.InvokeRemoteCommand("route", JsonSerializer.SerializeToElement(new
            {
                session = sid,
                expected = snap0.GetProperty("seq").GetInt64(),
                model = Model.Profile.Id,
                references = Array.Empty<long>(),
                external = false
            }, TestWire.Json), Caller);

            var snap1 = Desk.InvokeRemoteQuery("snapshot", JsonSerializer.SerializeToElement(new
            {
                session = sid,
                after = 0
            }, TestWire.Json), Caller);

            Desk.InvokeRemoteCommand("draft", JsonSerializer.SerializeToElement(new
            {
                session = sid,
                version = snap1.GetProperty("draftVersion").GetInt64(),
                text = prompt
            }, TestWire.Json), Caller);

            var snap2 = Desk.InvokeRemoteQuery("snapshot", JsonSerializer.SerializeToElement(new
            {
                session = sid,
                after = 0
            }, TestWire.Json), Caller);

            Desk.InvokeRemoteCommand("submit", JsonSerializer.SerializeToElement(new
            {
                session = sid,
                request = Guid.NewGuid().ToString("N"),
                expected = snap2.GetProperty("seq").GetInt64(),
                draftVersion = snap2.GetProperty("draftVersion").GetInt64(),
                revision = snap2.GetProperty("revision").GetString(),
                model = Model.Profile.Id,
                text = prompt,
                write = false
            }, TestWire.Json), Caller);

            return sid;
        }

        public async Task WaitIdleAsync(string sid)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(10))
            {
                var snap = Desk.InvokeRemoteQuery("snapshot", JsonSerializer.SerializeToElement(new
                {
                    session = sid,
                    after = 0
                }, TestWire.Json), Caller);
                if (!snap.GetProperty("busy").GetBoolean()) return;
                await Task.Delay(20);
            }
            Assert.Fail("Timed out waiting for remote turn to finish.");
        }

        public async ValueTask DisposeAsync()
        {
            await Desk.DisposeAsync();
            try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task R73_LiveRemoteDeltas_OmitAccumulatedText_AndPreserveSequenceAndText()
    {
        await using var f = new DeskFixture();
        var liveChunks = new ConcurrentQueue<RemoteDeltaChunk>();
        f.Desk.OnRemoteDelta += liveChunks.Enqueue;

        string[] emitted = ["part-1|", "part-2|", "part-3"];
        var full = string.Concat(emitted);
        f.Model.Enqueue((_, onText, _) =>
        {
            foreach (var piece in emitted) onText(piece);
            return Task.FromResult(new Completion(full, [], new Usage(20, 10)));
        });

        var sid = f.CreateRoutedSessionAndSubmit("streaming deltas");
        await f.WaitIdleAsync(sid);

        var chunks = liveChunks.Where(c => c.SessionId == sid).ToArray();
        Assert.Equal(emitted.Length, chunks.Length);
        var epoch = chunks[0].StreamEpoch;
        Assert.True(epoch > 0);
        for (var i = 0; i < chunks.Length; i++)
        {
            Assert.Equal(epoch, chunks[i].StreamEpoch);
            Assert.Equal(i + 1, chunks[i].DeltaSeq);
            Assert.Equal(emitted[i], chunks[i].Delta);
            Assert.False(chunks[i].IsSnapshotResync);
            Assert.Null(chunks[i].AccumulatedText);
        }
    }

    [Fact]
    public async Task R73_ReadStreamCatchup_OmitsAccumulatedTextForIncrementalReplay_AndIncludesFullTextOnSnapshotResync()
    {
        await using var f = new DeskFixture();
        var liveChunks = new ConcurrentQueue<RemoteDeltaChunk>();
        f.Desk.OnRemoteDelta += liveChunks.Enqueue;

        var totalChunks = RemoteStreamLimits.MaxDeltaBufferChunks + 5;
        var expectedBuilder = new StringBuilder();
        var pieces = new string[totalChunks];
        for (var i = 0; i < totalChunks; i++)
        {
            pieces[i] = $"c{i}|";
            expectedBuilder.Append(pieces[i]);
        }
        var expectedFullText = expectedBuilder.ToString();

        var pausedMidStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        f.Model.Enqueue(async (_, onText, ct) =>
        {
            foreach (var piece in pieces) onText(piece);
            pausedMidStream.TrySetResult();
            await releaseTurn.Task.WaitAsync(ct);
            return new Completion(expectedFullText, [], new Usage(40, 20));
        });

        var sid = f.CreateRoutedSessionAndSubmit("ring overflow catchup");
        await pausedMidStream.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            var observedLive = liveChunks.Where(c => c.SessionId == sid).ToArray();
            Assert.Equal(totalChunks, observedLive.Length);
            Assert.All(observedLive, chunk =>
            {
                Assert.False(chunk.IsSnapshotResync);
                Assert.Null(chunk.AccumulatedText);
            });

            var activeEpoch = observedLive[^1].StreamEpoch;
            var activeSeq = observedLive[^1].DeltaSeq;
            Assert.Equal(totalChunks, activeSeq);

            // 1. In-window incremental catchup: returns only missed chunks with AccumulatedText == null.
            var incremental = f.Desk.ReadStreamCatchup(
                sid,
                afterCommittedSeq: 0,
                lastStreamEpoch: activeEpoch,
                lastDeltaSeq: activeSeq - 3,
                f.Caller);
            Assert.Equal(activeEpoch, incremental.ActiveStreamEpoch);
            Assert.Equal(activeSeq, incremental.ActiveDeltaSeq);
            Assert.Equal(3, incremental.Deltas.Length);
            for (var i = 0; i < 3; i++)
            {
                var d = incremental.Deltas[i];
                Assert.False(d.IsSnapshotResync);
                Assert.Null(d.AccumulatedText);
                Assert.Equal(activeSeq - 2 + i, d.DeltaSeq);
                Assert.Equal(pieces[totalChunks - 3 + i], d.Delta);
            }

            // 2. Ring-window overflow: client cursor fell behind FirstBufferedDeltaSeq -> snapshot resync with full text.
            var overflowResync = f.Desk.ReadStreamCatchup(
                sid,
                afterCommittedSeq: 0,
                lastStreamEpoch: activeEpoch,
                lastDeltaSeq: 1,
                f.Caller);
            var overflowChunk = Assert.Single(overflowResync.Deltas);
            Assert.True(overflowChunk.IsSnapshotResync);
            Assert.Equal(activeEpoch, overflowChunk.StreamEpoch);
            Assert.Equal(activeSeq, overflowChunk.DeltaSeq);
            Assert.Equal(expectedFullText, overflowChunk.AccumulatedText);
            Assert.Equal(expectedFullText, overflowChunk.Delta);

            // 3. Fresh / mismatched epoch: snapshot resync carries full text.
            var freshResync = f.Desk.ReadStreamCatchup(
                sid,
                afterCommittedSeq: 0,
                lastStreamEpoch: 0,
                lastDeltaSeq: 0,
                f.Caller);
            var freshChunk = Assert.Single(freshResync.Deltas);
            Assert.True(freshChunk.IsSnapshotResync);
            Assert.Equal(activeEpoch, freshChunk.StreamEpoch);
            Assert.Equal(activeSeq, freshChunk.DeltaSeq);
            Assert.Equal(expectedFullText, freshChunk.AccumulatedText);
            Assert.Equal(expectedFullText, freshChunk.Delta);
        }
        finally
        {
            releaseTurn.TrySetResult();
            await f.WaitIdleAsync(sid);
        }
    }
}
