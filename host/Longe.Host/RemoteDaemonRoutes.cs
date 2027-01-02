using Longe.Core;

namespace Longe.Host;

/// <summary>
/// R-105..R-108 (D-138, #425). Local trusted owner management routes for the M18 remote daemon,
/// mounted strictly on LocalServer (127.0.0.1:17310).
/// In #425 only X-Longe-Client: ui is accepted; app frames, workers, agents and ordinary lg are denied with 403.
/// Independent LocalCliAdmin identity (Q6) is wired in #428 after sandbox read-deny verification.
/// </summary>
internal static class RemoteDaemonRoutes
{
    internal static void Map(WebApplication app, RemoteDaemonService daemon)
    {
        static void TrustedUi(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui")
                throw new HostError("DENIED", 403);
        }

        app.MapGet("/api/daemon", (HttpRequest request) =>
        {
            TrustedUi(request);
            return Results.Json(daemon.Status(), HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/enable", async (RemoteDaemonEnableInput input, HttpRequest request, CancellationToken ct) =>
        {
            TrustedUi(request);
            var status = await daemon.EnableAsync(input, ct);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/disable", async (RemoteDaemonDisableInput input, HttpRequest request, CancellationToken ct) =>
        {
            TrustedUi(request);
            var status = await daemon.DisableAsync(input.Confirmed, ct);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/pair", (RemoteDaemonPairInput? input, HttpRequest request) =>
        {
            TrustedUi(request);
            var ticket = daemon.CreatePairing(input);
            return Results.Json(ticket, HostJsonContext.Strict.RemoteDaemonPairTicketView);
        });

        app.MapPost("/api/daemon/pair/{id}/cancel", (string id, HttpRequest request) =>
        {
            TrustedUi(request);
            daemon.CancelPairing(id);
            return Results.Json(daemon.Status(), HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/pair/{id}/confirm", (string id, RemoteDaemonPairConfirmInput input, HttpRequest request) =>
        {
            TrustedUi(request);
            var status = daemon.ConfirmPairing(id, input.Approve);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/devices/{deviceId}/update", async (string deviceId, RemoteDaemonDeviceUpdateInput input, HttpRequest request) =>
        {
            TrustedUi(request);
            var status = await daemon.UpdateDeviceAsync(deviceId, input);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapGet("/api/daemon/devices/{deviceId}/revoke-preview", (string deviceId, HttpRequest request) =>
        {
            TrustedUi(request);
            return Results.Json(daemon.PreviewRevoke(deviceId), HostJsonContext.Strict.RemoteDaemonRevokePreviewView);
        });

        app.MapPost("/api/daemon/devices/{deviceId}/revoke", async (string deviceId, RemoteDaemonRevokeInput? input, HttpRequest request) =>
        {
            TrustedUi(request);
            var status = await daemon.RevokeDeviceAsync(deviceId, input);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/disconnect-all", async (RemoteDaemonDisconnectAllInput input, HttpRequest request) =>
        {
            TrustedUi(request);
            var status = await daemon.EmergencyDisconnectAsync(input.Confirmed);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/notices/{id}/dismiss", (string id, HttpRequest request) =>
        {
            TrustedUi(request);
            daemon.Store.DismissNotice(id);
            return Results.Json(daemon.Status(), HostJsonContext.Strict.RemoteDaemonStatusView);
        });
    }
}
