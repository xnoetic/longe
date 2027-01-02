using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Longe.Agent;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

// R-111, D-140, S-117..S-118, A-204..A-206.
public sealed class SurfaceAppTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-surface-app-" + Guid.NewGuid().ToString("N"));
    private const string Catalog = "https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json";

    private const string InteractiveWithButtonUi = """
        {"version":"1.0","createSurface":{
          "surfaceId":"plans","catalogId":"https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json",
          "dataModel":{"pick":"B","btnText":"提交所选方案","tasks":[{"name":"核对合同","done":false},{"name":"安排签约","done":true}]},
          "components":[
            {"id":"root","component":"Column","children":["pick","tasks","footer"]},
            {"id":"pick","component":"Choice","label":"选择方案","value":{"@path":"/pick"},"options":[{"label":"方案 A","value":"A"},{"label":"方案 B","value":"B"}]},
            {"id":"tasks","component":"Checklist","items":{"@path":"/tasks"},"textField":"name","doneField":"done"},
            {"id":"footer","component":"Row","children":["go","direct"]},
            {"id":"go","component":"Button","label":{"@path":"/btnText"},"action":{"event":{"name":"pick","userMessage":"我选方案 B"}}},
            {"id":"direct","component":"Button","label":"立即办理","action":{"event":{"name":"apply","userMessage":"请帮我办理"}}}
          ]}}
        """;

    private const string ReadOnlyChartUi = """
        {"version":"1.0","createSurface":{
          "surfaceId":"spend","catalogId":"https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json",
          "dataModel":{"total":4280,"rows":[{"cat":"餐饮","cost":1800},{"cat":"交通","cost":680}]},
          "components":[
            {"id":"root","component":"Column","children":["sum","chart","ask"]},
            {"id":"sum","component":"Stat","label":"上月支出","value":{"@path":"/total"},"unit":"元"},
            {"id":"chart","component":"BarChart","rows":{"@path":"/rows"},"labelField":"cat","valueField":"cost"},
            {"id":"ask","component":"Button","label":"继续分析","action":{"event":{"name":"ask","userMessage":"帮我分析上月支出"}}}
          ]}}
        """;

    public SurfaceAppTests() => DevelopmentProfile.InitializeHost(home);
    public void Dispose() => Directory.Delete(home, true);

    [Fact]
    public void A196_HasEditableControlsDistinguishesInteractiveFromReadOnly()
    {
        Assert.True(GeneratedUiValidator.HasEditableControls(InteractiveWithButtonUi));
        Assert.False(GeneratedUiValidator.HasEditableControls(ReadOnlyChartUi));
        Assert.False(GeneratedUiValidator.HasEditableControls("{bad"));
    }

    [Fact]
    public void A197_StripConversationButtonsRemovesButtonsPrunesEmptyContainersAndReportsLabels()
    {
        var (stripped, removed) = GeneratedUiValidator.StripConversationButtons(InteractiveWithButtonUi);
        Assert.Equal(["提交所选方案", "立即办理"], removed);
        Assert.DoesNotContain("\"Button\"", stripped);
        Assert.DoesNotContain("\"footer\"", stripped);
        Assert.DoesNotContain("userMessage", stripped);
        Assert.True(GeneratedUiValidator.HasEditableControls(stripped));
        using var doc = JsonDocument.Parse(stripped);
        Assert.True(GeneratedUiValidator.TryValidate(doc.RootElement, out _, out var err), err);
        Assert.Equal("BAD_INPUT", Assert.Throws<DeskError>(() => GeneratedUiValidator.StripConversationButtons(ReadOnlyChartUi)).Code);
    }

    [Fact]
    public async Task A196_A198_OpenCountsDismissAndLegacySchemaCompatibility()
    {
        // Legacy v1 5-field file written by PR #421 loads cleanly with OpenCount=0 and PromptDismissed=false.
        var keptId = Guid.NewGuid().ToString("N");
        var legacyJson = JsonSerializer.Serialize(new
        {
            schema = 1,
            items = new[] { new { id = keptId, title = "旧留存", revision = 2, ui = InteractiveWithButtonUi, requestId = "legacy-1" } }
        });
        DevelopmentProfile.Write(home, SurfaceStore.FileName, Encoding.UTF8.GetBytes(legacyJson));

        await using var health = new StorageHealth(home, new CenterScenarios.FakeVolume());
        var store = new SurfaceStore(home, health);
        var readOnly = store.Keep(new("keep", Title: "上月花销", Confirmed: true, RequestId: "ro-1"), ReadOnlyChartUi);

        // Open #1 and #2: below threshold, no prompt. Revision remains unchanged (2).
        var o1 = store.OpenRecord(keptId);
        Assert.Equal(1, o1.OpenCount);
        Assert.Equal(2L, o1.Revision);
        Assert.False(SurfaceAppPolicy.ShouldPrompt(true, o1.OpenCount, o1.PromptDismissed, false));

        var o2 = store.OpenRecord(keptId);
        Assert.Equal(2, o2.OpenCount);
        Assert.False(SurfaceAppPolicy.ShouldPrompt(true, o2.OpenCount, o2.PromptDismissed, false));

        // Open #3: interactive surface prompts.
        var o3 = store.OpenRecord(keptId);
        Assert.Equal(3, o3.OpenCount);
        Assert.True(SurfaceAppPolicy.ShouldPrompt(true, o3.OpenCount, o3.PromptDismissed, false));

        // Dismiss requires owner confirmation and permanently suppresses prompting.
        Assert.Equal("CONFIRM_REQUIRED", Assert.Throws<HostError>(() =>
            store.DismissPrompt(new("dismissPrompt", Id: keptId, Revision: 2, Confirmed: false))).Code);
        store.DismissPrompt(new("dismissPrompt", Id: keptId, Revision: 2, Confirmed: true));
        var o4 = store.OpenRecord(keptId);
        Assert.Equal(4, o4.OpenCount);
        Assert.True(o4.PromptDismissed);
        Assert.False(SurfaceAppPolicy.ShouldPrompt(true, o4.OpenCount, o4.PromptDismissed, false));

        // Read-only chart opened 4 times never prompts.
        for (int i = 1; i <= 4; i++)
        {
            var ro = store.OpenRecord(readOnly.Id);
            Assert.Equal(i, ro.OpenCount);
            Assert.False(SurfaceAppPolicy.ShouldPrompt(GeneratedUiValidator.HasEditableControls(ro.Ui), ro.OpenCount, ro.PromptDismissed, false));
        }
    }

    [Fact]
    public async Task A197_A198_MechanicalPackRouteProducesMinimalBundleAndEnforcesBoundaries()
    {
        var access = new LocalAccess(home, TimeProvider.System);
        await using var health = new StorageHealth(home, new CenterScenarios.FakeVolume());
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();
        var store = new SurfaceStore(home, health);
        var interactive = store.Keep(new("keep", Title: "方案与待办", Confirmed: true, RequestId: "pack-1"), InteractiveWithButtonUi);
        var readOnly = store.Keep(new("keep", Title: "上月花销", Confirmed: true, RequestId: "pack-ro"), ReadOnlyChartUi);

        await using var app = LocalServer.Create(access, 0);
        SurfaceRoutes.Map(app, center, home, health, null);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("Origin", address);
            async Task<HttpResponseMessage> Post(string body) =>
                await client.PostAsync("/api/surfaces", new StringContent(body, Encoding.UTF8, "application/json"));

            // Unauthenticated and non-UI clients are rejected.
            Assert.Equal(HttpStatusCode.Unauthorized, (await Post($$"""{"action":"pack","id":"{{interactive.Id}}"}""")).StatusCode);
            client.DefaultRequestHeaders.Add("X-Longe-Client", "lg");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64)));
            Assert.Equal(HttpStatusCode.Forbidden, (await Post($$"""{"action":"pack","id":"{{interactive.Id}}"}""")).StatusCode);

            // Switch to trusted local UI client.
            client.DefaultRequestHeaders.Remove("X-Longe-Client");
            client.DefaultRequestHeaders.Add("X-Longe-Client", "ui");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access.Exchange(access.Issue()!)!);

            // Open 3 times via route -> shouldPrompt flips true on #3.
            for (int i = 1; i <= 3; i++)
            {
                var res = await Post($$"""{"action":"open","id":"{{interactive.Id}}"}""");
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var detail = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(i, detail.RootElement.GetProperty("openCount").GetInt32());
                Assert.True(detail.RootElement.GetProperty("interactive").GetBoolean());
                Assert.Equal(i >= 3, detail.RootElement.GetProperty("shouldPrompt").GetBoolean());
            }

            // Read-only surface opened 3 times -> shouldPrompt stays false and pack returns 400.
            for (int i = 1; i <= 3; i++)
            {
                var res = await Post($$"""{"action":"open","id":"{{readOnly.Id}}"}""");
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var detail = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.False(detail.RootElement.GetProperty("interactive").GetBoolean());
                Assert.False(detail.RootElement.GetProperty("shouldPrompt").GetBoolean());
            }
            Assert.Equal(HttpStatusCode.BadRequest, (await Post($$"""{"action":"pack","id":"{{readOnly.Id}}"}""")).StatusCode);

            // Mechanical pack succeeds for interactive surface and returns minimal bundle + removedButtons, NEVER installing.
            var packRes = await Post($$"""{"action":"pack","id":"{{interactive.Id}}","revision":1}""");
            Assert.Equal(HttpStatusCode.OK, packRes.StatusCode);
            using var packedDoc = JsonDocument.Parse(await packRes.Content.ReadAsStringAsync());
            var removed = packedDoc.RootElement.GetProperty("removedButtons").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Assert.Equal(["提交所选方案", "立即办理"], removed);
            var reviewApp = packedDoc.RootElement.GetProperty("review").GetProperty("application");
            Assert.Equal(SurfaceAppPacker.PackageIdFor(interactive.Id), reviewApp.GetProperty("packageId").GetString());
            Assert.Equal("方案与待办", reviewApp.GetProperty("name").GetString());
            Assert.Equal(["data.read", "data.write"], reviewApp.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.False(reviewApp.TryGetProperty("network", out var net) && net.ValueKind == JsonValueKind.Array && net.GetArrayLength() > 0);
            Assert.False(reviewApp.TryGetProperty("worker", out var wrk) && wrk.ValueKind == JsonValueKind.Object);
            // Pack must NEVER install the application automatically.
            Assert.Null(center.FindInstalledPackageKey(SurfaceAppPacker.PackageIdFor(interactive.Id)));

            // Storage pause refuses pack.
            health.Report(new CenterScenarios.DiskFull(), "applications");
            var pausedRes = await Post($$"""{"action":"pack","id":"{{interactive.Id}}","revision":1}""");
            Assert.Equal(HttpStatusCode.Conflict, pausedRes.StatusCode);
            Assert.Contains("STORAGE_PAUSED", await pausedRes.Content.ReadAsStringAsync());
        }
        finally { await app.StopAsync(); }
    }
}
