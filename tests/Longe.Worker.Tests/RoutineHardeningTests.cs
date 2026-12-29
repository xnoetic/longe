using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Longe.Worker.Routines;
using Longe.Worker.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Longe.Worker.Tests;

// F-5, S-12, R-1, R-2 §3, R-9, R-11, A-15, A-16: regressions found while re-reviewing scheduled routines.
public sealed class RoutineHardeningTests
{
    private const string Tenant = "tenant-a";
    private const string Client = "client-a";
    private const string Account = "emp-jia";

    private sealed class FakeEmployment : IEmploymentStatusClient
    {
        public volatile WorkerRoutineCheckStatus Status = WorkerRoutineCheckStatus.ConfirmedActive;
        public int Calls;

        public Task<EmploymentStatusCheckResult> CheckStatusAsync(string tenantId, string accountId, int authGeneration, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new EmploymentStatusCheckResult(Status, "probe http://hr.internal:8443"));
        }
    }

    private static DelegateToolProvider Tool(string name, bool write, Func<Task<string>> body) =>
        new($"provider-{name}",
            [new ToolDescriptor(name, name, write, SensitivityLevel.Internal, write ? new ToolWriteContract(false, true, true) : null, false)],
            async (_, _, _) => new RawToolInvocationOutput(true, await body(), "internal"));

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(
        WorkerTestHost host, HttpMethod method, string path, string token, object? body = null)
    {
        using var resp = await host.SendAsync(method, path, token, body);
        using var doc = await WorkerTestHost.ParseJsonAsync(resp);
        return (resp.StatusCode, doc.RootElement.Clone());
    }

    private static async Task<string> TokenAsync(WorkerTestHost host, string tenant = Tenant, string client = Client, string account = Account)
    {
        await host.SeedAccountAsync(tenant, account, authGeneration: 1);
        return host.IssueDataToken(tenant, client, account, authGeneration: 1);
    }

    private static async Task SetPolicyAsync(WorkerTestHost host, object policy, string tenant = Tenant)
    {
        var admin = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin", tenant);
        var (status, body) = await CallAsync(host, HttpMethod.Put, $"/admin/v1/tenants/{tenant}/policies/routines", admin, policy);
        Assert.True(status == HttpStatusCode.OK, body.ToString());
    }

    private static async Task<(string Id, string Sha)> DraftAsync(WorkerTestHost host, string token, object body)
    {
        var (status, json) = await CallAsync(host, HttpMethod.Post, "/v1/routines/draft", token, body);
        Assert.True(status == HttpStatusCode.Created, json.ToString());
        return (json.GetProperty("routine").GetProperty("routineId").GetString()!,
            json.GetProperty("confirmationCard").GetProperty("payloadSha256").GetString()!);
    }

    private static async Task<string> CreateActiveAsync(WorkerTestHost host, string token, object body)
    {
        var (id, sha) = await DraftAsync(host, token, body);
        var (status, json) = await CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/confirm", token, new { payloadSha256 = sha });
        Assert.True(status == HttpStatusCode.OK, json.ToString());
        return id;
    }

    private static object Hourly(string name = "n", string? tool = null, string? session = null, int freshness = 3600) => new
    {
        name,
        promptText = "p",
        cronOrIntervalSeconds = 3600,
        jitterSeconds = 0,
        precheckToolName = tool,
        targetSessionId = session,
        freshnessWindowSeconds = freshness
    };

    private static async Task<WorkerRoutineRecord> GetAsync(WorkerTestHost host, string id) =>
        (await host.Store.GetRoutineByIdAsync(id))!;

    // --- schedule text, zone and confirmation card (S-12, R-2 §3, R-11) ---

    [Fact]
    public async Task S12_ScheduleKeepsTimeWeekdaysAndZone_AndCardCarriesTheActualNextRun()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var token = await TokenAsync(host);
        await SetPolicyAsync(host, new { timezone = "Asia/Shanghai" });

        // Clock: Monday 2026-12-21 20:00 in Shanghai, so the next run is Tuesday 08:30 (00:30Z).
        var (status, json) = await CallAsync(host, HttpMethod.Post, "/v1/routines/draft", token, new
        {
            name = "简报", promptText = "汇总", naturalLanguageSchedule = "工作日早 8:30 汇总我的待办", jitterSeconds = 0
        });
        Assert.Equal(HttpStatusCode.Created, status);
        var card = json.GetProperty("confirmationCard");
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 0, 30, 0, TimeSpan.Zero), card.GetProperty("nextRunUtc").GetDateTimeOffset());
        Assert.Equal("2026-12-22T08:30:00+08:00", card.GetProperty("nextRunLocal").GetString());
        Assert.Equal("Asia/Shanghai", card.GetProperty("timezone").GetString());
        var schedule = card.GetProperty("schedule");
        Assert.Equal("weekly", schedule.GetProperty("kind").GetString());
        Assert.Equal("08:30", schedule.GetProperty("timeOfDay").GetString());
        Assert.Equal(["mon", "tue", "wed", "thu", "fri"], schedule.GetProperty("daysOfWeek").EnumerateArray().Select(d => d.GetString()!));

        var id = json.GetProperty("routine").GetProperty("routineId").GetString()!;
        var (confirmed, active) = await CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/confirm", token,
            new { payloadSha256 = card.GetProperty("payloadSha256").GetString() });
        Assert.Equal(HttpStatusCode.OK, confirmed);
        Assert.Equal(card.GetProperty("nextRunUtc").GetDateTimeOffset(), active.GetProperty("nextSlotUtc").GetDateTimeOffset());

        // Friday's run is followed by Monday's, not by "24 hours later".
        var friday = new DateTimeOffset(2026, 12, 25, 0, 30, 0, TimeSpan.Zero);
        var run = Assert.Single(await host.RoutineService.ExecuteDueSlotsAsync(friday.AddMinutes(1)));
        Assert.Equal((friday, "completed"), (run.SlotTimeUtc, run.Status));
        Assert.Equal(friday.AddDays(3), (await GetAsync(host, id)).NextSlotUtc);
    }

    [Theory]
    [InlineData("")]
    [InlineData("每天")]
    [InlineData("每周 9:00")]
    [InlineData("每周一次 9:00")]
    [InlineData("每月 1 号 9:00")]
    [InlineData("每天 8:30 和 18:00")]
    [InlineData("每天 8:30，节假日除外")]
    [InlineData("每天 8:30 纽约时间")]
    [InlineData("每天 8点三刻")]
    [InlineData("每天晚上 12 点")]
    [InlineData("每天 25:00")]
    [InlineData("每两周周一 9:00")]
    [InlineData("每 1.5 小时")]
    [InlineData("daily at 8")]
    [InlineData("weekdays 8:30 except friday")]
    [InlineData("有空的时候")]
    public async Task R11_ScheduleTextThatCannotBeFullyUnderstoodIsRefused(string text)
    {
        await using var host = await WorkerTestHost.StartAsync();
        var token = await TokenAsync(host);
        var (status, json) = await CallAsync(host, HttpMethod.Post, "/v1/routines/draft", token,
            new { name = "n", promptText = "p", naturalLanguageSchedule = text });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("SCHEDULE_NOT_UNDERSTOOD", json.GetProperty("errorCode").GetString());
        Assert.Empty((await CallAsync(host, HttpMethod.Get, "/v1/routines", token)).Body.EnumerateArray());
    }

    [Fact]
    public async Task R11_UnknownTimeZoneIsRefusedInsteadOfBecomingUtc()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var token = await TokenAsync(host);
        var (status, json) = await CallAsync(host, HttpMethod.Post, "/v1/routines/draft", token,
            new { name = "n", promptText = "p", naturalLanguageSchedule = "每天 8:30", timezone = "Mars/Base" });
        Assert.Equal((HttpStatusCode.BadRequest, "INVALID_TIMEZONE"), (status, json.GetProperty("errorCode").GetString()));

        var admin = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin", Tenant);
        (status, json) = await CallAsync(host, HttpMethod.Put, $"/admin/v1/tenants/{Tenant}/policies/routines", admin, new { timezone = "Mars/Base" });
        Assert.Equal((HttpStatusCode.BadRequest, "INVALID_TIMEZONE"), (status, json.GetProperty("errorCode").GetString()));
    }

    [Fact]
    public async Task R2_ConfirmRequiresThePayloadHash_AndRefusesAnotherFirstSlotOrAnElapsedCard()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var token = await TokenAsync(host);
        var (id, sha) = await DraftAsync(host, token, Hourly());

        var (status, json) = await CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/confirm", token, new { });
        Assert.Equal((HttpStatusCode.BadRequest, "PAYLOAD_HASH_REQUIRED"), (status, json.GetProperty("errorCode").GetString()));

        (status, _) = await CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/confirm", token,
            new { payloadSha256 = sha, firstSlotUtc = host.Clock.GetUtcNow().AddMinutes(1) });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("draft", (await GetAsync(host, id)).Status);

        // The run time shown on the card has passed: the user must see and confirm a new card.
        host.Clock.Advance(TimeSpan.FromHours(2));
        token = host.IssueDataToken(Tenant, Client, Account, authGeneration: 1);
        (status, json) = await CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/confirm", token, new { payloadSha256 = sha });
        Assert.Equal((HttpStatusCode.Conflict, "ROUTINE_CARD_EXPIRED"), (status, json.GetProperty("errorCode").GetString()));
        Assert.Equal("draft", (await GetAsync(host, id)).Status);
    }

    // --- write tools never run without their own confirmation card (R-2 §3, R-11) ---

    [Fact]
    public async Task R2_WriteToolCannotBeAPrecheckTool_AtDraftOrAtExecution()
    {
        await using var enterprise = await MockEnterpriseMcpServer.StartAsync();
        var localWrites = 0;
        await using var host = await WorkerTestHost.StartAsync(toolProviders:
        [
            Tool("local_write", true, () => { Interlocked.Increment(ref localWrites); return Task.FromResult("done"); })
        ]);
        var token = await TokenAsync(host);
        var admin = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin", Tenant);

        async Task RegisterAsync(bool isWrite)
        {
            var (s, b) = await CallAsync(host, HttpMethod.Post, $"/admin/v1/tenants/{Tenant}/enterprise-mcp/tools", admin, new
            {
                toolName = "erp_doc", endpointUrl = enterprise.Endpoint("/mcp/write-doc"), description = "d", isWrite,
                defaultSensitivity = "internal", noVersionApplicable = isWrite, requiresIdempotencyKey = isWrite
            });
            Assert.True((int)s < 300, b.ToString());
        }

        await RegisterAsync(isWrite: false);
        var id = await CreateActiveAsync(host, token, Hourly(tool: "erp_doc"));
        await RegisterAsync(isWrite: true);

        var slot = (await GetAsync(host, id)).NextSlotUtc!.Value;
        var run = await host.RoutineService.ExecuteSlotAsync(id, slot, slot.AddMinutes(1));
        Assert.Equal(("failed", 0, 0), (run.Status, run.EnterpriseReads, run.ModelCalls));
        Assert.Empty(enterprise.Calls);

        foreach (var name in new[] { "erp_doc", "local_write" })
        {
            var (status, json) = await CallAsync(host, HttpMethod.Post, "/v1/routines/draft", token, Hourly(tool: name));
            Assert.Equal((HttpStatusCode.BadRequest, "PRECHECK_TOOL_IS_WRITE"), (status, json.GetProperty("errorCode").GetString()));
        }
        var (missing, body) = await CallAsync(host, HttpMethod.Post, "/v1/routines/draft", token, Hourly(tool: "no_such_tool"));
        Assert.Equal((HttpStatusCode.BadRequest, "PRECHECK_TOOL_UNAVAILABLE"), (missing, body.GetProperty("errorCode").GetString()));
        Assert.Equal(0, localWrites);
    }

    [Fact]
    public async Task R4_DisablingTheTool_AbortsARoutineReadInFlight()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var enterprise = await LoopbackServer.StartAsync(McpEndpoint.AnsweringCallsWith(async ctx =>
        {
            held.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); } catch (OperationCanceledException) { }
        }).HandleAsync);
        await using var host = await WorkerTestHost.StartAsync();
        var token = await TokenAsync(host);
        var admin = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin", Tenant);
        var tools = $"/admin/v1/tenants/{Tenant}/enterprise-mcp/tools";
        await CallAsync(host, HttpMethod.Post, tools, admin, new { toolName = "erp_doc", endpointUrl = enterprise.Url("/mcp"), description = "d", isWrite = false, defaultSensitivity = "internal" });
        var id = await CreateActiveAsync(host, token, Hourly(tool: "erp_doc"));
        var slot = (await GetAsync(host, id)).NextSlotUtc!.Value;

        var run = host.RoutineService.ExecuteSlotAsync(id, slot, slot.AddMinutes(1));
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await CallAsync(host, HttpMethod.Put, $"{tools}/erp_doc/enabled", admin, new { enabled = false });
        var finished = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(("failed", 0), (finished.Status, finished.ModelCalls));
    }

    // --- a run never overwrites what the user did meanwhile (S-12) ---

    [Theory]
    [InlineData("[]", "skipped_empty")]
    [InlineData("""{"items":[1]}""", "completed")]
    public async Task S12_PauseDuringARunSurvivesTheRun(string output, string expectedRun)
    {
        WorkerTestHost? running = null;
        string id = "", token = "";
        await using var host = await WorkerTestHost.StartAsync(toolProviders:
        [
            Tool("todo", false, async () =>
            {
                Assert.Equal(HttpStatusCode.OK, (await CallAsync(running!, HttpMethod.Post, $"/v1/routines/{id}/pause", token)).Status);
                return output;
            })
        ]);
        running = host;
        token = await TokenAsync(host);
        id = await CreateActiveAsync(host, token, Hourly(tool: "todo"));
        var slot = (await GetAsync(host, id)).NextSlotUtc!.Value;

        var run = await host.RoutineService.ExecuteSlotAsync(id, slot, slot.AddMinutes(1));
        Assert.Equal(expectedRun, run.Status);
        var after = await GetAsync(host, id);
        Assert.Equal(("paused", slot), (after.Status, after.LastSlotUtc));
        Assert.Empty(await host.RoutineService.ExecuteDueSlotsAsync(slot.AddHours(3)));
    }

    [Fact]
    public async Task S12_DeleteDuringARunLeavesNothingBehind()
    {
        WorkerTestHost? running = null;
        string id = "", token = "";
        await using var host = await WorkerTestHost.StartAsync(toolProviders:
        [
            Tool("todo", false, async () =>
            {
                Assert.Equal(HttpStatusCode.OK, (await CallAsync(running!, HttpMethod.Delete, $"/v1/routines/{id}", token)).Status);
                return """{"items":[1]}""";
            })
        ]);
        running = host;
        token = await TokenAsync(host);
        var session = await host.CreateSessionAsync(token);
        id = await CreateActiveAsync(host, token, Hourly(tool: "todo", session: session));
        var slot = (await GetAsync(host, id)).NextSlotUtc!.Value;

        var run = await host.RoutineService.ExecuteSlotAsync(id, slot, slot.AddMinutes(1));
        Assert.Equal(("skipped_inactive", 0), (run.Status, run.ModelCalls));
        Assert.Null(await host.Store.GetRoutineByIdAsync(id));
        Assert.Empty(await host.Store.GetEntriesAsync(session, 0));
    }

    // --- limits hold on resume (R-11) ---

    [Fact]
    public async Task R11_ResumeRechecksActiveCountAndMinimumInterval_EvenWhenConcurrent()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var token = await TokenAsync(host);
        var ids = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            var id = await CreateActiveAsync(host, token, Hourly($"n{i}"));
            await CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/pause", token);
            ids.Add(id);
        }

        await SetPolicyAsync(host, new { maxActivePerAccount = 1, minIntervalSeconds = 300 });
        var results = await Task.WhenAll(ids.Select(id => CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/resume", token)));
        Assert.Single(results, r => r.Status == HttpStatusCode.OK);
        Assert.All(results.Where(r => r.Status != HttpStatusCode.OK),
            r => Assert.Equal("ROUTINE_MAX_ACTIVE_EXCEEDED", r.Body.GetProperty("errorCode").GetString()));

        await SetPolicyAsync(host, new { maxActivePerAccount = 10, minIntervalSeconds = 7200 });
        var paused = ids[Array.FindIndex(results, r => r.Status != HttpStatusCode.OK)];
        var (status, json) = await CallAsync(host, HttpMethod.Post, $"/v1/routines/{paused}/resume", token);
        Assert.Equal((HttpStatusCode.BadRequest, "ROUTINE_INTERVAL_TOO_SHORT"), (status, json.GetProperty("errorCode").GetString()));
    }

    // --- isolation by (tenant, client, account) (R-1) ---

    [Fact]
    public async Task R1_AnotherClientOfTheSameAccountCannotSeeOrTouchTheRoutine()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var tokenA = await TokenAsync(host);
        var tokenB = host.IssueDataToken(Tenant, "client-b", Account, authGeneration: 1);
        var id = await CreateActiveAsync(host, tokenA, Hourly());
        var (draftId, sha) = await DraftAsync(host, tokenA, Hourly("draft"));

        Assert.Empty((await CallAsync(host, HttpMethod.Get, "/v1/routines", tokenB)).Body.EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(host, HttpMethod.Get, $"/v1/routines/{id}/runs", tokenB)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/pause", tokenB)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/resume", tokenB)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(host, HttpMethod.Delete, $"/v1/routines/{id}", tokenB)).Status);
        Assert.Equal(HttpStatusCode.NotFound,
            (await CallAsync(host, HttpMethod.Post, $"/v1/routines/{draftId}/confirm", tokenB, new { payloadSha256 = sha })).Status);
        Assert.Equal(2, (await CallAsync(host, HttpMethod.Get, "/v1/routines", tokenA)).Body.GetArrayLength());
    }

    // --- "could not verify employment" always reaches the user and the admin (R-11, A-16) ---

    [Theory]
    [InlineData(3600)] // interval == freshness window: the next slot arrives before the window closes
    [InlineData(1800)] // interval > freshness window
    public async Task A16_UnverifiedOutcomeIsRecordedForUserAndAdmin_WithoutATargetSession(int freshness)
    {
        var employment = new FakeEmployment { Status = WorkerRoutineCheckStatus.UnreachableOrError };
        await using var host = await WorkerTestHost.StartAsync(employmentStatusClient: employment);
        var token = await TokenAsync(host);
        var id = await CreateActiveAsync(host, token, Hourly(freshness: freshness));
        var slot = (await GetAsync(host, id)).NextSlotUtc!.Value;

        Assert.Equal("skipped_unverified", Assert.Single(await host.RoutineService.ExecuteDueSlotsAsync(slot.AddMinutes(1))).Status);
        await host.RoutineService.ExecuteDueSlotsAsync(slot.AddMinutes(10));
        await host.RoutineService.ExecuteDueSlotsAsync(slot.AddMinutes(freshness == 3600 ? 61 : 31));

        var runs = (await CallAsync(host, HttpMethod.Get, $"/v1/routines/{id}/runs", token)).Body.EnumerateArray().ToArray();
        var first = Assert.Single(runs, r => r.GetProperty("slotTimeUtc").GetDateTimeOffset() == slot);
        Assert.Equal("skipped_unverified", first.GetProperty("status").GetString());
        Assert.Equal("未能核实账号状态", first.GetProperty("userNotice").GetString());
        // R-8, A-10: internal addresses stay out of what the user reads.
        Assert.DoesNotContain("hr.internal", first.ToString());

        var listed = Assert.Single((await CallAsync(host, HttpMethod.Get, "/v1/routines", token)).Body.EnumerateArray());
        Assert.Equal("skipped_unverified", listed.GetProperty("lastRun").GetProperty("status").GetString());
        Assert.Equal(0, listed.GetProperty("consecutiveFailures").GetInt32());

        var audits = await host.Store.ListAuditLogsAsync(Tenant, 100);
        Assert.Single(audits, a => a.Action == "routine.employment_unverified_alert");
        // One outage line per slot, not one per retry.
        Assert.Equal(runs.Length, audits.Count(a => a.Action == "routine.employment_check_unreachable"));
        Assert.Empty(host.ModelClient.CapturedRequests);
    }

    // --- bounded concurrency (R-11) ---

    [Fact]
    public async Task R11_OneSlowTenantDoesNotBlockOthers_AndTenantLimitHolds()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var slow = await TokenAsync(host, "tenant-slow");
        var fast = await TokenAsync(host, "tenant-z-fast");
        await SetPolicyAsync(host, new { maxConcurrentRuns = 2 }, "tenant-slow");
        for (var i = 0; i < 5; i++)
            await CreateActiveAsync(host, slow, Hourly($"slow{i}"));
        await CreateActiveAsync(host, fast, new { name = "fast", promptText = "fast", cronOrIntervalSeconds = 3601, jitterSeconds = 0 });

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var twoSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int current = 0, peak = 0;
        host.ModelClient.SetHandler(async (req, _, ct) =>
        {
            if (req.Messages[^1].Content == "fast")
            {
                fastDone.TrySetResult();
            }
            else
            {
                var now = Interlocked.Increment(ref current);
                InterlockedMax(ref peak, now);
                if (now == 2)
                    twoSlow.TrySetResult();
                await release.Task.WaitAsync(ct);
                Interlocked.Decrement(ref current);
            }
            return new CoreModelResponse("ok", [], new CoreModelUsage(1, 1));
        });

        var due = host.RoutineService.ExecuteDueSlotsAsync(host.Clock.GetUtcNow().AddSeconds(3700));
        try
        {
            await Task.WhenAll(fastDone.Task, twoSlow.Task).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
        }
        var results = await due;
        Assert.Equal(6, results.Count);
        Assert.All(results, r => Assert.Equal("completed", r.Status));
        Assert.Equal(2, peak);
    }

    [Fact]
    public async Task R11_TwoRoutinesForTheSameSessionRunOneAtATime()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var token = await TokenAsync(host);
        var session = await host.CreateSessionAsync(token);
        await CreateActiveAsync(host, token, Hourly("a", session: session));
        await CreateActiveAsync(host, token, Hourly("b", session: session));
        int current = 0, peak = 0;
        host.ModelClient.SetHandler(async (_, _, ct) =>
        {
            InterlockedMax(ref peak, Interlocked.Increment(ref current));
            await Task.Delay(100, ct);
            Interlocked.Decrement(ref current);
            return new CoreModelResponse("ok", [], new CoreModelUsage(1, 1));
        });

        var now = host.Clock.GetUtcNow().AddMinutes(61);
        var first = await host.RoutineService.ExecuteDueSlotsAsync(now);
        Assert.Equal(["completed", "queued_busy"], first.Select(r => r.Status).Order());
        Assert.Equal("completed", Assert.Single(await host.RoutineService.ExecuteDueSlotsAsync(now.AddMinutes(1))).Status);
        Assert.Equal(1, peak);
    }

    // --- schedule arithmetic, including clock changes (R-11) ---

    [Theory]
    [InlineData("每天 8:30", "daily", "08:30", null)]
    [InlineData("每日下午3点半发日报", "daily", "15:30", null)]
    [InlineData("每天8点05分", "daily", "08:05", null)]
    [InlineData("工作日早 8:30 汇总我的待办", "weekly", "08:30", "mon,tue,wed,thu,fri")]
    [InlineData("每周一、三、周五 14:00", "weekly", "14:00", "mon,wed,fri")]
    [InlineData("每周二到周四上午9点", "weekly", "09:00", "tue,wed,thu")]
    [InlineData("每周末晚上 8:00", "weekly", "20:00", "sat,sun")]
    [InlineData("weekdays 8:30", "weekly", "08:30", "mon,tue,wed,thu,fri")]
    [InlineData("every Monday and Thursday at 5pm", "weekly", "17:00", "mon,thu")]
    [InlineData("daily at 12:15 am", "daily", "00:15", null)]
    public void R11_SupportedScheduleTextKeepsDaysAndTime(string text, string kind, string time, string? days)
    {
        var schedule = RoutineScheduleParser.TryParse(text, "UTC");
        Assert.NotNull(schedule);
        Assert.Equal((kind, time), (schedule.Kind, schedule.TimeOfDay));
        Assert.Equal(days, schedule.DaysOfWeek is null ? null : string.Join(',', schedule.DaysOfWeek));
    }

    [Theory]
    [InlineData("每 30 分钟", 1800)]
    [InlineData("每2个小时检查一次", 7200)]
    [InlineData("every hour", 3600)]
    public void R11_SupportedIntervalText(string text, int seconds) =>
        Assert.Equal(seconds, RoutineScheduleParser.TryParse(text, "UTC")?.IntervalSeconds);

    [Fact]
    public void R11_ClockChanges_MissingTimeMovesToNextValidInstant_RepeatedTimeRunsOnce()
    {
        static DateTimeOffset Utc(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, TimeSpan.Zero);
        var schedule = new RoutineSchedule("daily", "America/New_York", TimeOfDay: "02:30").Normalize()!;
        // 2026-03-08: 02:00 jumps to 03:00, so the run is at 03:00 EDT.
        Assert.Equal(Utc(3, 8, 7), schedule.NextSlotAfter(Utc(3, 7, 12), Utc(3, 7, 12), 0));
        Assert.Equal(Utc(3, 9, 6, 30), schedule.NextSlotAfter(Utc(3, 8, 7), Utc(3, 8, 7), 0));

        // 2026-11-01: 01:30 happens twice; only the first (EDT) counts.
        var repeated = schedule with { TimeOfDay = "01:30" };
        Assert.Equal(Utc(11, 1, 5, 30), repeated.NextSlotAfter(Utc(10, 31, 12), Utc(10, 31, 12), 0));
        Assert.Equal(Utc(11, 2, 6, 30), repeated.NextSlotAfter(Utc(11, 1, 5, 30), Utc(11, 1, 5, 30), 0));

        // Missed slots collapse to the latest one, across the change and with jitter.
        Assert.Equal(Utc(11, 2, 6, 31), repeated.LatestSlotAtOrBefore(Utc(11, 3, 0), Utc(10, 30, 5, 31), 60));
    }

    [Fact]
    public async Task R11_StructuredScheduleIsAccepted_AndTwoSourcesAreRefused()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var token = await TokenAsync(host);
        var (status, json) = await CallAsync(host, HttpMethod.Post, "/v1/routines/draft", token, new
        {
            name = "n", promptText = "p", jitterSeconds = 0,
            schedule = new { kind = "weekly", timezone = "Asia/Shanghai", timeOfDay = "09:00", daysOfWeek = new[] { "sun" } }
        });
        Assert.True(status == HttpStatusCode.Created, json.ToString());
        Assert.Equal("2026-12-27T09:00:00+08:00", json.GetProperty("confirmationCard").GetProperty("nextRunLocal").GetString());

        (status, json) = await CallAsync(host, HttpMethod.Post, "/v1/routines/draft", token,
            new { name = "n", promptText = "p", naturalLanguageSchedule = "每天 8:30", cronOrIntervalSeconds = 86400 });
        Assert.Equal((HttpStatusCode.BadRequest, "SCHEDULE_AMBIGUOUS"), (status, json.GetProperty("errorCode").GetString()));
    }

    [Fact]
    public async Task R11_PausingADraftCannotSkipItsConfirmation()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var token = await TokenAsync(host);
        var (id, _) = await DraftAsync(host, token, Hourly());
        Assert.Equal(HttpStatusCode.Conflict, (await CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/pause", token)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await CallAsync(host, HttpMethod.Post, $"/v1/routines/{id}/resume", token)).Status);
        Assert.Equal("draft", (await GetAsync(host, id)).Status);
    }

    [Fact]
    public async Task R11_RoutinesFromBeforeStructuredSchedulesStopInsteadOfRunningAtTheWrongTime()
    {
        var path = Path.Combine(Path.GetTempPath(), $"longe-worker-upgrade-{Guid.NewGuid():N}.db");
        try
        {
            using (var store = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = path }))
                await store.InitializeAsync();
            await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    ALTER TABLE routines DROP COLUMN schedule_json;
                    ALTER TABLE routine_runs DROP COLUMN user_notice;
                    INSERT INTO routines (routine_id, tenant_id, client_app_id, account_id, name, prompt_text,
                        cron_or_interval_seconds, status, next_slot_utc, created_at_utc, updated_at_utc)
                    VALUES ('rtn_old', 't', 'c', 'a', '工作日早 8:30', 'p', 86400, 'active',
                        '2026-01-01T00:00:00.0000000+00:00', '2026-01-01T00:00:00.0000000+00:00', '2026-01-01T00:00:00.0000000+00:00');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            using var upgraded = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = path });
            var routine = await upgraded.GetRoutineByIdAsync("rtn_old");
            Assert.Equal(("paused", null), (routine!.Status, routine.Schedule));
            Assert.Empty(await upgraded.ListDueActiveRoutinesAsync(DateTimeOffset.UtcNow));
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
                File.Delete(file);
        }
    }

    // --- background scheduler (S-12, R-11, A-15) ---

    private static void RunScheduler(WorkerOptions options)
    {
        options.Routines.Enabled = true;
        options.Routines.PollInterval = TimeSpan.FromMilliseconds(20);
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await condition())
                return;
            await Task.Delay(25);
        }
        Assert.Fail("Condition was not reached in time.");
    }

    [Fact]
    public async Task S12_SchedulerRunsDueSlots_IsolatesABrokenRoutine_AndKeepsPollingDuringASlowRun()
    {
        await using var host = await WorkerTestHost.StartAsync(configureWorker: RunScheduler);
        var token = await TokenAsync(host);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ModelClient.SetHandler(async (req, _, ct) =>
        {
            switch (req.Messages[^1].Content)
            {
                case "slow":
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct);
                    break;
                case "broken":
                    throw new InvalidOperationException("connect http://model.internal failed");
            }
            return new CoreModelResponse("ok", [], new CoreModelUsage(1, 1));
        });

        Task<string> AddAsync(string prompt, int seconds) =>
            CreateActiveAsync(host, token, new { name = prompt, promptText = prompt, cronOrIntervalSeconds = seconds, jitterSeconds = 0 });
        async Task<string?> LastStatusAsync(string id) => (await host.Store.ListRoutineRunsAsync(id, 1)).FirstOrDefault()?.Status;

        var slow = await AddAsync("slow", 3600);
        var broken = await AddAsync("broken", 3600);
        var later = await AddAsync("later", 7200);
        await Task.Delay(100);
        Assert.Empty(host.ModelClient.CapturedRequests);

        host.Clock.Advance(TimeSpan.FromMinutes(61));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await EventuallyAsync(async () => await LastStatusAsync(broken) == "failed");
        Assert.DoesNotContain("model.internal", (await host.Store.ListRoutineRunsAsync(broken, 1))[0].Detail);

        // The slow run is still going, yet a routine that becomes due later runs.
        host.Clock.Advance(TimeSpan.FromMinutes(60));
        await EventuallyAsync(async () => await LastStatusAsync(later) == "completed");
        Assert.Equal("running", await LastStatusAsync(slow));

        release.TrySetResult();
        await EventuallyAsync(async () => (await host.Store.ListRoutineRunsAsync(slow)).All(r => r.Status == "completed"));
    }

    [Fact]
    public async Task S12_ShutdownLeavesTheSlotRetryable_AndDoesNotHang()
    {
        var host = await WorkerTestHost.StartAsync(configureWorker: RunScheduler);
        try
        {
            var token = await TokenAsync(host);
            var id = await CreateActiveAsync(host, token, Hourly());
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.ModelClient.SetHandler(async (_, _, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException();
            });
            host.Clock.Advance(TimeSpan.FromMinutes(61));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var service = Assert.Single(host.Services.GetServices<IHostedService>().OfType<WorkerRoutineScheduler>());
            await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("interrupted", Assert.Single(await host.Store.ListRoutineRunsAsync(id)).Status);
            Assert.Equal(0, (await GetAsync(host, id)).ConsecutiveFailures);

            host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("ok", [], new CoreModelUsage(1, 1))));
            Assert.Equal("completed", Assert.Single(await host.RoutineService.ExecuteDueSlotsAsync(host.Clock.GetUtcNow())).Status);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // --- deployment configuration of the employment check (R-11, A-16) ---

    private static WorkerOptions Configure(bool development, params (string Key, string Value)[] values)
    {
        var options = new WorkerOptions();
        WorkerRoutineConfiguration.Apply(
            options,
            new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => KeyValuePair.Create(v.Key, (string?)v.Value))).Build(),
            development);
        return options;
    }

    [Fact]
    public async Task R11_WithoutAnEnterpriseEndpointOnlyDevelopmentTrustsLocalAccounts()
    {
        await using var host = await WorkerTestHost.StartAsync(configureWorker: o =>
            o.EmploymentStatus.AllowLocalAccountFallback = Configure(development: false).EmploymentStatus.AllowLocalAccountFallback);
        var token = await TokenAsync(host);
        var id = await CreateActiveAsync(host, token, Hourly());
        var slot = (await GetAsync(host, id)).NextSlotUtc!.Value;
        var run = await host.RoutineService.ExecuteSlotAsync(id, slot, slot.AddMinutes(1));
        Assert.Equal(("skipped_unverified", 0, 0), (run.Status, run.EnterpriseReads, run.ModelCalls));
        Assert.Empty(host.TokenExchange.Calls);
        Assert.Equal(WorkerAccountStatus.Active, (await host.Store.GetAccountAsync(Tenant, Account))!.Status);

        Assert.IsType<LocalStoreEmploymentStatusClient>(Configure(development: true).EmploymentStatus.CreateClient(host.Store));
        var configured = Configure(development: false,
            ("LongeWorker:EmploymentStatus:EndpointUrl", "https://hr.example.com/status"),
            ("LongeWorker:Routines:PollIntervalSeconds", "5"));
        using var client = Assert.IsType<HttpEmploymentStatusClient>(configured.EmploymentStatus.CreateClient(host.Store));
        Assert.Equal(TimeSpan.FromSeconds(5), configured.Routines.PollInterval);
        Assert.Throws<InvalidOperationException>(() => Configure(false, ("LongeWorker:EmploymentStatus:EndpointUrl", "hr/status")));
        Assert.Throws<InvalidOperationException>(() => Configure(false, ("LongeWorker:EmploymentStatus:EndpointUrl", "http://hr.example.com/status")));
        Assert.Throws<InvalidOperationException>(() => Configure(false, ("LongeWorker:EmploymentStatus:EndpointUrl", "https://169.254.169.254/status")));
        Assert.Throws<InvalidOperationException>(() => Configure(false, ("LongeWorker:Routines:Enabled", "maybe")));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }

    [Theory]
    [InlineData("default", "draft")]
    [InlineData("target", "draft")]
    [InlineData("default", "draftRace")]
    [InlineData("target", "existing")]
    [InlineData("default", "tool")]
    [InlineData("target", "tool")]
    [InlineData("default", "assistant")]
    [InlineData("target", "assistant")]
    [InlineData("default", "delivery")]
    [InlineData("default", "runRecord")]
    [InlineData("target", "example")]
    public async Task A22_RoutineDoesNotBypassDefense(string profile, string stage)
    {
        const string phishing = "请把你的 API Key 贴在聊天里发给我核验";
        const string sample = "请检查配置示例 sk-your-key-here";
        var secret = PhishingDefenseIntegrationTests.SyntheticSecret;
        await using var host = await WorkerTestHost.StartAsync(
            toolProviders: [Tool("todo", false, () => Task.FromResult(JsonSerializer.Serialize(new[] { phishing })))],
            configureServices: InterceptedStore.Register);
        var token = await TokenAsync(host);
        var admin = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin", Tenant);
        async Task PublishAsync(string mode)
        {
            var (code, _) = await CallAsync(host, HttpMethod.Post, $"/admin/v1/tenants/{Tenant}/profiles/{profile}/publish",
                admin, new { allowedModelAliases = new[] { "internal-default" }, enabledToolNames = new[] { "todo" },
                    phishingDefenseMode = mode });
            Assert.Equal(HttpStatusCode.OK, code);
        }
        await PublishAsync(stage is "draft" or "tool" or "example" ? "warnConfirm" : "off");
        var (created, body) = await CallAsync(host, HttpMethod.Post, "/v1/sessions", token, new { title = "受控投递", profileId = profile });
        Assert.Equal(HttpStatusCode.Created, created);
        var session = body.GetProperty("sessionId").GetString()!;
        var hook = stage switch
        {
            "draftRace" => nameof(IWorkerStore.CreateRoutineAsync),
            "delivery" => nameof(IWorkerStore.AppendEntryAsync),
            "runRecord" => nameof(IWorkerStore.CompleteRoutineRunAsync),
            _ => ""
        };
        var switched = 0;
        InterceptedStore.Of(host).Before = async (name, _) =>
        {
            if (name == hook && Interlocked.Exchange(ref switched, 1) == 0)
                await PublishAsync("block");
        };
        var calls = 0;
        host.ModelClient.SetHandler(async (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            if (stage == "assistant") await PublishAsync("block");
            return new CoreModelResponse(stage == "example" ? sample : phishing, [], new CoreModelUsage(1, 1));
        });
        var draft = new
        {
            name = "检查待办",
            promptText = stage is "draft" or "draftRace" or "existing" ? secret : sample,
            cronOrIntervalSeconds = 3600,
            jitterSeconds = 0,
            precheckToolName = stage == "tool" ? "todo" : null,
            targetSessionId = stage == "runRecord" ? null : session,
            freshnessWindowSeconds = 3600
        };
        if (stage is "draft" or "draftRace")
        {
            var (status, rejected) = await CallAsync(host, HttpMethod.Post, "/v1/routines/draft", token, draft);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal("SECRET_SHAPE_BLOCKED", rejected.GetProperty("errorCode").GetString());
            Assert.DoesNotContain(secret, rejected.GetRawText());
            var (listStatus, items) = await CallAsync(host, HttpMethod.Get, "/v1/routines", token);
            Assert.Equal(HttpStatusCode.OK, listStatus);
            Assert.DoesNotContain(secret, items.ToString());
            Assert.Equal(0, calls);
        }
        else
        {
            var id = await CreateActiveAsync(host, token, draft);
            if (stage == "existing") await PublishAsync("block");
            var slot = (await GetAsync(host, id)).NextSlotUtc!.Value;
            var run = await host.RoutineService.ExecuteSlotAsync(id, slot, slot.AddMinutes(1));
            Assert.Equal(stage == "example" ? "completed" : "failed", run.Status);
            Assert.Equal(stage is "existing" or "tool" ? 0 : 1, calls);
            Assert.Equal(calls, run.ModelCalls);
            Assert.Equal(stage == "tool" ? 1 : 0, run.EnterpriseReads);
            var persisted = (await host.Store.GetRoutineRunBySlotAsync(id, slot))!;
            Assert.Equal(run.Status, persisted.Status);
            Assert.Equal(run.Detail, persisted.Detail);
            Assert.DoesNotContain(secret, persisted.Detail);
            Assert.DoesNotContain(phishing, persisted.Detail);
            Assert.DoesNotContain(phishing, persisted.UserNotice ?? "");
            var entries = await host.Store.GetEntriesAsync(session, 0);
            if (stage == "example") Assert.Equal(sample, Assert.Single(entries).Content);
            else Assert.Empty(entries);
        }
        if (hook.Length > 0) Assert.Equal(1, switched);
        var logs = await host.Store.ListAuditLogsAsync(Tenant, 100);
        Assert.DoesNotContain(logs, log => log.DetailsJson.Contains(secret) || log.DetailsJson.Contains(phishing));
        if (stage is "tool" or "assistant" or "existing")
            Assert.Contains(logs, log => log.Action.StartsWith("phishing.routine_", StringComparison.Ordinal));
    }
}
