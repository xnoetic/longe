using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Auth;

// D-88, R-8 §2, S-2, A-2.
// Production HTTP real-time single-use enterprise token exchange client.
// Disables 3xx auto-redirect, never caches user login tickets, and never falls back to a service account.

public sealed class TokenExchangeClientOptions
{
    public Uri? ExchangeEndpoint { get; set; }
    public string WorkerServiceId { get; set; } = "longe-worker";
    public string? ServiceAssertionToken { get; set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
}

public sealed class HttpTokenExchangeClient : ITokenExchangeClient, IDisposable
{
    private readonly HttpClient httpClient;
    private readonly bool ownsClient;
    private readonly TokenExchangeClientOptions options;
    private readonly TimeProvider clock;

    public HttpTokenExchangeClient(
        TokenExchangeClientOptions options,
        HttpClient? httpClient = null,
        TimeProvider? timeProvider = null)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        clock = timeProvider ?? TimeProvider.System;
        if (httpClient is not null)
        {
            this.httpClient = httpClient;
            ownsClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                // R-8: Disable 3xx auto-redirects to prevent credential leakage to unintended hosts.
                AllowAutoRedirect = false
            };
            this.httpClient = new HttpClient(handler)
            {
                Timeout = options.Timeout
            };
            ownsClient = true;
        }
    }

    public async Task<TokenExchangeResult> ExchangeAsync(
        TokenExchangeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (options.ExchangeEndpoint is null)
            return TokenExchangeResult.Reauth("未配置企业实时换票端点。");

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, options.ExchangeEndpoint);
        httpRequest.Headers.TryAddWithoutValidation("X-Longe-Worker-Service", options.WorkerServiceId);
        if (!string.IsNullOrWhiteSpace(options.ServiceAssertionToken))
            httpRequest.Headers.TryAddWithoutValidation("Authorization", $"Bearer {options.ServiceAssertionToken}");

        httpRequest.Content = JsonContent.Create(new
        {
            tenantId = request.TenantId,
            accountId = request.AccountId,
            authGeneration = request.AuthGeneration,
            targetTool = request.TargetTool,
            purpose = request.Purpose == TokenExchangePurpose.Routine ? "routine" : "interactive",
            routineId = request.RoutineId
        }, options: CoreDigest.Json);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(httpRequest, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return TokenExchangeResult.Reauth($"企业换票服务不可达（{ex.GetType().Name}）");
        }

        using (response)
        {
            if ((int)response.StatusCode is >= 300 and < 400)
                return TokenExchangeResult.Reauth("企业换票端点返回未授权重定向，已拦截（R-8）。");

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return TokenExchangeResult.Reauth("企业权限已收回或身份需要重新登录");

            if (!response.IsSuccessStatusCode)
                return TokenExchangeResult.Reauth($"企业换票失败（HTTP {(int)response.StatusCode}）");

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("token", out var tokProp) ||
                    tokProp.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(tokProp.GetString()))
                {
                    return TokenExchangeResult.Reauth("企业换票响应缺少单次委托凭据。");
                }

                var expiresInSeconds = doc.RootElement.TryGetProperty("expiresInSeconds", out var expProp) &&
                    expProp.ValueKind == JsonValueKind.Number &&
                    expProp.TryGetInt32(out var secs) &&
                    secs > 0
                    ? secs
                    : 30;

                return TokenExchangeResult.Ok(
                    tokProp.GetString()!,
                    clock.GetUtcNow().AddSeconds(expiresInSeconds));
            }
            catch (JsonException)
            {
                return TokenExchangeResult.Reauth("企业换票响应格式无效。");
            }
        }
    }

    public void Dispose()
    {
        if (ownsClient)
            httpClient.Dispose();
    }
}
