namespace Longe.Agent.Core.Memory;

/// <summary>
/// One endpoint's query and indexing budget. Reserve a possible failure before dispatch so that a
/// burst cannot exceed the failure threshold. After cooldown, admit a single probe until it returns.
/// </summary>
public sealed class EmbeddingCircuit(
    TimeProvider? timeProvider = null,
    int maxFailures = LexicalMemoryRetriever.CircuitBreakerFailureThreshold,
    int openSeconds = 60)
{
    private readonly object sync = new();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly int limit = Math.Max(1, maxFailures);
    private readonly TimeSpan cooldown = TimeSpan.FromSeconds(Math.Clamp(openSeconds, 1, 3600));
    private int failures;
    private int inFlight;
    private DateTimeOffset? openUntil;

    public bool IsOpen
    {
        get
        {
            lock (sync)
                return openUntil is { } until && (clock.GetUtcNow() < until || inFlight > 0);
        }
    }

    public async Task<float[]?> EmbedAsync(IEmbeddingProviderPort provider, string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (openUntil is { } until
                ? clock.GetUtcNow() < until || inFlight > 0
                : inFlight >= limit - failures)
                return null;
            inFlight++;
        }

        bool? success = null;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(provider.Timeout > TimeSpan.Zero ? provider.Timeout : TimeSpan.FromMilliseconds(800));
            var result = await provider.EmbedAsync(text, budget.Token).WaitAsync(budget.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            success = result is not null && result.Length == provider.VectorDim && result.All(float.IsFinite);
            return success.Value ? result : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            success = false;
            return null;
        }
        finally
        {
            lock (sync)
            {
                inFlight--;
                // Caller cancellation releases the slot without changing health or resetting cooldown.
                if (success is true)
                {
                    failures = 0;
                    openUntil = null;
                }
                else if (success is false && ++failures >= limit)
                {
                    failures = limit;
                    openUntil = clock.GetUtcNow() + cooldown;
                }
            }
        }
    }
}
