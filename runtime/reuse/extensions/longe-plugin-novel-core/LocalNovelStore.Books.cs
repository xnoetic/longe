using Longe.LocalStorage;
using Longe.Novel.Core;

namespace LongePlugins.NovelCore;

public sealed partial class LocalNovelStore
{
    // ---------- 作品 ----------

    /// <inheritdoc />
    public async ValueTask<NovelBookView> CreateBookAsync(
        NovelCreateBookRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (ValidateScope(scope) is { } scopeFailure)
        {
            throw new NovelException(scopeFailure);
        }

        if (ValidateActor(actor, scope) is { } actorFailure)
        {
            throw new NovelException(actorFailure);
        }

        using var admission = EnterCall();
        if (ValidateRequestId(request.RequestId) is { } requestError)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, requestError);
        }

        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 512)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "title 必须为 1–512 字符");
        }

        RequireValidId(request.DefaultBranchId, "branchId");
        var initial = request.InitialDocuments ?? [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var document in initial)
        {
            RequireValidId(document.DocumentId, "documentId");
            if (!seen.Add(document.DocumentId))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, $"重复的 documentId：{document.DocumentId}");
            }
        }

        var payloadHash = NovelJson.Hash(new
        {
            request.RequestId,
            request.Title,
            request.BookId,
            request.DefaultBranchId,
            request.InitialDocuments,
            request.Structure,
            request.CanonRevision,
            request.IntentRevision,
        });
        var bookId = request.BookId ?? DeriveId(
            "b", scope.OwnerId, scope.AuthorityRef, scope.TenantId, scope.WorkspaceId, request.RequestId);
        RequireValidId(bookId, "bookId");

        if (JournalEntryExists(bookId))
        {
            var existing = await OpenBookAsync(bookId, scope, cancellation).ConfigureAwait(false);
            if (existing is null)
            {
                throw new NovelException(NovelErrorCodes.AlreadyExists, "bookId 已被其他作用域占用");
            }

            await existing.Semaphore.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                RefreshForRead(existing);
                if (existing.Receipts.TryGetValue(request.RequestId, out var prior))
                {
                    if (!string.Equals(prior.PayloadHash, payloadHash, StringComparison.Ordinal))
                    {
                        throw new NovelException(NovelErrorCodes.RequestConflict, "同一 requestId 绑定了不同载荷");
                    }

                    return BuildBookView(existing);
                }
            }
            finally
            {
                existing.Semaphore.Release();
            }

            throw new NovelException(NovelErrorCodes.AlreadyExists, "作品已存在");
        }

        var runtime = new NovelBookRuntime { BookId = bookId, Scope = scope, Title = request.Title, DefaultBranchId = request.DefaultBranchId };
        OwnerOnlyPath.EnsureDirectory(BookDir(bookId));
        var now = _time.GetUtcNow();
        var txId = NewTransactionId();
        var files = new List<PendingFile>();
        var record = new JournalRecord
        {
            TxId = txId,
            Type = "create",
            RequestId = request.RequestId,
            PayloadHash = payloadHash,
            ActorId = actor.Id,
            At = now,
            BookRevision = 1,
            BranchRevision = 1,
            BranchId = request.DefaultBranchId,
            Scope = scope,
            Title = request.Title,
            DefaultBranchId = request.DefaultBranchId,
            CanonRevision = request.CanonRevision,
            IntentRevision = request.IntentRevision,
            Branch = new JournalBranchInfo
            {
                BranchId = request.DefaultBranchId,
                IsDefault = true,
                SnapshotRevision = 0,
            },
            StructureJson = NovelJson.Serialize(request.Structure?.ToList() ?? []),
        };

        var changed = new List<NovelChangedDocument>();
        var vector = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var document in initial)
        {
            var blocks = (document.Blocks ?? []).ToList();
            ValidateBlocks(blocks);
            var content = new NovelContentFile
            {
                Kind = document.Kind,
                Title = document.Title,
                Blocks = blocks,
            };
            var hash = NovelJson.Hash(content);
            files.Add(new PendingFile { Path = ContentPath(bookId, hash), Payload = content, ContentAddressed = true });
            record.Docs.Add(new JournalDocChange
            {
                DocumentId = document.DocumentId,
                Revision = 1,
                ContentHash = hash,
                BlockVersions = blocks.ToDictionary(b => b.BlockId, _ => 1L, StringComparer.Ordinal),
                ChangedBlockIds = blocks.Select(b => b.BlockId).ToList(),
                CommittedBy = actor.Id,
                CommittedAt = now,
                IsCreate = true,
            });
            changed.Add(new NovelChangedDocument(document.DocumentId, null, 1, hash, blocks.Select(b => b.BlockId).ToList()));
            vector[document.DocumentId] = 1;
        }

        var outboxSequence = 1L;
        record.Events.Add(new NovelOutboxEvent(
            Sequence: outboxSequence,
            BookId: bookId,
            BranchId: request.DefaultBranchId,
            Kind: NovelOutboxEventKind.BookCreated,
            TransactionId: txId,
            At: now,
            RequestId: request.RequestId,
            ActorId: actor.Id,
            Branch: new NovelBranchView(
                bookId, request.DefaultBranchId, null, null, null, 1, true, now, now)));
        record.Receipt = new NovelCommitReceipt(
            txId,
            request.RequestId,
            bookId,
            request.DefaultBranchId,
            1,
            vector,
            changed,
            new Dictionary<string, long>(StringComparer.Ordinal),
            outboxSequence,
            now);

        var result = await RunPlannedAsync(
                runtime,
                request.RequestId,
                payloadHash,
                () => new PlanOutcome { Record = record, Files = files },
                cancellation,
                notifyBranchId: null)
            .ConfigureAwait(false);
        if (result.Status != NovelCommitStatus.Committed)
        {
            throw new NovelException(result.Denied ?? new NovelFailure(
                NovelErrorCodes.Corrupt, "创建作品未提交"));
        }

        _books.TryAdd(bookId, runtime);
        return BuildBookView(runtime);
    }

    /// <inheritdoc />
    public async ValueTask<NovelBookView?> GetBookAsync(
        string bookId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        var view = await WithReadAsync(bookId, scope, actor, BuildBookView, cancellation).ConfigureAwait(false);
        return view;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<NovelBookSummary>> ListBooksAsync(
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        using var admission = EnterCall();
        if (ValidateScope(scope) is { } scopeFailure)
        {
            throw new NovelException(scopeFailure);
        }

        if (ValidateActor(actor, scope) is { } actorFailure)
        {
            throw new NovelException(actorFailure);
        }

        var summaries = new List<NovelBookSummary>();
        if (!Directory.Exists(_booksDir))
        {
            return summaries;
        }

        foreach (var dir in Directory.EnumerateDirectories(_booksDir))
        {
            var bookId = Path.GetFileName(dir);
            if (ValidateId(bookId, "bookId") is not null)
            {
                continue;
            }

            if (!JournalEntryExists(bookId))
            {
                continue;
            }

            OwnerOnlyPath.ValidateDirectory(dir);
            var runtime = await OpenBookAsync(bookId, scope, cancellation).ConfigureAwait(false);
            if (runtime is null)
            {
                continue;
            }

            await runtime.Semaphore.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                RefreshForRead(runtime);
                summaries.Add(new NovelBookSummary(
                    runtime.BookId,
                    runtime.Title,
                    runtime.DefaultBranchId,
                    runtime.BookRevision,
                    runtime.UpdatedAt));
            }
            finally
            {
                runtime.Semaphore.Release();
            }
        }

        return summaries
            .OrderBy(s => s.BookId, StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public async ValueTask<NovelSnapshot?> GetSnapshotAsync(
        string bookId,
        string? branchId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        var snapshot = await WithReadAsync(
                bookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, branchId);
                    return branch is null ? null : BuildSnapshot(runtime, branch);
                },
                cancellation)
            .ConfigureAwait(false);
        return snapshot;
    }

    // ---------- 文档 ----------

    /// <inheritdoc />
    public async ValueTask<NovelDocumentRevision?> GetDocumentAsync(
        NovelDocumentQuery query,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var revision = await WithReadAsync(
                query.BookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, query.BranchId);
                    if (branch is null || !branch.Documents.TryGetValue(query.DocumentId, out var document))
                    {
                        return null;
                    }

                    var target = query.Revision ?? document.Revision;
                    if (target == document.Revision)
                    {
                        return BuildRevision(runtime, branch, document, document.Revision);
                    }

                    return document.RevisionMeta.ContainsKey(target)
                        ? BuildRevision(runtime, branch, document, target)
                        : null;
                },
                cancellation)
            .ConfigureAwait(false);
        return revision;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<NovelRevisionSummary>> GetHistoryAsync(
        string bookId,
        string branchId,
        string documentId,
        NovelScope scope,
        NovelActor actor,
        int limit = 50,
        CancellationToken cancellation = default)
    {
        var history = await WithReadAsync(
                bookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, branchId);
                    if (branch is null || !branch.Documents.TryGetValue(documentId, out var document))
                    {
                        return (IReadOnlyList<NovelRevisionSummary>)null!;
                    }

                    return document.History
                        .OrderByDescending(h => h.Revision)
                        .Take(Math.Max(1, Math.Min(limit, 500)))
                        .ToList();
                },
                cancellation)
            .ConfigureAwait(false);
        return history ?? [];
    }

    // ---------- 分支与恢复 ----------

    /// <inheritdoc />
    public async ValueTask<NovelBranchView> CreateBranchAsync(
        NovelCreateBranchRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (ValidateScope(scope) is { } scopeFailure)
        {
            throw new NovelException(scopeFailure);
        }

        if (ValidateActor(actor, scope) is { } actorFailure)
        {
            throw new NovelException(actorFailure);
        }

        using var admission = EnterCall();
        if (ValidateRequestId(request.RequestId) is { } requestError)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, requestError);
        }

        ArgumentNullException.ThrowIfNull(request.Base);
        var runtime = await OpenBookAsync(request.Base.BookId, scope, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "作品不存在或无权访问");
        var payloadHash = NovelJson.Hash(new { request.Base, request.NewBranchId, request.Label });
        var newBranchId = request.NewBranchId ?? DeriveId("br", request.Base.BookId, request.Base.BranchId, request.RequestId);
        RequireValidId(newBranchId, "branchId");

        var result = await RunPlannedAsync(
                runtime,
                request.RequestId,
                payloadHash,
                () =>
                {
                    var baseBranch = ResolveBranch(runtime, request.Base.BranchId)
                        ?? throw new NovelException(NovelErrorCodes.NotFound, "基底分支不存在");
                    VerifyGenuineSnapshot(runtime, baseBranch, request.Base);
                    if (runtime.Branches.ContainsKey(newBranchId))
                    {
                        return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.AlreadyExists, "分支已存在") };
                    }

                    var now = _time.GetUtcNow();
                    var baselines = BaselineAt(baseBranch, request.Base.Revision);
                    var txId = NewTransactionId();
                    var record = new JournalRecord
                    {
                        TxId = txId,
                        Type = "branch",
                        RequestId = request.RequestId,
                        PayloadHash = payloadHash,
                        ActorId = actor.Id,
                        At = now,
                        BookRevision = runtime.BookRevision + 1,
                        BranchRevision = request.Base.Revision,
                        BranchId = newBranchId,
                        CanonRevision = baselines.Canon,
                        IntentRevision = baselines.Intent,
                        Branch = new JournalBranchInfo
                        {
                            BranchId = newBranchId,
                            BaseBranchId = request.Base.BranchId,
                            BaseRevision = request.Base.Revision,
                            Label = request.Label,
                            IsDefault = false,
                            SnapshotRevision = request.Base.Revision,
                        },
                        StructureJson = NovelJson.Serialize(StructureAt(baseBranch, request.Base.Revision).ToList()),
                    };

                    foreach (var pair in request.Base.DocumentRevisions)
                    {
                        if (!baseBranch.Documents.TryGetValue(pair.Key, out var document)
                            || !document.RevisionMeta.TryGetValue(pair.Value, out var meta))
                        {
                            return new PlanOutcome
                            {
                                Failure = Conflict(
                                    NovelErrorCodes.StaleRevision,
                                    "基底快照引用的文档修订不存在",
                                    runtime,
                                    baseBranch.BranchId,
                                    [pair.Key]),
                            };
                        }

                        record.Docs.Add(new JournalDocChange
                        {
                            DocumentId = pair.Key,
                            Revision = meta.Revision,
                            ContentHash = meta.ContentHash,
                            BlockVersions = new Dictionary<string, long>(meta.BlockVersions, StringComparer.Ordinal),
                            ChangedBlockIds = [.. meta.ChangedBlockIds],
                            CommittedBy = meta.CommittedBy,
                            SourceTaskId = meta.SourceTaskId,
                            CommittedAt = meta.CommittedAt,
                            Message = meta.Message,
                            IsCreate = true,
                            HistoryMeta = document.RevisionMeta.Values
                                .Where(m => m.Revision < pair.Value)
                                .OrderBy(m => m.Revision)
                                .ToList(),
                        });
                    }

                    var vector = new Dictionary<string, long>(request.Base.DocumentRevisions, StringComparer.Ordinal);
                    var outboxSequence = baseBranch.OutboxSequence + 1;
                    record.Events.Add(new NovelOutboxEvent(
                        Sequence: outboxSequence,
                        BookId: runtime.BookId,
                        BranchId: newBranchId,
                        Kind: NovelOutboxEventKind.BranchCreated,
                        TransactionId: txId,
                        At: now,
                        RequestId: request.RequestId,
                        ActorId: actor.Id,
                        Branch: new NovelBranchView(
                            runtime.BookId, newBranchId, request.Base.BranchId, request.Base.Revision,
                            request.Label, request.Base.Revision, false, now, now)));
                    record.Receipt = new NovelCommitReceipt(
                        txId,
                        request.RequestId,
                        runtime.BookId,
                        newBranchId,
                        request.Base.Revision,
                        vector,
                        [],
                        new Dictionary<string, long>(StringComparer.Ordinal),
                        outboxSequence,
                        now);
                    return new PlanOutcome { Record = record };
                },
                cancellation,
                notifyBranchId: newBranchId)
            .ConfigureAwait(false);

        if (result.Status != NovelCommitStatus.Committed)
        {
            if (result.Conflict is { } conflict)
            {
                throw new NovelException(
                    new NovelFailure(conflict.Code, conflict.Message, Retryable: true, Details: null));
            }

            throw new NovelException(result.Denied ?? new NovelFailure(NovelErrorCodes.Corrupt, "分支未创建"));
        }

        var created = runtime.Branches[result.Receipt!.BranchId];
        return BuildBranchView(runtime, created);
    }

    /// <inheritdoc />
    public async ValueTask<NovelCommitResult> RestoreAsync(
        NovelRestoreRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (ValidateScope(scope) is { } scopeFailure)
        {
            throw new NovelException(scopeFailure);
        }

        if (ValidateActor(actor, scope) is { } actorFailure)
        {
            throw new NovelException(actorFailure);
        }

        using var admission = EnterCall();
        if (ValidateRequestId(request.RequestId) is { } requestError)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, requestError);
        }

        var runtime = await OpenBookAsync(request.BookId, scope, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "作品不存在或无权访问");
        var payloadHash = NovelJson.Hash(new
        {
            request.RequestId,
            request.BookId,
            request.BranchId,
            request.ReadSet,
            request.WriteScope,
            request.Targets,
            request.BaseSnapshot,
            request.EditGrant,
            request.Message,
            ActorId = actor.Id,
        });

        return await RunPlannedAsync(
                runtime,
                request.RequestId,
                payloadHash,
                () =>
                {
                    if (!string.Equals(request.WriteScope.BookId, request.BookId, StringComparison.Ordinal)
                        || !string.Equals(request.WriteScope.BranchId, request.BranchId, StringComparison.Ordinal))
                    {
                        return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.ScopeDenied, "写范围与请求书/分支不符") };
                    }

                    var branch = ResolveBranch(runtime, request.BranchId);
                    if (branch is null)
                    {
                        throw new NovelException(NovelErrorCodes.NotFound, "分支不存在");
                    }

                    var targets = new HashSet<string>(request.Targets.Select(t => t.DocumentId), StringComparer.Ordinal);
                    if (!request.WriteScope.DocumentIds.ToHashSet(StringComparer.Ordinal).IsSupersetOf(targets)
                        || !request.WriteScope.Operations.Contains(NovelWriteOperation.EditBlocks))
                    {
                        return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.ScopeDenied, "写范围未覆盖恢复目标") };
                    }

                    if (ValidateReadSetAndBase(runtime, branch, request.ReadSet, request.BaseSnapshot, targets) is { } readFailure)
                    {
                        return new PlanOutcome { Failure = readFailure };
                    }

                    var now = _time.GetUtcNow();
                    var txId = NewTransactionId();
                    var record = new JournalRecord
                    {
                        TxId = txId,
                        Type = "restore",
                        RequestId = request.RequestId,
                        PayloadHash = payloadHash,
                        ActorId = actor.Id,
                        At = now,
                        BookRevision = runtime.BookRevision + 1,
                        BranchRevision = branch.Revision + 1,
                        BranchId = branch.BranchId,
                        Message = request.Message,
                    };

                    var changed = new List<NovelChangedDocument>();
                    foreach (var target in request.Targets)
                    {
                        if (!branch.Documents.TryGetValue(target.DocumentId, out var document))
                        {
                            return new PlanOutcome { Failure = Conflict(NovelErrorCodes.NotFound, "恢复目标不存在", runtime, branch.BranchId, [target.DocumentId]) };
                        }

                        if (target.ExpectedRevision != document.Revision)
                        {
                            return new PlanOutcome
                            {
                                Failure = Conflict(NovelErrorCodes.StaleRevision, "恢复目标修订已变化", runtime, branch.BranchId, [target.DocumentId]),
                            };
                        }

                        if (!document.RevisionMeta.TryGetValue(target.Revision, out var meta))
                        {
                            return new PlanOutcome
                            {
                                Failure = Conflict(NovelErrorCodes.StaleRevision, "要恢复的历史修订不存在", runtime, branch.BranchId, [target.DocumentId]),
                            };
                        }

                        if (target.ExpectedContentHash is { } expectedHash
                            && !string.Equals(expectedHash, meta.ContentHash, StringComparison.Ordinal))
                        {
                            return new PlanOutcome
                            {
                                Failure = Conflict(NovelErrorCodes.SourceUnresolved, "历史修订内容哈希不符", runtime, branch.BranchId, [target.DocumentId]),
                            };
                        }

                        var content = ReadContent(runtime, meta.ContentHash);
                        var oldBlocks = document.Blocks.ToDictionary(b => b.BlockId, StringComparer.Ordinal);
                        var newBlocks = content.Blocks.ToDictionary(b => b.BlockId, StringComparer.Ordinal);
                        var changedIds = new List<string>();
                        foreach (var blockId in oldBlocks.Keys.Union(newBlocks.Keys, StringComparer.Ordinal))
                        {
                            if (!oldBlocks.TryGetValue(blockId, out var before) || !newBlocks.TryGetValue(blockId, out var after)
                                || before != after)
                            {
                                changedIds.Add(blockId);
                            }
                        }

                        // 与 Commit 同一编辑授权规则：BlockIds 白名单 + Author/Locked 保护。
                        if (request.WriteScope.BlockIds is { } whitelist
                            && whitelist.TryGetValue(target.DocumentId, out var allowed))
                        {
                            if (changedIds.Any(id => !allowed.Contains(id, StringComparer.Ordinal)))
                            {
                                return new PlanOutcome
                                {
                                    Failure = DeniedResult(NovelErrorCodes.ScopeDenied, "恢复改动块不在写范围白名单"),
                                };
                            }
                        }

                        foreach (var blockId in changedIds)
                        {
                            oldBlocks.TryGetValue(blockId, out var before);
                            newBlocks.TryGetValue(blockId, out var after);
                            var touchesAuthor = before?.Ownership == NovelBlockOwnership.Author
                                || after?.Ownership == NovelBlockOwnership.Author;
                            if (touchesAuthor && actor.Kind != NovelActorKind.Human
                                && request.EditGrant?.AuthorBlockEdit != true)
                            {
                                return new PlanOutcome
                                {
                                    Failure = DeniedResult(NovelErrorCodes.OwnershipDenied, "Agent/Task 恢复作者块需要一次性授权"),
                                };
                            }

                            var touchesLocked = (before?.Locked ?? false) || (after?.Locked ?? false);
                            if (touchesLocked && request.EditGrant?.LockedBlockEdit != true)
                            {
                                return new PlanOutcome
                                {
                                    Failure = DeniedResult(NovelErrorCodes.BlockLocked, "恢复锁定块需要明确解锁或一次性授权"),
                                };
                            }
                        }

                        var restoredRevision = document.Revision + 1;
                        var versions = new Dictionary<string, long>(document.BlockVersions, StringComparer.Ordinal);
                        foreach (var blockId in content.Blocks.Select(b => b.BlockId))
                        {
                            if (changedIds.Contains(blockId, StringComparer.Ordinal))
                            {
                                versions[blockId] = restoredRevision;
                            }
                        }

                        record.Docs.Add(new JournalDocChange
                        {
                            DocumentId = target.DocumentId,
                            PreviousRevision = document.Revision,
                            Revision = restoredRevision,
                            ContentHash = meta.ContentHash,
                            BlockVersions = versions,
                            ChangedBlockIds = changedIds,
                            CommittedBy = actor.Id,
                            CommittedAt = now,
                            Message = request.Message,
                            RestoredFromRevision = target.Revision,
                        });
                        changed.Add(new NovelChangedDocument(
                            target.DocumentId, document.Revision, restoredRevision, meta.ContentHash, changedIds));
                    }

                    var vector = branch.Documents.ToDictionary(pair => pair.Key, pair => pair.Value.Revision, StringComparer.Ordinal);
                    foreach (var change in record.Docs)
                    {
                        vector[change.DocumentId] = change.Revision;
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
                            request.RequestId,
                            actor.Id,
                            Document: new NovelDocumentCommittedEvent(
                                change.DocumentId,
                                change.PreviousRevision,
                                change.Revision,
                                change.ContentHash,
                                change.ChangedBlockIds,
                                actor.Id,
                                request.Message,
                                TransactionId: txId)));
                    }

                    record.Receipt = new NovelCommitReceipt(
                        txId,
                        request.RequestId,
                        runtime.BookId,
                        branch.BranchId,
                        branch.Revision + 1,
                        vector,
                        changed,
                        new Dictionary<string, long>(StringComparer.Ordinal),
                        sequence,
                        now);
                    return new PlanOutcome { Record = record };
                },
                cancellation,
                notifyBranchId: request.BranchId)
            .ConfigureAwait(false);
    }

    // ---------- 内部构建 ----------

    private static NovelBranchRuntime? ResolveBranch(NovelBookRuntime runtime, string? branchId)
    {
        var id = branchId ?? runtime.DefaultBranchId;
        return runtime.Branches.TryGetValue(id, out var branch) ? branch : null;
    }

    private NovelBookView BuildBookView(NovelBookRuntime runtime)
    {
        var branches = runtime.Branches.Values
            .Select(b => BuildBranchView(runtime, b))
            .OrderBy(b => b.IsDefault ? 0 : 1)
            .ThenBy(b => b.CreatedAt)
            .ToList();
        var defaultBranch = ResolveBranch(runtime, runtime.DefaultBranchId);
        return new NovelBookView(
            runtime.BookId,
            runtime.Title,
            runtime.DefaultBranchId,
            branches,
            defaultBranch is null ? [] : [.. StructureAt(defaultBranch, defaultBranch.Revision)],
            runtime.BookRevision,
            runtime.Branches.Values.Min(b => b.CreatedAt),
            runtime.UpdatedAt);
    }

    private static NovelBranchView BuildBranchView(NovelBookRuntime runtime, NovelBranchRuntime branch)
        => new(
            runtime.BookId,
            branch.BranchId,
            branch.BaseBranchId,
            branch.BaseRevision,
            branch.Label,
            branch.Revision,
            string.Equals(branch.BranchId, runtime.DefaultBranchId, StringComparison.Ordinal),
            branch.CreatedAt,
            branch.UpdatedAt);

    private NovelSnapshot BuildSnapshot(NovelBookRuntime runtime, NovelBranchRuntime branch)
        => new(
            runtime.BookId,
            branch.BranchId,
            branch.Revision,
            branch.Documents.ToDictionary(pair => pair.Key, pair => pair.Value.Revision, StringComparer.Ordinal),
            [.. StructureAt(branch, branch.Revision)],
            branch.CanonRevision,
            branch.IntentRevision,
            _time.GetUtcNow());

    private NovelDocumentRevision BuildRevision(
        NovelBookRuntime runtime,
        NovelBranchRuntime branch,
        NovelDocumentRuntime document,
        long revision)
    {
        if (revision == document.Revision)
        {
            return new NovelDocumentRevision(
                runtime.BookId,
                branch.BranchId,
                document.DocumentId,
                document.Kind,
                document.Title,
                document.Revision,
                document.History.LastOrDefault(h => h.Revision == document.Revision)?.ParentRevision,
                document.ContentHash,
                document.Blocks,
                new Dictionary<string, long>(document.BlockVersions, StringComparer.Ordinal),
                document.CommittedBy,
                document.SourceTaskId,
                document.CommittedAt,
                document.TransactionId,
                document.RestoredFromRevision,
                document.Message);
        }

        var meta = document.RevisionMeta[revision];
        var content = ReadContent(runtime, meta.ContentHash);
        return new NovelDocumentRevision(
            runtime.BookId,
            branch.BranchId,
            document.DocumentId,
            content.Kind,
            content.Title,
            meta.Revision,
            meta.PreviousRevision,
            meta.ContentHash,
            content.Blocks,
            new Dictionary<string, long>(meta.BlockVersions, StringComparer.Ordinal),
            meta.CommittedBy,
            meta.SourceTaskId,
            meta.CommittedAt,
            document.TransactionId,
            meta.RestoredFromRevision,
            meta.Message);
    }

    private static void ValidateBlocks(IReadOnlyList<NovelBlock> blocks)
    {
        if (blocks.Count > 10000)
        {
            throw new NovelException(NovelErrorCodes.LimitExceeded, "块数超过上限");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in blocks)
        {
            RequireValidId(block.BlockId, "blockId");
            if (!seen.Add(block.BlockId))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, $"重复的 blockId：{block.BlockId}");
            }

            if (block.Text.Length > 1_000_000)
            {
                throw new NovelException(NovelErrorCodes.LimitExceeded, $"块 {block.BlockId} 超长");
            }
        }
    }

    /// <summary>
    /// 作者范文/反例的上限与 id 约定（#1121）：只有作者块占名额，AI 块带同一 BlockKind 只是普通基线文本。
    /// 超限按非法请求拒绝，不当成可修复的冲突重试。
    /// </summary>
    private static void ValidateStyleSamples(IReadOnlyList<NovelBlock> blocks)
    {
        if (NovelStyleSamples.Validate(blocks) is { } failure)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, failure);
        }
    }

    private static string NewTransactionId()
        => "tx-" + Guid.NewGuid().ToString("N")[..32];

    /// <summary>
    /// 核实调用者给出的 BaseSnapshot 是服务端真实快照（修订向量 + 冻结结构逐项比对），
    /// 不信任调用方篡改；不一致 fail closed。
    /// </summary>
    private void VerifyGenuineSnapshot(NovelBookRuntime runtime, NovelBranchRuntime branch, NovelSnapshot snapshot)
    {
        if (!string.Equals(snapshot.BookId, runtime.BookId, StringComparison.Ordinal)
            || !string.Equals(snapshot.BranchId, branch.BranchId, StringComparison.Ordinal))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "BaseSnapshot 的书/分支与真实快照不符");
        }

        if (snapshot.Revision > branch.Revision || !branch.RevisionVectors.TryGetValue(snapshot.Revision, out var vector))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "BaseSnapshot 修订不是服务端真实快照");
        }

        // 基线必须匹配该分支在该修订的历史值，不能用当前 runtime 基线代替旧快照。
        var baselines = BaselineAt(branch, snapshot.Revision);
        if (baselines.Canon != snapshot.CanonRevision || baselines.Intent != snapshot.IntentRevision)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "BaseSnapshot 基线与真实历史不符");
        }

        if (vector.Count != snapshot.DocumentRevisions.Count)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "BaseSnapshot 文档向量与真实快照不符");
        }

        foreach (var pair in vector)
        {
            if (!snapshot.DocumentRevisions.TryGetValue(pair.Key, out var provided) || provided != pair.Value)
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "BaseSnapshot 文档向量与真实快照不符");
            }
        }

        var expectedStructure = NovelJson.Hash(StructureAt(branch, snapshot.Revision).ToList());
        var providedStructure = NovelJson.Hash(snapshot.Structure.ToList());
        if (!string.Equals(expectedStructure, providedStructure, StringComparison.Ordinal))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "BaseSnapshot 结构与真实快照不符");
        }

        _ = runtime;
    }

    /// <summary>
    /// 读集与基线校验（提交/恢复/派生共用）：依赖修订 CAS；Complete=false 时任何基线之后
    /// 的写范围外变化都保守冲突。
    /// </summary>
    private NovelCommitResult? ValidateReadSetAndBase(
        NovelBookRuntime runtime,
        NovelBranchRuntime branch,
        NovelReadSet readSet,
        NovelSnapshot? baseSnapshot,
        IReadOnlyCollection<string> writeDocumentIds)
    {
        ArgumentNullException.ThrowIfNull(readSet);
        var mismatched = new List<string>();
        foreach (var dependency in readSet.Dependencies)
        {
            if (!branch.Documents.TryGetValue(dependency.DocumentId, out var document)
                || document.Revision != dependency.Revision)
            {
                mismatched.Add(dependency.DocumentId);
            }
        }

        if (mismatched.Count > 0)
        {
            return Conflict(NovelErrorCodes.ReadSetChanged, "读依赖版本已变化", runtime, branch.BranchId, mismatched);
        }

        // 显式基线指针依赖：指针改指别的文档/修订后，基于旧基线的生成必须拒绝（旧基线文档未改也算失效）。
        if (readSet.Baselines is { } expected
            && (expected.Canon != branch.CanonRevision || expected.Intent != branch.IntentRevision))
        {
            var baselineMismatch = new List<string>();
            if (expected.Canon != branch.CanonRevision)
            {
                baselineMismatch.Add(expected.Canon?.DocumentId ?? branch.CanonRevision?.DocumentId ?? "canon");
            }

            if (expected.Intent != branch.IntentRevision)
            {
                baselineMismatch.Add(expected.Intent?.DocumentId ?? branch.IntentRevision?.DocumentId ?? "intent");
            }

            return Conflict(
                NovelErrorCodes.ReadSetChanged,
                "作者基线指针已变化（生成基于旧基线）",
                runtime,
                branch.BranchId,
                baselineMismatch);
        }

        if (!readSet.Complete)
        {
            if (baseSnapshot is null)
            {
                throw new NovelException(
                    NovelErrorCodes.InvalidRequest, "读依赖不完整时必须提供 BaseSnapshot 才能保守校验");
            }
        }

        if (baseSnapshot is not null)
        {
            VerifyGenuineSnapshot(runtime, branch, baseSnapshot);
        }

        if (!readSet.Complete && baseSnapshot is not null)
        {
            var writes = writeDocumentIds.ToHashSet(StringComparer.Ordinal);
            foreach (var pair in branch.Documents)
            {
                var based = baseSnapshot.DocumentRevisions.TryGetValue(pair.Key, out var revision) ? revision : 0;
                if (pair.Value.Revision != based && !writes.Contains(pair.Key))
                {
                    mismatched.Add(pair.Key);
                }
            }

            if (mismatched.Count > 0)
            {
                return Conflict(NovelErrorCodes.ReadSetChanged, "基线之后存在未声明的依赖变化", runtime, branch.BranchId, mismatched);
            }
        }

        return null;
    }
}
