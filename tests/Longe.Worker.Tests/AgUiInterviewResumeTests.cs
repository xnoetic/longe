using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.AgUi;
using Longe.Agent.Core.Ports;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Tests;

// M17 (#402) — Worker R-17, R-3, S-18, A-25.
// Real loopback HTTP + SSE + SQLite verification of AG-UI 1.0 `ask_user` interrupt & resume:
// - `ask_user` pauses with RUN_FINISHED outcome="interrupt" (reason="ask_user", options, expiresAtUtc)
// - Valid resume separates InterviewAnswer (non-verbatim model option) from InterviewFreeText (user verbatim, R-3)
// - Concurrent double resume (same runId AND distinct runIds) starts AT MOST 1 continuation turn
// - Lost response replay recovers original receipt; changed payload, stale id, expired, cancelled,
//   invalid option, multi-interrupt, mixed user message, cross-client, and disabled entry are all rejected (0 continuations)
// - Complete physical isolation from WorkerConfirmationCardService (0 approvals, 0 writes)
// - Native `/v1/sessions/{id}/interviews/{interviewId}/answer` keeps working unchanged.
public sealed class AgUiInterviewResumeTests
{
    private static async Task<HttpResponseMessage> PostAgUiAsync(WorkerTestHost host, string token, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/ag-ui");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation(AgUiProtocolConstants.ProtocolVersionHeader, "1.0");
        var input = JsonSerializer.SerializeToNode(body, CoreDigest.Json)!.AsObject();
        input["protocolVersion"] = "1.0";
        input["messages"] ??= new System.Text.Json.Nodes.JsonArray();
        if (input["resume"] is System.Text.Json.Nodes.JsonObject entry)
            input["resume"] = new System.Text.Json.Nodes.JsonArray(entry.DeepClone());
        req.Content = new StringContent(input.ToJsonString(), Encoding.UTF8, "application/json");
        return await host.Client.SendAsync(req);
    }

    private static async Task<IReadOnlyList<AgUiSseFrame>> ReadFramesAsync(HttpResponseMessage resp)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        var parser = new AgUiSseParser();
        return [.. parser.Push(raw.AsSpan()), .. parser.Flush()];
    }

    private static async Task<string> CreateSessionAsync(WorkerTestHost host, string token, bool agUiReadOnly = true)
    {
        var resp = await host.SendAsync(HttpMethod.Post, "/v1/sessions", token,
            new CreateSessionRequest(Title: "访谈中断测试", AgUiReadOnly: agUiReadOnly));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("sessionId").GetString()!;
    }

    private static async Task<string> TriggerAskUserInterruptAsync(
        WorkerTestHost host, string token, string sessionId, string runId, string question = "请先选对比口径")
    {
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse(
            string.Empty,
            [new CoreToolCall("c_ask", "ask_user", JsonSerializer.Serialize(new
            {
                question,
                options = new[] { "按金额", "按日期" },
                multiSelect = false
            }, CoreDigest.Json))],
            new CoreModelUsage(10, 8))));

        using var resp = await PostAgUiAsync(host, token, new
        {
            threadId = sessionId,
            runId,
            messages = new[] { new { id = "u1", role = "user", content = "帮我对比合同差异" } }
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var frames = await ReadFramesAsync(resp);
        var fin = Assert.Single(frames, f => f.EventType == "RUN_FINISHED");
        using var doc = JsonDocument.Parse(fin.DataJson);
        var outcomeObj = doc.RootElement.GetProperty("outcome");
        Assert.Equal("interrupt", outcomeObj.GetProperty("type").GetString());
        var iv = outcomeObj.GetProperty("interrupts")[0];
        Assert.Equal("ask_user", iv.GetProperty("reason").GetString());
        return iv.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task AskUserInterruptAndResume_SeparatesProvenance_AndConsumesOnceUnderConcurrency()
    {
        var continuationCalls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = await WorkerTestHost.StartAsync(configure: opt => opt.AgUi.Enabled = true);
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-contract", "emp-1");
        var sessionId = await CreateSessionAsync(host, token);

        var interruptId = await TriggerAskUserInterruptAsync(host, token, sessionId, "run-ask-1");

        // Configure continuation handler
        host.ModelClient.SetHandler(async (_, onDelta, ct) =>
        {
            Interlocked.Increment(ref continuationCalls);
            started.TrySetResult();
            await resumeGate.Task.WaitAsync(ct);
            const string reply = "按日期聚焦第二期：条款二交付日期由 2027-02-01 延后至 2027-02-16（+15 天）。";
            await onDelta(reply, ct);
            return new CoreModelResponse(reply, [], new CoreModelUsage(15, 18));
        });

        var resumePayload = new
        {
            threadId = sessionId,
            runId = "run-resume-1",
            resume = new
            {
                interruptId,
                status = "resolved",
                payload = new
                {
                    selectedOptions = new[] { "按日期" },
                    freeText = "只看第二期"
                }
            }
        };

        // Fire 3 concurrent resume requests: two identical (same runId) + one competing (different runId)!
        var t1 = PostAgUiAsync(host, token, resumePayload);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var t2 = PostAgUiAsync(host, token, resumePayload);
        var t3 = PostAgUiAsync(host, token, new
        {
            threadId = sessionId,
            runId = "run-resume-competitor",
            resume = new
            {
                interruptId,
                status = "resolved",
                payload = new { selectedOptions = new[] { "按金额" } }
            }
        });

        resumeGate.SetResult();
        var results = await Task.WhenAll(t1, t2, t3);

        // Exactly ONE continuation model call across all 3 concurrent requests!
        Assert.Equal(1, Volatile.Read(ref continuationCalls));

        // Same-runId pair both recover 200 OK (one won, one replayed); competitor or loser got 409!
        var okCount = results.Count(r => r.StatusCode == HttpStatusCode.OK);
        var conflictCount = results.Count(r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(2, okCount);
        Assert.Equal(1, conflictCount);
        Assert.Equal(HttpStatusCode.Conflict, results[2].StatusCode);

        // Verify R-3 provenance separation in persisted session entries!
        var entries = await host.Store.GetEntriesAsync(sessionId);
        var answerEntry = Assert.Single(entries, e => e.Kind == WorkerEntryKinds.InterviewAnswer);
        var freeTextEntry = Assert.Single(entries, e => e.Kind == WorkerEntryKinds.InterviewFreeText);
        Assert.Equal("interview", answerEntry.Role);
        Assert.False(WorkerEntryKinds.IsTypedByUser(answerEntry.Kind));
        Assert.Contains("按日期", answerEntry.Content);
        Assert.Equal("user", freeTextEntry.Role);
        Assert.True(WorkerEntryKinds.IsTypedByUser(freeTextEntry.Kind));
        Assert.Equal("只看第二期", freeTextEntry.Content);

        // Replay of winning runId recovers original receipt with 0 extra continuations
        var winnerRunId = results[0].StatusCode == HttpStatusCode.OK ? "run-resume-1" : "run-resume-competitor";
        var winnerOptions = winnerRunId == "run-resume-1" ? new[] { "按日期" } : new[] { "按金额" };
        var winnerFreeText = winnerRunId == "run-resume-1" ? "只看第二期" : "";
        using var replay = await PostAgUiAsync(host, token, new
        {
            threadId = sessionId,
            runId = winnerRunId,
            resume = new
            {
                interruptId,
                status = "resolved",
                payload = new { selectedOptions = winnerOptions, freeText = winnerFreeText }
            }
        });
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayFrames = await ReadFramesAsync(replay);
        Assert.Contains(replayFrames, f => f.EventType == "RUN_FINISHED");
        Assert.Equal(1, Volatile.Read(ref continuationCalls));

        // Same runId with CHANGED payload -> 409 REQUEST_CONFLICT
        using var changed = await PostAgUiAsync(host, token, new
        {
            threadId = sessionId,
            runId = winnerRunId,
            resume = new
            {
                interruptId,
                status = "resolved",
                payload = new { selectedOptions = new[] { "按金额" }, freeText = "篡改内容" }
            }
        });
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal(1, Volatile.Read(ref continuationCalls));
    }

    [Fact]
    public async Task InvalidResumes_Cancelled_Expired_MixedMessage_MultiInterrupt_AndConfirmationIsolation_AllZeroContinuations()
    {
        var writeCalls = 0;
        var provider = new DelegateToolProvider(
            "contract-write",
            [new ToolDescriptor("modify_contract", "写合同", true, SensitivityLevel.Confidential,
                new ToolWriteContract(RequiresExpectedVersion: true, RequiresIdempotencyKey: true), false)],
            (_, _, _) =>
            {
                Interlocked.Increment(ref writeCalls);
                return Task.FromResult(new RawToolInvocationOutput(true, "WRITTEN", "confidential"));
            });

        await using var host = await WorkerTestHost.StartAsync(
            toolProviders: [provider],
            configure: opt =>
            {
                opt.AgUi.Enabled = true;
                opt.AgUi.InterviewInterruptTtl = TimeSpan.FromMinutes(10);
            });
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var tokenA = host.IssueDataToken("tenant-a", "client-contract", "emp-1");
        var tokenB = host.IssueDataToken("tenant-a", "client-other", "emp-1");

        var session1 = await CreateSessionAsync(host, tokenA);
        var iv1 = await TriggerAskUserInterruptAsync(host, tokenA, session1, "run-ask-1");

        var continuationCalls = 0;
        host.ModelClient.SetHandler((_, _, _) =>
        {
            Interlocked.Increment(ref continuationCalls);
            return Task.FromResult(new CoreModelResponse("不应该执行", [], new CoreModelUsage(5, 5)));
        });

        // 1. Multi-interrupt rejected
        using (var r = await PostAgUiAsync(host, tokenA, new
        {
            threadId = session1,
            runId = "r-multi",
            resume = new object[]
            {
                new { interruptId = iv1, status = "resolved", payload = new { selectedOptions = new[] { "按日期" } } },
                new { interruptId = "iv_other", status = "resolved", payload = new { selectedOptions = new[] { "按金额" } } }
            }
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("AGUI_MULTI_INTERRUPT_FORBIDDEN", await r.Content.ReadAsStringAsync());
        }

        // 2. Mixed new user message in messages rejected
        using (var r = await PostAgUiAsync(host, tokenA, new
        {
            threadId = session1,
            runId = "r-mixed",
            messages = new object[]
            {
                new { id = "u1", role = "user", content = "帮我对比合同差异" },
                new { id = "u2", role = "user", content = "同时帮我修改条款一" }
            },
            resume = new { interruptId = iv1, status = "resolved", payload = new { selectedOptions = new[] { "按日期" } } }
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("AGUI_RESUME_MIXED_USER_MESSAGE", await r.Content.ReadAsStringAsync());
        }

        // 3. Invalid option not in allowlist rejected
        using (var r = await PostAgUiAsync(host, tokenA, new
        {
            threadId = session1,
            runId = "r-badopt",
            resume = new { interruptId = iv1, status = "resolved", payload = new { selectedOptions = new[] { "批准付款" } } }
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("AGUI_INVALID_INTERVIEW_OPTION", await r.Content.ReadAsStringAsync());
        }

        // 4. Cross-client caller rejected (404 when crossClientSessionRead=false; 403 when true)
        using (var r = await PostAgUiAsync(host, tokenB, new
        {
            threadId = session1,
            runId = "r-cross",
            resume = new { interruptId = iv1, status = "resolved", payload = new { selectedOptions = new[] { "按日期" } } }
        }))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }
        await host.Store.SetCrossClientSessionReadAsync("tenant-a", true);
        using (var r = await PostAgUiAsync(host, tokenB, new
        {
            threadId = session1,
            runId = "r-cross-ro",
            resume = new { interruptId = iv1, status = "resolved", payload = new { selectedOptions = new[] { "按日期" } } }
        }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        // 5. Forged decisionId submitted as interruptId -> 404, 0 confirmation approvals, 0 writes
        using (var r = await PostAgUiAsync(host, tokenA, new
        {
            threadId = session1,
            runId = "r-forged-dec",
            resume = new { interruptId = "dec_forged_write_card", status = "resolved", payload = new { selectedOptions = new[] { "approve" } } }
        }))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            Assert.Contains("AGUI_INTERRUPT_NOT_FOUND", await r.Content.ReadAsStringAsync());
        }

        // 6. Cancel interview -> 200 SSE outcome=cancelled, 0 continuations, subsequent resolve -> 409 AGUI_INTERRUPT_CANCELLED
        using (var cancelResp = await PostAgUiAsync(host, tokenA, new
        {
            threadId = session1,
            runId = "r-cancel",
            resume = new { interruptId = iv1, status = "cancelled" }
        }))
        {
            Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);
            var frames = await ReadFramesAsync(cancelResp);
            var fin = Assert.Single(frames, f => f.EventType == "RUN_FINISHED");
            Assert.Equal("cancelled", JsonDocument.Parse(fin.DataJson).RootElement.GetProperty("outcome").GetProperty("type").GetString());
        }

        using (var afterCancel = await PostAgUiAsync(host, tokenA, new
        {
            threadId = session1,
            runId = "r-after-cancel",
            resume = new { interruptId = iv1, status = "resolved", payload = new { selectedOptions = new[] { "按日期" } } }
        }))
        {
            Assert.Equal(HttpStatusCode.Conflict, afterCancel.StatusCode);
            Assert.Contains("AGUI_INTERRUPT_CANCELLED", await afterCancel.Content.ReadAsStringAsync());
        }

        // 7. Expired interrupt -> 409 AGUI_INTERRUPT_EXPIRED, 0 continuations (with fresh valid token after clock advance!)
        var session2 = await CreateSessionAsync(host, tokenA);
        var iv2 = await TriggerAskUserInterruptAsync(host, tokenA, session2, "run-ask-2");
        host.Clock.Advance(TimeSpan.FromMinutes(15));
        var freshTokenA = host.IssueDataToken("tenant-a", "client-contract", "emp-1");
        using (var expiredResp = await PostAgUiAsync(host, freshTokenA, new
        {
            threadId = session2,
            runId = "r-expired",
            resume = new { interruptId = iv2, status = "resolved", payload = new { selectedOptions = new[] { "按日期" } } }
        }))
        {
            Assert.Equal(HttpStatusCode.Conflict, expiredResp.StatusCode);
            Assert.Contains("AGUI_INTERRUPT_EXPIRED", await expiredResp.Content.ReadAsStringAsync());
        }

        Assert.Equal(0, Volatile.Read(ref continuationCalls));
        Assert.Equal(0, Volatile.Read(ref writeCalls));
        Assert.Empty(await host.Store.ListDecisionsForSessionAsync(session1));

        // 8. Native `/v1/sessions/{id}/interviews/{interviewId}/answer` regression still works on standard session!
        var normalSession = await CreateSessionAsync(host, freshTokenA, agUiReadOnly: false);
        var nativeResp = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{normalSession}/interviews/iv_native_1/answer", freshTokenA,
            new SubmitInterviewAnswerRequest(["按日期"], "原生补充", ContinueTurn: false));
        Assert.Equal(HttpStatusCode.OK, nativeResp.StatusCode);
    }
}
