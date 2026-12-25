using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Memory;

// M11 (#216), D-102 3A, Memory R-5 §2, A-12.
// Optional semantic vector enhancement (DISABLED by default).
// - Strictly isolates embeddings by (ProviderId, ModelId, VectorDim).
// - Enforces full-path egress watermark gating on BOTH writes (`CanEmbedMemoryWrite`) and queries
//   (via `LexicalMemoryRetriever`'s `CanEmbedQuery`).
// - Enforces a tight timeout budget (default 800 ms) so slow or failing embedding endpoints
//   gracefully fall back to zero-dependency lexical retrieval without blocking any turn.

public sealed class WorkerMemoryVectorOptions
{
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "local-embedding";
    public string ModelId { get; set; } = "text-embedding-3-small";
    public int VectorDim { get; set; } = 1536;
    public string? EndpointUrl { get; set; }
    public string? ApiKey { get; set; }
    public EgressTrustLevel EgressTrustLevel { get; set; } = EgressTrustLevel.ExternalByok;
    public int TimeoutMs { get; set; } = 800;
    public int MaxCircuitBreakerFailures { get; set; } = 3;
    public int CircuitOpenSeconds { get; set; } = 60;
}

public sealed class HttpEmbeddingProvider : IEmbeddingProviderPort, IDisposable
{
    private readonly WorkerMemoryVectorOptions options;
    private readonly HttpClient httpClient;
    private readonly bool ownsClient;

    public HttpEmbeddingProvider(WorkerMemoryVectorOptions options, HttpClient? httpClient = null)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        ownsClient = httpClient is null;
        this.httpClient = httpClient ?? new HttpClient();
    }

    public bool IsEnabled => options.Enabled && !string.IsNullOrWhiteSpace(options.EndpointUrl);
    public string ProviderId => options.Provider;
    public string ModelId => options.ModelId;
    public int VectorDim => options.VectorDim;
    public EgressTrustLevel EgressTrustLevel => options.EgressTrustLevel;
    public SensitivityLevel MaxSensitivity => SensitivityPolicy.MaxAllowedSensitivityFor(options.EgressTrustLevel);
    public TimeSpan Timeout => TimeSpan.FromMilliseconds(Math.Clamp(options.TimeoutMs, 100, 10_000));

    public async Task<float[]?> EmbedAsync(string text, CancellationToken ct = default)
    {
        if (!IsEnabled)
            return null;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(Timeout);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, options.EndpointUrl);
            if (!string.IsNullOrWhiteSpace(options.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);

            var payload = JsonSerializer.Serialize(new
            {
                model = options.ModelId,
                input = text ?? string.Empty
            });
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await httpClient.SendAsync(req, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var body = await resp.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
            var parsed = ParseVector(body);
            if (parsed is null || parsed.Length != options.VectorDim)
                return null;

            return parsed;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static float[]? ParseVector(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        JsonElement arr;
        if (root.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Array &&
            data.GetArrayLength() > 0 &&
            data[0].TryGetProperty("embedding", out var emb) &&
            emb.ValueKind == JsonValueKind.Array)
        {
            arr = emb;
        }
        else if (root.TryGetProperty("embedding", out var direct) && direct.ValueKind == JsonValueKind.Array)
        {
            arr = direct;
        }
        else
        {
            return null;
        }

        var result = new float[arr.GetArrayLength()];
        var i = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetSingle(out var val) || float.IsNaN(val) || float.IsInfinity(val))
                return null;
            result[i++] = val;
        }
        return result;
    }

    public void Dispose()
    {
        if (ownsClient)
            httpClient.Dispose();
    }
}

/// <summary>
/// Indexes active memories into `memory_vectors` ONLY when optional vector enhancement is enabled AND
/// `MemoryPolicyDecisions.CanEmbedMemoryWrite` permits egress to the embedding provider (R-5 §2, A-12).
/// </summary>
public sealed class WorkerEmbeddingIndexService(
    IMemoryStorePort memoryStore,
    IEmbeddingProviderPort? embeddingProvider = null,
    TimeProvider? timeProvider = null)
{
    private readonly IMemoryStorePort memoryStore = memoryStore ?? throw new ArgumentNullException(nameof(memoryStore));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task TryIndexActiveMemoryAsync(MemoryRecord record, CancellationToken ct = default)
    {
        if (embeddingProvider is null)
            return;
        if (embeddingProvider is HttpEmbeddingProvider http && !http.IsEnabled)
            return;

        // R-5 §2, A-12: NEVER send non-Active or over-sensitivity memories to a lower-trust embedding endpoint!
        if (!MemoryPolicyDecisions.CanEgressEmbeddingWrite(record.Status, record.SensitivityLevel, embeddingProvider.MaxSensitivity))
            return;

        var vector = await embeddingProvider.EmbedAsync(record.Content, ct).ConfigureAwait(false);
        if (vector is null || vector.Length != embeddingProvider.VectorDim)
            return;

        await memoryStore.UpsertVectorAsync(new MemoryVectorRecord(
            MemoryId: record.MemoryId,
            EmbeddingProvider: embeddingProvider.ProviderId,
            EmbeddingModelId: embeddingProvider.ModelId,
            VectorDim: embeddingProvider.VectorDim,
            Vector: vector,
            ContentSha256: record.ContentSha256,
            UpdatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);
    }
}
