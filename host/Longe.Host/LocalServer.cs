using System.Net;
using System.Text.Json;
using Longe.Core;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Longe.Host;

internal static class LocalServer
{
    internal sealed record Exchange(string? Ticket);
    internal sealed record ShutdownRequest(string? Reason = null);

    internal static IResult Error(string code, int status, object? detail = null) =>
        detail == null ? Results.Json(new { code }, statusCode: status) : Results.Json(new { code, detail }, statusCode: status);

    internal static WebApplication Create(LocalAccess access,int port,StorageHealth? storage=null,HostLifecycleLog? lifecycle=null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Local"
        });
        // This local process has exactly one endpoint. It must not obey inherited URL, proxy or
        // Kestrel configuration from a parent project, nor log credentials or user content.
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 1024 * 1024;
            options.Listen(IPAddress.Loopback, port);
        });
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNameCaseInsensitive = false;
            options.SerializerOptions.RespectRequiredConstructorParameters = true;
            options.SerializerOptions.AllowDuplicateProperties = false;
            options.SerializerOptions.NumberHandling = DevelopmentProfile.Json.NumberHandling;
            options.SerializerOptions.UnmappedMemberHandling = DevelopmentProfile.Json.UnmappedMemberHandling;
        });
        var app = builder.Build();

        app.UseWebSockets();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var response = context.Response;
            response.Headers.CacheControl = "no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
            response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            response.Headers["Content-Security-Policy"] =
                "default-src 'none'; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; " +
                "img-src 'self' data:; connect-src 'self' ws://127.0.0.1:" + context.Connection.LocalPort + "; frame-src 'self'; worker-src 'none'; " +
                "frame-ancestors 'none'; object-src 'none'; form-action 'none'; base-uri 'none'";
            var endpoint = "127.0.0.1:" + context.Connection.LocalPort;
            var origin = request.Headers.Origin.ToString();
            if (request.Host.Value != endpoint || context.Connection.RemoteIpAddress is not { } remote ||
                !IPAddress.IsLoopback(remote) || (origin.Length > 0 && origin != "http://" + endpoint))
            {
                await Error("INVALID_TARGET", 403).ExecuteAsync(context);
                return;
            }
            if (request.Path.StartsWithSegments("/api") && !WiringRoutes.Opening(context,"http://" + endpoint))
            {
                var path = request.Path.Value!.TrimEnd('/').ToLowerInvariant();
                var isUi = request.Headers["X-Longe-Client"] == "ui";
                var isPost = HttpMethods.IsPost(request.Method);
                var invalidOrigin = isPost && isUi && origin != "http://" + endpoint;
                var invalidBody = isPost && !request.HasJsonContentType();
                if (invalidOrigin || invalidBody || (path == "/api/session" ?
                    !isUi || !isPost : !access.Authorize(request)))
                {
                    await Error("UNAUTHORIZED", 401).ExecuteAsync(context);
                    return;
                }
            }
            try
            {
                await next(context);
            }
            catch (Longe.Agent.DeskError failure) when (!response.HasStarted)
            {
                await Error(failure.Code, failure.Code=="DENIED" ? 403 : 409).ExecuteAsync(context);
            }
            catch (HostError failure) when (!response.HasStarted)
            {
                await Error(failure.Code, failure.HttpStatus, failure.Detail).ExecuteAsync(context);
            }
            catch (Exception ex) when (!response.HasStarted &&
                ex is BadHttpRequestException or JsonException or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                var badInput = ex is BadHttpRequestException or JsonException;
                // R-26. The last place that can notice a full disk. Whether the write landed is unknown here,
                // so the reply stays unconfirmed and the page looks it up.
                storage?.Report(ex,"settings");
                await Error(badInput ? "BAD_INPUT" : "UNAVAILABLE", badInput ? 400 : 503).ExecuteAsync(context);
            }
        });

        foreach (var phase in new[] { "live", "startup", "ready" })
        {
            app.MapGet("/health/" + phase, (HttpRequest request) => Results.Json(new
            {
                ok = true,
                environment = "development",
                instance = access.Instance,
                version = typeof(LocalServer).Assembly.GetName().Version?.ToString(3),
                revision = Environment.GetEnvironmentVariable("LONGE_REVISION") ?? "unversioned",
                proof = phase == "live" ? access.Proof(request.Headers["X-Longe-Challenge"].ToString()) : null
            }));
        }
        app.MapGet("/api/whoami", (HttpRequest request) => Results.Json(new
        {
            subject = "local-owner", environment = "development", instance = access.Instance,
            client = access.Authorize(request, ownerOnly: true) ? "lg" : "ui"
        }));
        app.MapPost("/api/ticket", (HttpRequest request) =>
        {
            if (!access.Authorize(request, ownerOnly: true)) return Error("UNAUTHORIZED", 403);
            var ticket = access.Issue();
            return ticket == null ? Error("UNAVAILABLE", 429) : Results.Json(new { ticket });
        });
        app.MapPost("/api/session", (Exchange input) =>
        {
            var session = access.Exchange(input.Ticket);
            return session == null ? Error("UNAUTHORIZED", 401) : Results.Json(new { session });
        });
        app.MapPost("/api/shutdown", (ShutdownRequest? input, HttpContext context) =>
        {
            if (!access.Authorize(context.Request, ownerOnly: true)) return Error("UNAUTHORIZED", 403);
            var reason = input?.Reason is null
                ? HostLifecycleLog.ReasonApi
                : HostLifecycleLog.NormalizeQuitReason(input.Reason);
            lifecycle?.RecordQuitRequested(reason);
            context.Response.OnCompleted(() =>
            {
                app.Lifetime.StopApplication();
                return Task.CompletedTask;
            });
            return Results.Json(new { ok = true });
        });
        if (lifecycle != null)
        {
            app.MapGet("/api/lifecycle", (int? limit) =>
            {
                if (limit is <= 0 or > HostLifecycleLog.MaxTailLimit) throw new HostError("BAD_INPUT", 400);
                return Results.Json(lifecycle.ReadRecent(limit ?? HostLifecycleLog.DefaultTailLimit));
            });
        }

        // Explicit allowlist. Never serve the profile, file paths, package directory or raw app scripts.
        // The browser preserves the one-use fragment while following this same-origin redirect.
        app.MapGet("/", () => Results.Redirect("/apps"));
        var webRoot = Path.Combine(AppContext.BaseDirectory, "web");
        foreach (var (route, file, mime) in new[]
        {

            ("/apps", "index.html", "text/html; charset=utf-8"),
            ("/authority.js", "authority.js", "text/javascript; charset=utf-8"),
            ("/authority.css", "authority.css", "text/css; charset=utf-8"),
            ("/controls.js", "controls.js", "text/javascript; charset=utf-8"),
            ("/models.js", "models.js", "text/javascript; charset=utf-8"),
            ("/controls.css", "controls.css", "text/css; charset=utf-8"),
            ("/models.css", "models.css", "text/css; charset=utf-8"),
            ("/usage.js", "usage.js", "text/javascript; charset=utf-8"),
            ("/usage.css", "usage.css", "text/css; charset=utf-8"),
            ("/files.js", "files.js", "text/javascript; charset=utf-8"),
            ("/files.css", "files.css", "text/css; charset=utf-8"),
            ("/highlight.js", "highlight.js", "text/javascript; charset=utf-8"),
            ("/help.js", "help.js", "text/javascript; charset=utf-8"),
            ("/help.css", "help.css", "text/css; charset=utf-8"),
            ("/help-cover.css", "help-cover.css", "text/css; charset=utf-8"),
            ("/help-detail/index.js", "help-detail/index.js", "text/javascript; charset=utf-8"),
            ("/help-cover.js", "help-cover.js", "text/javascript; charset=utf-8"),
            ("/brand/seal.svg", "brand/seal.svg", "image/svg+xml"),
            ("/brand/pendant.svg", "brand/pendant.svg", "image/svg+xml"),
            ("/brand/wordmark-display.svg", "brand/wordmark-display.svg", "image/svg+xml"),
            ("/brand/day-far.svg", "brand/day-far.svg", "image/svg+xml"),
            ("/brand/day-mid.svg", "brand/day-mid.svg", "image/svg+xml"),
            ("/brand/day-near.svg", "brand/day-near.svg", "image/svg+xml"),
            ("/brand/day-clouds.svg", "brand/day-clouds.svg", "image/svg+xml"),
            ("/brand/day-orb.svg", "brand/day-orb.svg", "image/svg+xml"),
            ("/mark.svg", "mark.svg", "image/svg+xml"),
            ("/connection.js", "connection.js", "text/javascript; charset=utf-8"),
            ("/wiring.js", "wiring.js", "text/javascript; charset=utf-8"),
            ("/wirings.js", "wirings.js", "text/javascript; charset=utf-8"),
            ("/appworker.js", "appworker.js", "text/javascript; charset=utf-8"),
            ("/detached.js", "detached.js", "text/javascript; charset=utf-8"),
            ("/storage.js", "storage.js", "text/javascript; charset=utf-8"),
            ("/shell.js", "shell.js", "text/javascript; charset=utf-8"),
            ("/settings.js", "settings.js", "text/javascript; charset=utf-8"),
            ("/settings.css", "settings.css", "text/css; charset=utf-8"),
            ("/workspace.js", "workspace.js", "text/javascript; charset=utf-8"),
            ("/season.js", "season.js", "text/javascript; charset=utf-8"),
            ("/deskband.js", "deskband.js", "text/javascript; charset=utf-8"),
            ("/deskband.css", "deskband.css", "text/css; charset=utf-8"),
            ("/deskart.js", "deskart.js", "text/javascript; charset=utf-8"),
            ("/landscape.js", "landscape.js", "text/javascript; charset=utf-8"),
            ("/navigation.js", "navigation.js", "text/javascript; charset=utf-8"),
            ("/projects.js", "projects.js", "text/javascript; charset=utf-8"),
            ("/shell.css", "shell.css", "text/css; charset=utf-8"),
            ("/terminal.js", "terminal.js", "text/javascript; charset=utf-8"),
            ("/terminal.css", "terminal.css", "text/css; charset=utf-8"),
            ("/rightpanel.js", "rightpanel.js", "text/javascript; charset=utf-8"),
            ("/rightpanel.css", "rightpanel.css", "text/css; charset=utf-8"),
            ("/vendor/xterm/xterm.mjs", "vendor/xterm/xterm.mjs", "text/javascript; charset=utf-8"),
            ("/vendor/xterm/xterm.css", "vendor/xterm/xterm.css", "text/css; charset=utf-8"),
            ("/vendor/xterm/addon-fit.mjs", "vendor/xterm/addon-fit.mjs", "text/javascript; charset=utf-8"),
            ("/errors.json", "errors.json", "application/json; charset=utf-8")
        })
        {
            var path = Path.Combine(webRoot, file);
            if (!File.Exists(path)) throw new IOException("Incomplete local host.");
            app.MapGet(route, () => Results.File(path, mime));
        }
        return app;
    }

    internal static async Task RunAsync(WebApplication app, LocalAccess access, LocalEndpoint endpoint,
        HostLifecycleSignals? lifecycleSignals = null, Action? onStarted = null)
    {
        await app.StartAsync();
        lifecycleSignals?.BindApplication(app.Lifetime);
        onStarted?.Invoke();
        try
        {
            var bound = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            var uri = new Uri(bound);
            if (uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.Port < 1024)
                throw new InvalidOperationException("Unexpected listener.");
            endpoint.Announce(uri.Port, access.Instance);
            await app.WaitForShutdownAsync();
        }
        finally
        {
            await app.StopAsync();
        }
    }
}

// The file that tells the launcher and lg where this Longe answers. It is taken back last, after the workers
// have stopped (R-38): whoever sees it gone can start Longe again at once.
internal sealed class LocalEndpoint(string home) : IDisposable
{
    internal void Announce(int port, string instance) =>
        DevelopmentProfile.Store(home, DevelopmentProfile.Endpoint, new { port, instance });

    public void Dispose() => File.Delete(Path.Combine(home, DevelopmentProfile.Endpoint));
}
