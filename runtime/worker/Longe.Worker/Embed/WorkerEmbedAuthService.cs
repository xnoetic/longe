using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Embed;

// F-5, D-88, R-1, R-8, R-9, S-14, A-18.
// Cross-site cookieless Embeddable Workbench authentication & CSP service:
// - Tenant-scoped embed origin whitelist (`tenant_embed_origins`).
// - `POST /v1/embed/exchange`: validates host-signed short-lived one-time `embed_ticket`,
//   strictly checks hostOrigin against tenant whitelist, verifies live account status & AuthGeneration,
//   atomically consumes `jti` (replay -> 401 TICKET_ALREADY_USED), returns memory-only Bearer JWT
//   with ZERO `Set-Cookie` headers!
// - Rejects `?ticket=` (or `?token=`) in workbench URLs with `400 TICKET_IN_URL_FORBIDDEN`.
// - Builds strict CSP including `frame-ancestors 'self' <whitelisted origins>`.

public sealed record SetEmbedOriginsRequest(IReadOnlyList<string> Origins);

public sealed record EmbedExchangeRequest(
    string Ticket,
    string? HostOrigin = null);

public sealed record EmbedPrincipalView(
    string TenantId,
    string ClientAppId,
    string AccountId,
    long AuthGeneration);

public sealed record EmbedExchangeResponse(
    string AccessToken,
    DateTimeOffset ExpiresAtUtc,
    EmbedPrincipalView Principal);

public sealed class WorkerEmbedAuthService(
    IWorkerStore store,
    JwtTokenService jwtService,
    WorkerAuthOptions authOptions,
    TimeProvider? timeProvider = null)
{
    private static readonly string[] ForbiddenUrlTicketParams =
    [
        "ticket",
        "embed_ticket",
        "embedticket",
        "token",
        "access_token",
        "accesstoken"
    ];

    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly JwtTokenService jwtService = jwtService ?? throw new ArgumentNullException(nameof(jwtService));
    private readonly WorkerAuthOptions authOptions = authOptions ?? throw new ArgumentNullException(nameof(authOptions));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public static bool TryNormalizeOrigin(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Contains('*') || trimmed.Any(char.IsWhiteSpace))
            return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
            (uri.AbsolutePath.Length > 0 && uri.AbsolutePath != "/"))
        {
            return false;
        }

        normalized = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return true;
    }

    public static bool HasForbiddenTicketInQuery(IQueryCollection query)
    {
        foreach (var param in ForbiddenUrlTicketParams)
        {
            if (query.ContainsKey(param))
                return true;
        }
        return false;
    }

    // --- Admin Origin Whitelist ---

    public Task<IReadOnlyList<string>> ListOriginsAsync(string tenantId, CancellationToken ct = default) =>
        store.ListEmbedOriginsAsync(tenantId, ct);

    public async Task<ServiceOutcome<object>> ReplaceOriginsAsync(
        string tenantId,
        SetEmbedOriginsRequest request,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var normalized = new List<string>();
        foreach (var raw in request.Origins ?? [])
        {
            if (!TryNormalizeOrigin(raw, out var norm))
            {
                return ServiceOutcome<object>.Fail(
                    StatusCodes.Status400BadRequest,
                    "INVALID_EMBED_ORIGIN",
                    $"嵌入白名单来源格式非法（必须为精确 http(s)://host[:port]，禁止通配符或路径）：{raw}。");
            }
            normalized.Add(norm);
        }

        var saved = await store.ReplaceEmbedOriginsAsync(tenantId, normalized, ct).ConfigureAwait(false);
        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "policy.embed_origins.replace",
            TargetRef: $"tenant:{tenantId}",
            Outcome: "updated",
            DetailsJson: JsonSerializer.Serialize(new { origins = saved }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<object>.Ok(new { tenantId, origins = saved });
    }

    // --- Strict CSP Builder (S-14, A-18) ---

    // S-14, A-18: Without a tenantId the page is NOT frameable by any tenant's host — CSP is 'self' only and the
    // embed-config returns no tenant origins. Never expose or union all tenants' whitelists to anonymous callers.
    public async Task<string> BuildWorkbenchCspAsync(string? tenantId, CancellationToken ct = default)
    {
        var origins = await GetAllowedHostOriginsForConfigAsync(tenantId, ct).ConfigureAwait(false);

        var ancestors = origins.Count == 0
            ? "'self'"
            : "'self' " + string.Join(' ', origins);

        return $"default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; object-src 'none'; base-uri 'self'; frame-ancestors {ancestors};";
    }

    public async Task<IReadOnlyList<string>> GetAllowedHostOriginsForConfigAsync(string? tenantId, CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(tenantId)
            ? await store.ListEmbedOriginsAsync(tenantId.Trim(), ct).ConfigureAwait(false)
            : [];

    /// <summary>S-14: Configured Worker public origin (normalized), or null when the deployment did not set one.</summary>
    public string? ConfiguredPublicOrigin =>
        TryNormalizeOrigin(authOptions.WorkerPublicOrigin, out var norm) ? norm : null;

    // --- One-Time Cookieless Embed Ticket Exchange (S-14, A-18) ---

    public async Task<ServiceOutcome<EmbedExchangeResponse>> ExchangeTicketAsync(
        HttpContext httpContext,
        EmbedExchangeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(request);

        var validated = jwtService.ValidateEmbedTicket(request.Ticket);
        if (!validated.IsValid || validated.Claims is null)
        {
            return ServiceOutcome<EmbedExchangeResponse>.Fail(
                StatusCodes.Status401Unauthorized,
                validated.ErrorCode ?? "INVALID_EMBED_TICKET",
                validated.ErrorMessage ?? "嵌入票据无效或已过期（S-14）。");
        }

        var claims = validated.Claims;
        if (!TryNormalizeOrigin(claims.HostOrigin, out var ticketOrigin))
        {
            return ServiceOutcome<EmbedExchangeResponse>.Fail(
                StatusCodes.Status403Forbidden,
                "EMBED_ORIGIN_DENIED",
                "嵌入票据中的宿主源格式非法（S-14）。");
        }

        // If client explicitly supplied hostOrigin, it MUST match the signed ticket's `orig` claim!
        if (!string.IsNullOrWhiteSpace(request.HostOrigin))
        {
            if (!TryNormalizeOrigin(request.HostOrigin, out var claimedOrigin) ||
                !string.Equals(claimedOrigin, ticketOrigin, StringComparison.OrdinalIgnoreCase))
            {
                return ServiceOutcome<EmbedExchangeResponse>.Fail(
                    StatusCodes.Status403Forbidden,
                    "EMBED_ORIGIN_DENIED",
                    "请求宿主来源与签名票据绑定来源不一致（S-14）。");
            }
        }

        // S-14, A-18: The same-origin exemption is based ONLY on the configured Worker public origin — never on the
        // spoofable request Host header — and only when the browser actually sent a matching Origin header.
        // A missing (or "null") Origin header never counts as same-origin.
        var publicOrigin = ConfiguredPublicOrigin;
        string? headerOrigin = null;
        if (httpContext.Request.Headers.TryGetValue("Origin", out var originHeaderValues))
        {
            var rawHeaderOrigin = originHeaderValues.ToString().Trim();
            if (!string.IsNullOrEmpty(rawHeaderOrigin) &&
                !string.Equals(rawHeaderOrigin, "null", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryNormalizeOrigin(rawHeaderOrigin, out var parsedHeaderOrigin))
                {
                    return ServiceOutcome<EmbedExchangeResponse>.Fail(
                        StatusCodes.Status403Forbidden,
                        "EMBED_ORIGIN_DENIED",
                        "请求 Origin 头格式非法（S-14）。");
                }
                headerOrigin = parsedHeaderOrigin;
            }
        }

        var whitelistedOrigins = await store.ListEmbedOriginsAsync(claims.TenantId, ct).ConfigureAwait(false);
        bool IsWhitelisted(string origin) =>
            whitelistedOrigins.Any(o => string.Equals(o, origin, StringComparison.OrdinalIgnoreCase));
        bool IsPublicOrigin(string? origin) =>
            publicOrigin is not null && origin is not null &&
            string.Equals(origin, publicOrigin, StringComparison.OrdinalIgnoreCase);

        var isSameOriginEmbed = IsPublicOrigin(ticketOrigin) && IsPublicOrigin(headerOrigin);
        if (!isSameOriginEmbed && !IsWhitelisted(ticketOrigin))
        {
            return ServiceOutcome<EmbedExchangeResponse>.Fail(
                StatusCodes.Status403Forbidden,
                "EMBED_ORIGIN_DENIED",
                $"宿主站点 {ticketOrigin} 不在租户 {claims.TenantId} 的嵌入白名单内（S-14）。");
        }

        // Also validate HTTP Origin header when sent (e.g. a non-whitelisted page calling fetch directly). The iframe
        // itself runs on the Worker's public origin, so that origin is accepted here only when configured.
        if (headerOrigin is not null && !IsPublicOrigin(headerOrigin) && !IsWhitelisted(headerOrigin))
        {
            return ServiceOutcome<EmbedExchangeResponse>.Fail(
                StatusCodes.Status403Forbidden,
                "EMBED_ORIGIN_DENIED",
                $"请求来源 {headerOrigin} 未列入嵌入白名单（S-14）。");
        }

        // Verify live account active status & AuthGeneration (R-1, R-9).
        var account = await store.GetAccountAsync(claims.TenantId, claims.AccountId, ct).ConfigureAwait(false);
        if (account is null || account.Status != WorkerAccountStatus.Active)
        {
            return ServiceOutcome<EmbedExchangeResponse>.Fail(
                StatusCodes.Status401Unauthorized,
                "ACCOUNT_INACTIVE",
                "账号不存在或已被停用/离职（R-9）。");
        }

        if (account.AuthGeneration != claims.AuthGeneration)
        {
            return ServiceOutcome<EmbedExchangeResponse>.Fail(
                StatusCodes.Status401Unauthorized,
                "STALE_AUTH_GENERATION",
                "嵌入票据主体代次已失效（R-9）。");
        }

        // Atomic one-time jti consumption (replay -> 401 TICKET_ALREADY_USED!).
        var consumed = await store.TryConsumeEmbedTicketJtiAsync(
            claims.Jti, claims.TenantId, claims.AccountId, claims.ExpiresAtUtc, ct).ConfigureAwait(false);
        if (!consumed)
        {
            return ServiceOutcome<EmbedExchangeResponse>.Fail(
                StatusCodes.Status401Unauthorized,
                "TICKET_ALREADY_USED",
                "一次性嵌入票据已被消费，禁止重放（S-14）。");
        }

        var accessToken = jwtService.IssueDataPlaneToken(
            claims.TenantId,
            claims.ClientAppId,
            claims.AccountId,
            claims.AuthGeneration,
            authOptions.EmbedSessionLifetime);

        var expiresAtUtc = clock.GetUtcNow().Add(authOptions.EmbedSessionLifetime);
        return ServiceOutcome<EmbedExchangeResponse>.Ok(new EmbedExchangeResponse(
            AccessToken: accessToken,
            ExpiresAtUtc: expiresAtUtc,
            Principal: new EmbedPrincipalView(claims.TenantId, claims.ClientAppId, claims.AccountId, claims.AuthGeneration)));
    }
}
