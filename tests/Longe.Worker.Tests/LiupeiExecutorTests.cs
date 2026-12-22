using System.Net;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core;
using Longe.Worker.Storage;

namespace Longe.Worker.Tests;

// S-14, R-13, A-19, A-20: 六辔 Agent is chosen per turn, takes plain words, only reads, and only checked relations count.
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
        using (var doc = JsonDocument.Parse(result.Content))
        {
            var fact = doc.RootElement.GetProperty("fact");
            Assert.Equal("entered", fact.GetProperty("route").GetString());
            Assert.Equal(2, fact.GetProperty("checks").GetArrayLength());
            Assert.Single(fact.GetProperty("candidates").EnumerateArray());
            Assert.Empty(doc.RootElement.GetProperty("basis").EnumerateArray());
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

    private const string NoInvoice = "供应商没开发票，财务不能付款";

    private static object Link(string from, string to, string effect, string? quote = null) => new { from, to, effect, quote };

    private static string Analysis(params object[] links) => JsonSerializer.Serialize(new
    {
        goal = "采购单 PO-7 付款",
        factors = new[] { new { id = "a", name = "供应商先发货" }, new { id = "b", name = "仓库验收单" } },
        links,
        remedies = new[] { new { factor = "a", via = "b", action = "先验收，发票到了再付款" } }
    }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

    private static object[] Full(string third = "货到后仓库能开验收单") =>
        [Link("a", "goal", "hinders", NoInvoice), Link("a", "b", "helps", third), Link("b", "goal", "helps", "有验收单就能走付款")];

    /// <summary>Drafting rounds follow <paramref name="steps"/>; cold reads answer 成立 unless the claim is named.</summary>
    private static List<CoreModelRequest> Script(WorkerScenario s, Func<string, string>? cold, params CoreToolCall[] steps)
    {
        var reads = new List<CoreModelRequest>();
        var step = 0;
        s.Host.ModelClient.SetHandler((req, _, _) =>
        {
            if (req.SystemPrompt == LiupeiColdRead.Policy)
            {
                reads.Add(req);
                return Task.FromResult(new CoreModelResponse(cold?.Invoke(req.Messages[0].Content) ?? "成立", [], new CoreModelUsage(1, 1)));
            }
            return Task.FromResult(step < steps.Length
                ? new CoreModelResponse("", [steps[step++]], new CoreModelUsage(1, 1))
                : new CoreModelResponse("先验收，发票到了再付款。", [], new CoreModelUsage(1, 1)));
        });
        return reads;
    }

    private const string Plain = "采购单 PO-7 为什么卡住？我只知道有验收单就能走付款。";
    private static CoreToolCall Read(string id = "r1") => new(id, "order_read", """{"id":"PO-7"}""");
    private static CoreToolCall Analyse(string args, string id = "a1") => new(id, "analyze_relations", args);

    private static async Task<(WorkerScenario, MockEnterpriseMcpServer)> StartWithOrdersAsync()
    {
        var s = await WorkerScenario.StartAsync();
        var mcp = await MockEnterpriseMcpServer.StartAsync();
        await s.RegisterToolAsync("order_read", mcp.Endpoint("/mcp/read-order"), false);
        await s.RegisterToolAsync("doc_write", mcp.Endpoint("/mcp/write-doc"), true);
        return (s, mcp);
    }

    private static string[] Statuses(JsonElement result) =>
        [.. result.GetProperty("basis").EnumerateArray().Select(b => b.GetProperty("status").GetString()!)];

    [Fact]
    public async Task A20_PlainWordsAreEnoughAndOnlyCheckedRelationsReachTheKernel()
    {
        var (s, mcp) = await StartWithOrdersAsync();
        await using var _ = s;
        await using var __ = mcp;
        var reads = Script(s, null, Read(), Analyse(Analysis(Full())));
        var sessionId = await s.CreateSessionAsync();
        var entries = await TurnAsync(s, sessionId, "p1", Plain);

        var drafting = s.Host.ModelClient.CapturedRequests.Where(r => r.SystemPrompt != LiupeiColdRead.Policy).ToArray();
        Assert.Equal(["order_read", "analyze_relations"], drafting[0].Tools.Select(t => t.Name));
        var content = Assert.Single(entries, e => e.Kind == WorkerEntryKinds.LiupeiResult).Content;
        using var doc = JsonDocument.Parse(content);
        Assert.Equal("entered", doc.RootElement.GetProperty("fact").GetProperty("route").GetString());
        Assert.Equal(["confirmed", "confirmed", "confirmed"], Statuses(doc.RootElement));
        Assert.Equal(["order_read", "order_read", "你说的"], doc.RootElement.GetProperty("basis").EnumerateArray().Select(b => b.GetProperty("source").GetString()));
        Assert.DoesNotContain("表中", content);
        Assert.DoesNotContain("依赖表", content);
        Assert.Contains("先验收，发票到了再付款", drafting[^1].Messages[^1].Content);

        // A cold read sees one passage and one relation, with no tool and nothing of the conversation.
        Assert.Equal(3, reads.Count);
        Assert.All(reads, r => { Assert.Single(r.Messages); Assert.Empty(r.Tools); });
        Assert.Contains("「供应商先发货」妨碍「采购单 PO-7 付款」", reads[0].Messages[0].Content);
        Assert.DoesNotContain("为什么卡住", reads[0].Messages[0].Content);
    }

    [Fact]
    public async Task A20_AQuoteThatIsMissingInventedOrDoesNotSupportTheRelationDoesNotCount()
    {
        var (s, mcp) = await StartWithOrdersAsync();
        await using var _ = s;
        await using var __ = mcp;
        var reads = Script(s, shown => shown.Contains("妨碍") ? "不成立" : "多半成立", Read(),
            Analyse(Analysis([.. Full("仓库主管已经签字同意"), Link("b", "a", "helps")])));
        var entries = await TurnAsync(s, await s.CreateSessionAsync(), "p1", Plain);
        using var doc = JsonDocument.Parse(Assert.Single(entries, e => e.Kind == WorkerEntryKinds.LiupeiResult).Content);
        Assert.Equal(["refuted", "unmatched", "unclear", "unquoted"], Statuses(doc.RootElement));
        Assert.Equal("abstained", doc.RootElement.GetProperty("fact").GetProperty("route").GetString());
        Assert.Empty(doc.RootElement.GetProperty("fact").GetProperty("candidates").EnumerateArray());
        Assert.Equal(2, reads.Count);
    }

    [Fact]
    public async Task A20_ARelationIsReadOnceAndTheRunsAreLimited()
    {
        var (s, mcp) = await StartWithOrdersAsync();
        await using var _ = s;
        await using var __ = mcp;
        var args = Analysis(Full());
        var reads = Script(s, null, Read(), Analyse(args, "a1"), Analyse(args, "a2"), Analyse(args, "a3"), Analyse(args, "a4"));
        var entries = await TurnAsync(s, await s.CreateSessionAsync(), "p1", Plain);
        Assert.Equal(3, entries.Count(e => e.Kind == WorkerEntryKinds.LiupeiResult));
        Assert.Equal(3, reads.Count);
        Assert.Contains(entries, e => e.Kind == "tool_result" && e.PayloadJson.Contains("ANALYSIS_REJECTED"));
    }

    [Fact]
    public async Task A20_AnEarlierTurnsRecordMustBeReadAgain()
    {
        var (s, mcp) = await StartWithOrdersAsync();
        await using var _ = s;
        await using var __ = mcp;
        var sessionId = await s.CreateSessionAsync();
        Script(s, null, Read());
        // A simple question is answered from the record; the kernel stays out.
        Assert.DoesNotContain(await TurnAsync(s, sessionId, "p1", Plain), e => e.Kind == WorkerEntryKinds.LiupeiResult);
        Script(s, null, Analyse(Analysis(Full())));
        var entries = await TurnAsync(s, sessionId, "p2", "那先动哪一步？");
        using var doc = JsonDocument.Parse(Assert.Single(entries, e => e.Kind == WorkerEntryKinds.LiupeiResult).Content);
        Assert.Equal(["unmatched", "unmatched", "confirmed"], Statuses(doc.RootElement));
    }

    [Theory]
    [InlineData("""{"goal":"付款"}""")]
    [InlineData("""{"goal":"付款","factors":null,"links":null}""")]
    [InlineData("""{"goal":"付款","factors":[{"id":"a","name":"甲"}],"links":[{"from":"a","to":"x","effect":"helps"}]}""")]
    [InlineData("""{"goal":"付款","factors":[{"id":"a","name":"甲"},{"id":"b","name":"乙"}],"links":[{"from":"a","to":"b","effect":"helps"}]}""")]
    [InlineData("not json")]
    public async Task A20_ABadAnalysisGoesBackToTheModelNotToTheUser(string args)
    {
        await using var s = await WorkerScenario.StartAsync();
        var reads = Script(s, null, Analyse(args));
        var entries = await TurnAsync(s, await s.CreateSessionAsync(), "p1", Plain);
        Assert.DoesNotContain(entries, e => e.Kind == WorkerEntryKinds.LiupeiResult);
        Assert.Contains("ANALYSIS_REJECTED", Assert.Single(entries, e => e.Kind == "tool_result").PayloadJson);
        Assert.Empty(reads);
    }

    [Fact]
    public async Task R13_AWriteToolTheModelNamesIsNeverRun()
    {
        var (s, mcp) = await StartWithOrdersAsync();
        await using var _ = s;
        await using var __ = mcp;
        Script(s, null, new CoreToolCall("w1", "doc_write", """{"targetRef":"doc/1","expectedVersion":"v1"}"""));
        var entries = await TurnAsync(s, await s.CreateSessionAsync(), "p1", Plain);
        Assert.Contains("TOOL_NOT_OFFERED", Assert.Single(entries, e => e.Kind == "tool_result").PayloadJson);
        Assert.DoesNotContain(entries, e => e.Kind == "confirmation_requested");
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
        using var result = JsonDocument.Parse(Assert.Single(entries, e => e.Kind == WorkerEntryKinds.LiupeiResult).Content);
        var fact = result.RootElement.GetProperty("fact");
        Assert.Equal((route, code), (fact.GetProperty("route").GetString(), fact.GetProperty("code").GetString()));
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
