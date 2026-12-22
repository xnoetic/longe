using System.Net;
using Longe.Agent.Core;

namespace Longe.Worker.Tests;

// R-4, R-5, R-6, R-9. What only an administrator may decide, and what no plain upsert may undo:
// - Account PUT never changes the lifecycle state or generation of an existing account.
// - Published empty tool / resident-skill lists mean "none"; only the implicit default profile is unrestricted.
// - The data plane cannot replace the published layer 1 prompt or invent a profile.
public sealed class ProfileAndAccountAuthorityTests
{
    [Fact]
    public async Task R9_AccountPut_NeverRevivesOffboardedAccount()
    {
        await using var s = await WorkerScenario.StartAsync();
        (await s.AdminAsync(HttpMethod.Post, $"accounts/{WorkerScenario.Account}/offboard", new { })).Dispose();

        using (var put = await s.Host.SendAsync(HttpMethod.Put, WorkerScenario.AdminPath($"accounts/{WorkerScenario.Account}"), s.AdminToken, new { }))
        {
            Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
            Assert.Equal("ACCOUNT_OFFBOARDED", await WorkerScenario.ErrorCodeAsync(put));
        }

        using var old = await s.Host.SendAsync(HttpMethod.Get, "/v1/sessions", s.DataToken);
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
    }

    [Fact]
    public async Task R9_AccountPut_KeepsSuspensionAndGeneration_RejectsLifecycleFields_AndIsAudited()
    {
        await using var s = await WorkerScenario.StartAsync();
        var path = WorkerScenario.AdminPath($"accounts/{WorkerScenario.Account}");
        (await s.AdminAsync(HttpMethod.Post, $"accounts/{WorkerScenario.Account}/suspend", new { })).Dispose();
        var before = (await s.Host.Store.GetAccountAsync(WorkerScenario.Tenant, WorkerScenario.Account))!;

        foreach (var body in new object[] { new { status = "active" }, new { authGeneration = 1 } })
        {
            using var refused = await s.Host.SendAsync(HttpMethod.Put, path, s.AdminToken, body);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("ACCOUNT_LIFECYCLE_READONLY", await WorkerScenario.ErrorCodeAsync(refused));
        }

        (await s.AdminAsync(HttpMethod.Put, $"accounts/{WorkerScenario.Account}", new { autoSaveMemory = false })).Dispose();
        var after = (await s.Host.Store.GetAccountAsync(WorkerScenario.Tenant, WorkerScenario.Account))!;
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.AuthGeneration, after.AuthGeneration);
        Assert.False(after.AutoSaveMemory);

        // Omitting autoSaveMemory leaves the employee's setting alone.
        (await s.AdminAsync(HttpMethod.Put, $"accounts/{WorkerScenario.Account}", new { })).Dispose();
        Assert.False((await s.Host.Store.GetAccountAsync(WorkerScenario.Tenant, WorkerScenario.Account))!.AutoSaveMemory);

        // Creation is always active at generation 1; other lifecycle values are refused, not ignored.
        using (var odd = await s.Host.SendAsync(HttpMethod.Put, WorkerScenario.AdminPath("accounts/emp-odd"), s.AdminToken, new { authGeneration = 7 }))
            Assert.Equal(HttpStatusCode.BadRequest, odd.StatusCode);
        Assert.Null(await s.Host.Store.GetAccountAsync(WorkerScenario.Tenant, "emp-odd"));

        (await s.AdminAsync(HttpMethod.Put, "accounts/emp-new", null)).Dispose();
        Assert.Equal(1, (await s.Host.Store.GetAccountAsync(WorkerScenario.Tenant, "emp-new"))!.AuthGeneration);

        var audit = await s.AuditTextAsync();
        Assert.Contains("account.create", audit);
        Assert.Contains("account.update", audit);
    }

    [Fact]
    public async Task R4_PublishedEmptyToolList_AllowsNoEnterpriseTool()
    {
        await using var s = await WorkerScenario.StartAsync();
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await s.RegisterToolAsync("r1", mcp.Endpoint("/mcp/read-normal"), isWrite: false);

        // The implicit default profile (nothing published yet) is unrestricted.
        var offered = s.ScriptSingleToolCall("r1");
        await s.RunTurnAsync(await s.CreateSessionAsync());
        Assert.Contains("r1", offered);
        Assert.Single(mcp.Calls);

        // Explicit [] and an omitted list on the first publish both grant nothing.
        foreach (var proposal in new object[] { new { layer1Prompt = "p1" }, new { enabledToolNames = Array.Empty<string>() } })
        {
            await s.PublishAsync(proposal);
            offered = s.ScriptSingleToolCall("r1");
            await s.RunTurnAsync(await s.CreateSessionAsync());
            Assert.DoesNotContain("r1", offered);
            Assert.Single(mcp.Calls);
        }
    }

    [Fact]
    public async Task R5_DataPlane_CannotReplaceLayer1OrWhiteLabel()
    {
        await using var s = await WorkerScenario.StartAsync();
        await s.PublishAsync(new { layer1Prompt = "ADMIN_RULES" });
        var sessionId = await s.CreateSessionAsync();

        foreach (var body in new object[]
                 {
                     new { requestId = "r1", userText = "go", layer1BusinessPrompt = "EMPLOYEE_PROMPT" },
                     new { requestId = "r2", userText = "go", whiteLabelVariables = new Dictionary<string, string> { ["assistant_name"] = "X" } }
                 })
        {
            using var refused = await s.Host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", s.DataToken, body);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("PROFILE_OVERRIDE_FORBIDDEN", await WorkerScenario.ErrorCodeAsync(refused));
        }

        await s.RunTurnAsync(sessionId, "r3");
        Assert.Contains("ADMIN_RULES", Assert.Single(s.Host.ModelClient.CapturedRequests).SystemPrompt);
    }

    [Fact]
    public async Task R4_UnknownProfile_IsRefusedOnSessionTurnAndSkillCatalog()
    {
        await using var s = await WorkerScenario.StartAsync();
        using (var created = await s.Host.SendAsync(HttpMethod.Post, "/v1/sessions", s.DataToken, new { title = "x", profileId = "no-such" }))
        {
            Assert.Equal(HttpStatusCode.NotFound, created.StatusCode);
            Assert.Equal("PROFILE_NOT_FOUND", await WorkerScenario.ErrorCodeAsync(created));
        }

        // A session stored before the check existed is refused at its next turn.
        await s.Host.Store.CreateSessionAsync(TestRecords.Session("sess-old", s.Host.Clock.GetUtcNow()) with { ProfileId = "no-such" });
        using (var turn = await s.Host.SendAsync(HttpMethod.Post, "/v1/sessions/sess-old/turns", s.DataToken, new { requestId = "r1", userText = "go" }))
            Assert.Equal("PROFILE_NOT_FOUND", await WorkerScenario.ErrorCodeAsync(turn));
        using (var skills = await s.Host.SendAsync(HttpMethod.Get, "/v1/skills?profileId=no-such", s.DataToken))
            Assert.Equal(HttpStatusCode.NotFound, skills.StatusCode);
        Assert.Empty(s.Host.ModelClient.CapturedRequests);
    }

    [Fact]
    public async Task R5_ResidentSkills_MeanTheSameInTrialAndAtRuntime()
    {
        await using var s = await WorkerScenario.StartAsync();
        await s.PublishAsync(new { layer1Prompt = "hi" });
        (await s.AdminAsync(HttpMethod.Post, "skills", new
        {
            skillId = "resident",
            name = "Resident",
            version = "1.0.0",
            description = "d",
            triggerMode = "always_on",
            content = "RESIDENT_BODY" + new string('s', 30000)
        })).Dispose();

        // Not bound to the profile: absent from the trial, from the catalog view and from the real prompt.
        await s.PublishAsync(new { layer1Prompt = new string('p', 30000) });
        await s.RunTurnAsync(await s.CreateSessionAsync(), modelAlias: "standard-cloud");
        Assert.DoesNotContain("RESIDENT_BODY", Assert.Single(s.Host.ModelClient.CapturedRequests).SystemPrompt);
        using (var view = await s.DataAsync(HttpMethod.Get, "/v1/skills", null))
            Assert.Empty(view.RootElement.GetProperty("alwaysOnSkills").EnumerateArray());

        // Bound: the trial counts it and refuses the overflow before any employee can hit it.
        using var refused = await s.AdminAsync(HttpMethod.Post, "profiles/default/publish", new { alwaysOnSkillIds = new[] { "resident" } }, HttpStatusCode.BadRequest);
        Assert.Equal("FIXED_HEADER_BUDGET_EXCEEDED", refused.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task R4_ToolLoosenedMidTurn_ReachesOnlyTheNextTurn()
    {
        await using var s = await WorkerScenario.StartAsync();
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await s.RegisterToolAsync("r1", mcp.Endpoint("/mcp/read-normal"), isWrite: false);
        await s.RegisterToolAsync("r2", mcp.Endpoint("/mcp/read-normal"), isWrite: false);
        await s.PublishAsync(new { enabledToolNames = new[] { "r1" } });

        var step = 0;
        var offered = new List<string[]>();
        s.Host.ModelClient.SetHandler(async (req, _, _) =>
        {
            offered.Add(req.Tools.Select(t => t.Name).ToArray());
            if (Interlocked.Increment(ref step) != 1)
                return new CoreModelResponse("done", [], new CoreModelUsage(1, 1));
            await s.PublishAsync(new { enabledToolNames = new[] { "r1", "r2" } });
            return new CoreModelResponse(string.Empty, [new CoreToolCall("c1", "r2", "{}")], new CoreModelUsage(1, 1));
        });

        var frames = await s.RunTurnAsync(await s.CreateSessionAsync());
        Assert.Equal("turn.completed", frames[^1].EventType);
        Assert.Empty(mcp.Calls);
        Assert.All(offered, names => Assert.DoesNotContain("r2", names));

        offered = [];
        await s.RunTurnAsync(await s.CreateSessionAsync());
        Assert.Contains("r2", offered[0]);
    }
}
