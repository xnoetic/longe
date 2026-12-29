using System.Text.Json;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Agent.Memory;

namespace Longe.Agent;

public sealed partial class AgentDesk
{
    // Memory R-1, R-7, A-11 (#284). Only the owner-selected scope and a
    // single concrete route are authorized. Other work on the desk stays live.
    private readonly Dictionary<string, ConsolidationRun> consolidations = new(StringComparer.Ordinal);

    private void CancelConsolidation(string session)
    {
        if (consolidations.TryGetValue(session, out var run)) run.Revoke();
    }

    public Task<object> ConsolidateMemoryAsync(JsonElement input, CancellationToken token)
    {
        AuthorizeOperation("memoryMaintain", false);
        var request = input.Input<MemoryMaintainInput>();
        if (request.Action != "consolidate") throw new DeskError("BAD_INPUT");
        return RunConsolidationAsync(request, token);
    }

    private async Task<object> RunConsolidationAsync(MemoryMaintainInput input, CancellationToken token)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancel.CancelAfter(TimeSpan.FromSeconds(25));
        var key = input.Session ?? "";
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsolidationRun? run = null;
        try
        {
            lock (sync)
            {
                if (closed) throw new DeskError("DENIED");
                cancel.Token.ThrowIfCancellationRequested();
                binding.Space.RequireChange();
                if (consolidations.ContainsKey(key)) throw new DeskError("BUSY");
                var session = key.Length == 0 ? null : log.Read(Wire.RequireId(key));
                if (session is { Archived: true } or { ReadOnly: true }) throw new DeskError("READ_ONLY");
                if (session is { Incognito: true }) throw new DeskError(MemoryConsolidator.ErrorPartitionDenied);
                var activePartition = ActiveMemoryPartition(session);
                var target = input.ScopeKind?.ToLowerInvariant() switch
                {
                    "global" => MemoryPartition.ForDesktopGlobal(DesktopMemoryEngine.LocalProfileId),
                    "project" when activePartition.ScopeKind == MemoryScopeKind.Project => activePartition,
                    null or "" => activePartition,
                    _ => throw new DeskError(MemoryConsolidator.ErrorPartitionDenied)
                };
                if (!string.IsNullOrWhiteSpace(input.ScopeId) && input.ScopeId != target.NormalizedScopeId)
                    throw new DeskError(MemoryConsolidator.ErrorPartitionDenied);

                var selected = session is { Tutorial: false } ? Resolve(session) : null;
                GroupTask? group = null;
                if (selected is GroupModel bundle)
                {
                    var last = session!.OwnEvents.LastOrDefault(e => e.Item.Kind == "modelIntent")?.Item.Model;
                    group = providers!.Start(bundle, last, 0, session.Effort);
                    selected = group.Current;
                }
                if (selected is not null && (!selected.Profile.Dialogue || selected is LocalAgent))
                    selected = null;
                run = new ConsolidationRun(this, Memory, key, session?.Model, session?.Effort,
                    session is null ? null : View(session).Grant.Revision, activePartition, target, selected, group, cancel);
                consolidations.Add(key, run);
                workers.Add(drained.Task);
            }

            // Never run a synchronous prefix of the planning/model work under
            // the outer Host slot gate. BoundaryAsync reacquires the live lease.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            var result = await run.ExecuteAsync().ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(new ConsolidateMemoriesView(
                Ok: result.Succeeded,
                BatchId: result.BatchId,
                DeduplicatedCount: result.DeduplicatedCount,
                MergedClusterCount: result.MergedClusterCount,
                ExpiredStatusReminderCount: result.ExpiredStatusReminderCount,
                ExpiredStatusMemoryIds: result.ExpiredStatusMemoryIds,
                SkippedHighSensitivityClusterCount: result.SkippedHighSensitivityClusterCount,
                ErrorCode: result.ErrorCode,
                Error: result.ErrorMessage), AgentJsonContext.Strict.ConsolidateMemoriesView);
        }
        catch (DeskError e) when (e.Code == MemoryConsolidator.ErrorConsolidationStale)
        {
            return JsonSerializer.SerializeToElement(new MemoryMutationView(
                Ok: false, ErrorCode: e.Code, Error: MemoryConsolidator.StaleMessage), AgentJsonContext.Strict.MemoryMutationView);
        }
        catch (ModelError error) { throw new DeskError(error.Code); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new DeskError(run?.Revoked == true ? "REVOKED" : "TIMEOUT");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or NotSupportedException)
        {
            throw new DeskError(binding.Space.Report(error, "sessions") && !Journal.Landed(error) ? StorageRules.Code : "STORAGE");
        }
        finally
        {
            if (run is not null)
            {
                lock (sync)
                {
                    consolidations.Remove(key);
                }
                try { await run.Cancellation.ConfigureAwait(false); }
                finally
                {
                    lock (sync) workers.Remove(drained.Task);
                    drained.TrySetResult();
                }
            }
        }
    }

    private sealed class ConsolidationRun(AgentDesk desk, DesktopMemoryEngine engine, string sessionId,
        string? selection, string? effort, string? revision, MemoryPartition active, MemoryPartition target,
        IModel? model, GroupTask? group, CancellationTokenSource cancel) : IConsolidationBoundary
    {
        internal string? Selection => selection;
        internal IModel? Model => model;
        internal bool Revoked { get; private set; }
        internal Task Cancellation { get; private set; } = Task.CompletedTask;

        internal void Revoke()
        {
            if (Revoked) return;
            Revoked = true;
            // Cancellation callbacks belong to adapters and must not block the desk lock.
            Cancellation = cancel.CancelAsync();
        }

        internal async Task<ConsolidationResult> ExecuteAsync()
        {
            var ct = cancel.Token;
            var now = desk.Now;
            await StartAsync([], false, () => engine.Store.PurgeExpiredArchivesAsync(
                now.AddDays(-MemoryPolicyDecisions.SoftArchiveRetentionDays), ct), ct).ConfigureAwait(false);
            var merger = model is null ? null : new DesktopMemoryClusterMerger(model, sessionId);
            var consolidator = engine.CreateConsolidator(merger, this);
            var result = await consolidator.ConsolidateAsync(new ConsolidationRequest(
                target, target, AllowModelAssistedMerge: merger is not null,
                ConsolidatorModelMaxSensitivity: DesktopEgressTrustMapper.MaxAllowedSensitivity(model),
                AsOfUtc: now), ct).ConfigureAwait(false);
            return result;
        }

        // Called inside the lease boundary and desk lock, before every dispatch
        // and before the single transaction. Re-read even phase-one duplicates.
        private void Check(IReadOnlyList<MemoryRecord> sources, bool modelRequest, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (desk.closed || !desk.consolidations.TryGetValue(sessionId, out var current) || current != this)
                throw new DeskError("REVOKED");
            desk.binding.Space.RequireChange();
            if (sessionId.Length > 0)
            {
                var session = desk.log.Read(sessionId);
                var grant = desk.View(session).Grant;
                if (session.ReadOnly || session.Archived || session.Incognito || grant.Revision != revision ||
                    session.Model != selection || session.Effort != effort || desk.ActiveMemoryPartition(session) != active)
                    throw new DeskError("REVOKED");
                if (model is not null)
                {
                    if (model.Profile.External && !grant.External) throw new DeskError("NO_ROUTE");
                    var resolved = desk.Resolve(session);
                    if (group is not null
                        ? resolved is not GroupModel live || !live.Active.Any(m => m.Id == model.Profile.Id)
                        : resolved?.Profile.Id != model.Profile.Id)
                        throw new DeskError("REVOKED");
                    if (desk.providers is not null && !desk.providers.IsOffered(model)) throw new DeskError("NO_ROUTE");
                    grant.Check();
                    model.Check(sessionId, null);
                    if (modelRequest)
                    {
                        desk.binding.Space.RequireRequest();
                        var maximum = DesktopEgressTrustMapper.MaxAllowedSensitivity(model);
                        if (!SensitivityPolicy.AllowsEgress(session.WatermarkLevel, maximum) ||
                            sources.Any(m => !SensitivityPolicy.AllowsEgress(m.SensitivityLevel, maximum)))
                            throw new DeskError("WATERMARK_EXCEEDED");
                    }
                }
            }
            if (modelRequest)
            {
                // SQLite reads are synchronous. No await or external call occurs
                // between this comparison and the actual request start.
                var live = engine.Store.GetMemoriesByIdsAsync(sources.Select(m => m.MemoryId).ToArray(), ct)
                    .GetAwaiter().GetResult();
                if (sources.Any(m => !live.TryGetValue(m.MemoryId, out var row) || row != m))
                    throw new DeskError(MemoryConsolidator.ErrorConsolidationStale);
            }
        }

        public async Task<T> StartAsync<T>(IReadOnlyList<MemoryRecord> sources, bool modelRequest,
            Func<Task<T>> begin, CancellationToken ct)
        {
            Task<T>? pending = null;
            await desk.binding.AtBoundary(() =>
            {
                lock (desk.sync)
                {
                    Check(sources, modelRequest, ct);
                    if (modelRequest) group?.Commit();
                    pending = begin();
                }
            }, ct).ConfigureAwait(false);
            return await (pending ?? throw new DeskError("DENIED")).ConfigureAwait(false);
        }
    }
}
