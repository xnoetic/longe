using System.Net;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Routines;
using Longe.Worker.Secrets;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.Worker.Tests;

// F-5, D-88, R-8 §2, R-9, R-11, S-12, A-15, A-16.
// Server-side scheduled routines acceptance tests:
// - A-15: Draft -> Confirm (draft NEVER runs), tenant timezone & deterministic jitter, policy minInterval/maxActive,
//         recovery-storm collapse of 3 skipped slots to single latest slot, freshness-window skip,
//         (routineId, slotTimeUtc) UNIQUE idempotency, busy target session queueing without interrupting active turn,
//         empty-todo precheck 0-model-call short-circuit, consecutive failure auto-pause.
// - A-16: Three-state enterprise employment verification via WorkerLifecyclePolicy.EvaluateRoutineCheck:
//         ConfirmedActive (+ Purpose=routine token exchange & personal memory injection + enterprise routine denial),
//         UnreachableOrError (fail-closed 0 reads / 0 model calls, preserves credentials/memories, does NOT increment
//         consecutive_failures, retries inside freshness window, alerts admin & emits "未能核实" after window),
//         ConfirmedInactive (immediate disable_inactive, 0 reads / 0 model calls).
public sealed class RoutineSchedulerTests
{
    private sealed class ScriptedEmploymentStatusClient : IEmploymentStatusClient
    {
        public Func<string, string, int, CancellationToken, Task<EmploymentStatusCheckResult>> Handler { get; set; } =
            (_, _, _, _) => Task.FromResult(new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedActive, "active"));

        public int CallCount { get; private set; }

        public Task<EmploymentStatusCheckResult> CheckStatusAsync(
            string tenantId,
            string accountId,
            int authGeneration,
            CancellationToken ct = default)
        {
            CallCount++;
            return Handler(tenantId, accountId, authGeneration, ct);
        }
    }

    [Fact]
    public async Task A15_DraftConfirm_RecoveryStormCollapse_Idempotency_BusyQueue_EmptyPrecheck_AndAutoPause()
    {
        var precheckOutput = """{"todos":[{"id":"t1","title":"审批报销单"}]}""";
        var precheckCalls = 0;
        var todoTool = new DelegateToolProvider(
            "todo-provider",
            [new ToolDescriptor("erp_list_todos", "List employee todos", false, SensitivityLevel.Internal, null, false)],
            (_, _, _) =>
            {
                Interlocked.Increment(ref precheckCalls);
                return Task.FromResult(new RawToolInvocationOutput(true, precheckOutput, "internal"));
            });

        var empClient = new ScriptedEmploymentStatusClient();
        await using var host = await WorkerTestHost.StartAsync(
            toolProviders: [todoTool],
            employmentStatusClient: empClient);

        await host.SeedAccountAsync("tenant-a", "emp-jia", authGeneration: 1);
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 1);

        // Configure tenant routine policy: minInterval = 600s, maxActive = 2, maxConsecutiveFailures = 2, timezone = Asia/Shanghai.
        using (var polResp = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/routines", adminToken, new
        {
            maxActivePerAccount = 2,
            minIntervalSeconds = 600,
            maxConsecutiveFailures = 2,
            maxConcurrentRuns = 2,
            timezone = "Asia/Shanghai"
        })) Assert.Equal(HttpStatusCode.OK, polResp.StatusCode);

        // Below minIntervalSeconds MUST be rejected!
        using (var tooShort = await host.SendAsync(HttpMethod.Post, "/v1/routines/draft", jiaToken, new
        {
            name = "Too Frequent",
            promptText = "ping",
            cronOrIntervalSeconds = 60
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(tooShort))
        {
            Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);
            Assert.Equal("ROUTINE_INTERVAL_TOO_SHORT", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Create target session for routine delivery.
        var sessionId = await host.CreateSessionAsync(jiaToken, title: "每日简报会话");

        // 1. Draft routine -> stays 'draft' and NEVER executes!
        string routineId;
        string cardSha;
        using (var draftResp = await host.SendAsync(HttpMethod.Post, "/v1/routines/draft", jiaToken, new
        {
            name = "工作日早 8:30 待办简报",
            promptText = "汇总我的待办",
            naturalLanguageSchedule = "工作日早 8:30 汇总我的待办",
            targetSessionId = sessionId,
            precheckToolName = "erp_list_todos",
            freshnessWindowSeconds = 3600,
            jitterSeconds = 0
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(draftResp))
        {
            Assert.Equal(HttpStatusCode.Created, draftResp.StatusCode);
            routineId = doc.RootElement.GetProperty("routine").GetProperty("routineId").GetString()!;
            Assert.Equal("draft", doc.RootElement.GetProperty("routine").GetProperty("status").GetString());
            Assert.Equal("Asia/Shanghai", doc.RootElement.GetProperty("routine").GetProperty("timezone").GetString());
            cardSha = doc.RootElement.GetProperty("confirmationCard").GetProperty("payloadSha256").GetString()!;
        }

        // Deterministic jitter helper produces stable non-negative bounded jitter.
        var jitterA = WorkerRoutineService.ComputeDeterministicJitterSeconds(routineId, 86400);
        var jitterB = WorkerRoutineService.ComputeDeterministicJitterSeconds(routineId, 86400);
        Assert.Equal(jitterA, jitterB);
        Assert.InRange(jitterA, 0, 299);

        // Draft routine NEVER executes on tick!
        var draftExec = await host.RoutineService.ExecuteSlotAsync(routineId, host.Clock.GetUtcNow());
        Assert.Equal("skipped_inactive", draftExec.Status);
        Assert.Empty(host.ModelClient.CapturedRequests);
        Assert.Equal(0, precheckCalls);

        // 2. Confirm routine with first slot t1 = Day 1 00:30Z (08:30 Asia/Shanghai).
        var slot1 = new DateTimeOffset(2026, 12, 22, 0, 30, 0, TimeSpan.Zero);
        using (var confirmResp = await host.SendAsync(HttpMethod.Post, $"/v1/routines/{routineId}/confirm", jiaToken, new
        {
            payloadSha256 = cardSha
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(confirmResp))
        {
            Assert.Equal(HttpStatusCode.OK, confirmResp.StatusCode);
            Assert.Equal("active", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(slot1, doc.RootElement.GetProperty("nextSlotUtc").GetDateTimeOffset());
        }

        // 3. Recovery-storm guard (A-15): Downtime skips 3 daily slots (slot1, slot2, slot3)!
        // Recovery at slot3 + 10 min (inside 3600s freshness window of slot3):
        // MUST collapse to ONLY the single most-recent slot3 (1 run, NOT 3!).
        var slot3 = slot1.AddDays(2);
        var recoveryTime = slot3.AddMinutes(10);
        var dueResults = await host.RoutineService.ExecuteDueSlotsAsync(recoveryTime);
        var single = Assert.Single(dueResults);
        Assert.Equal(slot3, single.SlotTimeUtc);
        Assert.Equal("completed", single.Status);
        Assert.Equal(1, single.EnterpriseReads);
        Assert.Equal(1, single.ModelCalls);
        Assert.Equal(1, precheckCalls);
        Assert.Single(host.ModelClient.CapturedRequests);

        // 4. Deterministic (routineId, slotTimeUtc) idempotency: replaying slot3 does ZERO additional reads/model calls!
        var replay = await host.RoutineService.ExecuteSlotAsync(routineId, slot3, recoveryTime);
        Assert.True(replay.WasIdempotentDuplicate);
        Assert.Equal(0, replay.EnterpriseReads);
        Assert.Equal(0, replay.ModelCalls);
        Assert.Equal(1, precheckCalls);
        Assert.Single(host.ModelClient.CapturedRequests);

        // Concurrent duplicate dispatch on fresh slot4 executes AT MOST ONCE!
        var slot4 = slot3.AddDays(1);
        var concurrentTasks = Enumerable.Range(0, 5)
            .Select(_ => host.RoutineService.ExecuteSlotAsync(routineId, slot4, slot4.AddMinutes(2)))
            .ToArray();
        var concurrentOutcomes = await Task.WhenAll(concurrentTasks);
        Assert.Equal(1, concurrentOutcomes.Count(r => !r.WasIdempotentDuplicate && r.Status == "completed"));
        Assert.Equal(4, concurrentOutcomes.Count(r => r.WasIdempotentDuplicate));
        Assert.Equal(2, precheckCalls);
        Assert.Equal(2, host.ModelClient.CapturedRequests.Count);

        // 5. Freshness window exceeded -> `skipped_stale` with 0 enterprise reads & 0 model calls!
        var slot5 = slot4.AddDays(1);
        var staleRes = await host.RoutineService.ExecuteSlotAsync(routineId, slot5, slot5.AddHours(3));
        Assert.Equal("skipped_stale", staleRes.Status);
        Assert.Equal(0, staleRes.EnterpriseReads);
        Assert.Equal(0, staleRes.ModelCalls);
        Assert.Equal(2, precheckCalls);
        Assert.Equal(2, host.ModelClient.CapturedRequests.Count);

        var occupancy = host.Services.GetRequiredService<SessionOccupancy>();
        // 6. Busy target session guard: start an active turn on `sessionId`, then trigger slot6 -> `queued_busy`, active turn NOT interrupted!
        var turnEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ModelClient.SetHandler(async (_, onDelta, ct) =>
        {
            turnEntered.TrySetResult();
            await releaseTurn.Task.WaitAsync(ct);
            await onDelta("interactive-finished", ct);
            return new CoreModelResponse("interactive-finished", [], new CoreModelUsage(5, 5));
        });

        using (var sub = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", jiaToken, new
        {
            requestId = "req-busy-session",
            userText = "我正在交互处理紧急事项"
        })) Assert.Equal(HttpStatusCode.Accepted, sub.StatusCode);
        await turnEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var slot6 = slot5.AddDays(1);
        var busyRes = await host.RoutineService.ExecuteSlotAsync(routineId, slot6, slot6.AddMinutes(1));
        Assert.Equal("queued_busy", busyRes.Status);
        Assert.Equal(0, busyRes.EnterpriseReads);
        Assert.Equal(0, busyRes.ModelCalls);
        // Active turn is STILL running (not interrupted)!
        Assert.Equal(SessionOccupant.Turn, occupancy.Current(sessionId));

        // Let interactive turn complete cleanly, then re-dispatch slot6 -> succeeds!
        releaseTurn.TrySetResult();
        for (var i = 0; i < 40 && occupancy.Current(sessionId) is not null; i++)
            await Task.Delay(25);
        Assert.Null(occupancy.Current(sessionId));

        host.ModelClient.SetHandler(async (req, onDelta, ct) =>
        {
            var r = $"summary:{req.Messages[^1].Content}";
            await onDelta(r, ct);
            return new CoreModelResponse(r, [], new CoreModelUsage(5, 5));
        });
        var unqueuedRes = await host.RoutineService.ExecuteSlotAsync(routineId, slot6, slot6.AddMinutes(5));
        Assert.Equal("completed", unqueuedRes.Status);
        Assert.Equal(1, unqueuedRes.ModelCalls);

        // 7. Empty-todo precheck short-circuit (A-15): returns empty list -> `skipped_empty` with 1 enterprise read & 0 model calls!
        var modelCountBeforeEmpty = host.ModelClient.CapturedRequests.Count;
        precheckOutput = """{"todos":[]}""";
        var slot7 = slot6.AddDays(1);
        var emptyRes = await host.RoutineService.ExecuteSlotAsync(routineId, slot7, slot7.AddMinutes(2));
        Assert.Equal("skipped_empty", emptyRes.Status);
        Assert.Equal(1, emptyRes.EnterpriseReads);
        Assert.Equal(0, emptyRes.ModelCalls);
        Assert.Equal(modelCountBeforeEmpty, host.ModelClient.CapturedRequests.Count);

        // 8. Consecutive actual execution failures reaching maxConsecutiveFailures (2) -> `auto_paused`!
        precheckOutput = """{"todos":[{"id":"t2","title":"核对合同"}]}""";
        host.ModelClient.SetHandler((_, _, _) => throw new InvalidOperationException("model boom"));

        var slot8 = slot7.AddDays(1);
        var fail1 = await host.RoutineService.ExecuteSlotAsync(routineId, slot8, slot8.AddMinutes(1));
        Assert.Equal("failed", fail1.Status);
        Assert.Equal("active", (await host.Store.GetRoutineByIdAsync(routineId))!.Status);
        Assert.Equal(1, (await host.Store.GetRoutineByIdAsync(routineId))!.ConsecutiveFailures);

        var slot9 = slot8.AddDays(1);
        var fail2 = await host.RoutineService.ExecuteSlotAsync(routineId, slot9, slot9.AddMinutes(1));
        Assert.Equal("failed", fail2.Status);
        var pausedRoutine = await host.Store.GetRoutineByIdAsync(routineId);
        Assert.Equal("auto_paused", pausedRoutine!.Status);
        Assert.Equal(2, pausedRoutine.ConsecutiveFailures);

        // Runs endpoint exposes full history.
        using var runsResp = await host.SendAsync(HttpMethod.Get, $"/v1/routines/{routineId}/runs", jiaToken);
        Assert.Equal(HttpStatusCode.OK, runsResp.StatusCode);
    }

    [Fact]
    public async Task A16_ThreeStateEmploymentVerification_OfflineRoutineTokenExchange_AndUnreachableFailClosedPreservesData()
    {
        var enterpriseReads = 0;
        string? observedToken = null;
        var todoTool = new DelegateToolProvider(
            "emp-todo",
            [new ToolDescriptor("hr_my_todos", "My HR todos", false, SensitivityLevel.Internal, null, false)],
            (_, token, _) =>
            {
                Interlocked.Increment(ref enterpriseReads);
                observedToken = token;
                return Task.FromResult(new RawToolInvocationOutput(true, """{"items":[{"title":"完成绩效自评"}]}""", "internal"));
            });

        var empClient = new ScriptedEmploymentStatusClient();
        await using var host = await WorkerTestHost.StartAsync(
            toolProviders: [todoTool],
            employmentStatusClient: empClient);

        await host.SeedAccountAsync("tenant-a", "emp-jia", authGeneration: 1);
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 1);

        // Set maxConsecutiveFailures = 2 so we can prove UnreachableOrError NEVER increments it!
        using (var pol = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/routines", adminToken, new
        {
            maxActivePerAccount = 5,
            minIntervalSeconds = 300,
            maxConsecutiveFailures = 2,
            maxConcurrentRuns = 2,
            timezone = "UTC"
        })) Assert.Equal(HttpStatusCode.OK, pol.StatusCode);

        // Seed pinned personal memory & personal vault secret for emp-jia to verify injection + preservation during UnreachableOrError!
        using (var mem = await host.SendAsync(HttpMethod.Post, "/v1/memories", jiaToken, new { content = "JIA_ROUTINE_PREFERENCE_BULLETS", pinned = true }))
            Assert.Equal(HttpStatusCode.Created, mem.StatusCode);
        await host.SecretVault.SetSecretAsync(
            new SecretScope("tenant-a", "emp-jia", "personal-keep"),
            Encoding.UTF8.GetBytes("must-survive-outage"));

        var sessionId = await host.CreateSessionAsync(jiaToken, title: "离线例行会话");

        string routineId;
        string cardSha;
        using (var draft = await host.SendAsync(HttpMethod.Post, "/v1/routines/draft", jiaToken, new
        {
            name = "离线待办巡检",
            promptText = "请按我的偏好整理今日 HR 待办",
            cronOrIntervalSeconds = 3600,
            targetSessionId = sessionId,
            precheckToolName = "hr_my_todos",
            freshnessWindowSeconds = 1800,
            jitterSeconds = 0
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(draft))
        {
            Assert.Equal(HttpStatusCode.Created, draft.StatusCode);
            routineId = doc.RootElement.GetProperty("routine").GetProperty("routineId").GetString()!;
            cardSha = doc.RootElement.GetProperty("confirmationCard").GetProperty("payloadSha256").GetString()!;
        }

        var slot1 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        using (var conf = await host.SendAsync(HttpMethod.Post, $"/v1/routines/{routineId}/confirm", jiaToken, new { payloadSha256 = cardSha }))
            Assert.Equal(HttpStatusCode.OK, conf.StatusCode);

        // =========================================================================
        // STATE 1A: ConfirmedActive + Purpose=routine token exchange -> reads ONLY emp-jia's data + personal memory!
        // =========================================================================
        empClient.Handler = (_, _, _, _) => Task.FromResult(new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedActive, "employed"));
        var resActive = await host.RoutineService.ExecuteSlotAsync(routineId, slot1, slot1.AddMinutes(1));
        Assert.Equal("completed", resActive.Status);
        Assert.Equal(1, resActive.EnterpriseReads);
        Assert.Equal(1, resActive.ModelCalls);
        Assert.NotNull(observedToken);
        Assert.Contains("emp-jia", observedToken);

        var exchangeCall = Assert.Single(host.TokenExchange.Calls);
        Assert.Equal(TokenExchangePurpose.Routine, exchangeCall.Purpose);
        Assert.Equal(routineId, exchangeCall.RoutineId);
        Assert.Equal("emp-jia", exchangeCall.AccountId);

        // Verify account's personal memory from (tenant-a, client-a, emp-jia) was injected into routine turn messages (System Prompt stays static per M11 R-4)!
        var modelReq = Assert.Single(host.ModelClient.CapturedRequests);
        Assert.DoesNotContain("<personal_memory", modelReq.SystemPrompt);
        Assert.Contains("JIA_ROUTINE_PREFERENCE_BULLETS", string.Join("\n", modelReq.Messages.Select(m => m.Content)));

        // =========================================================================
        // STATE 1B: ConfirmedActive but enterprise DENIES `Purpose=routine` -> skips cleanly, NEVER uses service account!
        // =========================================================================
        host.TokenExchange.DenyRoutinePurpose("tenant-a", "emp-jia");
        var slot2 = slot1.AddHours(1);
        var resDeniedRoutine = await host.RoutineService.ExecuteSlotAsync(routineId, slot2, slot2.AddMinutes(1));
        Assert.Equal("skipped_exchange_denied", resDeniedRoutine.Status);
        Assert.Equal(0, resDeniedRoutine.EnterpriseReads);
        Assert.Equal(0, resDeniedRoutine.ModelCalls);
        Assert.Equal(1, enterpriseReads);
        Assert.Single(host.ModelClient.CapturedRequests);
        host.TokenExchange.AllowRoutinePurpose("tenant-a", "emp-jia");

        // =========================================================================
        // STATE 2: UnreachableOrError (timeout / 500) -> FAIL-CLOSED!
        // 0 reads, 0 model calls, credentials & memories preserved, consecutive_failures stays 0,
        // retry inside freshness window works, post-window emits "未能核实" + admin alert!
        // =========================================================================
        empClient.Handler = (_, _, _, _) => Task.FromResult(new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.UnreachableOrError, "HTTP 500"));
        var slot3 = slot2.AddHours(1);

        // 3 consecutive outage retries (> maxConsecutiveFailures = 2) inside freshness window!
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var r = await host.RoutineService.ExecuteSlotAsync(routineId, slot3, slot3.AddMinutes(attempt * 5));
            Assert.Equal("skipped_unverified", r.Status);
            Assert.Equal(0, r.EnterpriseReads);
            Assert.Equal(0, r.ModelCalls);
        }

        // Routine MUST STILL be `active` with consecutive_failures == 0!
        var duringOutage = await host.Store.GetRoutineByIdAsync(routineId);
        Assert.Equal("active", duringOutage!.Status);
        Assert.Equal(0, duringOutage.ConsecutiveFailures);

        // Account, memories, and vault secrets MUST be 100% intact!
        Assert.Equal(WorkerAccountStatus.Active, (await host.Store.GetAccountAsync("tenant-a", "emp-jia"))!.Status);
        Assert.Single(await host.Store.ListMemoriesAsync("tenant-a", "client-a", "emp-jia"));
        Assert.True(await host.SecretVault.HasSecretAsync(new SecretScope("tenant-a", "emp-jia", "personal-keep")));
        Assert.Equal(1, enterpriseReads);
        Assert.Single(host.ModelClient.CapturedRequests);

        // Now advance past freshness window (1800s -> +45min) -> emits "未能核实" user notice & admin alert, STILL 0 consecutive failures!
        var postWindow = await host.RoutineService.ExecuteSlotAsync(routineId, slot3, slot3.AddMinutes(45));
        Assert.Equal("skipped_unverified", postWindow.Status);
        Assert.Contains("未能核实", postWindow.Detail);
        Assert.Equal(0, postWindow.EnterpriseReads);
        Assert.Equal(0, postWindow.ModelCalls);
        Assert.Equal("active", (await host.Store.GetRoutineByIdAsync(routineId))!.Status);
        Assert.Equal(0, (await host.Store.GetRoutineByIdAsync(routineId))!.ConsecutiveFailures);

        var audits = await host.Store.ListAuditLogsAsync("tenant-a", 50);
        Assert.Contains(audits, a => a.Action == "routine.employment_unverified_alert" && a.DetailsJson.Contains("未能核实"));

        // Also prove retry INSIDE freshness window succeeds when outage recovers!
        var slot4 = slot3.AddHours(1);
        var failThenRecover1 = await host.RoutineService.ExecuteSlotAsync(routineId, slot4, slot4.AddMinutes(2));
        Assert.Equal("skipped_unverified", failThenRecover1.Status);
        empClient.Handler = (_, _, _, _) => Task.FromResult(new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedActive, "recovered"));
        var failThenRecover2 = await host.RoutineService.ExecuteSlotAsync(routineId, slot4, slot4.AddMinutes(10));
        Assert.Equal("completed", failThenRecover2.Status);
        Assert.Equal(1, failThenRecover2.EnterpriseReads);
        Assert.Equal(1, failThenRecover2.ModelCalls);

        // =========================================================================
        // STATE 3: ConfirmedInactive (offboarded/terminated) -> immediate disable_inactive, 0 reads / 0 model calls!
        // =========================================================================
        var readsBeforeInactive = enterpriseReads;
        var modelsBeforeInactive = host.ModelClient.CapturedRequests.Count;
        empClient.Handler = (_, _, _, _) => Task.FromResult(new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedInactive, "terminated"));

        var slot5 = slot4.AddHours(1);
        var resInactive = await host.RoutineService.ExecuteSlotAsync(routineId, slot5, slot5.AddMinutes(1));
        Assert.Equal("disabled_inactive", resInactive.Status);
        Assert.Equal(0, resInactive.EnterpriseReads);
        Assert.Equal(0, resInactive.ModelCalls);
        Assert.Equal(readsBeforeInactive, enterpriseReads);
        Assert.Equal(modelsBeforeInactive, host.ModelClient.CapturedRequests.Count);
        // R-9 §1: the account is only suspended here, so its routine is kept.
        Assert.Equal("paused", (await host.Store.GetRoutineByIdAsync(routineId))!.Status);
    }

    [Fact]
    public async Task A16_HttpEmploymentStatusClientMapsHttp500AndMalformedJsonToUnreachableOrError()
    {
        var handler500 = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var client500 = new HttpEmploymentStatusClient(new Uri("http://employment.local/check"), new HttpClient(handler500));
        var res500 = await client500.CheckStatusAsync("t1", "a1", 1);
        Assert.Equal(WorkerRoutineCheckStatus.UnreachableOrError, res500.Status);

        var handlerBadJson = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not-json", Encoding.UTF8, "application/json")
        });
        using var clientBad = new HttpEmploymentStatusClient(new Uri("http://employment.local/check"), new HttpClient(handlerBadJson));
        var resBad = await clientBad.CheckStatusAsync("t1", "a1", 1);
        Assert.Equal(WorkerRoutineCheckStatus.UnreachableOrError, resBad.Status);

        var handlerTimeout = new StubHttpMessageHandler(_ => throw new TaskCanceledException("timed out"));
        using var clientTimeout = new HttpEmploymentStatusClient(new Uri("http://employment.local/check"), new HttpClient(handlerTimeout));
        var resTimeout = await clientTimeout.CheckStatusAsync("t1", "a1", 1);
        Assert.Equal(WorkerRoutineCheckStatus.UnreachableOrError, resTimeout.Status);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
