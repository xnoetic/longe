using System.Collections.Concurrent;
using System.Text;
using Longe.LocalStorage;
using Longe.Novel.Core;

namespace LongePlugins.NovelCore;

/// <summary>
/// 小说权威本地存储（N01/N03）。每作品一个 journal（append-only，单写事务），
/// 文档内容按哈希去重；跨进程用 <c>write.lock</c> 内核租约，进程内每书一把信号量。
/// 所有路径操作走 <see cref="OwnerOnlyPath"/>/<see cref="AtomicFile"/>，绝不直写权威文件。
/// </summary>
/// <remarks>
/// <para>
/// 读路径绝不修盘：遇到未换行的尾部（未提交 append）只忽略该尾段，返回已提交前缀；
/// 已换行但 JSON 损坏/链校验失败视为 corruption（fail closed）。
/// 只有持有 <c>write.lock</c> 且复核 journal identity 的写事务可以截断撕裂尾。
/// </para>
/// <para>
/// 内存缓存不是权威：读操作在书信号量内先复核 identity 并按磁盘长度重放新增已提交记录；
/// 任一次提交过程的失败都会把缓存标 stale，下一次读写严格从盘重建，绝不以长度相同跳过。
/// </para>
/// </remarks>
public sealed partial class LocalNovelStore : INovelStore, IStoryArchiveService, INovelMaintenanceService, IAsyncDisposable
{
    private const string JournalName = "journal.jsonl";
    private const string LockName = "write.lock";
    private const string ContentsDir = "contents";

    private static readonly TimeSpan LeaseBudget = TimeSpan.FromSeconds(5);

    private readonly string _root;
    private readonly string _booksDir;
    private readonly NovelStoreTestHooks _hooks;
    private readonly TimeProvider _time;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, NovelBookRuntime> _books = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<NovelSubscription>> _subscribers = new(StringComparer.Ordinal);
    private readonly List<Func<NovelMaintenanceEvent, CancellationToken, ValueTask>> _globalSubscribers = [];
    private readonly HashSet<Task> _backgroundTasks = [];
    private readonly object _backgroundGate = new();
    private readonly CancellationTokenSource _backgroundCts = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _activeCalls;
    private bool _closing;
    private bool _disposed;

    internal LocalNovelStore(
        string root,
        NovelStoreTestHooks? hooks = null,
        TimeProvider? timeProvider = null,
        Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        _root = Path.GetFullPath(root);
        _booksDir = Path.Combine(_root, "books");
        _hooks = hooks ?? NovelStoreTestHooks.None;
        _time = timeProvider ?? TimeProvider.System;
        _log = log;
    }

    /// <summary>激活前建立 owner-only 根目录；失败向上抛出，绝不静默假装已激活。</summary>
    internal void Startup()
    {
        OwnerOnlyPath.EnsureDirectory(_root);
        OwnerOnlyPath.EnsureDirectory(_booksDir);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Volatile.Write(ref _closing, true);
        _disposed = true;
        _backgroundCts.Cancel();
        if (Volatile.Read(ref _activeCalls) != 0)
        {
            await _drained.Task.ConfigureAwait(false);
        }

        Task[] pending;
        lock (_backgroundGate)
        {
            pending = [.. _backgroundTasks];
        }

        if (pending.Length > 0)
        {
            await Task.WhenAll(pending).ConfigureAwait(false);
        }

        foreach (var pair in _subscribers)
        {
            lock (pair.Value)
            {
                pair.Value.Clear();
            }
        }

        lock (_globalSubscribers)
        {
            _globalSubscribers.Clear();
        }

        foreach (var runtime in _books.Values)
        {
            await runtime.Semaphore.WaitAsync().ConfigureAwait(false);
            runtime.Semaphore.Release();
        }
    }

    /// <summary>接纳一次公开调用；关闭后拒绝新调用，drain 时等待已接纳调用退出。</summary>
    private IDisposable EnterCall()
    {
        while (true)
        {
            var count = Volatile.Read(ref _activeCalls);
            if (Volatile.Read(ref _closing))
            {
                throw new ObjectDisposedException(nameof(LocalNovelStore));
            }

            if (Interlocked.CompareExchange(ref _activeCalls, count + 1, count) == count)
            {
                if (Volatile.Read(ref _closing))
                {
                    ExitCall();
                    throw new ObjectDisposedException(nameof(LocalNovelStore));
                }

                return new CallHandle(this);
            }
        }
    }

    private void ExitCall()
    {
        if (Interlocked.Decrement(ref _activeCalls) == 0 && Volatile.Read(ref _closing))
        {
            _drained.TrySetResult();
        }
    }

    private sealed class CallHandle(LocalNovelStore store) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                store.ExitCall();
            }
        }
    }

    // ---------- 路径与探查 ----------

    private string BookDir(string bookId) => Path.Combine(_booksDir, bookId);

    private string JournalPath(string bookId) => Path.Combine(BookDir(bookId), JournalName);

    private string LockPath(string bookId) => Path.Combine(BookDir(bookId), LockName);

    private string ContentPath(string bookId, string hash)
        => Path.Combine(BookDir(bookId), ContentsDir, hash + ".json");

    private string BranchDir(string bookId, string branchId)
        => Path.Combine(BookDir(bookId), "branches", branchId);

    private string RecordDir(string bookId, string branchId, string kind, string recordId)
        => Path.Combine(
            BranchDir(bookId, branchId),
            "records",
            NovelJson.HashText(kind)[..16],
            NovelJson.HashText(recordId)[..32]);

    private string RecordPath(string bookId, string branchId, string kind, string recordId, long revision)
        => Path.Combine(RecordDir(bookId, branchId, kind, recordId), $"v{revision}.json");

    /// <summary>可区分 missing 的常规文件探查：链接/错误类型/权限故障 fail closed，不伪装成缺席。</summary>
    private static bool ProbeRegularFile(string path, string what)
    {
        var kind = LocalPathProbe.InspectKind(path);
        return kind switch
        {
            null => false,
            LocalPathEntryKind.RegularFile => true,
            _ => throw new NovelException(NovelErrorCodes.IdentityChanged, $"{what} 不是常规文件"),
        };
    }

    private bool JournalEntryExists(string bookId) => ProbeRegularFile(JournalPath(bookId), "journal");

    // ---------- 校验 ----------

    private static string? ValidateId(string? id, string what)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64)
        {
            return $"{what} 非法（1–64 个小写字母/数字/-/_）";
        }

        if (!char.IsAsciiLetterLower(id[0]) && !char.IsAsciiDigit(id[0]))
        {
            return $"{what} 必须以小写字母或数字开头";
        }

        return id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')
            ? null
            : $"{what} 只能包含小写字母/数字/-/_";
    }

    private static string? ValidateRequestId(string? requestId)
        => requestId is { Length: >= 1 and <= 128 } && requestId.All(static c => c is >= (char)0x21 and <= (char)0x7E)
            ? null
            : "requestId 非法（1–128 个可打印 ASCII）";

    private static NovelFailure? ValidateScope(NovelScope? scope)
    {
        if (scope is null)
        {
            return new NovelFailure(NovelErrorCodes.ScopeRequired, "缺少调用作用域");
        }

        if (string.IsNullOrWhiteSpace(scope.OwnerId)
            || !scope.OwnerId.StartsWith("human:", StringComparison.Ordinal)
            || scope.OwnerId.Length <= "human:".Length)
        {
            return new NovelFailure(NovelErrorCodes.ScopeRequired, "owner 必须是 human:<id> 主体");
        }

        return string.IsNullOrWhiteSpace(scope.AuthorityRef)
            ? new NovelFailure(NovelErrorCodes.ScopeRequired, "authority 不能为空")
            : null;
    }

    private static NovelFailure? ValidateActor(NovelActor? actor, NovelScope scope)
    {
        if (actor is null || string.IsNullOrEmpty(actor.Id))
        {
            return new NovelFailure(NovelErrorCodes.ScopeRequired, "缺少操作者");
        }

        return actor.Kind switch
        {
            NovelActorKind.Human when !string.Equals(actor.Id, scope.OwnerId, StringComparison.Ordinal)
                => new NovelFailure(NovelErrorCodes.Forbidden, "人类操作者必须等于 owner"),
            NovelActorKind.Agent when !HasNonEmptyPrefix(actor.Id, "session:")
                => new NovelFailure(NovelErrorCodes.Forbidden, "Agent 操作者必须是 session:<id>（id 非空）"),
            NovelActorKind.Task when !HasNonEmptyPrefix(actor.Id, "task:")
                => new NovelFailure(NovelErrorCodes.Forbidden, "Task 操作者必须是 task:<id>（id 非空）"),
            NovelActorKind.Human or NovelActorKind.Agent or NovelActorKind.Task => null,
            _ => new NovelFailure(NovelErrorCodes.Forbidden, "未知操作者种类"),
        };
    }

    private static bool HasNonEmptyPrefix(string value, string prefix)
        => value.StartsWith(prefix, StringComparison.Ordinal) && value.Length > prefix.Length;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static bool SameScope(NovelScope a, NovelScope b)
        => string.Equals(a.OwnerId, b.OwnerId, StringComparison.Ordinal)
            && string.Equals(a.AuthorityRef, b.AuthorityRef, StringComparison.Ordinal)
            && string.Equals(a.TenantId, b.TenantId, StringComparison.Ordinal)
            && string.Equals(a.WorkspaceId, b.WorkspaceId, StringComparison.Ordinal);

    private static string DeriveId(string prefix, params string?[] parts)
        => prefix + NovelJson.HashText(string.Join('\u001f', parts))[..32];

    private static string RequireValidId(string? id, string what)
        => ValidateId(id, what) is { } error ? throw new NovelException(NovelErrorCodes.InvalidRequest, error) : id!;

    // ---------- 书加载 / replay ----------

    private async ValueTask<NovelBookRuntime?> OpenBookAsync(
        string bookId,
        NovelScope scope,
        CancellationToken cancellation)
    {
        if (ValidateId(bookId, "bookId") is not null)
        {
            return null;
        }

        if (_books.TryGetValue(bookId, out var cached))
        {
            return SameScope(cached.Scope!, scope) ? cached : null;
        }

        if (!JournalEntryExists(bookId))
        {
            return null;
        }

        var runtime = await LoadBookAsync(bookId, cancellation).ConfigureAwait(false);
        if (!SameScope(runtime.Scope!, scope))
        {
            return null;
        }

        var winner = _books.GetOrAdd(bookId, runtime);
        return SameScope(winner.Scope!, scope) ? winner : null;
    }

    /// <summary>重置运行时状态，供从中断事务或被外部替换的 journal 严格重建。</summary>
    private static void ResetRuntime(NovelBookRuntime runtime)
    {
        runtime.Branches.Clear();
        runtime.Receipts.Clear();
        runtime.Sequence = 0;
        runtime.BookRevision = 0;
        runtime.UpdatedAt = default;
        runtime.Title = string.Empty;
        runtime.DefaultBranchId = "main";
        runtime.ChainHead = string.Empty;
        runtime.JournalLength = 0;
        runtime.Scope = null;
        runtime.CacheStale = false;
    }

    private async ValueTask<NovelBookRuntime> LoadBookAsync(string bookId, CancellationToken cancellation)
    {
        var journalPath = JournalPath(bookId);
        byte[] bytes;
        string identity;
        try
        {
            using var stream = OwnerOnlyPath.OpenFile(
                journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellation).ConfigureAwait(false);
            bytes = buffer.ToArray();
            // identity 从同一个 exact handle 捕获（journal 是可追加文件，保持 0600，不做只读 chmod）。
            identity = OwnerOnlyPath.DescribeIdentity(OwnerOnlyPath.CaptureFile(stream));
        }
        catch (NovelException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LocalPathSecurityException)
        {
            throw new NovelException(NovelErrorCodes.Corrupt, $"作品 journal 不可读：{ex.Message}", inner: ex);
        }

        var runtime = new NovelBookRuntime { BookId = bookId };
        runtime.JournalIdentitySummary = identity;
        runtime.JournalLength = ReplayJournal(runtime, bytes, 0, repairTornTail: false, bookId);
        if (runtime.Scope is null)
        {
            throw new NovelException(NovelErrorCodes.Corrupt, "作品 journal 缺少 create 记录");
        }

        return runtime;
    }

    /// <summary>读路径刷新：复核 identity；长度相同也必须复核，禁止同长度换 inode 后继续给旧缓存。</summary>
    private void RefreshForRead(NovelBookRuntime runtime)
    {
        var path = JournalPath(runtime.BookId);
        if (!runtime.CacheStale
            && runtime.JournalIdentitySummary is not null
            && ProbeRegularFile(path, "journal")
            && OwnerOnlyPath.MatchesIdentitySummary(path, runtime.JournalIdentitySummary))
        {
            long diskLength;
            using (var stream = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                diskLength = stream.Length;
            }

            if (diskLength == runtime.JournalLength)
            {
                return;
            }
        }

        ReloadForRead(runtime);
    }

    private void ReloadForRead(NovelBookRuntime runtime)
    {
        var path = JournalPath(runtime.BookId);
        if (!ProbeRegularFile(path, "journal"))
        {
            throw new NovelException(NovelErrorCodes.NotFound, "作品 journal 消失");
        }

        using var stream = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var identity = OwnerOnlyPath.DescribeIdentity(OwnerOnlyPath.CaptureFile(stream));
        ResetRuntime(runtime);
        runtime.JournalIdentitySummary = identity;
        runtime.JournalLength = ReplayJournal(runtime, bytes, 0, repairTornTail: false, runtime.BookId);
        if (runtime.Scope is null)
        {
            throw new NovelException(NovelErrorCodes.Corrupt, "作品 journal 缺少 create 记录");
        }

        if (!OwnerOnlyPath.MatchesIdentitySummary(path, identity))
        {
            throw new NovelException(NovelErrorCodes.IdentityChanged, "作品 journal identity 在读取期间变化");
        }
    }

    private async ValueTask<T?> WithReadAsync<T>(
        string bookId,
        NovelScope scope,
        NovelActor actor,
        Func<NovelBookRuntime, T?> read,
        CancellationToken cancellation)
        where T : class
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

        var runtime = await OpenBookAsync(bookId, scope, cancellation).ConfigureAwait(false);
        if (runtime is null)
        {
            return null;
        }

        await runtime.Semaphore.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            RefreshForRead(runtime);
            return read(runtime);
        }
        finally
        {
            runtime.Semaphore.Release();
        }
    }

    private long ReplayJournal(
        NovelBookRuntime runtime,
        byte[] bytes,
        long baseOffset,
        bool repairTornTail,
        string bookId)
    {
        var length = bytes.Length;
        var position = 0;
        long lastGoodEnd = baseOffset;
        var tornSegment = false;
        while (position < length)
        {
            var lineStart = position;
            while (position < length && bytes[position] != (byte)'\n')
            {
                position++;
            }

            if (position >= length)
            {
                tornSegment = lineStart < length;
                break;
            }

            var lineEnd = position;
            position++;
            var lineBytes = bytes[lineStart..lineEnd];
            if (lineBytes.Length == 0)
            {
                if (position < length)
                {
                    throw Corrupt(bookId, "journal 中间出现空行");
                }

                lastGoodEnd = baseOffset + position;
                continue;
            }

            JournalRecord record;
            try
            {
                record = NovelJson.Deserialize<JournalRecord>(Encoding.UTF8.GetString(lineBytes))
                    ?? throw new InvalidOperationException("journal 行为 null");
            }
            catch (Exception ex)
            {
                throw Corrupt(bookId, $"journal 行无法解析：{ex.Message}");
            }

            VerifyAndApply(runtime, record, bookId);
            lastGoodEnd = baseOffset + position;
        }

        if (tornSegment && repairTornTail)
        {
            using var stream = OwnerOnlyPath.OpenFile(
                JournalPath(bookId), FileMode.Open, FileAccess.Write, FileShare.Read);
            stream.SetLength(lastGoodEnd);
            stream.Flush(flushToDisk: true);
        }

        return lastGoodEnd;
    }

    private NovelException Corrupt(string bookId, string message)
        => new(NovelErrorCodes.Corrupt, $"作品 {bookId} 的 journal 损坏：{message}");

    private void VerifyAndApply(NovelBookRuntime runtime, JournalRecord record, string bookId)
    {
        if (record.Schema != 1)
        {
            throw new NovelException(NovelErrorCodes.UnsupportedFormat, $"不支持的 journal schema {record.Schema}");
        }

        if (record.Seq != runtime.Sequence + 1)
        {
            throw new NovelException(
                NovelErrorCodes.Corrupt,
                $"journal 序号不连续（期望 {runtime.Sequence + 1}，实得 {record.Seq}）");
        }

        if (!string.Equals(record.PrevChain, runtime.ChainHead, StringComparison.Ordinal))
        {
            throw new NovelException(NovelErrorCodes.Corrupt, "journal hash chain 断链");
        }

        var savedChain = record.Chain;
        record.Chain = string.Empty;
        var expected = NovelJson.HashText(record.PrevChain + "\u001f" + NovelJson.Serialize(record));
        record.Chain = savedChain;
        if (!string.Equals(expected, savedChain, StringComparison.Ordinal))
        {
            throw new NovelException(NovelErrorCodes.Corrupt, "journal hash chain 校验失败");
        }

        _ = bookId;
        ApplyRecord(runtime, record);
    }

    private void ApplyRecord(NovelBookRuntime runtime, JournalRecord record)
    {
        runtime.Sequence = record.Seq;
        runtime.ChainHead = record.Chain;
        runtime.BookRevision = record.BookRevision;
        runtime.UpdatedAt = record.At;
        if (record.Scope is not null)
        {
            runtime.Scope = record.Scope;
        }

        if (record.Title is not null)
        {
            runtime.Title = record.Title;
        }

        if (record.DefaultBranchId is not null)
        {
            runtime.DefaultBranchId = record.DefaultBranchId;
        }

        var branch = GetOrCreateBranch(runtime, record.BranchId, record.At);
        if (record.Branch is not null)
        {
            branch.BaseBranchId = record.Branch.BaseBranchId;
            branch.BaseRevision = record.Branch.BaseRevision;
            branch.Label = record.Branch.Label;
            branch.CreatedAt = record.At;
            branch.Revision = record.BranchRevision;
            branch.CanonRevision = record.CanonRevision;
            branch.IntentRevision = record.IntentRevision;
            branch.BaselineHistory.Add(new BaselineSnapshot
            {
                Revision = record.BranchRevision,
                Canon = record.CanonRevision,
                Intent = record.IntentRevision,
            });
            if (record.Branch.IsDefault)
            {
                runtime.DefaultBranchId = branch.BranchId;
            }
        }
        else
        {
            branch.Revision = record.BranchRevision;
            if (record.CanonRevision is not null || record.IntentRevision is not null)
            {
                branch.CanonRevision = record.CanonRevision ?? branch.CanonRevision;
                branch.IntentRevision = record.IntentRevision ?? branch.IntentRevision;
                branch.BaselineHistory.Add(new BaselineSnapshot
                {
                    Revision = record.BranchRevision,
                    Canon = branch.CanonRevision,
                    Intent = branch.IntentRevision,
                });
            }
        }

        branch.UpdatedAt = record.At;

        foreach (var change in record.Docs)
        {
            ApplyDocument(runtime, branch, change, record);
        }

        foreach (var meta in record.Records)
        {
            branch.Records[RecordKey(meta.RecordKind, meta.RecordId)] = new NovelRecordRuntime
            {
                RecordKind = meta.RecordKind,
                RecordId = meta.RecordId,
                Revision = meta.Revision,
                TransactionId = record.TxId,
                UpdatedAt = record.At,
                UpdatedBy = record.ActorId,
            };
        }

        if (record.StructureJson is not null)
        {
            SetStructure(branch, branch.Revision, NovelJson.Deserialize<List<NovelStructureNode>>(record.StructureJson) ?? []);
        }

        // 读路径迁移：无版本旧记录按当前版本读入，未知高版本 fail closed（不猜解释）。
        foreach (var entity in record.Entities)
        {
            branch.Entities[entity.EntityId] = NovelArchiveSchema.Migrate(entity);
        }

        foreach (var claim in record.Claims)
        {
            var migrated = NovelArchiveSchema.Migrate(claim);
            branch.Claims[migrated.ClaimId] = migrated;
            // 断言历史按分支修订记账：按旧快照查询必须读到当时的断言语义，
            // 不能拿当前字典里的最新版本冒充历史（会读到未来来源/晚到决策）。
            if (!branch.ClaimHistory.TryGetValue(migrated.ClaimId, out var versions))
            {
                versions = [];
                branch.ClaimHistory[migrated.ClaimId] = versions;
            }

            versions.Add(new ClaimVersion
            {
                BranchRevision = branch.Revision,
                Claim = migrated,
                AuthorityDecision = string.Equals(record.Type, "archive.claim.decision", StringComparison.Ordinal),
            });
        }

        foreach (var relationship in record.Relationships)
        {
            branch.Relationships[relationship.RelationshipId] = relationship;
            if (record.DerivationVersion is not null)
            {
                // 派生来源标记落在 journal 的 derivationVersion 上（合同不新增字段），
                // 供后续派生判断“这条关系是作者手工写的还是派生写的”。
                branch.DerivedRelationshipIds.Add(relationship.RelationshipId);
            }
            else
            {
                branch.DerivedRelationshipIds.Remove(relationship.RelationshipId);
            }
        }

        foreach (var watermark in record.Watermarks)
        {
            var key = WatermarkKey(watermark.DocumentId, watermark.ExtractorVersion);
            branch.Watermarks[key] = new NovelDerivationWatermarkState
            {
                DocumentId = watermark.DocumentId,
                RequestedRevision = watermark.RequestedRevision,
                CompletedRevision = watermark.CompletedRevision,
                ExtractorVersion = watermark.ExtractorVersion,
                InputFingerprint = watermark.InputFingerprint,
                IndexedBlockIds = [.. watermark.IndexedBlockIds ?? []],
                PendingBlockIds = [.. watermark.PendingBlockIds ?? []],
                At = record.At,
            };

            if (watermark.CompletedRevision is { } coveredRevision)
            {
                var coverageKey = CoverageKey(watermark.DocumentId, watermark.ExtractorVersion, coveredRevision);
                if (!branch.Coverage.TryGetValue(coverageKey, out var coverage))
                {
                    coverage = new NovelCoverageRecord
                    {
                        DocumentId = watermark.DocumentId,
                        ExtractorVersion = watermark.ExtractorVersion,
                        Revision = coveredRevision,
                    };
                    branch.Coverage[coverageKey] = coverage;
                }

                // 每次派生都给出该修订的完整块级结论（已处理 + 待处理）：以最新一次声明为准替换，
                // 否则一次“只处理一个块”的旧声明会让后续整篇覆盖永远带着 pending。
                coverage.IndexedBlockIds.Clear();
                coverage.PendingBlockIds.Clear();
                foreach (var blockId in watermark.IndexedBlockIds ?? [])
                {
                    coverage.IndexedBlockIds.Add(blockId);
                }

                foreach (var blockId in watermark.PendingBlockIds ?? [])
                {
                    coverage.PendingBlockIds.Add(blockId);
                }
            }
        }

        foreach (var evt in record.Events)
        {
            branch.Outbox.Add(evt);
            branch.OutboxSequence = Math.Max(branch.OutboxSequence, evt.Sequence);
        }

        branch.RevisionVectors[branch.Revision] = branch.Documents.ToDictionary(
            pair => pair.Key, pair => pair.Value.Revision, StringComparer.Ordinal);

        if (!string.IsNullOrEmpty(record.RequestId) && record.Receipt is not null)
        {
            runtime.Receipts[record.RequestId] = record;
        }
    }

    private void ApplyDocument(NovelBookRuntime runtime, NovelBranchRuntime branch, JournalDocChange change, JournalRecord record)
    {
        var content = ReadContent(runtime, change.ContentHash);
        if (change.IsCreate)
        {
            if (branch.Documents.ContainsKey(change.DocumentId))
            {
                throw Corrupt(runtime.BookId, $"create 记录重复创建文档 {change.DocumentId}");
            }

            var created = new NovelDocumentRuntime
            {
                DocumentId = change.DocumentId,
                Kind = content.Kind,
                Title = content.Title,
                Revision = change.Revision,
                ContentHash = change.ContentHash,
                Blocks = content.Blocks,
                BlockVersions = new Dictionary<string, long>(change.BlockVersions, StringComparer.Ordinal),
                CommittedBy = change.CommittedBy,
                SourceTaskId = change.SourceTaskId,
                CommittedAt = change.CommittedAt,
                TransactionId = record.TxId,
                Message = change.Message,
            };
            foreach (var meta in (change.HistoryMeta ?? [])
                         .Where(m => m.Revision < change.Revision)
                         .OrderBy(m => m.Revision))
            {
                created.RevisionMeta[meta.Revision] = meta;
                created.History.Add(SummaryOf(runtime.BookId, branch.BranchId, meta, record));
            }

            created.RevisionMeta[change.Revision] = change;
            created.History.Add(SummaryOf(runtime.BookId, branch.BranchId, change, record));
            branch.Documents[change.DocumentId] = created;
            return;
        }

        if (!branch.Documents.TryGetValue(change.DocumentId, out var document))
        {
            throw Corrupt(runtime.BookId, $"更新了不存在的文档 {change.DocumentId}");
        }

        document.Kind = content.Kind;
        document.Title = content.Title;
        document.Revision = change.Revision;
        document.ContentHash = change.ContentHash;
        document.Blocks = content.Blocks;
        document.BlockVersions = new Dictionary<string, long>(change.BlockVersions, StringComparer.Ordinal);
        document.CommittedBy = change.CommittedBy;
        document.SourceTaskId = change.SourceTaskId;
        document.CommittedAt = change.CommittedAt;
        document.TransactionId = record.TxId;
        document.RestoredFromRevision = change.RestoredFromRevision;
        document.Message = change.Message;
        document.RevisionMeta[change.Revision] = change;
        document.History.Add(SummaryOf(runtime.BookId, branch.BranchId, change, record));
    }

    private static NovelRevisionSummary SummaryOf(string bookId, string branchId, JournalDocChange change, JournalRecord record)
        => new(
            BookId: bookId,
            BranchId: branchId,
            DocumentId: change.DocumentId,
            Revision: change.Revision,
            ParentRevision: change.PreviousRevision,
            ContentHash: change.ContentHash,
            ChangedBlockIds: change.ChangedBlockIds,
            CommittedBy: change.CommittedBy,
            SourceTaskId: change.SourceTaskId,
            CommittedAt: change.CommittedAt,
            TransactionId: record.TxId,
            RestoredFromRevision: change.RestoredFromRevision,
            Message: change.Message);

    private NovelContentFile ReadContent(NovelBookRuntime runtime, string hash)
    {
        var path = ContentPath(runtime.BookId, hash);
        if (!ProbeRegularFile(path, "content file"))
        {
            throw new NovelException(NovelErrorCodes.Corrupt, $"内容文件缺失：{hash}");
        }

        using var stream = OwnerOnlyPath.OpenReadOnlyFile(path);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var file = NovelJson.Deserialize<NovelContentFile>(reader.ReadToEnd())
            ?? throw new NovelException(NovelErrorCodes.Corrupt, $"内容文件无法解析：{hash}");
        if (!string.Equals(NovelJson.Hash(file), hash, StringComparison.Ordinal))
        {
            throw new NovelException(NovelErrorCodes.Corrupt, $"内容文件哈希不符（改过的正文不能冒充旧真稿）：{hash}");
        }

        return file;
    }

    private static void SetStructure(NovelBranchRuntime branch, long revision, List<NovelStructureNode> structure)
    {
        branch.Structure = structure;
        branch.StructureHistory.Add(new StructureSnapshot { Revision = revision, Structure = structure });
    }

    private static IReadOnlyList<NovelStructureNode> StructureAt(NovelBranchRuntime branch, long revision)
    {
        for (var i = branch.StructureHistory.Count - 1; i >= 0; i--)
        {
            if (branch.StructureHistory[i].Revision <= revision)
            {
                return branch.StructureHistory[i].Structure;
            }
        }

        return [];
    }

    private static BaselineSnapshot BaselineAt(NovelBranchRuntime branch, long revision)
    {
        for (var i = branch.BaselineHistory.Count - 1; i >= 0; i--)
        {
            if (branch.BaselineHistory[i].Revision <= revision)
            {
                return branch.BaselineHistory[i];
            }
        }

        return new BaselineSnapshot { Revision = 0 };
    }

    private NovelBranchRuntime GetOrCreateBranch(NovelBookRuntime runtime, string branchId, DateTimeOffset at)
    {
        if (runtime.Branches.TryGetValue(branchId, out var existing))
        {
            return existing;
        }

        var branch = new NovelBranchRuntime { BranchId = branchId, CreatedAt = at, UpdatedAt = at };
        runtime.Branches[branchId] = branch;
        return branch;
    }

    private static string RecordKey(string kind, string id) => kind + "\u001f" + id;

    private static string WatermarkKey(string documentId, string extractorVersion)
        => documentId + "\u001f" + extractorVersion;

    private static string CoverageKey(string documentId, string extractorVersion, long revision)
        => documentId + "\u001f" + extractorVersion + "\u001f" + revision.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // ---------- journal 追加 / 同步 ----------

    private void AppendJournal(NovelBookRuntime runtime, JournalRecord record)
    {
        record.Seq = runtime.Sequence + 1;
        record.PrevChain = runtime.ChainHead;
        record.Chain = string.Empty;
        record.Chain = NovelJson.HashText(record.PrevChain + "\u001f" + NovelJson.Serialize(record));

        var line = Encoding.UTF8.GetBytes(NovelJson.Serialize(record) + "\n");
        _hooks.BeforeJournalAppend?.Invoke(runtime.BookId, record.Type);
        using var stream = OwnerOnlyPath.OpenFile(
            JournalPath(runtime.BookId), FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        stream.Seek(0, SeekOrigin.End);
        stream.Write(line, 0, line.Length);
        _hooks.BeforeJournalFlush?.Invoke(runtime.BookId, record.Type);
        stream.Flush(flushToDisk: true);
        _hooks.AfterJournalFlush?.Invoke(runtime.BookId, record.Type);
        runtime.JournalLength += line.Length;
        runtime.JournalIdentitySummary ??= OwnerOnlyPath.CaptureIdentitySummaryIfExists(JournalPath(runtime.BookId));
    }

    /// <summary>
    /// 写路径同步（必须已持有 write.lock）：复核 identity；stale 或长度回退时从盘严格重建；
    /// 忽略并截断未提交撕裂尾。任何身份异常 fail closed。
    /// </summary>
    private void SyncJournalForWrite(NovelBookRuntime runtime)
    {
        var path = JournalPath(runtime.BookId);
        var exists = ProbeRegularFile(path, "journal");
        if (runtime.JournalIdentitySummary is null)
        {
            if (exists)
            {
                throw new NovelException(NovelErrorCodes.IdentityChanged, "journal 在未记录 identity 时出现");
            }

            runtime.CacheStale = false;
            return;
        }

        if (!exists || !OwnerOnlyPath.MatchesIdentitySummary(path, runtime.JournalIdentitySummary))
        {
            throw new NovelException(NovelErrorCodes.IdentityChanged, "作品 journal identity 变化");
        }

        if (runtime.CacheStale)
        {
            ReloadForWrite(runtime);
            return;
        }

        long diskLength;
        using (var stream = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            diskLength = stream.Length;
        }

        if (diskLength == runtime.JournalLength)
        {
            return;
        }

        if (diskLength < runtime.JournalLength)
        {
            ReloadForWrite(runtime);
            return;
        }

        using var read = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        read.Seek(runtime.JournalLength, SeekOrigin.Begin);
        using var buffer = new MemoryStream();
        read.CopyTo(buffer);
        var end = ReplayJournal(runtime, buffer.ToArray(), runtime.JournalLength, repairTornTail: true, runtime.BookId);

        if (!OwnerOnlyPath.MatchesIdentitySummary(path, runtime.JournalIdentitySummary!))
        {
            throw new NovelException(NovelErrorCodes.IdentityChanged, "作品 journal identity 在同步期间变化");
        }

        using var verify = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (verify.Length != end)
        {
            throw Corrupt(runtime.BookId, "journal 截断后长度不符");
        }

        runtime.JournalLength = end;
    }

    private void ReloadForWrite(NovelBookRuntime runtime)
    {
        var path = JournalPath(runtime.BookId);
        if (!ProbeRegularFile(path, "journal"))
        {
            throw new NovelException(NovelErrorCodes.NotFound, "作品 journal 消失");
        }

        using var stream = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var identity = OwnerOnlyPath.DescribeIdentity(OwnerOnlyPath.CaptureFile(stream));
        ResetRuntime(runtime);
        runtime.JournalIdentitySummary = identity;
        runtime.JournalLength = ReplayJournal(runtime, bytes, 0, repairTornTail: true, runtime.BookId);
        if (runtime.Scope is null)
        {
            throw new NovelException(NovelErrorCodes.Corrupt, "作品 journal 缺少 create 记录");
        }
    }

    // ---------- 事务执行 ----------

    private sealed class PendingFile
    {
        public required string Path { get; init; }

        public required object Payload { get; init; }

        /// <summary>内容寻址文件：已存在时必须 exact 验证（owner/type/hash）后复用，不覆盖。</summary>
        public bool ContentAddressed { get; init; }
    }

    private sealed class PlanOutcome
    {
        public JournalRecord? Record { get; init; }

        public List<PendingFile> Files { get; init; } = [];

        public NovelCommitResult? Failure { get; init; }
    }

    private async ValueTask<NovelCommitResult> RunPlannedAsync(
        NovelBookRuntime runtime,
        string requestId,
        string payloadHash,
        Func<PlanOutcome> plan,
        CancellationToken cancellation,
        string? notifyBranchId = null,
        Action<JournalRecord>? onCommitted = null)
    {
        await runtime.Semaphore.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            _hooks.BeforeLease?.Invoke(runtime.BookId);
            await using var lease = await AcquireLeaseAsync(runtime.BookId, cancellation).ConfigureAwait(false);
            SyncJournalForWrite(runtime);

            if (runtime.Receipts.TryGetValue(requestId, out var prior))
            {
                if (!string.Equals(prior.PayloadHash, payloadHash, StringComparison.Ordinal))
                {
                    return Conflict(NovelErrorCodes.RequestConflict, "同一 requestId 绑定了不同载荷", runtime, prior.BranchId);
                }

                onCommitted?.Invoke(prior);
                return new NovelCommitResult(NovelCommitStatus.Committed, Receipt: prior.Receipt! with { Replayed = true });
            }

            var outcome = plan();
            if (outcome.Failure is not null)
            {
                return outcome.Failure;
            }

            var record = outcome.Record
                ?? throw new InvalidOperationException("plan did not produce a journal record");
            // 统一以 RunPlannedAsync 的规范性 requestId/payloadHash 为准，避免各 planner 字段漂移
            // 导致首个重试就被误判 request-conflict。
            record.RequestId = requestId;
            record.PayloadHash = payloadHash;
            try
            {
                foreach (var file in outcome.Files)
                {
                    await WritePendingAsync(file, cancellation).ConfigureAwait(false);
                }

                _hooks.BeforeCommitPoint?.Invoke(runtime.BookId, record.Type);
                AppendJournal(runtime, record);
                _hooks.AfterCommitPoint?.Invoke(runtime.BookId, record.Type);
                ApplyRecord(runtime, record);
            }
            catch
            {
                // append/flush/Apply 任一异常：缓存可能领先或落后于盘，标 stale，下一次严格从盘核清。
                runtime.CacheStale = true;
                throw;
            }

            onCommitted?.Invoke(record);
            if (notifyBranchId is not null)
            {
                foreach (var evt in record.Events)
                {
                    NotifySubscribers(runtime, notifyBranchId, evt);
                }
            }

            return new NovelCommitResult(NovelCommitStatus.Committed, Receipt: record.Receipt);
        }
        finally
        {
            runtime.Semaphore.Release();
        }
    }

    private static async ValueTask WritePendingAsync(PendingFile file, CancellationToken cancellation)
    {
        if (file.ContentAddressed)
        {
            var expectedHash = Path.GetFileNameWithoutExtension(file.Path);
            if (ProbeRegularFile(file.Path, "content file"))
            {
                VerifyContentFile(file.Path, expectedHash);
                return;
            }

            await AtomicFile.WriteAsync(
                    file.Path,
                    (stream, ct) => WriteJsonAsync(stream, file.Payload, ct),
                    AtomicFilePermissions.OwnerOnly,
                    AtomicFileTargetExpectation.Missing,
                    cancellation)
                .ConfigureAwait(false);
            VerifyContentFile(file.Path, expectedHash);
            return;
        }

        await AtomicFile.WriteAsync(
                file.Path,
                (stream, ct) => WriteJsonAsync(stream, file.Payload, ct),
                AtomicFilePermissions.OwnerOnly,
                cancellation)
            .ConfigureAwait(false);
    }

    private static void VerifyContentFile(string path, string expectedHash)
    {
        using var stream = OwnerOnlyPath.OpenReadOnlyFile(path);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var file = NovelJson.Deserialize<NovelContentFile>(reader.ReadToEnd())
            ?? throw new NovelException(NovelErrorCodes.Corrupt, $"内容文件无法解析：{expectedHash}");
        if (!string.Equals(NovelJson.Hash(file), expectedHash, StringComparison.Ordinal))
        {
            throw new NovelException(NovelErrorCodes.Corrupt, $"内容文件哈希不符：{expectedHash}");
        }
    }

    private static async ValueTask WriteJsonAsync(Stream stream, object payload, CancellationToken cancellation)
    {
        var bytes = Encoding.UTF8.GetBytes(NovelJson.Serialize(payload));
        await stream.WriteAsync(bytes, cancellation).ConfigureAwait(false);
        await stream.FlushAsync(cancellation).ConfigureAwait(false);
    }

    private async ValueTask<IAsyncDisposable> AcquireLeaseAsync(string bookId, CancellationToken cancellation)
    {
        var path = LockPath(bookId);
        FileStream stream;
        try
        {
            stream = await ExclusiveLeaseWait.AcquireAsync(path, LeaseBudget, cancellation).ConfigureAwait(false);
        }
        catch (LocalPathLeaseException)
        {
            throw new NovelException(NovelErrorCodes.Busy, "作品写租约等待超时", retryable: true);
        }
        catch (Exception ex) when (ex is LocalPathSecurityException or IOException or UnauthorizedAccessException)
        {
            throw new NovelException(NovelErrorCodes.IdentityChanged, "作品写租约文件不可信：" + ex.Message, inner: ex);
        }

        return new LeaseHandle(stream);
    }

    private sealed class LeaseHandle(FileStream stream) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            stream.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    // ---------- 结果 helper ----------

    private static NovelCommitResult Conflict(
        string code,
        string message,
        NovelBookRuntime runtime,
        string branchId,
        IReadOnlyList<string>? mismatched = null,
        string? candidateRef = null)
    {
        var current = new Dictionary<string, long>(StringComparer.Ordinal);
        if (runtime.Branches.TryGetValue(branchId, out var branch))
        {
            foreach (var pair in branch.Documents)
            {
                current[pair.Key] = pair.Value.Revision;
            }
        }

        return new NovelCommitResult(
            NovelCommitStatus.Conflict,
            Conflict: new NovelConflict(code, message, current, candidateRef, mismatched));
    }

    private static NovelCommitResult DeniedResult(string code, string message)
        => new(NovelCommitStatus.ScopeDenied, Denied: new NovelFailure(code, message));

    // ---------- 订阅 ----------

    private void NotifySubscribers(NovelBookRuntime runtime, string branchId, NovelOutboxEvent evt)
    {
        var token = _backgroundCts.Token;
        if (token.IsCancellationRequested)
        {
            return;
        }

        Func<NovelMaintenanceEvent, CancellationToken, ValueTask>[] global;
        lock (_globalSubscribers)
        {
            global = [.. _globalSubscribers];
        }

        // 取消只经 callback 的 token 表达：Task.Run 不接收 token，否则卸载时“委托尚未开始就被取消”
        // 会产生 canceled task，令 DisposeAsync 的 WhenAll 抛 OperationCanceledException。
        foreach (var listener in global)
        {
            Track(Task.Run(
                () => InvokeListener(
                    () => listener(new NovelMaintenanceEvent(runtime.Scope!, new NovelStoreEvent(runtime.Scope!, runtime.BookId, branchId, evt)), token),
                    "novel maintenance subscriber"),
                CancellationToken.None));
        }

        if (!_subscribers.TryGetValue(runtime.BookId, out var subscriptions))
        {
            return;
        }

        NovelSubscription[] snapshot;
        lock (subscriptions)
        {
            snapshot = [.. subscriptions];
        }

        foreach (var subscription in snapshot)
        {
            if (!string.Equals(subscription.BranchId, branchId, StringComparison.Ordinal))
            {
                continue;
            }

            Track(Task.Run(
                () => InvokeListener(
                    () => subscription.Callback(new NovelStoreEvent(runtime.Scope!, runtime.BookId, branchId, evt), token),
                    "novel subscriber"),
                CancellationToken.None));
        }
    }

    private async Task InvokeListener(Func<ValueTask> invoke, string what)
    {
        try
        {
            await invoke().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 卸载/关闭：正常退出。
        }
        catch (Exception ex)
        {
            // 没有 log 时也必须可见：至少不吞进静默成功；宿主注入 log 前退化为 Trace。
            if (_log is null)
            {
                System.Diagnostics.Trace.TraceError($"{what} failed: {ex}");
            }
            else
            {
                _log($"{what} failed: {ex}");
            }
        }
    }

    private void Track(Task task)
    {
        lock (_backgroundGate)
        {
            _backgroundTasks.Add(task);
        }

        _ = task.ContinueWith(
            completed =>
            {
                lock (_backgroundGate)
                {
                    _backgroundTasks.Remove(completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private sealed class NovelSubscription
    {
        public required string BranchId { get; init; }

        public required NovelScope Scope { get; init; }

        public required NovelActor Actor { get; init; }

        public required Func<NovelStoreEvent, CancellationToken, ValueTask> Callback { get; init; }
    }
}

/// <summary>本地作品运行时状态。</summary>
internal sealed class NovelBookRuntime
{
    public required string BookId { get; init; }

    public NovelScope? Scope { get; set; }

    public string Title { get; set; } = string.Empty;

    public string DefaultBranchId { get; set; } = "main";

    public Dictionary<string, NovelBranchRuntime> Branches { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, JournalRecord> Receipts { get; } = new(StringComparer.Ordinal);

    public long Sequence { get; set; }

    public long BookRevision { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string ChainHead { get; set; } = string.Empty;

    public long JournalLength { get; set; }

    public string? JournalIdentitySummary { get; set; }

    public bool CacheStale { get; set; }

    public SemaphoreSlim Semaphore { get; } = new(1, 1);
}

/// <summary>分支运行时状态（基线随分支历史固定）。</summary>
internal sealed class NovelBranchRuntime
{
    public required string BranchId { get; init; }

    public string? BaseBranchId { get; set; }

    public long? BaseRevision { get; set; }

    public string? Label { get; set; }

    public long Revision { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public NovelDocumentRef? CanonRevision { get; set; }

    public NovelDocumentRef? IntentRevision { get; set; }

    public Dictionary<string, NovelDocumentRuntime> Documents { get; } = new(StringComparer.Ordinal);

    public List<NovelStructureNode> Structure { get; set; } = [];

    public List<StructureSnapshot> StructureHistory { get; } = [];

    public List<BaselineSnapshot> BaselineHistory { get; } = [];

    public Dictionary<long, Dictionary<string, long>> RevisionVectors { get; } = [];

    public Dictionary<string, NovelRecordRuntime> Records { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, StoryEntity> Entities { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, StoryClaim> Claims { get; } = new(StringComparer.Ordinal);

    /// <summary>断言按分支修订的历史版本（升序；按旧快照查询用）。</summary>
    public Dictionary<string, List<ClaimVersion>> ClaimHistory { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, StoryRelationship> Relationships { get; } = new(StringComparer.Ordinal);

    /// <summary>由派生路径写入的关系 id（作者手工关系不在其中，派生不得覆盖它们）。</summary>
    public HashSet<string> DerivedRelationshipIds { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, NovelDerivationWatermarkState> Watermarks { get; } = new(StringComparer.Ordinal);

    /// <summary>精确覆盖记录：document + extractor + revision → 块集合。</summary>
    public Dictionary<string, NovelCoverageRecord> Coverage { get; } = new(StringComparer.Ordinal);

    public List<NovelOutboxEvent> Outbox { get; } = [];

    public long OutboxSequence { get; set; }
}

/// <summary>
/// 断言在某个分支修订上的版本（按快照查询用）。
/// 可见性由来源向量决定（来源修订不得晚于快照里该文档的修订），与写入时刻无关；
/// <see cref="AuthorityDecision"/> 是作者决策/撤回，属于权威时间线上的事件，
/// 只对写入之后的分支修订可见（旧快照不会读到后来的决策）。
/// </summary>
internal sealed class ClaimVersion
{
    public long BranchRevision { get; init; }

    public required StoryClaim Claim { get; init; }

    public bool AuthorityDecision { get; init; }
}

/// <summary>分支结构在某个修订的快照。</summary>
internal sealed class StructureSnapshot
{
    public long Revision { get; init; }

    public List<NovelStructureNode> Structure { get; init; } = [];
}

/// <summary>分支基线（Canon/Intent）在某个修订的快照。</summary>
internal sealed class BaselineSnapshot
{
    public long Revision { get; init; }

    public NovelDocumentRef? Canon { get; init; }

    public NovelDocumentRef? Intent { get; init; }
}

/// <summary>文档运行时状态。</summary>
internal sealed class NovelDocumentRuntime
{
    public required string DocumentId { get; init; }

    public NovelDocumentKind Kind { get; set; }

    public string Title { get; set; } = string.Empty;

    public long Revision { get; set; }

    public string ContentHash { get; set; } = string.Empty;

    public IReadOnlyList<NovelBlock> Blocks { get; set; } = [];

    public Dictionary<string, long> BlockVersions { get; set; } = new(StringComparer.Ordinal);

    public string CommittedBy { get; set; } = string.Empty;

    public string? SourceTaskId { get; set; }

    public DateTimeOffset CommittedAt { get; set; }

    public string? TransactionId { get; set; }

    public long? RestoredFromRevision { get; set; }

    public string? Message { get; set; }

    public Dictionary<long, JournalDocChange> RevisionMeta { get; } = [];

    public List<NovelRevisionSummary> History { get; } = [];
}

/// <summary>附属记录运行时元数据。</summary>
internal sealed class NovelRecordRuntime
{
    public required string RecordKind { get; init; }

    public required string RecordId { get; init; }

    public long Revision { get; set; }

    public string? TransactionId { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string? UpdatedBy { get; set; }
}

/// <summary>派生水位运行时状态。</summary>
internal sealed class NovelDerivationWatermarkState
{
    public string DocumentId { get; set; } = string.Empty;

    public long RequestedRevision { get; set; }

    public long? CompletedRevision { get; set; }

    public string ExtractorVersion { get; set; } = string.Empty;

    public string? InputFingerprint { get; set; }

    public List<string> IndexedBlockIds { get; set; } = [];

    public List<string> PendingBlockIds { get; set; } = [];

    public DateTimeOffset At { get; set; }
}

/// <summary>
/// 一个精确覆盖单元：文档 + extractor 版本 + 具体修订 → 处理过/待处理的块集合。
/// 覆盖率必须按这个三元组判定；更新的水位不能替代旧修订的覆盖，也不能用“处理了一个块”冒充整篇。
/// </summary>
internal sealed class NovelCoverageRecord
{
    public required string DocumentId { get; init; }

    public required string ExtractorVersion { get; init; }

    public long Revision { get; init; }

    public HashSet<string> IndexedBlockIds { get; } = new(StringComparer.Ordinal);

    public HashSet<string> PendingBlockIds { get; } = new(StringComparer.Ordinal);
}
