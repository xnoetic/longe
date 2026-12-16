using Longe.Novel.Core;

namespace LongePlugins.NovelCore;

public sealed partial class LocalNovelStore
{
    /// <summary>三轴判定的三值结果：未知一律保守排除，绝不当作命中。</summary>
    private enum AxisVerdict
    {
        Match,
        NoMatch,
        Unknown,
    }

    // ---------- 档案：实体与关系 ----------

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<StoryEntity>> ListEntitiesAsync(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        var entities = await WithReadAsync(
                bookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, branchId);
                    if (branch is null)
                    {
                        return (IReadOnlyList<StoryEntity>)null!;
                    }

                    return branch.Entities.Values
                        .OrderBy(e => e.EntityId, StringComparer.Ordinal)
                        .ToList();
                },
                cancellation)
            .ConfigureAwait(false);
        return entities ?? [];
    }

    /// <inheritdoc />
    public async ValueTask<StoryEntity?> GetEntityAsync(
        string bookId,
        string branchId,
        string entityId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        var entity = await WithReadAsync(
                bookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, branchId);
                    return branch is not null && branch.Entities.TryGetValue(entityId, out var found) ? found : null;
                },
                cancellation)
            .ConfigureAwait(false);
        return entity;
    }

    /// <inheritdoc />
    public async ValueTask<StoryEntity> UpsertEntityAsync(
        string bookId,
        string branchId,
        StoryEntity entity,
        long? expectedRevision,
        string requestId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(entity);
        using var admission = EnterCall();
        ValidateScopeActor(scope, actor);
        RejectRequestId(requestId);
        RequireValidId(entity.EntityId, "entityId");
        // 写路径规格化：旧客户端不带版本时盖上当前版本，版本过高立即 fail closed。
        entity = NovelArchiveSchema.Migrate(entity);
        NovelArchiveSchema.Validate(entity);

        var runtime = await OpenBookAsync(bookId, scope, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "作品不存在或无权访问");
        var payloadHash = NovelJson.Hash(new { bookId, branchId, entity, expectedRevision, requestId, ActorId = actor.Id });
        JournalRecord? committed = null;
        var outcome = await RunPlannedAsync(
                runtime,
                requestId,
                payloadHash,
                () => PlanEntityUpsert(runtime, branchId, entity, expectedRevision, requestId, actor),
                cancellation,
                notifyBranchId: branchId,
                onCommitted: record => committed = record)
            .ConfigureAwait(false);
        if (outcome.Status != NovelCommitStatus.Committed)
        {
            throw ToException(outcome, "实体 upsert 未提交");
        }

        // 返回该请求原本写入的修订（重放旧请求返回旧值，而不是当前最新值）。
        return committed!.Entities[0];
    }

    private PlanOutcome PlanEntityUpsert(
        NovelBookRuntime runtime,
        string branchId,
        StoryEntity entity,
        long? expectedRevision,
        string requestId,
        NovelActor actor)
    {
        var branch = ResolveBranch(runtime, branchId)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "分支不存在");
        if (entity.DocumentId is { } documentId && !branch.Documents.ContainsKey(documentId))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "实体的设定文档不存在");
        }

        branch.Entities.TryGetValue(entity.EntityId, out var existing);
        long revision;
        if (existing is null)
        {
            if (expectedRevision is { } expected && expected != 0)
            {
                return new PlanOutcome
                {
                    Failure = Conflict(NovelErrorCodes.StaleRevision, "实体不存在但声明了期望修订", runtime, branchId),
                };
            }

            revision = 1;
        }
        else
        {
            if (expectedRevision != existing.Revision)
            {
                return new PlanOutcome
                {
                    Failure = Conflict(NovelErrorCodes.StaleRevision, "实体修订 CAS 不符", runtime, branchId),
                };
            }

            revision = existing.Revision + 1;
        }

        var now = _time.GetUtcNow();
        var txId = NewTransactionId();
        var record = new JournalRecord
        {
            TxId = txId,
            Type = "archive.entity",
            RequestId = requestId,
            ActorId = actor.Id,
            At = now,
            BookRevision = runtime.BookRevision + 1,
            BranchRevision = branch.Revision + 1,
            BranchId = branchId,
        };
        record.Entities.Add(entity with
        {
            Revision = revision,
            RecordedAt = entity.RecordedAt ?? existing?.RecordedAt ?? now,
        });
        record.Receipt = EmptyReceipt(runtime, branch, txId, requestId, branch.Revision + 1, branch.OutboxSequence);
        return new PlanOutcome { Record = record };
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<StoryRelationship>> ListRelationshipsAsync(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        string? entityId = null,
        CancellationToken cancellation = default)
    {
        var relationships = await WithReadAsync(
                bookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, branchId);
                    if (branch is null)
                    {
                        return (IReadOnlyList<StoryRelationship>)null!;
                    }

                    return branch.Relationships.Values
                        .Where(r => entityId is null
                            || string.Equals(r.FromEntityId, entityId, StringComparison.Ordinal)
                            || string.Equals(r.ToEntityId, entityId, StringComparison.Ordinal))
                        .OrderBy(r => r.RelationshipId, StringComparer.Ordinal)
                        .ToList();
                },
                cancellation)
            .ConfigureAwait(false);
        return relationships ?? [];
    }

    /// <inheritdoc />
    public async ValueTask<StoryRelationship> UpsertRelationshipAsync(
        string bookId,
        string branchId,
        StoryRelationship relationship,
        long? expectedRevision,
        string requestId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(relationship);
        using var admission = EnterCall();
        ValidateScopeActor(scope, actor);
        RejectRequestId(requestId);
        RequireValidId(relationship.RelationshipId, "relationshipId");
        RequireValidId(relationship.FromEntityId, "fromEntityId");
        RequireValidId(relationship.ToEntityId, "toEntityId");
        ValidateRelationshipShape(relationship);

        var runtime = await OpenBookAsync(bookId, scope, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "作品不存在或无权访问");
        var payloadHash = NovelJson.Hash(new { bookId, branchId, relationship, expectedRevision, requestId, ActorId = actor.Id });
        JournalRecord? committed = null;
        var outcome = await RunPlannedAsync(
                runtime,
                requestId,
                payloadHash,
                () => PlanRelationshipUpsert(runtime, branchId, relationship, expectedRevision, requestId, actor),
                cancellation,
                notifyBranchId: branchId,
                onCommitted: record => committed = record)
            .ConfigureAwait(false);
        if (outcome.Status != NovelCommitStatus.Committed)
        {
            throw ToException(outcome, "关系 upsert 未提交");
        }

        return committed!.Relationships[0];
    }

    private PlanOutcome PlanRelationshipUpsert(
        NovelBookRuntime runtime,
        string branchId,
        StoryRelationship relationship,
        long? expectedRevision,
        string requestId,
        NovelActor actor)
    {
        var branch = ResolveBranch(runtime, branchId)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "分支不存在");
        if (!branch.Entities.ContainsKey(relationship.FromEntityId)
            || !branch.Entities.ContainsKey(relationship.ToEntityId))
        {
            return new PlanOutcome
            {
                Failure = Conflict(NovelErrorCodes.NotFound, "关系端点实体不存在", runtime, branchId),
            };
        }

        branch.Relationships.TryGetValue(relationship.RelationshipId, out var existing);
        long revision;
        if (existing is null)
        {
            if (expectedRevision is { } expected && expected != 0)
            {
                return new PlanOutcome { Failure = Conflict(NovelErrorCodes.StaleRevision, "关系不存在但声明了期望修订", runtime, branchId) };
            }

            revision = 1;
        }
        else
        {
            if (expectedRevision != existing.Revision)
            {
                return new PlanOutcome { Failure = Conflict(NovelErrorCodes.StaleRevision, "关系修订 CAS 不符", runtime, branchId) };
            }

            revision = existing.Revision + 1;
        }

        var now = _time.GetUtcNow();
        var txId = NewTransactionId();
        var record = new JournalRecord
        {
            TxId = txId,
            Type = "archive.relationship",
            RequestId = requestId,
            ActorId = actor.Id,
            At = now,
            BookRevision = runtime.BookRevision + 1,
            BranchRevision = branch.Revision + 1,
            BranchId = branchId,
        };
        record.Relationships.Add(relationship with { Revision = revision, BranchId = branchId });
        record.Receipt = EmptyReceipt(runtime, branch, txId, requestId, branch.Revision + 1, branch.OutboxSequence);
        return new PlanOutcome { Record = record };
    }

    // ---------- 档案：断言查询（三轴严格区分） ----------

    /// <inheritdoc />
    public async ValueTask<StoryClaimQueryResult> QueryClaimsAsync(
        StoryClaimQuery query,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Max(1, Math.Min(query.Limit, 1000));
        var result = await WithReadAsync(
                query.Snapshot.BookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, query.Snapshot.BranchId);
                    if (branch is null)
                    {
                        return new StoryClaimQueryResult([], [], Complete: false);
                    }

                    VerifyGenuineSnapshot(runtime, branch, query.Snapshot);

                    var claims = new List<StoryClaim>();
                    var unresolved = new List<string>();
                    var truncated = false;
                    // 按固定快照读断言语义：候选版本 = 输入向量与该快照匹配的版本（派生完成时刻不影响可见性），
                    // 作者决策/撤回额外要求发生在该分支修订之前。不遍历当前字典，避免未来来源与晚到决策混入。
                    foreach (var claim in ClaimsAt(branch, query.Snapshot)
                                 .OrderBy(c => c.ClaimId, StringComparer.Ordinal))
                    {
                        if (!string.Equals(claim.BranchId, branch.BranchId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (query.EntityId is not null
                            && !string.Equals(claim.SubjectEntityId, query.EntityId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (query.Kinds is { Count: > 0 } kinds && !kinds.Contains(claim.Kind))
                        {
                            continue;
                        }

                        if (query.Statuses is { Count: > 0 } statuses && !statuses.Contains(claim.Status))
                        {
                            continue;
                        }

                        if (TimeVerdict(claim.StoryTime, query.At) != AxisVerdict.Match)
                        {
                            continue;
                        }

                        if (RevealVerdict(claim.Reveal, query.Snapshot.Structure, query.RevealBoundary) != AxisVerdict.Match)
                        {
                            continue;
                        }

                        if (KnowledgeVerdict(claim, query.KnowledgeActorId, query.At) != AxisVerdict.Match)
                        {
                            continue;
                        }

                        if (PinnedSources(runtime, branch, claim.Sources, query.Snapshot) is not null)
                        {
                            // 来源在快照修订上失效（原文被改写/块被删/区间越界）：显式 unresolved，
                            // 绝不把旧证据当作当前事实；旧快照仍按当时的原文判定为有效。
                            unresolved.Add(claim.ClaimId);
                            continue;
                        }

                        if (claims.Count >= limit)
                        {
                            // 还有命中的断言没被返回：扫描范围被截断，不能宣称完整。
                            truncated = true;
                            continue;
                        }

                        claims.Add(claim);
                    }

                    // 完整 = 未被截断 + 每个快照文档在该修订上被同一 extractor 版本完整覆盖到块级
                    // （空索引、只处理部分块、旧修订水位都不得宣称完整）。
                    var complete = !truncated && HasFullCoverage(runtime, branch, query.Snapshot.DocumentRevisions);
                    return new StoryClaimQueryResult(claims, unresolved, complete);
                },
                cancellation)
            .ConfigureAwait(false);
        return result ?? new StoryClaimQueryResult([], [], Complete: false);
    }

    /// <summary>
    /// 对给定快照生效的断言语义。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>可见性按来源向量判定，不按写入时刻：</b>一条断言版本的来源引用必须落在快照的文档向量内
    /// （<c>source.Revision ≤ snapshot.DocumentRevisions[source.DocumentId]</c>，且文档在快照里存在）。
    /// 于是“派生完成得比快照晚、但输入严格等于该快照”的延迟派生仍然可查（N04 当前快照场景），
    /// 而依据改稿后新来源的后续版本不会遮蔽旧快照原有的证据，历史输入也不会混入未来稿。
    /// </para>
    /// <para>
    /// <b>作者决策与撤回是权威时间线上的事件：</b>它们额外要求写入修订不晚于快照修订，
    /// 所以旧快照读不到后来的决策；无来源的版本（撤回后清空来源）同样按时间线处理。
    /// </para>
    /// </remarks>
    private static IEnumerable<StoryClaim> ClaimsAt(NovelBranchRuntime branch, NovelSnapshot snapshot)
    {
        foreach (var versions in branch.ClaimHistory.Values)
        {
            ClaimVersion? selected = null;
            foreach (var version in versions)
            {
                if (!VisibleAt(version, snapshot))
                {
                    continue;
                }

                selected = version;
            }

            if (selected is not null)
            {
                yield return selected.Claim;
            }
        }
    }

    private static bool VisibleAt(ClaimVersion version, NovelSnapshot snapshot)
    {
        if (version.Claim.Sources is not { Count: > 0 })
        {
            // 无来源（如撤回后清空）或无法定位的版本按时间线处理，不当成“任何快照都成立”。
            return version.BranchRevision <= snapshot.Revision;
        }

        if (version.AuthorityDecision && version.BranchRevision > snapshot.Revision)
        {
            return false;
        }

        foreach (var source in version.Claim.Sources)
        {
            if (source.Revision <= 0
                || !snapshot.DocumentRevisions.TryGetValue(source.DocumentId, out var pinned)
                || source.Revision > pinned)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 覆盖率判定：存在某个 extractor 版本，对快照内**每个**文档的**该修订**都有块级完整覆盖
    /// （没有待处理块，且该修订上的所有块都被声明为已处理）。
    /// </summary>
    /// <remarks>
    /// 水位不能跨版本混算，也不能用更新修订的覆盖替代旧修订：只有精确 (document, extractor, revision)
    /// 单元才算数；只处理了一个块、或把 pending 留空却不声明全部块，都判为不完整。
    /// </remarks>
    private bool HasFullCoverage(
        NovelBookRuntime runtime,
        NovelBranchRuntime branch,
        IReadOnlyDictionary<string, long> vector)
    {
        if (vector.Count == 0)
        {
            return false;
        }

        foreach (var extractorVersion in branch.Coverage.Values
                     .Select(c => c.ExtractorVersion)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(v => v, StringComparer.Ordinal))
        {
            var complete = true;
            foreach (var pair in vector)
            {
                var blockIds = BlockIdsAt(runtime, branch, pair.Key, pair.Value);
                if (blockIds is null
                    || !branch.Coverage.TryGetValue(CoverageKey(pair.Key, extractorVersion, pair.Value), out var coverage)
                    || coverage.PendingBlockIds.Count > 0
                    || blockIds.Any(id => !coverage.IndexedBlockIds.Contains(id)))
                {
                    complete = false;
                    break;
                }
            }

            if (complete)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>某文档某修订上的块 id 集合（历史修订读不可变内容）。</summary>
    private HashSet<string>? BlockIdsAt(NovelBookRuntime runtime, NovelBranchRuntime branch, string documentId, long revision)
    {
        if (!branch.Documents.TryGetValue(documentId, out var document))
        {
            return null;
        }

        if (document.Revision == revision)
        {
            return document.Blocks.Select(b => b.BlockId).ToHashSet(StringComparer.Ordinal);
        }

        if (!document.RevisionMeta.TryGetValue(revision, out var meta))
        {
            return null;
        }

        return ReadContent(runtime, meta.ContentHash).Blocks
            .Select(b => b.BlockId)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// 故事时点判定：只承认可证明的顺序（同一事件、显式 before/after 关系、标签相等）。
    /// 两个不同事件之间没有显式顺序即视为未知，按保守排除处理；章序/数组下标不当作世界时间。
    /// </summary>
    private static AxisVerdict TimeVerdict(StoryTime? claimTime, StoryTime? queryAt)
    {
        if (queryAt is null)
        {
            return AxisVerdict.Match;
        }

        if (claimTime is null || claimTime.Kind == StoryTimeKind.Unknown)
        {
            return AxisVerdict.Unknown;
        }

        if (claimTime.Label is { } label && queryAt.Label is { } queryLabel)
        {
            return string.Equals(label, queryLabel, StringComparison.Ordinal) ? AxisVerdict.Match : AxisVerdict.NoMatch;
        }

        if (queryAt.Kind != StoryTimeKind.Event || queryAt.EventId is not { } queryEvent)
        {
            return AxisVerdict.Unknown;
        }

        // 断言自身声明的顺序：早于查询点 ⇒ 已成立；晚于查询点 ⇒ 尚未发生。
        if (ContainsId(claimTime.BeforeEventIds, queryEvent))
        {
            return AxisVerdict.Match;
        }

        if (ContainsId(claimTime.AfterEventIds, queryEvent))
        {
            return AxisVerdict.NoMatch;
        }

        if (string.Equals(claimTime.EventId, queryEvent, StringComparison.Ordinal))
        {
            return AxisVerdict.Match;
        }

        if (string.Equals(claimTime.StartEventId, queryEvent, StringComparison.Ordinal)
            || string.Equals(claimTime.EndEventId, queryEvent, StringComparison.Ordinal))
        {
            return AxisVerdict.Match;
        }

        // 查询点自己声明“在某事件之后/之前”：可反推断言的相对位置。
        if (ContainsId(queryAt.AfterEventIds, claimTime.EventId))
        {
            return AxisVerdict.Match;
        }

        if (ContainsId(queryAt.BeforeEventIds, claimTime.EventId))
        {
            return AxisVerdict.NoMatch;
        }

        return AxisVerdict.Unknown;
    }

    private static bool ContainsId(IReadOnlyList<string>? ids, string? id)
        => id is not null && ids is not null && ids.Contains(id, StringComparer.Ordinal);

    /// <summary>
    /// 读者获知边界：按结构阅读位置（章内场景序）比较，不只看章；粒度也要满足
    /// （线索边界不放行“明确获知”）。位置不可判定时保守排除。
    /// </summary>
    private static AxisVerdict RevealVerdict(
        NovelReaderReveal? reveal,
        IReadOnlyList<NovelStructureNode> structure,
        NovelReaderReveal? boundary)
    {
        if (boundary is null)
        {
            return AxisVerdict.Match;
        }

        if (reveal is null)
        {
            // 没有标注读者位置的断言不再默认“全书可见”。
            return AxisVerdict.NoMatch;
        }

        var revealPosition = ReadingPositionOf(structure, reveal.SceneNodeId ?? reveal.ChapterNodeId);
        var boundaryPosition = ReadingPositionOf(structure, boundary.SceneNodeId ?? boundary.ChapterNodeId);
        if (revealPosition is null || boundaryPosition is null)
        {
            return AxisVerdict.Unknown;
        }

        if (revealPosition.ChapterIndex != boundaryPosition.ChapterIndex)
        {
            return revealPosition.ChapterIndex < boundaryPosition.ChapterIndex
                ? AxisVerdict.Match
                : AxisVerdict.NoMatch;
        }

        if (boundaryPosition.SceneIndex is null)
        {
            // 章级边界覆盖本章全部场景。
            return GranularityAllows(reveal.Granularity, boundary.Granularity) ? AxisVerdict.Match : AxisVerdict.NoMatch;
        }

        if (revealPosition.SceneIndex is null)
        {
            // 章级获知在场景级边界内位置不可判定：保守排除。
            return AxisVerdict.Unknown;
        }

        if (revealPosition.SceneIndex != boundaryPosition.SceneIndex)
        {
            return revealPosition.SceneIndex < boundaryPosition.SceneIndex
                ? AxisVerdict.Match
                : AxisVerdict.NoMatch;
        }

        return GranularityAllows(reveal.Granularity, boundary.Granularity) ? AxisVerdict.Match : AxisVerdict.NoMatch;
    }

    private static bool GranularityAllows(NovelRevealGranularity reveal, NovelRevealGranularity boundary)
        => reveal <= boundary;

    private sealed record ReadingPosition(int ChapterIndex, int? SceneIndex);

    private static ReadingPosition? ReadingPositionOf(IReadOnlyList<NovelStructureNode> structure, string? nodeId)
    {
        if (nodeId is null)
        {
            return null;
        }

        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < structure.Count; i++)
        {
            index[structure[i].NodeId] = i;
        }

        if (!index.TryGetValue(nodeId, out var position))
        {
            return null;
        }

        var node = structure[position];
        var sceneIndex = node.Kind == NovelStructureNodeKind.Scene ? position : (int?)null;
        var current = node;
        var guard = 0;
        while (current.Kind != NovelStructureNodeKind.Chapter && guard++ < 64)
        {
            if (current.ParentId is not { } parent || !index.TryGetValue(parent, out var parentPosition))
            {
                return null;
            }

            current = structure[parentPosition];
        }

        return current.Kind == NovelStructureNodeKind.Chapter
            ? new ReadingPosition(index[current.NodeId], sceneIndex)
            : null;
    }

    /// <summary>
    /// 角色知情：只看该角色自己的知情记录，按最后一条适用记录裁决；
    /// forgotten/unaware 明确排除，记录缺失不默认全知，时间未知保守排除。
    /// </summary>
    private static AxisVerdict KnowledgeVerdict(StoryClaim claim, string? actorEntityId, StoryTime? queryAt)
    {
        if (actorEntityId is null)
        {
            return AxisVerdict.Match;
        }

        var entries = claim.Knowledge?
            .Where(k => string.Equals(k.ActorEntityId, actorEntityId, StringComparison.Ordinal))
            .ToList();
        if (entries is not { Count: > 0 })
        {
            return AxisVerdict.NoMatch;
        }

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            var applies = TimeVerdict(entry.StoryTime, queryAt);
            if (applies == AxisVerdict.NoMatch)
            {
                continue;
            }

            if (applies == AxisVerdict.Unknown)
            {
                return AxisVerdict.Unknown;
            }

            return entry.State switch
            {
                NovelKnowledgeState.Knows or NovelKnowledgeState.Suspects or NovelKnowledgeState.Misbelieves
                    => AxisVerdict.Match,
                NovelKnowledgeState.Forgotten or NovelKnowledgeState.Unaware => AxisVerdict.NoMatch,
                _ => AxisVerdict.Unknown,
            };
        }

        return AxisVerdict.NoMatch;
    }

    // ---------- 档案：作者决策 ----------

    /// <inheritdoc />
    public async ValueTask<StoryClaim> DecideClaimAsync(
        StoryClaimDecision decision,
        long expectedRevision,
        string requestId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(decision);
        using var admission = EnterCall();
        ValidateScopeActor(scope, actor);
        if (actor.Kind != NovelActorKind.Human)
        {
            throw new NovelException(NovelErrorCodes.Forbidden, "只有作者本人可以决策断言");
        }

        if (!Enum.IsDefined(decision.Kind))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "未知的断言决策种类");
        }

        RejectRequestId(requestId);
        var runtime = await OpenBookAsync(decision.BookId, scope, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "作品不存在或无权访问");
        var payloadHash = NovelJson.Hash(new { decision, expectedRevision, requestId, ActorId = actor.Id });
        JournalRecord? committed = null;
        var outcome = await RunPlannedAsync(
                runtime,
                requestId,
                payloadHash,
                () => PlanClaimDecision(runtime, decision, expectedRevision, requestId, actor),
                cancellation,
                notifyBranchId: decision.BranchId,
                onCommitted: record => committed = record)
            .ConfigureAwait(false);
        if (outcome.Status != NovelCommitStatus.Committed)
        {
            throw ToException(outcome, "断言决策未提交");
        }

        return committed!.Claims[0];
    }

    private PlanOutcome PlanClaimDecision(
        NovelBookRuntime runtime,
        StoryClaimDecision decision,
        long expectedRevision,
        string requestId,
        NovelActor actor)
    {
        var branch = ResolveBranch(runtime, decision.BranchId)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "分支不存在");
        if (!branch.Claims.TryGetValue(decision.ClaimId, out var claim))
        {
            return new PlanOutcome { Failure = Conflict(NovelErrorCodes.NotFound, "断言不存在", runtime, branch.BranchId) };
        }

        if (claim.Revision != expectedRevision)
        {
            return new PlanOutcome { Failure = Conflict(NovelErrorCodes.StaleRevision, "断言修订 CAS 不符", runtime, branch.BranchId) };
        }

        if (SourceFailure(runtime, branch, decision.Evidence, pinned: null) is { } evidenceFailure)
        {
            return new PlanOutcome
            {
                Failure = Conflict(evidenceFailure.Code, evidenceFailure.Message, runtime, branch.BranchId),
            };
        }

        if (claim.Status == StoryClaimStatus.Retracted && decision.Kind != StoryClaimDecisionKind.Restore)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "已撤回断言只能恢复");
        }

        // 决策只改状态：不改变语义类别（belief 不会因为确认为 objective）。
        var status = decision.Kind switch
        {
            StoryClaimDecisionKind.Confirm => StoryClaimStatus.Confirmed,
            StoryClaimDecisionKind.Contest => StoryClaimStatus.Contested,
            StoryClaimDecisionKind.Retract => StoryClaimStatus.Retracted,
            StoryClaimDecisionKind.Restore => StoryClaimStatus.Provisional,
            _ => claim.Status,
        };

        var sources = claim.Sources?.ToList() ?? [];
        if (decision.Evidence is { Count: > 0 })
        {
            sources.AddRange(decision.Evidence);
        }

        var updated = claim with
        {
            Status = status,
            Sources = sources,
            Revision = claim.Revision + 1,
        };
        var now = _time.GetUtcNow();
        var txId = NewTransactionId();
        var record = new JournalRecord
        {
            TxId = txId,
            Type = "archive.claim.decision",
            RequestId = requestId,
            ActorId = actor.Id,
            At = now,
            BookRevision = runtime.BookRevision + 1,
            BranchRevision = branch.Revision + 1,
            BranchId = branch.BranchId,
        };
        record.Claims.Add(updated);
        record.Receipt = EmptyReceipt(runtime, branch, txId, requestId, branch.Revision + 1, branch.OutboxSequence);
        return new PlanOutcome { Record = record };
    }

    // ---------- 档案：派生发布 ----------

    /// <inheritdoc />
    public async ValueTask<NovelCommitResult> PublishDerivedAsync(
        NovelDerivedPatch patch,
        string requestId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(patch);
        using var admission = EnterCall();
        ValidateScopeActor(scope, actor);
        RejectRequestId(requestId);
        // 先规格化版本再算幂等指纹：同一请求无论带不带 schemaVersion 都指向同一个指纹。
        patch = NormalizeArchiveVersions(patch);
        var runtime = await OpenBookAsync(patch.Snapshot.BookId, scope, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "作品不存在或无权访问");
        var payloadHash = NovelJson.Hash(new
        {
            requestId,
            patch.Snapshot,
            patch.Coverage,
            patch.Documents,
            patch.Entities,
            patch.Claims,
            patch.Relationships,
            patch.Retractions,
            patch.SourceTaskId,
            ActorId = actor.Id,
        });
        return await RunPlannedAsync(
                runtime,
                requestId,
                payloadHash,
                () => PlanDerived(runtime, patch, requestId, actor),
                cancellation,
                notifyBranchId: patch.Snapshot.BranchId)
            .ConfigureAwait(false);
    }

    private PlanOutcome PlanDerived(
        NovelBookRuntime runtime,
        NovelDerivedPatch patch,
        string requestId,
        NovelActor actor)
    {
        var branch = ResolveBranch(runtime, patch.Snapshot.BranchId)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "分支不存在");
        VerifyGenuineSnapshot(runtime, branch, patch.Snapshot);

        if (string.IsNullOrWhiteSpace(patch.Coverage.ExtractorVersion)
            || string.IsNullOrWhiteSpace(patch.Coverage.InputFingerprint))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "派生覆盖缺少 extractor version 或 input fingerprint");
        }

        // 派生是基于快照里的作者基线生成的：基线指针被改指后，旧结果必须拒绝（候选保留）。
        if (patch.Snapshot.CanonRevision != branch.CanonRevision
            || patch.Snapshot.IntentRevision != branch.IntentRevision)
        {
            return new PlanOutcome
            {
                Failure = Conflict(
                    NovelErrorCodes.StaleRevision,
                    "派生所依据的作者基线指针已变化",
                    runtime,
                    branch.BranchId,
                    [patch.Snapshot.CanonRevision?.DocumentId ?? patch.Snapshot.IntentRevision?.DocumentId ?? "canon"]),
            };
        }

        // 输入向量必须在同一把锁下同时匹配快照与当前 head：来源被改两次后旧结果迟到，
        // 或来源文档被删除时，都不能把结果标成 current。
        foreach (var pair in patch.Coverage.InputRevisions)
        {
            if (pair.Value <= 0)
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "派生输入修订必须为正");
            }

            if (!patch.Snapshot.DocumentRevisions.TryGetValue(pair.Key, out var pinned) || pinned != pair.Value)
            {
                return new PlanOutcome
                {
                    Failure = Conflict(NovelErrorCodes.StaleRevision, "派生输入修订与快照不符", runtime, branch.BranchId, [pair.Key]),
                };
            }

            if (!branch.Documents.TryGetValue(pair.Key, out var current))
            {
                return new PlanOutcome
                {
                    Failure = Conflict(NovelErrorCodes.SourceUnresolved, "派生来源文档已从分支删除", runtime, branch.BranchId, [pair.Key]),
                };
            }

            if (current.Revision != pair.Value)
            {
                return new PlanOutcome
                {
                    Failure = Conflict(NovelErrorCodes.StaleRevision, "派生输入修订已变化", runtime, branch.BranchId, [pair.Key]),
                };
            }
        }

        var now = _time.GetUtcNow();
        var txId = NewTransactionId();
        var record = new JournalRecord
        {
            TxId = txId,
            Type = "derived",
            RequestId = requestId,
            ActorId = actor.Id,
            At = now,
            BookRevision = runtime.BookRevision + 1,
            BranchRevision = branch.Revision + 1,
            BranchId = branch.BranchId,
            DerivationVersion = patch.Coverage.ExtractorVersion,
            InputFingerprint = patch.Coverage.InputFingerprint,
            SourceTaskId = patch.SourceTaskId,
        };
        var files = new List<PendingFile>();
        var changedDocuments = new List<NovelChangedDocument>();
        var vector = branch.Documents.ToDictionary(p => p.Key, p => p.Value.Revision, StringComparer.Ordinal);
        // 本事务写入后的文档内容（算块级覆盖时不能去读还没落盘的文件）。
        var writtenContents = new Dictionary<string, NovelContentFile>(StringComparer.Ordinal);

        // ---- AI 区文档：全部强制 CAS（快照与当前都必须匹配），任何不匹配整批拒绝 ----
        var editedDocuments = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edit in patch.Documents ?? [])
        {
            RequireValidId(edit.DocumentId, "documentId");
            if (!editedDocuments.Add(edit.DocumentId))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, $"同批次重复派生目标文档：{edit.DocumentId}");
            }

            if (!branch.Documents.TryGetValue(edit.DocumentId, out var document))
            {
                return new PlanOutcome { Failure = Conflict(NovelErrorCodes.NotFound, "派生目标文档不存在", runtime, branch.BranchId, [edit.DocumentId]) };
            }

            if (edit.ExpectedRevision != document.Revision
                || (patch.Snapshot.DocumentRevisions.TryGetValue(edit.DocumentId, out var pinnedRevision)
                    && pinnedRevision != edit.ExpectedRevision))
            {
                return new PlanOutcome { Failure = Conflict(NovelErrorCodes.StaleRevision, "派生目标修订 CAS 不符", runtime, branch.BranchId, [edit.DocumentId]) };
            }

            // 文档修订号是文档自己的单调序列，不能被分支修订号冒充（分支上还有其他文档/档案事务）。
            var nextRevision = document.Revision + 1;
            var blocks = document.Blocks.ToList();
            var versions = new Dictionary<string, long>(document.BlockVersions, StringComparer.Ordinal);
            var changed = new List<string>();
            var seenBlocks = new HashSet<string>(StringComparer.Ordinal);
            foreach (var incoming in edit.Blocks ?? [])
            {
                RequireValidId(incoming.BlockId, "blockId");
                if (!seenBlocks.Add(incoming.BlockId))
                {
                    throw new NovelException(NovelErrorCodes.InvalidRequest, $"同批次重复派生块：{incoming.BlockId}");
                }

                if (!Enum.IsDefined(incoming.Ownership))
                {
                    throw new NovelException(NovelErrorCodes.InvalidRequest, "未知块归属");
                }

                if (incoming.Ownership != NovelBlockOwnership.AiManaged)
                {
                    return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.OwnershipDenied, "派生只能写 AI 管理块") };
                }

                var index = blocks.FindIndex(b => string.Equals(b.BlockId, incoming.BlockId, StringComparison.Ordinal));
                if (index >= 0)
                {
                    if (blocks[index].Locked)
                    {
                        return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.BlockLocked, "派生不能覆盖锁定块") };
                    }

                    if (blocks[index].Ownership != NovelBlockOwnership.AiManaged)
                    {
                        return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.OwnershipDenied, "派生不能覆盖作者块") };
                    }

                    if (blocks[index] != incoming)
                    {
                        blocks[index] = incoming;
                        versions[incoming.BlockId] = nextRevision;
                        changed.Add(incoming.BlockId);
                    }
                }
                else
                {
                    blocks.Add(incoming);
                    versions[incoming.BlockId] = nextRevision;
                    changed.Add(incoming.BlockId);
                }
            }

            if (changed.Count == 0 && edit.Title is null)
            {
                continue;
            }

            var content = new NovelContentFile
            {
                Kind = document.Kind,
                Title = edit.Title ?? document.Title,
                Blocks = blocks,
            };
            var hash = NovelJson.Hash(content);
            files.Add(new PendingFile { Path = ContentPath(runtime.BookId, hash), Payload = content, ContentAddressed = true });
            writtenContents[edit.DocumentId] = content;
            record.Docs.Add(new JournalDocChange
            {
                DocumentId = edit.DocumentId,
                PreviousRevision = document.Revision,
                Revision = nextRevision,
                ContentHash = hash,
                BlockVersions = versions,
                ChangedBlockIds = changed,
                CommittedBy = actor.Id,
                CommittedAt = now,
                SourceTaskId = patch.SourceTaskId,
                DerivationVersion = patch.Coverage.ExtractorVersion,
            });
            vector[edit.DocumentId] = nextRevision;
            changedDocuments.Add(new NovelChangedDocument(edit.DocumentId, document.Revision, nextRevision, hash, changed));
        }

        // ---- 实体：派生只创建新实体，不覆盖作者设定 ----
        var entities = new Dictionary<string, StoryEntity>(branch.Entities, StringComparer.Ordinal);
        var createdEntities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in patch.Entities ?? [])
        {
            RequireValidId(entity.EntityId, "entityId");
            if (!createdEntities.Add(entity.EntityId))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, $"同批次重复实体：{entity.EntityId}");
            }

            ValidateEntityShape(entity);
            if (entities.ContainsKey(entity.EntityId))
            {
                continue;
            }

            var created = NovelArchiveSchema.Migrate(entity) with
            {
                Revision = 1,
                RecordedAt = entity.RecordedAt ?? now,
            };
            entities[entity.EntityId] = created;
            record.Entities.Add(created);
        }

        // ---- 断言：只能 provisional；作者已决策/手工断言优先，派生不得覆盖或降级 ----
        var claims = new Dictionary<string, StoryClaim>(branch.Claims, StringComparer.Ordinal);
        var touchedClaims = new HashSet<string>(StringComparer.Ordinal);
        var seenClaims = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in patch.Claims ?? [])
        {
            RequireValidId(claim.ClaimId, "claimId");
            if (!seenClaims.Add(claim.ClaimId))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, $"同批次重复断言：{claim.ClaimId}");
            }

            if (!Enum.IsDefined(claim.Kind) || !Enum.IsDefined(claim.Status))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "未知断言种类或状态");
            }

            if (claim.Status != StoryClaimStatus.Provisional)
            {
                return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.OwnershipDenied, "派生不能写入非 provisional 断言") };
            }

            // 校验只看谓词/客体形状与版本：规范键写在未登记它的种类上就是该种类的自定义谓词，
            // 所以这里不看主体种类（「沈砚 状态 重伤」是正常断言，不拒证据）。
            NovelArchiveSchema.Validate(claim);

            // 主体实体可以尚未正式建档（派生只提供带来源的证据，实体由作者/后续批次补全），
            // 因此这里只校验 id 形状，不要求实体已存在。
            RequireValidId(claim.SubjectEntityId, "subjectEntityId");
            ValidateStoryTime(claim.StoryTime);
            ValidateKnowledge(claim.Knowledge);
            if (claim.BranchId is { } claimBranch
                && !string.Equals(claimBranch, branch.BranchId, StringComparison.Ordinal))
            {
                throw new NovelException(NovelErrorCodes.CrossBranch, "派生断言不能写到其他分支");
            }

            if (claim.Sources is not { Count: > 0 })
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "派生断言必须带至少一个来源（证据不足留 unresolved）");
            }

            if (SourceFailure(runtime, branch, claim.Sources, patch.Coverage.InputRevisions) is { } sourceFailure)
            {
                return new PlanOutcome
                {
                    Failure = Conflict(sourceFailure.Code, sourceFailure.Message, runtime, branch.BranchId, [claim.ClaimId]),
                };
            }

            if (claims.TryGetValue(claim.ClaimId, out var existing) && !IsDerivationOwned(existing))
            {
                // 作者 confirmed/contested/retracted 或手工断言：派生不覆盖。
                continue;
            }

            claims[claim.ClaimId] = NovelArchiveSchema.Migrate(claim);
            touchedClaims.Add(claim.ClaimId);
        }

        // ---- 关系：派生不覆盖作者手工关系 ----
        var relationships = new Dictionary<string, StoryRelationship>(branch.Relationships, StringComparer.Ordinal);
        var touchedRelationships = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relationship in patch.Relationships ?? [])
        {
            RequireValidId(relationship.RelationshipId, "relationshipId");
            if (!touchedRelationships.Add(relationship.RelationshipId))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, $"同批次重复关系：{relationship.RelationshipId}");
            }

            ValidateRelationshipShape(relationship);
            if (!entities.ContainsKey(relationship.FromEntityId)
                || !entities.ContainsKey(relationship.ToEntityId))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "关系端点实体不存在");
            }

            if (relationship.BranchId is { } relationshipBranch
                && !string.Equals(relationshipBranch, branch.BranchId, StringComparison.Ordinal))
            {
                throw new NovelException(NovelErrorCodes.CrossBranch, "派生关系不能写到其他分支");
            }

            if (SourceFailure(runtime, branch, relationship.Sources, patch.Coverage.InputRevisions) is { } relationshipSourceFailure)
            {
                return new PlanOutcome
                {
                    Failure = Conflict(relationshipSourceFailure.Code, relationshipSourceFailure.Message, runtime, branch.BranchId, [relationship.RelationshipId]),
                };
            }

            if (relationships.ContainsKey(relationship.RelationshipId)
                && !branch.DerivedRelationshipIds.Contains(relationship.RelationshipId))
            {
                // 作者手工关系优先。
                touchedRelationships.Remove(relationship.RelationshipId);
                continue;
            }

            relationships[relationship.RelationshipId] = relationship;
        }

        // ---- 来源撤回：多次撤回累积，保留独立剩余来源，最后一个撤回时才退休 ----
        foreach (var retraction in patch.Retractions ?? [])
        {
            RequireValidId(retraction.DocumentId, "documentId");
            RequireValidId(retraction.BlockId, "blockId");
            if (retraction.FromRevision <= 0
                || (retraction.ToRevision is { } toRevision && toRevision < retraction.FromRevision))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "来源撤回修订范围非法");
            }

            if (!patch.Snapshot.DocumentRevisions.TryGetValue(retraction.DocumentId, out var pinned)
                || retraction.FromRevision > pinned)
            {
                return new PlanOutcome
                {
                    Failure = Conflict(NovelErrorCodes.SourceUnresolved, "撤回来源不在固定输入向量内", runtime, branch.BranchId, [retraction.DocumentId]),
                };
            }

            if (!branch.Documents.TryGetValue(retraction.DocumentId, out var sourceDocument)
                || !sourceDocument.RevisionMeta.TryGetValue(retraction.FromRevision, out var sourceMeta))
            {
                return new PlanOutcome
                {
                    Failure = Conflict(NovelErrorCodes.SourceUnresolved, "撤回来源修订不存在", runtime, branch.BranchId, [retraction.DocumentId]),
                };
            }

            var sourceContent = ReadContent(runtime, sourceMeta.ContentHash);
            if (!sourceContent.Blocks.Any(b => string.Equals(b.BlockId, retraction.BlockId, StringComparison.Ordinal)))
            {
                return new PlanOutcome
                {
                    Failure = Conflict(NovelErrorCodes.SourceUnresolved, "撤回来源块不存在", runtime, branch.BranchId, [retraction.DocumentId]),
                };
            }

            foreach (var pair in claims.ToList())
            {
                var claim = pair.Value;
                if (!IsDerivationOwned(claim) || claim.Sources is not { Count: > 0 })
                {
                    // 作者手工断言不受派生撤回影响。
                    continue;
                }

                var matched = claim.Sources.Where(s =>
                    string.Equals(s.DocumentId, retraction.DocumentId, StringComparison.Ordinal)
                    && string.Equals(s.BlockId, retraction.BlockId, StringComparison.Ordinal)
                    && s.Revision <= retraction.FromRevision).ToList();
                if (matched.Count == 0)
                {
                    continue;
                }

                var remaining = claim.Sources.Except(matched).ToList();
                claims[pair.Key] = claim with
                {
                    Sources = remaining,
                    Status = remaining.Count == 0 ? StoryClaimStatus.Retracted : claim.Status,
                };
                touchedClaims.Add(pair.Key);
            }
        }

        foreach (var claimId in touchedClaims.OrderBy(id => id, StringComparer.Ordinal))
        {
            branch.Claims.TryGetValue(claimId, out var previous);
            var candidate = claims[claimId];
            record.Claims.Add(candidate with
            {
                Status = candidate.Status,
                BranchId = branch.BranchId,
                DerivationVersion = patch.Coverage.ExtractorVersion,
                Revision = (previous?.Revision ?? 0) + 1,
                RecordedAt = candidate.RecordedAt ?? previous?.RecordedAt ?? now,
                Sources = candidate.Sources ?? [],
            });
        }

        foreach (var relationshipId in touchedRelationships.OrderBy(id => id, StringComparer.Ordinal))
        {
            branch.Relationships.TryGetValue(relationshipId, out var previous);
            record.Relationships.Add(relationships[relationshipId] with
            {
                Status = StoryClaimStatus.Provisional,
                BranchId = branch.BranchId,
                Revision = (previous?.Revision ?? 0) + 1,
            });
        }

        // ---- 水位：覆盖到固定输入修订（本事务写过的文档覆盖到写入后修订），并记录块级覆盖 ----
        foreach (var pair in patch.Coverage.InputRevisions)
        {
            // 本事务自己写过的输入文档，覆盖到它写入后的修订（AI 区产物不是下一轮的输入）；
            // 未写入的输入文档则覆盖到声明的输入修订。
            var covered = vector.TryGetValue(pair.Key, out var after) ? Math.Max(after, pair.Value) : pair.Value;
            var blockIds = writtenContents.TryGetValue(pair.Key, out var written)
                ? written.Blocks.Select(b => b.BlockId).ToHashSet(StringComparer.Ordinal)
                : BlockIdsAt(runtime, branch, pair.Key, covered) ?? [];
            var indexed = (patch.Coverage.IndexedBlockIds ?? [])
                .Where(id => blockIds.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (writtenContents.ContainsKey(pair.Key))
            {
                // 本事务自己写出的 AI 区块属于“已处理”（它们是这次派生的产物，不是待抽取的输入）。
                foreach (var change in record.Docs.Where(d => string.Equals(d.DocumentId, pair.Key, StringComparison.Ordinal)))
                {
                    foreach (var blockId in change.ChangedBlockIds)
                    {
                        if (blockIds.Contains(blockId) && !indexed.Contains(blockId, StringComparer.Ordinal))
                        {
                            indexed.Add(blockId);
                        }
                    }
                }
            }
            var pending = (patch.Coverage.PendingBlockIds ?? [])
                .Where(id => blockIds.Contains(id))
                .ToHashSet(StringComparer.Ordinal);
            // 既没声明已处理、也没声明待处理的块按“未覆盖”记账：只处理一个块不能冒充整篇。
            foreach (var blockId in blockIds)
            {
                if (!indexed.Contains(blockId, StringComparer.Ordinal))
                {
                    pending.Add(blockId);
                }
            }

            record.Watermarks.Add(new JournalWatermark
            {
                DocumentId = pair.Key,
                RequestedRevision = pair.Value,
                CompletedRevision = covered,
                ExtractorVersion = patch.Coverage.ExtractorVersion,
                InputFingerprint = patch.Coverage.InputFingerprint,
                IndexedBlockIds = indexed,
                PendingBlockIds = [.. pending.OrderBy(id => id, StringComparer.Ordinal)],
            });
        }

        var sequence = branch.OutboxSequence;
        foreach (var change in record.Docs)
        {
            sequence++;
            record.Events.Add(new NovelOutboxEvent(
                sequence,
                runtime.BookId,
                branch.BranchId,
                NovelOutboxEventKind.DocumentCommitted,
                txId,
                now,
                requestId,
                actor.Id,
                Document: new NovelDocumentCommittedEvent(
                    change.DocumentId,
                    change.PreviousRevision,
                    change.Revision,
                    change.ContentHash,
                    change.ChangedBlockIds,
                    actor.Id,
                    patch.SourceTaskId,
                    patch.Coverage.ExtractorVersion,
                    txId)));
        }

        sequence++;
        record.Events.Add(new NovelOutboxEvent(
            sequence,
            runtime.BookId,
            branch.BranchId,
            NovelOutboxEventKind.DerivedPublished,
            txId,
            now,
            requestId,
            actor.Id));

        if (record.Claims.Any(c => c.Status == StoryClaimStatus.Retracted))
        {
            sequence++;
            record.Events.Add(new NovelOutboxEvent(
                sequence,
                runtime.BookId,
                branch.BranchId,
                NovelOutboxEventKind.SourcesRetracted,
                txId,
                now,
                requestId,
                actor.Id));
        }

        record.Receipt = new NovelCommitReceipt(
            txId,
            requestId,
            runtime.BookId,
            branch.BranchId,
            branch.Revision + 1,
            vector,
            changedDocuments,
            new Dictionary<string, long>(StringComparer.Ordinal),
            sequence,
            now);
        return new PlanOutcome { Record = record, Files = files };
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<NovelDerivationWatermark>> GetWatermarksAsync(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        var watermarks = await WithReadAsync(
                bookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, branchId);
                    if (branch is null)
                    {
                        return (IReadOnlyList<NovelDerivationWatermark>)null!;
                    }

                    return branch.Watermarks.Values
                        .OrderBy(w => w.DocumentId, StringComparer.Ordinal)
                        .ThenBy(w => w.ExtractorVersion, StringComparer.Ordinal)
                        .Select(w => new NovelDerivationWatermark(
                            runtime.BookId,
                            branch.BranchId,
                            w.DocumentId,
                            w.RequestedRevision,
                            w.CompletedRevision,
                            w.ExtractorVersion,
                            w.InputFingerprint,
                            w.At,
                            w.IndexedBlockIds,
                            w.PendingBlockIds))
                        .ToList();
                },
                cancellation)
            .ConfigureAwait(false);
        return watermarks ?? [];
    }

    // ---------- 档案内部 ----------

    /// <summary>派生路径拥有的断言：带派生版本标记且未被作者决策过。</summary>
    private static bool IsDerivationOwned(StoryClaim claim)
        => claim.DerivationVersion is not null && claim.Status == StoryClaimStatus.Provisional;

    private static void ValidateEntityShape(StoryEntity entity) => NovelArchiveSchema.Validate(entity);

    /// <summary>
    /// 写路径版本规格化：实体/断言缺版本时盖当前版本，未知高版本 fail closed。
    /// 只改 <see cref="StoryEntity.SchemaVersion"/> / <see cref="StoryClaim.SchemaVersion"/>，
    /// 其他字段原样保留（指纹因此对“带不带版本”不敏感）。
    /// </summary>
    private static NovelDerivedPatch NormalizeArchiveVersions(NovelDerivedPatch patch)
        => patch with
        {
            Entities = patch.Entities is null
                ? null
                : [.. patch.Entities.Select(NovelArchiveSchema.Migrate)],
            Claims = patch.Claims is null
                ? null
                : [.. patch.Claims.Select(NovelArchiveSchema.Migrate)],
        };

    private static void ValidateRelationshipShape(StoryRelationship relationship)
    {
        if (!Enum.IsDefined(relationship.Status))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "未知关系状态");
        }

        if (string.IsNullOrWhiteSpace(relationship.Kind) || relationship.Kind.Length > 128)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "关系种类必须为 1–128 字符");
        }

        ValidateStoryTime(relationship.Interval);
    }

    private static void ValidateStoryTime(StoryTime? time)
    {
        if (time is null)
        {
            return;
        }

        if (!Enum.IsDefined(time.Kind))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "未知故事时间种类");
        }

        if (time.Kind == StoryTimeKind.Event
            && string.IsNullOrEmpty(time.EventId)
            && time.Label is null
            && time.BeforeEventIds is not { Count: > 0 }
            && time.AfterEventIds is not { Count: > 0 })
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "Event 故事时间缺少锚点");
        }

        if (time.Kind == StoryTimeKind.Interval
            && (string.IsNullOrEmpty(time.StartEventId) || string.IsNullOrEmpty(time.EndEventId)))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "Interval 故事时间缺少起止事件");
        }
    }

    private static void ValidateKnowledge(IReadOnlyList<NovelActorKnowledge>? knowledge)
    {
        if (knowledge is null)
        {
            return;
        }

        foreach (var entry in knowledge)
        {
            RequireValidId(entry.ActorEntityId, "actorEntityId");
            if (!Enum.IsDefined(entry.State))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "未知角色知情状态");
            }

            ValidateStoryTime(entry.StoryTime);
        }
    }

    private void ValidateScopeActor(NovelScope scope, NovelActor actor)
    {
        if (ValidateScope(scope) is { } scopeFailure)
        {
            throw new NovelException(scopeFailure);
        }

        if (ValidateActor(actor, scope) is { } actorFailure)
        {
            throw new NovelException(actorFailure);
        }
    }

    private static void RejectRequestId(string requestId)
    {
        if (ValidateRequestId(requestId) is { } error)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, error);
        }
    }

    private static NovelException ToException(NovelCommitResult result, string fallback)
        => result.Conflict is { } conflict
            ? new NovelException(new NovelFailure(conflict.Code, conflict.Message, Retryable: true))
            : new NovelException(result.Denied ?? new NovelFailure(NovelErrorCodes.Corrupt, fallback));

    private NovelCommitReceipt EmptyReceipt(
        NovelBookRuntime runtime,
        NovelBranchRuntime branch,
        string txId,
        string requestId,
        long branchRevision,
        long outboxSequence)
        => new(
            txId,
            requestId,
            runtime.BookId,
            branch.BranchId,
            branchRevision,
            branch.Documents.ToDictionary(p => p.Key, p => p.Value.Revision, StringComparer.Ordinal),
            [],
            new Dictionary<string, long>(StringComparer.Ordinal),
            outboxSequence,
            _time.GetUtcNow());

    /// <summary>
    /// 来源核验：修订必须真实存在、块必须存在、区间不得越界、QuoteHash 必须与不可变原文一致；
    /// <paramref name="pinned"/> 非空时还把来源钉在固定输入向量内（不能引用未来的修订）。
    /// </summary>
    private NovelFailure? SourceFailure(
        NovelBookRuntime runtime,
        NovelBranchRuntime branch,
        IReadOnlyList<NovelSourceRef>? sources,
        IReadOnlyDictionary<string, long>? pinned)
    {
        if (sources is null)
        {
            return null;
        }

        foreach (var source in sources)
        {
            if (!branch.Documents.TryGetValue(source.DocumentId, out var document))
            {
                return Unresolved("来源文档不存在");
            }

            if (source.Revision <= 0)
            {
                return Unresolved("来源修订必须为正");
            }

            if (pinned is not null
                && (!pinned.TryGetValue(source.DocumentId, out var pinnedRevision) || source.Revision > pinnedRevision))
            {
                return Unresolved("来源修订超出固定输入向量");
            }

            if (!document.RevisionMeta.TryGetValue(source.Revision, out var meta))
            {
                return Unresolved("来源修订不存在");
            }

            var content = ReadContent(runtime, meta.ContentHash);
            var block = content.Blocks.FirstOrDefault(b => string.Equals(b.BlockId, source.BlockId, StringComparison.Ordinal));
            if (block is null)
            {
                return Unresolved("来源块不存在");
            }

            if (!TrySlice(block.Text, source.Span, out var text))
            {
                return Unresolved("来源区间越界");
            }

            if (!string.IsNullOrEmpty(source.QuoteHash)
                && !string.Equals(NovelJson.HashText(text), source.QuoteHash, StringComparison.Ordinal))
            {
                return Unresolved("来源引用文本哈希不符");
            }
        }

        return null;

        static NovelFailure Unresolved(string message)
            => new(NovelErrorCodes.SourceUnresolved, message, Retryable: true);
    }

    /// <summary>
    /// 来源在快照修订上是否仍成立：来源修订必须落在快照向量内、旧修订原文与引文哈希一致，
    /// 并且**快照修订上**该块仍存在、区间合法、原文仍与引文哈希一致。
    /// 这样“来源块后续被改写/删除”的断言不会被新快照当作当前事实（显式 unresolved），
    /// 而只改其他块时来源原文未变，仍然有效；旧快照按当时的原文仍可查。
    /// </summary>
    private NovelFailure? PinnedSources(
        NovelBookRuntime runtime,
        NovelBranchRuntime branch,
        IReadOnlyList<NovelSourceRef>? sources,
        NovelSnapshot snapshot)
    {
        if (sources is not { Count: > 0 })
        {
            return null;
        }

        foreach (var source in sources)
        {
            if (!snapshot.DocumentRevisions.TryGetValue(source.DocumentId, out var pinnedRevision)
                || source.Revision <= 0
                || source.Revision > pinnedRevision)
            {
                return new NovelFailure(NovelErrorCodes.SourceUnresolved, "来源修订超出快照范围", Retryable: true);
            }

            if (SourceFailure(runtime, branch, [source], pinned: null) is { } immutableFailure)
            {
                return immutableFailure;
            }

            if (!branch.Documents.TryGetValue(source.DocumentId, out var document)
                || !document.RevisionMeta.TryGetValue(pinnedRevision, out var meta))
            {
                return new NovelFailure(NovelErrorCodes.SourceUnresolved, "快照修订不可读", Retryable: true);
            }

            var block = ReadContent(runtime, meta.ContentHash).Blocks
                .FirstOrDefault(b => string.Equals(b.BlockId, source.BlockId, StringComparison.Ordinal));
            if (block is null)
            {
                return new NovelFailure(NovelErrorCodes.SourceUnresolved, "来源块在快照修订上已不存在", Retryable: true);
            }

            if (string.IsNullOrEmpty(source.QuoteHash))
            {
                // 块级来源：块仍在即成立。
                continue;
            }

            if (!TrySlice(block.Text, source.Span, out var text))
            {
                return new NovelFailure(NovelErrorCodes.SourceUnresolved, "来源区间在快照修订上越界", Retryable: true);
            }

            if (!string.Equals(NovelJson.HashText(text), source.QuoteHash, StringComparison.Ordinal))
            {
                return new NovelFailure(NovelErrorCodes.SourceUnresolved, "来源原文在快照修订上已变化", Retryable: true);
            }
        }

        return null;
    }

    /// <summary>安全切片：先校验起点在界内，再用 <c>length ≤ text.Length - start</c> 判定，避免 int 溢出。</summary>
    private static bool TrySlice(string? text, NovelSourceSpan? span, out string slice)
    {
        if (text is null)
        {
            slice = string.Empty;
            return false;
        }

        if (span is not { } range)
        {
            slice = text;
            return true;
        }

        if (range.Start < 0 || range.Start > text.Length)
        {
            slice = string.Empty;
            return false;
        }

        if (range.Length < 0 || range.Length > text.Length - range.Start)
        {
            slice = string.Empty;
            return false;
        }

        slice = text.Substring(range.Start, range.Length);
        return true;
    }
}
