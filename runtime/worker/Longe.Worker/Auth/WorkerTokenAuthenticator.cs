using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Longe.Worker.Storage;

namespace Longe.Worker.Auth;

// D-88, R-1, R-9, R-10, S-1, S-3, A-1, A-3, A-14.
// Dual-plane HTTP authenticator enforcing unforgeable principal extraction, live account status/generation
// validation, Port 6 default-deny operation whitelists, and WorkerIsolationPolicy admin-plane checks.

public sealed record AuthenticatedDataPrincipal(
    WorkerPrincipal Principal,
    AccountRecord Account);

public sealed record AuthenticatedAdminPrincipal(
    WorkerAdminKind AdminKind,
    string AdminId,
    string TenantId);

public sealed record AuthFailure(
    int StatusCode,
    string ErrorCode,
    string Message);

public sealed record DataAuthResult(
    bool Succeeded,
    AuthenticatedDataPrincipal? Principal,
    AuthFailure? Failure,
    DateTimeOffset ValidUntilUtc = default);

public sealed record AdminAuthResult(
    bool Succeeded,
    AuthenticatedAdminPrincipal? Principal,
    AuthFailure? Failure);

public sealed class WorkerTokenAuthenticator(
    JwtTokenService tokenService,
    IWorkerStore store,
    IOperationAuthorizer operationAuthorizer)
{
    private readonly JwtTokenService tokenService = tokenService ?? throw new ArgumentNullException(nameof(tokenService));
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IOperationAuthorizer operationAuthorizer = operationAuthorizer ?? throw new ArgumentNullException(nameof(operationAuthorizer));

    public async Task<DataAuthResult> AuthenticateDataPlaneAsync(
        HttpContext httpContext,
        AgentOperationKind requiredOperation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        // Extract Bearer token or Host-signed short-lived ticket.
        if (!TryExtractToken(httpContext, out var rawToken))
        {
            return new DataAuthResult(false, null, new AuthFailure(
                StatusCodes.Status401Unauthorized,
                "UNAUTHENTICATED",
                "缺少有效的数据面认证令牌（R-1）。"));
        }

        var validated = tokenService.ValidateDataPlaneToken(rawToken);
        if (!validated.IsValid || validated.Claims is null)
        {
            var status = validated.ErrorCode == "ADMIN_TOKEN_ON_DATA_PLANE"
                ? StatusCodes.Status403Forbidden
                : StatusCodes.Status401Unauthorized;
            return new DataAuthResult(false, null, new AuthFailure(
                status,
                validated.ErrorCode ?? "INVALID_TOKEN",
                validated.ErrorMessage ?? "认证失败。"));
        }

        // Port 6 (R-1 §5): Default-deny operation whitelist check.
        var opDecision = operationAuthorizer.Authorize(OperationActorKind.AccountDataPlane, requiredOperation);
        if (!opDecision.Allowed)
        {
            return new DataAuthResult(false, null, new AuthFailure(
                StatusCodes.Status403Forbidden,
                opDecision.ReasonCode,
                opDecision.Detail ?? "该操作不在数据面允许白名单内（R-1）。"));
        }

        var claims = validated.Claims;
        var account = await store.GetAccountAsync(claims.TenantId, claims.AccountId, ct).ConfigureAwait(false);
        if (account is null || account.Status != WorkerAccountStatus.Active)
        {
            return new DataAuthResult(false, null, new AuthFailure(
                StatusCodes.Status401Unauthorized,
                "ACCOUNT_INACTIVE",
                "账号不存在或已被停用/离职（R-1、R-9）。"));
        }

        if (account.AuthGeneration != claims.AuthGeneration)
        {
            return new DataAuthResult(false, null, new AuthFailure(
                StatusCodes.Status401Unauthorized,
                "STALE_AUTH_GENERATION",
                "令牌代次已失效，请重新登录（R-1、R-9）。"));
        }

        var principal = new WorkerPrincipal(
            TenantId: claims.TenantId,
            ClientAppId: claims.ClientAppId,
            AccountId: claims.AccountId,
            AuthGeneration: claims.AuthGeneration);

        return new DataAuthResult(true, new AuthenticatedDataPrincipal(principal, account), null, tokenService.ValidUntil(claims.ExpiresAtUtc));
    }

    public Task<AdminAuthResult> AuthenticateAdminPlaneAsync(
        HttpContext httpContext,
        string targetTenantId,
        WorkerAdminOp adminOp,
        AgentOperationKind? requiredOperation = null)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        if (!TryExtractToken(httpContext, out var rawToken))
        {
            return Task.FromResult(new AdminAuthResult(false, null, new AuthFailure(
                StatusCodes.Status401Unauthorized,
                "UNAUTHENTICATED",
                "缺少有效的管理面认证令牌（R-1）。")));
        }

        var validated = tokenService.ValidateAdminPlaneToken(rawToken);
        if (!validated.IsValid || validated.Claims is null)
        {
            var status = validated.ErrorCode == "DATA_TOKEN_ON_ADMIN_PLANE"
                ? StatusCodes.Status403Forbidden
                : StatusCodes.Status401Unauthorized;
            return Task.FromResult(new AdminAuthResult(false, null, new AuthFailure(
                status,
                validated.ErrorCode ?? "INVALID_TOKEN",
                validated.ErrorMessage ?? "管理面认证失败。")));
        }

        var claims = validated.Claims;

        // R-10: Admin privacy boundary is unconditionally enforced before tenant lookup.
        if (adminOp is WorkerAdminOp.ReadUserSessionContent or WorkerAdminOp.ReadUserMemory)
        {
            // Confirm via deterministic policy matching Lean model.
            _ = WorkerIsolationPolicy.CheckAdminAccess(claims.AdminKind, claims.TenantId, targetTenantId, adminOp);
            return Task.FromResult(new AdminAuthResult(false, null, new AuthFailure(
                StatusCodes.Status403Forbidden,
                "ADMIN_PRIVACY_DENIED",
                "管理员默认无权读取用户会话正文、草稿或个人记忆（R-10）。")));
        }

        if (requiredOperation.HasValue)
        {
            var opDecision = operationAuthorizer.Authorize(OperationActorKind.TenantAdminPlane, requiredOperation.Value);
            if (!opDecision.Allowed)
            {
                return Task.FromResult(new AdminAuthResult(false, null, new AuthFailure(
                    StatusCodes.Status403Forbidden,
                    opDecision.ReasonCode,
                    opDecision.Detail ?? "管理面不允许该操作（R-1、R-10）。")));
            }
        }

        var decision = WorkerIsolationPolicy.CheckAdminAccess(
            claims.AdminKind,
            claims.TenantId,
            targetTenantId,
            adminOp);
        if (decision != WorkerAdminAccessResult.Allow)
        {
            // R-1 §2, A-14: Cross-tenant objects are rejected as non-existent without leaking existence.
            return Task.FromResult(new AdminAuthResult(false, null, new AuthFailure(
                StatusCodes.Status404NotFound,
                "NOT_FOUND",
                "目标租户或对象不存在。")));
        }

        return Task.FromResult(new AdminAuthResult(
            true,
            new AuthenticatedAdminPrincipal(claims.AdminKind, claims.AdminId, claims.TenantId),
            null));
    }

    private static bool TryExtractToken(HttpContext httpContext, out string token)
    {
        token = string.Empty;
        if (httpContext.Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var raw = authHeader.ToString();
            if (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                token = raw["Bearer ".Length..].Trim();
                return token.Length > 0;
            }
        }

        if (httpContext.Request.Headers.TryGetValue("X-Longe-Ticket", out var ticketHeader))
        {
            token = ticketHeader.ToString().Trim();
            return token.Length > 0;
        }

        return false;
    }
}
