// M15 #329 item 4 standalone probe: NOT part of product code paths.
// Verifies ephemeral 127.0.0.1:0 (and [::1]:0) loopback OAuth callback lifecycle in .NET 10:
// 1. Probes System.Net.HttpListener with port :0 vs Kestrel Listen(IPAddress.Loopback, 0).
// 2. Runs a one-shot ephemeral Kestrel listener for a single OAuth callback with state verification,
//    immediate shutdown upon receipt/cancel/timeout, and prints structured JSON events on stdout.
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: probe-bind | listen --state <state> [--timeout-ms <ms>] [--ipv6]");
    return 2;
}

if (args[0] == "probe-bind")
{
    string httpListenerResult;
    try
    {
        using var hl = new HttpListener();
        hl.Prefixes.Add("http://127.0.0.1:0/callback/");
        hl.Start();
        httpListenerResult = "started";
        hl.Stop();
    }
    catch (Exception ex)
    {
        httpListenerResult = $"rejected:{ex.GetType().Name}:{ex.Message}";
    }

    var ipv4Port = await ProbeKestrelAsync(IPAddress.Loopback);
    var ipv6Port = await ProbeKestrelAsync(IPAddress.IPv6Loopback);

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        httpListenerPortZero = httpListenerResult,
        kestrelIpv4Port = ipv4Port.Port,
        kestrelIpv4Released = ipv4Port.Released,
        kestrelIpv6Port = ipv6Port.Port,
        kestrelIpv6Released = ipv6Port.Released
    }));
    return 0;
}

if (args[0] == "listen")
{
    string? expectedState = null;
    var timeoutMs = 15_000;
    var useIpv6 = false;
    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] == "--state" && i + 1 < args.Length) expectedState = args[++i];
        else if (args[i] == "--timeout-ms" && i + 1 < args.Length) timeoutMs = int.Parse(args[++i]);
        else if (args[i] == "--ipv6") useIpv6 = true;
    }
    if (string.IsNullOrEmpty(expectedState))
    {
        Console.Error.WriteLine("Missing --state");
        return 2;
    }

    var addr = useIpv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(options => options.Listen(addr, 0));

    var app = builder.Build();
    var tcs = new TaskCompletionSource<(string? Code, string? Error, string? State)>(TaskCreationOptions.RunContinuationsAsynchronously);
    var rejectedWrongState = 0;

    app.MapGet("/callback", (HttpContext ctx) =>
    {
        var state = ctx.Request.Query["state"].ToString();
        var code = ctx.Request.Query["code"].ToString();
        var error = ctx.Request.Query["error"].ToString();
        if (!string.Equals(state, expectedState, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref rejectedWrongState);
            ctx.Response.StatusCode = 400;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            return ctx.Response.WriteAsync("INVALID_STATE");
        }
        tcs.TrySetResult((string.IsNullOrEmpty(code) ? null : code, string.IsNullOrEmpty(error) ? null : error, state));
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        return ctx.Response.WriteAsync("<!doctype html><meta charset=\"utf-8\"><title>授权完成</title><p id=\"done\">授权已返回 Longe，可以关闭此标签页。</p>");
    });

    await app.StartAsync();
    var boundUri = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    var port = boundUri.Port;
    var hostLiteral = useIpv6 ? "[::1]" : "127.0.0.1";
    var redirectUri = $"http://{hostLiteral}:{port}/callback";

    Console.WriteLine(JsonSerializer.Serialize(new { eventType = "listening", port, redirectUri }));
    Console.Out.Flush();

    using var cts = new CancellationTokenSource(timeoutMs);
    using var reg = cts.Token.Register(() => tcs.TrySetCanceled(cts.Token));

    string status;
    string? receivedCode = null;
    string? receivedError = null;
    try
    {
        var res = await tcs.Task;
        receivedCode = res.Code;
        receivedError = res.Error;
        status = receivedCode != null ? "ok" : "oauth_error";
    }
    catch (TaskCanceledException)
    {
        status = "timeout";
    }
    finally
    {
        // Immediately stop and dispose listener so no socket lingers.
        await app.StopAsync();
        await app.DisposeAsync();
    }

    var released = await VerifyPortClosedAsync(addr, port);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        eventType = "closed",
        status,
        port,
        code = receivedCode,
        error = receivedError,
        rejectedWrongState,
        portReleased = released
    }));
    Console.Out.Flush();
    return 0;
}

Console.Error.WriteLine($"Unknown command: {args[0]}");
return 2;

static async Task<(int Port, bool Released)> ProbeKestrelAsync(IPAddress address)
{
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(options => options.Listen(address, 0));
    var app = builder.Build();
    app.MapGet("/ping", () => "ok");
    await app.StartAsync();
    var uri = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    var port = uri.Port;
    await app.StopAsync();
    await app.DisposeAsync();
    var released = await VerifyPortClosedAsync(address, port);
    return (port, released);
}

static async Task<bool> VerifyPortClosedAsync(IPAddress address, int port)
{
    for (var attempt = 0; attempt < 5; attempt++)
    {
        try
        {
            using var client = new TcpClient(address.AddressFamily);
            using var cts = new CancellationTokenSource(300);
            await client.ConnectAsync(address, port, cts.Token);
            // Still accepting connections -> wait briefly and retry
            await Task.Delay(50);
        }
        catch (SocketException)
        {
            return true;
        }
    }
    return false;
}
