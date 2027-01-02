using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

// D-151. Per-app UI style persistence (Qingliu default, optional Baici per app) and packed Surface App switcher.
public sealed class AppUiStyleTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-ui-style-" + Guid.NewGuid().ToString("N"));

    public AppUiStyleTests() => DevelopmentProfile.InitializeHost(home);
    public void Dispose() => Directory.Delete(home, true);

    [Fact]
    public void SettingsPersistPerAppAndRevertDefaultCleanly()
    {
        var store = new AppUiStyleSettings(home);
        var initial = store.Read();
        Assert.Equal(0L, initial.Revision);
        Assert.Empty(initial.Styles);

        // Switching calendar to baici does not affect ledger or any other app.
        var afterCal = store.Set(new("ai.longe.calendar", "baici"));
        Assert.Equal(1L, afterCal.Revision);
        Assert.Equal("baici", afterCal.Styles["ai.longe.calendar"]);
        Assert.False(afterCal.Styles.ContainsKey("ai.longe.zhangben"));

        // Setting the same style is a no-op (revision stays unchanged).
        Assert.Equal(1L, store.Set(new("ai.longe.calendar", "baici")).Revision);

        // New instance reads persisted file across restart.
        var reloaded = new AppUiStyleSettings(home).Read();
        Assert.Equal(1L, reloaded.Revision);
        Assert.Equal("baici", reloaded.Styles["ai.longe.calendar"]);

        // Switching back to default qingliu removes the override entry.
        var reverted = store.Set(new("ai.longe.calendar", "qingliu"));
        Assert.Equal(2L, reverted.Revision);
        Assert.Empty(reverted.Styles);

        // Invalid style or app id is rejected.
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() => store.Set(new("ai.longe.calendar", "other"))).Code);
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() => store.Set(new("../bad", "baici"))).Code);
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() => store.Set(new("", "baici"))).Code);
    }

    [Fact]
    public async Task RoutesEnforceUiClientAndPersistPerAppStyles()
    {
        var access = new LocalAccess(home, TimeProvider.System);
        await using var health = new StorageHealth(home, new CenterScenarios.FakeVolume());
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();

        await using var app = LocalServer.Create(access, 0);
        var uiStyles = new AppUiStyleSettings(home);
        app.MapGet("/api/preferences/ui-styles", () => Results.Json(uiStyles.Read(), HostJsonContext.Strict.AppUiStyleView));
        app.MapPost("/api/preferences/ui-styles", (AppUiStylePatch input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(health.Save(() => uiStyles.Set(input)), HostJsonContext.Strict.AppUiStyleView);
        });
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("Origin", address);

            // Non-UI client cannot mutate styles.
            client.DefaultRequestHeaders.Add("X-Longe-Client", "lg");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64)));
            var forbidden = await client.PostAsync("/api/preferences/ui-styles",
                new StringContent("""{"appId":"ai.longe.calendar","style":"baici"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

            // Trusted local UI client can read and write per-app styles.
            client.DefaultRequestHeaders.Remove("X-Longe-Client");
            client.DefaultRequestHeaders.Add("X-Longe-Client", "ui");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access.Exchange(access.Issue()!)!);

            var getEmpty = await client.GetAsync("/api/preferences/ui-styles");
            Assert.Equal(HttpStatusCode.OK, getEmpty.StatusCode);
            using (var doc = JsonDocument.Parse(await getEmpty.Content.ReadAsStringAsync()))
                Assert.Empty(doc.RootElement.GetProperty("styles").EnumerateObject());

            var setRes = await client.PostAsync("/api/preferences/ui-styles",
                new StringContent("""{"appId":"ai.longe.zhangben","style":"baici"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, setRes.StatusCode);
            using (var doc = JsonDocument.Parse(await setRes.Content.ReadAsStringAsync()))
            {
                Assert.Equal(1L, doc.RootElement.GetProperty("revision").GetInt64());
                Assert.Equal("baici", doc.RootElement.GetProperty("styles").GetProperty("ai.longe.zhangben").GetString());
            }

            var badRes = await client.PostAsync("/api/preferences/ui-styles",
                new StringContent("""{"appId":"ai.longe.zhangben","style":"neon"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public void PackedSurfaceHtmlDefaultsToQingliuWithSelfDrawnSwitcher()
    {
        const string ui = """
            {"version":"1.0","createSurface":{
              "surfaceId":"s","catalogId":"https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json",
              "dataModel":{"pick":"A"},
              "components":[
                {"id":"root","component":"Column","children":["pick"]},
                {"id":"pick","component":"Choice","label":"选择","value":{"@path":"/pick"},"options":[{"label":"甲","value":"A"},{"label":"乙","value":"B"}]}
              ]}}
            """;
        var built = SurfaceAppPacker.Build(new KeptSurface("0123456789abcdef0123456789abcdef", "待办清单", 1, ui, "req-1"), null, null);
        var html = built.Snapshot.ReadText("index.html");
        Assert.Contains("id=\"uiStyleSwitch\"", html);
        Assert.Contains("role=\"radiogroup\"", html);
        Assert.Contains("data-ui-style=\"qingliu\"", html);
        Assert.Contains("data-ui-style=\"baici\"", html);
        Assert.DoesNotContain("<select", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("setUiStyle", html);
    }
}
