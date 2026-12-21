using System.Net.Http.Json;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Longe.Worker.Storage;

namespace Longe.Worker.Routines;

// F-5, D-88, R-9, R-11, S-12, A-16.
// Enterprise three-state employment status verification client invoked before every scheduled routine dispatch:
// - ConfirmedActive: proceed with Purpose=routine single-use token exchange.
// - ConfirmedInactive: immediately disable routine and stop per R-9.
// - UnreachableOrError: fail-closed skip (0 enterprise reads, 0 model calls), preserve all credentials/memories,
//   do NOT increment consecutive_failures, allow freshness-window retry and alert admin.

public sealed record EmploymentStatusCheckResult(
    WorkerRoutineCheckStatus Status,
    string? Detail = null);

public interface IEmploymentStatusClient
{
    Task<EmploymentStatusCheckResult> CheckStatusAsync(
        string tenantId,
        string accountId,
        int authGeneration,
        CancellationToken ct = default);
}

/// <summary>
/// Default zero-container local employment status client backed by <see cref="IWorkerStore"/> account state
/// when no external enterprise HTTP employment status endpoint is configured.
/// </summary>
public sealed class LocalStoreEmploymentStatusClient(IWorkerStore store) : IEmploymentStatusClient
{
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<EmploymentStatusCheckResult> CheckStatusAsync(
        string tenantId,
        string accountId,
        int authGeneration,
        CancellationToken ct = default)
    {
        var account = await store.GetAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (account is null || account.Status != WorkerAccountStatus.Active)
            return new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedInactive, "账号已停用或离职");

        if (account.AuthGeneration != authGeneration)
            return new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedInactive, "账号主体代次已变更");

        return new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedActive, "active");
    }
}

/// <summary>
/// Enterprise HTTP employment-status verifier mapping timeouts, 5xx, and malformed responses strictly
/// to <see cref="WorkerRoutineCheckStatus.UnreachableOrError"/> (fail-closed, R-11, A-16).
/// </summary>
public sealed class HttpEmploymentStatusClient : IEmploymentStatusClient, IDisposable
{
    private readonly Uri endpoint;
    private readonly HttpClient httpClient;
    private readonly bool ownsClient;

    public HttpEmploymentStatusClient(Uri endpoint, HttpClient? httpClient = null)
    {
        this.endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        if (httpClient is not null)
        {
            this.httpClient = httpClient;
            ownsClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
            this.httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            ownsClient = true;
        }
    }

    public async Task<EmploymentStatusCheckResult> CheckStatusAsync(
        string tenantId,
        string accountId,
        int authGeneration,
        CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = JsonContent.Create(new { tenantId, accountId, authGeneration }, options: CoreDigest.Json)
            };
            using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new EmploymentStatusCheckResult(
                    WorkerRoutineCheckStatus.UnreachableOrError,
                    $"企业核验接口返回 HTTP {(int)resp.StatusCode}");
            }

            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("status", out var statusEl) ||
                statusEl.ValueKind != JsonValueKind.String)
            {
                return new EmploymentStatusCheckResult(
                    WorkerRoutineCheckStatus.UnreachableOrError,
                    "企业核验响应缺少合法 status 字段");
            }

            var s = statusEl.GetString()!.Trim().ToLowerInvariant();
            return s switch
            {
                "active" or "employed" or "confirmed_active" =>
                    new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedActive, "active"),
                "inactive" or "suspended" or "offboarded" or "terminated" or "confirmed_inactive" =>
                    new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedInactive, s),
                _ =>
                    new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.UnreachableOrError, $"不可识别状态：{s}")
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new EmploymentStatusCheckResult(
                WorkerRoutineCheckStatus.UnreachableOrError,
                $"企业核验不可达（{ex.GetType().Name}）：{ex.Message}");
        }
    }

    public void Dispose()
    {
        if (ownsClient)
            httpClient.Dispose();
    }
}
