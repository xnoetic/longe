using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Mcp;
using Longe.Worker.Storage;
using Microsoft.AspNetCore.Http;

namespace Longe.Worker.Tests;

// S-10, R-2 §3–§4, R-4 §2, R-7 §2, R-8 §2, R-9 §3, A-11, A-12: enterprise tools over standard MCP Streamable HTTP.
// McpEndpoint refuses every deviation from the 2025-11-25 transport and lifecycle rules.
public sealed class McpEnterpriseProtocolTests
{
    private const string Tool = "erp_tool";

    private static readonly object Labelled = new { sensitivity = "internal" };

    private static McpEndpoint Answering(object result) => new(_ => Task.FromResult(result));

    private static async Task<(WorkerScenario Scenario, LoopbackServer Server)> StartAsync(McpEndpoint endpoint, bool isWrite)
    {
        var server = await LoopbackServer.StartAsync(endpoint.HandleAsync);
        var scenario = await WorkerScenario.StartAsync();
        await scenario.RegisterToolAsync(Tool, server.Url("/mcp"), isWrite);
        return (scenario, server);
    }

    /// <summary>Runs one turn whose model calls the tool once; returns what the model was given back.</summary>
    private static async Task<string> ReadAsync(WorkerScenario s, string sessionId, string arguments = "{}", string requestId = "r1", string tool = Tool)
    {
        string? seen = null;
        var step = 0;
        s.Host.ModelClient.SetHandler((req, _, _) =>
        {
            if (Interlocked.Increment(ref step) == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("c1", tool, arguments)], new CoreModelUsage(1, 1)));
            seen = req.Messages[^1].Content;
            return Task.FromResult(new CoreModelResponse("done", [], new CoreModelUsage(1, 1)));
        });
        await s.RunTurnAsync(sessionId, requestId);
        return seen ?? "(the model was not called again)";
    }

    private static async Task<SensitivityLevel> WatermarkAsync(WorkerScenario s, string sessionId) =>
        (await s.Host.Store.GetSessionByIdAsync(sessionId))!.WatermarkLevel;

    private static async Task<(string SessionId, (string DecisionId, string Sha) Card)> CardAsync(WorkerScenario s)
    {
        var sessionId = await s.CreateSessionAsync();
        return (sessionId, await s.RequestCardAsync(sessionId, Tool));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task S10_Read_SpeaksStandardMcp_InBothResponseModes(bool sse, bool sessions)
    {
        var endpoint = Answering(McpEndpoint.Text("order list", meta: Labelled));
        (endpoint.UseSse, endpoint.UseSessions) = (sse, sessions);
        var (s, server) = await StartAsync(endpoint, isWrite: false);
        await using var _s = s;
        await using var _v = server;
        var sessionId = await s.CreateSessionAsync();

        Assert.Equal("order list", await ReadAsync(s, sessionId, """{"big":12345678901234567890}"""));
        Assert.Empty(endpoint.Violations);
        Assert.Equal(["initialize", "notifications/initialized", "tools/call"], endpoint.Requests.Where(r => r.RpcMethod is not null).Select(r => r.RpcMethod));
        var call = endpoint.Requests.Single(r => r.RpcMethod == "tools/call").Body!.Value.GetProperty("params");
        Assert.Equal(Tool, call.GetProperty("name").GetString());
        Assert.Equal("12345678901234567890", call.GetProperty("arguments").GetProperty("big").GetRawText());
        Assert.Equal(SensitivityLevel.Internal, await WatermarkAsync(s, sessionId));

        // One exchanged token serves exactly this one call, and the session does not outlive it.
        Assert.Single(endpoint.Requests.Select(r => r.Authorization).Distinct());
        Assert.Single(s.Host.TokenExchange.Calls);
        Assert.Equal(sessions ? 1 : 0, endpoint.Requests.Count(r => r.HttpMethod == "DELETE"));
        Assert.Equal(0, endpoint.OpenSessions);
    }

    [Fact]
    public async Task R8_EveryCallHasItsOwnSessionAndToken()
    {
        var endpoint = Answering(McpEndpoint.Text("x", meta: Labelled));
        var (s, server) = await StartAsync(endpoint, isWrite: false);
        await using var _s = s;
        await using var _v = server;
        await s.Host.SeedAccountAsync(WorkerScenario.Tenant, "emp-yi");
        var other = s.Host.IssueDataToken(WorkerScenario.Tenant, "client-a", "emp-yi", authGeneration: 1);

        await ReadAsync(s, await s.CreateSessionAsync());
        await ReadAsync(s, await s.CreateSessionAsync());
        var yiSession = await s.Host.CreateSessionAsync(other, title: "yi");
        s.ScriptSingleToolCall(Tool);
        using (await s.Host.SendAsync(HttpMethod.Post, $"/v1/sessions/{yiSession}/turns", other, new { requestId = "y1", userText = "go" })) { }
        await s.Host.ReadSseUntilAsync(other, yiSession, 0, f => f.EventType is "turn.completed" or "turn.failed");

        Assert.Empty(endpoint.Violations);
        var calls = endpoint.Requests.Where(r => r.RpcMethod == "tools/call").ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal(3, calls.Select(c => c.SessionId).Distinct().Count());
        Assert.Equal(3, calls.Select(c => c.Authorization).Distinct().Count());
        Assert.Contains("emp-yi", calls[2].Authorization);
    }

    [Theory]
    [InlineData("2025-06-18", true)]
    [InlineData("2025-03-26", true)]
    [InlineData("2024-11-05", false)]
    [InlineData("2099-01-01", false)]
    public async Task S10_NegotiatesTheProtocolVersion_AndRefusesUnsupportedOnes(string serverVersion, bool supported)
    {
        var endpoint = Answering(McpEndpoint.Text("ok", meta: Labelled));
        endpoint.SupportedVersions = [serverVersion];
        var (s, server) = await StartAsync(endpoint, isWrite: false);
        await using var _s = s;
        await using var _v = server;

        var output = await ReadAsync(s, await s.CreateSessionAsync());
        Assert.Equal(supported ? 1 : 0, endpoint.Count("tools/call"));
        Assert.Empty(endpoint.Violations);
        if (supported)
            Assert.Equal("ok", output);
        else
            Assert.Contains("协议版本", output);
    }

    [Fact]
    public async Task S10_StructuredContentAndText_BothReachTheModel()
    {
        var results = new Queue<object>(
        [
            McpEndpoint.Text("", meta: Labelled, structured: new { total = 3 }),
            McpEndpoint.Text("""{"total":3}""", meta: Labelled, structured: new { total = 3 }),
            McpEndpoint.Text("three", meta: Labelled, structured: new { total = 3 })
        ]);
        var endpoint = new McpEndpoint(_ => Task.FromResult(results.Dequeue()));
        var (s, server) = await StartAsync(endpoint, isWrite: false);
        await using var _s = s;
        await using var _v = server;
        Assert.Equal("""{"total":3}""", await ReadAsync(s, await s.CreateSessionAsync(), requestId: "a"));
        Assert.Equal("""{"total":3}""", await ReadAsync(s, await s.CreateSessionAsync(), requestId: "b"));
        Assert.Equal("three\n{\"total\":3}", await ReadAsync(s, await s.CreateSessionAsync(), requestId: "c"));
    }

    [Fact]
    public async Task R7_ToolErrorWithoutLabel_RaisesTheWatermarkToTheTop()
    {
        var endpoint = Answering(McpEndpoint.Text("员工 1001 的薪资行缺失", isError: true));
        var (s, server) = await StartAsync(endpoint, isWrite: false);
        await using var _s = s;
        await using var _v = server;
        var sessionId = await s.CreateSessionAsync();
        await ReadAsync(s, sessionId);
        Assert.Equal(SensitivityLevel.Secret, await WatermarkAsync(s, sessionId));
    }

    [Fact]
    public async Task S10_ReadWithExpiredSession_StartsANewOneOnce_WithANewToken()
    {
        var endpoint = Answering(McpEndpoint.Text("fresh", meta: Labelled));
        var expire = 1;
        endpoint.Intercept = (_, method, _) =>
        {
            if (method == "tools/call" && expire-- > 0)
                endpoint.ExpireSessions();
            return Task.FromResult(false);
        };
        var (s, server) = await StartAsync(endpoint, isWrite: false);
        await using var _s = s;
        await using var _v = server;

        Assert.Equal("fresh", await ReadAsync(s, await s.CreateSessionAsync(), requestId: "a"));
        Assert.Equal((2, 2), (endpoint.Count("initialize"), endpoint.Count("tools/call")));
        Assert.Equal(2, endpoint.Requests.Where(r => r.RpcMethod == "tools/call").Select(r => r.Authorization).Distinct().Count());

        expire = 5;
        Assert.DoesNotContain("fresh", await ReadAsync(s, await s.CreateSessionAsync(), requestId: "b"));
        Assert.Equal(4, endpoint.Count("tools/call"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R2_Write_CarriesTheContractInMeta_AndTheConfirmedPayloadUnchanged(bool sse)
    {
        var endpoint = Answering(McpEndpoint.Text("committed", meta: Labelled));
        endpoint.UseSse = sse;
        var (s, server) = await StartAsync(endpoint, isWrite: true);
        await using var _s = s;
        await using var _v = server;
        var (sessionId, card) = await CardAsync(s);
        Assert.Empty(endpoint.Requests);

        using (var approve = await s.ApproveAsync(sessionId, card))
            Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        Assert.Empty(endpoint.Violations);
        var p = endpoint.Requests.Single(r => r.RpcMethod == "tools/call").Body!.Value.GetProperty("params");
        var decision = (await s.Host.Store.GetDecisionByIdAsync(card.DecisionId))!;
        Assert.Equal(decision.PayloadSha256, CoreDigest.CanonicalJsonSha256(p.GetProperty("arguments").GetRawText()));
        var write = p.GetProperty("_meta").GetProperty("io.github.xnoetic.longe/write");
        Assert.Equal(
            (decision.TargetRef, "v1", decision.IdempotencyKey, decision.DecisionId),
            (write.GetProperty("targetRef").GetString(), write.GetProperty("expectedVersion").GetString(),
             write.GetProperty("idempotencyKey").GetString(), write.GetProperty("decisionId").GetString()));
    }

    /// <summary>What the server did with the tools/call of an approved write, and what that proves.</summary>
    public static TheoryData<string, string> WriteAnswers => new()
    {
        { "expired-session", "unknown" },
        { "stream-ends", "unknown" },
        { "wrong-id", "unknown" },
        { "two-hundred-garbage", "unknown" },
        { "accepted-202", "unknown" },
        { "too-large", "unknown" },
        { "event-flood", "unknown" },
        { "error-internal", "unknown" },
        { "error-custom", "unknown" },
        { "tool-error", "unknown" },
        { "tool-error-not-executed", "failed" },
        { "error-invalid-params", "failed" },
        { "error-unknown-tool", "failed" },
        { "http-422", "failed" },
    };

    [Theory]
    [MemberData(nameof(WriteAnswers))]
    public async Task R9_WriteAnswer_IsUnknownUnlessItProvesTheOutcome_AndIsNeverResent(string answer, string expected)
    {
        var endpoint = Answering(McpEndpoint.Text("ERP said no", isError: true, meta: answer == "tool-error-not-executed" ? new { executed = false } : null));
        endpoint.Intercept = async (ctx, method, body) =>
        {
            if (method != "tools/call")
                return false;
            var id = body.GetProperty("id").GetRawText();
            async Task Send(string type, string text)
            {
                ctx.Response.ContentType = type;
                await ctx.Response.WriteAsync(text);
            }
            string Error(int code) => $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":{{{code}}},"message":"at db.internal:5432"}}""";
            switch (answer)
            {
                case "expired-session": endpoint.ExpireSessions(); return false;
                case "stream-ends": await Send("text/event-stream", "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\"}\n\n"); return true;
                case "wrong-id": await Send("application/json", """{"jsonrpc":"2.0","id":987654,"result":{"content":[]}}"""); return true;
                case "two-hundred-garbage": await Send("application/json", """{"output":"ok","sensitivityTag":"internal"}"""); return true;
                case "accepted-202": ctx.Response.StatusCode = 202; return true;
                case "too-large": await Send("application/json", new string(' ', 5 * 1024 * 1024)); return true;
                case "event-flood":
                    ctx.Response.ContentType = "text/event-stream";
                    for (var i = 0; i < 20_000 && !ctx.RequestAborted.IsCancellationRequested; i++)
                        await ctx.Response.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"method\":\"n\"}\n\n");
                    return true;
                case "error-internal": await Send("application/json", Error(-32603)); return true;
                case "error-custom": await Send("application/json", Error(-32050)); return true;
                case "error-invalid-params": await Send("application/json", Error(-32602)); return true;
                case "error-unknown-tool": await Send("application/json", Error(-32601)); return true;
                case "http-422": ctx.Response.StatusCode = 422; await Send("text/plain", "at db.internal:5432"); return true;
                default: return false;
            }
        };
        var (s, server) = await StartAsync(endpoint, isWrite: true);
        await using var _s = s;
        await using var _v = server;
        var (sessionId, card) = await CardAsync(s);

        using (var approve = await s.ApproveAsync(sessionId, card))
        {
            var text = await approve.Content.ReadAsStringAsync();
            Assert.False(approve.IsSuccessStatusCode, text);
            Assert.DoesNotContain("db.internal", text);
        }
        Assert.Equal(expected, await s.DecisionStatusAsync(card.DecisionId));
        using (var again = await s.ApproveAsync(sessionId, card))
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal((1, 1), (endpoint.Count("initialize"), endpoint.Count("tools/call")));
    }

    [Theory]
    [InlineData("abort")]
    [InlineData("500")]
    [InlineData("307")]
    [InlineData("old-version")]
    public async Task R9_HandshakeFailure_SendsNoWrite_AndTheCardCanBeApprovedAgain(string failure)
    {
        var endpoint = Answering(McpEndpoint.Text("committed", meta: Labelled));
        var broken = true;
        endpoint.Intercept = (ctx, _, _) =>
        {
            if (!broken || failure == "old-version")
                return Task.FromResult(false);
            if (failure == "abort")
                ctx.Abort();
            else
                ctx.Response.StatusCode = int.Parse(failure, System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(true);
        };
        if (failure == "old-version")
            endpoint.SupportedVersions = ["2024-11-05"];
        var (s, server) = await StartAsync(endpoint, isWrite: true);
        await using var _s = s;
        await using var _v = server;
        var (sessionId, card) = await CardAsync(s);

        using (var approve = await s.ApproveAsync(sessionId, card))
            Assert.Equal("WRITE_NOT_SENT", await WorkerScenario.ErrorCodeAsync(approve));
        Assert.Equal("pending", await s.DecisionStatusAsync(card.DecisionId));
        Assert.Equal(0, endpoint.Count("tools/call"));

        broken = false;
        endpoint.SupportedVersions = ["2025-11-25"];
        using (var approve = await s.ApproveAsync(sessionId, card))
            Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        Assert.Equal(1, endpoint.Count("tools/call"));
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("account")]
    public async Task R4_R9_KillSwitchDuringTheHandshake_SendsNoWrite(string target)
    {
        var endpoint = Answering(McpEndpoint.Text("committed", meta: Labelled));
        var (s, server) = await StartAsync(endpoint, isWrite: true);
        await using var _s = s;
        await using var _v = server;
        var (sessionId, card) = await CardAsync(s);
        endpoint.Intercept = async (_, method, _) =>
        {
            if (method == "notifications/initialized")
            {
                (target == "tool"
                    ? await s.AdminAsync(HttpMethod.Put, $"enterprise-mcp/tools/{Tool}/enabled", new { enabled = false })
                    : await s.AdminAsync(HttpMethod.Post, $"accounts/{WorkerScenario.Account}/suspend", new { })).Dispose();
            }
            return false;
        };
        using (var approve = await s.ApproveAsync(sessionId, card))
            Assert.False(approve.IsSuccessStatusCode);
        for (var i = 0; i < 100 && await s.DecisionStatusAsync(card.DecisionId) != "voided"; i++)
            await Task.Delay(20);
        Assert.Equal("voided", await s.DecisionStatusAsync(card.DecisionId));
        Assert.Equal(0, endpoint.Count("tools/call"));
    }

    [Theory]
    [InlineData("initialize")]
    [InlineData("tools/call")]
    public async Task R4_DisablingTheTool_AbortsAReadInFlight(string heldAt)
    {
        var endpoint = Answering(McpEndpoint.Text("late", meta: Labelled));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        endpoint.Intercept = async (ctx, method, _) =>
        {
            if (method != heldAt)
                return false;
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync(": waiting\n\n");
            await ctx.Response.Body.FlushAsync();
            held.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); } catch (OperationCanceledException) { }
            return true;
        };
        var (s, server) = await StartAsync(endpoint, isWrite: false);
        await using var _s = s;
        await using var _v = server;
        var read = ReadAsync(s, await s.CreateSessionAsync());
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        (await s.AdminAsync(HttpMethod.Put, $"enterprise-mcp/tools/{Tool}/enabled", new { enabled = false })).Dispose();
        Assert.Contains("中止", await read.WaitAsync(TimeSpan.FromSeconds(5)));
        // 2025-11-25 cancellation: a dropped connection cancels nothing, and initialize must not be cancelled.
        Assert.Equal(heldAt == "tools/call" ? 1 : 0, endpoint.Count("notifications/cancelled"));
    }

    [Fact]
    public async Task S10_DroppedStream_IsResumedWithGet_WithoutSendingTheWriteAgain()
    {
        var endpoint = Answering(McpEndpoint.Text("committed", meta: Labelled));
        (endpoint.UseSse, endpoint.AnswerOnResume) = (true, true);
        var (s, server) = await StartAsync(endpoint, isWrite: true);
        await using var _s = s;
        await using var _v = server;
        var (sessionId, card) = await CardAsync(s);
        using (var approve = await s.ApproveAsync(sessionId, card))
            Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        Assert.Empty(endpoint.Violations);
        Assert.Equal((1, "completed"), (endpoint.Count("tools/call"), await s.DecisionStatusAsync(card.DecisionId)));
    }

    [Fact]
    public async Task S10_ServerRequestsOnTheStream_AreRefused()
    {
        var endpoint = Answering(McpEndpoint.Text("done anyway", meta: Labelled));
        endpoint.UseSse = true;
        endpoint.BeforeAnswer.AddRange(
        [
            """{"jsonrpc":"2.0","method":"notifications/message","params":{"level":"info","data":"x"}}""",
            """{"jsonrpc":"2.0","id":"s1","method":"sampling/createMessage","params":{"messages":[]}}""",
            """{"jsonrpc":"2.0","id":2,"method":"elicitation/create","params":{}}""",
            """{"jsonrpc":"2.0","id":3,"method":"roots/list"}""",
            """{"jsonrpc":"2.0","id":4,"method":"ping"}"""
        ]);
        var (s, server) = await StartAsync(endpoint, isWrite: false);
        await using var _s = s;
        await using var _v = server;
        Assert.Equal("done anyway", await ReadAsync(s, await s.CreateSessionAsync()));
        Assert.Empty(endpoint.Violations);
        var replies = endpoint.Requests.Where(r => r.HttpMethod == "POST" && r.RpcMethod is null).Select(r => r.Body!.Value).ToArray();
        // The same requests are sent on every stream: initialize and tools/call.
        Assert.All(replies.Where(r => r.GetProperty("id").GetRawText() != "4"), r => Assert.Equal(-32601, r.GetProperty("error").GetProperty("code").GetInt32()));
        Assert.All(replies.Where(r => r.GetProperty("id").GetRawText() == "4"), r => Assert.Equal("{}", r.GetProperty("result").GetRawText()));
        Assert.Equal(4, replies.Select(r => r.GetProperty("id").GetRawText()).Distinct().Count());
        Assert.Single(s.Host.TokenExchange.Calls);
    }

    [Theory]
    [InlineData("""{"type":"array"}""")]
    [InlineData("""[]""")]
    [InlineData("""{"properties":{}}""")]
    [InlineData("""{"type":"object","properties":[]}""")]
    [InlineData("""{"type":"object","required":"id"}""")]
    [InlineData("""{"type":"object","properties":{"a":{"$ref":"https://example.com/a.json"}}}""")]
    [InlineData("LARGE")]
    [InlineData("DEEP")]
    public async Task S10_RegistrationRefusesAnUnusableSchema(string schema)
    {
        schema = schema switch
        {
            "LARGE" => $$"""{"type":"object","description":"{{new string('x', 40_000)}}"}""",
            "DEEP" => """{"type":"object","properties":""" + string.Concat(Enumerable.Repeat("""{"a":""", 19)) + "{}" + new string('}', 19) + "}",
            _ => schema
        };
        await using var s = await WorkerScenario.StartAsync();
        using var refused = await s.AdminAsync(HttpMethod.Post, "enterprise-mcp/tools", new
        {
            toolName = Tool, endpointUrl = "https://erp.example.com/mcp", description = "d", isWrite = false, defaultSensitivity = "internal",
            inputSchema = JsonDocument.Parse(schema).RootElement
        }, HttpStatusCode.BadRequest);
        Assert.Equal("INVALID_INPUT_SCHEMA", refused.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task S10_RegisteredSchema_IsGivenToTheModel_AndSurvivesATogglingOfTheTool()
    {
        await using var s = await WorkerScenario.StartAsync();
        var schema = JsonDocument.Parse("""{"type":"object","properties":{"orderId":{"type":"string"}},"required":["orderId"]}""").RootElement;
        object Body(string name, bool isWrite, object inputSchema) => new
        {
            toolName = name, endpointUrl = "https://erp.example.com/mcp", description = "d", isWrite, defaultSensitivity = "internal",
            requiresExpectedVersion = isWrite, requiresIdempotencyKey = isWrite, inputSchema
        };
        (await s.AdminAsync(HttpMethod.Post, "enterprise-mcp/tools", Body("read", false, schema))).Dispose();
        // A versioned write is confirmed against `expectedVersion`, so its schema must declare it.
        (await s.AdminAsync(HttpMethod.Post, "enterprise-mcp/tools", Body("write", true, schema), HttpStatusCode.BadRequest)).Dispose();
        (await s.AdminAsync(HttpMethod.Post, "enterprise-mcp/tools", Body("write", true, new
        {
            type = "object",
            properties = new { amount = new { type = "number" }, expectedVersion = new { type = "string" } }
        }))).Dispose();
        (await s.AdminAsync(HttpMethod.Put, "enterprise-mcp/tools/read/enabled", new { enabled = false })).Dispose();
        (await s.AdminAsync(HttpMethod.Put, "enterprise-mcp/tools/read/enabled", new { enabled = true })).Dispose();

        IReadOnlyList<ToolDescriptor> offered = [];
        s.Host.ModelClient.SetHandler((req, _, _) =>
        {
            offered = req.Tools;
            return Task.FromResult(new CoreModelResponse("done", [], new CoreModelUsage(1, 1)));
        });
        await s.RunTurnAsync(await s.CreateSessionAsync());
        JsonElement Offered(string name) => JsonDocument.Parse(offered.Single(t => t.Name == name).ParametersSchemaJson!).RootElement;
        Assert.True(JsonElement.DeepEquals(schema, Offered("read")));
        Assert.Equal("number", Offered("write").GetProperty("properties").GetProperty("amount").GetProperty("type").GetString());
        Assert.Equal("""["expectedVersion"]""", Offered("write").GetProperty("required").GetRawText());
    }

    [Fact]
    public async Task R9_ParallelApprovals_NeverShareASession()
    {
        var endpoint = Answering(McpEndpoint.Text("committed", meta: Labelled));
        var (s, server) = await StartAsync(endpoint, isWrite: true);
        await using var _s = s;
        await using var _v = server;
        var cards = new List<(string SessionId, (string DecisionId, string Sha) Card)>();
        for (var i = 0; i < 6; i++)
            cards.Add(await CardAsync(s));
        var responses = await Task.WhenAll(cards.Select(c => s.ApproveAsync(c.SessionId, c.Card)));
        Assert.All(responses, r => { Assert.Equal(HttpStatusCode.OK, r.StatusCode); r.Dispose(); });
        Assert.Empty(endpoint.Violations);
        Assert.Equal(6, endpoint.Requests.Where(r => r.RpcMethod == "tools/call").Select(r => r.SessionId).Distinct().Count());
    }

    [Fact]
    public async Task S10_DatabaseFromBeforeInputSchemas_IsUpgraded()
    {
        var path = Path.Combine(Path.GetTempPath(), $"longe-worker-upgrade-{Guid.NewGuid():N}.db");
        try
        {
            var tool = new WorkerEnterpriseMcpToolRecord("t", "old", "https://erp.example.com/mcp", "d", false, SensitivityLevel.Internal, false, false, false, true, DateTimeOffset.UnixEpoch);
            using (var store = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = path }))
                await store.UpsertEnterpriseMcpToolAsync(tool);
            await using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await db.OpenAsync();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "ALTER TABLE enterprise_mcp_tools DROP COLUMN input_schema_json";
                await cmd.ExecuteNonQueryAsync();
            }
            using var reopened = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = path });
            Assert.Equal(tool, await reopened.GetEnterpriseMcpToolAsync("t", "old"));
            await reopened.UpsertEnterpriseMcpToolAsync(tool with { InputSchemaJson = """{"type":"object"}""" });
            Assert.Equal("""{"type":"object"}""", (await reopened.GetEnterpriseMcpToolAsync("t", "old"))!.InputSchemaJson);
        }
        finally
        {
            foreach (var file in new[] { path, $"{path}-wal", $"{path}-shm" })
                File.Delete(file);
        }
    }

    [Theory]
    [InlineData("invalid-utf8")]
    [InlineData("lone-surrogate")]
    [InlineData("batch")]
    public async Task S10_MalformedAnswer_IsAReadError_AndTheTurnGoesOn(string answer)
    {
        var endpoint = McpEndpoint.AnsweringCallsWith(async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.Body.WriteAsync(answer switch
            {
                "invalid-utf8" => new byte[] { (byte)'"', 0xff, 0xfe, (byte)'"' },
                "lone-surrogate" => """{"jsonrpc":"2.0","id":2,"result":{"content":[{"type":"text","text":"\ud800"}]}}"""u8.ToArray(),
                _ => """[{"jsonrpc":"2.0","id":2,"result":{"content":[]}}]"""u8.ToArray()
            });
        });
        var (s, server) = await StartAsync(endpoint, isWrite: false);
        await using var _s = s;
        await using var _v = server;
        Assert.Contains("不符合 MCP 协议", await ReadAsync(s, await s.CreateSessionAsync()));
    }

    // --- independent review of 86ec855 ---

    private static EnterpriseMcpHttpInvokeRequest Direct(string url, string tenant = "t", string account = "a", bool isWrite = true, string arguments = "{}") =>
        new(url, tenant, account, 1, $"token-{account}", "w", arguments, isWrite ? new EnterpriseWriteContract("r", "v1", "idem", "dec") : null);

    [Fact]
    public async Task R8_CookieOfOneEmployee_IsNeverSentForAnother()
    {
        var cookies = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var requests = 0;
        var endpoint = Answering(McpEndpoint.Text("x"));
        await using var server = await LoopbackServer.StartAsync(async ctx =>
        {
            Interlocked.Increment(ref requests);
            if (ctx.Request.Headers.TryGetValue("Cookie", out var cookie))
                cookies.Enqueue($"{ctx.Request.Path} {cookie}");
            ctx.Response.Headers.SetCookie = $"SSO={Guid.NewGuid():N}; Path=/";
            if (ctx.Request.Path == "/mcp")
                await endpoint.HandleAsync(ctx);
            else
                await ctx.Response.WriteAsync("{}");
        });
        using var enterprise = new HttpEnterpriseMcpClient();
        using var exchange = new Longe.Worker.Auth.HttpTokenExchangeClient(new() { ExchangeEndpoint = new Uri(server.Url("/token")), ServiceAssertionToken = "s" });
        using var employment = new Longe.Worker.Routines.HttpEmploymentStatusClient(new Uri(server.Url("/employment")));
        foreach (var (tenant, account) in new[] { ("t1", "alice"), ("t2", "bob") })
        {
            Assert.True((await enterprise.InvokeAsync(Direct(server.Url("/mcp"), tenant, account, isWrite: false))).Succeeded);
            await exchange.ExchangeAsync(new(tenant, account, 1, "w", Longe.Worker.Auth.TokenExchangePurpose.Interactive));
            await employment.CheckStatusAsync(tenant, account, 1);
        }
        Assert.True(requests >= 12);
        Assert.Empty(cookies);
        // The model client uses the same handler.
        using var handler = Longe.Worker.Policy.WorkerEndpointPolicy.CreateHandler();
        Assert.False(handler.UseCookies);
    }

    [Theory]
    [InlineData(500, false)]
    [InlineData(502, false)]
    [InlineData(504, false)]
    [InlineData(408, false)]
    [InlineData(307, false)]
    [InlineData(422, true)]
    [InlineData(403, true)]
    [InlineData(200, true)]
    public async Task R9_SessionIsEnded_OnlyWhenTheWriteProvablyFinished(int status, bool ended)
    {
        var endpoint = Answering(McpEndpoint.Text("done"));
        endpoint.Intercept = (ctx, method, _) =>
        {
            if (method != "tools/call" || status == 200)
                return Task.FromResult(false);
            ctx.Response.StatusCode = status;
            return Task.FromResult(true);
        };
        await using var server = await LoopbackServer.StartAsync(endpoint.HandleAsync);
        using var client = new HttpEnterpriseMcpClient();
        var response = await client.InvokeAsync(Direct(server.Url()));
        Assert.Equal(ended, response.Effect != EnterpriseCallEffect.Unknown);
        Assert.Equal(ended ? 1 : 0, endpoint.Requests.Count(r => r.HttpMethod == "DELETE"));
        Assert.Equal(0, endpoint.Count("notifications/cancelled"));
    }

    public static TheoryData<string> UnsendableArguments => new()
    {
        """{"expectedVersion":"v1","t":""" + new string('[', 62) + new string(']', 62) + "}",
        """{"expectedVersion":"v1","t":""" + new string('[', 30) + new string(']', 30) + "}",
        """{"expectedVersion":"v1","t":"\ud83d"}""",
        """{"expectedVersion":"v1","amount":1,"amount":1000000}""",
        "[]",
        "{"
    };

    [Theory]
    [MemberData(nameof(UnsendableArguments))]
    public async Task R2_ArgumentsThatCannotBeSent_AreRejectedUnsent_AndNeverReachACard(string arguments)
    {
        var endpoint = Answering(McpEndpoint.Text("x", meta: Labelled));
        var (s, server) = await StartAsync(endpoint, isWrite: true);
        await using var _s = s;
        await using var _v = server;
        using var client = new HttpEnterpriseMcpClient();
        var response = await client.InvokeAsync(Direct(server.Url("/mcp"), arguments: arguments));
        Assert.Equal((EnterpriseCallEffect.Rejected, "INVALID_TOOL_ARGUMENTS"), (response.Effect, response.ErrorCode));

        Assert.Contains("工具参数", await ReadAsync(s, await s.CreateSessionAsync(), arguments));
        Assert.Empty(endpoint.Requests);
    }

    [Fact]
    public async Task S10_ServerThatPollsWithAShortRetry_IsFollowedToTheResult()
    {
        var polls = 0;
        var endpoint = McpEndpoint.AnsweringCallsWith(async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("id: e0\nretry: 1\ndata: \n\n");
        });
        await using var server = await LoopbackServer.StartAsync(async ctx =>
        {
            if (!HttpMethods.IsGet(ctx.Request.Method))
            {
                await endpoint.HandleAsync(ctx);
                return;
            }
            var poll = Interlocked.Increment(ref polls);
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync(poll < 15
                ? $"id: e{poll}\nretry: 1\ndata: \n\n"
                : "data: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"content\":[]}}\n\n");
        });
        using var client = new HttpEnterpriseMcpClient();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(EnterpriseCallEffect.Completed, (await client.InvokeAsync(Direct(server.Url()))).Effect);
        Assert.Equal((15, 1), (polls, endpoint.Count("tools/call")));
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(3), "polls are at least 250 ms apart");
    }

    [Theory]
    [InlineData("EVENTS", McpFailure.TooLarge)]
    [InlineData("DEADLINE", McpFailure.TimedOut)]
    internal async Task S10_EndlessPolling_StopsAtTheEventLimitOrTheDeadline(string limit, McpFailure expected)
    {
        var endpoint = McpEndpoint.AnsweringCallsWith(ctx => Poll(ctx));
        await using var server = await LoopbackServer.StartAsync(ctx => HttpMethods.IsGet(ctx.Request.Method) ? Poll(ctx) : endpoint.HandleAsync(ctx));
        using var http = new HttpClient();
        var limits = limit == "EVENTS"
            ? new McpClientLimits(1 << 20, TimeSpan.FromSeconds(30)) { MaxEvents = 4 }
            : new McpClientLimits(1 << 20, TimeSpan.FromSeconds(1));
        await using var session = await McpClientSession.ConnectAsync(http, server.Url(), new Dictionary<string, string>(), limits, default);
        var call = McpToolCallRequest.Create("w", JsonDocument.Parse("{}").RootElement, meta: null, isWrite: true);
        Assert.Equal(expected, (await Assert.ThrowsAsync<McpException>(() => session.CallToolAsync(call, default))).Failure);

        static Task Poll(HttpContext ctx)
        {
            ctx.Response.ContentType = "text/event-stream";
            return ctx.Response.WriteAsync("id: e\nretry: 0\n\n");
        }
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"expectedVersion":{"type":"string"}},"type":"object"}""")]
    [InlineData("""{"type":"object","properties":{"expectedVersion":{"type":"string"},"a":{"type":"string","type":"number"}}}""")]
    [InlineData("""{"type":"object","properties":{"expectedVersion":{"type":"string"},"a":{"enum":[{"x":1,"\u0078":2}]}}}""")]
    [InlineData("""{"type":"object","properties":{"expectedVersion":{"type":"string"}},"required":null}""")]
    public async Task S10_SchemaWithDuplicateKeys_Is400(string schema)
    {
        await using var s = await WorkerScenario.StartAsync();
        using var body = JsonDocument.Parse($$"""
            {"toolName":"w","endpointUrl":"https://erp.example.com/mcp","description":"d","isWrite":true,"defaultSensitivity":"internal",
             "requiresExpectedVersion":true,"requiresIdempotencyKey":true,"inputSchema":{{schema}}}
            """);
        using var response = await s.Host.SendAsync(HttpMethod.Post, WorkerScenario.AdminPath("enterprise-mcp/tools"), s.AdminToken, body.RootElement);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_INPUT_SCHEMA", await WorkerScenario.ErrorCodeAsync(response));
    }
}
