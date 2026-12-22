using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Lifecycle;
using Longe.Worker.Policy;
using Longe.Worker.Routines;
using Longe.Worker.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.Worker.Tests;

// R-3, R-4, R-9, R-11, A-13a, A-13b, A-15, A-16: what happens when an account changes state, or a session is special,
// at the worst possible moment.
public sealed class LifecycleRaceTests
{
    private const string Tenant = WorkerScenario.Tenant;
    private const string Account = WorkerScenario.Account;

    private static async Task<WorkerScenario> InterceptedAsync()
    {
        var host = await WorkerTestHost.StartAsync(configureServices: InterceptedStore.Register);
        await host.SeedAccountAsync(Tenant, Account);
        return new WorkerScenario(host);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(WorkerScenario s, HttpMethod method, string path, object? body, string? token = null)
    {
        using var resp = await s.Host.SendAsync(method, path, token ?? s.DataToken, body);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private static Task<(HttpStatusCode Status, string Body)> AccountAsync(WorkerScenario s, string action) =>
        SendAsync(s, HttpMethod.Post, WorkerScenario.AdminPath($"accounts/{Account}/{action}"), new { }, s.AdminToken);

    private static async Task<string> ActiveRoutineAsync(WorkerScenario s, string? sessionId = null)
    {
        using var draft = await s.DataAsync(HttpMethod.Post, "/v1/routines/draft",
            new { name = "简报", promptText = "汇总", cronOrIntervalSeconds = 3600, jitterSeconds = 0, targetSessionId = sessionId }, HttpStatusCode.Created);
        var id = draft.RootElement.GetProperty("routine").GetProperty("routineId").GetString()!;
        var confirmed = await SendAsync(s, HttpMethod.Post, $"/v1/routines/{id}/confirm",
            new { payloadSha256 = draft.RootElement.GetProperty("confirmationCard").GetProperty("payloadSha256").GetString() });
        Assert.Equal(HttpStatusCode.OK, confirmed.Status);
        return id;
    }

    private static Task<IReadOnlyList<RoutineSlotExecutionSummary>> RunNextHourAsync(WorkerScenario s, int hour = 1) =>
        s.Host.RoutineService.ExecuteDueSlotsAsync(s.Host.Clock.GetUtcNow().AddHours(hour).AddMinutes(1));

    [Fact]
    public async Task R9_OffboardingFinishesEvenIfTheAdminDisconnects()
    {
        await using var s = await InterceptedAsync();
        await using var host = s.Host;
        var sessionId = await s.CreateSessionAsync();
        await SendAsync(s, HttpMethod.Post, "/v1/memories", new { content = "偏好" });

        using var gone = new CancellationTokenSource();
        InterceptedStore.Of(host).After = async (name, _) =>
        {
            if (name != "TransitionAccountAsync") return;
            gone.Cancel();
            await Task.Delay(300);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.SendAsync(HttpMethod.Post, WorkerScenario.AdminPath($"accounts/{Account}/offboard"), s.AdminToken, new { }, gone.Token));

        for (var i = 0; i < 100 && !(await s.AuditTextAsync()).Contains("account.offboard"); i++)
            await Task.Delay(50);
        Assert.Contains("account.offboard", await s.AuditTextAsync());
        Assert.Null(await host.Store.GetSessionByIdAsync(sessionId));
        Assert.Empty(await host.Store.ListMemoriesAsync(Tenant, "client-a", Account));
    }

    [Fact]
    public async Task R9_ACleanupThatNeverRanIsFinishedAtTheNextStart()
    {
        await using var s = await WorkerScenario.StartAsync();
        await s.CreateSessionAsync();
        await SendAsync(s, HttpMethod.Post, "/v1/memories", new { content = "偏好" });
        // The process died right after the state was stored.
        await s.Host.Store.TransitionAccountAsync(Tenant, Account, WorkerLifecycleAction.Offboard);

        var lifecycle = s.Host.Services.GetRequiredService<WorkerLifecycleService>();
        await lifecycle.ResumeUnfinishedTransitionsAsync();

        Assert.Empty(await s.Host.Store.ListSessionsForAccountAsync(Tenant, Account));
        Assert.Empty(await s.Host.Store.ListMemoriesAsync(Tenant, "client-a", Account));
        Assert.Contains("account.offboard", await s.AuditTextAsync());
        Assert.Empty(await s.Host.Store.ListAccountsWithUnfinishedTransitionAsync());
    }

    [Theory]
    [InlineData("CreateMemoryAsync")]
    [InlineData("CreateSessionAsync")]
    [InlineData("ForkSessionAsync")]
    [InlineData("CreateRoutineAsync")]
    [InlineData("CreatePersonalByokModelAsync")]
    public async Task R9_AWriteAuthorizedBeforeOffboardingCannotLandAfterThePurge(string storeCall)
    {
        await using var s = await InterceptedAsync();
        await using var host = s.Host;
        await SendAsync(s, HttpMethod.Put, WorkerScenario.AdminPath("policies/byok"), new { enabled = true, maxRequestsPerMinutePerAccount = 20 }, s.AdminToken);
        var source = await s.CreateSessionAsync();

        var reached = new TaskCompletionSource();
        var purged = new TaskCompletionSource();
        InterceptedStore.Of(host).Before = async (name, _) =>
        {
            if (name != storeCall) return;
            reached.TrySetResult();
            await purged.Task.WaitAsync(TimeSpan.FromSeconds(20));
        };
        var (path, body) = storeCall switch
        {
            "CreateMemoryAsync" => ("/v1/memories", (object)new { content = "迟到" }),
            "CreateSessionAsync" => ("/v1/sessions", new { title = "迟到" }),
            "ForkSessionAsync" => ($"/v1/sessions/{source}/fork", new { }),
            "CreateRoutineAsync" => ("/v1/routines/draft", new { name = "迟到", promptText = "p", cronOrIntervalSeconds = 3600 }),
            _ => ("/v1/byok", new { providerTemplate = "openai", modelName = "m", apiKey = "test-late-key" })
        };
        var write = SendAsync(s, HttpMethod.Post, path, body);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, (await AccountAsync(s, "offboard")).Status);
        purged.SetResult();

        Assert.True((int)(await write).Status is >= 400 and < 500, (await write).ToString());
        Assert.Empty(await host.Store.ListSessionsForAccountAsync(Tenant, Account));
        Assert.Empty(await host.Store.ListMemoriesAsync(Tenant, "client-a", Account));
        Assert.Empty(await host.Store.ListPersonalByokModelsForAccountAsync(Tenant, Account));
        Assert.Empty(await host.Store.ListRoutinesForAccountAsync(Tenant, "client-a", Account));
    }

    [Fact]
    public async Task R9_ASlotDueWhileASuspensionIsStillRunningOnlyPausesTheRoutine()
    {
        await using var s = await InterceptedAsync();
        await using var host = s.Host;
        var id = await ActiveRoutineAsync(s);
        var reached = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        InterceptedStore.Of(host).Before = async (name, _) =>
        {
            if (name != "PauseActiveRoutinesForAccountAsync") return;
            reached.TrySetResult();
            await go.Task.WaitAsync(TimeSpan.FromSeconds(20));
        };
        var suspend = AccountAsync(s, "suspend");
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var run = Assert.Single(await RunNextHourAsync(s));
        go.SetResult();
        await suspend;
        Assert.Equal(("disabled_inactive", 0, 0), (run.Status, run.ModelCalls, run.EnterpriseReads));
        Assert.Equal("paused", (await host.Store.GetRoutineByIdAsync(id))!.Status);

        await AccountAsync(s, "restore");
        var generation = (await host.Store.GetAccountAsync(Tenant, Account))!.AuthGeneration;
        var resumed = await SendAsync(s, HttpMethod.Post, $"/v1/routines/{id}/resume", new { }, host.IssueDataToken(Tenant, "client-a", Account, generation));
        Assert.Equal(HttpStatusCode.OK, resumed.Status);
    }

    [Fact]
    public async Task R3_ARoutineIntoAnIncognitoSessionSeesNoPersonalMemory()
    {
        await using var s = await WorkerScenario.StartAsync();
        await SendAsync(s, HttpMethod.Post, "/v1/memories", new { content = "MEMO-XYZ" });
        await ActiveRoutineAsync(s, await s.Host.CreateSessionAsync(s.DataToken, "无痕", incognito: true));
        s.Host.ModelClient.ClearCaptured();
        Assert.Equal("completed", Assert.Single(await RunNextHourAsync(s)).Status);
        Assert.DoesNotContain("MEMO-XYZ", Assert.Single(s.Host.ModelClient.CapturedRequests).SystemPrompt);
    }

    [Fact]
    public async Task S12_ARoutineDoesNotWriteIntoAnArchivedSession()
    {
        await using var s = await WorkerScenario.StartAsync();
        var sessionId = await s.CreateSessionAsync();
        await ActiveRoutineAsync(s, sessionId);
        await SendAsync(s, HttpMethod.Post, $"/v1/sessions/{sessionId}/archive", new { });
        Assert.Equal("completed", Assert.Single(await RunNextHourAsync(s)).Status);
        Assert.DoesNotContain(await s.Host.Store.GetEntriesAsync(sessionId, 0), e => e.Kind == "routine_result");
    }

    [Fact]
    public async Task R7_ATenantWithItsOwnAliasesCanRunRoutines()
    {
        await using var s = await WorkerScenario.StartAsync();
        var id = await ActiveRoutineAsync(s);
        async Task Put(string path, object body) =>
            Assert.True((int)(await SendAsync(s, HttpMethod.Put, WorkerScenario.AdminPath(path), body, s.AdminToken)).Status < 300, path);
        await Put("secrets/k", new { value = "test-key" });
        await Put("model-pool/providers/p1", new { templateId = "openai", displayName = "p", endpointUrl = "https://llm.example.com/v1", secretSlot = "k", enabled = true });
        await Put("model-pool/sources/s1", new { providerId = "p1", modelName = "m", egressTrustLevel = "internalOnly", effectiveMaxInputBytes = 400000 });
        await Put("model-pool/aliases/corp", new { displayName = "corp", sourceIds = new[] { "s1" } });

        Assert.Equal("completed", Assert.Single(await RunNextHourAsync(s)).Status);
        Assert.Equal("active", (await s.Host.Store.GetRoutineByIdAsync(id))!.Status);
    }

    [Fact]
    public async Task S14_AfterAnInterviewTheModelKnowsWhatItAsked()
    {
        await using var s = await WorkerScenario.StartAsync();
        var sessionId = await s.CreateSessionAsync();
        const string interview = "interview-with-a-long-identifier";
        s.ScriptSingleToolCall("ask_user", JsonSerializer.Serialize(new { interviewId = interview, question = "部署到哪里？", options = new[] { "华东", "华北" } }));
        await SendAsync(s, HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", new { requestId = "q1", userText = "部署" });
        await s.Host.ReadSseUntilAsync(s.DataToken, sessionId, 0, f => f.EventType == "turn.interviewRequired");
        s.Host.ModelClient.ClearCaptured();

        foreach (var choice in new[] { "华东", "华北" })
        {
            // A long id chosen by the model must not make two answers look like the same request.
            for (var i = 0; i < 100; i++)
            {
                var answer = await SendAsync(s, HttpMethod.Post, $"/v1/sessions/{sessionId}/interviews/{interview}/answer",
                    new { selectedOptions = new[] { choice }, continueTurn = true });
                Assert.DoesNotContain("REQUEST_CONFLICT", answer.Body);
                if ((int)answer.Status < 300) break;
                await Task.Delay(50);
            }
        }

        var messages = s.Host.ModelClient.CapturedRequests[0].Messages;
        Assert.Contains(messages, m => m.Role == "assistant" && m.Content.Contains("部署到哪里？") && m.Content.Contains("- 华北"));
        Assert.Contains(messages, m => m.Role == "user" && m.Content.Contains("华东"));
    }

    [Fact]
    public async Task R2_AfterACardIsDecidedTheModelKnowsTheOutcomeAsReferenceOnly()
    {
        await using var s = await WorkerScenario.StartAsync();
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await s.RegisterToolAsync("doc_write", mcp.Endpoint("/mcp/write-doc"), true);
        var sessionId = await s.CreateSessionAsync();
        var card = await s.RequestCardAsync(sessionId, "doc_write");
        using (var approved = await s.ApproveAsync(sessionId, card))
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);

        s.Host.ModelClient.ClearCaptured();
        s.Host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("好", [], new CoreModelUsage(1, 1))));
        await SendAsync(s, HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", new { requestId = "n2", userText = "写好了吗" });
        for (var i = 0; i < 100 && s.Host.ModelClient.CapturedRequests.Count == 0; i++)
            await Task.Delay(50);

        var reference = Assert.Single(s.Host.ModelClient.CapturedRequests[0].Messages, m => m.Content.Contains("<decision_result"));
        Assert.Contains("authoritative=\"false\"", reference.Content);
        Assert.Contains("doc_write", reference.Content);
        Assert.DoesNotContain("sourceSeq", reference.Content);
    }

    [Fact]
    public async Task R2_ConcurrentEventsReachEverySubscriberInOrder()
    {
        var bus = new WorkerEventBus();
        var audience = new WorkerEventAudience("t", "c", "a");
        for (var round = 0; round < 300; round++)
        {
            var session = $"s{round}";
            using var sub = bus.Subscribe(session, new WorkerEventCursor(null, 0), audience);
            using var start = new Barrier(2);
            await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                start.SignalAndWait();
                for (var i = 0; i < 50; i++) bus.Publish(session, "e", "{}");
            })));
            long last = 0;
            while (sub!.LiveEvents.TryRead(out var evt))
            {
                Assert.True(evt.EventSeq > last);
                last = evt.EventSeq;
            }
            Assert.Equal(100, last);
        }
    }
}
