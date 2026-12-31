using Longe.Core;

namespace Longe.Host;

internal sealed record TaiweiGovernanceView(
    TaiweiGovernanceLedger Ledger,
    bool TaiweiInstalled,
    bool TaiweiRunning,
    string? TaiweiAppKey,
    bool TianguanVisible,
    string[] ForbiddenPreapprovals);

internal sealed record ThinkingWindowCheckInput(bool ReadOnlyIdentity = true, long EstimatedTokens = 1000);
internal sealed record ThinkingWindowCheckResult(bool Allowed, string ReasonCode, ThinkingWindowConfig Config, string? Code = null);
internal sealed record ExternalGitScanResponse(ExternalGitScanOutcome[] Outcomes);

/// <summary>Host R-102 · D-122 · #376. Trusted owner-only HTTP routes for Taiwei's three-office governance,
/// daily thinking window budget gate, and 30-minute count-only external Git watcher.
/// Strictly unreachable from the Taiwei application page or <c>lg</c> (<c>X-Longe-Client: ui</c> only).</summary>
internal static class TaiweiRoutes
{
    public const string TaiweiPackageId = "ai.longe.taiwei";

    private static readonly string[] ForbiddenHighRisk =
    [
        "external_send",
        "payment",
        "git_merge",
        "delete_resource",
        "external_publish",
        "install_app",
        "change_auth"
    ];

    internal static (bool Installed, bool Running, string? AppKey) InspectTaiwei(ApplicationCenter center)
    {
        try
        {
            var app = center.State().Applications.FirstOrDefault(a => a.Id == TaiweiPackageId);
            if (app == null || app.Installation.State is "fresh" or "removed")
                return (false, false, app?.Key);
            return (true, app.Running && app.Installation.State == "active", app.Key);
        }
        catch
        {
            return (false, false, null);
        }
    }

    internal static void Map(
        WebApplication app,
        ApplicationCenter center,
        TaiweiGovernanceCenter governance,
        EventCatalogCenter events)
    {
        static void RequireTrustedUi(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        }

        app.MapGet("/api/taiwei/governance", (HttpRequest request) =>
        {
            RequireTrustedUi(request);
            var ledger = governance.ReadState();
            var (installed, running, appKey) = InspectTaiwei(center);
            var tianguanVisible = running && governance.IsOfficeGranted("tianguan");
            return Results.Json(new TaiweiGovernanceView(
                ledger, installed, running, appKey, tianguanVisible, ForbiddenHighRisk),
                HostJsonContext.Strict.TaiweiGovernanceView);
        });

        app.MapPost("/api/taiwei/office", (OfficeAuthorityPatch patch, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            if (patch == null) throw new HostError("BAD_INPUT", 400);
            var updated = governance.UpdateOfficeAuthority(patch);
            return Results.Json(updated, HostJsonContext.Strict.OfficeAuthorityRecord);
        });

        app.MapPost("/api/taiwei/thinking-window", (ThinkingWindowPatch patch, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            if (patch == null) throw new HostError("BAD_INPUT", 400);
            var updated = governance.ConfigureThinkingWindow(patch);
            return Results.Json(updated, HostJsonContext.Strict.ThinkingWindowConfig);
        });

        app.MapPost("/api/taiwei/thinking-window/check", (ThinkingWindowCheckInput? input, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            var (_, running, _) = InspectTaiwei(center);
            var ro = input?.ReadOnlyIdentity ?? true;
            var est = input?.EstimatedTokens ?? 1000;
            var allowed = governance.TryConsumeThinkingCall(running, ro, est, out var reasonCode);
            var cfg = governance.ReadState().ThinkingWindow;
            if (!allowed)
                return Results.Json(new ThinkingWindowCheckResult(false, reasonCode, cfg, Code: reasonCode),
                    HostJsonContext.Strict.ThinkingWindowCheckResult, statusCode: 403);
            return Results.Json(new ThinkingWindowCheckResult(true, reasonCode, cfg),
                HostJsonContext.Strict.ThinkingWindowCheckResult);
        });

        app.MapPost("/api/taiwei/git-watch", (ExternalGitWatchInput input, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            var updated = governance.SetExternalGitWatch(input);
            return Results.Json(updated, HostJsonContext.Strict.ExternalGitProjectWatch);
        });

        app.MapPost("/api/taiwei/git-watch/scan", (HttpRequest request) =>
        {
            RequireTrustedUi(request);
            var outcomes = governance.ScanExternalGitProjects(events, forceScan: true);
            return Results.Json(new ExternalGitScanResponse(outcomes),
                HostJsonContext.Strict.ExternalGitScanResponse);
        });
    }
}
