using System.Net;
using System.Text.Json;
using Cordis.Console;

namespace Longe.Web.Client.Tests.Integration;

public sealed class ConsoleCompositionFixture : WebCompositionFixture
{
    public new const string Name = "shared-console-composition";
    protected override IReadOnlyList<string> ExtraPatches()
    {
        var path = Path.Combine(Home, "console.patch.yaml");
        File.WriteAllText(path, "patches:\n  - insert:\n      - { id: cordis-console, name: cordis-console }\n");
        return [.. base.ExtraPatches(), path];
    }
}
[CollectionDefinition(ConsoleCompositionFixture.Name)]
public sealed class ConsoleCompositionCollection : ICollectionFixture<ConsoleCompositionFixture>;

/// <summary>保留旧面板的真实管理事务、安全、日志和聊天恢复覆盖，改走共同 ConsoleApi。</summary>
[Collection(ConsoleCompositionFixture.Name)]
public class WebCordisManagementTests(ConsoleCompositionFixture fixture) : WebCompositionTests(fixture)
{
    [Fact]
    public async Task Tree_reports_actual_rows_fibers_and_services()
    {
        using var client = await ClientAsync();
        var tree = await ConsoleAsync(client, "state");
        var row = Assert.Single(tree.GetProperty("rows").EnumerateArray(), item => item.GetProperty("id").GetString() == "web-server");
        var fiber = Assert.Single(tree.GetProperty("fibers").EnumerateArray(), item => item.GetProperty("fiberId").GetString() == row.GetProperty("fiberId").GetString());
        Assert.Equal("active", fiber.GetProperty("phase").GetString());
        var service = Assert.Single(tree.GetProperty("services").EnumerateArray(), item => item.GetProperty("key").GetString() == "Longe.WebServer.IWebServer");
        Assert.True(service.GetProperty("published").GetBoolean());
        // #194：权威值代次（registry 单调）必须穿透 Boot → adapter → wire。
        Assert.True(service.GetProperty("generation").GetInt64() > 0);
    }
    [Fact]
    public async Task Preview_diffs_without_mutation_and_rejects_invalid_patch()
    {
        using var client = await ClientAsync();
        var preview = await ConsoleAsync(client, "patch/preview", new { yaml = "patches: [{id: session-stats, disabled: true}]" });
        Assert.True(preview.GetProperty("valid").GetBoolean());
        Assert.Equal("session-stats", Assert.Single(preview.GetProperty("rows").EnumerateArray(), row => row.GetProperty("change").GetString() == "changed").GetProperty("id").GetString());
        Assert.True(await Enabled(client, "session-stats"));
        var invalid = await ConsoleAsync(client, "patch/preview", new { yaml = "patches: [{id: absent, disabled: true}]" });
        Assert.False(invalid.GetProperty("valid").GetBoolean());
    }
    [Fact]
    public async Task Apply_disable_restore_and_failed_candidate_keep_authority()
    {
        using var client = await ClientAsync();
        try
        {
            Assert.True((await Patch(client, "session-stats", true)).GetProperty("completed").GetBoolean());
            Assert.False(await Enabled(client, "session-stats"));
        }
        finally { await Patch(client, "session-stats", false); }
        var failed = await ConsoleAsync(client, "patch/apply", new { yaml = "patches: [{id: session-stats, replaceName: no-such-plugin}]", baseRevision = (await ConsoleAsync(client, "state")).GetProperty("revision").GetInt64() });
        Assert.False(failed.GetProperty("completed").GetBoolean());
        Assert.True(await Enabled(client, "session-stats"));
    }
    [Fact]
    public async Task Console_recovers_removed_chat_roster_without_a_legacy_shell()
    {
        using var client = await ClientAsync();
        try
        {
            Assert.True((await Patch(client, "web-client", true)).GetProperty("completed").GetBoolean());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/cordis")).StatusCode);
            Assert.Contains("__LONGE_CLIENT_BOOT__", await client.GetStringAsync("/cordis"));
        }
        finally { await Patch(client, "web-client", false); }
        Assert.Contains("@longe/client-ui-chat", await client.GetStringAsync("/"));
    }
    [Theory]
    [InlineData("/api/cordis/state")]
    [InlineData("/api/cordis/events")]
    public async Task Console_api_checks_trust_before_cookie(string path)
    {
        foreach (var authenticated in new[] { false, true })
        {
            using var client = authenticated ? await ClientAsync() : new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{Fixture.Port}"),
            };
            foreach (var header in new string?[] { null, "Origin", "Host", "Sec-Fetch-Site" })
            {
                if (authenticated && header is null) continue;
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                if (header is not null)
                    request.Headers.TryAddWithoutValidation(header, header switch
                    {
                        "Origin" => "https://evil.example",
                        "Host" => "evil.example:8080",
                        _ => "cross-site",
                    });
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(header is null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden,
                    response.StatusCode);
            }
        }
    }
    [Fact]
    public async Task Logs_stream_on_shared_sse_and_stop_on_disconnect()
    {
        using var client = await ClientAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await client.GetAsync("/api/cordis/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var text = "console-http-" + Guid.NewGuid().ToString("N");
        Fixture.Context.Require<IConsoleLog>().Write("test", text);
        while (!(await reader.ReadLineAsync(timeout.Token))!.Contains(text, StringComparison.Ordinal)) { }
    }
    private static async Task<JsonElement> Patch(HttpClient client, string id, bool disabled)
    {
        var yaml = $"patches: [{{id: {id}, disabled: {disabled.ToString().ToLowerInvariant()}}}]";
        var preview = await ConsoleAsync(client, "patch/preview", new { yaml });
        Assert.True(preview.GetProperty("valid").GetBoolean());
        return await ConsoleAsync(client, "patch/apply", new { yaml, baseRevision = preview.GetProperty("baseRevision").GetInt64() });
    }
    private static async Task<bool> Enabled(HttpClient client, string id) => (await ConsoleAsync(client, "state")).GetProperty("rows").EnumerateArray().Single(row => row.GetProperty("id").GetString() == id).GetProperty("enabled").GetBoolean();
}

/// <summary>每个破坏性候选单独装配，避免与常驻控制台夹具嵌套持有进程环境。</summary>
public sealed class IsolatedConsoleCompositionTests : WebCompositionTests
{
    public IsolatedConsoleCompositionTests() : base(new ConsoleCompositionFixture()) { }

    [Theory]
    [InlineData("cordis-console", "disabled: true")]
    [InlineData("cordis-console", "replaceName: session-stats, config: null")]
    [InlineData("web-server", "disabled: true")]
    [InlineData("web-frontend", "disabled: true")]
    [InlineData("credentials", "disabled: true")]
    public async Task Serving_console_and_its_auth_dependencies_cannot_be_removed(string rowId, string operation)
    {
        var isolated = Fixture;
        try
        {
            await isolated.InitializeAsync();
            var management = isolated.Context.Require<Longe.Composition.ICompositionManagement>();
            var before = await management.GetStateAsync();
            var result = await management.ApplyPatchAsync(
                $"patches: [{{id: {rowId}, {operation}}}]", before.Revision);
            Assert.Equal("rejected", result.Outcome.ToString().ToLowerInvariant());
            var after = await management.GetStateAsync();
            Assert.Equal(before.Revision, after.Revision);
            Assert.Equal(before.Rows.Select(row => row.FiberId), after.Rows.Select(row => row.FiberId));
            using var client = await isolated.ClientAsync();
            Assert.Equal(before.Revision, (await ConsoleAsync(client, "state")).GetProperty("revision").GetInt64());
        }
        finally { await isolated.DisposeAsync(); }
    }
}
