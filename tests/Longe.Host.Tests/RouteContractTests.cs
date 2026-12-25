using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Longe.Core;
using Longe.Host;
using Longe.Terminal;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// #239 (M12 P4). Runtime ASP.NET Core EndpointDataSource introspection + // route: annotation
// coverage gate generating and verifying contracts/ROUTES.md. Any new or changed route without
// a matching contract annotation, or any drift in contracts/ROUTES.md, fails this test immediately.
//
// route: GET /
// route: GET /apps
// route: GET /authority.js
// route: GET /authority.css
// route: GET /controls.js
// route: GET /models.js
// route: GET /controls.css
// route: GET /models.css
// route: GET /usage.js
// route: GET /usage.css
// route: GET /files.js
// route: GET /files.css
// route: GET /highlight.js
// route: GET /help.js
// route: GET /help.css
// route: GET /help-cover.css
// route: GET /help-detail/index.js
// route: GET /help-cover.js
// route: GET /brand/seal.svg
// route: GET /brand/pendant.svg
// route: GET /brand/wordmark-display.svg
// route: GET /brand/day-far.svg
// route: GET /brand/day-mid.svg
// route: GET /brand/day-near.svg
// route: GET /brand/day-clouds.svg
// route: GET /brand/day-orb.svg
// route: GET /mark.svg
// route: GET /connection.js
// route: GET /wiring.js
// route: GET /wirings.js
// route: GET /detached.js
// route: GET /storage.js
// route: GET /shell.js
// route: GET /settings.js
// route: GET /settings.css
// route: GET /workspace.js
// route: GET /season.js
// route: GET /deskband.js
// route: GET /deskband.css
// route: GET /deskart.js
// route: GET /landscape.js
// route: GET /navigation.js
// route: GET /projects.js
// route: GET /shell.css
// route: GET /terminal.js
// route: GET /terminal.css
// route: GET /rightpanel.js
// route: GET /rightpanel.css
// route: GET /vendor/xterm/xterm.mjs
// route: GET /vendor/xterm/xterm.css
// route: GET /vendor/xterm/addon-fit.mjs
// route: GET /errors.json
// route: GET /health/live
// route: GET /health/startup
// route: GET /health/ready
// route: GET /api/whoami
// route: POST /api/ticket
// route: POST /api/session
// route: POST /api/shutdown
// route: GET /api/state
// route: GET /api/storage
// route: POST /api/storage/recheck
// route: GET /api/storage/overview
// route: POST /api/storage/scan
// route: POST /api/storage/clean
// route: POST /api/storage/audit
// route: GET /api/preferences
// route: POST /api/preferences
// route: POST /api/preferences/instructions-folder
// route: GET /api/rail
// route: POST /api/rail
// route: GET /api/catalogue
// route: GET /api/history/{key}
// route: POST /api/service
// route: POST /api/authority
// route: POST /api/picker
// route: GET /api/receipt/{key}/{requestId}
// route: POST /api/preview
// route: GET /api/developer
// route: POST /api/developer
// route: POST /api/developer/folder
// route: POST /api/developer/pack
// route: POST /api/trial
// route: POST /api/actions
// route: POST /api/void
// route: GET /api/open/{key}
// route: POST /api/call
// route: GET /api/export/{key}
// route: GET /api/previous
// route: GET /api/views
// route: GET /api/views/{viewId}
// route: POST /api/views
// route: POST /api/views/{viewId}/attach
// route: POST /api/views/{viewId}/close
// route: GET /api/terminal
// route: POST /api/terminal/open
// route: POST /api/terminal/input
// route: POST /api/terminal/resize
// route: POST /api/terminal/claim
// route: POST /api/terminal/close
// route: POST /api/terminal/sources
// route: POST /api/terminal/shell
// route: POST /api/terminal/model
// route: GET /api/terminal/follow
// route: POST /api/usage
// route: GET /api/wiring
// route: POST /api/wiring/confirm
// route: POST /api/wiring/revoke
// route: GET /api/wiring/follow
// route: GET /api/shelf
// route: POST /api/shelf
// route: GET /api/source/{key}
// route: POST /api/source/{key}
//
// ws-op: client hello
// ws-op: client attend
// ws-op: client ready
// ws-op: client leave
// ws-op: client call
// ws-op: client connections
// ws-op: client answer
// ws-op: server hello
// ws-op: server refused
// ws-op: server call
// ws-op: server result
//
// pipe-verb: host->shell handshake (port, instance, version, ticket)
// pipe-verb: host->shell picker (NSOpenPanel directory chooser; #238 PR #255)
// pipe-verb: shell->host ticket (re-issue one-time ticket; #238 PR #255)
// pipe-verb: shell->host tasks (query active tasks/pending ops for D-77; #238 PR #255)
// pipe-verb: shell->host closeView (close detached NSWindow view; #238 PR #255)
// pipe-verb: shell->host shutdown (graceful stop; #238 PR #255)
// pipe-verb: shell->host eof-liveness (parent exit EOF triggers stop; #238 PR #255)
public sealed class RouteContractTests : IDisposable
{
    private readonly string home;

    public RouteContractTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-routes-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
    }

    public void Dispose()
    {
        if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AGENTS.md"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static (string Method, string Path)[] IntrospectLiveRoutes(Microsoft.AspNetCore.Builder.WebApplication app)
    {
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(ds => ds.Endpoints);
        var routes = new List<(string Method, string Path)>();
        foreach (var endpoint in endpoints.OfType<RouteEndpoint>())
        {
            var raw = endpoint.RoutePattern.RawText ?? "/";
            var path = raw.Length > 1 ? raw.TrimEnd('/') : raw;
            if (!path.StartsWith('/')) path = "/" + path;
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
            foreach (var method in methods)
                routes.Add((method.ToUpperInvariant(), path));
        }
        return routes
            .Distinct()
            .OrderBy(r => CategoryOrder(r.Path))
            .ThenBy(r => r.Path, StringComparer.Ordinal)
            .ThenBy(r => r.Method, StringComparer.Ordinal)
            .ToArray();
    }

    private static int CategoryOrder(string path) => path switch
    {
        var p when p.StartsWith("/health/", StringComparison.Ordinal) => 0,
        "/" => 1,
        var p when p is "/api/whoami" or "/api/ticket" or "/api/session" or "/api/shutdown" => 2,
        var p when p.StartsWith("/api/terminal", StringComparison.Ordinal) => 3,
        var p when p.StartsWith("/api/wiring", StringComparison.Ordinal) => 4,
        var p when p == "/api/usage" => 5,
        var p when p.StartsWith("/api/", StringComparison.Ordinal) => 6,
        _ => 7,
    };

    private static string CategoryOf(string path) => path switch
    {
        var p when p.StartsWith("/health/", StringComparison.Ordinal) => "Health",
        "/" => "Static Redirect",
        var p when p is "/api/whoami" or "/api/ticket" or "/api/session" or "/api/shutdown" => "Auth & Control",
        var p when p == "/api/terminal/follow" => "Terminal NDJSON",
        var p when p.StartsWith("/api/terminal", StringComparison.Ordinal) => "Terminal REST",
        var p when p == "/api/wiring/follow" => "Wiring WebSocket",
        var p when p.StartsWith("/api/wiring", StringComparison.Ordinal) => "Wiring REST",
        var p when p == "/api/usage" => "Usage (D-43)",
        var p when p.StartsWith("/api/storage", StringComparison.Ordinal) => "Storage (R-26..R-28)",
        var p when p.StartsWith("/api/preferences", StringComparison.Ordinal) || p == "/api/rail" => "Preferences & Rail",
        var p when p.StartsWith("/api/developer", StringComparison.Ordinal) => "Developer Mode (R-22..R-24)",
        var p when p.StartsWith("/api/views", StringComparison.Ordinal) => "System Views (S-10)",
        var p when p.StartsWith("/api/shelf", StringComparison.Ordinal) || p.StartsWith("/api/source", StringComparison.Ordinal) => "Desk (D-101)",
        var p when p.StartsWith("/api/", StringComparison.Ordinal) => "Host & Apps",
        _ => "Static Asset",
    };

    private static HashSet<(string Method, string Path)> ReadAnnotatedRoutes(string root)
    {
        var result = new HashSet<(string, string)>();
        var rx = new Regex(@"^\s*//\s*route:\s*([A-Z]+)\s+(\S+)\s*$", RegexOptions.Multiline);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "tests/Longe.Host.Tests"), "*.cs"))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in rx.Matches(text))
                result.Add((match.Groups[1].Value, match.Groups[2].Value));
        }
        return result;
    }

    private static string[] ReadAnnotations(string root, string tag)
    {
        var rx = new Regex($@"^\s*//\s*{Regex.Escape(tag)}:\s*(.+?)\s*$", RegexOptions.Multiline);
        var list = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "tests/Longe.Host.Tests"), "*.cs"))
        {
            foreach (Match match in rx.Matches(File.ReadAllText(file)))
                list.Add(match.Groups[1].Value);
        }
        return list.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string RenderRoutesMarkdown(
        (string Method, string Path)[] liveRoutes,
        HashSet<(string Method, string Path)> annotated,
        string[] wsOps,
        string[] pipeVerbs)
    {
        var covered = liveRoutes.Count(r => annotated.Contains(r));
        var uncovered = liveRoutes.Where(r => !annotated.Contains(r)).ToArray();
        var stale = annotated.Where(a => !liveRoutes.Contains(a)).OrderBy(a => a.Path, StringComparer.Ordinal).ToArray();

        var sb = new StringBuilder();
        sb.AppendLine("# Longe.Host 路由与契约覆盖清册");
        sb.AppendLine();
        sb.AppendLine("> 自动生成文件：由 ASP.NET Core `EndpointDataSource` 运行时自省 + `tests/Longe.Host.Tests/*.cs` 中的 `// route:`、`// ws-op:`、`// pipe-verb:` 注解共同产出，并由 `RouteContractTests` 与 `tools/aot/run-route-parity.py` 强制校验。手工修改会被门禁拒绝；增删路由时运行 `LONGE_UPDATE_ROUTES=1 dotnet test tests/Longe.Host.Tests --filter RouteContractTests`。");
        sb.AppendLine();
        sb.AppendLine("## 覆盖汇总");
        sb.AppendLine();
        sb.AppendLine("| 指标 | 数量 |");
        sb.AppendLine("| --- | ---: |");
        sb.AppendLine($"| 运行时自省实时路由总数（HTTP / 静态资源 / NDJSON / WebSocket） | {liveRoutes.Length} |");
        sb.AppendLine($"| 已配 `// route:` 契约注解 | {covered} |");
        sb.AppendLine($"| 未覆盖实时路由 | {uncovered.Length} |");
        sb.AppendLine($"| 过期注解（代码已移除） | {stale.Length} |");
        sb.AppendLine($"| `/api/wiring/follow` WebSocket 帧协议条目 | {wsOps.Length} |");
        sb.AppendLine($"| `#238` 匿名管道控制动词清单（独立契约表，待 PR `#255` 合入联验） | {pipeVerbs.Length} |");
        sb.AppendLine();
        sb.AppendLine("## 实时路由清册（`EndpointDataSource`）");
        sb.AppendLine();
        sb.AppendLine("| 方法 | 路径 | 类别 | 契约注解 |");
        sb.AppendLine("| --- | --- | --- | --- |");
        foreach (var (method, path) in liveRoutes)
        {
            var status = annotated.Contains((method, path)) ? "covered" : "UNCOVERED";
            sb.AppendLine($"| `{method}` | `{path}` | {CategoryOf(path)} | `{status}` |");
        }
        sb.AppendLine();
        sb.AppendLine("## `/api/wiring/follow` WebSocket 帧协议");
        sb.AppendLine();
        sb.AppendLine("| 方向 | 操作/帧 `op`/`kind` |");
        sb.AppendLine("| --- | --- |");
        foreach (var entry in wsOps)
        {
            var parts = entry.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            sb.AppendLine($"| `{parts[0]}` | `{parts[1]}` |");
        }
        sb.AppendLine();
        sb.AppendLine("## `#238` 匿名管道控制动词清单");
        sb.AppendLine();
        sb.AppendLine("> 说明：截至当前主干基线 `2e327fe`，`#238`（PR `#255`）尚未合入 `main`；本表登记 `docs/desktop-app-plan.md` §2.3/§4.4 与 `#238` 约定的全双工控制动词（带 `id`、`kind` 与单帧字节上限），待 `#238` 合入后与正式版 NativeAOT 管道回归直接对拍。");
        sb.AppendLine();
        sb.AppendLine("| 方向 | 动词 | 说明 |");
        sb.AppendLine("| --- | --- | --- |");
        foreach (var entry in pipeVerbs)
        {
            var parts = entry.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            var desc = parts.Length > 2 ? parts[2].Trim('(', ')') : "";
            sb.AppendLine($"| `{parts[0]}` | `{parts[1]}` | {desc} |");
        }
        return sb.ToString();
    }

    [Fact]
    public async Task EndpointDataSource_matches_routes_md_with_100_percent_contract_coverage()
    {
        var root = RepoRoot();
        var access = new LocalAccess(home, TimeProvider.System);
        await using var health = new StorageHealth(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var settings = new ShellSettings(home);
        var services = BuiltinServices.ForProduction(home, health, () => settings.Read().UserInstructionsDir);
        await using var center = new ApplicationCenter(home, runtime, services, health);
        await center.StartAsync();
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => services.WorkbenchStore, () => services.ActiveWorkbenchDesk, () => services.WorkbenchOwners,
            borrowDesk: services.BorrowWorkbenchDesk);
        await using var terminals = new TerminalHub([Environment.ProcessPath!]);
        await using var app = LocalServer.Create(access, 0, health);
        var rail = new RailSettings(home);
        HostRoutes.MapAll(app, access, center, terminals, settings, rail, health, cleaner);

        await app.StartAsync();
        (string Method, string Path)[] live;
        try { live = IntrospectLiveRoutes(app); }
        finally { await app.StopAsync(); }
        Assert.True(live.Length >= 100, $"Expected 100+ live endpoints from EndpointDataSource, got {live.Length}.");

        var annotated = ReadAnnotatedRoutes(root);
        var uncovered = live.Where(r => !annotated.Contains(r)).ToArray();
        var stale = annotated.Where(a => !live.Contains(a)).ToArray();
        Assert.True(uncovered.Length == 0,
            "Uncovered routes missing '// route:' annotation: " + string.Join(", ", uncovered.Select(r => $"{r.Method} {r.Path}")));
        Assert.True(stale.Length == 0,
            "Stale '// route:' annotations not found in EndpointDataSource: " + string.Join(", ", stale.Select(r => $"{r.Method} {r.Path}")));

        var wsOps = ReadAnnotations(root, "ws-op");
        var pipeVerbs = ReadAnnotations(root, "pipe-verb");
        Assert.True(wsOps.Length >= 11, "Missing WebSocket frame protocol annotations.");
        Assert.True(pipeVerbs.Length >= 7, "Missing #238 pipe control verb annotations.");

        var expected = RenderRoutesMarkdown(live, annotated, wsOps, pipeVerbs);
        var routesPath = Path.Combine(root, "contracts/ROUTES.md");
        if (Environment.GetEnvironmentVariable("LONGE_UPDATE_ROUTES") == "1")
            File.WriteAllText(routesPath, expected, new UTF8Encoding(false));

        Assert.True(File.Exists(routesPath), "contracts/ROUTES.md is missing.");
        var actual = File.ReadAllText(routesPath, new UTF8Encoding(false));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task All_static_resources_and_health_endpoints_serve_strict_headers()
    {
        var access = new LocalAccess(home, TimeProvider.System);
        await using var health = new StorageHealth(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var settings = new ShellSettings(home);
        var services = BuiltinServices.ForProduction(home, health, () => settings.Read().UserInstructionsDir);
        await using var center = new ApplicationCenter(home, runtime, services, health);
        await center.StartAsync();
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => services.WorkbenchStore, () => services.ActiveWorkbenchDesk, () => services.WorkbenchOwners,
            borrowDesk: services.BorrowWorkbenchDesk);
        await using var terminals = new TerminalHub([Environment.ProcessPath!]);
        await using var app = LocalServer.Create(access, 0, health);
        HostRoutes.MapAll(app, access, center, terminals, settings, new RailSettings(home), health, cleaner);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
                .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(address)
            };

            foreach (var (method, path) in IntrospectLiveRoutes(app))
            {
                if (path.StartsWith("/api/", StringComparison.Ordinal)) continue;
                using var req = new HttpRequestMessage(new HttpMethod(method), path);
                using var res = await client.SendAsync(req);
                if (path == "/")
                {
                    Assert.Equal(HttpStatusCode.Found, res.StatusCode);
                    Assert.Equal("/apps", res.Headers.Location?.ToString());
                }
                else
                {
                    Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                }
                Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
                Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
                Assert.Equal("no-referrer", res.Headers.GetValues("Referrer-Policy").Single());
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
