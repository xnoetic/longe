using Longe.Core;
using Microsoft.AspNetCore.Http.Features;

namespace Longe.Host;

/// <summary>R-77..R-81. HTTP endpoints for application proxied network requests, developer-mode loopback
/// allowlist management, and sanitized network diagnostics.</summary>
internal static class AppNetworkRoutes
{
    private const long EnvelopeLimitBytes = 2 * 1024 * 1024;

    internal static void Map(WebApplication app, ApplicationCenter center)
    {
        // R-79..R-81. Proxied outbound request from an open application page via the trusted shell.
        // Envelope limit is 2 MiB so a 1 MiB UTF-8 JSON-escaped body reaches AppNetworkPolicy's exact 1 MiB cap.
        app.MapPost("/api/network/request", async (HttpContext context, CancellationToken token) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = EnvelopeLimitBytes;
            }
            AppNetworkRequest? input;
            try
            {
                input = await context.Request.ReadFromJsonAsync(HostJsonContext.Strict.AppNetworkRequest, token)
                    .ConfigureAwait(false);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                throw new HostError("NETWORK_REQUEST_TOO_LARGE", 413);
            }
            if (input == null) throw new HostError("BAD_INPUT", 400);
            var response = await center.ProxyNetworkRequestAsync(input, token).ConfigureAwait(false);
            return Results.Json(response, HostJsonContext.Strict.AppNetworkResponse);
        });

        // R-6. Read-only sanitized recent network diagnostics for `lg why request` and diagnostics UI.
        app.MapGet("/api/network/diagnostics", () =>
            Results.Json(center.NetworkDiagnostics(), HostJsonContext.Strict.NetworkDiagnosticsView));

        // R-77. Developer-mode per-origin loopback allowlist. Reading is safe; changing is UI-only.
        app.MapGet("/api/network/loopback", () =>
            Results.Json(center.LoopbackOriginsState(), HostJsonContext.Strict.LoopbackAllowlistView));

        app.MapPost("/api/network/loopback", async (LoopbackAllowlistChange input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.SetLoopbackOriginAsync(input).ConfigureAwait(false),
                HostJsonContext.Strict.LoopbackAllowlistView);
        });
    }
}
