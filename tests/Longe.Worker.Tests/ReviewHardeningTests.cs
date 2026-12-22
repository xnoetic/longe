using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Tests;

// Regression coverage for review hardening of the Worker core:
// R-2 (decision consumed at most once; archive serialized with turns; epoch-qualified SSE cursor),
// R-1 / R-10 (signing key must be configured in production; admin token lifetime cap; reads never create tenants),
// R-1 / R-3 / D-90 Q2 (memorySaved never reaches cross-client read-only subscribers).
public sealed class ReviewHardeningTests
{
    private static WorkerDecisionRecord PendingDecision(string decisionId, string sessionId, DateTimeOffset now) => new(
        DecisionId: decisionId,
        SessionId: sessionId,
        TenantId: "tenant-a",
        OriginClientAppId: "client-a",
        AccountId: "emp-jia",
        ToolName: "erp_write",
        TargetRef: "order/1",
        ExpectedVersion: "v1",
        PayloadJson: """{"id":"1"}""",
        PayloadSha256: CoreDigest.CanonicalJsonSha256("""{"id":"1"}"""),
        IdempotencyKey: "ik-1",
        Status: "pending",
        CreatedAtUtc: now);

    [Fact]
    public async Task R2_ConcurrentApproveAndRejectOfSameDecision_ExactlyOneWins()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var sessionId = await host.CreateSessionAsync(token, title: "Decision race");
        var payloadSha = CoreDigest.CanonicalJsonSha256("""{"id":"1"}""");

        for (var round = 0; round < 5; round++)
        {
            var decisionId = $"dec_race_{round}";
            await host.Store.SaveDecisionAsync(PendingDecision(decisionId, sessionId, host.Clock.GetUtcNow()));

            var requests = Enumerable.Range(0, 6).Select(i => host.SendAsync(
                HttpMethod.Post,
                $"/v1/sessions/{sessionId}/decisions/{decisionId}",
                token,
                new { approved = i % 2 == 0, payloadSha256 = payloadSha, reason = $"r{i}" })).ToArray();
            var responses = await Task.WhenAll(requests);
            try
            {
                Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
                foreach (var loser in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
                {
                    Assert.Equal(HttpStatusCode.Conflict, loser.StatusCode);
                    using var doc = await WorkerTestHost.ParseJsonAsync(loser);
                    Assert.Equal("DECISION_ALREADY_CONSUMED", doc.RootElement.GetProperty("errorCode").GetString());
                }
            }
            finally
            {
                foreach (var r in responses) r.Dispose();
            }

            var final = await host.Store.GetDecisionByIdAsync(decisionId);
            Assert.Contains(final!.Status, new[] { "approved", "rejected" });
        }

        // Store-level compare-and-set: a consumed decision cannot be flipped again.
        Assert.False(await host.Store.TryTransitionDecisionStatusAsync("dec_race_0", ["pending"], "approved"));
    }

    [Fact]
    public async Task R2_ArchiveWhileTurnRunning_Rejected409_ThenSucceedsAfterStop()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var sessionId = await host.CreateSessionAsync(token, title: "Archive race");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ModelClient.SetHandler(async (_, _, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new CoreModelResponse("never", [], new CoreModelUsage(1, 1));
        });

        using (var submit = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", token, new { requestId = "req-arch-1", userText = "长任务" }))
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using (var arch = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/archive", token))
        using (var doc = await WorkerTestHost.ParseJsonAsync(arch))
        {
            Assert.Equal(HttpStatusCode.Conflict, arch.StatusCode);
            Assert.Equal("TURN_IN_PROGRESS", doc.RootElement.GetProperty("errorCode").GetString());
        }
        Assert.False((await host.Store.GetSessionByIdAsync(sessionId))!.Archived);

        using (var stop = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/stop", token))
            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);

        // The background task removes itself from the active set shortly after cancellation.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        HttpStatusCode last;
        do
        {
            using var arch = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/archive", token);
            last = arch.StatusCode;
            if (last == HttpStatusCode.OK) break;
            await Task.Delay(50);
        } while (DateTime.UtcNow < deadline);
        Assert.Equal(HttpStatusCode.OK, last);
    }

    [Fact]
    public async Task R4_AdminPolicyRead_ForUnseenTenant_DoesNotCreateTenantRow()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var opsToken = host.IssueAdminToken(WorkerAdminKind.PlatformOps, "ops-1", null);

        using (var resp = await host.SendAsync(HttpMethod.Get, "/admin/v1/tenants/tenant-ghost/policies/cross-client-session-read", opsToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(resp))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.False(doc.RootElement.GetProperty("crossClientSessionRead").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("configRevision").GetInt64());
        }

        Assert.Null(await host.Store.GetTenantAsync("tenant-ghost"));
    }

    [Fact]
    public async Task R2_SseCursorFromAnotherEpoch_ForcesSnapshotResync_AndLastEventIdIsHonored()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var sessionId = await host.CreateSessionAsync(token, title: "Epoch");

        using (var submit = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", token, new { requestId = "req-ep-1", userText = "hello" }))
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        var frames = await host.ReadSseUntilAsync(token, sessionId, 0, f => f.EventType == "turn.completed");
        var started = Assert.Single(frames, f => f.EventType == "turn.started");
        var completed = Assert.Single(frames, f => f.EventType == "turn.completed");
        var epoch = started.RawId![..started.RawId!.LastIndexOf(':')];
        Assert.Equal($"{epoch}:{started.Id}", started.RawId);

        // Same epoch via query -> Delta from that point.
        var delta = await host.ReadSseUntilAsync(token, sessionId, started.RawId!, f => f.EventType == "turn.completed");
        Assert.Contains(delta, f => f.EventType == "cursor.attached" && f.DataJson.Contains("Delta"));
        Assert.DoesNotContain(delta, f => f.EventType == "turn.started");

        // A cursor from a previous process epoch (e.g. before restart) with an in-range seq -> SnapshotResync, never renumbered events.
        var foreign = await host.ReadSseUntilAsync(token, sessionId, $"deadbeef0000:{started.Id}", f => f.EventType == "snapshot.resync");
        var resync = Assert.Single(foreign);
        Assert.Equal("snapshot.resync", resync.EventType);
        Assert.StartsWith($"{epoch}:", resync.RawId);
        using (var doc = JsonDocument.Parse(resync.DataJson))
            Assert.Equal(epoch, doc.RootElement.GetProperty("epoch").GetString());

        // A bare seq carries no epoch -> also SnapshotResync.
        var bare = await host.ReadSseUntilAsync(token, sessionId, started.Id!.Value.ToString(), f => f.EventType == "snapshot.resync");
        Assert.Single(bare);

        // Standard Last-Event-ID header (EventSource reconnect) overrides the query and resumes after completed -> nothing replayed.
        var resumed = await host.ReadSseUntilAsync(
            token, sessionId, "0", f => f.EventType == "cursor.attached", lastEventId: completed.RawId);
        var attached = Assert.Single(resumed);
        Assert.Contains("Delta", attached.DataJson);

        // Malformed cursor -> explicit 400.
        using (var bad = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionId}/events?afterSeq=abc", token))
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public void R2_EventBus_NewProcessEpochInvalidatesOldCursor()
    {
        var who = new WorkerEventAudience("t", "c", "a");
        var before = new WorkerEventBus();
        before.Publish("s", "x", "{}");
        before.Publish("s", "x", "{}");

        var after = new WorkerEventBus(); // simulated restart: in-memory seq restarts at 1
        Assert.NotEqual(before.Epoch, after.Epoch);
        after.Publish("s", "y", "{}");
        after.Publish("s", "y", "{}");
        after.Publish("s", "y", "{}");

        using var stale = after.Subscribe("s", new WorkerEventCursor(before.Epoch, 2), who);
        Assert.Equal(WorkerCursorMode.SnapshotResync, stale.Mode);
        Assert.Empty(stale.BackfillEvents);

        using var current = after.Subscribe("s", new WorkerEventCursor(after.Epoch, 2), who);
        Assert.Equal(WorkerCursorMode.Delta, current.Mode);
        Assert.Single(current.BackfillEvents);
    }

    [Fact]
    public void R3_EventBus_AudienceScopedEventsSkipOtherSubscribers_LiveAndBackfill()
    {
        var owner = new WorkerEventAudience("t", "client-a", "jia");
        var crossClient = new WorkerEventAudience("t", "client-b", "jia");
        var bus = new WorkerEventBus();

        using var ownerLive = bus.Subscribe("s", new WorkerEventCursor(bus.Epoch, 0), owner);
        using var crossLive = bus.Subscribe("s", new WorkerEventCursor(bus.Epoch, 0), crossClient);
        bus.Publish("s", "turn.delta", "{}");
        bus.Publish("s", "memorySaved", "{\"content\":\"secret\"}", owner);

        Assert.True(ownerLive.LiveEvents.TryRead(out var o1) && o1.EventType == "turn.delta");
        Assert.True(ownerLive.LiveEvents.TryRead(out var o2) && o2.EventType == "memorySaved");
        Assert.True(crossLive.LiveEvents.TryRead(out var c1) && c1.EventType == "turn.delta");
        Assert.False(crossLive.LiveEvents.TryRead(out _));

        using var crossBackfill = bus.Subscribe("s", new WorkerEventCursor(bus.Epoch, 0), crossClient);
        Assert.DoesNotContain(crossBackfill.BackfillEvents, e => e.EventType == "memorySaved");
        using var ownerBackfill = bus.Subscribe("s", new WorkerEventCursor(bus.Epoch, 0), owner);
        Assert.Contains(ownerBackfill.BackfillEvents, e => e.EventType == "memorySaved");
    }

    [Fact]
    public async Task R3_MemorySavedNotStreamedToCrossClientReadOnlyViewer_StoredTextIsUserOriginal()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var clientA = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var clientB = host.IssueDataToken("tenant-a", "client-b", "emp-jia");
        var admin = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");

        using (var on = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/cross-client-session-read", admin, new { enabled = true }))
            Assert.Equal(HttpStatusCode.OK, on.StatusCode);

        var sessionA = await host.CreateSessionAsync(clientA, title: "Memory audience");
        host.ModelClient.SetHandler((req, _, _) =>
        {
            if (!req.Messages.Any(m => m.Role == "tool"))
            {
                // Model collapses the user's line break into a space: allowed (whitespace-only normalization),
                // but what gets stored is the user's original span, line break included.
                return Task.FromResult(new CoreModelResponse(
                    string.Empty,
                    [new CoreToolCall("sm-a", "save_memory", WorkerTestHost.SaveMemoryArgs(req, "周报 先给结论"))],
                    new CoreModelUsage(5, 5)));
            }
            return Task.FromResult(new CoreModelResponse("ok", [], new CoreModelUsage(5, 5)));
        });

        using (var t = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionA}/turns", clientA, new { requestId = "req-aud-1", userText = "记住：周报\n先给结论" }))
            Assert.Equal(HttpStatusCode.Accepted, t.StatusCode);

        var ownerFrames = await host.ReadSseUntilAsync(clientA, sessionA, 0, f => f.EventType == "turn.completed");
        var saved = Assert.Single(ownerFrames, f => f.EventType == "memorySaved");
        using (var doc = JsonDocument.Parse(saved.DataJson))
            Assert.Equal("周报\n先给结论", doc.RootElement.GetProperty("content").GetString());

        var crossFrames = await host.ReadSseUntilAsync(clientB, sessionA, 0, f => f.EventType == "turn.completed");
        Assert.Contains(crossFrames, f => f.EventType == "turn.completed");
        Assert.DoesNotContain(crossFrames, f => f.EventType == "memorySaved");
    }

    [Fact]
    public void R1_ProductionRequiresConfiguredSigningKey_DevFallsBackToEphemeral()
    {
        var prod = new WorkerAuthOptions { RequireConfiguredSigningKey = true };
        var ex = Assert.Throws<InvalidOperationException>(prod.ValidateForStartup);
        Assert.Contains(WorkerAuthOptions.MissingSigningKeyCode, ex.Message);
        Assert.Throws<InvalidOperationException>(() => prod.SigningKeyBytes);

        prod.SigningKeyBytes = new byte[32];
        prod.ValidateForStartup();
        Assert.True(prod.HasConfiguredSigningKey);

        var dev = new WorkerAuthOptions();
        dev.ValidateForStartup();
        Assert.Equal(32, dev.SigningKeyBytes.Length);
        Assert.False(dev.HasConfiguredSigningKey);

        // AddLongeWorker fails fast for a production configuration without a key.
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Assert.Throws<InvalidOperationException>(() =>
            services.AddLongeWorker(o => o.Auth.RequireConfiguredSigningKey = true));
    }

    [Fact]
    public void R10_AdminTokenLifetimeCapEnforcedOnIssueAndValidate()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        var key = new byte[32];
        var capped = new JwtTokenService(new WorkerAuthOptions { SigningKeyBytes = key, MaxAdminTokenLifetime = TimeSpan.FromHours(1) }, clock);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            capped.IssueAdminPlaneToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a", TimeSpan.FromHours(2)));

        var ok = capped.IssueAdminPlaneToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a", TimeSpan.FromMinutes(30));
        Assert.True(capped.ValidateAdminPlaneToken(ok).IsValid);

        // A token signed with the same key by a laxer issuer (24h lifetime) is still refused by the capped validator.
        var lax = new JwtTokenService(new WorkerAuthOptions { SigningKeyBytes = key, MaxAdminTokenLifetime = TimeSpan.FromDays(2) }, clock);
        var longLived = lax.IssueAdminPlaneToken(WorkerAdminKind.PlatformOps, "ops-1", null, TimeSpan.FromHours(24));
        var refused = capped.ValidateAdminPlaneToken(longLived);
        Assert.False(refused.IsValid);
        Assert.Equal("ADMIN_TOKEN_LIFETIME_EXCEEDED", refused.ErrorCode);
    }
}
