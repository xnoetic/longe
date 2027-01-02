using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

/// <summary>
/// M18 (#429, D-138). Local-only client bridge routes mounted strictly on LocalServer (127.0.0.1:17310).
/// - Workbench forwarding &amp; event streaming accept ONLY X-Longe-Client: ui;
/// - Host registry management (list/pair/address/remove) accepts ui and verified LocalCliAdmin (for `longe connect/hosts`);
/// - Ordinary lg, app frames, workers and agents are strictly denied (403);
/// - Device private keys and 15-minute sessionTokens NEVER leave RemoteClientBridge.
/// </summary>
internal static class RemoteClientBridgeRoutes
{
    internal static void Map(WebApplication app, RemoteClientBridge bridge)
    {
        static void UiOnly(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui")
                throw new HostError("DENIED", 403);
        }

        static void UiOrCliAdmin(HttpRequest request)
        {
            var client = request.Headers["X-Longe-Client"].ToString();
            if (client is not ("ui" or "cli-admin"))
                throw new HostError("DENIED", 403);
        }

        app.MapGet("/api/remote-bridge/hosts", (HttpRequest req) =>
        {
            UiOrCliAdmin(req);
            return Results.Json(new KnownHostsListReply(bridge.ListHosts()), HostJsonContext.Strict.KnownHostsListReply);
        });

        app.MapPost("/api/remote-bridge/pair", async (RemoteClientPairInput input, HttpRequest req, CancellationToken ct) =>
        {
            UiOrCliAdmin(req);
            var added = await bridge.PairAsync(input, ct);
            return Results.Json(added, HostJsonContext.Strict.KnownRemoteHostStatusView);
        });

        app.MapPost("/api/remote-bridge/hosts/{hostId}/address", (string hostId, RemoteClientAddressUpdateInput input, HttpRequest req) =>
        {
            UiOrCliAdmin(req);
            var updated = bridge.UpdateHostAddress(hostId, input.Address);
            return Results.Json(updated, HostJsonContext.Strict.KnownRemoteHostStatusView);
        });

        app.MapPost("/api/remote-bridge/hosts/{hostId}/remove", (string hostId, HttpRequest req) =>
        {
            UiOrCliAdmin(req);
            if (!bridge.RemoveHost(hostId)) throw new HostError("NOT_FOUND", 404);
            return Results.Json(new OkPayload(true), HostJsonContext.Strict.OkPayload);
        });

        app.MapPost("/api/remote-bridge/hosts/{hostId}/connect", async (string hostId, HttpRequest req, CancellationToken ct) =>
        {
            UiOnly(req);
            var view = await bridge.ConnectAndFetchHostAsync(hostId, ct);
            return Results.Json(view, HostJsonContext.Strict.RemoteHostView);
        });

        app.MapGet("/api/remote-bridge/hosts/{hostId}/projects", async (string hostId, HttpRequest req, CancellationToken ct) =>
        {
            UiOnly(req);
            var projects = await bridge.ListRemoteProjectsAsync(hostId, ct);
            return Results.Json(projects, HostJsonContext.Strict.RemoteProjectsReply);
        });

        app.MapPost("/api/remote-bridge/hosts/{hostId}/query", async (string hostId, RemoteWorkbenchRequest input, HttpRequest req, CancellationToken ct) =>
        {
            UiOnly(req);
            var res = await bridge.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/query", input, ct);
            return Results.Json(res, HostJsonContext.Strict.JsonElement);
        });

        app.MapPost("/api/remote-bridge/hosts/{hostId}/command", async (string hostId, RemoteWorkbenchRequest input, HttpRequest req, CancellationToken ct) =>
        {
            UiOnly(req);
            var res = await bridge.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/command", input, ct);
            return Results.Json(res, HostJsonContext.Strict.JsonElement);
        });

        app.MapGet("/api/remote-bridge/hosts/{hostId}/pending", async (string hostId, string sessionId, HttpRequest req, CancellationToken ct) =>
        {
            UiOnly(req);
            var res = await bridge.GetRemotePendingAsync(hostId, sessionId, ct);
            return Results.Json(res, HostJsonContext.Strict.RemotePendingReply);
        });

        app.MapPost("/api/remote-bridge/hosts/{hostId}/approve", async (string hostId, RemoteApproveInput input, HttpRequest req, CancellationToken ct) =>
        {
            UiOnly(req);
            var res = await bridge.ForwardApproveAsync(hostId, input, ct);
            return Results.Json(res, HostJsonContext.Strict.RemoteApproveResultView);
        });

        app.MapPost("/api/remote-bridge/hosts/{hostId}/events", async (string hostId, RemoteEventsRequest input, HttpContext ctx, CancellationToken ct) =>
        {
            UiOnly(ctx.Request);
            await bridge.RelayEventsStreamAsync(hostId, input, ctx, ct);
        });
    }
}
