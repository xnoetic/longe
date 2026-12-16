using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Expedition.Definitions;
using Longe.Storage;

namespace Longe.Expedition.Logbook;

/// <summary>
/// <see cref="IExpeditionCampStore"/> 的权威宿主实现：
/// 管理营地 v2 布局同步、玩家演出与音效偏好、封闭蓝图库/官方与扩展模板以及 AI 施工建议流水线。
/// </summary>
public sealed class ExpeditionCampStore : IExpeditionCampStore, IAsyncDisposable, IDisposable
{
    /// <summary>驻地布局载荷 UTF-8 最大字节上限（256 KiB）。</summary>
    public const int MaxLayoutBytes = 256 * 1024;

    /// <summary>施工建议载荷 UTF-8 最大字节上限（64 KiB）。</summary>
    public const int MaxProposalBytes = 65536;

    /// <summary>layouts 域最多保留的历史修订摘要条数。</summary>
    public const int MaxLayoutHistory = 5;

    /// <summary>蓝图记录最多保留的历史版本快照条数。</summary>
    public const int MaxBlueprintHistory = 10;

    private static readonly TimeSpan PruneThrottleInterval = TimeSpan.FromMinutes(10);

    private static readonly string[] ForbiddenDangerousKeys =
    [
        "script",
        "html",
        "eval",
        "code",
        "onclick",
        "onload",
        "onerror",
        "javascript",
        "iframe",
    ];

    private static readonly string[] LayoutCollectionKeys =
    [
        "stations",
        "buildings",
        "decor",
        "decorations",
        "placements",
        "paths",
        "tiles",
        "items",
        "zones",
    ];

    private readonly ExpeditionStorage _storage;
    private readonly ExpeditionLogbookOptions _options;
    private readonly BuiltinTemplateCatalog _templateCatalog;
    private readonly TimeProvider _timeProvider;

    private readonly SemaphoreSlim _layoutGate = new(1, 1);
    private readonly SemaphoreSlim _playerGate = new(1, 1);
    private readonly SemaphoreSlim _blueprintGate = new(1, 1);
    private readonly SemaphoreSlim _proposalGate = new(1, 1);
    private DateTimeOffset _lastPruneAtUtc = DateTimeOffset.MinValue;
    private int _disposed;

    /// <summary>初始化远征营地存储服务。</summary>
    public ExpeditionCampStore(
        IStorageHub storageHub,
        ExpeditionLogbookOptions? options = null,
        IEnumerable<IExpeditionTemplateSource>? templateSources = null,
        Func<IReadOnlyList<IExpeditionTemplateSource>>? templateSourcesAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(storageHub);
        _options = options ?? new ExpeditionLogbookOptions();
        _storage = new ExpeditionStorage(storageHub, _options);
        _timeProvider = _options.TimeProvider;

        Func<IReadOnlyList<IExpeditionTemplateSource>> combinedAccessor = () =>
        {
            List<IExpeditionTemplateSource> all = [];
            if (templateSources is not null)
            {
                all.AddRange(templateSources);
            }

            if (templateSourcesAccessor is not null)
            {
                all.AddRange(templateSourcesAccessor());
            }

            return all;
        };

        _templateCatalog = new BuiltinTemplateCatalog(_options, combinedAccessor);
    }

    /// <inheritdoc />
    public async ValueTask<ExpeditionLayoutRecord?> GetLayoutAsync(
        string mode,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mode);
        TypedStorageRecord<ExpeditionLayoutRecord>? existing = await _storage.Layout
            .ReadTypedRecordAsync(ExpeditionStorage.LayoutRecordKey(mode), cancellation)
            .ConfigureAwait(false);
        return existing?.Value;
    }

    /// <inheritdoc />
    public async ValueTask<ExpeditionLayoutRecord> PutLayoutAsync(
        string mode,
        JsonElement layout,
        long? expectedRevision,
        string? updatedBy = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mode);

        if (updatedBy is not null && (updatedBy.Length > 128 || ContainsControlChar(updatedBy)))
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.LayoutInvalid,
                "Layout updatedBy must not exceed 128 characters or contain control characters.");
        }

        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(layout, ExpeditionJsonContext.Default.JsonElement);
        if (utf8.Length > MaxLayoutBytes)
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.LayoutTooLarge,
                $"Layout payload size {utf8.Length} exceeds {MaxLayoutBytes} bytes.");
        }

        if (!ValidateLayout(layout, out string? reason))
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.LayoutInvalid,
                $"Invalid v2 layout: {reason}");
        }

        JsonElement clonedLayout = layout.Clone();
        string actor = string.IsNullOrWhiteSpace(updatedBy) ? "unknown" : updatedBy.Trim();
        string recordKey = ExpeditionStorage.LayoutRecordKey(mode);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        await _layoutGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            TypedStorageRecord<ExpeditionLayoutRecord>? existing = await _storage.Layout
                .ReadTypedRecordAsync(recordKey, cancellation)
                .ConfigureAwait(false);

            ExpeditionLayoutRecord nextRecord;
            StorageExpectation expectation;

            if (existing is null)
            {
                if (expectedRevision is > 0)
                {
                    throw CreateLayoutConflict(null, expectedRevision);
                }

                nextRecord = new ExpeditionLayoutRecord(
                    Mode: mode,
                    LayoutVersion: 2,
                    Revision: 1,
                    UpdatedAt: now,
                    UpdatedBy: actor,
                    Layout: clonedLayout,
                    History: Array.Empty<ExpeditionLayoutRevisionSummary>());
                expectation = new StorageExpectation(null);
            }
            else
            {
                if (expectedRevision is null || expectedRevision.Value != existing.Value.Revision)
                {
                    throw CreateLayoutConflict(existing.Value, expectedRevision);
                }

                ExpeditionLayoutRevisionSummary prevSummary = new(
                    existing.Value.Revision,
                    existing.Value.UpdatedAt,
                    existing.Value.UpdatedBy,
                    SummarizeLayout(existing.Value.Layout));

                List<ExpeditionLayoutRevisionSummary> nextHistory = new(MaxLayoutHistory)
                {
                    prevSummary,
                };
                foreach (ExpeditionLayoutRevisionSummary oldItem in existing.Value.History)
                {
                    if (nextHistory.Count >= MaxLayoutHistory)
                    {
                        break;
                    }

                    nextHistory.Add(oldItem);
                }

                nextRecord = new ExpeditionLayoutRecord(
                    Mode: mode,
                    LayoutVersion: 2,
                    Revision: existing.Value.Revision + 1,
                    UpdatedAt: now,
                    UpdatedBy: actor,
                    Layout: clonedLayout,
                    History: nextHistory);
                expectation = new StorageExpectation(existing.Etag);
            }

            try
            {
                await _storage.Layout
                    .PutRecordAsync(recordKey, nextRecord, expectation, cancellation)
                    .ConfigureAwait(false);
                return nextRecord;
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
                TypedStorageRecord<ExpeditionLayoutRecord>? host = await _storage.Layout
                    .ReadTypedRecordAsync(recordKey, cancellation)
                    .ConfigureAwait(false);
                throw CreateLayoutConflict(host?.Value, expectedRevision, ex);
            }
        }
        finally
        {
            _layoutGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<ExpeditionPlayerRecord> GetPlayerAsync(
        string key = "display",
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (string.Equals(key, ExpeditionStorage.MedalsRecordKey, StringComparison.Ordinal))
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.PlayerInvalid,
                "Reserved internal player key '_medals' cannot be accessed through player preferences.");
        }

        TypedStorageRecord<ExpeditionPlayerRecord>? existing = await _storage.Player
            .ReadTypedRecordAsync(ExpeditionStorage.PlayerRecordKey(key), cancellation)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            return existing.Value;
        }

        return new ExpeditionPlayerRecord(
            Key: key,
            Revision: 0,
            UpdatedAt: DateTimeOffset.MinValue,
            Preferences: ExpeditionShowPreferences.Default);
    }

    /// <inheritdoc />
    public async ValueTask<ExpeditionPlayerRecord> PutPlayerAsync(
        string key,
        ExpeditionShowPreferences preferences,
        long? expectedRevision,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(preferences);
        if (string.Equals(key, ExpeditionStorage.MedalsRecordKey, StringComparison.Ordinal))
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.PlayerInvalid,
                "Reserved internal player key '_medals' cannot be modified through player preferences.");
        }

        if (!ExpeditionStorageDomains.IsValidPreferences(preferences))
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.PlayerInvalid,
                "Player preferences contain invalid level, sound toggle, or volume out of 0..100.");
        }

        string recordKey = ExpeditionStorage.PlayerRecordKey(key);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        await _playerGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            TypedStorageRecord<ExpeditionPlayerRecord>? existing = await _storage.Player
                .ReadTypedRecordAsync(recordKey, cancellation)
                .ConfigureAwait(false);

            ExpeditionPlayerRecord nextRecord;
            StorageExpectation expectation;

            if (existing is null)
            {
                if (expectedRevision is > 0)
                {
                    throw CreatePlayerConflict(null, expectedRevision);
                }

                nextRecord = new ExpeditionPlayerRecord(key, 1, now, preferences);
                expectation = new StorageExpectation(null);
            }
            else
            {
                if (expectedRevision is null || expectedRevision.Value != existing.Value.Revision)
                {
                    throw CreatePlayerConflict(existing.Value, expectedRevision);
                }

                nextRecord = new ExpeditionPlayerRecord(
                    key,
                    existing.Value.Revision + 1,
                    now,
                    preferences);
                expectation = new StorageExpectation(existing.Etag);
            }

            try
            {
                await _storage.Player
                    .PutRecordAsync(recordKey, nextRecord, expectation, cancellation)
                    .ConfigureAwait(false);
                return nextRecord;
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
                TypedStorageRecord<ExpeditionPlayerRecord>? host = await _storage.Player
                    .ReadTypedRecordAsync(recordKey, cancellation)
                    .ConfigureAwait(false);
                throw CreatePlayerConflict(host?.Value, expectedRevision, ex);
            }
        }
        finally
        {
            _playerGate.Release();
        }
    }

    /// <inheritdoc />
    public ExpeditionBlueprintValidationResult ValidateBlueprint(JsonElement rawBlueprint)
        => BlueprintValidator.Validate(rawBlueprint);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ExpeditionBlueprintTemplateEntry>> ListTemplatesAsync(
        CancellationToken cancellation = default)
        => _templateCatalog.ListVerifiedTemplatesAsync(cancellation);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ExpeditionBlueprintRecord>> ListBlueprintsAsync(
        CancellationToken cancellation = default)
    {
        await _blueprintGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            IReadOnlyList<string> keys = await _storage.Blueprints.ListRecordKeysAsync(cancellation).ConfigureAwait(false);
            List<ExpeditionBlueprintRecord> list = new(keys.Count);

            foreach (string key in keys)
            {
                TypedStorageRecord<ExpeditionStoredBlueprintRecord>? rec = await _storage.Blueprints
                    .ReadTypedRecordAsync(key, cancellation)
                    .ConfigureAwait(false);
                if (rec is not null)
                {
                    list.Add(rec.Value.ToPublicRecord());
                }
            }

            return list
                .OrderByDescending(static b => b.UpdatedAt)
                .ThenBy(static b => b.Id, StringComparer.Ordinal)
                .ToList();
        }
        finally
        {
            _blueprintGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<ExpeditionBlueprintRecord?> GetBlueprintAsync(
        string id,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await _blueprintGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            TypedStorageRecord<ExpeditionStoredBlueprintRecord>? rec = await _storage.Blueprints
                .ReadTypedRecordAsync(ExpeditionStorage.BlueprintRecordKey(id), cancellation)
                .ConfigureAwait(false);
            return rec?.Value.ToPublicRecord();
        }
        finally
        {
            _blueprintGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ExpeditionConstructionProposal>> ListProposalsAsync(
        CancellationToken cancellation = default)
    {
        await _proposalGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            List<ExpeditionConstructionProposal> all = await ReadAllProposalsInternalAsync(cancellation)
                .ConfigureAwait(false);
            return all
                .OrderByDescending(static p => p.CreatedAt)
                .ThenBy(static p => p.RequestId, StringComparer.Ordinal)
                .ToList();
        }
        finally
        {
            _proposalGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<ExpeditionBlueprintSubmitResult> SubmitProposalAsync(
        string sessionId,
        JsonElement rawPayload,
        string? requestId = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(rawPayload, ExpeditionJsonContext.Default.JsonElement);
        if (payloadBytes.Length > MaxProposalBytes)
        {
            return new ExpeditionBlueprintSubmitResult(
                null,
                "rejected-invalid",
                [new ExpeditionBlueprintValidationError("$", "blueprint-too-large")]);
        }

        if (!TryParseSubmission(
                rawPayload,
                requestId,
                out ParsedSubmission? parsed,
                out IReadOnlyList<ExpeditionBlueprintValidationError>? validationErrors))
        {
            return new ExpeditionBlueprintSubmitResult(null, "rejected-invalid", validationErrors);
        }

        string effectiveRequestId = !string.IsNullOrWhiteSpace(parsed!.RequestId)
            ? parsed.RequestId!
            : "req_" + Guid.NewGuid().ToString("N");
        string proposalKey = ExpeditionStorage.ProposalRecordKey(effectiveRequestId);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        await _proposalGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (now - _lastPruneAtUtc >= PruneThrottleInterval)
            {
                _lastPruneAtUtc = now;
                _ = await PruneExpiredRejectedLockedAsync(now, cancellation).ConfigureAwait(false);
            }

            TypedStorageRecord<ExpeditionConstructionProposal>? existing = await _storage.Construction
                .ReadTypedRecordAsync(proposalKey, cancellation)
                .ConfigureAwait(false);

            if (existing is not null)
            {
                ExpeditionConstructionProposal prev = existing.Value;
                if (prev.Action == parsed.Action
                    && string.Equals(prev.TargetBlueprintId, parsed.TargetBlueprintId, StringComparison.Ordinal)
                    && string.Equals(prev.BlueprintHash, parsed.NormalizedHash, StringComparison.Ordinal))
                {
                    return new ExpeditionBlueprintSubmitResult(
                        effectiveRequestId,
                        MapProposalStatusForReceipt(prev.Status));
                }

                throw new ExpeditionDomainException(
                    ExpeditionErrorCodes.ProposalConflict,
                    $"Proposal requestId '{effectiveRequestId}' already exists with a different payload.",
                    new JsonObject { ["requestId"] = effectiveRequestId });
            }

            List<ExpeditionConstructionProposal> allProposals = await ReadAllProposalsInternalAsync(cancellation)
                .ConfigureAwait(false);
            DateTimeOffset windowStart = now - _options.ProposalRateWindow;
            int recentCount = allProposals.Count(p =>
                string.Equals(p.SessionId, sessionId, StringComparison.Ordinal)
                && p.CreatedAt >= windowStart);

            if (recentCount >= _options.MaxProposalRatePerWindow)
            {
                throw new ExpeditionDomainException(
                    ExpeditionErrorCodes.ProposalRateLimited,
                    $"Session '{sessionId}' exceeded {_options.MaxProposalRatePerWindow} construction proposals in {_options.ProposalRateWindow.TotalSeconds:0}s.",
                    new JsonObject
                    {
                        ["sessionId"] = sessionId,
                        ["limit"] = _options.MaxProposalRatePerWindow,
                        ["windowSeconds"] = _options.ProposalRateWindow.TotalSeconds,
                    });
            }

            ExpeditionConstructionProposal proposal = new()
            {
                RequestId = effectiveRequestId,
                SessionId = sessionId,
                Action = parsed.Action,
                TargetBlueprintId = parsed.TargetBlueprintId,
                Summary = parsed.Summary,
                Blueprint = parsed.Blueprint,
                Status = ExpeditionConstructionProposalStatus.Pending,
                CreatedAt = now,
                BlueprintHash = parsed.NormalizedHash,
            };

            try
            {
                await _storage.Construction
                    .PutRecordAsync(proposalKey, proposal, new StorageExpectation(null), cancellation)
                    .ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
                TypedStorageRecord<ExpeditionConstructionProposal>? raced = await _storage.Construction
                    .ReadTypedRecordAsync(proposalKey, cancellation)
                    .ConfigureAwait(false);
                if (raced is not null
                    && raced.Value.Action == parsed.Action
                    && string.Equals(raced.Value.TargetBlueprintId, parsed.TargetBlueprintId, StringComparison.Ordinal)
                    && string.Equals(raced.Value.BlueprintHash, parsed.NormalizedHash, StringComparison.Ordinal))
                {
                    return new ExpeditionBlueprintSubmitResult(
                        effectiveRequestId,
                        MapProposalStatusForReceipt(raced.Value.Status));
                }

                throw new ExpeditionDomainException(
                    ExpeditionErrorCodes.ProposalConflict,
                    $"Concurrent conflict creating proposal '{effectiveRequestId}'.",
                    inner: ex);
            }

            return new ExpeditionBlueprintSubmitResult(effectiveRequestId, "pending-review");
        }
        finally
        {
            _proposalGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<ExpeditionBlueprintRecord?> AcceptProposalAsync(
        string requestId,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        string proposalKey = ExpeditionStorage.ProposalRecordKey(requestId);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        await _proposalGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await _blueprintGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                TypedStorageRecord<ExpeditionConstructionProposal>? existingProposal = await _storage.Construction
                    .ReadTypedRecordAsync(proposalKey, cancellation)
                    .ConfigureAwait(false);

                if (existingProposal is null)
                {
                    throw new ExpeditionDomainException(
                        ExpeditionErrorCodes.ProposalNotFound,
                        $"Construction proposal '{requestId}' was not found.");
                }

                ExpeditionConstructionProposal proposal = existingProposal.Value;
                string blueprintKey = ExpeditionStorage.BlueprintRecordKey(proposal.TargetBlueprintId);
                TypedStorageRecord<ExpeditionStoredBlueprintRecord>? existingBlueprint = await _storage.Blueprints
                    .ReadTypedRecordAsync(blueprintKey, cancellation)
                    .ConfigureAwait(false);

                if (proposal.Status == ExpeditionConstructionProposalStatus.Accepted)
                {
                    return existingBlueprint?.Value.ToPublicRecord();
                }

                if (proposal.Status == ExpeditionConstructionProposalStatus.Rejected)
                {
                    throw new ExpeditionDomainException(
                        ExpeditionErrorCodes.ProposalConflict,
                        $"Construction proposal '{requestId}' was already rejected and cannot be accepted.");
                }

                ExpeditionBlueprintRecord? landed = null;
                bool alreadyLandedBySameProposal = existingBlueprint is not null
                    && string.Equals(existingBlueprint.Value.LastAppliedProposalId, requestId, StringComparison.Ordinal);

                if (alreadyLandedBySameProposal)
                {
                    // 崩溃恢复幂等：上一次 Accept 已写入目标蓝图并记录 LastAppliedProposalId，但在更新 proposal 状态前中断；
                    // 重试时跳过重复写入 Blueprints（避免重复递增 Revision 或触发 Create 冲突），直接完成 Construction 收口。
                    landed = existingBlueprint!.Value.ToPublicRecord();
                }
                else if (proposal.Action is ExpeditionConstructionAction.Create or ExpeditionConstructionAction.Update)
                {
                    if (proposal.Blueprint is null)
                    {
                        throw new ExpeditionDomainException(
                            ExpeditionErrorCodes.BlueprintInvalid,
                            $"Proposal '{requestId}' is missing its blueprint document.");
                    }

                    ExpeditionBlueprintValidationResult recheck = BlueprintValidator.ValidateDocument(proposal.Blueprint);
                    if (!recheck.Ok)
                    {
                        throw new ExpeditionDomainException(
                            ExpeditionErrorCodes.BlueprintInvalid,
                            $"Proposal '{requestId}' failed closed blueprint re-validation.");
                    }

                    if (proposal.Action == ExpeditionConstructionAction.Create)
                    {
                        if (existingBlueprint is not null && existingBlueprint.Value.Status == ExpeditionBlueprintStatus.Confirmed)
                        {
                            throw new ExpeditionDomainException(
                                ExpeditionErrorCodes.BlueprintConflict,
                                $"Blueprint '{proposal.TargetBlueprintId}' already exists as confirmed.");
                        }
                    }
                    else
                    {
                        if (existingBlueprint is null)
                        {
                            throw new ExpeditionDomainException(
                                ExpeditionErrorCodes.ProposalNotFound,
                                $"Blueprint '{proposal.TargetBlueprintId}' was not found for update.");
                        }

                        if (existingBlueprint.Value.Status != ExpeditionBlueprintStatus.Confirmed)
                        {
                            throw new ExpeditionDomainException(
                                ExpeditionErrorCodes.BlueprintConflict,
                                $"Blueprint '{proposal.TargetBlueprintId}' is not confirmed and cannot be updated.");
                        }
                    }

                    landed = await SaveBlueprintConfirmedLockedAsync(
                            proposal.Blueprint,
                            existingBlueprint,
                            now,
                            lastAppliedProposalId: requestId,
                            cancellation)
                        .ConfigureAwait(false);
                }
                else if (proposal.Action == ExpeditionConstructionAction.Remove)
                {
                    if (existingBlueprint is null)
                    {
                        throw new ExpeditionDomainException(
                            ExpeditionErrorCodes.ProposalNotFound,
                            $"Blueprint '{proposal.TargetBlueprintId}' was not found for removal.");
                    }

                    landed = await TryRetireBlueprintLockedAsync(
                            proposal.TargetBlueprintId,
                            existingBlueprint,
                            now,
                            lastAppliedProposalId: requestId,
                            cancellation)
                        .ConfigureAwait(false);
                }

                ExpeditionConstructionProposal updatedProposal = proposal with
                {
                    Status = ExpeditionConstructionProposalStatus.Accepted,
                    DecidedAt = now,
                    LandedRevision = landed?.Revision,
                };

                try
                {
                    await _storage.Construction
                        .PutRecordAsync(
                            proposalKey,
                            updatedProposal,
                            new StorageExpectation(existingProposal.Etag),
                            cancellation)
                        .ConfigureAwait(false);
                }
                catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
                {
                    throw new ExpeditionDomainException(
                        ExpeditionErrorCodes.ProposalConflict,
                        $"Construction proposal '{requestId}' was modified concurrently.",
                        inner: ex);
                }

                return landed;
            }
            finally
            {
                _blueprintGate.Release();
            }
        }
        finally
        {
            _proposalGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<ExpeditionConstructionProposal> RejectProposalAsync(
        string requestId,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        string proposalKey = ExpeditionStorage.ProposalRecordKey(requestId);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        await _proposalGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            TypedStorageRecord<ExpeditionConstructionProposal>? existingProposal = await _storage.Construction
                .ReadTypedRecordAsync(proposalKey, cancellation)
                .ConfigureAwait(false);

            if (existingProposal is null)
            {
                throw new ExpeditionDomainException(
                    ExpeditionErrorCodes.ProposalNotFound,
                    $"Construction proposal '{requestId}' was not found.");
            }

            ExpeditionConstructionProposal proposal = existingProposal.Value;
            if (proposal.Status == ExpeditionConstructionProposalStatus.Rejected)
            {
                return proposal;
            }

            if (proposal.Status == ExpeditionConstructionProposalStatus.Accepted)
            {
                throw new ExpeditionDomainException(
                    ExpeditionErrorCodes.ProposalConflict,
                    $"Construction proposal '{requestId}' was already accepted and cannot be rejected.");
            }

            ExpeditionConstructionProposal rejected = proposal with
            {
                Status = ExpeditionConstructionProposalStatus.Rejected,
                DecidedAt = now,
                ExpiresAt = now + _options.RejectedProposalRetention,
            };

            try
            {
                await _storage.Construction
                    .PutRecordAsync(
                        proposalKey,
                        rejected,
                        new StorageExpectation(existingProposal.Etag),
                        cancellation)
                    .ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
                throw new ExpeditionDomainException(
                    ExpeditionErrorCodes.ProposalConflict,
                    $"Construction proposal '{requestId}' was modified concurrently.",
                    inner: ex);
            }

            return rejected;
        }
        finally
        {
            _proposalGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<ExpeditionBlueprintRecord> RetireBlueprintAsync(
        string blueprintId,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blueprintId);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        string key = ExpeditionStorage.BlueprintRecordKey(blueprintId);

        await _blueprintGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            TypedStorageRecord<ExpeditionStoredBlueprintRecord>? existing = await _storage.Blueprints
                .ReadTypedRecordAsync(key, cancellation)
                .ConfigureAwait(false);
            if (existing is null)
            {
                throw new ExpeditionDomainException(
                    ExpeditionErrorCodes.ProposalNotFound,
                    $"Blueprint '{blueprintId}' was not found.");
            }

            return await TryRetireBlueprintLockedAsync(blueprintId, existing, now, lastAppliedProposalId: null, cancellation)
                .ConfigureAwait(false);
        }
        finally
        {
            _blueprintGate.Release();
        }
    }

    /// <summary>清理超过 30 天保留期的终态 rejected 施工申请卡，返回已删除数量。</summary>
    public async ValueTask<int> PruneExpiredRejectedAsync(CancellationToken cancellation = default)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        await _proposalGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            _lastPruneAtUtc = now;
            return await PruneExpiredRejectedLockedAsync(now, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _proposalGate.Release();
        }
    }

    private async ValueTask<int> PruneExpiredRejectedLockedAsync(
        DateTimeOffset now,
        CancellationToken cancellation)
    {
        IReadOnlyList<string> keys = await _storage.Construction.ListRecordKeysAsync(cancellation)
            .ConfigureAwait(false);
        int removed = 0;

        foreach (string key in keys)
        {
            TypedStorageRecord<ExpeditionConstructionProposal>? rec = await _storage.Construction
                .ReadTypedRecordAsync(key, cancellation)
                .ConfigureAwait(false);
            if (rec is null)
            {
                continue;
            }

            ExpeditionConstructionProposal p = rec.Value;
            if (p.Status != ExpeditionConstructionProposalStatus.Rejected)
            {
                continue;
            }

            DateTimeOffset expiresAt = p.ExpiresAt
                ?? (p.DecidedAt ?? p.CreatedAt) + _options.RejectedProposalRetention;
            if (expiresAt <= now)
            {
                await _storage.Construction
                    .DeleteRecordAsync(key, cancellation)
                    .ConfigureAwait(false);
                removed++;
            }
        }

        return removed;
    }

    private async ValueTask<ExpeditionBlueprintRecord> SaveBlueprintConfirmedLockedAsync(
        ExpeditionBlueprintDocument document,
        TypedStorageRecord<ExpeditionStoredBlueprintRecord>? existing,
        DateTimeOffset now,
        string? lastAppliedProposalId,
        CancellationToken cancellation)
    {
        string key = ExpeditionStorage.BlueprintRecordKey(document.Id);
        ExpeditionStoredBlueprintRecord next;
        StorageExpectation expectation;

        if (existing is null)
        {
            next = new ExpeditionStoredBlueprintRecord
            {
                Id = document.Id,
                Status = ExpeditionBlueprintStatus.Confirmed,
                Revision = 1,
                UpdatedAt = now,
                Document = document,
                History = Array.Empty<ExpeditionBlueprintRevisionSnapshot>(),
                LastAppliedProposalId = lastAppliedProposalId,
            };
            expectation = new StorageExpectation(null);
        }
        else
        {
            List<ExpeditionBlueprintRevisionSnapshot> history = AppendBlueprintHistory(existing.Value);
            next = existing.Value with
            {
                Status = ExpeditionBlueprintStatus.Confirmed,
                Revision = existing.Value.Revision + 1,
                UpdatedAt = now,
                Document = document,
                History = history,
                LastAppliedProposalId = lastAppliedProposalId,
            };
            expectation = new StorageExpectation(existing.Etag);
        }

        try
        {
            await _storage.Blueprints
                .PutRecordAsync(key, next, expectation, cancellation)
                .ConfigureAwait(false);
            return next.ToPublicRecord();
        }
        catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.BlueprintConflict,
                $"Concurrent conflict saving blueprint '{document.Id}'.",
                inner: ex);
        }
    }

    private async ValueTask<ExpeditionBlueprintRecord> TryRetireBlueprintLockedAsync(
        string blueprintId,
        TypedStorageRecord<ExpeditionStoredBlueprintRecord> existing,
        DateTimeOffset now,
        string? lastAppliedProposalId,
        CancellationToken cancellation)
    {
        string key = ExpeditionStorage.BlueprintRecordKey(blueprintId);
        if (existing.Value.Status == ExpeditionBlueprintStatus.Retired)
        {
            if (lastAppliedProposalId is not null
                && !string.Equals(existing.Value.LastAppliedProposalId, lastAppliedProposalId, StringComparison.Ordinal))
            {
                ExpeditionStoredBlueprintRecord tagged = existing.Value with
                {
                    LastAppliedProposalId = lastAppliedProposalId,
                };
                try
                {
                    await _storage.Blueprints
                        .PutRecordAsync(key, tagged, new StorageExpectation(existing.Etag), cancellation)
                        .ConfigureAwait(false);
                    return tagged.ToPublicRecord();
                }
                catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
                {
                    throw new ExpeditionDomainException(
                        ExpeditionErrorCodes.BlueprintConflict,
                        $"Concurrent conflict retiring blueprint '{blueprintId}'.",
                        inner: ex);
                }
            }

            return existing.Value.ToPublicRecord();
        }

        List<ExpeditionBlueprintRevisionSnapshot> history = AppendBlueprintHistory(existing.Value);
        ExpeditionStoredBlueprintRecord retired = existing.Value with
        {
            Status = ExpeditionBlueprintStatus.Retired,
            Revision = existing.Value.Revision + 1,
            UpdatedAt = now,
            History = history,
            LastAppliedProposalId = lastAppliedProposalId,
        };

        try
        {
            await _storage.Blueprints
                .PutRecordAsync(key, retired, new StorageExpectation(existing.Etag), cancellation)
                .ConfigureAwait(false);
            return retired.ToPublicRecord();
        }
        catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.BlueprintConflict,
                $"Concurrent conflict retiring blueprint '{blueprintId}'.",
                inner: ex);
        }
    }

    private static List<ExpeditionBlueprintRevisionSnapshot> AppendBlueprintHistory(
        ExpeditionStoredBlueprintRecord current)
    {
        List<ExpeditionBlueprintRevisionSnapshot> nextHistory = new(MaxBlueprintHistory)
        {
            new ExpeditionBlueprintRevisionSnapshot(current.Revision, current.UpdatedAt, current.Document),
        };
        foreach (ExpeditionBlueprintRevisionSnapshot item in current.History)
        {
            if (nextHistory.Count >= MaxBlueprintHistory)
            {
                break;
            }

            nextHistory.Add(item);
        }

        return nextHistory;
    }

    private async ValueTask<List<ExpeditionConstructionProposal>> ReadAllProposalsInternalAsync(
        CancellationToken cancellation)
    {
        IReadOnlyList<string> keys = await _storage.Construction.ListRecordKeysAsync(cancellation)
            .ConfigureAwait(false);
        List<ExpeditionConstructionProposal> list = new(keys.Count);

        foreach (string key in keys)
        {
            TypedStorageRecord<ExpeditionConstructionProposal>? rec = await _storage.Construction
                .ReadTypedRecordAsync(key, cancellation)
                .ConfigureAwait(false);
            if (rec is not null)
            {
                list.Add(rec.Value);
            }
        }

        return list;
    }

    internal static bool ValidateLayout(JsonElement layout, out string? reason)
    {
        if (layout.ValueKind != JsonValueKind.Object)
        {
            reason = "Layout payload must be a JSON object.";
            return false;
        }

        if (!layout.TryGetProperty("version", out JsonElement versionEl)
            || versionEl.ValueKind != JsonValueKind.Number
            || !versionEl.TryGetInt32(out int version)
            || version != 2)
        {
            reason = "Layout must specify integer version == 2.";
            return false;
        }

        if (ContainsDangerousField(layout))
        {
            reason = "Layout contains forbidden script or markup fields.";
            return false;
        }

        foreach (string panKey in (ReadOnlySpan<string>)["panX", "panY"])
        {
            if (layout.TryGetProperty(panKey, out JsonElement panEl)
                && !IsValidFiniteRange(panEl, -100_000.0, 100_000.0))
            {
                reason = $"Layout '{panKey}' must be a finite number in [-100000, 100000].";
                return false;
            }
        }

        if (layout.TryGetProperty("zoom", out JsonElement zoomEl)
            && !IsValidFiniteRange(zoomEl, 0.1, 10.0))
        {
            reason = "Layout 'zoom' must be a finite number in [0.1, 10].";
            return false;
        }

        foreach (string key in LayoutCollectionKeys)
        {
            if (!layout.TryGetProperty(key, out JsonElement coll) || coll.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (coll.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            {
                reason = $"Layout property '{key}' must be an array or object.";
                return false;
            }

            if (coll.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in coll.EnumerateArray())
                {
                    if (!ValidateLayoutEntryCoordinates(item, out reason))
                    {
                        return false;
                    }
                }
            }
        }

        reason = null;
        return true;
    }

    private static bool ValidateLayoutEntryCoordinates(JsonElement item, out string? reason)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            reason = null;
            return true;
        }

        foreach (string coord in (ReadOnlySpan<string>)["x", "y", "col", "row"])
        {
            if (item.TryGetProperty(coord, out JsonElement el) && el.ValueKind != JsonValueKind.Null)
            {
                if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out double d) || !double.IsFinite(d))
                {
                    reason = $"Layout coordinate '{coord}' must be a finite number.";
                    return false;
                }
            }
        }

        foreach (string dim in (ReadOnlySpan<string>)["w", "h", "width", "height"])
        {
            if (item.TryGetProperty(dim, out JsonElement el) && el.ValueKind != JsonValueKind.Null)
            {
                if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out double d) || !double.IsFinite(d) || d <= 0)
                {
                    reason = $"Layout size '{dim}' must be a positive finite number.";
                    return false;
                }
            }
        }

        reason = null;
        return true;
    }

    private static bool ContainsDangerousField(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    foreach (string forbidden in ForbiddenDangerousKeys)
                    {
                        if (prop.Name.Equals(forbidden, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }

                    if (ContainsDangerousField(prop.Value))
                    {
                        return true;
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (ContainsDangerousField(item))
                    {
                        return true;
                    }
                }

                break;
        }

        return false;
    }

    private static string SummarizeLayout(JsonElement layout)
    {
        int totalItems = 0;
        foreach (string key in (ReadOnlySpan<string>)["decor", "decorations", "stations", "buildings", "placements", "items"])
        {
            if (layout.TryGetProperty(key, out JsonElement el))
            {
                if (el.ValueKind == JsonValueKind.Array)
                {
                    totalItems += el.GetArrayLength();
                }
                else if (el.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty _ in el.EnumerateObject())
                    {
                        totalItems++;
                    }
                }
            }
        }

        return $"v2 items={totalItems}";
    }

    private sealed record ParsedSubmission(
        ExpeditionConstructionAction Action,
        string TargetBlueprintId,
        string Summary,
        ExpeditionBlueprintDocument? Blueprint,
        string NormalizedHash,
        string? RequestId);

    private static bool TryParseSubmission(
        JsonElement rawPayload,
        string? explicitRequestId,
        out ParsedSubmission? parsed,
        out IReadOnlyList<ExpeditionBlueprintValidationError>? errors)
    {
        if (rawPayload.ValueKind != JsonValueKind.Object)
        {
            parsed = null;
            errors = [new("$", "not-an-object")];
            return false;
        }

        bool isEnvelope = rawPayload.TryGetProperty("action", out _)
            || rawPayload.TryGetProperty("targetBlueprintId", out _)
            || rawPayload.TryGetProperty("blueprint", out _);

        if (!isEnvelope)
        {
            ExpeditionBlueprintValidationResult directResult = BlueprintValidator.Validate(rawPayload);
            if (!directResult.Ok)
            {
                parsed = null;
                errors = directResult.Errors;
                return false;
            }

            (ExpeditionBlueprintDocument doc, string hash) = BlueprintValidator.NormalizeAndHash(rawPayload);
            parsed = new ParsedSubmission(
                ExpeditionConstructionAction.Create,
                doc.Id,
                BuildFactualSummary(ExpeditionConstructionAction.Create, doc.Id, doc),
                doc,
                hash,
                explicitRequestId);
            errors = null;
            return true;
        }

        List<ExpeditionBlueprintValidationError> envelopeErrors = [];
        foreach (JsonProperty prop in rawPayload.EnumerateObject())
        {
            if (prop.Name is not ("action" or "targetBlueprintId" or "summary" or "blueprint" or "requestId"))
            {
                envelopeErrors.Add(new($"$.{prop.Name}", "unknown-field"));
            }
        }

        if (envelopeErrors.Count > 0)
        {
            parsed = null;
            errors = envelopeErrors;
            return false;
        }

        ExpeditionConstructionAction action = ExpeditionConstructionAction.Create;
        if (rawPayload.TryGetProperty("action", out JsonElement actionEl))
        {
            if (actionEl.ValueKind != JsonValueKind.String
                || !TryParseAction(actionEl.GetString(), out action))
            {
                parsed = null;
                errors = [new("$.action", "invalid-action")];
                return false;
            }
        }

        string? resolvedRequestId = explicitRequestId;
        if (string.IsNullOrWhiteSpace(resolvedRequestId)
            && rawPayload.TryGetProperty("requestId", out JsonElement reqEl)
            && reqEl.ValueKind == JsonValueKind.String)
        {
            resolvedRequestId = reqEl.GetString();
        }

        string? targetId = null;
        if (rawPayload.TryGetProperty("targetBlueprintId", out JsonElement targetEl)
            && targetEl.ValueKind != JsonValueKind.Null)
        {
            if (targetEl.ValueKind != JsonValueKind.String
                || targetEl.GetString() is not { } tid
                || !BlueprintValidator.IsValidReverseDnsId(tid))
            {
                parsed = null;
                errors = [new("$.targetBlueprintId", "invalid-id")];
                return false;
            }

            targetId = tid;
        }

        string? callerSummary = null;
        if (rawPayload.TryGetProperty("summary", out JsonElement sumEl)
            && sumEl.ValueKind == JsonValueKind.String)
        {
            string? s = sumEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s))
            {
                callerSummary = s.Length > 200 ? s[..200] : s;
            }
        }

        if (action == ExpeditionConstructionAction.Remove)
        {
            if (string.IsNullOrWhiteSpace(targetId))
            {
                parsed = null;
                errors = [new("$.targetBlueprintId", "missing-target-id")];
                return false;
            }

            string removeHash = ExpeditionStorage.Sha256Hex("remove:" + targetId);
            parsed = new ParsedSubmission(
                action,
                targetId,
                callerSummary ?? BuildFactualSummary(action, targetId, null),
                null,
                removeHash,
                resolvedRequestId);
            errors = null;
            return true;
        }

        if (!rawPayload.TryGetProperty("blueprint", out JsonElement bpEl)
            || bpEl.ValueKind != JsonValueKind.Object)
        {
            parsed = null;
            errors = [new("$.blueprint", "missing-blueprint")];
            return false;
        }

        ExpeditionBlueprintValidationResult bpValidation = BlueprintValidator.Validate(bpEl);
        if (!bpValidation.Ok)
        {
            parsed = null;
            errors = bpValidation.Errors;
            return false;
        }

        (ExpeditionBlueprintDocument normalizedDoc, string bpHash) = BlueprintValidator.NormalizeAndHash(bpEl);
        if (targetId is not null && !string.Equals(targetId, normalizedDoc.Id, StringComparison.Ordinal))
        {
            parsed = null;
            errors = [new("$.targetBlueprintId", "target-id-mismatch")];
            return false;
        }

        string effectiveTarget = targetId ?? normalizedDoc.Id;
        parsed = new ParsedSubmission(
            action,
            effectiveTarget,
            callerSummary ?? BuildFactualSummary(action, effectiveTarget, normalizedDoc),
            normalizedDoc,
            bpHash,
            resolvedRequestId);
        errors = null;
        return true;
    }

    private static bool TryParseAction(string? value, out ExpeditionConstructionAction action)
    {
        switch (value)
        {
            case "create":
                action = ExpeditionConstructionAction.Create;
                return true;
            case "update":
                action = ExpeditionConstructionAction.Update;
                return true;
            case "remove":
                action = ExpeditionConstructionAction.Remove;
                return true;
            default:
                action = default;
                return false;
        }
    }

    private static string BuildFactualSummary(
        ExpeditionConstructionAction action,
        string targetId,
        ExpeditionBlueprintDocument? doc)
    {
        if (action == ExpeditionConstructionAction.Remove || doc is null)
        {
            return $"remove blueprint '{targetId}'";
        }

        return $"{action.ToString().ToLowerInvariant()} {doc.Kind.ToString().ToLowerInvariant()} '{doc.Name}' ({doc.Parts.Count} parts)";
    }

    private static string MapProposalStatusForReceipt(ExpeditionConstructionProposalStatus status) => status switch
    {
        ExpeditionConstructionProposalStatus.Pending => "pending-review",
        ExpeditionConstructionProposalStatus.Accepted => "accepted",
        ExpeditionConstructionProposalStatus.Rejected => "rejected",
        _ => "pending-review",
    };

    private static ExpeditionDomainException CreateLayoutConflict(
        ExpeditionLayoutRecord? host,
        long? expectedRevision,
        Exception? inner = null)
    {
        JsonObject details = new()
        {
            ["expectedRevision"] = expectedRevision,
            ["revision"] = host?.Revision ?? 0,
            ["updatedAt"] = host?.UpdatedAt,
            ["updatedBy"] = host?.UpdatedBy,
        };
        return new ExpeditionDomainException(
            ExpeditionErrorCodes.LayoutConflict,
            $"Layout CAS conflict: expected revision {expectedRevision?.ToString() ?? "null"}, host has {host?.Revision ?? 0}.",
            details,
            inner);
    }

    private static ExpeditionDomainException CreatePlayerConflict(
        ExpeditionPlayerRecord? host,
        long? expectedRevision,
        Exception? inner = null)
    {
        JsonObject details = new()
        {
            ["expectedRevision"] = expectedRevision,
            ["revision"] = host?.Revision ?? 0,
            ["updatedAt"] = host?.UpdatedAt,
        };
        return new ExpeditionDomainException(
            ExpeditionErrorCodes.PlayerConflict,
            $"Player preferences CAS conflict: expected revision {expectedRevision?.ToString() ?? "null"}, host has {host?.Revision ?? 0}.",
            details,
            inner);
    }

    private static bool IsValidFiniteRange(JsonElement element, double min, double max)
        => element.ValueKind == JsonValueKind.Number
           && element.TryGetDouble(out double value)
           && double.IsFinite(value)
           && value >= min
           && value <= max;

    private static bool ContainsControlChar(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await DrainAndDisposeGateAsync(_proposalGate).ConfigureAwait(false);
        await DrainAndDisposeGateAsync(_blueprintGate).ConfigureAwait(false);
        await DrainAndDisposeGateAsync(_layoutGate).ConfigureAwait(false);
        await DrainAndDisposeGateAsync(_playerGate).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _layoutGate.Dispose();
        _playerGate.Dispose();
        _blueprintGate.Dispose();
        _proposalGate.Dispose();
    }

    private static async ValueTask DrainAndDisposeGateAsync(SemaphoreSlim gate)
    {
        bool entered = false;
        try
        {
            entered = await gate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        finally
        {
            if (entered)
            {
                try
                {
                    gate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            try
            {
                gate.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
