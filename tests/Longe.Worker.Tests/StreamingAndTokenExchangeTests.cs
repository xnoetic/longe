using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Tests;

// A-2, S-2, R-2, R-8, D-88.
// Decoupled background turn execution across SSE disconnect & original login ticket expiry,
// real-time single-use enterprise token exchange, mid-turn revocation -> REAUTH_REQUIRED,
// SSE afterSeq Delta vs SnapshotResync, requestId idempotency, and explicit stop.
public sealed class StreamingAndTokenExchangeTests
{
    [Fact]
    public async Task A2_DisconnectAndLoginTicketExpiryDoNotStopTurn_SingleUseTokenExchangeAndCursorDeltaWork()
    {
        var step1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var corpProvider = new DelegateToolProvider(
            "corp-erp",
            [
                new ToolDescriptor("corp_step_1", "Step 1", false, SensitivityLevel.Internal, null, false),
                new ToolDescriptor("corp_step_2", "Step 2", false, SensitivityLevel.Internal, null, false)
            ],
            async (req, token, ct) =>
            {
                Assert.False(string.IsNullOrWhiteSpace(token));
                if (req.ToolName == "corp_step_1")
                {
                    step1Entered.TrySetResult();
                    await step1Release.Task.WaitAsync(ct);
                    return new RawToolInvocationOutput(true, "step-1-ok", "internal");
                }
                return new RawToolInvocationOutput(true, "step-2-ok", "internal");
            });

        await using var host = await WorkerTestHost.StartAsync(toolProviders: [corpProvider]);
        await host.SeedAccountAsync("tenant-a", "emp-jia", authGeneration: 3);

        // Issue a short-lived 2-minute client login ticket.
        var initialToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 3, lifetime: TimeSpan.FromMinutes(2));
        var sessionId = await host.CreateSessionAsync(initialToken, title: "Multi-step verification");

        var modelCalls = 0;
        host.ModelClient.SetHandler(async (req, onDelta, ct) =>
        {
            var n = Interlocked.Increment(ref modelCalls);
            if (n == 1)
                return new CoreModelResponse(string.Empty, [new CoreToolCall("c1", "corp_step_1", "{}")], new CoreModelUsage(10, 5));
            if (n == 2)
                return new CoreModelResponse(string.Empty, [new CoreToolCall("c2", "corp_step_2", "{}")], new CoreModelUsage(10, 5));

            await onDelta("all-steps-verified", ct);
            return new CoreModelResponse("all-steps-verified", [], new CoreModelUsage(12, 6));
        });

        using (var submit = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionId}/turns",
            initialToken,
            new { requestId = "req-a2-1", userText = "核对两步企业数据" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        }

        // Open SSE, read turn.started, then DISCONNECT SSE!
        var initialFrames = await host.ReadSseUntilAsync(initialToken, sessionId, afterSeq: 0, f => f.EventType == "turn.started");
        Assert.Contains(initialFrames, f => f.EventType == "cursor.attached" && f.DataJson.Contains("Delta"));
        var lastSeenCursor = initialFrames.Last(f => f.Id.HasValue).RawId!;

        await step1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Advance clock by 10 minutes so the original login ticket is now EXPIRED!
        host.Clock.Advance(TimeSpan.FromMinutes(10));
        using (var expiredCheck = await host.SendAsync(HttpMethod.Get, "/v1/sessions", initialToken))
            Assert.Equal(HttpStatusCode.Unauthorized, expiredCheck.StatusCode);

        // Release Step 1: background turn MUST continue and obtain fresh single-use tokens for Step 1 & Step 2.
        step1Release.TrySetResult();

        // User re-authenticates with a new login token and resumes SSE via the standard `Last-Event-ID` header
        // carrying the epoch-qualified cursor (R-2 §2); the stale `afterSeq=0` query is overridden by the header.
        var freshToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 3, lifetime: TimeSpan.FromMinutes(10));
        var resumedFrames = await host.ReadSseUntilAsync(freshToken, sessionId, "0", f => f.EventType == "turn.completed", lastEventId: lastSeenCursor);

        Assert.Contains(resumedFrames, f => f.EventType == "cursor.attached" && f.DataJson.Contains("Delta"));
        Assert.DoesNotContain(resumedFrames, f => f.EventType == "turn.started"); // No duplicate replay of seen frame!
        Assert.Equal(2, resumedFrames.Count(f => f.EventType == "turn.tool"));
        Assert.Contains(resumedFrames, f => f.EventType == "turn.completed" && f.DataJson.Contains("all-steps-verified"));

        // Verify two distinct single-use tokens were exchanged (one per enterprise tool call, matching authGeneration=3).
        Assert.Equal(2, host.TokenExchange.Calls.Count);
        Assert.All(host.TokenExchange.Calls, c =>
        {
            Assert.Equal("tenant-a", c.TenantId);
            Assert.Equal("emp-jia", c.AccountId);
            Assert.Equal(3, c.AuthGeneration);
        });
        Assert.Equal(2, corpProvider.Invocations.Count);
        Assert.NotEqual(corpProvider.Invocations[0].DelegatedSingleUseToken, corpProvider.Invocations[1].DelegatedSingleUseToken);

        // Idempotent requestId replay returns 200 with wasIdempotentReplay=true and does NOT re-run the model.
        var callsBeforeReplay = modelCalls;
        using (var replayResp = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionId}/turns",
            freshToken,
            new { requestId = "req-a2-1", userText = "核对两步企业数据" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(replayResp))
        {
            Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);
            Assert.True(doc.RootElement.GetProperty("wasIdempotentReplay").GetBoolean());
            Assert.Equal("completed", doc.RootElement.GetProperty("status").GetString());
        }
        Assert.Equal(callsBeforeReplay, modelCalls);

        // Conflicting payload under the same requestId returns 409 REQUEST_CONFLICT.
        using (var conflictResp = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionId}/turns",
            freshToken,
            new { requestId = "req-a2-1", userText = "篡改后的不同内容" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(conflictResp))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
            Assert.Equal("REQUEST_CONFLICT", doc.RootElement.GetProperty("errorCode").GetString());
        }
    }

    [Fact]
    public async Task A2_MidTurnEnterpriseRevocationPausesWithReauthRequiredPreservingCompletedSteps()
    {
        var corpProvider = new DelegateToolProvider(
            "corp-erp",
            [
                new ToolDescriptor("corp_step_1", "Step 1", false, SensitivityLevel.Internal, null, false),
                new ToolDescriptor("corp_step_2", "Step 2", false, SensitivityLevel.Internal, null, false)
            ],
            (_, _, _) => Task.FromResult(new RawToolInvocationOutput(true, "step-1-completed-data", "internal")));

        await using var host = await WorkerTestHost.StartAsync(toolProviders: [corpProvider]);
        await host.SeedAccountAsync("tenant-a", "emp-jia");

        var token = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var sessionId = await host.CreateSessionAsync(token);

        var step = 0;
        host.ModelClient.SetHandler((_, _, _) =>
        {
            var n = Interlocked.Increment(ref step);
            if (n == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("c1", "corp_step_1", "{}")], new CoreModelUsage(5, 5)));

            // Simulate enterprise revoking Jia's permission before step 2!
            host.TokenExchange.RevokeAccount("tenant-a", "emp-jia");
            return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("c2", "corp_step_2", "{}")], new CoreModelUsage(5, 5)));
        });

        using (var submit = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionId}/turns",
            token,
            new { requestId = "req-revoke-1", userText = "连续调用两步企业工具" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        }

        var frames = await host.ReadSseUntilAsync(token, sessionId, afterSeq: 0, f => f.EventType == "turn.reauthRequired");
        var reauthFrame = frames.Single(f => f.EventType == "turn.reauthRequired");
        Assert.Contains("REAUTH_REQUIRED", reauthFrame.DataJson);
        Assert.Contains("需重新登录后继续", reauthFrame.DataJson);

        // Step 1 ran once and is durably preserved; Step 2 NEVER ran (no service account fallback!).
        Assert.Single(corpProvider.Invocations);
        Assert.Equal("corp_step_1", corpProvider.Invocations[0].Request.ToolName);

        using var detailResp = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionId}", token);
        using var doc = await WorkerTestHost.ParseJsonAsync(detailResp);
        var kinds = doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("kind").GetString()).ToArray();
        Assert.Contains("tool_result", kinds);
        Assert.Contains("turn_reauth_required", kinds);
    }

    [Fact]
    public async Task A2_ExplicitStopCancelsRunningTurnAndSnapshotResyncTriggersWhenCursorOutOfWindow()
    {
        var modelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = await WorkerTestHost.StartAsync(maxBufferedEventsPerSession: 2);
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var token = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var sessionId = await host.CreateSessionAsync(token);

        host.ModelClient.SetHandler(async (_, onDelta, ct) =>
        {
            await onDelta("chunk-1", ct);
            await onDelta("chunk-2", ct);
            await onDelta("chunk-3", ct);
            modelEntered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new CoreModelResponse("never", [], new CoreModelUsage(1, 1));
        });

        using (var submit = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionId}/turns",
            token,
            new { requestId = "req-stop-1", userText = "长任务" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        }

        await modelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Explicit stop cancels the background turn cleanly.
        using (var stopResp = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/stop", token))
        using (var doc = await WorkerTestHost.ParseJsonAsync(stopResp))
        {
            Assert.Equal(HttpStatusCode.OK, stopResp.StatusCode);
            Assert.True(doc.RootElement.GetProperty("stopped").GetBoolean());
            Assert.Equal("stopped", doc.RootElement.GetProperty("status").GetString());
        }

        // Because MaxBufferedEventsPerSession=2 and >=5 events were published (started + 3 deltas + stopped),
        // attaching with afterSeq=0 (behind retained window) OR afterSeq=999 (ahead of head) triggers SnapshotResync!
        var resyncBehind = await host.ReadSseUntilAsync(token, sessionId, afterSeq: 0, f => f.EventType == "snapshot.resync");
        Assert.Single(resyncBehind);
        Assert.Contains("SnapshotResync", resyncBehind[0].DataJson);
        Assert.Contains("turn_stopped", resyncBehind[0].DataJson);

        var resyncAhead = await host.ReadSseUntilAsync(token, sessionId, afterSeq: 999, f => f.EventType == "snapshot.resync");
        Assert.Single(resyncAhead);
        Assert.Contains("SnapshotResync", resyncAhead[0].DataJson);
    }
}
