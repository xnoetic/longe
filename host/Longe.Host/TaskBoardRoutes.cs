using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

/// <summary>Host R-99 · D-122 · #380. Trusted owner-only HTTP routes for Host-owned TaskBoard and Global Notifications.</summary>
internal static class TaskBoardRoutes
{
    internal static void Map(
        WebApplication app,
        HostTaskBoard board,
        NotificationCenter notifications,
        Func<WaitingInboxSnapshot> readInbox)
    {
        static void RequireTrustedUi(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        }

        app.MapGet("/api/taskboard", (HttpRequest request) =>
        {
            RequireTrustedUi(request);
            return Results.Json(board.SnapshotView(), HostJsonContext.Strict.TaskBoardView);
        });

        app.MapPost("/api/taskboard/op", async (TaskBoardInput input, HttpRequest request, CancellationToken token) =>
        {
            RequireTrustedUi(request);
            return Results.Json(await board.ExecuteOpAsync(input, token).ConfigureAwait(false), HostJsonContext.Strict.TaskBoardView);
        });

        app.MapPost("/api/taskboard/auth", (TaskBoardAuthInput input, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            return Results.Json(board.ConfigureAuth(input), HostJsonContext.Strict.TaskBoardView);
        });

        app.MapGet("/api/notifications/settings", (HttpRequest request) =>
        {
            RequireTrustedUi(request);
            return Results.Json(notifications.ReadSettings(), HostJsonContext.Strict.NotificationSettingsRecord);
        });

        app.MapPost("/api/notifications/settings", (NotificationSettingsPatch patch, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            if (patch == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(notifications.UpdateSettings(patch), HostJsonContext.Strict.NotificationSettingsRecord);
        });

        app.MapGet("/api/notifications/poll", (HttpRequest request) =>
        {
            RequireTrustedUi(request);
            var consume = string.Equals(request.Query["consume"].ToString(), "1", StringComparison.Ordinal);
            var inboxCount = readInbox().TotalCount;
            return Results.Json(notifications.PollForWeb(inboxCount, consume), HostJsonContext.Strict.NotificationPollView);
        });
    }
}
