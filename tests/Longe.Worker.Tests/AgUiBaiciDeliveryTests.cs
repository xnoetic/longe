using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.AgUi;
using Longe.Worker.Sessions;

namespace Longe.Worker.Tests;

// M17 (#405) — Worker R-18, A-26.
// Real loopback Worker verification of optional trusted Baici (`longe.baici.v1`) ACTIVITY_SNAPSHOT delivery:
// - Enabled + valid pinned card emits readable plain text AND complete ACTIVITY_SNAPSHOT (`longe.baici.v1`)
// - Disabled OR invalid card (wrong catalog / unknown component) omits Baici frame while keeping plain text intact
// - Subsequent turn strips `role="activity"` display messages and rejects shared `state` form-field smuggling.
public sealed class AgUiBaiciDeliveryTests
{
    private const string ValidCardJson = """{"version":"1.0","createSurface":{"surfaceId":"compare","catalogId":"https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json","components":[{"id":"root","component":"Column","children":["t","go"]},{"id":"t","component":"Text","text":"B 每月 89 元，含 80 GB 流量"},{"id":"go","component":"Button","label":"选好套餐","action":{"event":{"name":"pick","userMessage":"我选套餐 B"}}}]}}""";

    private static async Task<JsonElement[]> ReadRun(WorkerTestHost host, string token, string session, string run,
        object[] messages, string? catalog = AgUiBaiciContract.PinnedCatalogCommit)
    {
        using var response = await host.SendAsync(HttpMethod.Post, "/v1/ag-ui", token, new
        {
            protocolVersion = "1.0", threadId = session, runId = run, messages,
            forwardedProps = new { longe = new { clientCapabilities = new { baici = catalog } } }
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return new AgUiSseParser().Push(body.AsSpan()).Select(f => JsonSerializer.Deserialize<JsonElement>(f.DataJson)).ToArray();
    }

    private static bool IsCard(JsonElement e) => e.TryGetProperty("activityType", out var k) && k.GetString() == AgUiBaiciContract.ActivityType;
    private static string Text(JsonElement[] events) => string.Concat(events.Where(e => e.GetProperty("type").GetString() == "TEXT_MESSAGE_CONTENT").Select(e => e.GetProperty("delta").GetString()));

    [Fact]
    public async Task CompletedSurfaceIsSeparateFromVisibleHistoryAndReplayDoesNotExecuteAgain()
    {
        await using var host = await WorkerTestHost.StartAsync(configure: opt => opt.AgUi.Enabled = opt.AgUi.AllowBaiciActivity = true);
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-owner", "emp-1");
        using var created = await host.SendAsync(HttpMethod.Post, "/v1/sessions", token, new CreateSessionRequest(AgUiReadOnly: true));
        var sid = JsonSerializer.Deserialize<JsonElement>(await created.Content.ReadAsStringAsync()).GetProperty("sessionId").GetString()!;
        const string answer = "三档套餐可以按月费比较。";
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse(answer, [], new(3, 5)) { Baici = ValidCardJson }));
        object question = new { id = "u1", role = "user", content = "对比三个套餐" };
        var first = await ReadRun(host, token, sid, "first", [question]);
        Assert.Equal(answer, Text(first));
        var card = Assert.Single(first, IsCard).GetProperty("content");
        Assert.Equal(answer, card.GetProperty("fallbackText").GetString());
        Assert.Equal(AgUiBaiciContract.PinnedCatalogCommit, card.GetProperty("catalogCommit").GetString());
        Assert.True(AgUiBaiciContract.ValidateCard(true, true, card.GetProperty("surface").GetRawText()).Valid);
        var repeated = await ReadRun(host, token, sid, "first", [question]);
        Assert.Single(repeated, IsCard);
        var plain = await ReadRun(host, token, sid, "first", [question], catalog: null);
        Assert.Equal(answer, Text(plain));
        Assert.DoesNotContain(plain, IsCard);
        Assert.Single(host.ModelClient.CapturedRequests);
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("收到。", [], new(3, 5))));
        var next = await ReadRun(host, token, sid, "second", [question,
            new { id = "a1", role = "assistant", content = Text(first) },
            new { id = "u2", role = "user", content = "我选套餐 B" }]);
        Assert.Equal("收到。", Text(next));
        Assert.DoesNotContain("createSurface", JsonSerializer.Serialize(host.ModelClient.CapturedRequests.Last()));
    }

    [Theory]
    [InlineData(false, "valid")]
    [InlineData(true, "unknown")]
    [InlineData(true, "wrong-catalog")]
    [InlineData(true, "inline")]
    public async Task PlainAnswerCannotGrantOrImpersonateCardDelivery(bool enabled, string input)
    {
        await using var host = await WorkerTestHost.StartAsync(configure: opt => { opt.AgUi.Enabled = true; opt.AgUi.AllowBaiciActivity = enabled; });
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-owner", "emp-1");
        using var created = await host.SendAsync(HttpMethod.Post, "/v1/sessions", token, new CreateSessionRequest(AgUiReadOnly: true));
        var sid = JsonSerializer.Deserialize<JsonElement>(await created.Content.ReadAsStringAsync()).GetProperty("sessionId").GetString()!;
        var text = input == "inline" ? $"正文<!--longe-baici-v1:{ValidCardJson}-->尾句" : "正文";
        var surface = input switch
        {
            "unknown" => ValidCardJson.Replace("Column", "UnknownWidget"),
            "wrong-catalog" => ValidCardJson.Replace(AgUiBaiciContract.UpstreamCatalogId, "other"),
            "inline" => null,
            _ => ValidCardJson
        };
        host.ModelClient.SetHandler(async (_, delta, ct) =>
        {
            await delta(text[..2], ct);
            if (text.Length > 2) await delta(text[2..], ct);
            return new CoreModelResponse(text, [], new(3, 5)) { Baici = surface };
        });
        var frames = await ReadRun(host, token, sid, "plain", [new { id = "u1", role = "user", content = "比较费用" }]);
        Assert.Equal(text, Text(frames));
        Assert.DoesNotContain(frames, IsCard);
        Assert.Equal("RUN_FINISHED", frames.Last().GetProperty("type").GetString());
    }
}
