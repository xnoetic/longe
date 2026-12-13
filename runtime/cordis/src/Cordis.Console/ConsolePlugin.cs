using Cordis.Scripting;
using Cordis.Loader;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cordis.Console;

/// <summary>控制台绑定地址（端口 0 时为实际占用的端口）。</summary>
public interface IConsoleEndpoint
{
    /// <summary>面板完整 URL。</summary>
    string Url { get; }
}

/// <summary>独立控制台监听和浏览器信任配置。</summary>
public sealed class ConsolePluginConfig
{
    /// <summary>默认仅本机回环。</summary>
    public string Host { get; set; } = "127.0.0.1";
    /// <summary>默认固定为 8385；显式指定 0 时挑选空闲端口。</summary>
    public int Port { get; set; } = 8385;
    /// <summary>自身组合 row，供修改前提示。</summary>
    public string RowId { get; set; } = "console";
    /// <summary>非回环可信 authority；默认只允许回环 Host 调 API。</summary>
    public List<string> TrustedHosts { get; set; } = [];
}

/// <summary>Cordis-only Kestrel 适配器：同一 ConsoleApi、同一共享平台客户端，无 Longe 引用。</summary>
public sealed class ConsolePlugin(ConsolePluginConfig config) : ICompositionManagementEndpoint
{
    /// <inheritdoc />
    public IReadOnlyList<Type> Inject => [typeof(ConsoleManagement)];

    /// <inheritdoc />
    public async ValueTask ApplyAsync(Context context)
    {
        foreach (var host in config.TrustedHosts) ConsoleRequestTrust.AssertTrustedAuthority(host);
        var trustedHosts = config.TrustedHosts.ToArray();
        var log = new ConsoleLog();
        context.Provide<IConsoleLog>(log);
        // 动态包 registry：编译产物挂为当前 context 的子插件，随本插件 scope 一起回收；
        // typed lifecycleAlarm 让独立生产者故障携带权威 correlation 进入监督面。
        var packages = new DynamicPackageRegistry(
            (_, compiled) => new ValueTask<PluginHandle>(context.Plugin(compiled.CreatePlugin())),
            subscribeStatus: listener => context.On(FiberLifecycleEvents.Status, listener),
            lifecycleAlarm: (failure, source, correlation) =>
                context.Events.EmitContained(LifecycleEvents.Error, failure, source, correlation));
        context.Effect(packages.DisposeAsync);
        context.Provide(packages);
        // 进程级诊断 ledger（#194）：facts 聚合一次，每个 /api/cordis/events 连接
        // 从同一份有界历史 snapshot-then-stream，刷新页面不丢已发生的事实。
        var ledger = new ConsoleLedger();
        context.Effect(ledger.Dispose);
        context.Provide(ledger);
        var incidentActivation = ConsoleLedgerMount.Mount(context, ledger, log, packages);
        context.Effect(incidentActivation.DisposeAsync);
        var api = new ConsoleApi(context.Require<ConsoleManagement>(), packages, log, context, config.RowId, "cordis-console", ledger, incidentActivation);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseKestrel().UseUrls($"http://{config.Host}:{config.Port}");
        var app = builder.Build();
        app.Run(async http =>
        {
            if (http.Request.Path.StartsWithSegments("/api") && !ConsoleRequestTrust.IsTrusted(http, trustedHosts))
            { http.Response.StatusCode = 403; return; }
            if (http.Request.Path.StartsWithSegments(ConsoleHttp.Prefix))
                await ConsoleHttp.HandleAsync(http, api, context.Scope.Cancellation).ConfigureAwait(false);
            else if (http.Request.Path.Value is "/" or "/cordis")
                await ConsoleClientAssets.ServeAsync(http, "index.html").ConfigureAwait(false);
            else if (http.Request.Path.StartsWithSegments("/cordis-assets", out var remaining))
                await ConsoleClientAssets.ServeAsync(http, remaining.Value!.TrimStart('/')).ConfigureAwait(false);
            else http.Response.StatusCode = 404;
        });
        await app.StartAsync().ConfigureAwait(false);
        context.Effect(async () => { await app.StopAsync().ConfigureAwait(false); await app.DisposeAsync().ConfigureAwait(false); });
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        context.Provide<IConsoleEndpoint>(new ConsoleEndpoint(address));
        log.Write("console", $"listening on {address}");
    }
    private sealed record ConsoleEndpoint(string Url) : IConsoleEndpoint;
}
