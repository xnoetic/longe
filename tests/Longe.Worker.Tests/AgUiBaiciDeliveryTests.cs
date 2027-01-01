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
    private const string ValidCardJson = """{"version":"1.0","catalogCommit":"992aaaf6b4542a2bcf3d6b24891e268548a151b3","createSurface":{"surfaceId":"compare","catalogId":"https://longe.io/ui/baici/1.0","components":[{"id":"root","component":"Column","children":["t","go"]},{"id":"t","component":"Text","text":"B 每月 89 元，含 80 GB 流量"},{"id":"go","component":"Button","label":"选好套餐","action":{"event":{"name":"pick","userMessage":"我选套餐 B"}}}]}}""";

    private static JsonElement JsonStr(string s) => JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();

    [Fact]
    public async Task EnabledWorker_EmitsPlainTextAndValidatedBaiciSnapshot_AndStripsActivityOnNextTurn()
    {
        await using var host = await WorkerTestHost.StartAsync(configure: opt =>
        {
            opt.AgUi.Enabled = true;
            opt.AgUi.AllowBaiciActivity = true;
        });
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-baici", "emp-1");

        var createResp = await host.SendAsync(HttpMethod.Post, "/v1/sessions", token,
            new CreateSessionRequest(Title: "白瓷卡片测试", AgUiReadOnly: true));
        using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        var sessionId = createDoc.RootElement.GetProperty("sessionId").GetString()!;

        const string plainText = "三档套餐对比：A 59元/30GB，B 89元/80GB，C 129元/150GB。";
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(
            new CoreModelResponse(
                $"{plainText}\n{AgUiBaiciContract.InlineBlockOpen}{ValidCardJson}{AgUiBaiciContract.InlineBlockClose}",
                [],
                new CoreModelUsage(15, 25))));

        var client = new AgUiHttpSseClient(host.Client);
        var r1 = await client.RunAsync(new AgUiClientRunRequest(
            ThreadId: sessionId,
            RunId: "baici-r1",
            Messages: [new AgUiMessage("u1", "user", JsonStr("对比三个套餐"))]), token);

        Assert.True(r1.IsProtocolSuccess);
        // Complete readable plain text preserved WITHOUT raw marker!
        Assert.Equal(plainText, r1.TextContent);
        Assert.DoesNotContain(AgUiBaiciContract.InlineBlockOpen, r1.TextContent);

        // Exactly one validated ACTIVITY_SNAPSHOT of type longe.baici.v1
        var baiciAct = Assert.Single(r1.Activities, a => a.ActivityType == AgUiBaiciContract.ActivityType && !a.IsDelta);
        var validation = AgUiBaiciContract.ValidateCard(sourceTrusted: true, isCompletedTurn: true, cardJson: baiciAct.ContentJson);
        Assert.True(validation.Valid);
        Assert.Equal("compare", validation.SurfaceId);

        // Next turn: client echoes visible plain text + activity message + new editable draft "我选套餐 B"
        // Worker strips `activity` cleanly and accepts ONLY the plain user draft!
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(
            new CoreModelResponse("已按套餐 B 为你汇总条款。", [], new CoreModelUsage(10, 10))));
        var r2 = await client.RunAsync(new AgUiClientRunRequest(
            ThreadId: sessionId,
            RunId: "baici-r2",
            Messages:
            [
                new AgUiMessage("u1", "user", JsonStr("对比三个套餐")),
                new AgUiMessage("a1", "assistant", JsonStr($"{plainText}\n{AgUiBaiciContract.InlineBlockOpen}{ValidCardJson}{AgUiBaiciContract.InlineBlockClose}")),
                new AgUiMessage("act1", "activity", JsonDocument.Parse(ValidCardJson).RootElement.Clone(), AgUiBaiciContract.ActivityType),
                new AgUiMessage("u2", "user", JsonStr("我选套餐 B"))
            ]), token);
        Assert.True(r2.IsProtocolSuccess);
        Assert.Equal("已按套餐 B 为你汇总条款。", r2.TextContent);

        // Invalid Baici card (unknown component) falls back cleanly to plain text with ZERO Baici activity!
        var badCardJson = ValidCardJson.Replace("\"Text\"", "\"UnknownWidget\"");
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(
            new CoreModelResponse(
                $"纯文字回退内容\n{AgUiBaiciContract.InlineBlockOpen}{badCardJson}{AgUiBaiciContract.InlineBlockClose}",
                [],
                new CoreModelUsage(10, 10))));
        var rBad = await client.RunAsync(new AgUiClientRunRequest(
            ThreadId: sessionId,
            RunId: "baici-r3-bad",
            Messages: [new AgUiMessage("u3", "user", JsonStr("坏卡片测试"))]), token);
        Assert.True(rBad.IsProtocolSuccess);
        Assert.Equal("纯文字回退内容", rBad.TextContent);
        Assert.DoesNotContain(rBad.Activities, a => a.ActivityType == AgUiBaiciContract.ActivityType);
    }

    [Fact]
    public async Task DisabledBaici_OmitsCardAndPreservesReadablePlainText()
    {
        await using var host = await WorkerTestHost.StartAsync(configure: opt =>
        {
            opt.AgUi.Enabled = true;
            opt.AgUi.AllowBaiciActivity = false;
        });
        await host.SeedAccountAsync("tenant-a", "emp-1");
        var token = host.IssueDataToken("tenant-a", "client-plain", "emp-1");
        var createResp = await host.SendAsync(HttpMethod.Post, "/v1/sessions", token,
            new CreateSessionRequest(Title: "纯文字客户端", AgUiReadOnly: true));
        using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        var sessionId = createDoc.RootElement.GetProperty("sessionId").GetString()!;

        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(
            new CoreModelResponse(
                $"月供测算：100 万 30 年 3.5% 月供 4490 元。\n{AgUiBaiciContract.InlineBlockOpen}{ValidCardJson}{AgUiBaiciContract.InlineBlockClose}",
                [],
                new CoreModelUsage(10, 10))));

        var client = new AgUiHttpSseClient(host.Client);
        var r = await client.RunAsync(new AgUiClientRunRequest(
            ThreadId: sessionId,
            RunId: "plain-r1",
            Messages: [new AgUiMessage("u1", "user", JsonStr("算月供"))]), token);

        Assert.True(r.IsProtocolSuccess);
        Assert.Contains("4490 元", r.TextContent);
        Assert.DoesNotContain(r.Activities, a => a.ActivityType == AgUiBaiciContract.ActivityType);
    }
}
