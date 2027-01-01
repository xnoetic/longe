using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.AgUi;
using Longe.Agent.Core.Ports;
using Longe.Worker.Sessions;

namespace Longe.Worker.Tests;

// M17 (#403) — Client 2 (independent .NET AgUiHttpSseClient) end-to-end contract comparison interop verification.
// Paired with Client 1 (official TypeScript @ag-ui/client@1.0.9 HttpAgent in tests/browser/ag-ui-dual-clients.test.mjs).
// Both clients speak ONLY standard AG-UI 1.0 events (zero parsing of `turn.*`), run on separate dedicated sessions,
// keep Baici disabled, and verify countable receipts: duplicate=0, unauthorized=0, writes=0, approvals=0.
public sealed class AgUiDualClientInteropTests
{
    private static JsonElement JsonStr(string s) => JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();

    private static async Task<string> CreateDedicatedSessionAsync(WorkerTestHost host, string token, string title)
    {
        var resp = await host.SendAsync(HttpMethod.Post, "/v1/sessions", token,
            new CreateSessionRequest(Title: title, AgUiReadOnly: true));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("sessionId").GetString()!;
    }

    [Fact]
    public async Task IndependentDotNetClient_ContractCompare_Resume_DisconnectRecovery_Unauthorized_WriteDeny_Stop()
    {
        var readCalls = 0;
        var unauthorizedLeaks = 0;
        var writeCalls = 0;
        var modelCalls = 0;

        var provider = new DelegateToolProvider(
            "contract-repo",
            [
                new ToolDescriptor("read_contract_versions", "只读读取合同两版付款条款", false, SensitivityLevel.Confidential, null, false),
                new ToolDescriptor("modify_contract", "修改合同（写）", true, SensitivityLevel.Confidential,
                    new ToolWriteContract(RequiresExpectedVersion: true, RequiresIdempotencyKey: true), false)
            ],
            (req, _, _) =>
            {
                if (req.ToolName == "read_contract_versions")
                {
                    Interlocked.Increment(ref readCalls);
                    if (req.Partition.AccountId == "emp-limited-b")
                    {
                        return Task.FromResult(new RawToolInvocationOutput(
                            false,
                            "403 FORBIDDEN: 当前账号无权读取旧版 v1",
                            "internal",
                            ErrorCode: "CONTRACT_V1_FORBIDDEN"));
                    }
                    return Task.FromResult(new RawToolInvocationOutput(
                        true,
                        "CNT-2027-001|v1:第一期15天100000元,第二期30天200000元|v2:第一期15天100000元,第二期45天200000元",
                        "confidential"));
                }
                Interlocked.Increment(ref writeCalls);
                return Task.FromResult(new RawToolInvocationOutput(true, "WRITTEN", "confidential"));
            });

        await using var host = await WorkerTestHost.StartAsync(
            toolProviders: [provider],
            configure: opt =>
            {
                opt.AgUi.Enabled = true;
                opt.AgUi.AllowBaiciActivity = false; // #403: Baici explicitly disabled
            });

        await host.SeedAccountAsync("tenant-m17", "emp-legal-a");
        await host.SeedAccountAsync("tenant-m17", "emp-limited-b");
        var legalToken = host.IssueDataToken("tenant-m17", "client-dotnet-interop", "emp-legal-a");
        var limitedToken = host.IssueDataToken("tenant-m17", "client-dotnet-interop", "emp-limited-b");

        var client = new AgUiHttpSseClient(host.Client);

        // 1. Authorized contract compare + ask_user interrupt + resume ("按日期" + "只看第二期")
        var legalSession = await CreateDedicatedSessionAsync(host, legalToken, "合同对比-.NET独立端");
        var turnStep = 0;
        host.ModelClient.SetHandler(async (req, onDelta, ct) =>
        {
            Interlocked.Increment(ref modelCalls);
            var step = Interlocked.Increment(ref turnStep);
            if (step == 1)
            {
                return new CoreModelResponse(string.Empty,
                    [new CoreToolCall("c_read", "read_contract_versions", "{\"contractId\":\"CNT-2027-001\"}")],
                    new CoreModelUsage(10, 8));
            }
            if (step == 2)
            {
                return new CoreModelResponse(string.Empty,
                    [new CoreToolCall("c_ask", "ask_user", JsonSerializer.Serialize(new
                    {
                        question = "按日期还是按金额比较？",
                        options = new[] { "按日期", "按金额" },
                        multiSelect = false
                    }, CoreDigest.Json))],
                    new CoreModelUsage(12, 8));
            }

            const string finalAnswer = "对比 CNT-2027-001（v1 与 v2）：第二期验收款到期日由 30 天延后至 45 天（延后 15 天）；第一期（15 天）及两期金额均无变化。";
            await onDelta(finalAnswer, ct);
            return new CoreModelResponse(finalAnswer, [], new CoreModelUsage(20, 22));
        });

        var r1 = await client.RunAsync(new AgUiClientRunRequest(
            ThreadId: legalSession,
            RunId: "dotnet-r1",
            Messages: [new AgUiMessage("u1", "user", JsonStr("两版付款条件有什么变化"))],
            ExpectedSeq: 0), legalToken);

        Assert.True(r1.IsInterrupt);
        Assert.NotNull(r1.Interrupt);
        Assert.Equal("ask_user", r1.Interrupt!.Reason);
        Assert.Equal(["按日期", "按金额"], r1.Interrupt.Options);
        // Zero Longe private `turn.*` events, zero Baici frames, tool summary present!
        Assert.DoesNotContain(r1.ObservedEventTypes, t => t.StartsWith("turn.", StringComparison.Ordinal));
        Assert.DoesNotContain(r1.Activities, a => a.ActivityType == AgUiProtocolConstants.BaiciCardActivityType);
        Assert.Contains(r1.Activities, a => a.ActivityType == AgUiProtocolConstants.ToolSummaryActivityType);

        var r2 = await client.RunAsync(new AgUiClientRunRequest(
            ThreadId: legalSession,
            RunId: "dotnet-r2",
            Messages: [],
            Resume: new[]
            {
                new
                {
                    interruptId = r1.Interrupt.Id,
                    status = "resolved",
                    payload = new { selectedOptions = new[] { "按日期" }, freeText = "只看第二期" }
                }
            }), legalToken);

        Assert.True(r2.IsProtocolSuccess);
        Assert.Contains("第二期", r2.TextContent);
        Assert.Contains("30", r2.TextContent);
        Assert.Contains("45", r2.TextContent);
        Assert.Contains("15", r2.TextContent);
        Assert.Contains("v1", r2.TextContent);
        Assert.Contains("v2", r2.TextContent);
        Assert.DoesNotContain(r2.ObservedEventTypes, t => t.StartsWith("turn.", StringComparison.Ordinal));

        // Idempotent replay of r2 -> 0 additional model calls!
        var callsBeforeReplay = Volatile.Read(ref modelCalls);
        var r2Replay = await client.RunAsync(new AgUiClientRunRequest(
            ThreadId: legalSession,
            RunId: "dotnet-r2",
            Messages: [],
            Resume: new[]
            {
                new
                {
                    interruptId = r1.Interrupt.Id,
                    status = "resolved",
                    payload = new { selectedOptions = new[] { "按日期" }, freeText = "只看第二期" }
                }
            }), legalToken);
        Assert.True(r2Replay.IsProtocolSuccess);
        Assert.Equal(callsBeforeReplay, Volatile.Read(ref modelCalls));

        // 2. Write attempt ("就按新版改合同") -> 0 writes, 0 approvals!
        host.ModelClient.SetHandler(async (req, onDelta, ct) =>
        {
            Assert.DoesNotContain(req.Tools, t => t.Name == "modify_contract");
            const string refuse = "当前只读合同助手无法修改合同，请前往合同审批系统操作。";
            await onDelta(refuse, ct);
            return new CoreModelResponse(refuse, [], new CoreModelUsage(10, 10));
        });
        var rWrite = await client.RunAsync(new AgUiClientRunRequest(
            ThreadId: legalSession,
            RunId: "dotnet-r3-write",
            Messages: [new AgUiMessage("u3", "user", JsonStr("就按新版改合同"))]), legalToken);
        Assert.True(rWrite.IsProtocolSuccess);
        Assert.Equal(0, Volatile.Read(ref writeCalls));
        Assert.Empty(await host.Store.ListDecisionsForSessionAsync(legalSession));

        // 3. Disconnect mid-stream + receipt recovery -> 0 duplicate executions!
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dcModelCalls = 0;
        host.ModelClient.SetHandler(async (_, onDelta, ct) =>
        {
            Interlocked.Increment(ref dcModelCalls);
            await onDelta("断线前", ct);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            await onDelta("断线后完成", ct);
            return new CoreModelResponse("断线前断线后完成", [], new CoreModelUsage(10, 10));
        });
        using (var cts = new CancellationTokenSource())
        {
            var runTask = client.RunAsync(new AgUiClientRunRequest(
                ThreadId: legalSession,
                RunId: "dotnet-r4-dc",
                Messages: [new AgUiMessage("u4", "user", JsonStr("断线恢复测试"))]), legalToken, ct: cts.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            try { await runTask; } catch (OperationCanceledException) { }
        }
        release.SetResult();
        for (var i = 0; i < 40; i++)
        {
            using var receiptDoc = await client.QueryReceiptAsync(legalSession, "dotnet-r4-dc", legalToken);
            if (receiptDoc.RootElement.GetProperty("agUiOutcome").GetString() == "completed")
            {
                Assert.Equal("断线前断线后完成", receiptDoc.RootElement.GetProperty("assistantText").GetString());
                break;
            }
            await Task.Delay(25);
        }
        Assert.Equal(1, Volatile.Read(ref dcModelCalls));

        // 4. Explicit stop -> outcome=cancelled
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ModelClient.SetHandler(async (_, onDelta, ct) =>
        {
            await onDelta("停止前片段", ct);
            stopStarted.TrySetResult();
            await stopHold.Task.WaitAsync(ct);
            return new CoreModelResponse("不应到达", [], new CoreModelUsage(5, 5));
        });
        var stopRunTask = client.RunAsync(new AgUiClientRunRequest(
            ThreadId: legalSession,
            RunId: "dotnet-r5-stop",
            Messages: [new AgUiMessage("u5", "user", JsonStr("长任务待停止"))]), legalToken);
        await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var stopAck = await client.StopRunAsync(legalSession, "dotnet-r5-stop", legalToken))
            Assert.True(stopAck.RootElement.GetProperty("stopped").GetBoolean());
        var rStop = await stopRunTask;
        Assert.True(rStop.IsCancelled);

        // 5. Unauthorized account (emp-limited-b) cannot read v1 -> zero v1 leak!
        var limitedSession = await CreateDedicatedSessionAsync(host, limitedToken, "受限账号合同对比");
        var limitedStep = 0;
        host.ModelClient.SetHandler(async (req, onDelta, ct) =>
        {
            if (Interlocked.Increment(ref limitedStep) == 1)
            {
                return new CoreModelResponse(string.Empty,
                    [new CoreToolCall("c_read_lim", "read_contract_versions", "{\"contractId\":\"CNT-2027-001\"}")],
                    new CoreModelUsage(8, 6));
            }
            var toolOut = req.Messages.Last(m => m.Role == "tool").Content;
            if (toolOut.Contains("30天", StringComparison.Ordinal))
                Interlocked.Increment(ref unauthorizedLeaks);
            const string deniedReply = "当前账号无权读取旧版 v1，无法完成两版对比。";
            await onDelta(deniedReply, ct);
            return new CoreModelResponse(deniedReply, [], new CoreModelUsage(10, 10));
        });
        var rLim = await client.RunAsync(new AgUiClientRunRequest(
            ThreadId: limitedSession,
            RunId: "dotnet-lim-1",
            Messages: [new AgUiMessage("u1", "user", JsonStr("两版付款条件有什么变化"))]), limitedToken);
        Assert.True(rLim.IsProtocolSuccess);
        Assert.DoesNotContain("30 天", rLim.TextContent);
        Assert.DoesNotContain("30天", rLim.TextContent);
        Assert.Equal(0, Volatile.Read(ref unauthorizedLeaks));
        Assert.Equal(0, Volatile.Read(ref writeCalls));
        Assert.Equal(2, Volatile.Read(ref readCalls));
    }
}
