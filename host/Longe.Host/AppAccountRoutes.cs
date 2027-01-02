using Longe.Core;

namespace Longe.Host;

/// <summary>R-82..R-86, D-118, D-119. HTTP endpoints for remote account slot management (trusted UI only
/// for all login, consent, revoke, and sign-out actions) and lease-authenticated minimal slot status queries.</summary>
internal static class AppAccountRoutes
{
    internal static void Map(WebApplication app, ApplicationCenter center)
    {
        // R-86, D-119 #3. Read-only sanitized account groups and consent states (zero secrets).
        app.MapGet("/api/accounts", () =>
            Results.Json(center.AccountsState(), HostJsonContext.Strict.AccountsStateView));

        // R-83, D-119 #5. Trusted UI consent preview explicitly stating if an existing login is borrowed.
        app.MapPost("/api/accounts/consent-preview", (AccountTargetRequest input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(center.AccountConsentPreview(input), HostJsonContext.Strict.AccountConsentPromptView);
        });

        // R-83, D-118, D-119. Trusted UI initiates consent/login or passwordless incremental consent.
        app.MapPost("/api/accounts/connect", async (AccountTargetRequest input, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.StartAccountConnectAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.AccountLoginStartResponse);
        });

        // R-83. Poll status of one in-progress browser login/incremental consent flow.
        app.MapGet("/api/accounts/login/{loginId}", (string loginId, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(center.GetAccountLoginStatus(loginId), HostJsonContext.Strict.AccountLoginStatusView);
        });

        // R-83. Cancel an in-progress login and immediately close the ephemeral Kestrel loopback port.
        app.MapPost("/api/accounts/login/{loginId}/cancel", async (string loginId, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.CancelAccountLoginAsync(loginId).ConfigureAwait(false),
                HostJsonContext.Strict.AccountLoginStatusView);
        });

        // R-112. Trusted UI re-opens the host-validated verification_uri in the system browser during Device Flow.
        app.MapPost("/api/accounts/login/{loginId}/open-browser", async (string loginId, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            await center.OpenAccountLoginBrowserAsync(loginId, token).ConfigureAwait(false);
            return Results.Json(center.GetAccountLoginStatus(loginId), HostJsonContext.Strict.AccountLoginStatusView);
        });

        // R-112. Trusted UI / onboarding query for the signed-in account's GitHub App installations (0-install & SSO guidance).
        app.MapPost("/api/accounts/github/installations", async (AccountTargetRequest input, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.GetGitHubInstallationsAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.GitHubInstallationsView);
        });

        // R-86. Trusted UI revokes one app slot's consent without affecting other apps on the same (issuer, clientId).
        app.MapPost("/api/accounts/revoke-app", (AccountTargetRequest input, HttpRequest request) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(center.RevokeAppAccount(input), HostJsonContext.Strict.AccountsStateView);
        });

        // R-86, D-119. Trusted UI signs out one (profile, issuer, clientId) triple: clears local secrets first, then revokes remotely.
        app.MapPost("/api/accounts/sign-out", async (AccountSignOutRequest input, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
            return Results.Json(await center.SignOutAccountAsync(input, token).ConfigureAwait(false),
                HostJsonContext.Strict.AccountSignOutResult);
        });

        // R-85. Minimal slot status query from an active application page via the trusted shell bridge.
        app.MapPost("/api/accounts/status", (AccountStatusRequest input) =>
            Results.Json(center.QueryAppAccountStatus(input), HostJsonContext.Strict.AccountStatusView));
    }
}
