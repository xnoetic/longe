using Longe.Core;

namespace Longe.Host;

/// <summary>M19 #439 & #440 (R-115, R-116). Closed Host GitHub write action channel, confirmation ticket lifecycle,
/// unknownOutcome read-only reconciliation, and pre-sign-out draft count.</summary>
internal static class GitHubActionRoutes
{
    internal static void Map(WebApplication app, ApplicationCenter center)
    {
        // R-115. Lease-authenticated page action channel (strictly ai.longe.github only).
        app.MapPost("/api/github/action/execute", async (GitHubActionExecuteRequest input, CancellationToken token) =>
            Results.Json(await center.ExecuteGitHubPageActionAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.GitHubActionResultView));

        // R-115. Trusted UI / workbench Agent write proposal (ALWAYS returns Pending confirmation ticket).
        app.MapPost("/api/github/action/propose", (GitHubActionProposeRequest input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(center.ProposeGitHubAction(input), HostJsonContext.Strict.GitHubActionTicketView);
        });

        // R-115. Trusted UI confirms a single-use ticket (verifies account, digest, and live PR headSha).
        app.MapPost("/api/github/action/confirm", async (GitHubActionConfirmRequest input, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.ConfirmGitHubActionAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.GitHubActionResultView);
        });

        // R-115. Trusted UI cancels a pending confirmation ticket.
        app.MapPost("/api/github/action/cancel", (GitHubActionCancelRequest input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(center.CancelGitHubAction(input), HostJsonContext.Strict.GitHubActionTicketView);
        });

        // R-115. Single read-only reconciliation for an unknownOutcome write record (NEVER auto-retries).
        app.MapPost("/api/github/action/reconcile", async (GitHubActionReconcileRequest input, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.ReconcileGitHubActionAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.GitHubActionResultView);
        });

        // R-115. Lists pending confirmation tickets and unresolved unknownOutcome records.
        app.MapGet("/api/github/action/pending", (HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(center.GetGitHubPendingActions(), HostJsonContext.Strict.GitHubActionPendingView);
        });

        // R-116. Unsent draft count preview before GitHub sign-out.
        app.MapPost("/api/accounts/github/draft-count", (AccountSignOutRequest input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(center.GetGitHubDraftCount(input), HostJsonContext.Strict.GitHubDraftCountView);
        });

        // M19 #441 (Workbench R-77, D-144 Q8). Authoritative Host repo-visibility lookup + sensitivity watermark gate + <= 64 KiB fenced material.
        app.MapPost("/api/github/material/prepare", async (GitHubMaterialPrepareRequest input, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.PrepareGitHubMaterialAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.GitHubMaterialPrepareView);
        });

        // M19 #441 (D-144 Q3). On-demand local `gh` CLI availability & account-mismatch check (only probed on click).
        app.MapGet("/api/github/merge/gh-check", async (string? owner, string? repo, int? number, string? headSha, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.CheckGitHubMergeGhAsync(owner, repo, number, headSha, token).ConfigureAwait(false),
                HostJsonContext.Strict.GitHubMergeGhCheckView);
        });
    }
}
