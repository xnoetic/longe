using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.AgUi;
using Longe.Agent.Core.Ports;
using Longe.Worker.Sessions;

namespace Longe.Worker.Tests;

// M17 (#407) — Worker R-15, S-18, A-26.
// Full disable & re-enable drill across three real Worker lifecycles sharing the same checkpointed SQLite DB:
// 1. Enabled: completes an AG-UI contract turn and creates a separate empty native session.
// 2. Disabled (AgUi.Enabled=false): POST /v1/ag-ui, GET /v1/ag-ui/runs/..., and POST .../stop all return 503 AGUI_DISABLED
//    with 0 model calls, while the native snapshot retrieves the prior answer and the regular session accepts a turn.
// 3. Re-enabled (AgUi.Enabled=true): startup performs 0 automatic replays of prior actions; prior receipt remains queryable;
//    idempotent resend of completed runId replays original result with 0 new model calls.
public sealed class AgUiDisableDrillTests
{
    private static async Task SnapshotSqliteAsync(string srcDb, string dstDb)
    {
        await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={srcDb}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync();
        }
        File.Copy(srcDb, dstDb, overwrite: true);
    }

    private static async Task<HttpResponseMessage> PostAgUiAsync(WorkerTestHost host, string token, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/ag-ui");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation(AgUiProtocolConstants.ProtocolVersionHeader, "1.0");
        req.Content = new StringContent(JsonSerializer.Serialize(body, CoreDigest.Json), Encoding.UTF8, "application/json");
        return await host.Client.SendAsync(req);
    }

    [Fact]
    public async Task DisableEntry_BlocksNewAgUiWith503_PreservesPriorReceiptsAndLegacyEntry_AndReEnableZeroAutoReplay()
    {
        var db1 = Path.Combine(Path.GetTempPath(), $"longe-agui-drill1-{Guid.NewGuid():N}.db");
        var db2 = Path.Combine(Path.GetTempPath(), $"longe-agui-drill2-{Guid.NewGuid():N}.db");
        var db3 = Path.Combine(Path.GetTempPath(), $"longe-agui-drill3-{Guid.NewGuid():N}.db");

        try
        {
            string agUiSessionId;
            string nativeSessionId;
            string? originalTask;
            const string completedRunId = "drill-contract-r1";
            const string expectedAnswer = "第二期付款条件由 30 天延后至 45 天，延后 15 天。";

            // === Phase 1: AG-UI Enabled ===
            await using (var host1 = await WorkerTestHost.StartAsync(configure: opt =>
            {
                opt.Storage.SqliteDbPath = db1;
                opt.AgUi.Enabled = true;
            }))
            {
                var p1Calls = 0;
                host1.ModelClient.SetHandler((_, _, _) =>
                {
                    Interlocked.Increment(ref p1Calls);
                    return Task.FromResult(new CoreModelResponse(expectedAnswer, [], new CoreModelUsage(12, 18)));
                });

                await host1.SeedAccountAsync("tenant-a", "emp-1");
                var token = host1.IssueDataToken("tenant-a", "client-contract", "emp-1");

                // Dedicated AG-UI session + regular legacy embedded session
                var agUiCreate = await host1.SendAsync(HttpMethod.Post, "/v1/sessions", token,
                    new CreateSessionRequest(Title: "AG-UI 演练会话", AgUiReadOnly: true));
                Assert.Equal(HttpStatusCode.Created, agUiCreate.StatusCode);
                using (var d = JsonDocument.Parse(await agUiCreate.Content.ReadAsStringAsync()))
                    agUiSessionId = d.RootElement.GetProperty("sessionId").GetString()!;

                var nativeCreate = await host1.SendAsync(HttpMethod.Post, "/v1/sessions", token,
                    new CreateSessionRequest(Title: "原入口会话", AgUiReadOnly: false));
                Assert.Equal(HttpStatusCode.Created, nativeCreate.StatusCode);
                using (var d = JsonDocument.Parse(await nativeCreate.Content.ReadAsStringAsync()))
                    nativeSessionId = d.RootElement.GetProperty("sessionId").GetString()!;

                var client = new AgUiHttpSseClient(host1.Client);
                var run = await client.RunAsync(new AgUiClientRunRequest(
                    ThreadId: agUiSessionId,
                    RunId: completedRunId,
                    Messages: [new AgUiMessage("u1", "user", JsonDocument.Parse("\"比较两版合同付款条件\"").RootElement.Clone())]), token);
                Assert.True(run.IsProtocolSuccess);
                originalTask = run.TaskId;
                Assert.False(string.IsNullOrEmpty(originalTask));
                Assert.Equal(expectedAnswer, run.TextContent);
                Assert.Equal(1, Volatile.Read(ref p1Calls));

                await SnapshotSqliteAsync(db1, db2);
            }

            // === Phase 2: AG-UI Disabled (LongeWorker:AgUi:Enabled = false) ===
            await using (var host2 = await WorkerTestHost.StartAsync(configure: opt =>
            {
                opt.Storage.SqliteDbPath = db2;
                opt.AgUi.Enabled = false;
            }))
            {
                var p2AgUiCalls = 0;
                host2.ModelClient.SetHandler((_, _, _) =>
                {
                    Interlocked.Increment(ref p2AgUiCalls);
                    return Task.FromResult(new CoreModelResponse("原生工作台回复正常。", [], new CoreModelUsage(5, 5)));
                });

                var token = host2.IssueDataToken("tenant-a", "client-contract", "emp-1");

                // All AG-UI endpoints immediately return 503 AGUI_DISABLED with 0 model executions!
                using (var postResp = await PostAgUiAsync(host2, token, new
                {
                    protocolVersion = "1.0",
                    threadId = agUiSessionId,
                    runId = "drill-new-when-disabled",
                    messages = new[] { new { id = "u2", role = "user", content = "关闭后尝试新请求" } }
                }))
                {
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, postResp.StatusCode);
                    Assert.Contains("AGUI_DISABLED", await postResp.Content.ReadAsStringAsync());
                }

                var getReceiptResp = await host2.SendAsync(HttpMethod.Get, $"/v1/ag-ui/runs/{agUiSessionId}/{completedRunId}", token);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, getReceiptResp.StatusCode);
                Assert.Contains("AGUI_DISABLED", await getReceiptResp.Content.ReadAsStringAsync());

                var stopResp = await host2.SendAsync(HttpMethod.Post, $"/v1/ag-ui/runs/{agUiSessionId}/{completedRunId}/stop", token);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, stopResp.StatusCode);
                Assert.Contains("AGUI_DISABLED", await stopResp.Content.ReadAsStringAsync());
                Assert.Equal(0, Volatile.Read(ref p2AgUiCalls));
                Assert.Empty(host2.ModelClient.CapturedRequests);

                // Original native /v1/sessions/{id} STILL retrieves prior AG-UI committed receipt & answer!
                var snapshotResp = await host2.SendAsync(HttpMethod.Get, $"/v1/sessions/{agUiSessionId}", token);
                Assert.Equal(HttpStatusCode.OK, snapshotResp.StatusCode);
                var snapshotJson = await snapshotResp.Content.ReadAsStringAsync();
                Assert.Contains(expectedAnswer, snapshotJson);

                // Original native non-AG-UI session STILL accepts and runs turns cleanly!
                var nativeTurn = await host2.SendAsync(HttpMethod.Post, $"/v1/sessions/{nativeSessionId}/turns", token,
                    new SubmitTurnRequest("native-r1", "关闭 AG-UI 后原入口仍正常对话"));
                Assert.Equal(HttpStatusCode.Accepted, nativeTurn.StatusCode);
                var nativeCompleted = false;
                for (var i = 0; i < 40; i++)
                {
                    var nativeSnap = await host2.SendAsync(HttpMethod.Get, $"/v1/sessions/{nativeSessionId}", token);
                    if ((await nativeSnap.Content.ReadAsStringAsync()).Contains("原生工作台回复正常。", StringComparison.Ordinal))
                    {
                        nativeCompleted = true;
                        break;
                    }
                    await Task.Delay(25);
                }
                Assert.True(nativeCompleted);
                Assert.Equal(1, Volatile.Read(ref p2AgUiCalls));

                await SnapshotSqliteAsync(db2, db3);
            }

            // === Phase 3: Re-enabled (LongeWorker:AgUi:Enabled = true) -> ZERO automatic replay! ===
            await using (var host3 = await WorkerTestHost.StartAsync(configure: opt =>
            {
                opt.Storage.SqliteDbPath = db3;
                opt.AgUi.Enabled = true;
            }))
            {
                var p3Calls = 0;
                host3.ModelClient.SetHandler((_, _, _) =>
                {
                    Interlocked.Increment(ref p3Calls);
                    return Task.FromResult(new CoreModelResponse("SHOULD_NOT_AUTO_REPLAY", [], new CoreModelUsage(1, 1)));
                });

                // Captures start before the app boots, including calls before SetHandler was installed.
                Assert.Empty(host3.ModelClient.CapturedRequests);

                var token = host3.IssueDataToken("tenant-a", "client-contract", "emp-1");
                var receiptResp = await host3.SendAsync(HttpMethod.Get, $"/v1/ag-ui/runs/{agUiSessionId}/{completedRunId}", token);
                Assert.Equal(HttpStatusCode.OK, receiptResp.StatusCode);
                using (var doc = JsonDocument.Parse(await receiptResp.Content.ReadAsStringAsync()))
                {
                    Assert.True(doc.RootElement.GetProperty("found").GetBoolean());
                    Assert.Equal("completed", doc.RootElement.GetProperty("agUiOutcome").GetString());
                    Assert.Equal(originalTask, doc.RootElement.GetProperty("taskId").GetString());
                    Assert.Equal(expectedAnswer, doc.RootElement.GetProperty("assistantText").GetString());
                }

                // Exact idempotent replay of prior completed runId returns cached result with ZERO new model calls!
                var client = new AgUiHttpSseClient(host3.Client);
                var replayed = await client.RunAsync(new AgUiClientRunRequest(
                    ThreadId: agUiSessionId,
                    RunId: completedRunId,
                    Messages: [new AgUiMessage("u1", "user", JsonDocument.Parse("\"比较两版合同付款条件\"").RootElement.Clone())]), token);
                Assert.True(replayed.IsProtocolSuccess);
                Assert.Equal(originalTask, replayed.TaskId);
                Assert.Empty(host3.ModelClient.CapturedRequests);
                Assert.Equal(expectedAnswer, replayed.TextContent);
                Assert.Equal(0, Volatile.Read(ref p3Calls));
            }
        }
        finally
        {
            foreach (var f in new[] { db1, db2, db3, $"{db1}-wal", $"{db1}-shm", $"{db2}-wal", $"{db2}-shm", $"{db3}-wal", $"{db3}-shm" })
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }
    }
}
