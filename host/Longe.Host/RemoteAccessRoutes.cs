using Longe.Core;

namespace Longe.Host;

internal sealed record RemoteEnabledInput(bool Enabled, bool Confirmed, string? RelayUrl = null);
internal sealed record RemotePairInput(string? RelayUrl = null);
internal sealed record RemoteConfirmCardInput(string TargetVersion, string PayloadHash);

/// <summary>
/// R-51..R-54 (D-104, #247). Local owner trusted routes for personal desktop remote access.
/// Every mutating endpoint requires X-Longe-Client: ui behind LocalServer's loopback/origin/bearer gate;
/// lg and RemoteTunnel callers are always rejected with 403.
/// </summary>
internal static class RemoteAccessRoutes
{
    internal static void Map(WebApplication app, RemoteAccessStore store, RemoteTunnelService tunnel)
    {
        static void TrustedUi(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui")
                throw new HostError("DENIED", 403);
        }

        object BuildStatus()
        {
            var state = store.Read();
            return new
            {
                enabled = state.Enabled,
                relayUrl = state.RelayUrl,
                banner = RemoteAccessPolicy.RestrictedBanner,
                accessMode = "ask",
                emergencyGeneration = state.EmergencyGeneration,
                devices = state.Devices,
                activeSessions = tunnel.ActiveSessions()
            };
        }

        app.MapGet("/api/remote", (HttpRequest request) =>
        {
            TrustedUi(request);
            return Results.Json(BuildStatus());
        });

        app.MapPost("/api/remote/enabled", async (RemoteEnabledInput input, HttpRequest request) =>
        {
            TrustedUi(request);
            if (!input.Confirmed) throw new HostError("DENIED", 403);
            if (!input.Enabled)
            {
                await tunnel.EmergencyDisconnectAsync();
                return Results.Json(BuildStatus());
            }
            if (!string.IsNullOrWhiteSpace(input.RelayUrl) &&
                (!Uri.TryCreate(input.RelayUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "wss")))
                throw new HostError("BAD_INPUT", 400);
            store.SetEnabled(true, string.IsNullOrWhiteSpace(input.RelayUrl) ? null : input.RelayUrl.Trim());
            return Results.Json(BuildStatus());
        });

        app.MapPost("/api/remote/pair", (RemotePairInput? input, HttpRequest request) =>
        {
            TrustedUi(request);
            var ticket = tunnel.CreatePairing(input?.RelayUrl);
            return Results.Json(new
            {
                ticket,
                banner = RemoteAccessPolicy.RestrictedBanner
            });
        });

        app.MapPost("/api/remote/devices/{deviceId}/revoke", async (string deviceId, HttpRequest request) =>
        {
            TrustedUi(request);
            await tunnel.RevokeDeviceAsync(deviceId);
            return Results.Json(BuildStatus());
        });

        app.MapPost("/api/remote/emergency-disconnect", async (HttpRequest request) =>
        {
            TrustedUi(request);
            await tunnel.EmergencyDisconnectAsync();
            return Results.Json(BuildStatus());
        });

        app.MapPost("/api/remote/cards/{cardId}/confirm", (string cardId, RemoteConfirmCardInput input, HttpRequest request) =>
        {
            TrustedUi(request);
            var card = store.ConfirmCard(cardId, input.TargetVersion, input.PayloadHash)
                ?? throw new HostError("INVALID_CARD", 409);
            return Results.Json(new { card, banner = RemoteAccessPolicy.RestrictedBanner });
        });
    }
}
