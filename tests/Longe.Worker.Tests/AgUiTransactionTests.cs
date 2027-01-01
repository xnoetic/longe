using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.AgUi;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.Worker.Tests;

// A-23..A-25. Real loopback Worker and relational store, with a scripted model and fixed clock.
public sealed class AgUiTransactionTests
{
    private static async Task<(string Token, string Session)> StartSession(WorkerTestHost host)
    {
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-contract", "emp-1");
        using var response = await host.SendAsync(HttpMethod.Post, "/v1/sessions", token, new CreateSessionRequest(AgUiReadOnly: true));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (token, body.RootElement.GetProperty("sessionId").GetString()!);
    }

    private static object Message(string threadId, string runId, long? expectedSeq = null) => new
    {
        protocolVersion = "1.0", threadId, runId,
        messages = new[] { new { id = runId, role = "user", content = "比较两份合同" } },
        forwardedProps = new { expectedSeq }
    };

    private static object Answer(string threadId, string runId, string interruptId, string? modelAlias = null) => new
    {
        protocolVersion = "1.0", threadId, runId, messages = Array.Empty<object>(),
        resume = new[] { new { interruptId, status = "resolved", payload = new { selectedOptions = new[] { "日期" } } } },
        forwardedProps = new { modelAlias }
    };

    private static async Task<string> Ask(WorkerTestHost host, string token, string sid, string run)
    {
        // Reusing the model's label on purpose. Neither id uniqueness nor ordering relies on it.
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("",
            [new CoreToolCall("q", "ask_user", """{"interviewId":"same","question":"看哪些差异？","options":["日期","金额"]}""")],
            new CoreModelUsage(8, 4))));
        using var response = await host.SendAsync(HttpMethod.Post, "/v1/ag-ui", token, Message(sid, run));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var parser = new AgUiSseParser();
        var text = await response.Content.ReadAsStringAsync();
        var finished = Assert.Single(parser.Push(text.AsSpan()).Concat(parser.Flush()), x => x.EventType == "RUN_FINISHED");
        using var data = JsonDocument.Parse(finished.DataJson);
        return data.RootElement.GetProperty("outcome").GetProperty("interrupts")[0].GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task R17_RejectedResumeKeepsQuestion_AndBothRoutesShareOneConsumption()
    {
        await using var host = await WorkerTestHost.StartAsync(configure: o => o.AgUi.Enabled = true);
        var (token, sid) = await StartSession(host);
        var question = await Ask(host, token, sid, "open");
        var before = await host.Store.GetEntriesAsync(sid);
        using var failed = await host.SendAsync(HttpMethod.Post, "/v1/ag-ui", token, Answer(sid, "reply", question, "missing-model"));
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.Contains("UNKNOWN_MODEL_ALIAS", await failed.Content.ReadAsStringAsync());
        Assert.Equal("pending", (await host.Store.GetAgUiInterruptAsync(sid, question))?.Status);
        Assert.Null(await host.Store.LookupRequestReceiptAsync(sid, "agui:reply"));
        Assert.Equal(before.Count, (await host.Store.GetEntriesAsync(sid)).Count);

        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("延后十五天。", [], new CoreModelUsage(3, 4))));
        using var accepted = await host.SendAsync(HttpMethod.Post, "/v1/ag-ui", token, Answer(sid, "reply", question));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using var native = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/interviews/{question}/answer", token,
            new SubmitInterviewAnswerRequest(["金额"]));
        Assert.Equal(HttpStatusCode.Forbidden, native.StatusCode);
        var entries = await host.Store.GetEntriesAsync(sid);
        Assert.Single(entries, e => e.Kind == WorkerEntryKinds.InterviewAnswer);
        Assert.DoesNotContain(entries, e => e.Kind == WorkerEntryKinds.InterviewFreeText);
        Assert.Equal(2, host.ModelClient.CapturedRequests.Count);
        Assert.Equal("completed", (await host.Store.LookupRequestReceiptAsync(sid, "agui:reply"))?.Status);
        await host.Store.VerifySessionHashChainAsync(sid);
    }

    [Fact]
    public async Task R15_RunIdCannotChangeOperationOrSequence_AndCancellationIsRecoverable()
    {
        await using var host = await WorkerTestHost.StartAsync(configure: o => o.AgUi.Enabled = true);
        var (token, sid) = await StartSession(host);
        var question = await Ask(host, token, sid, "q1");
        using var changedSeq = await host.SendAsync(HttpMethod.Post, "/v1/ag-ui", token, Message(sid, "q1", 0));
        Assert.Equal(HttpStatusCode.Conflict, changedSeq.StatusCode);
        Assert.Contains("REQUEST_CONFLICT", await changedSeq.Content.ReadAsStringAsync());
        using var wrongKind = await host.SendAsync(HttpMethod.Post, "/v1/ag-ui", token, Answer(sid, "q1", question));
        Assert.Equal(HttpStatusCode.Conflict, wrongKind.StatusCode);
        Assert.Contains("REQUEST_CONFLICT", await wrongKind.Content.ReadAsStringAsync());
        var cancel = new
        {
            protocolVersion = "1.0", threadId = sid, runId = "cancel", messages = Array.Empty<object>(),
            resume = new[] { new { interruptId = question, status = "cancelled" } }
        };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await host.SendAsync(HttpMethod.Post, "/v1/ag-ui", token, cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("cancelled", await response.Content.ReadAsStringAsync());
        }
        var entry = Assert.Single(await host.Store.GetEntriesAsync(sid), e => e.Kind == "interview_cancelled");
        var receipt = Assert.IsType<WorkerRequestReceiptRecord>(await host.Store.LookupRequestReceiptAsync(sid, "agui:cancel"));
        Assert.Equal("cancelled", receipt.Status);
        Assert.Equal(entry.Seq, receipt.AcceptedSeq);
        using var reuse = await host.SendAsync(HttpMethod.Post, "/v1/ag-ui", token, Message(sid, "cancel"));
        Assert.Equal(HttpStatusCode.Conflict, reuse.StatusCode);
        Assert.Single(host.ModelClient.CapturedRequests);
    }

    [Fact]
    public async Task R17_RepeatedLabelsAtSameTimeUseLedgerOrderAndEnforceResumeSeq()
    {
        await using var host = await WorkerTestHost.StartAsync(configure: o => o.AgUi.Enabled = true);
        var (token, sid) = await StartSession(host);
        var old = await Ask(host, token, sid, "one");
        var current = await Ask(host, token, sid, "two");
        Assert.NotEqual(old, current);
        using var expired = await host.SendAsync(HttpMethod.Post, "/v1/ag-ui", token, Answer(sid, "superseded", old));
        Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
        Assert.Contains("AGUI_INTERRUPT_STALE", await expired.Content.ReadAsStringAsync());
        var service = host.Services.GetRequiredService<WorkerSessionService>();
        var owner = new AuthenticatedDataPrincipal(new WorkerPrincipal("tenant-a", "client-contract", "emp-1", 1),
            (await host.Store.GetAccountAsync("tenant-a", "emp-1"))!);
        var head = (await host.Store.GetEntriesAsync(sid))[^1].Seq;
        var failed = await service.SubmitAgUiInterviewResumeAsync(owner, sid, "reply", current,
            "resolved", ["日期"], "", [], null, expectedSeq: head - 1);
        Assert.Equal("STALE_SEQ", failed.ErrorCode);
        Assert.Equal("pending", (await host.Store.GetAgUiInterruptAsync(sid, current))?.Status);
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("日期已核对。", [], new CoreModelUsage(3, 4))));
        var accepted = await service.SubmitAgUiInterviewResumeAsync(owner, sid, "reply", current,
            "resolved", ["日期"], "", [], null, expectedSeq: head);
        Assert.True(accepted.Succeeded);
        var replay = await service.SubmitAgUiInterviewResumeAsync(owner, sid, "reply", current,
            "resolved", ["日期"], "", [], null, expectedSeq: head);
        Assert.True(replay.Value?.Turn?.WasIdempotentReplay);
        var changed = await service.SubmitAgUiInterviewResumeAsync(owner, sid, "reply", current,
            "resolved", ["日期"], "", [], null, expectedSeq: head + 1);
        Assert.Equal("REQUEST_CONFLICT", changed.ErrorCode);
    }

    [Fact]
    public async Task R16_LateCommitCannotReplaceReceiptOrAppendEntries()
    {
        await using var host = await WorkerTestHost.StartAsync(configure: o => o.AgUi.Enabled = true);
        var (token, sid) = await StartSession(host);
        var question = await Ask(host, token, sid, "q");
        var prior = Assert.IsType<WorkerRequestReceiptRecord>(await host.Store.LookupRequestReceiptAsync(sid, "agui:q"));
        var head = (await host.Store.GetEntriesAsync(sid))[^1];
        var late = await host.Store.CommitTurnAsync(sid, null,
            [new WorkerEntryDraft("system", "turn_failed", "迟到的结果", "{}", TaskId: prior.TaskId)], null,
            _ => prior with { Status = "failed" }, false);
        Assert.False(late.Committed);
        Assert.Equal(head, (await host.Store.GetEntriesAsync(sid))[^1]);
        Assert.Equal(prior, await host.Store.LookupRequestReceiptAsync(sid, "agui:q"));
        Assert.Equal("pending", (await host.Store.GetAgUiInterruptAsync(sid, question))?.Status);
    }

    [Fact]
    public void R16_ExpiredStopCancelsOnlyItsOwnLeases()
    {
        var registry = new WorkerActiveCallRegistry();
        using var old = registry.Register(new ActiveCallMetadata("a", "tenant", "user", "session", "A", "model"), default);
        using var current = registry.Register(new ActiveCallMetadata("b", "tenant", "user", "session", "B", "model"), default);
        Assert.Equal(1, registry.CancelBySession("session", "EXPLICIT_STOP", "A"));
        Assert.True(old.Token.IsCancellationRequested);
        Assert.False(current.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task R15_ReadOnlyAppliesToLegacyAttachmentsAndReservedRunIds()
    {
        await using var host = await WorkerTestHost.StartAsync(configure: o => o.AgUi.Enabled = true);
        var (token, sid) = await StartSession(host);
        using var upload = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/attachments", token,
            new UploadAttachmentRequest("note.txt", "text/plain", "YWJj"));
        Assert.Equal(HttpStatusCode.Forbidden, upload.StatusCode);
        Assert.Empty(await host.Store.ListAttachmentsAsync(sid));
        using var reserved = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sid}/turns", token,
            new SubmitTurnRequest("agui:occupied", "普通会话输入"));
        Assert.Equal(HttpStatusCode.BadRequest, reserved.StatusCode);
        Assert.Empty(host.ModelClient.CapturedRequests);
    }
}
