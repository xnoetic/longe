using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.TestSupport;

/// <summary>
/// port-0 直绑的 Kestrel 测试宿主（#1081）：内核分配端口并启动，从
/// <see cref="IServerAddressesFeature"/> 读出实际 origin，再挂端点。取代「bind 0 → 关闭
/// listener → 让 Kestrel 再绑同一端口」的预留端口写法——那个窗口里任何进程（含同程序集
/// 并行测试）都能抢走端口。适用于端点实现需要在构造期就知道自身 origin 的场景：端点经一个
/// 启动后才装配的子管线分发，启动前到达的请求以异常失败而不是落到错误实现。
/// 按项目以 <c>&lt;UseEphemeralKestrel&gt;true&lt;/UseEphemeralKestrel&gt;</c> opt-in。
/// </summary>
internal sealed class EphemeralKestrel : IAsyncDisposable
{
    private RequestDelegate? _pipeline;

    private EphemeralKestrel(WebApplication app) => App = app;

    /// <summary>底层宿主；可用于 <c>StopAsync</c> 或读取服务。</summary>
    public WebApplication App { get; }

    /// <summary>实际监听的 origin（形如 <c>http://127.0.0.1:54321</c>，无尾斜杠）。</summary>
    public string Origin { get; private set; } = "";

    /// <summary>
    /// 在 127.0.0.1:0 上启动宿主。<paramref name="configure"/> 在启动前运行，用于注册
    /// 需要先于端点的中间件。
    /// </summary>
    public static async Task<EphemeralKestrel> StartAsync(Action<WebApplication>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        var host = new EphemeralKestrel(builder.Build());
        configure?.Invoke(host.App);
        host.App.Run(context => Volatile.Read(ref host._pipeline) is { } pipeline
            ? pipeline(context)
            : throw new InvalidOperationException("endpoints are not mounted yet"));
        await host.App.StartAsync().ConfigureAwait(false);
        host.Origin = host.App.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');
        return host;
    }

    /// <summary>装配（或替换）端点子管线；<paramref name="map"/> 与 <c>app.MapXxx</c> 用法一致。</summary>
    public void Mount(Action<IEndpointRouteBuilder> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var inner = new ApplicationBuilder(App.Services);
        inner.UseRouting();
        inner.UseEndpoints(map);
        Volatile.Write(ref _pipeline, inner.Build());
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => App.DisposeAsync();
}
