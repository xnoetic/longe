using Longe.LocalStorage;
using Longe.Novel.Core;

namespace LongePlugins.NovelCore;

public sealed partial class LocalNovelStore
{
    // ---------- 提交 ----------

    /// <inheritdoc />
    public async ValueTask<NovelCommitResult> CommitAsync(
        NovelCommitRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        using var admission = EnterCall();
        if (ValidateScope(scope) is { } scopeFailure)
        {
            throw new NovelException(scopeFailure);
        }

        if (ValidateActor(actor, scope) is { } actorFailure)
        {
            throw new NovelException(actorFailure);
        }

        if (ValidateRequestId(request.RequestId) is { } requestError)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, requestError);
        }

        ArgumentNullException.ThrowIfNull(request.WriteScope);
        var runtime = await OpenBookAsync(request.WriteScope.BookId, scope, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "作品不存在或无权访问");
        var payloadHash = NovelJson.Hash(new
        {
            request.RequestId,
            request.ReadSet,
            request.WriteScope,
            request.Changes,
            request.Records,
            request.Message,
            request.SourceTaskId,
            request.EditGrant,
            request.BaselineUpdate,
            request.BaseSnapshot,
            ActorId = actor.Id,
        });
        return await RunPlannedAsync(
                runtime,
                request.RequestId,
                payloadHash,
                () => PlanCommit(runtime, request, actor, payloadHash),
                cancellation,
                notifyBranchId: request.WriteScope.BranchId)
            .ConfigureAwait(false);
    }

    private PlanOutcome PlanCommit(
        NovelBookRuntime runtime,
        NovelCommitRequest request,
        NovelActor actor,
        string payloadHash)
    {
        var scope = request.WriteScope;
        var branch = ResolveBranch(runtime, scope.BranchId)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "分支不存在");
        if (!string.Equals(scope.BookId, runtime.BookId, StringComparison.Ordinal))
        {
            return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.ScopeDenied, "写范围作品不符") };
        }

        var changes = request.Changes ?? [];
        var records = request.Records ?? [];
        if (changes.Count == 0 && records.Count == 0 && request.BaselineUpdate is null)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "提交没有任何改动");
        }

        // 同事务重复目标一律拒绝：避免从原值重复计划导致丢第一条/重复 revision/同路径覆盖。
        var changeTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (change.Kind != NovelChangeKind.EditStructure
                && change.DocumentId is { } documentId
                && !changeTargets.Add(documentId))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, $"同事务重复目标文档：{documentId}");
            }
        }

        var recordTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in records)
        {
            if (!recordTargets.Add(RecordKey(change.RecordKind, change.RecordId)))
            {
                throw new NovelException(
                    NovelErrorCodes.InvalidRequest, $"同事务重复附属记录：{change.RecordKind}/{change.RecordId}");
            }
        }

        var writeDocuments = new HashSet<string>(
            changes.Where(c => c.DocumentId is not null).Select(c => c.DocumentId!),
            StringComparer.Ordinal);
        var whitelist = scope.BlockIds;
        foreach (var change in changes)
        {
            var required = change.Kind switch
            {
                NovelChangeKind.CreateDocument => NovelWriteOperation.CreateDocument,
                NovelChangeKind.PatchBlocks => NovelWriteOperation.EditBlocks,
                NovelChangeKind.SetDocumentMetadata => NovelWriteOperation.EditMetadata,
                NovelChangeKind.EditStructure => NovelWriteOperation.ChangeStructure,
                _ => (NovelWriteOperation?)null,
            };
            if (required is null)
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "未知改动种类");
            }

            if (!scope.Operations.Contains(required.Value))
            {
                return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.ScopeDenied, $"写范围缺少操作 {required}") };
            }

            if (change.Kind != NovelChangeKind.EditStructure)
            {
                if (change.DocumentId is null || !scope.DocumentIds.Contains(change.DocumentId, StringComparer.Ordinal))
                {
                    return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.ScopeDenied, "写范围未覆盖目标文档") };
                }
            }
        }

        if (ValidateReadSetAndBase(runtime, branch, request.ReadSet, request.BaseSnapshot, writeDocuments) is { } readFailure)
        {
            return new PlanOutcome { Failure = readFailure };
        }

        var now = _time.GetUtcNow();
        var txId = NewTransactionId();
        var record = new JournalRecord
        {
            TxId = txId,
            Type = "commit",
            RequestId = request.RequestId,
            PayloadHash = payloadHash,
            ActorId = actor.Id,
            At = now,
            BookRevision = runtime.BookRevision + 1,
            BranchRevision = branch.Revision + 1,
            BranchId = branch.BranchId,
            Message = request.Message,
            SourceTaskId = request.SourceTaskId,
        };

        var files = new List<PendingFile>();
        var changedDocuments = new List<NovelChangedDocument>();
        var vector = branch.Documents.ToDictionary(pair => pair.Key, pair => pair.Value.Revision, StringComparer.Ordinal);
        List<NovelStructureNode>? workingStructure = null;

        foreach (var change in changes)
        {
            switch (change.Kind)
            {
                case NovelChangeKind.CreateDocument:
                    {
                        if (change.DocumentId is null || change.DocumentKind is null || string.IsNullOrWhiteSpace(change.Title))
                        {
                            throw new NovelException(NovelErrorCodes.InvalidRequest, "创建文档缺少 id/kind/title");
                        }

                        if (!Enum.IsDefined(change.DocumentKind.Value))
                        {
                            throw new NovelException(NovelErrorCodes.InvalidRequest, "未知文档种类");
                        }

                        if (branch.Documents.ContainsKey(change.DocumentId))
                        {
                            return new PlanOutcome
                            {
                                Failure = Conflict(NovelErrorCodes.AlreadyExists, "文档已存在", runtime, branch.BranchId, [change.DocumentId]),
                            };
                        }

                        var blocks = (change.InitialBlocks ?? []).ToList();
                        ValidateBlocks(blocks);
                        ValidateStyleSamples(blocks);
                        if (blocks.Any(b => !Enum.IsDefined(b.Ownership)))
                        {
                            throw new NovelException(NovelErrorCodes.InvalidRequest, "未知块归属");
                        }
                        if (CheckCreatedBlocks(actor, request.EditGrant, blocks) is { } createdDenied)
                        {
                            return new PlanOutcome { Failure = createdDenied };
                        }

                        if (whitelist is not null && whitelist.TryGetValue(change.DocumentId, out var allowed))
                        {
                            foreach (var block in blocks)
                            {
                                if (!allowed.Contains(block.BlockId, StringComparer.Ordinal))
                                {
                                    return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.ScopeDenied, "块不在写范围白名单") };
                                }
                            }
                        }

                        var content = new NovelContentFile { Kind = change.DocumentKind.Value, Title = change.Title, Blocks = blocks };
                        var hash = NovelJson.Hash(content);
                        files.Add(new PendingFile { Path = ContentPath(runtime.BookId, hash), Payload = content, ContentAddressed = true });
                        var changeDoc = new JournalDocChange
                        {
                            DocumentId = change.DocumentId,
                            Revision = 1,
                            ContentHash = hash,
                            BlockVersions = blocks.ToDictionary(b => b.BlockId, _ => 1L, StringComparer.Ordinal),
                            ChangedBlockIds = blocks.Select(b => b.BlockId).ToList(),
                            CommittedBy = actor.Id,
                            CommittedAt = now,
                            Message = request.Message,
                            // 来源任务属于不可变修订元数据：只在 outbox 携带会让 GetDocumentAsync
                            // 在跨重启/历史读取时丢失来源审计。
                            SourceTaskId = request.SourceTaskId,
                            IsCreate = true,
                        };
                        record.Docs.Add(changeDoc);
                        vector[change.DocumentId] = 1;
                        changedDocuments.Add(new NovelChangedDocument(
                            change.DocumentId, null, 1, hash, changeDoc.ChangedBlockIds));
                        break;
                    }

                case NovelChangeKind.PatchBlocks:
                    {
                        if (change.DocumentId is null || !branch.Documents.TryGetValue(change.DocumentId, out var document))
                        {
                            return new PlanOutcome
                            {
                                Failure = Conflict(NovelErrorCodes.NotFound, "目标文档不存在", runtime, branch.BranchId, [change.DocumentId ?? ""]),
                            };
                        }

                        var patches = change.BlockPatches ?? [];
                        if (patches.Count == 0)
                        {
                            throw new NovelException(NovelErrorCodes.InvalidRequest, "块补丁为空");
                        }

                        if (change.ExpectedRevision is { } expectedRevision && expectedRevision != document.Revision)
                        {
                            return new PlanOutcome
                            {
                                Failure = Conflict(NovelErrorCodes.StaleRevision, "目标文档修订已变化", runtime, branch.BranchId, [document.DocumentId]),
                            };
                        }

                        if (change.ExpectedRevision is null && patches.Any(p => p.ExpectedVersion is null))
                        {
                            throw new NovelException(
                                NovelErrorCodes.InvalidRequest,
                                "块补丁必须带文档级或块级 CAS，不允许盲写");
                        }

                        var applied = ApplyBlockPatches(
                            runtime, branch, actor, request.EditGrant, document, patches, whitelist);
                        if (applied.Failure is not null)
                        {
                            return new PlanOutcome { Failure = applied.Failure };
                        }

                        // 写作样例（范文/反例）的段数与字数上限在服务端收口（#1121）：
                        // 客户端提示只是提示，超限提交必须在这里被当成非法请求拒绝。
                        ValidateStyleSamples(applied.Blocks!);

                        var content = new NovelContentFile { Kind = document.Kind, Title = document.Title, Blocks = [.. applied.Blocks!] };
                        var hash = NovelJson.Hash(content);
                        files.Add(new PendingFile { Path = ContentPath(runtime.BookId, hash), Payload = content, ContentAddressed = true });
                        var changeDoc = new JournalDocChange
                        {
                            DocumentId = document.DocumentId,
                            PreviousRevision = document.Revision,
                            Revision = document.Revision + 1,
                            ContentHash = hash,
                            BlockVersions = applied.BlockVersions!,
                            ChangedBlockIds = applied.ChangedBlockIds!,
                            CommittedBy = actor.Id,
                            CommittedAt = now,
                            Message = request.Message,
                            SourceTaskId = request.SourceTaskId,
                        };
                        record.Docs.Add(changeDoc);
                        vector[document.DocumentId] = changeDoc.Revision;
                        changedDocuments.Add(new NovelChangedDocument(
                            document.DocumentId, document.Revision, changeDoc.Revision, hash, changeDoc.ChangedBlockIds));
                        break;
                    }

                case NovelChangeKind.SetDocumentMetadata:
                    {
                        if (change.DocumentId is null || !branch.Documents.TryGetValue(change.DocumentId, out var document))
                        {
                            return new PlanOutcome
                            {
                                Failure = Conflict(NovelErrorCodes.NotFound, "目标文档不存在", runtime, branch.BranchId, [change.DocumentId ?? ""]),
                            };
                        }

                        if (change.ExpectedRevision is null || change.ExpectedRevision != document.Revision)
                        {
                            return new PlanOutcome
                            {
                                Failure = Conflict(NovelErrorCodes.StaleRevision, "元数据更新的期望修订不符", runtime, branch.BranchId, [document.DocumentId]),
                            };
                        }

                        var title = change.Title ?? document.Title;
                        var content = new NovelContentFile { Kind = document.Kind, Title = title, Blocks = [.. document.Blocks] };
                        var hash = NovelJson.Hash(content);
                        files.Add(new PendingFile { Path = ContentPath(runtime.BookId, hash), Payload = content, ContentAddressed = true });
                        var changeDoc = new JournalDocChange
                        {
                            DocumentId = document.DocumentId,
                            PreviousRevision = document.Revision,
                            Revision = document.Revision + 1,
                            ContentHash = hash,
                            BlockVersions = new Dictionary<string, long>(document.BlockVersions, StringComparer.Ordinal),
                            ChangedBlockIds = [],
                            CommittedBy = actor.Id,
                            CommittedAt = now,
                            Message = request.Message,
                            SourceTaskId = request.SourceTaskId,
                        };
                        record.Docs.Add(changeDoc);
                        vector[document.DocumentId] = changeDoc.Revision;
                        changedDocuments.Add(new NovelChangedDocument(
                            document.DocumentId, document.Revision, changeDoc.Revision, hash, []));
                        break;
                    }

                case NovelChangeKind.EditStructure:
                    {
                        if (request.BaseSnapshot is null)
                        {
                            throw new NovelException(NovelErrorCodes.InvalidRequest, "结构编辑必须携带 BaseSnapshot");
                        }

                        if (change.Structure is not { } edit)
                        {
                            throw new NovelException(NovelErrorCodes.InvalidRequest, "缺少结构编辑内容");
                        }

                        // 结构 CAS：只因结构本身变化冲突；无关正文 head 增长不阻塞。
                        if (!string.Equals(
                                NovelJson.Hash(branch.Structure),
                                NovelJson.Hash(request.BaseSnapshot.Structure.ToList()),
                                StringComparison.Ordinal))
                        {
                            return new PlanOutcome
                            {
                                Failure = Conflict(NovelErrorCodes.StaleRevision, "结构自基线快照后已变化", runtime, branch.BranchId),
                            };
                        }

                        workingStructure ??= [.. branch.Structure];
                        var failure = ApplyStructureEdit(runtime, branch, edit, workingStructure);
                        if (failure is not null)
                        {
                            return new PlanOutcome { Failure = failure };
                        }

                        record.StructureJson = NovelJson.Serialize(workingStructure);
                        break;
                    }
            }
        }

        if (workingStructure is not null)
        {
            var structureVector = branch.Documents.ToDictionary(p => p.Key, p => p.Value.Revision, StringComparer.Ordinal);
            foreach (var change in record.Docs)
            {
                structureVector[change.DocumentId] = change.Revision;
            }

            var structureFailure = ValidateStructure(runtime, branch, workingStructure, structureVector);
            if (structureFailure is not null)
            {
                return new PlanOutcome { Failure = structureFailure };
            }
        }

        // 附属记录
        var recordRevisions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var change in records)
        {
            var failure = ValidateRecordKey(change);
            if (failure is not null)
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, failure);
            }

            var key = RecordKey(change.RecordKind, change.RecordId);
            branch.Records.TryGetValue(key, out var existing);
            long revision;
            if (existing is null)
            {
                if (change.ExpectedRevision is { } expected && expected != 0)
                {
                    return new PlanOutcome
                    {
                        Failure = Conflict(NovelErrorCodes.StaleRevision, "附属记录不存在但声明了期望修订", runtime, branch.BranchId),
                    };
                }

                revision = 1;
            }
            else
            {
                if (change.CreateOnly)
                {
                    return new PlanOutcome
                    {
                        Failure = Conflict(NovelErrorCodes.AlreadyExists, "附属记录已存在（CreateOnly）", runtime, branch.BranchId),
                    };
                }

                if (change.ExpectedRevision is { } expected && expected != existing.Revision)
                {
                    return new PlanOutcome
                    {
                        Failure = Conflict(NovelErrorCodes.StaleRevision, "附属记录修订已变化", runtime, branch.BranchId),
                    };
                }

                revision = existing.Revision + 1;
            }

            var file = new NovelRecordFile
            {
                RecordKind = change.RecordKind,
                RecordId = change.RecordId,
                Revision = revision,
                BodyJson = change.BodyJson,
                UpdatedAt = now,
                UpdatedBy = actor.Id,
                TransactionId = txId,
            };
            files.Add(new PendingFile
            {
                Path = RecordPath(runtime.BookId, branch.BranchId, change.RecordKind, change.RecordId, revision),
                Payload = file,
            });
            record.Records.Add(new JournalRecordMeta
            {
                RecordKind = change.RecordKind,
                RecordId = change.RecordId,
                Revision = revision,
            });
            recordRevisions[key] = revision;
        }

        // 基线引用
        NovelBaselineRefUpdate? baseline = request.BaselineUpdate;
        NovelDocumentRef? previousCanon = branch.CanonRevision;
        NovelDocumentRef? previousIntent = branch.IntentRevision;
        if (baseline is not null)
        {
            if (actor.Kind != NovelActorKind.Human)
            {
                return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.Forbidden, "基线引用只能由作者本人更新") };
            }

            var canonTouched = baseline.Canon is not null || baseline.CanonFollowsWrite;
            var intentTouched = baseline.Intent is not null || baseline.IntentFollowsWrite;
            if (canonTouched && !scope.Operations.Contains(NovelWriteOperation.UpdateCanonBaseline))
            {
                return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.ScopeDenied, "写范围缺少 UpdateCanonBaseline") };
            }

            if (intentTouched && !scope.Operations.Contains(NovelWriteOperation.UpdateAuthorIntent))
            {
                return new PlanOutcome { Failure = DeniedResult(NovelErrorCodes.ScopeDenied, "写范围缺少 UpdateAuthorIntent") };
            }

            // 对被修改的基线做 exact CAS：ExpectedCanon/ExpectedIntent 为 null 表示“预期当前不存在”，
            // 不是“跳过校验”；晚到的作者旧选择因此不能盲写覆盖。
            if (canonTouched && baseline.ExpectedCanon != branch.CanonRevision)
            {
                return new PlanOutcome { Failure = Conflict(NovelErrorCodes.StaleRevision, "正史基线 CAS 不符", runtime, branch.BranchId) };
            }

            if (intentTouched && baseline.ExpectedIntent != branch.IntentRevision)
            {
                return new PlanOutcome { Failure = Conflict(NovelErrorCodes.StaleRevision, "意图基线 CAS 不符", runtime, branch.BranchId) };
            }

            var resolvedCanon = ResolveBaselineRef(runtime, branch, record, baseline.Canon, baseline.CanonFollowsWrite);
            var resolvedIntent = ResolveBaselineRef(runtime, branch, record, baseline.Intent, baseline.IntentFollowsWrite);
            if (resolvedCanon is null && resolvedIntent is null && !canonTouched && !intentTouched)
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "基线更新没有任何变化");
            }

            if (canonTouched)
            {
                record.CanonRevision = resolvedCanon
                    ?? throw new NovelException(NovelErrorCodes.InvalidRequest, "CanonFollowsWrite 需要 Canon 文档 id");
            }

            if (intentTouched)
            {
                record.IntentRevision = resolvedIntent
                    ?? throw new NovelException(NovelErrorCodes.InvalidRequest, "IntentFollowsWrite 需要 Intent 文档 id");
            }
        }

        // outbox
        var sequence = branch.OutboxSequence;
        foreach (var changed in changedDocuments)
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
                    changed.DocumentId,
                    changed.PreviousRevision,
                    changed.Revision,
                    changed.ContentHash,
                    changed.ChangedBlockIds,
                    actor.Id,
                    request.SourceTaskId,
                    TransactionId: txId)));
        }

        foreach (var meta in record.Records)
        {
            sequence++;
            record.Events.Add(new NovelOutboxEvent(
                sequence,
                runtime.BookId,
                branch.BranchId,
                NovelOutboxEventKind.RecordAppended,
                txId,
                now,
                request.RequestId,
                actor.Id,
                Record: new NovelRecordAppendedEvent(meta.RecordKind, meta.RecordId, meta.Revision, txId)));
        }

        if (record.StructureJson is not null)
        {
            sequence++;
            record.Events.Add(new NovelOutboxEvent(
                sequence,
                runtime.BookId,
                branch.BranchId,
                NovelOutboxEventKind.StructureChanged,
                txId,
                now,
                request.RequestId,
                actor.Id));
        }

        if (baseline is not null && (record.CanonRevision is not null || record.IntentRevision is not null))
        {
            sequence++;
            record.Events.Add(new NovelOutboxEvent(
                sequence,
                runtime.BookId,
                branch.BranchId,
                NovelOutboxEventKind.BaselineUpdated,
                txId,
                now,
                request.RequestId,
                actor.Id,
                Baseline: new NovelBaselineUpdatedEvent(
                    previousCanon, record.CanonRevision, previousIntent, record.IntentRevision)));
        }

        record.Receipt = new NovelCommitReceipt(
            txId,
            request.RequestId,
            runtime.BookId,
            branch.BranchId,
            branch.Revision + 1,
            vector,
            changedDocuments,
            recordRevisions,
            sequence,
            now);
        return new PlanOutcome { Record = record, Files = files };
    }

    private NovelDocumentRef? ResolveBaselineRef(
        NovelBookRuntime runtime,
        NovelBranchRuntime branch,
        JournalRecord record,
        NovelDocumentRef? reference,
        bool followsWrite)
    {
        if (followsWrite)
        {
            if (reference is null)
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "FollowsWrite 需要文档 id");
            }

            var change = record.Docs.FirstOrDefault(d => string.Equals(d.DocumentId, reference.DocumentId, StringComparison.Ordinal));
            if (change is null)
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "FollowsWrite 引用的文档不在本事务改动中");
            }

            return new NovelDocumentRef(change.DocumentId, change.Revision);
        }

        if (reference is null)
        {
            return null;
        }

        if (!branch.Documents.TryGetValue(reference.DocumentId, out var document)
            || !document.RevisionMeta.ContainsKey(reference.Revision))
        {
            throw new NovelException(NovelErrorCodes.SourceUnresolved, "基线引用指向不存在的文档修订");
        }

        _ = runtime;
        return reference;
    }

    // ---------- 块补丁 ----------

    private sealed class PatchOutcome
    {
        public IReadOnlyList<NovelBlock>? Blocks { get; init; }

        public Dictionary<string, long>? BlockVersions { get; init; }

        public List<string>? ChangedBlockIds { get; init; }

        public NovelCommitResult? Failure { get; init; }
    }

    private PatchOutcome ApplyBlockPatches(
        NovelBookRuntime runtime,
        NovelBranchRuntime branch,
        NovelActor actor,
        NovelEditGrant? grant,
        NovelDocumentRuntime document,
        IReadOnlyList<NovelBlockPatch> patches,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? whitelist)
    {
        var blocks = document.Blocks.ToList();
        var versions = new Dictionary<string, long>(document.BlockVersions, StringComparer.Ordinal);
        // 事务入口统一按原始 blockVersions 做 CAS：同块多 patch（unlock→upsert→lock）都引用同一原始版本，
        // 不因自己上一条改变版本而互相冲突。
        var originalVersions = document.BlockVersions;
        var changed = new List<string>();
        var newRevision = document.Revision + 1;
        var allowed = whitelist is not null && whitelist.TryGetValue(document.DocumentId, out var list) ? list : null;

        string? Deny(NovelBlockPatch patch)
            => allowed is not null && !allowed.Contains(patch.BlockId, StringComparer.Ordinal)
                ? NovelErrorCodes.ScopeDenied
                : null;

        foreach (var patch in patches)
        {
            if (Deny(patch) is { } denyCode)
            {
                return new PatchOutcome
                {
                    Failure = DeniedResult(denyCode, $"块 {patch.BlockId} 不在写范围白名单"),
                };
            }

            var index = blocks.FindIndex(b => string.Equals(b.BlockId, patch.BlockId, StringComparison.Ordinal));
            var existing = index >= 0 ? blocks[index] : null;

            if (patch.Ownership is { } ownershipValue && !Enum.IsDefined(ownershipValue))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "未知块归属");
            }

            switch (patch.Kind)
            {
                case NovelBlockPatchKind.Upsert:
                    {
                        if (existing is null)
                        {
                            if (patch.ExpectedVersion is { } expectedNew && expectedNew != 0)
                            {
                                return Stale(patch.BlockId);
                            }

                            var ownership = patch.Ownership ?? (actor.Kind == NovelActorKind.Human
                                ? NovelBlockOwnership.Author
                                : NovelBlockOwnership.AiManaged);
                            if (actor.Kind != NovelActorKind.Human && ownership == NovelBlockOwnership.Author
                                && grant?.AuthorBlockEdit != true)
                            {
                                return new PatchOutcome { Failure = DeniedResult(NovelErrorCodes.OwnershipDenied, "Agent/Task 不能新建作者块") };
                            }

                            var locked = patch.Locked ?? false;
                            if (actor.Kind != NovelActorKind.Human && locked && grant?.LockedBlockEdit != true)
                            {
                                return new PatchOutcome { Failure = DeniedResult(NovelErrorCodes.BlockLocked, "Agent/Task 不能新建锁定块") };
                            }

                            var created = new NovelBlock(
                                patch.BlockId, patch.Text ?? string.Empty, ownership, locked, patch.BlockKind);
                            var position = patch.Position is { } p && p >= 0 && p <= blocks.Count ? p : blocks.Count;
                            blocks.Insert(position, created);
                            versions[patch.BlockId] = newRevision;
                            changed.Add(patch.BlockId);
                            break;
                        }

                        if (patch.ExpectedVersion is { } expected
                            && originalVersions.GetValueOrDefault(patch.BlockId, 0) != expected)
                        {
                            return Stale(patch.BlockId);
                        }

                        if (CheckExistingBlockEdit(actor, grant, existing, patch) is { } denied)
                        {
                            return new PatchOutcome { Failure = denied };
                        }

                        var newOwnership = patch.Ownership ?? existing.Ownership;
                        var newLocked = patch.Locked ?? existing.Locked;
                        var newText = patch.Text ?? existing.Text;
                        var newKind = patch.BlockKind ?? existing.BlockKind;
                        var updated = new NovelBlock(patch.BlockId, newText, newOwnership, newLocked, newKind);
                        if (updated != existing)
                        {
                            blocks[index] = updated;
                            versions[patch.BlockId] = newRevision;
                            changed.Add(patch.BlockId);
                        }

                        break;
                    }

                case NovelBlockPatchKind.Delete:
                    {
                        if (existing is null)
                        {
                            return Stale(patch.BlockId);
                        }

                        if (patch.ExpectedVersion is { } expectedDelete
                            && originalVersions.GetValueOrDefault(patch.BlockId, 0) != expectedDelete)
                        {
                            return Stale(patch.BlockId);
                        }

                        if (CheckExistingBlockEdit(actor, grant, existing, patch) is { } denied)
                        {
                            return new PatchOutcome { Failure = denied };
                        }

                        blocks.RemoveAt(index);
                        changed.Add(patch.BlockId);
                        break;
                    }

                case NovelBlockPatchKind.SetOwnership:
                    {
                        if (existing is null)
                        {
                            return Stale(patch.BlockId);
                        }

                        if (patch.ExpectedVersion is { } expectedOwnership
                            && originalVersions.GetValueOrDefault(patch.BlockId, 0) != expectedOwnership)
                        {
                            return Stale(patch.BlockId);
                        }

                        var ownership = patch.Ownership
                            ?? throw new NovelException(NovelErrorCodes.InvalidRequest, "SetOwnership 需要目标归属");
                        if (actor.Kind != NovelActorKind.Human && grant?.AuthorBlockEdit != true)
                        {
                            return new PatchOutcome { Failure = DeniedResult(NovelErrorCodes.OwnershipDenied, "只有作者可改变块归属") };
                        }

                        if (existing.Locked && grant?.LockedBlockEdit != true)
                        {
                            return new PatchOutcome { Failure = DeniedResult(NovelErrorCodes.BlockLocked, "锁定块需要明确授权") };
                        }

                        if (ownership != existing.Ownership)
                        {
                            blocks[index] = existing with { Ownership = ownership };
                            versions[patch.BlockId] = newRevision;
                            changed.Add(patch.BlockId);
                        }

                        break;
                    }

                case NovelBlockPatchKind.SetLocked:
                    {
                        if (existing is null)
                        {
                            return Stale(patch.BlockId);
                        }

                        if (patch.ExpectedVersion is { } expectedLocked
                            && originalVersions.GetValueOrDefault(patch.BlockId, 0) != expectedLocked)
                        {
                            return Stale(patch.BlockId);
                        }

                        var locked = patch.Locked
                            ?? throw new NovelException(NovelErrorCodes.InvalidRequest, "SetLocked 需要目标值");
                        if (actor.Kind != NovelActorKind.Human && grant?.LockedBlockEdit != true)
                        {
                            return new PatchOutcome { Failure = DeniedResult(NovelErrorCodes.BlockLocked, "只有作者可改变锁定") };
                        }

                        if (locked && existing.Locked != locked)
                        {
                            // 加锁是作者保护动作；Agent/Task 需显式锁块授权。
                            if (actor.Kind != NovelActorKind.Human && grant?.LockedBlockEdit != true)
                            {
                                return new PatchOutcome { Failure = DeniedResult(NovelErrorCodes.BlockLocked, "需要锁定授权") };
                            }
                        }

                        if (!locked && existing.Locked && actor.Kind != NovelActorKind.Human)
                        {
                            return new PatchOutcome { Failure = DeniedResult(NovelErrorCodes.BlockLocked, "只有作者可解锁") };
                        }

                        if (existing.Locked != locked)
                        {
                            blocks[index] = existing with { Locked = locked };
                            versions[patch.BlockId] = newRevision;
                            changed.Add(patch.BlockId);
                        }

                        break;
                    }

                case NovelBlockPatchKind.Move:
                    {
                        if (existing is null)
                        {
                            return Stale(patch.BlockId);
                        }

                        if (patch.ExpectedVersion is { } expectedMove
                            && originalVersions.GetValueOrDefault(patch.BlockId, 0) != expectedMove)
                        {
                            return Stale(patch.BlockId);
                        }

                        if (patch.Position is not { } position || position < 0 || position >= blocks.Count)
                        {
                            throw new NovelException(NovelErrorCodes.InvalidRequest, "Move 位置非法");
                        }

                        if (CheckExistingBlockEdit(actor, grant, existing, patch) is { } denied)
                        {
                            return new PatchOutcome { Failure = denied };
                        }

                        if (index != position)
                        {
                            blocks.RemoveAt(index);
                            blocks.Insert(position, existing);
                            versions[patch.BlockId] = newRevision;
                            changed.Add(patch.BlockId);
                        }

                        break;
                    }

                default:
                    throw new NovelException(NovelErrorCodes.InvalidRequest, "未知块补丁操作");
            }
        }

        _ = runtime;
        return new PatchOutcome { Blocks = blocks, BlockVersions = versions, ChangedBlockIds = changed };

        PatchOutcome Stale(string blockId)
            => new()
            {
                Failure = Conflict(NovelErrorCodes.StaleRevision, "块版本已变化", runtime, branch.BranchId, [document.DocumentId, blockId]),
            };
    }

    /// <summary>已存在块的单补丁编辑授权检查（提交与恢复共用）。</summary>
    private static NovelCommitResult? CheckExistingBlockEdit(
        NovelActor actor,
        NovelEditGrant? grant,
        NovelBlock existing,
        NovelBlockPatch patch)
    {
        if (actor.Kind == NovelActorKind.Human)
        {
            return existing.Locked && grant?.LockedBlockEdit != true
                ? DeniedResult(NovelErrorCodes.BlockLocked, "锁定块需要明确解锁或一次性授权")
                : null;
        }

        var isContentEdit = patch.Kind is NovelBlockPatchKind.Upsert or NovelBlockPatchKind.Delete or NovelBlockPatchKind.Move;
        if (existing.Ownership == NovelBlockOwnership.Author
            && (isContentEdit || patch.Ownership is not null)
            && grant?.AuthorBlockEdit != true)
        {
            return DeniedResult(NovelErrorCodes.OwnershipDenied, "Agent/Task 修改作者块需要一次性授权");
        }

        if (existing.Locked && grant?.LockedBlockEdit != true)
        {
            return DeniedResult(NovelErrorCodes.BlockLocked, "Agent/Task 修改锁定块需要一次性授权");
        }

        return null;
    }

    private static NovelCommitResult? CheckCreatedBlocks(
        NovelActor actor,
        NovelEditGrant? grant,
        IReadOnlyList<NovelBlock> blocks)
    {
        if (actor.Kind == NovelActorKind.Human)
        {
            return null;
        }

        foreach (var block in blocks)
        {
            if (block.Ownership == NovelBlockOwnership.Author && grant?.AuthorBlockEdit != true)
            {
                return DeniedResult(NovelErrorCodes.OwnershipDenied, "Agent/Task 不能创建作者块");
            }

            if (block.Locked && grant?.LockedBlockEdit != true)
            {
                return DeniedResult(NovelErrorCodes.BlockLocked, "Agent/Task 不能创建锁定块");
            }
        }

        return null;
    }

    /// <summary>结构统一校验：父节点存在、无 self/环、kind 合法、文档引用属于事务后文档向量。</summary>
    private static NovelCommitResult? ValidateStructure(
        NovelBookRuntime runtime,
        NovelBranchRuntime branch,
        List<NovelStructureNode> nodes,
        IReadOnlyDictionary<string, long> documentVector)
    {
        var ids = nodes.Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (!Enum.IsDefined(node.Kind))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "未知结构节点种类");
            }

            if (node.ParentId is { } parent && !ids.Contains(parent))
            {
                return Conflict(NovelErrorCodes.NotFound, "父结构节点不存在", runtime, branch.BranchId, [node.NodeId]);
            }

            if (node.DocumentId is { } documentId && !documentVector.ContainsKey(documentId))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "结构节点引用了不存在的文档");
            }
        }

        foreach (var node in nodes)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var current = node;
            while (current.ParentId is { } parent)
            {
                if (!seen.Add(current.NodeId))
                {
                    throw new NovelException(NovelErrorCodes.InvalidRequest, "结构存在环");
                }

                current = nodes.First(n => string.Equals(n.NodeId, parent, StringComparison.Ordinal));
            }

            if (!seen.Add(current.NodeId))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "结构存在环");
            }
        }

        return null;
    }

    private NovelCommitResult? ApplyStructureEdit(
        NovelBookRuntime runtime,
        NovelBranchRuntime branch,
        NovelStructureEdit edit,
        List<NovelStructureNode> structure)
    {
        RequireValidId(edit.NodeId, "nodeId");
        var index = structure.FindIndex(n => string.Equals(n.NodeId, edit.NodeId, StringComparison.Ordinal));
        switch (edit.Kind)
        {
            case NovelStructureEditKind.Upsert:
                {
                    if (edit.NodeKind is null)
                    {
                        throw new NovelException(NovelErrorCodes.InvalidRequest, "Upsert 结构缺少 node kind");
                    }

                    var parent = edit.ParentId;
                    if (parent is not null && structure.All(n => !string.Equals(n.NodeId, parent, StringComparison.Ordinal)))
                    {
                        return Conflict(NovelErrorCodes.NotFound, "父结构节点不存在", runtime, branch.BranchId, [edit.NodeId]);
                    }

                    var node = new NovelStructureNode(
                        edit.NodeId,
                        edit.NodeKind.Value,
                        parent,
                        edit.OrderKey ?? "000000",
                        edit.Title ?? string.Empty,
                        edit.DocumentId);
                    if (index >= 0)
                    {
                        structure[index] = node;
                    }
                    else
                    {
                        structure.Add(node);
                    }

                    break;
                }
            case NovelStructureEditKind.Delete:
                {
                    if (index < 0)
                    {
                        return Conflict(NovelErrorCodes.NotFound, "结构节点不存在", runtime, branch.BranchId, [edit.NodeId]);
                    }

                    if (structure.Any(n => string.Equals(n.ParentId, edit.NodeId, StringComparison.Ordinal)))
                    {
                        throw new NovelException(NovelErrorCodes.InvalidRequest, "存在子节点，不能删除");
                    }

                    structure.RemoveAt(index);
                    break;
                }
            case NovelStructureEditKind.Move:
                {
                    if (index < 0)
                    {
                        return Conflict(NovelErrorCodes.NotFound, "结构节点不存在", runtime, branch.BranchId, [edit.NodeId]);
                    }

                    structure[index] = structure[index] with
                    {
                        ParentId = edit.ParentId ?? structure[index].ParentId,
                        OrderKey = edit.OrderKey ?? structure[index].OrderKey,
                    };
                    break;
                }
            default:
                throw new NovelException(NovelErrorCodes.InvalidRequest, "未知结构操作");
        }

        return null;
    }

    private static string? ValidateRecordKey(NovelRecordChange change)
    {
        if (!IsBoundedRecordPart(change.RecordKind))
        {
            return "RecordKind 非法（1–128 个可打印 ASCII，不含 / 与反斜杠）";
        }

        if (!IsBoundedRecordPart(change.RecordId))
        {
            return "RecordId 非法（1–128 个可打印 ASCII，不含 / 与反斜杠）";
        }

        return change.BodyJson.Length > 1_000_000 ? "BodyJson 超长" : null;
    }

    private static bool IsBoundedRecordPart(string value)
        => value is { Length: >= 1 and <= 128 }
            && value.All(c => c is >= (char)0x21 and <= (char)0x7E && c is not '/' and not '\\');

    // ---------- 附属记录读取 ----------

    /// <inheritdoc />
    public async ValueTask<NovelCommitResult> AppendRecordsAsync(
        NovelRecordAppendRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        using var admission = EnterCall();
        if (ValidateScope(scope) is { } scopeFailure)
        {
            throw new NovelException(scopeFailure);
        }

        if (ValidateActor(actor, scope) is { } actorFailure)
        {
            throw new NovelException(actorFailure);
        }

        if (ValidateRequestId(request.RequestId) is { } requestError)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, requestError);
        }

        var runtime = await OpenBookAsync(request.BookId, scope, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "作品不存在或无权访问");
        var commit = new NovelCommitRequest(
            request.RequestId,
            new NovelReadSet([], Complete: true),
            new NovelWriteScope(request.BookId, request.BranchId, [], []),
            [],
            Records: request.Records,
            Message: request.Message,
            SourceTaskId: request.SourceTaskId);
        var payloadHash = NovelJson.Hash(new { request.RequestId, request.BookId, request.BranchId, request.Records, request.Message, request.SourceTaskId });
        return await RunPlannedAsync(
                runtime,
                request.RequestId,
                payloadHash,
                () =>
                {
                    var outcome = PlanCommit(runtime, commit, actor, payloadHash);
                    return outcome;
                },
                cancellation,
                notifyBranchId: request.BranchId)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<NovelRecordView>> QueryRecordsAsync(
        NovelRecordQuery query,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var views = await WithReadAsync(
                query.BookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, query.BranchId);
                    if (branch is null)
                    {
                        return (IReadOnlyList<NovelRecordView>)null!;
                    }

                    return branch.Records.Values
                        .Where(r => string.Equals(r.RecordKind, query.RecordKind, StringComparison.Ordinal))
                        .OrderBy(r => r.RecordId, StringComparer.Ordinal)
                        .Where(r => query.AfterRecordId is null || string.CompareOrdinal(r.RecordId, query.AfterRecordId) > 0)
                        .Take(Math.Max(1, Math.Min(query.Limit, 500)))
                        .Select(r => ReadRecordView(runtime, branch, r))
                        .Where(v => v is not null)
                        .Select(v => v!)
                        .ToList();
                },
                cancellation)
            .ConfigureAwait(false);
        return views ?? [];
    }

    /// <inheritdoc />
    public async ValueTask<NovelRecordView?> GetRecordAsync(
        string bookId,
        string branchId,
        string recordKind,
        string recordId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        var view = await WithReadAsync(
                bookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, branchId);
                    if (branch is null || !branch.Records.TryGetValue(RecordKey(recordKind, recordId), out var record))
                    {
                        return null;
                    }

                    return ReadRecordView(runtime, branch, record);
                },
                cancellation)
            .ConfigureAwait(false);
        return view;
    }

    private NovelRecordView? ReadRecordView(NovelBookRuntime runtime, NovelBranchRuntime branch, NovelRecordRuntime record)
    {
        var path = RecordPath(runtime.BookId, branch.BranchId, record.RecordKind, record.RecordId, record.Revision);
        if (!ProbeRegularFile(path, "record file"))
        {
            throw new NovelException(NovelErrorCodes.Corrupt, $"附属记录文件缺失：{record.RecordKind}/{record.RecordId}@v{record.Revision}");
        }

        using var stream = OwnerOnlyPath.OpenReadOnlyFile(path);
        using var reader = new StreamReader(stream);
        var file = NovelJson.Deserialize<NovelRecordFile>(reader.ReadToEnd());
        if (file is null)
        {
            throw new NovelException(NovelErrorCodes.Corrupt, "附属记录无法解析");
        }

        return new NovelRecordView(
            runtime.BookId,
            branch.BranchId,
            file.RecordKind,
            file.RecordId,
            file.Revision,
            file.BodyJson,
            file.UpdatedAt,
            file.UpdatedBy,
            file.TransactionId);
    }

    // ---------- outbox / 订阅 / 维护 ----------

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<NovelOutboxEvent>> ReadOutboxAsync(
        NovelOutboxQuery query,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var events = await WithReadAsync(
                query.BookId,
                scope,
                actor,
                runtime =>
                {
                    var branch = ResolveBranch(runtime, query.BranchId);
                    if (branch is null)
                    {
                        return (IReadOnlyList<NovelOutboxEvent>)null!;
                    }

                    return branch.Outbox
                        .Where(e => e.Sequence > query.AfterSequence)
                        .OrderBy(e => e.Sequence)
                        .Take(Math.Max(1, Math.Min(query.Max, 1000)))
                        .ToList();
                },
                cancellation)
            .ConfigureAwait(false);
        return events ?? [];
    }

    /// <inheritdoc />
    public IDisposable Subscribe(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        Func<NovelStoreEvent, CancellationToken, ValueTask> listener)
    {
        ThrowIfDisposed();
        using var admission = EnterCall();
        ArgumentNullException.ThrowIfNull(listener);
        if (ValidateScope(scope) is { } scopeFailure)
        {
            throw new NovelException(scopeFailure);
        }

        if (ValidateActor(actor, scope) is { } actorFailure)
        {
            throw new NovelException(actorFailure);
        }

        var subscription = new NovelSubscription
        {
            BranchId = branchId,
            Scope = scope,
            Actor = actor,
            Callback = listener,
        };
        var list = _subscribers.GetOrAdd(bookId, _ => []);
        lock (list)
        {
            list.Add(subscription);
        }

        return new SubscriptionHandle(() =>
        {
            if (_subscribers.TryGetValue(bookId, out var current))
            {
                lock (current)
                {
                    current.Remove(subscription);
                }
            }
        });
    }

    /// <inheritdoc />
    public IDisposable SubscribeAll(Func<NovelMaintenanceEvent, CancellationToken, ValueTask> listener)
    {
        ThrowIfDisposed();
        using var admission = EnterCall();
        ArgumentNullException.ThrowIfNull(listener);
        lock (_globalSubscribers)
        {
            _globalSubscribers.Add(listener);
        }

        return new SubscriptionHandle(() =>
        {
            lock (_globalSubscribers)
            {
                _globalSubscribers.Remove(listener);
            }
        });
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<NovelBookScopeHandle>> ScanBooksAsync(
        int limit = 200,
        string? afterBookId = null,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        using var admission = EnterCall();
        var handles = new List<NovelBookScopeHandle>();
        if (!Directory.Exists(_booksDir))
        {
            return handles;
        }

        foreach (var dir in Directory.EnumerateDirectories(_booksDir))
        {
            var bookId = Path.GetFileName(dir);
            if (ValidateId(bookId, "bookId") is not null
                || (afterBookId is not null && string.CompareOrdinal(bookId, afterBookId) <= 0)
                || !File.Exists(JournalPath(bookId)))
            {
                continue;
            }

            OwnerOnlyPath.ValidateDirectory(dir);
            var runtime = await LoadBookAsync(bookId, cancellation).ConfigureAwait(false);
            handles.Add(new NovelBookScopeHandle(
                runtime.BookId,
                runtime.Scope!,
                runtime.Title,
                runtime.DefaultBranchId,
                runtime.BookRevision,
                runtime.UpdatedAt));
            if (handles.Count >= Math.Max(1, Math.Min(limit, 1000)))
            {
                break;
            }
        }

        return handles.OrderBy(h => h.BookId, StringComparer.Ordinal).ToList();
    }

    private sealed class SubscriptionHandle(Action unsubscribe) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                unsubscribe();
            }
        }
    }
}
