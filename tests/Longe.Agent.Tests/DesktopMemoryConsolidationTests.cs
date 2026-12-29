using System.Text.Json;
using Longe.Agent.Core.Memory;

namespace Longe.Agent.Tests;

// Memory R-4, R-7, S-3, S-8 / D-107 (#284, #286). Real desktop SQLite and
// a single synthetic HTTP source or a manually controlled model, never real data.
public sealed partial class DesktopMemoryTests
{
    private static string SeedCluster(DesktopHarness h, string session, string level = "Public")
    {
        string Save(string day) => h.Call("memorySave", new
        {
            action = "create", session, scopeKind = "global", category = "status", sensitivityLevel = level,
            content = $"合成记录：团队每周例会安排为每周{day}下午三点进行例会"
        }).GetProperty("memory").GetProperty("memoryId").GetString()!;
        var first = Save("二");
        Save("四");
        return first;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Consolidation_GroupBindsOneConcreteSourceWithItsOwnCeiling(bool trustedFirst)
    {
        await using var first = new LoopbackLlmEndpoint("合成例会改为周四下午三点。");
        await using var second = new LoopbackLlmEndpoint("unused");
        await using var h = new DesktopHarness();
        await h.Desk.DisposeAsync();
        h.Desk = new AgentDesk(h.Binding, [new PracticeModel()], directory: new ProviderHub(h.Binding, _ => new InMemorySecret()));
        void Add(string route, string url, bool high) => h.Call("provider", new
        {
            action = "save", route, profile = new
            {
                kind = "openai-compatible", baseURL = url + "v1",
                egressTrustLevel = high ? "internal-only" : "external-byok",
                models = new[] { new { id = "m" } }
            }
        }, true);
        Add("one", first.Base, trustedFirst);
        Add("two", second.Base, !trustedFirst);
        h.Call("provider", new { action = "group", group = new
        {
            id = "consolidate", name = "合成整理组", strategy = "order",
            sources = new[] { new { provider = "one", model = "m" }, new { provider = "two", model = "m" } }
        } }, true);
        var session = h.CreateSession();
        h.RouteModel(session, "group:consolidate", true);
        SeedCluster(h, session, "Secret");
        var result = h.Call("memoryMaintain", new { action = "consolidate", session });
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(trustedFirst ? 1 : 0, result.GetProperty("mergedClusterCount").GetInt32());
        Assert.Equal(trustedFirst ? 0 : 1, result.GetProperty("skippedHighSensitivityClusterCount").GetInt32());
        if (trustedFirst) Assert.Contains("团队每周例会", Assert.Single(first.Seen));
        else Assert.Empty(first.Seen);
        Assert.Empty(second.Seen);
    }

    private sealed class WaitingMerger : IModel
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<Completion> Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        internal string? Sent;
        public ModelProfile Profile { get; } = new("slow", "模拟整理", "local", false, 262144, 2048, Dialogue: true);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            Sent = turn.Messages.Last().Content;
            Started.TrySetResult();
            // Deliberately uncooperative. The desk must cancel without waiting for a late reply.
            return Finish.Task;
        }
        internal void Release() => Finish.TrySetResult(new Completion("SYNTHETIC_MERGED", [], new Usage(1, 1)));
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("edit-level")]
    [InlineData("edit-category")]
    [InlineData("delete")]
    [InlineData("revoke")]
    [InlineData("route")]
    [InlineData("pause")]
    [InlineData("dispose")]
    public async Task Consolidation_SlowModelReleasesDeskAndChecksLiveAuthorityBeforeCommit(string interleaving)
    {
        var model = new WaitingMerger();
        await using var h = new DesktopHarness(model, new ScriptedModel("new-route", "换源", false));
        var session = h.CreateSession();
        h.RouteModel(session, "slow");
        var memoryId = SeedCluster(h, session);
        var pending = Task.Run(() => h.Call("memoryMaintain", new { action = "consolidate", session }));
        try
        {
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // No timing comparison: these operations must finish while the model is still blocked.
            await Task.Run(() =>
            {
                h.Call("list", new { });
                h.Call("snapshot", new { session });
                Assert.Equal("BUSY", Assert.Throws<DeskError>(() =>
                    h.Call("memoryMaintain", new { action = "consolidate", session })).Code);
            }).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(pending.IsCompleted);
            switch (interleaving)
            {
                case "edit-level":
                    h.Call("memorySave", new { action = "update", memoryId, session, sensitivityLevel = "Secret" });
                    break;
                case "edit-category":
                    h.Call("memorySave", new { action = "update", memoryId, session, category = "preference" });
                    break;
                case "delete":
                    h.Call("memoryDelete", new { action = "delete", memoryId, session });
                    break;
                case "revoke": h.RevokeProject(session); break;
                case "route": h.RouteModel(session, "new-route"); break;
                case "pause": h.Gate.Paused = true; break;
                case "dispose": await h.Desk.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); break;
            }

            if (interleaving is "revoke" or "route" or "dispose")
            {
                Assert.Equal("REVOKED", (await Assert.ThrowsAsync<DeskError>(() =>
                    pending.WaitAsync(TimeSpan.FromSeconds(3)))).Code);
            }
            else
            {
                model.Release();
                if (interleaving == "pause")
                    Assert.Equal(StorageRules.Code, (await Assert.ThrowsAsync<DeskError>(() => pending)).Code);
                else
                {
                    var result = await pending;
                    Assert.Equal(interleaving == "complete", result.GetProperty("ok").GetBoolean());
                    if (interleaving == "complete") Assert.Equal(1, result.GetProperty("mergedClusterCount").GetInt32());
                    else
                    {
                        Assert.Equal(MemoryConsolidator.ErrorConsolidationStale, result.GetProperty("errorCode").GetString());
                        Assert.Contains("本次整理已取消", result.GetProperty("error").GetString());
                    }
                }
            }
            Assert.Equal(1, model.Calls);
        }
        finally { model.Release(); }
        if (interleaving is not ("complete" or "dispose"))
        {
            var list = h.Call("memoryList", new { session, includeArchived = true });
            Assert.DoesNotContain("SYNTHETIC_MERGED", list.GetRawText());
            Assert.Empty(list.GetProperty("archivedBatches").EnumerateArray());
        }
    }

    [Fact]
    public async Task Consolidation_StaleSecondClusterIsNeverSent_AndFirstClusterDoesNotPartiallyCommit()
    {
        var model = new WaitingMerger();
        await using var h = new DesktopHarness(model);
        var session = h.CreateSession();
        h.RouteModel(session, "slow");
        var teamId = SeedCluster(h, session);
        string Save(string color) => h.Call("memorySave", new
        {
            action = "create", session, category = "preference", sensitivityLevel = "Public",
            content = $"合成报表界面默认颜色统一设置为{color}配色方案"
        }).GetProperty("memory").GetProperty("memoryId").GetString()!;
        var reportId = Save("蓝色");
        Save("绿色");

        var pending = Task.Run(() => h.Call("memoryMaintain", new { action = "consolidate", session }));
        try
        {
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var sent = Assert.IsType<string>(model.Sent);
            var firstTeam = sent.Contains("团队每周例会", StringComparison.Ordinal);
            Assert.NotEqual(firstTeam, sent.Contains("合成报表界面", StringComparison.Ordinal));
            var edit = h.Call("memorySave", new
            {
                action = "update", session, memoryId = firstTeam ? reportId : teamId, sensitivityLevel = "Secret"
            });
            Assert.True(edit.GetProperty("ok").GetBoolean());
        }
        finally { model.Release(); }
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.Equal(MemoryConsolidator.ErrorConsolidationStale, result.GetProperty("errorCode").GetString());
        Assert.Contains("本次整理已取消", result.GetProperty("error").GetString());
        Assert.Equal(1, model.Calls);
        var list = h.Call("memoryList", new { session, includeArchived = true });
        Assert.Equal(4, list.GetProperty("memories").GetArrayLength());
        Assert.Empty(list.GetProperty("archivedBatches").EnumerateArray());
    }

    [Fact]
    public async Task Consolidation_CallerCancellationInterruptsAnUncooperativeAdapter()
    {
        var model = new WaitingMerger();
        await using var h = new DesktopHarness(model);
        var session = h.CreateSession();
        h.RouteModel(session, "slow");
        SeedCluster(h, session);
        using var cancel = new CancellationTokenSource();
        var pending = h.Desk.ConsolidateMemoryAsync(
            JsonSerializer.SerializeToElement(new { action = "consolidate", session }, TestWire.Json), cancel.Token);
        try
        {
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally { model.Release(); }
        var list = h.Call("memoryList", new { session, includeArchived = true });
        Assert.Empty(list.GetProperty("archivedBatches").EnumerateArray());
        Assert.DoesNotContain("SYNTHETIC_MERGED", list.GetRawText());
    }

    [Fact]
    public async Task DesktopRecallThenPin_HasOneUnchangedFenceAcrossThreeTurns()
    {
        const string marker = "北斗报表审查流程先核对合成标记 KEY286";
        var model = new ScriptedModel("local", "本机", false);
        await using var h = new DesktopHarness(model);
        var session = h.CreateSession();
        h.RouteModel(session, "local");
        var memoryId = h.Call("memorySave", new { action = "create", session, content = marker, category = "lesson" })
            .GetProperty("memory").GetProperty("memoryId").GetString()!;
        await h.SendAndWaitAsync(session, "查询北斗报表审查流程");
        var pin = h.Call("memorySave", new { action = "update", session, memoryId, pinned = true });
        Assert.True(pin.GetProperty("ok").GetBoolean());
        await h.SendAndWaitAsync(session, "继续");
        await h.SendAndWaitAsync(session, "再核对北斗报表");
        Assert.Equal(3, model.Seen.Count);
        var blocks = model.Seen.Select(t => Assert.Single(t.Messages, m => m.Content.Contains(marker)).Content).ToArray();
        Assert.All(blocks, b => Assert.Equal(blocks[0], b));
    }

    [Fact]
    public async Task Consolidation_RejectsForgedProjectAndStaleSessionBeforeAnyReadOrDispatch()
    {
        var model = new WaitingMerger();
        await using var h = new DesktopHarness(model);
        var session = h.CreateSession();
        h.BindProject(session, h.ProjectA);
        h.RouteModel(session, "slow");
        Assert.Equal(MemoryConsolidator.ErrorPartitionDenied, Assert.Throws<DeskError>(() =>
            h.Call("memoryMaintain", new { action = "consolidate", session, scopeKind = "project", scopeId = "other" })).Code);
        var stale = new { action = "consolidate", session = Wire.Id(), scopeKind = "global" };
        Assert.Throws<DeskError>(() => h.Call("memoryMaintain", stale));
        Assert.Equal("DENIED", Assert.Throws<DeskError>(() =>
            h.Call("memoryMaintain", new { action = "consolidate", session }, true)).Code);
        Assert.Equal(0, model.Calls);
    }

    private sealed class CompressionProbe : IModel
    {
        public ModelProfile Profile { get; } = new("compress", "压缩探针", "local", false, 131072, 2048, Dialogue: true);
        internal readonly List<Turn> Turns = [];
        internal readonly List<Turn> Checked = [];
        public int Measure(Turn turn) => turn.Question == "SYNTHETIC_COMPACT" &&
            turn.Messages.Count(m => m.Role == "assistant") > 2 ? 262144 : Wire.Utf8.GetByteCount(Wire.Text(turn));
        public void Preflight(Turn turn) => Checked.Add(turn);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Turns.Add(turn);
            return Task.FromResult(new Completion("合成回复", [], new Usage(1, 1)));
        }
    }

    [Fact]
    public async Task AutomaticCompaction_DropsOldRecallAndRefreezesPinAfterSummaryOnSameTurn()
    {
        var model = new CompressionProbe();
        await using var h = new DesktopHarness(model);
        var session = h.CreateSession();
        h.RouteModel(session, "compress");
        h.Call("memorySave", new { action = "create", session, content = "SYNTHETIC_PIN", pinned = true });
        h.Call("memorySave", new { action = "create", session, content = "发布流程先做签名核验 RECALL_MARKER" });
        await h.SendAndWaitAsync(session, "发布流程签名核验" + new string('z', 1600));
        Assert.Contains("RECALL_MARKER", ConcatTurnMessages(model.Turns[0]));
        for (var i = 0; i < 5; i++) await h.SendAndWaitAsync(session, "填充" + new string('a', 1600));
        var done = await h.SendAndWaitAsync(session, "SYNTHETIC_COMPACT");
        Assert.Equal("completed", done.GetProperty("phase").GetString());
        Assert.Single(done.GetProperty("history").EnumerateArray(), row => row.GetProperty("item").GetProperty("kind").GetString() == "summary");
        foreach (var turn in model.Checked.Where(t => t.Question == "SYNTHETIC_COMPACT").Append(model.Turns[^1]))
        {
            Assert.Equal("assistant", turn.Messages[1].Role);
            Assert.DoesNotContain("RECALL_MARKER", ConcatTurnMessages(turn));
            var pinned = Assert.Single(turn.Messages, m => m.Content.Contains("SYNTHETIC_PIN", StringComparison.Ordinal));
            Assert.True(Array.IndexOf(turn.Messages, pinned) > 1);
        }
        using var journal = new Journal(h.Store, h.Binding.Identity, TimeProvider.System, storage: h.Gate);
        var s = journal.Read(session);
        Assert.Single(s.MemorySnapshots, snap => snap.Kind == MemorySnapshotKind.Pinned && snap.SequenceNumber > s.LastSummarySeq);
    }
}
