using Longe.Core;

namespace Longe.Host;

// D-138, Calendar R-8, S-10, A-12.
// Host-trusted HTTP routes for bundled Calendar's Vibe Coding traces tab:
// - GET  /api/calendar/vibe/status : probes local `gh` CLI status (zero secrets).
// - POST /api/calendar/vibe/query  : queries & filters GitHub daily traces via local `gh` CLI.
// - POST /api/calendar/vibe/open   : opens a strictly validated https://github.com/... link in the OS browser.
internal static class CalendarVibeRoutes
{
    internal static void Map(WebApplication app, CalendarVibeService service)
    {
        static void Trusted(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        }

        app.MapGet("/api/calendar/vibe/status", async (HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            return Results.Json(await service.GetStatusAsync(token).ConfigureAwait(false),
                HostJsonContext.Strict.CalendarVibeStatusView);
        });

        app.MapPost("/api/calendar/vibe/query", async (CalendarVibeQueryInput? input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input is null || string.IsNullOrWhiteSpace(input.Date))
                throw new HostError("BAD_INPUT", 400);
            var result = await service.QueryAsync(input, token).ConfigureAwait(false);
            return Results.Json(result, HostJsonContext.Strict.CalendarVibeQueryResult);
        });

        app.MapPost("/api/calendar/vibe/open", async (CalendarVibeOpenInput? input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input is null || string.IsNullOrWhiteSpace(input.Url))
                throw new HostError("BAD_INPUT", 400);
            var result = await service.OpenGithubUrlAsync(input.Url, token).ConfigureAwait(false);
            return Results.Json(result, HostJsonContext.Strict.CalendarVibeOpenResult);
        });
    }
}
