using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.Host;

internal sealed record LocalProjectAddInput(string Path);
internal sealed record LocalProjectAddReply(string WorkspaceId, string Name, string Path);
internal sealed record LocalProjectRemoveInput(string IdOrPath);
internal sealed record LocalModelKeySetInput(string Route, string Key);
internal sealed record LocalModelKeyClearInput(string Route);

/// <summary>
/// R-105..R-108 (D-141, #425, #428). Local trusted owner &amp; LocalCliAdmin management routes for the M18 remote daemon,
/// projects, and model API keys, mounted strictly on LocalServer (127.0.0.1:17310).
/// Accepts ONLY X-Longe-Client: ui or verified X-Longe-Client: cli-admin (independent cli-admin.key, gated on sandbox
/// read-deny verification). App frames, workers, agents and ordinary lg are denied with 403.
/// </summary>
internal static class RemoteDaemonRoutes
{
    private static readonly string[] ForbiddenProjectRoots =
    [
        "/", "/etc", "/private/etc", "/usr", "/bin", "/sbin", "/lib", "/lib64",
        "/var", "/private/var", "/System", "/Library", "/root", "/proc", "/sys", "/dev",
        "/home", "/Users"
    ];

    internal static void Map(
        WebApplication app,
        RemoteDaemonService daemon,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk = null,
        string? profileHome = null)
    {
        static void TrustedUiOrCliAdmin(HttpRequest request)
        {
            var client = request.Headers["X-Longe-Client"].ToString();
            if (client is not ("ui" or "cli-admin"))
                throw new HostError("DENIED", 403);
        }

        app.MapGet("/api/daemon", (HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            return Results.Json(daemon.Status(), HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/enable", async (RemoteDaemonEnableInput input, HttpRequest request, CancellationToken ct) =>
        {
            TrustedUiOrCliAdmin(request);
            var status = await daemon.EnableAsync(input, ct);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/disable", async (RemoteDaemonDisableInput input, HttpRequest request, CancellationToken ct) =>
        {
            TrustedUiOrCliAdmin(request);
            var status = await daemon.DisableAsync(input.Confirmed, ct);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/pair", (RemoteDaemonPairInput? input, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            var ticket = daemon.CreatePairing(input);
            return Results.Json(ticket, HostJsonContext.Strict.RemoteDaemonPairTicketView);
        });

        app.MapPost("/api/daemon/pair/{id}/cancel", (string id, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            daemon.CancelPairing(id);
            return Results.Json(daemon.Status(), HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/pair/{id}/confirm", (string id, RemoteDaemonPairConfirmInput input, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            var status = daemon.ConfirmPairing(id, input.Approve);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/devices/{deviceId}/update", async (string deviceId, RemoteDaemonDeviceUpdateInput input, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            var status = await daemon.UpdateDeviceAsync(deviceId, input);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapGet("/api/daemon/devices/{deviceId}/revoke-preview", (string deviceId, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            return Results.Json(daemon.PreviewRevoke(deviceId), HostJsonContext.Strict.RemoteDaemonRevokePreviewView);
        });

        app.MapPost("/api/daemon/devices/{deviceId}/revoke", async (string deviceId, RemoteDaemonRevokeInput? input, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            var status = await daemon.RevokeDeviceAsync(deviceId, input);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        app.MapPost("/api/daemon/disconnect-all", async (RemoteDaemonDisconnectAllInput input, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            var status = await daemon.EmergencyDisconnectAsync(input.Confirmed);
            return Results.Json(status, HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        // Commands that were already running when their device was revoked keep running until the owner stops them.
        app.MapGet("/api/daemon/preserved-commands", (HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            return Results.Json(daemon.PreservedCommands(), HostJsonContext.Strict.RemotePreservedCommandsView);
        });

        app.MapPost("/api/daemon/preserved-commands/{id}/stop", async (string id, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            return Results.Json(await daemon.StopPreservedCommandAsync(id), HostJsonContext.Strict.RemotePreservedCommandsView);
        });

        app.MapPost("/api/daemon/notices/{id}/dismiss", (string id, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            daemon.Store.DismissNotice(id);
            return Results.Json(daemon.Status(), HostJsonContext.Strict.RemoteDaemonStatusView);
        });

        // M18 (#428, Spec 7.2): Closed project & model-key management routes for ui + cli-admin only.
        app.MapGet("/api/projects", (HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            if (borrowDesk is null) return Results.Json(new RemoteProjectsReply([]), HostJsonContext.Strict.RemoteProjectsReply);
            var (desk, lease) = borrowDesk();
            using (lease)
            {
                if (desk is null) throw new HostError("UNAVAILABLE", 503);
                return Results.Json(new RemoteProjectsReply(desk.ListAuthorizedProjects(null)),
                    HostJsonContext.Strict.RemoteProjectsReply);
            }
        });

        app.MapPost("/api/projects", (LocalProjectAddInput input, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            if (input is null || string.IsNullOrWhiteSpace(input.Path))
                throw new HostError("BAD_INPUT", 400);
            var validated = ValidateAuthorizedProjectPath(input.Path, profileHome);
            if (borrowDesk is null) throw new HostError("UNAVAILABLE", 503);
            var (desk, lease) = borrowDesk();
            using (lease)
            {
                if (desk is null) throw new HostError("UNAVAILABLE", 503);
                var wsId = desk.AuthorizeProjectFolder(validated);
                return Results.Json(
                    new LocalProjectAddReply(wsId, Path.GetFileName(validated), validated),
                    HostJsonContext.Strict.LocalProjectAddReply);
            }
        });

        app.MapPost("/api/projects/remove", (LocalProjectRemoveInput input, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            if (input is null || string.IsNullOrWhiteSpace(input.IdOrPath))
                throw new HostError("BAD_INPUT", 400);
            if (borrowDesk is null) throw new HostError("UNAVAILABLE", 503);
            var (desk, lease) = borrowDesk();
            using (lease)
            {
                if (desk is null) throw new HostError("UNAVAILABLE", 503);
                var removed = desk.RemoveAuthorizedProject(input.IdOrPath);
                if (!removed) throw new HostError("NOT_FOUND", 404);
                return Results.Json(new OkPayload(true), HostJsonContext.Strict.OkPayload);
            }
        });

        app.MapGet("/api/models/providers", (HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            if (borrowDesk is null) throw new HostError("UNAVAILABLE", 503);
            var (desk, lease) = borrowDesk();
            using (lease)
            {
                if (desk is null) throw new HostError("UNAVAILABLE", 503);
                using var emptyDoc = JsonDocument.Parse("{}");
                var result = desk.Invoke("providers", emptyDoc.RootElement.Clone(), trusted: true);
                var el = JsonSerializer.SerializeToElement(result, AgentJsonContext.GetStrictTypeInfo(result.GetType()));
                return Results.Json(el, HostJsonContext.Strict.JsonElement);
            }
        });

        app.MapPost("/api/models/key/set", (LocalModelKeySetInput input, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            if (input is null || string.IsNullOrWhiteSpace(input.Route) || string.IsNullOrWhiteSpace(input.Key))
                throw new HostError("BAD_INPUT", 400);
            if (borrowDesk is null) throw new HostError("UNAVAILABLE", 503);
            var (desk, lease) = borrowDesk();
            using (lease)
            {
                if (desk is null) throw new HostError("UNAVAILABLE", 503);
                var payload = JsonSerializer.SerializeToElement(
                    new ProviderAction("key", Route: input.Route.Trim(), Secret: input.Key),
                    AgentJsonContext.Strict.ProviderAction);
                desk.Invoke("provider", payload, trusted: true);
                // R-8: Zero plaintext secret echo in response!
                return Results.Json(new OkPayload(true), HostJsonContext.Strict.OkPayload);
            }
        });

        app.MapPost("/api/models/key/clear", (LocalModelKeyClearInput input, HttpRequest request) =>
        {
            TrustedUiOrCliAdmin(request);
            if (input is null || string.IsNullOrWhiteSpace(input.Route))
                throw new HostError("BAD_INPUT", 400);
            if (borrowDesk is null) throw new HostError("UNAVAILABLE", 503);
            var (desk, lease) = borrowDesk();
            using (lease)
            {
                if (desk is null) throw new HostError("UNAVAILABLE", 503);
                var payload = JsonSerializer.SerializeToElement(
                    new ProviderAction("clearKey", Route: input.Route.Trim()),
                    AgentJsonContext.Strict.ProviderAction);
                desk.Invoke("provider", payload, trusted: true);
                return Results.Json(new OkPayload(true), HostJsonContext.Strict.OkPayload);
            }
        });
    }

    internal static string ValidateAuthorizedProjectPath(string rawPath, string? profileHome)
    {
        if (!Path.IsPathFullyQualified(rawPath))
            throw new HostError("BAD_INPUT", 400, "项目路径必须为绝对路径。");
        var norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
        if (string.IsNullOrEmpty(norm)) norm = "/";

        // Reject sensitive OS roots and Longe's own profile directory before symlink/existence checks.
        foreach (var forbidden in ForbiddenProjectRoots)
        {
            if (string.Equals(norm, forbidden, StringComparison.Ordinal))
                throw new HostError("DENIED", 403, "禁止将系统敏感根目录授权为项目目录。");
        }
        if (!string.IsNullOrWhiteSpace(profileHome))
        {
            var fullProfile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileHome));
            if (string.Equals(norm, fullProfile, StringComparison.Ordinal) ||
                norm.StartsWith(fullProfile + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new HostError("DENIED", 403, "禁止将 Longe 自身档案或密钥目录授权为项目目录。");
        }

        // Reject symlinks on the target entry itself (no-follow lstat).
        if (LocalPathProbe.InspectKind(norm) != LocalPathEntryKind.Directory)
            throw new HostError("BAD_INPUT", 400, "项目路径必须是真实存在的常规目录，不允许符号链接或文件。");
        return norm;
    }
}
