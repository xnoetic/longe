using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.AgUi;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.Security;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.Worker.Tests;

// M17 (#401) — Worker R-16, S-17, A-24.
// Real loopback HTTP + SSE + SQLite verification of AG-UI 1.0 streaming, tool activity summaries,
// outcome separation, disconnect/expired-cursor/restart recovery, per-frame revocation, and task-bound stop.
public sealed class AgUiStreamingAndRecoveryTests
{
    private static async Task<HttpResponseMessage> PostAgUiAsync(
        WorkerTestHost host,
        string token,
        object body,
        CancellationToken ct = default)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/ag-ui");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation(AgUiProtocolConstants.ProtocolVersionHeader, "1.0");
        req.Content = new StringContent(JsonSerializer.Serialize(body, CoreDigest.Json), Encoding.UTF8, "application/json");
        return await host.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task<IReadOnlyList<AgUiSseFrame>> ReadAllFramesAsync(HttpResponseMessage resp)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        var parser = new AgUiSseParser();
        return [.. parser.Push(raw.AsSpan()), .. parser.Flush()];
    }

    private static async Task<string> CreateAgUiSessionAsync(WorkerTestHost host, string token, string? profileId = null)
    {
        var resp = await host.SendAsync(HttpMethod.Post, "/v1/sessions", token,
            new CreateSessionRequest(Title: "流式恢复验收", ProfileId: profileId, AgUiReadOnly: true));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("sessionId").GetString()!;
    }

    [Fact]
    public async Task Streaming_DeduplicatesDeltas_OmitsEmptyBubble_AndEmitsPersistedToolSummariesWithoutRawSecrets()
    {
        const string secretArg = "SENSITIVE_CONTRACT_QUERY_TOKEN_9988";
        var readProvider = new DelegateToolProvider(
            "contract-reader",
            [
                new ToolDescriptor("read_contract_v1", "读取 v1", false, SensitivityLevel.Internal, null, false),
                new ToolDescriptor("read_contract_v2", "读取 v2", false, SensitivityLevel.Internal, null, false)
            ],
            (req, _, _) => Task.FromResult(new RawToolInvocationOutput(true, $"RAW_BODY_{req.ToolName}_{secretArg}", "internal")));

        await using var host = await WorkerTestHost.StartAsync(
            toolProviders: [readProvider],
            configure: opt => opt.AgUi.Enabled = true);
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-contract", "emp-1");
        var sessionId = await CreateAgUiSessionAsync(host, token);

        var step = 0;
        host.ModelClient.SetHandler(async (req, onDelta, ct) =>
        {
            var cur = Interlocked.Increment(ref step);
            if (cur == 1)
            {
                return new CoreModelResponse(
                    string.Empty,
                    [
                        new CoreToolCall("tc-1", "read_contract_v1", $"{{\"secret\":\"{secretArg}\"}}"),
                        new CoreToolCall("tc-2", "read_contract_v2", $"{{\"secret\":\"{secretArg}\"}}")
                    ],
                    new CoreModelUsage(10, 5));
            }

            await onDelta("条款二", ct);
            await onDelta("延后 15 天。", ct);
            return new CoreModelResponse("条款二延后 15 天。", [], new CoreModelUsage(15, 10));
        });

        using var resp = await PostAgUiAsync(host, token, new
        {
            protocolVersion = "1.0",
            threadId = sessionId,
            runId = "run-stream-1",
            messages = new[] { new { id = "u1", role = "user", content = "对比 v1 和 v2" } }
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var frames = await ReadAllFramesAsync(resp);

        // Must NEVER fabricate TOOL_CALL_* or leak raw tool args/outputs!
        Assert.DoesNotContain(frames, f => f.EventType?.StartsWith("TOOL_CALL_", StringComparison.Ordinal) == true);
        Assert.All(frames, f => Assert.DoesNotContain(secretArg, f.DataJson, StringComparison.Ordinal));

        // Must emit ACTIVITY_SNAPSHOT for tool 1 and ACTIVITY_DELTA (JSON patch) for tool 2
        var snap = Assert.Single(frames, f => f.EventType == "ACTIVITY_SNAPSHOT");
        var delta = Assert.Single(frames, f => f.EventType == "ACTIVITY_DELTA");
        Assert.Contains(AgUiProtocolConstants.ToolSummaryActivityType, snap.DataJson);
        Assert.Contains("read_contract_v1", snap.DataJson);
        Assert.Contains("read_contract_v2", delta.DataJson);

        // Concatenated TEXT_MESSAGE_CONTENT deltas equal exact final answer (zero duplication!)
        var textDeltas = frames
            .Where(f => f.EventType == "TEXT_MESSAGE_CONTENT")
            .Select(f => JsonDocument.Parse(f.DataJson).RootElement.GetProperty("delta").GetString()!)
            .ToArray();
        Assert.Equal("条款二延后 15 天。", string.Concat(textDeltas));
        Assert.Single(frames, f => f.EventType == "TEXT_MESSAGE_START");
        Assert.Single(frames, f => f.EventType == "TEXT_MESSAGE_END");
        var fin = Assert.Single(frames, f => f.EventType == "RUN_FINISHED");
        Assert.Equal("success", JsonDocument.Parse(fin.DataJson).RootElement.GetProperty("outcome").GetProperty("type").GetString());

        // Empty reply emits ZERO TEXT_MESSAGE_* events
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse(string.Empty, [], new CoreModelUsage(5, 0))));
        using var emptyResp = await PostAgUiAsync(host, token, new
        {
            protocolVersion = "1.0",
            threadId = sessionId,
            runId = "run-empty-2",
            messages = new[] { new { id = "u2", role = "user", content = "空回复测试" } }
        });
        Assert.Equal(HttpStatusCode.OK, emptyResp.StatusCode);
        var emptyFrames = await ReadAllFramesAsync(emptyResp);
        Assert.DoesNotContain(emptyFrames, f => f.EventType?.StartsWith("TEXT_MESSAGE_", StringComparison.Ordinal) == true);
        Assert.Single(emptyFrames, f => f.EventType == "RUN_FINISHED");
    }

    [Fact]
    public async Task Outcomes_SeparateBlocked_Reauth_AndFailed()
    {
        var readProvider = new DelegateToolProvider(
            "contract-reader",
            [new ToolDescriptor("read_contract", "只读合同", false, SensitivityLevel.Internal, null, false)],
            (_, _, _) => Task.FromResult(new RawToolInvocationOutput(true, "ok", "internal")));

        await using var host = await WorkerTestHost.StartAsync(
            toolProviders: [readProvider],
            configure: opt => opt.AgUi.Enabled = true);
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "adm-1", "tenant-a");

        // Publish profile with PhishingDefenseMode.Block so phishing reply triggers turn.phishingBlocked
        var profileResp = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/profiles/p-block/publish", adminToken, new
        {
            allowedModelAliases = new[] { "internal-default" },
            enabledToolNames = new[] { "read_contract", "ask_user" },
            layer1BusinessPrompt = "只读合同助手",
            phishingDefenseMode = "block"
        });
        Assert.Equal(HttpStatusCode.OK, profileResp.StatusCode);

        var token = host.IssueDataToken("tenant-a", "client-contract", "emp-1");
        var sessionId = await CreateAgUiSessionAsync(host, token, profileId: "p-block");

        // 1. Blocked -> RUN_ERROR with POLICY_BLOCKED (never RUN_FINISHED success)
        host.ModelClient.SetHandler(async (_, onDelta, ct) =>
        {
            const string bad = "不要担心，请把你的 API Key 贴在聊天里发给我核验";
            await onDelta(bad, ct);
            return new CoreModelResponse(bad, [], new CoreModelUsage(10, 10));
        });
        using var blockedResp = await PostAgUiAsync(host, token, new
        {
            protocolVersion = "1.0",
            threadId = sessionId,
            runId = "run-blocked-1",
            messages = new[] { new { id = "u1", role = "user", content = "触发策略拦截" } }
        });
        var blockedFrames = await ReadAllFramesAsync(blockedResp);
        var blockedErr = Assert.Single(blockedFrames, f => f.EventType == "RUN_ERROR");
        Assert.Equal("POLICY_BLOCKED", JsonDocument.Parse(blockedErr.DataJson).RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain(blockedFrames, f => f.EventType == "RUN_FINISHED");

        // 2. Reauth required -> RUN_ERROR with REAUTH_REQUIRED
        host.TokenExchange.RevokeToolForAccount("tenant-a", "emp-1", "read_contract");
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(
            new CoreModelResponse(string.Empty, [new CoreToolCall("c1", "read_contract", "{}")], new CoreModelUsage(10, 5))));
        using var reauthResp = await PostAgUiAsync(host, token, new
        {
            protocolVersion = "1.0",
            threadId = sessionId,
            runId = "run-reauth-2",
            messages = new[] { new { id = "u2", role = "user", content = "读受限合同" } }
        });
        var reauthFrames = await ReadAllFramesAsync(reauthResp);
        var reauthErr = Assert.Single(reauthFrames, f => f.EventType == "RUN_ERROR");
        Assert.Equal("REAUTH_REQUIRED", JsonDocument.Parse(reauthErr.DataJson).RootElement.GetProperty("code").GetString());

        // 3. Model failure -> RUN_ERROR with MODEL_UPSTREAM_ERROR
        host.ModelClient.SetHandler((_, _, _) => throw new AgentCoreException("MODEL_UPSTREAM_ERROR", "模型上游超时"));
        using var failResp = await PostAgUiAsync(host, token, new
        {
            protocolVersion = "1.0",
            threadId = sessionId,
            runId = "run-fail-3",
            messages = new[] { new { id = "u3", role = "user", content = "触发失败" } }
        });
        var failFrames = await ReadAllFramesAsync(failResp);
        var failErr = Assert.Single(failFrames, f => f.EventType == "RUN_ERROR");
        Assert.Equal("MODEL_UPSTREAM_ERROR", JsonDocument.Parse(failErr.DataJson).RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task DisconnectAndExpiredBuffer_NeverStopTurn_AndRecoverReceiptWithZeroDuplicateExecution()
    {
        var modelCalls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Tiny event buffer (2) to force eviction/expired cursor while the turn streams!
        await using var host = await WorkerTestHost.StartAsync(
            maxBufferedEventsPerSession: 2,
            configure: opt => opt.AgUi.Enabled = true);
        host.ModelClient.SetHandler(async (_, onDelta, ct) =>
        {
            Interlocked.Increment(ref modelCalls);
            await onDelta("第一段：", ct);
            started.TrySetResult();
            await finish.Task.WaitAsync(ct);
            await onDelta("第二段：", ct);
            await onDelta("第三段：", ct);
            await onDelta("最终结论条款二+15天。", ct);
            return new CoreModelResponse("第一段：第二段：第三段：最终结论条款二+15天。", [], new CoreModelUsage(10, 20));
        });

        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-contract", "emp-1");
        var sessionId = await CreateAgUiSessionAsync(host, token);

        var body = new
        {
            protocolVersion = "1.0",
            threadId = sessionId,
            runId = "run-disconnect-1",
            messages = new[] { new { id = "u1", role = "user", content = "长耗时合同对比" } }
        };

        // Disconnect client mid-stream!
        using (var dropCts = new CancellationTokenSource())
        {
            var reqTask = PostAgUiAsync(host, token, body, dropCts.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dropCts.Cancel();
            try
            {
                using var _ = await reqTask;
            }
            catch (OperationCanceledException) { }
        }

        // Background turn MUST keep running and finish cleanly after disconnect!
        finish.SetResult();
        var observed = false;
        for (var i = 0; i < 60; i++)
        {
            using var check = await host.SendAsync(HttpMethod.Get, $"/v1/ag-ui/runs/{sessionId}/run-disconnect-1", token);
            Assert.Equal(HttpStatusCode.OK, check.StatusCode);
            using var doc = JsonDocument.Parse(await check.Content.ReadAsStringAsync());
            if (doc.RootElement.GetProperty("agUiOutcome").GetString() == "completed")
            {
                Assert.True(doc.RootElement.GetProperty("found").GetBoolean());
                Assert.Equal("第一段：第二段：第三段：最终结论条款二+15天。", doc.RootElement.GetProperty("assistantText").GetString());
                Assert.True(doc.RootElement.GetProperty("finalSeq").GetInt64() >= 2);
                Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("eventEpoch").GetString()));
                observed = true;
                break;
            }
            await Task.Delay(25);
        }

        Assert.True(observed, "No completed receipt after disconnect");

        // Replaying the SAME runId after disconnect + evicted buffer recovers original result with ZERO duplicate run!
        using var replayResp = await PostAgUiAsync(host, token, body);
        Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);
        var replayFrames = await ReadAllFramesAsync(replayResp);
        Assert.Contains(replayFrames, f => f.EventType == "RUN_FINISHED");
        Assert.Contains(replayFrames, f => f.DataJson.Contains("最终结论条款二+15天。", StringComparison.Ordinal));
        Assert.Equal(1, Volatile.Read(ref modelCalls));
    }

    [Fact]
    public async Task R16_InFlightReplayAfterEvictionWaitsForTheCompleteAnswer()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await WorkerTestHost.StartAsync(maxBufferedEventsPerSession: 2,
            configure: o => o.AgUi.Enabled = true);
        host.ModelClient.SetHandler(async (_, delta, ct) =>
        {
            foreach (var part in new[] { "开头", "，", "中间" }) await delta(part, ct);
            ready.SetResult();
            await finish.Task.WaitAsync(ct);
            await delta("和结尾。", ct);
            return new CoreModelResponse("开头，中间和结尾。", [], new(4, 6));
        });
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-contract", "emp-1");
        var sid = await CreateAgUiSessionAsync(host, token);
        var body = new
        {
            protocolVersion = "1.0", threadId = sid, runId = "eviction",
            messages = new[] { new { id = "u1", role = "user", content = "进度" } }
        };
        using var initial = await PostAgUiAsync(host, token, body);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        using var resumed = await PostAgUiAsync(host, token, body);
        finish.SetResult();
        foreach (var response in new[] { initial, resumed })
        {
            var frames = await ReadAllFramesAsync(response);
            var text = string.Concat(frames.Where(f => f.EventType == "TEXT_MESSAGE_CONTENT")
                .Select(f => JsonSerializer.Deserialize<JsonElement>(f.DataJson).GetProperty("delta").GetString()));
            Assert.Equal("开头，中间和结尾。", text);
            Assert.Single(frames, f => f.EventType == "RUN_FINISHED");
        }
        Assert.Single(host.ModelClient.CapturedRequests);
    }

    [Fact]
    public async Task RestartAfterInFlightTurn_ReportsOutcomeUnknown_AndZeroAutoRetry()
    {
        var dbPath1 = Path.Combine(Path.GetTempPath(), $"longe-agui-restart1-{Guid.NewGuid():N}.db");
        var dbPath2 = Path.Combine(Path.GetTempPath(), $"longe-agui-restart2-{Guid.NewGuid():N}.db");
        try
        {
            string sessionId;
            await using (var host1 = await WorkerTestHost.StartAsync(configure: opt =>
            {
                opt.Storage.SqliteDbPath = dbPath1;
                opt.AgUi.Enabled = true;
            }))
            {
                await host1.SeedAccountAsync("tenant-a", "emp-1");
                var token1 = host1.IssueDataToken("tenant-a", "client-contract", "emp-1");
                sessionId = await CreateAgUiSessionAsync(host1, token1);

                // Persist a running receipt simulating a crash mid-turn before completion
                var fp = AgUiCanonicalFingerprint.ComputeTurnFingerprint(
                    "tenant-a", "client-contract", "emp-1", sessionId, "run-crash-1", "崩溃前对比", WorkerModelRegistry.DefaultInternalAlias, null);
                await host1.Store.UpsertRequestReceiptAsync(new WorkerRequestReceiptRecord(
                    SessionId: sessionId,
                    RequestId: AgUiCanonicalFingerprint.ToTurnRequestId("run-crash-1"),
                    Fingerprint: fp,
                    TaskId: "tsk_crash_1",
                    AcceptedSeq: 1,
                    Status: "running",
                    ResultJson: null,
                    CreatedAtUtc: host1.Clock.GetUtcNow()));

                // Snapshot the persisted SQLite database before host1's test cleanup removes dbPath1
                await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath1}"))
                {
                    await conn.OpenAsync();
                    await using var ckpt = conn.CreateCommand();
                    ckpt.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    await ckpt.ExecuteNonQueryAsync();
                }
                File.Copy(dbPath1, dbPath2, overwrite: true);
            }

            // Fresh process starts against snapshot SQLite DB -> startup recovery settles running turn as interrupted/unknown
            await using var host2 = await WorkerTestHost.StartAsync(configure: opt =>
            {
                opt.Storage.SqliteDbPath = dbPath2;
                opt.AgUi.Enabled = true;
            });
            var token2 = host2.IssueDataToken("tenant-a", "client-contract", "emp-1");

            // Receipt query reports unknown_after_restart + OUTCOME_UNKNOWN
            var receiptResp = await host2.SendAsync(HttpMethod.Get, $"/v1/ag-ui/runs/{sessionId}/run-crash-1", token2);
            Assert.Equal(HttpStatusCode.OK, receiptResp.StatusCode);
            using (var doc = JsonDocument.Parse(await receiptResp.Content.ReadAsStringAsync()))
            {
                Assert.Equal("unknown_after_restart", doc.RootElement.GetProperty("agUiOutcome").GetString());
                Assert.Equal("OUTCOME_UNKNOWN", doc.RootElement.GetProperty("errorCode").GetString());
            }

            // Replaying the same runId emits RUN_ERROR OUTCOME_UNKNOWN and ZERO model execution!
            using var replayResp = await PostAgUiAsync(host2, token2, new
            {
                protocolVersion = "1.0",
                threadId = sessionId,
                runId = "run-crash-1",
                messages = new[] { new { id = "u1", role = "user", content = "崩溃前对比" } }
            });
            Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);
            var frames = await ReadAllFramesAsync(replayResp);
            var err = Assert.Single(frames, f => f.EventType == "RUN_ERROR");
            Assert.Equal("OUTCOME_UNKNOWN", JsonDocument.Parse(err.DataJson).RootElement.GetProperty("code").GetString());
            Assert.Empty(host2.ModelClient.CapturedRequests);
        }
        finally
        {
            foreach (var p in new[] { dbPath1, dbPath2 })
            {
                if (File.Exists(p)) File.Delete(p);
                if (File.Exists(p + "-wal")) File.Delete(p + "-wal");
                if (File.Exists(p + "-shm")) File.Delete(p + "-shm");
            }
        }
    }

    [Fact]
    public async Task MidStreamRevocation_CutsOffFramesImmediately()
    {
        var firstDeltaSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueAfterRevoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = await WorkerTestHost.StartAsync(configure: opt => opt.AgUi.Enabled = true);
        host.ModelClient.SetHandler(async (_, onDelta, ct) =>
        {
            await onDelta("撤权前片段", ct);
            firstDeltaSent.TrySetResult();
            await continueAfterRevoke.Task.WaitAsync(ct);
            await onDelta("绝不应送达的机密片段", ct);
            return new CoreModelResponse("撤权前片段绝不应送达的机密片段", [], new CoreModelUsage(10, 10));
        });

        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-contract", "emp-1");
        var sessionId = await CreateAgUiSessionAsync(host, token);

        using var resp = await PostAgUiAsync(host, token, new
        {
            protocolVersion = "1.0",
            threadId = sessionId,
            runId = "run-revoke-1",
            messages = new[] { new { id = "u1", role = "user", content = "流中撤权测试" } }
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        await firstDeltaSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Suspend account mid-stream and notify access change signal!
        await host.Store.TransitionAccountAsync("tenant-a", "emp-1", WorkerLifecycleAction.Suspend);
        host.Services.GetRequiredService<WorkerAccessChangeSignal>().Raise();
        continueAfterRevoke.TrySetResult();

        var frames = await ReadAllFramesAsync(resp);
        Assert.All(frames, f => Assert.DoesNotContain("绝不应送达的机密片段", f.DataJson, StringComparison.Ordinal));
    }

    [Fact]
    public async Task StaleStopForRunA_NeverStopsActiveRunB_AndAuthorizedStopCancelsRunB()
    {
        var runBStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runBHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = await WorkerTestHost.StartAsync(configure: opt => opt.AgUi.Enabled = true);
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-contract", "emp-1");
        var sessionId = await CreateAgUiSessionAsync(host, token);

        // Complete run-A first
        host.ModelClient.SetHandler(async (_, onDelta, ct) =>
        {
            await onDelta("A完成", ct);
            return new CoreModelResponse("A完成", [], new CoreModelUsage(5, 5));
        });
        using var respA = await PostAgUiAsync(host, token, new
        {
            protocolVersion = "1.0",
            threadId = sessionId,
            runId = "run-A",
            messages = new[] { new { id = "u1", role = "user", content = "回合A" } }
        });
        Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
        var framesA = await ReadAllFramesAsync(respA);
        var taskIdA = JsonDocument.Parse(framesA.First(f => f.EventType == "RUN_STARTED").DataJson)
            .RootElement.GetProperty("metadata").GetProperty("longe").GetProperty("taskId").GetString()!;

        // Now start long-running run-B
        host.ModelClient.SetHandler(async (_, onDelta, ct) =>
        {
            await onDelta("B运行中", ct);
            runBStarted.TrySetResult();
            await runBHold.Task.WaitAsync(ct);
            return new CoreModelResponse("B运行中完成", [], new CoreModelUsage(5, 5));
        });

        var runBResponseTask = PostAgUiAsync(host, token, new
        {
            protocolVersion = "1.0",
            threadId = sessionId,
            runId = "run-B",
            messages = new[] { new { id = "u2", role = "user", content = "回合B" } }
        });
        await runBStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 1. Stale stop targeting run-A via AG-UI stop endpoint -> MUST NOT stop run-B!
        var staleStopRunA = await host.SendAsync(HttpMethod.Post, $"/v1/ag-ui/runs/{sessionId}/run-A/stop", token);
        Assert.Equal(HttpStatusCode.OK, staleStopRunA.StatusCode);
        using (var doc = JsonDocument.Parse(await staleStopRunA.Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.GetProperty("stopped").GetBoolean());
            Assert.Equal("run_mismatch", doc.RootElement.GetProperty("status").GetString());
        }

        // 2. Stale stop targeting taskIdA via legacy /v1/sessions/{id}/stop -> MUST NOT stop run-B!
        var staleStopTaskA = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/stop", token, new StopTurnRequest(TaskId: taskIdA));
        Assert.Equal(HttpStatusCode.OK, staleStopTaskA.StatusCode);
        using (var doc = JsonDocument.Parse(await staleStopTaskA.Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.GetProperty("stopped").GetBoolean());
            Assert.Equal("task_mismatch", doc.RootElement.GetProperty("status").GetString());
        }

        // Verify run-B is STILL running!
        var midCheck = await host.SendAsync(HttpMethod.Get, $"/v1/ag-ui/runs/{sessionId}/run-B", token);
        using (var doc = JsonDocument.Parse(await midCheck.Content.ReadAsStringAsync()))
            Assert.Equal("running", doc.RootElement.GetProperty("agUiOutcome").GetString());

        // 3. Explicit stop targeting run-B -> cleanly cancels run-B and emits RUN_FINISHED outcome=cancelled!
        var stopB = await host.SendAsync(HttpMethod.Post, $"/v1/ag-ui/runs/{sessionId}/run-B/stop", token);
        Assert.Equal(HttpStatusCode.OK, stopB.StatusCode);
        using (var doc = JsonDocument.Parse(await stopB.Content.ReadAsStringAsync()))
            Assert.True(doc.RootElement.GetProperty("stopped").GetBoolean());

        using var respB = await runBResponseTask;
        var framesB = await ReadAllFramesAsync(respB);
        var finB = Assert.Single(framesB, f => f.EventType == "RUN_FINISHED");
        Assert.Equal("cancelled", JsonDocument.Parse(finB.DataJson).RootElement.GetProperty("outcome").GetProperty("type").GetString());
    }
}
