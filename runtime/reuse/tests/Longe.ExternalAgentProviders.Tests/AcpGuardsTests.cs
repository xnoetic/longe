using System.Diagnostics;
using Longe.ExternalAgents;
using LongePlugins.AgentAcp;

namespace LongeExternalAgentProvidersTests;

// R-54, S-89 (#231). POSIX process-tree baseline + orphan grandchild PGID killpg reaping,
// PID-wrap guards (startTime + UID), 90% window proactive compaction guard (/compact, /compress,
// and bounded dual-budget new-session rebuild with zero forged user bubbles).
public sealed class AcpGuardsTests
{
    private static async Task<List<ExternalAgentUpdate>> CollectAsync(
        IAsyncEnumerable<ExternalAgentUpdate> stream,
        CancellationToken cancellation = default)
    {
        var list = new List<ExternalAgentUpdate>();
        await foreach (var item in stream.WithCancellation(cancellation))
            list.Add(item);
        return list;
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    private static void TryKillRaw(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch { }
    }

    [Fact]
    public void Harvester_EvaluateTargets_GuardsAgainstPidWrapAndProtectsBaselineInfra()
    {
        var turnStart = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        const uint myUid = 501;

        var table = new List<ProcessSnapshotEntry>
        {
            new(100, 1, 100, myUid, turnStart.AddMinutes(-5), "agent-cli"),
            // Baseline daemon (app-server, mcp-server, node_repl)
            new(101, 100, 101, myUid, turnStart.AddMinutes(-5), "/usr/local/bin/app-server"),
            new(102, 100, 102, myUid, turnStart.AddMinutes(-5), "node_repl"),
            new(103, 100, 100, myUid, turnStart.AddSeconds(2), "mcp-server"),
            // Legitimate new orphan grandchild reparented to PPID=1 inside tracked PGID 200
            new(201, 1, 200, myUid, turnStart.AddSeconds(1), "sleep"),
            // PID-wrapped process in tracked PGID 300 with wrong UID
            new(301, 1, 300, 999, turnStart.AddSeconds(2), "other-user-cmd"),
            // PID-wrapped process in tracked PGID 400 started BEFORE turnStart
            new(401, 1, 400, myUid, turnStart.AddSeconds(-10), "old-unrelated-cmd"),
            // New child sharing executorPgid (must be targeted by PID, never killpg(100)!)
            new(150, 100, 100, myUid, turnStart.AddSeconds(2), "rg"),
        };

        var plan = AcpTurnProcessHarvester.EvaluateTargets(
            table,
            executorPid: 100,
            executorPgid: 100,
            currentUid: myUid,
            turnStartedFloorUtc: turnStart,
            baselinePids: new HashSet<int> { 101, 102 },
            trackedPgids: new HashSet<int> { 200, 300, 400 },
            trackedPids: new HashSet<int> { 201, 301, 401, 150 });

        Assert.Equal([200], plan.TargetPgids);
        Assert.Equal([150], plan.TargetPids);
        Assert.DoesNotContain(100, plan.TargetPids);
        Assert.DoesNotContain(101, plan.TargetPids);
        Assert.DoesNotContain(102, plan.TargetPids);
        Assert.DoesNotContain(103, plan.TargetPids);
        Assert.DoesNotContain(301, plan.TargetPids);
        Assert.DoesNotContain(401, plan.TargetPids);
        Assert.True(plan.SkippedBaselineCount >= 3);
        Assert.True(plan.SkippedWrapGuardCount >= 2);
    }

    [Fact]
    public async Task Harvester_RealPosix_ReapsReparentedOrphanGrandchildAndKeepsBaselineAlive()
    {
        if (!AcpTurnProcessHarvester.IsSupportedPlatform) return;

        var runtime = new AcpClientRuntime(
            "fake-acp", "fake-acp",
            FakeHarness.Argv("fake-acp", "orphan-grandchild"),
            FakeHarness.Runtime,
            new FakeHarness.RecordingApprovalBridge(),
            new AgentAcpOptions { HarvestGracePeriod = TimeSpan.FromMilliseconds(350) },
            new Dictionary<string, string>());

        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var handle = (AcpClientRuntime.AcpSessionHandle)session;
        var orphanPid = 0;
        var orphanPgid = 0;
        var baselinePid = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task? promptTask = null;
        try
        {
            promptTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var update in runtime.PromptAsync(session, "spawn", cts.Token))
                    {
                        if (update.Text?.StartsWith("orphan:", StringComparison.Ordinal) == true)
                        {
                            var parts = update.Text["orphan:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 1) int.TryParse(parts[0], out orphanPid);
                            if (parts.Length >= 2) int.TryParse(parts[1], out orphanPgid);
                        }
                        else if (update.Text?.StartsWith("baseline:", StringComparison.Ordinal) == true)
                        {
                            int.TryParse(update.Text["baseline:".Length..], out baselinePid);
                            ready.TrySetResult();
                        }
                    }
                }
                catch { }
            }, cts.Token);

            await ready.Task.WaitAsync(cts.Token);

            Assert.True(orphanPid > 0, "Expected orphan grandchild PID");
            Assert.True(baselinePid > 0, "Expected baseline child PID");
            Assert.True(IsProcessAlive(orphanPid));
            Assert.True(IsProcessAlive(baselinePid));

            // Keep PromptAsync running while the sampler observes the new PGID and the intermediate wrapper
            // exits so the grandchild genuinely reparents to PPID=1 before Stop is pressed.
            await Task.Delay(750, cts.Token);
            Assert.True(IsProcessAlive(orphanPid), "Orphan grandchild should still be alive before Stop");

            await runtime.CancelAsync(session, cts.Token);
            Assert.NotNull(handle.LastHarvestReport);
            Assert.True(handle.LastHarvestReport!.Supported);

            var deadline = Environment.TickCount64 + 3000;
            while (IsProcessAlive(orphanPid) && Environment.TickCount64 < deadline)
                await Task.Delay(25, cts.Token);

            Assert.False(IsProcessAlive(orphanPid),
                $"Orphan grandchild {orphanPid} (pgid {orphanPgid}) was not reaped by Stop! Report: killedPgids=[{string.Join(',', handle.LastHarvestReport.KilledPgids)}] killedPids=[{string.Join(',', handle.LastHarvestReport.KilledPids)}] wrapSkipped={handle.LastHarvestReport.SkippedWrapGuardCount} baseSkipped={handle.LastHarvestReport.SkippedBaselineCount}");
            Assert.True(IsProcessAlive(baselinePid), $"Baseline daemon {baselinePid} should survive Stop!");
        }
        finally
        {
            cts.Cancel();
            if (promptTask is not null) try { await promptTask; } catch { }
            TryKillRaw(orphanPid);
            TryKillRaw(baselinePid);
            await runtime.CloseSessionAsync(session);
        }
    }

    [Theory]
    [InlineData("compact-command", "/compact")]
    [InlineData("compact-compress", "/compress")]
    public async Task CompactGuard_UsesAdvertisedSlashCommandAndEmitsHonestMaintenanceTrace(string scenario, string expectedCommand)
    {
        var runtime = FakeHarness.AcpRuntime(scenario);
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            var first = await CollectAsync(runtime.PromptAsync(session, "turn-1"));
            Assert.Contains(first, u => u.Text == "seen:turn-1");

            // Usage hit 90000 / 100000 (90%): next turn must send /compact or /compress silently first.
            var second = await CollectAsync(runtime.PromptAsync(session, "turn-2"));
            var trace = Assert.Single(second, u =>
                u.Kind == ExternalAgentUpdateKind.Status &&
                u.Payload?["sessionUpdate"]?.GetValue<string>() == "acp_maintenance");
            Assert.Equal("executor_compact", trace.Payload!["action"]?.GetValue<string>());
            Assert.Equal(expectedCommand, trace.Payload["command"]?.GetValue<string>());
            Assert.False(trace.Payload["forgedUserBubble"]?.GetValue<bool>() ?? true);
            Assert.Equal("capability_trace", trace.Payload["receiptKind"]?.GetValue<string>());
            Assert.Contains(second, u => u.Text == "seen:turn-2");
            Assert.DoesNotContain(second, u => u.Text == "seen:" + expectedCommand);
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

    [Fact]
    public async Task CompactGuard_WithoutCompactCommand_RebuildsSessionWithAuthorizedBoundedReplay()
    {
        var authorized = new List<AcpReplayMessage>
        {
            new("user", "REVOKED-SECRET", Revoked: true),
            new("user", "COLD-REVIEW-SECRET", ColdReview: true),
            new("user", "erased attachment", AttachmentErased: true),
            new("user", "OLD-GROUP-" + new string('A', 600)),
            new("assistant", "old reply"),
            new("user", "RECENT-AUTH-OK"),
            new("assistant", "recent reply")
        };

        var runtime = new AcpClientRuntime(
            "fake-acp", "fake-acp",
            FakeHarness.Argv("fake-acp", "compact-rebuild"),
            FakeHarness.Runtime,
            new FakeHarness.RecordingApprovalBridge(),
            new AgentAcpOptions { ContextWindowTokens = 1000, MaxReplayUtf8Bytes = 1024 },
            new Dictionary<string, string>(),
            authorizedHistoryProvider: () => authorized);

        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            var first = await CollectAsync(runtime.PromptAsync(session, "first"));
            var firstPid = first.First(u => u.Text?.StartsWith("pid:", StringComparison.Ordinal) == true).Text;

            var second = await CollectAsync(runtime.PromptAsync(session, "LATEST-QUESTION"));
            var trace = Assert.Single(second, u =>
                u.Kind == ExternalAgentUpdateKind.Status &&
                u.Payload?["sessionUpdate"]?.GetValue<string>() == "acp_maintenance");
            Assert.Equal("session_rebuild_replay", trace.Payload!["action"]?.GetValue<string>());
            Assert.False(trace.Payload["forgedUserBubble"]?.GetValue<bool>() ?? true);
            Assert.Equal(3, trace.Payload["excludedUnauthorized"]?.GetValue<int>());

            var seen = second.First(u => u.Text?.StartsWith("seen:", StringComparison.Ordinal) == true).Text!;
            Assert.DoesNotContain("REVOKED-SECRET", seen);
            Assert.DoesNotContain("COLD-REVIEW-SECRET", seen);
            Assert.Contains("RECENT-AUTH-OK", seen);
            Assert.Contains("LATEST-QUESTION", seen);

            // Confirm a genuinely fresh provider process/session was spawned on rebuild.
            var secondPid = second.First(u => u.Text?.StartsWith("pid:", StringComparison.Ordinal) == true).Text;
            Assert.NotEqual(firstPid, secondPid);
        }
        finally { await runtime.CloseSessionAsync(session); }
    }
}
