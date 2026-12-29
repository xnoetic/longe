using System.Net;
using System.Security.Cryptography;
using System.Text;
using Longe.Core;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Longe.Host;

/// <summary>R-83, RFC 8252. Ephemeral Kestrel loopback OAuth callback listener using
/// <c>Listen(IPAddress.Loopback, 0)</c> / <c>Listen(IPAddress.IPv6Loopback, 0)</c> (per #329 empirical
/// verification: <c>HttpListener</c> rejects <c>:0</c> on .NET 10). Atomically obtains the OS-assigned
/// random port via <see cref="IServerAddressesFeature"/>, validates <c>state</c> in constant time,
/// and releases the listening socket immediately upon first valid callback, cancel, or timeout.</summary>
internal sealed class KestrelOAuthLoopbackListener : IOAuthLoopbackListener
{
    public async Task<IOAuthLoopbackSession> StartAsync(
        string expectedState,
        bool preferIpv6 = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(expectedState))
            throw new HostError("BAD_INPUT", 400);

        var expectedStateBytes = Encoding.UTF8.GetBytes(expectedState);
        var callbackTcs = new TaskCompletionSource<OAuthCallbackResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = "Local"
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 16 * 1024;
            options.Listen(preferIpv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0);
        });

        var app = builder.Build();
        var boundPort = 0;

        app.Use(async (context, next) =>
        {
            var res = context.Response;
            res.Headers.CacheControl = "no-store";
            res.Headers["Pragma"] = "no-cache";
            res.Headers["Referrer-Policy"] = "no-referrer";
            res.Headers["X-Content-Type-Options"] = "nosniff";
            res.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
            res.Headers["Content-Security-Policy"] =
                "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; form-action 'none'; base-uri 'none'";

            if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
            {
                res.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var expectedHost = preferIpv6 ? $"[::1]:{boundPort}" : $"127.0.0.1:{boundPort}";
            if (!string.Equals(context.Request.Host.Value, expectedHost, StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next(context).ConfigureAwait(false);
        });

        app.MapGet("/callback", (HttpContext context) =>
        {
            var query = context.Request.Query;
            var state = query["state"].ToString();
            if (string.IsNullOrEmpty(state))
                return HtmlResult(400, "登录验证失败", "缺少状态参数，请返回 Longe 重新发起登录。");

            var stateBytes = Encoding.UTF8.GetBytes(state);
            if (stateBytes.Length != expectedStateBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(stateBytes, expectedStateBytes))
            {
                return HtmlResult(400, "登录验证失败", "状态校验不匹配，本次回调已被拒绝。请返回 Longe 重新发起登录。");
            }

            var error = query["error"].ToString();
            if (!string.IsNullOrEmpty(error))
            {
                var desc = query["error_description"].ToString();
                callbackTcs.TrySetResult(new OAuthCallbackResult(
                    Succeeded: false, Code: null, Error: error,
                    ErrorDescription: string.IsNullOrEmpty(desc) ? null : desc));
                return HtmlResult(200, "未完成授权", "授权已取消或被拒绝。现在可以关闭此浏览器标签页并返回 Longe。");
            }

            var code = query["code"].ToString();
            if (string.IsNullOrEmpty(code))
                return HtmlResult(400, "登录回调不完整", "缺少授权码，请返回 Longe 重新发起登录。");

            callbackTcs.TrySetResult(new OAuthCallbackResult(
                Succeeded: true, Code: code, Error: null, ErrorDescription: null));
            return HtmlResult(200, "已完成授权", "Longe 已收到授权结果，现在可以关闭此标签页并返回应用。");
        });

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
            var server = app.Services.GetRequiredService<IServer>();
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
            if (addresses == null || addresses.Count == 0)
                throw new HostError("ACCOUNT_LOGIN_FAILED", 502);

            var first = addresses.First();
            if (!Uri.TryCreate(first, UriKind.Absolute, out var boundUri) || boundUri.Port <= 0)
                throw new HostError("ACCOUNT_LOGIN_FAILED", 502);

            boundPort = boundUri.Port;
            var redirectUri = preferIpv6
                ? $"http://[::1]:{boundPort}/callback"
                : $"http://127.0.0.1:{boundPort}/callback";
            return new Session(app, redirectUri, boundPort, callbackTcs);
        }
        catch
        {
            try { await app.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { }
            try { await app.DisposeAsync().ConfigureAwait(false); }
            catch { }
            throw;
        }
    }

    private static IResult HtmlResult(int statusCode, string title, string detail)
    {
        var html = $$"""
            <!doctype html>
            <html lang="zh-CN">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width,initial-scale=1">
              <title>{{title}} · Longe</title>
              <style>
                body{font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif;background:#faf9f6;color:#1d1d1b;display:flex;align-items:center;justify-content:center;min-height:100vh;margin:0;padding:24px}
                main{max-width:420px;background:#fff;border:1px solid #e6e3dc;border-radius:12px;padding:28px 32px;box-shadow:0 4px 20px rgba(0,0,0,.04)}
                h1{font-size:18px;font-weight:600;margin:0 0 10px}
                p{font-size:14px;line-height:1.6;color:#55524b;margin:0}
              </style>
            </head>
            <body><main><h1>{{title}}</h1><p>{{detail}}</p></main></body>
            </html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, statusCode);
    }

    private sealed class Session(
        WebApplication app,
        string redirectUri,
        int port,
        TaskCompletionSource<OAuthCallbackResult> callbackTcs) : IOAuthLoopbackSession
    {
        private int disposed;

        public string RedirectUri { get; } = redirectUri;
        public int Port { get; } = port;

        public async Task<OAuthCallbackResult> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                return await callbackTcs.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return new OAuthCallbackResult(false, null, "timeout", null, TimedOut: true);
            }
            catch (OperationCanceledException)
            {
                return new OAuthCallbackResult(false, null, "cancelled", null, Cancelled: true);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await app.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch { }
            try
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
            catch { }
        }
    }
}
