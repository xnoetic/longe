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
// route: GET /references.js
// route: GET /fragment-sanitizer.js
// route: GET /relay-e2e.js
// route: GET /remote.js
// route: GET /remote-daemon-panel.js
// route: GET /remote-workbench
// route: GET /remote-workbench.css
// route: GET /remote-client.js
// route: GET /team
// route: GET /team-ledger.js
// route: GET /team-thread-state-ledger.js
// route: GET /team.css
// route: GET /team.js
// route: GET /appworker.js
// route: GET /authority.js
// route: GET /authority.css
// route: GET /controls.js
// route: GET /models.js
// route: GET /controls.css
// route: GET /models.css
// route: GET /usage.js
// route: GET /usage.css
// route: GET /agent-access.js
// route: GET /agent-access.css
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
// route: GET /layout-recovery.js
// route: GET /detached.js
// route: GET /storage.js
// route: GET /shell.js
// route: GET /settings.js
// route: GET /settings.css
// route: GET /workspace.js
// route: GET /season.js
// route: GET /kept-ui.js
// route: GET /baici.generated.js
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
// route: GET /tracepanel.js
// route: GET /tracepanel.css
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
// route: POST /api/storage/sessions/delete
// route: POST /api/storage/audit
// route: GET /api/preferences
// route: POST /api/preferences
// route: POST /api/preferences/instructions-folder
// route: GET /api/preferences/ui-styles
// route: POST /api/preferences/ui-styles
// route: GET /api/rail
// route: GET /api/rail/groups
// route: POST /api/rail/groups
// route: GET /api/storage/worktrees/preview
// route: POST /api/references/resolve
// route: GET /api/remote
// route: POST /api/remote/enabled
// route: POST /api/remote/pair
// route: POST /api/remote/pair/{id}/cancel
// route: POST /api/remote/devices/{deviceId}/revoke
// route: POST /api/remote/emergency-disconnect
// route: POST /api/remote/cards/{cardId}/confirm
// route: POST /api/remote/cards/{cardId}/reject
// route: GET /api/daemon
// route: POST /api/daemon/enable
// route: POST /api/daemon/disable
// route: POST /api/daemon/pair
// route: POST /api/daemon/pair/{id}/cancel
// route: POST /api/daemon/pair/{id}/confirm
// route: POST /api/daemon/devices/{deviceId}/update
// route: GET /api/daemon/devices/{deviceId}/revoke-preview
// route: POST /api/daemon/devices/{deviceId}/revoke
// route: POST /api/daemon/disconnect-all
// route: POST /api/daemon/notices/{id}/dismiss
// route: GET /api/daemon/preserved-commands
// route: POST /api/daemon/preserved-commands/{id}/stop
// route: GET /api/projects
// route: POST /api/projects
// route: POST /api/projects/remove
// route: GET /api/models/providers
// route: POST /api/models/key/set
// route: POST /api/models/key/clear
// route: GET /api/remote-bridge/hosts
// route: POST /api/remote-bridge/pair
// route: POST /api/remote-bridge/hosts/{hostId}/address
// route: POST /api/remote-bridge/hosts/{hostId}/remove
// route: POST /api/remote-bridge/hosts/{hostId}/connect
// route: GET /api/remote-bridge/hosts/{hostId}/projects
// route: POST /api/remote-bridge/hosts/{hostId}/query
// route: POST /api/remote-bridge/hosts/{hostId}/command
// route: GET /api/remote-bridge/hosts/{hostId}/pending
// route: POST /api/remote-bridge/hosts/{hostId}/approve
// route: POST /api/remote-bridge/hosts/{hostId}/events
// route: GET /api/team/status
// route: GET /api/team/snapshot
// route: POST /api/team/connect
// route: POST /api/team/disconnect
// route: POST /api/team/forget
// route: POST /api/team/object
// route: POST /api/team/preview
// route: POST /api/team/decision
// route: POST /api/team/quote
// route: POST /api/team/private
// route: POST /api/team/invite
// route: POST /api/team/revoke
// route: POST /api/team/policy
// route: POST /api/rail
// route: GET /api/catalogue
// route: GET /api/history/{key}
// route: POST /api/service
// route: POST /api/authority
// route: POST /api/picker
// route: GET /api/receipt/{key}/{requestId}
// route: POST /api/preview
// route: GET /api/pack
// route: POST /api/pack/folder
// route: POST /api/pack
// route: POST /api/trial
// route: POST /api/actions
// route: POST /api/void
// route: GET /api/open/{key}
// route: POST /api/call
// route: POST /api/draft
// route: GET /api/export/{key}
// route: GET /api/previous
// route: GET /api/layout
// route: POST /api/layout
// route: GET /api/layout/apps/{key}
// route: POST /api/layout/apps/{key}
// route: POST /api/layout/restore
// route: POST /api/windows/register
// route: POST /api/windows/close
// route: GET /api/windows/leave-summary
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
// route: GET /api/workbench/modules
// route: POST /api/wiring/confirm
// route: POST /api/wiring/revoke
// route: GET /api/wiring/follow
// route: GET /api/command-environment
// route: GET /api/shelf
// route: POST /api/shelf
// route: POST /api/surfaces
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
// ws-op: client worker
// pipe-verb: host->shell handoff
// pipe-verb: host->shell picker.open
// pipe-verb: host->shell startup.error
// pipe-verb: host->shell protocol.error
// pipe-verb: shell->host ticket.issue
// pipe-verb: shell->host tasks.status
// pipe-verb: shell->host tasks.stop
// pipe-verb: shell->host view.close
// pipe-verb: shell->host host.shutdown
// pipe-verb: shell->host EOF
// route: GET /api/rearview/summary
// route: GET /api/rearview/freeze
// route: GET /api/files/{key}
// route: POST /api/worker/retry
// route: POST /api/network/request
// route: GET /api/network/diagnostics
// route: GET /api/network/loopback
// route: POST /api/network/loopback
// route: GET /api/shiye/migration
// route: POST /api/shiye/migrate
// route: POST /api/shiye/capture/prepare
// route: POST /api/shiye/capture
// route: POST /api/shiye/typeset/status
// route: POST /api/shiye/typeset/consent
// route: POST /api/shiye/typeset/revoke
// route: POST /api/shiye/typeset
// route: GET /api/shiye/suban/agents
// route: POST /api/shiye/suban/agent-preference
// route: POST /api/shiye/suban/typeset
// route: POST /api/publish/preflight
// route: POST /api/publish/execute
// route: POST /api/publish/reconcile
// route: POST /api/publish/cancel
// route: POST /api/publish/groups/prepare
// route: POST /api/publish/groups/execute
// route: POST /api/publish/withdraw/prepare
// route: POST /api/publish/withdraw/execute
// route: GET /api/agent-access
// route: POST /api/agent-access/mode
// route: POST /api/agent-access/container
// route: POST /api/agent-access/turn-off-unused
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
        var p when p is "/api/whoami" or "/api/ticket" or "/api/session" or "/api/shutdown" or "/api/lifecycle" => 2,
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
        var p when p is "/api/whoami" or "/api/ticket" or "/api/session" or "/api/shutdown" or "/api/lifecycle" => "Auth & Control",
        var p when p == "/api/terminal/follow" => "Terminal NDJSON",
        var p when p.StartsWith("/api/terminal", StringComparison.Ordinal) => "Terminal REST",
        var p when p == "/api/wiring/follow" => "Wiring WebSocket",
        var p when p.StartsWith("/api/wiring", StringComparison.Ordinal) => "Wiring REST",
        var p when p == "/api/usage" => "Usage (D-43)",
        var p when p.StartsWith("/api/storage", StringComparison.Ordinal) => "Storage (R-26..R-28)",
        var p when p.StartsWith("/api/preferences", StringComparison.Ordinal) ||
            p is "/api/rail" or "/api/rail/groups" => "Preferences & Rail",
        var p when p.StartsWith("/api/team/", StringComparison.Ordinal) => "Team (D-104)",
        var p when p.StartsWith("/api/remote-bridge/", StringComparison.Ordinal) => "Remote Client Bridge (D-141)",
        var p when p.StartsWith("/api/remote", StringComparison.Ordinal) => "Remote Access (D-104)",
        var p when p.StartsWith("/api/daemon", StringComparison.Ordinal) ||
            p.StartsWith("/api/projects", StringComparison.Ordinal) ||
            p.StartsWith("/api/models/", StringComparison.Ordinal) => "Remote Daemon (D-141)",
        "/api/references/resolve" => "Explicit References",
        var p when p.StartsWith("/api/m3/transfer/", StringComparison.Ordinal) => "Lesson Transfer (R-63)",
        "/api/workbench/modules" => "Workbench Modules (R-90..R-93)",
        var p when p.StartsWith("/api/pack", StringComparison.Ordinal) => "Local packaging (R-22..R-24)",
        var p when p.StartsWith("/api/layout", StringComparison.Ordinal) => "Window Layout (S-11)",
        var p when p.StartsWith("/api/windows/", StringComparison.Ordinal) => "Window Presence (S-32)",
        var p when p.StartsWith("/api/views", StringComparison.Ordinal) => "System Views (S-10)",
        var p when p.StartsWith("/api/accounts", StringComparison.Ordinal) => "Remote Accounts (R-82..R-86)",
        var p when p.StartsWith("/api/network", StringComparison.Ordinal) => "App Network (R-77..R-81)",
        var p when p.StartsWith("/api/publish", StringComparison.Ordinal) => "External Publish (R-95..R-97)",
        var p when p == "/api/command-environment" || p.StartsWith("/api/shelf", StringComparison.Ordinal) || p == "/api/surfaces" ||
            p.StartsWith("/api/source", StringComparison.Ordinal) => "Desk (D-101)",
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
        sb.AppendLine($"| `#238` 匿名管道控制动词、握手与事件 | {pipeVerbs.Length} |");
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
        sb.AppendLine("> 正式档案的双向管道由 PR #255 引入。`tools/aot/pipe_parity.py` 在隔离档案中验证 JIT 与 NativeAOT 的交接、控制动词、并发选目录、拒绝路径和 EOF 退出。");
        sb.AppendLine();
        sb.AppendLine("| 方向 | 动词 | 说明 |");
        sb.AppendLine("| --- | --- | --- |");
        foreach (var entry in pipeVerbs)
        {
            var parts = entry.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var desc = entry switch
            {
                "host->shell handoff" => "端口、实例、版本和一次性票据",
                "host->shell picker.open" => "等待选择期间仍可换票，取消返回空目录",
                "host->shell startup.error" => "档案版本过新时拒绝启动并保留原内容",
                "host->shell protocol.error" => "超长帧拒绝后下一条请求仍可用",
                "shell->host ticket.issue" => "签发不同于已消费票据的新票据",
                "shell->host tasks.status" => "报告活跃任务、操作和终端",
                "shell->host tasks.stop" => "按退出原因请求停止并报告剩余数",
                "shell->host view.close" => "区分错误标识和已不存在的视图",
                "shell->host host.shutdown" => "请求宿主退出",
                "shell->host EOF" => "父管道关闭后宿主退出",
                _ => throw new InvalidOperationException($"Missing control contract for {entry}")
            };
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
        await using var app = LocalServer.Create(access, 0, health, new HostLifecycleLog(home, storage: health));
        var rail = new RailSettings(home);
        using var rearview = new RearviewLedger(home, health);
        var remoteStore = new RemoteAccessStore(home, TimeProvider.System, health);
        await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, TimeProvider.System);
        var daemonStore = new RemoteDaemonStore(home, TimeProvider.System, health);
        var daemonMem = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
        await using var remoteDaemon = new RemoteDaemonService(
            daemonStore, new RemoteHostIdentityManager(home, TimeProvider.System, daemonMem.Open), TimeProvider.System);
        using var remoteBridge = new RemoteClientBridge(home, TimeProvider.System, daemonMem.Open);
        await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
        HostRoutes.MapAll(app, access, center, terminals, settings, rail, health, cleaner, rearview, remoteStore, remoteTunnel, teams, remoteDaemon: remoteDaemon, remoteBridge: remoteBridge);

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
        Assert.Equal(12, wsOps.Length);
        var inbound = pipeVerbs.Where(v => v.StartsWith("shell->host ", StringComparison.Ordinal) && !v.EndsWith(" EOF", StringComparison.Ordinal))
            .Select(v => v["shell->host ".Length..]).Order(StringComparer.Ordinal);
        Assert.Equal(ShellPipe.InboundMethods, inbound);
        Assert.Contains("host->shell picker.open", pipeVerbs);
        Assert.Contains("host->shell handoff", pipeVerbs);
        Assert.Contains("shell->host EOF", pipeVerbs);

        var expected = RenderRoutesMarkdown(live, annotated, wsOps, pipeVerbs);
        var routesPath = Path.Combine(root, "contracts/ROUTES.md");
        if (Environment.GetEnvironmentVariable("LONGE_UPDATE_ROUTES") == "1")
            File.WriteAllText(routesPath, expected, new UTF8Encoding(false));

        Assert.True(File.Exists(routesPath), "contracts/ROUTES.md is missing.");
        var actual = File.ReadAllText(routesPath, new UTF8Encoding(false));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task S41_Command_environment_is_read_only_and_visible_only_to_the_trusted_window()
    {
        var access = new LocalAccess(home, TimeProvider.System);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();
        await using var app = LocalServer.Create(access, 0);
        DeskRoutes.Map(app, center);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
                .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("Origin", address);
            const string path = "/api/command-environment";
            using var unauthenticated = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
            var owner = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));
            using var cli = new HttpRequestMessage(HttpMethod.Get, path);
            cli.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
            cli.Headers.Add("X-Longe-Client", "lg");
            using var denied = await client.SendAsync(cli);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access.Exchange(access.Issue()!)!);
            client.DefaultRequestHeaders.Add("X-Longe-Client", "ui");
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var fields = json.RootElement;
            Assert.All(fields.EnumerateObject(), field => Assert.Contains(field.Name, new[] { "shell", "inherited", "added", "problem" }));
            Assert.Equal("/bin/bash", fields.GetProperty("shell").GetString());
            var paths = fields.GetProperty("inherited").EnumerateArray().Concat(fields.GetProperty("added").EnumerateArray())
                .Select(item => item.GetString()).ToArray();
            Assert.True(paths.Contains("/usr/bin") && paths.Contains("/bin"));
            Assert.Equal(paths.Length, paths.Distinct(StringComparer.Ordinal).Count());
            using var write = await client.PostAsync(path, new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.MethodNotAllowed, write.StatusCode);
        }
        finally { await app.StopAsync(); }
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
        await using var app = LocalServer.Create(access, 0, health, new HostLifecycleLog(home, storage: health));
        using var rearview = new RearviewLedger(home, health);
        var remoteStore = new RemoteAccessStore(home, TimeProvider.System, health);
        await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, TimeProvider.System);
        await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
        HostRoutes.MapAll(app, access, center, terminals, settings, new RailSettings(home), health, cleaner, rearview, remoteStore, remoteTunnel, teams);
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
