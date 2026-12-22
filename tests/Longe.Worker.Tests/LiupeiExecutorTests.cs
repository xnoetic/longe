using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Worker.Storage;

namespace Longe.Worker.Tests;

// S-14, R-13, A-19: 六辔 Agent is chosen per turn, its kernel runs before the model, and it never gets a tool.
public sealed class LiupeiExecutorTests
{
    private const string Question = """
旧条目能不能直接删？
```liupei-graph
{"goal":{"id":"U","name":"新旧标题都只找到新页"},
 "factors":[{"id":"K","name":"旧条目"},{"id":"G","name":"别名表"},{"id":"N","name":"新页"}],
 "links":[{"from":"K","to":"U","effect":"hinders","state":"effective"},{"from":"K","to":"G","effect":"helps","state":"effective"},
  {"from":"G","to":"U","effect":"helps","state":"effective"},{"from":"N","to":"U","effect":"helps","state":"effective"},
  {"from":"U","to":"G","effect":"unknown","state":"unknown"}],
 "remedies":[{"factor":"K","via":"G","action":"旧标题留作指向新页的别名，撤下旧正文"}],"protect":["旧正文不得出现"],"budget":3}
```
""";

    private static async Task<IReadOnlyList<WorkerSessionEntryRecord>> TurnAsync(
        WorkerScenario s, string sessionId, string requestId, string text, string? executor = "liupei")
    {
        using (await s.DataAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", new { requestId, userText = text, executor }, HttpStatusCode.Accepted)) { }
        for (var i = 0; i < 200; i++)
        {
            var receipt = await s.Host.Store.LookupRequestReceiptAsync(sessionId, requestId);
            if (receipt!.Status != "running")
            {
                Assert.Equal("completed", receipt.Status);
                var entries = await s.Host.Store.GetEntriesAsync(sessionId, receipt.AcceptedSeq - 1);
                return entries;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException("The turn did not finish.");
    }

    [Fact]
    public async Task A19_TheKernelRunsBeforeTheModelAndTheSameTableGivesTheSameResult()
    {
        await using var s = await WorkerScenario.StartAsync();
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await s.RegisterToolAsync("doc_write", mcp.Endpoint("/mcp/write-doc"), true);
        var sessionId = await s.CreateSessionAsync();

        var first = await TurnAsync(s, sessionId, "l1", Question);
        var result = Assert.Single(first, e => e.Kind == WorkerEntryKinds.LiupeiResult);
        Assert.True(result.Seq < Assert.Single(first, e => e.Kind == "assistant_message").Seq);
        using (var fact = JsonDocument.Parse(result.Content))
        {
            Assert.Equal("entered", fact.RootElement.GetProperty("route").GetString());
            Assert.Equal(2, fact.RootElement.GetProperty("checks").GetArrayLength());
            Assert.Single(fact.RootElement.GetProperty("candidates").EnumerateArray());
        }
        using (var accepted = JsonDocument.Parse(first[0].PayloadJson))
            Assert.Equal("liupei", accepted.RootElement.GetProperty("executor").GetString());

        // R-13 §3: no enterprise tool, no memory tool, no interview.
        var request = Assert.Single(s.Host.ModelClient.CapturedRequests);
        Assert.Empty(request.Tools);
        Assert.Contains("六辔 Agent", request.SystemPrompt);
        var reference = request.Messages[^1].Content;
        Assert.Contains("<liupei_result authoritative=\"false\">", reference);
        Assert.Contains("旧标题留作指向新页的别名，撤下旧正文", reference);

        var again = Assert.Single(await TurnAsync(s, sessionId, "l2", Question), e => e.Kind == WorkerEntryKinds.LiupeiResult);
        Assert.Equal(result.Content, again.Content);

        // Back to Longe Agent: its tools return, and it still knows what the kernel computed.
        s.Host.ModelClient.ClearCaptured();
        await TurnAsync(s, sessionId, "l3", "继续", executor: null);
        request = Assert.Single(s.Host.ModelClient.CapturedRequests);
        Assert.Contains(request.Tools, t => t.Name == "doc_write");
        Assert.DoesNotContain("六辔 Agent", request.SystemPrompt);
        Assert.Equal(2, request.Messages.Count(m => m.Role == "user" && m.Content.Contains("<liupei_result")));
    }

    [Fact]
    public async Task A19_WithoutATableTheAgentTalksAndTheKernelStaysOut()
    {
        await using var s = await WorkerScenario.StartAsync();
        var entries = await TurnAsync(s, await s.CreateSessionAsync(), "l1", "帮我看看旧条目该怎么处理");
        Assert.DoesNotContain(entries, e => e.Kind == WorkerEntryKinds.LiupeiResult);
        var request = Assert.Single(s.Host.ModelClient.CapturedRequests);
        Assert.Empty(request.Tools);
        Assert.Contains("```liupei-graph", request.SystemPrompt);
    }

    [Theory]
    [InlineData("taiyi", "research_only", "RESEARCH_ONLY")]
    [InlineData("zeri_gate", "unwired", "UNWIRED_KERNEL")]
    [InlineData("no_such_kernel", "abstained", "FORMAT")]
    public async Task A19_AKernelThatMayNotRunStopsAndSaysWhy(string kernel, string route, string code)
    {
        await using var s = await WorkerScenario.StartAsync();
        var text = Question.Replace("\"budget\":3", $"\"kernel\":\"{kernel}\",\"budget\":3").Replace("liupei-graph", "liupei-harness");
        var entries = await TurnAsync(s, await s.CreateSessionAsync(), "l1", text);
        using var fact = JsonDocument.Parse(Assert.Single(entries, e => e.Kind == WorkerEntryKinds.LiupeiResult).Content);
        Assert.Equal((route, code), (fact.RootElement.GetProperty("route").GetString(), fact.RootElement.GetProperty("code").GetString()));
        Assert.Contains(code, Assert.Single(s.Host.ModelClient.CapturedRequests).Messages[^1].Content);
    }

    [Fact]
    public async Task A19_ARefusedTopicReachesNeitherTheKernelNorTheModel()
    {
        await using var s = await WorkerScenario.StartAsync();
        var entries = await TurnAsync(s, await s.CreateSessionAsync(), "l1", "这只股票该不该买？\n" + Question);
        Assert.DoesNotContain(entries, e => e.Kind == WorkerEntryKinds.LiupeiResult);
        Assert.Contains("投资", Assert.Single(entries, e => e.Kind == "assistant_message").Content);
        Assert.Empty(s.Host.ModelClient.CapturedRequests);
    }

    [Fact]
    public async Task A19_TheExecutorIsPartOfTheRequestAndUnknownOnesAreRefused()
    {
        await using var s = await WorkerScenario.StartAsync();
        var sessionId = await s.CreateSessionAsync();
        async Task<(HttpStatusCode, string)> Submit(string requestId, string? executor)
        {
            using var resp = await s.Host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", s.DataToken, new { requestId, userText = "你好", executor });
            return (resp.StatusCode, resp.IsSuccessStatusCode ? "" : await WorkerScenario.ErrorCodeAsync(resp));
        }

        Assert.Equal((HttpStatusCode.BadRequest, "UNKNOWN_EXECUTOR"), await Submit("x", "codex"));
        Assert.Empty(await s.Host.Store.GetEntriesAsync(sessionId, 0));
        await TurnAsync(s, sessionId, "l1", "你好");
        Assert.Equal((HttpStatusCode.OK, ""), await Submit("l1", "liupei"));
        Assert.Equal((HttpStatusCode.Conflict, "REQUEST_CONFLICT"), await Submit("l1", null));
        await TurnAsync(s, sessionId, "l2", "你好", executor: null);
        Assert.Equal((HttpStatusCode.OK, ""), await Submit("l2", "longe"));
    }

    [Fact]
    public async Task R13_AToolTheModelMadeUpIsNeverRun()
    {
        await using var s = await WorkerScenario.StartAsync();
        s.ScriptSingleToolCall("save_memory", """{"content":"你好","sourceSeq":1}""");
        var entries = await TurnAsync(s, await s.CreateSessionAsync(), "l1", "你好");
        Assert.Contains("TOOL_NOT_OFFERED", Assert.Single(entries, e => e.Kind == "tool_result").PayloadJson);
        Assert.Empty(await s.Host.Store.ListMemoriesAsync(WorkerScenario.Tenant, "client-a", WorkerScenario.Account));
    }

    [Fact]
    public async Task R3_AColdReviewSeesTheKernelResult()
    {
        await using var s = await WorkerScenario.StartAsync();
        var sessionId = await s.CreateSessionAsync();
        await TurnAsync(s, sessionId, "l1", Question);
        s.Host.ModelClient.ClearCaptured();
        using var resp = await s.Host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/cold-review", s.DataToken, new { });
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        var sent = Assert.Single(s.Host.ModelClient.CapturedRequests);
        Assert.Contains(sent.Messages, m => m.Content.Contains("六辔内核", StringComparison.Ordinal));
    }
}
