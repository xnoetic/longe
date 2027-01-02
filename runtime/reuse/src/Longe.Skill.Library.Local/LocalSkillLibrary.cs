using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.LocalStorage;
using Longe.Subprocess;
using Longe.Workspace;

namespace Longe.Skill.Library.Local;

/// <summary>中央 Skill 库：单一 registry authority、不可变内容树、短期跨进程 writer lease。</summary>
public sealed class LocalSkillLibrary : ISkillLibrary, IDisposable, IAsyncDisposable
{
    private readonly string _directory;
    private readonly string _registryPath;
    private readonly LocalPathIdentity _directoryIdentity;
    private readonly Action<string>? _beforeSync;
    private readonly GitSkillSource? _git;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _watchGate = new();
    private readonly List<Action<long>> _watchers = [];
    private bool _disposed;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter() },
    };
    private sealed record Document(int SchemaVersion, long Revision, LibraryEntry[] Entries, ProjectActivation[] Activations);
    private sealed record Observed(Document Document, LocalPathIdentity? Identity, string? Hash);
    private sealed record Acquired(LocalContentSnapshot Content, string? Commit);

    /// <summary>打开 owner-only 库；构造不会获得长期 writer lease，也不加载执行内容。</summary>
    /// <param name="directory">明确的库根目录。</param>
    public LocalSkillLibrary(string directory) : this(directory, beforeSync: null) { }

    /// <summary>打开带 Git 获取能力的库；子进程由宿主的同一 runtime 管理。</summary>
    /// <param name="directory">库目录。</param>
    /// <param name="runtime">scope-owned 子进程 runtime。</param>
    /// <param name="gitExecutable">支持配置隔离的 Git 2.32+。</param>
    public LocalSkillLibrary(string directory, ISubprocessRuntime runtime, string gitExecutable = "git") : this(directory, beforeSync: null)
    { _git = new GitSkillSource(runtime, _directory, gitExecutable); }

    internal LocalSkillLibrary(string directory, Action<string>? beforeSync)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        // #122：库目录由宿主显式传入，只收绝对路径；相对路径会跟着进程的当前工作目录走，一律拒绝。
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Skill library directory must be an absolute path.", nameof(directory));
        _directory = Path.GetFullPath(directory);
        OwnerOnlyPath.EnsureDirectory(_directory);
        _directoryIdentity = OwnerOnlyPath.CaptureDirectory(_directory);
        _registryPath = Path.Combine(_directory, "registry.json");
        _beforeSync = beforeSync;
    }

    /// <summary>技能库 R-9。发现和按位置管理共用的用户级入口，不接受页面提供的路径。</summary>
    public static IReadOnlyList<SkillDiscoveryLocation> DiscoveryRoots() => LocalSkillDiscovery.DefaultRoots();

    /// <inheritdoc />
    public ValueTask<SkillDiscoverySnapshot> DiscoverAsync(CancellationToken cancellation = default)
        => RunAsync(token => LocalSkillDiscovery.ScanAsync(DiscoveryRoots(), token), cancellation);

    // R-13. RunAsync serializes access. Reuse only derived facts across pages, never an old
    // folder list or source bytes. A changed document gets a new key on the next scan.
    private readonly SkillReviewAnalysis _review = new();

    /// <summary>R-13。扫描时同时计算摘要线索。仍按目录真实来源去重。</summary>
    public ValueTask<SkillDiscoverySnapshot> DiscoverForReviewAsync(CancellationToken cancellation = default)
        => RunAsync(token => LocalSkillDiscovery.ScanAsync(DiscoveryRoots(), token, _review), cancellation);

    /// <inheritdoc />
    public ValueTask<SkillDocumentPreview> PreviewDiscoveredAsync(string identity, CancellationToken cancellation = default)
        => RunAsync(token => LocalSkillDiscovery.PreviewAsync(DiscoveryRoots(), identity, token), cancellation);

    /// <inheritdoc />
    public ValueTask<SkillLibrarySnapshot> ReadAsync(CancellationToken cancellation = default)
        => RunAsync(async token => View((await ReadDocumentAsync(token).ConfigureAwait(false)).Document), cancellation);

    /// <inheritdoc />
    public ValueTask<string> ResolveProjectAsync(string cwd, CancellationToken cancellation = default)
        => RunAsync(async token => ResolveProject(cwd, (await ReadDocumentAsync(token).ConfigureAwait(false)).Document), cancellation);

    /// <inheritdoc />
    public ValueTask<SkillLibrarySnapshot> ImportAsync(SkillSource source, string name, long expectedRevision,
        SkillManagementIntent intent, CancellationToken cancellation = default)
        => RunAsync(async token =>
        {
            ValidateIntent(intent);
            ValidateName(name);
            source = NormalizeSource(source);
            var identity = Identity(source);
            var content = await AcquireAsync(source, token).ConfigureAwait(false);
            return await MutateAsync(expectedRevision, async (state, ct) =>
            {
                var existing = state.Entries.FirstOrDefault(entry => entry.Identity == identity);
                if (existing is not null)
                {
                    if (existing.Current.Digest == content.Content.Digest && existing.Name == name) return state;
                    throw Conflict("Source is already imported; use check/update to preview changes.");
                }
                var revision = await StoreContentAsync(content, ct).ConfigureAwait(false);
                return state with { Entries = [.. state.Entries, new LibraryEntry(identity, name, source, revision, null)] };
            }, token).ConfigureAwait(false);
        }, cancellation);

    /// <summary>
    /// 技能库 R-1：只收用户看过的那一份，要不要启用和导入一次写成。来源在这之间变了、或者已经在库里（移出的也算），按冲突拒绝。
    /// </summary>
    /// <param name="source">来源。</param>
    /// <param name="alias">库内调用名称，也是用户级启用用的别名。</param>
    /// <param name="expectedDigest">用户看过的内容摘要。</param>
    /// <param name="enable">导入后是否在用户级启用。</param>
    /// <param name="expectedRevision">用户看到的管理版本。</param>
    /// <param name="intent">可信入口。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>导入后的管理记录。</returns>
    public ValueTask<SkillLibrarySnapshot> AddAsync(SkillSource source, string alias, string expectedDigest, bool enable,
        long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default)
        => RunAsync(async token =>
        {
            ValidateIntent(intent);
            ValidateName(alias);
            ValidateDigest(expectedDigest);
            source = NormalizeSource(source);
            var content = await AcquireAsync(source, token).ConfigureAwait(false);
            if (content.Content.Digest != expectedDigest) throw Conflict("Source changed since it was looked at; look again.");
            return await AddContentAsync(source, alias, content, enable, expectedRevision, token).ConfigureAwait(false);
        }, cancellation);

    /// <summary>R-10. Store a confirmed single-document proposal directly, without a temporary directory or a model-supplied path.</summary>
    public ValueTask<SkillLibrarySnapshot> AddDraftAsync(LocalContentSnapshot draft, string alias, bool enable,
        long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default)
        => RunAsync(async token =>
        {
            ValidateIntent(intent);
            ValidateName(alias);
            if (draft.Paths.Count != 1) throw new ArgumentException("One SKILL.md is required.");
            SkillDocument.Parse(draft.ReadText("SKILL.md")).Summarize("validation", "library");
            var source = new SkillSource(SkillSourceKind.Workbench, draft.Digest);
            return await AddContentAsync(source, alias, new(draft, null), enable, expectedRevision, token).ConfigureAwait(false);
        }, cancellation);

    private ValueTask<SkillLibrarySnapshot> AddContentAsync(SkillSource source, string alias, Acquired content, bool enable,
        long expectedRevision, CancellationToken token)
    {
        var identity = Identity(source);
        return MutateAsync(expectedRevision, async (state, ct) =>
        {
            if (state.Entries.Any(entry => entry.Identity == identity)) throw Conflict("Source is already imported.");
            var revision = await StoreContentAsync(content, ct).ConfigureAwait(false);
            return state with
            {
                Entries = [.. state.Entries, new LibraryEntry(identity, alias, source, revision, null)],
                Activations = enable ? [.. state.Activations, new(null, alias, identity)] : state.Activations,
            };
        }, token);
    }

    /// <inheritdoc />
    public ValueTask<SkillLibrarySnapshot> EnableAsync(string identity, string alias, bool userLevel, long expectedRevision,
        SkillManagementIntent intent, CancellationToken cancellation = default)
        => ChangeAsync(expectedRevision, intent, state =>
        {
            ValidateName(alias);
            RequireEntry(state, identity);
            var project = userLevel ? null : ResolveProject(intent.Cwd, state);
            // 与 ValidateDocument 的别名去重同一比较器（Windows OrdinalIgnoreCase）：
            // 仅大小写不同的别名在这里就以 Conflict 拒绝，而不是落到 InvalidDataException。
            var existing = state.Activations.FirstOrDefault(
                item => SamePath(item.Project, project) && string.Equals(item.Alias, alias, PathComparison));
            if (existing is not null)
            {
                // 同 identity 逐字节同别名才算幂等重入；仅大小写不同的别名按冲突拒绝，
                // 否则 CI 大小写不敏感的宿主上 Disable 的目标本身会含糊。
                if (existing.Identity == identity && string.Equals(existing.Alias, alias, StringComparison.Ordinal)) return state;
                throw Conflict($"Alias '{alias}' is already enabled from '{existing.Identity}' in '{project ?? "user"}'.");
            }
            return state with { Activations = [.. state.Activations, new(project, alias, identity)] };
        }, cancellation);

    /// <inheritdoc />
    public ValueTask<SkillLibrarySnapshot> DisableAsync(string alias, bool userLevel, long expectedRevision,
        SkillManagementIntent intent, CancellationToken cancellation = default)
        => ChangeAsync(expectedRevision, intent, state =>
        {
            ValidateName(alias);
            var project = userLevel ? null : ResolveProject(intent.Cwd, state);
            var remaining = state.Activations.Where(
                item => !SamePath(item.Project, project) || !string.Equals(item.Alias, alias, PathComparison)).ToArray();
            return remaining.Length == state.Activations.Length ? state : state with { Activations = remaining };
        }, cancellation);

    /// <inheritdoc />
    public ValueTask<SkillUpdatePreview> CheckAsync(string identity, SkillManagementIntent intent, CancellationToken cancellation = default)
        => RunAsync(async token =>
        {
            ValidateIntent(intent);
            var state = (await ReadDocumentAsync(token).ConfigureAwait(false)).Document;
            var entry = RequireEntry(state, identity);
            var candidate = await AcquireAsync(entry.Source, token).ConfigureAwait(false);
            return new SkillUpdatePreview(identity, state.Revision, entry.Current.Digest, candidate.Content.Digest,
                candidate.Commit, state.Activations.Where(item => item.Identity == identity)
                    .Select(item => item.Project ?? "*").Distinct(PathComparer).Order(PathComparer).ToArray());
        }, cancellation);

    /// <inheritdoc />
    public ValueTask<SkillLibrarySnapshot> UpdateAsync(string identity, string expectedDigest, long expectedRevision,
        SkillManagementIntent intent, CancellationToken cancellation = default)
        => RunAsync(async token =>
        {
            ValidateIntent(intent);
            ValidateDigest(expectedDigest);
            var state = (await ReadDocumentAsync(token).ConfigureAwait(false)).Document;
            ExpectRevision(state, expectedRevision);
            var entry = RequireEntry(state, identity);
            var acquired = await AcquireAsync(entry.Source, token).ConfigureAwait(false);
            if (acquired.Content.Digest != expectedDigest) throw Conflict("Source changed since the update preview; run check again.");
            return await MutateAsync(expectedRevision, async (current, ct) =>
            {
                var previous = RequireEntry(current, identity);
                var same = previous.Current.Digest == acquired.Content.Digest;
                if (same && await IntactAsync(previous.Current, ct).ConfigureAwait(false)) return current;
                var next = await StoreContentAsync(acquired, ct).ConfigureAwait(false);
                // 技能库 R-3：来源没变而存着的那一份坏了，就重新存一份，上一版不动。
                return Replace(current, same ? previous with { Current = next } : previous with { Current = next, Previous = previous.Current });
            }, token).ConfigureAwait(false);
        }, cancellation);

    /// <inheritdoc />
    public ValueTask<SkillLibrarySnapshot> RollbackAsync(string identity, long expectedRevision,
        SkillManagementIntent intent, CancellationToken cancellation = default)
        => RunAsync(async token =>
        {
            ValidateIntent(intent);
            return await MutateAsync(expectedRevision, async (state, ct) =>
            {
                var entry = RequireEntry(state, identity);
                var previous = entry.Previous ?? throw Conflict("No previous revision is retained.");
                await CaptureRevisionAsync(previous, ct).ConfigureAwait(false);
                return Replace(state, entry with { Current = previous, Previous = entry.Current });
            }, token).ConfigureAwait(false);
        }, cancellation);

    /// <inheritdoc />
    public ValueTask<SkillLibrarySnapshot> RemoveAsync(string identity, long expectedRevision,
        SkillManagementIntent intent, CancellationToken cancellation = default)
        => ChangeAsync(expectedRevision, intent, state =>
        {
            RequireEntry(state, identity);
            var uses = state.Activations.Where(item => item.Identity == identity).ToArray();
            if (uses.Length != 0) throw Conflict("Entry is enabled in: " + string.Join(", ", uses.Select(item => item.Project ?? "user")));
            // 逻辑移除不回收历史内容；仍在 turn 中的不可变快照绝不受影响。
            return state with { Entries = state.Entries.Where(item => item.Identity != identity).ToArray() };
        }, cancellation);

    /// <summary>技能库 R-3：移出只是隐藏，恢复以后和移出前一样；内容、两版和启用记录都不动。</summary>
    /// <param name="identity">目标条目。</param>
    /// <param name="removed">移出还是恢复。</param>
    /// <param name="expectedRevision">用户看到的管理版本。</param>
    /// <param name="intent">可信入口。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>改动后的管理记录。</returns>
    public ValueTask<SkillLibrarySnapshot> SetRemovedAsync(string identity, bool removed, long expectedRevision,
        SkillManagementIntent intent, CancellationToken cancellation = default)
        => ChangeAsync(expectedRevision, intent, state =>
        {
            var entry = RequireEntry(state, identity);
            return entry.Removed == removed ? state : Replace(state, entry with { Removed = removed });
        }, cancellation);

    /// <summary>
    /// 技能库 R-3：只留登记着的当前版和上一版，其余内容从磁盘上删掉。没有登记文件、或登记读不了时什么都不删。
    /// </summary>
    /// <param name="cancellation">协作取消。</param>
    public async ValueTask PruneAsync(CancellationToken cancellation = default)
        => await RunAsync(async token =>
        {
            using var lease = await LeaseAsync(token).ConfigureAwait(false);
            var (document, identity, _) = await ReadDocumentAsync(token).ConfigureAwait(false);
            var root = Path.Combine(_directory, "revisions");
            if (identity is null || !Directory.Exists(root)) return false;
            var wanted = document.Entries.SelectMany(entry => new[] { entry.Current.StorageId, entry.Previous?.StorageId }).ToHashSet(PathComparer);
            foreach (var path in Directory.EnumerateDirectories(root).Where(path => !wanted.Contains(Path.GetFileName(path))).ToArray())
            {
                token.ThrowIfCancellationRequested();
                OwnerOnlyPath.DeletePrivateTree(path, OwnerOnlyPath.CaptureDirectory(path, tightenPermissions: false));
            }
            return true;
        }, cancellation).ConfigureAwait(false);

    /// <inheritdoc />
    public ValueTask<LocalContentSnapshot> ReadContentAsync(string identity, string digest, CancellationToken cancellation = default)
        => RunAsync(async token =>
        {
            ValidateDigest(digest);
            var entry = RequireEntry((await ReadDocumentAsync(token).ConfigureAwait(false)).Document, identity);
            var revision = entry.Current.Digest == digest ? entry.Current
                : entry.Previous?.Digest == digest ? entry.Previous : throw Conflict("Requested revision is no longer addressable; load the skill again.");
            return await CaptureRevisionAsync(revision, token).ConfigureAwait(false);
        }, cancellation);

    /// <inheritdoc />
    public IDisposable Watch(Action<long> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        lock (_watchGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _watchers.Add(changed);
        }
        return new Subscription(this, changed);
    }

    private sealed class Subscription(LocalSkillLibrary owner, Action<long> callback) : IDisposable
    {
        public void Dispose() { lock (owner._watchGate) owner._watchers.Remove(callback); }
    }

    private ValueTask<SkillLibrarySnapshot> ChangeAsync(long revision, SkillManagementIntent intent,
        Func<Document, Document> change, CancellationToken cancellation)
        => RunAsync(async token =>
        {
            ValidateIntent(intent);
            return await MutateAsync(revision, (state, _) => ValueTask.FromResult(change(state)), token).ConfigureAwait(false);
        }, cancellation);

    private async ValueTask<T> RunAsync<T>(Func<CancellationToken, ValueTask<T>> action, CancellationToken cancellation)
    {
        lock (_watchGate) ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            OwnerOnlyPath.ValidateDirectory(_directory, _directoryIdentity);
            return await action(linked.Token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async ValueTask<SkillLibrarySnapshot> MutateAsync(long expectedRevision,
        Func<Document, CancellationToken, ValueTask<Document>> change, CancellationToken token)
    {
        using var lease = await LeaseAsync(token).ConfigureAwait(false);
        var leaseIdentity = OwnerOnlyPath.CaptureFile(lease);
        // writer lease 保证 revisions/ 下没有并发写者：diff 变更前后目录名即可定位
        // 本次 mutate 新落盘的 revision（含 StoreContentAsync 中途失败的半成品），
        // 注册表未发布时全部回收，不留无注册项引用的孤儿目录。
        var preExisting = SnapshotRevisionDirectories();
        var observed = await ReadDocumentAsync(token).ConfigureAwait(false);
        ExpectRevision(observed.Document, expectedRevision);
        var registryPublished = false;
        AtomicFilePublicationCapture? publication = null;
        try
        {
            var next = await change(observed.Document, token).ConfigureAwait(false);
            if (ReferenceEquals(next, observed.Document)) return View(next);
            next = next with { Revision = checked(observed.Document.Revision + 1) };
            ValidateDocument(next);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Json);
            if (bytes.Length > 8 * 1024 * 1024) throw new InvalidDataException("Skill library registry exceeds its size limit.");
            var expectation = observed.Identity is null ? AtomicFileTargetExpectation.Missing
                : AtomicFileTargetExpectation.Existing(observed.Identity, candidate => Matches(candidate, observed.Identity, observed.Hash!));
            publication = new AtomicFilePublicationCapture();
            OwnerOnlyPath.ValidateFile(lease, leaseIdentity);
            token.ThrowIfCancellationRequested();
            try
            {
                await AtomicFile.WriteAsync(_registryPath, (stream, ct) => stream.WriteAsync(bytes, ct),
                    AtomicFilePermissions.OwnerOnly, expectation, publication, token).ConfigureAwait(false);
                registryPublished = true;
            }
            catch (AtomicFileExpectationException exception) when (exception.InnerException is null)
            {
                throw Conflict("Registry changed at publication; refresh before retrying.");
            }
            OwnerOnlyPath.ValidateFile(lease, leaseIdentity);
            SyncDirectory(_directory);
            Action<long>[] callbacks;
            lock (_watchGate) callbacks = _disposed ? [] : _watchers.ToArray();
            // 提交后通知是 contained 路径，监听器异常不改变已发布事实。
            foreach (var callback in callbacks)
                try { callback(next.Revision); } catch (Exception exception) { Trace.TraceError("Skill library committed notification failed: {0}", exception); }
            return View(next);
        }
        catch (Exception failure)
        {
            if (!registryPublished && publication?.PublicationStarted != true)
            {
                CleanupNewRevisionDirs(preExisting, failure);
            }

            throw;
        }
    }

    private async ValueTask<FileStream> LeaseAsync(CancellationToken token)
    {
        try { return await ExclusiveLeaseWait.AcquireAsync(Path.Combine(_directory, ".writer"), WriterWaitBudget, token).ConfigureAwait(false); }
        catch (LocalPathLeaseException) { throw Conflict(WriterContended); }
    }

    private async ValueTask<Observed> ReadDocumentAsync(CancellationToken token)
    {
        using var opened = OwnerOnlyPath.OpenFileIfExists(_registryPath);
        if (opened is null) return new(new Document(1, 0, [], []), null, null);
        var bytes = await ReadBytesAsync(opened.Stream, token).ConfigureAwait(false);
        OwnerOnlyPath.ValidateFile(opened.Stream, opened.Identity);
        Document state;
        try { state = JsonSerializer.Deserialize<Document>(bytes, Json) ?? throw new InvalidDataException("Skill library registry is null."); }
        catch (JsonException exception) { throw new InvalidDataException("Skill library registry is corrupt.", exception); }
        ValidateDocument(state);
        return new(state, opened.Identity, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static async ValueTask<byte[]> ReadBytesAsync(FileStream stream, CancellationToken token)
    {
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("Skill library registry exceeds its size limit.");
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (stream.ReadByte() != -1) throw new IOException("Skill library registry changed during read.");
        return bytes;
    }

    private static bool Matches(string path, LocalPathIdentity identity, string hash)
    {
        using var stream = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        OwnerOnlyPath.ValidateFile(stream, identity);
        if (stream.Length > 8 * 1024 * 1024) return false;
        var matches = Convert.ToHexString(SHA256.HashData(stream)) == hash;
        OwnerOnlyPath.ValidateFile(stream, identity);
        return matches;
    }

    private async ValueTask<Acquired> AcquireAsync(SkillSource source, CancellationToken token)
    {
        LocalContentSnapshot snapshot;
        string? commit = null;
        if (source.Kind == SkillSourceKind.Workbench) throw Conflict("A confirmed draft has no external source.");
        if (source.Kind == SkillSourceKind.Git)
        {
            if (_git is null) throw new InvalidOperationException("Git source acquisition requires the optional subprocess runtime.");
            (snapshot, commit) = await _git.AcquireAsync(source, token).ConfigureAwait(false);
        }
        else snapshot = await LocalContentSnapshot.CaptureDirectoryAsync(source.Location, token).ConfigureAwait(false);
        // 解析策略与 UTF-8 在发布之前完成，不允许管理层保存运行时无法读取的 SKILL.md。
        SkillDocument.Parse(snapshot.ReadText("SKILL.md")).Summarize("validation", "library");
        return new(snapshot, commit);
    }

    private async ValueTask<SkillRevision> StoreContentAsync(Acquired acquired, CancellationToken token)
    {
        var storageId = Guid.NewGuid().ToString("N");
        var path = Path.Combine(_directory, "revisions", storageId);
        OwnerOnlyPath.EnsureDirectory(path);
        var directories = new HashSet<string>(PathComparer) { path };
        foreach (var relative in acquired.Content.Paths)
        {
            token.ThrowIfCancellationRequested();
            var target = Path.Combine(path, relative.Replace('/', Path.DirectorySeparatorChar));
            OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(target)!);
            for (var parent = Path.GetDirectoryName(target)!; !SamePath(parent, path); parent = Path.GetDirectoryName(parent)!)
                directories.Add(parent);
            var bytes = acquired.Content.ReadBytes(relative);
            await AtomicFile.WriteAsync(target, (stream, ct) => stream.WriteAsync(bytes, ct),
                AtomicFilePermissions.OwnerOnly, AtomicFileTargetExpectation.Missing, token).ConfigureAwait(false);
        }
        var stored = await LocalContentSnapshot.CaptureDirectoryAsync(path, token).ConfigureAwait(false);
        if (stored.Digest != acquired.Content.Digest) throw new IOException("Stored skill content differs from its verified source.");
        foreach (var directory in directories.OrderByDescending(item => item.Length)) SyncDirectory(directory);
        SyncDirectory(Path.GetDirectoryName(path)!);
        SyncDirectory(_directory);
        return new(stored.Digest, storageId, DateTimeOffset.UtcNow, acquired.Commit);
    }

    private async ValueTask<LocalContentSnapshot> CaptureRevisionAsync(SkillRevision revision, CancellationToken token)
    {
        ValidateRevision(revision);
        var snapshot = await LocalContentSnapshot.CaptureDirectoryAsync(Path.Combine(_directory, "revisions", revision.StorageId), token).ConfigureAwait(false);
        if (snapshot.Digest != revision.Digest) throw new InvalidDataException("Skill library revision content is corrupt.");
        return snapshot;
    }

    private async ValueTask<bool> IntactAsync(SkillRevision revision, CancellationToken token)
    {
        try { await CaptureRevisionAsync(revision, token).ConfigureAwait(false); return true; }
        catch (Exception exception) when (exception is not OperationCanceledException) { return false; }
    }

    private void SyncDirectory(string directory)
    {
        _beforeSync?.Invoke(directory);
        OwnerOnlyPath.SyncDirectory(directory);
    }

    private static void ValidateDocument(Document state)
    {
        if (state.SchemaVersion != 1 || state.Revision < 0 || state.Entries is null || state.Activations is null)
            throw new InvalidDataException("Unsupported or corrupt skill library registry.");
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in state.Entries)
        {
            if (entry is null || entry.Source is null || !identities.Add(entry.Identity) || entry.Identity != Identity(NormalizeSource(entry.Source)))
                throw new InvalidDataException("Skill library entry identity is invalid or duplicated.");
            ValidateName(entry.Name);
            ValidateRevision(entry.Current);
            if (entry.Previous is not null) ValidateRevision(entry.Previous);
        }
        var aliases = new HashSet<string>(PathComparer);
        foreach (var activation in state.Activations)
        {
            if (activation is null || !identities.Contains(activation.Identity)) throw new InvalidDataException("Skill activation has no matching entry.");
            ValidateName(activation.Alias);
            if (activation.Project is not null && (!Path.IsPathFullyQualified(activation.Project) || activation.Project != Path.TrimEndingDirectorySeparator(Path.GetFullPath(activation.Project))))
                throw new InvalidDataException("Skill activation project is not canonical.");
            if (!aliases.Add((activation.Project ?? "*") + "\0" + activation.Alias)) throw new InvalidDataException("Skill activation alias is duplicated.");
        }
    }

    private static SkillSource NormalizeSource(SkillSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Kind == SkillSourceKind.Workbench && source.Subdirectory == "" && source.RequestedRef is null)
        {
            ValidateDigest(source.Location);
            return source;
        }
        if (source.Kind == SkillSourceKind.Local)
        {
            if (!Path.IsPathFullyQualified(source.Location) || source.Subdirectory != "" || source.RequestedRef is not null)
                throw new ArgumentException("Local skill source requires one absolute directory.");
            return source with { Location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Location)) };
        }
        if (source.Kind != SkillSourceKind.Git || string.IsNullOrWhiteSpace(source.Location) || string.IsNullOrWhiteSpace(source.RequestedRef))
            throw new ArgumentException("Git source requires an explicit repository and ref.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(source.RequestedRef, "^[A-Za-z0-9][A-Za-z0-9._/-]{0,255}$") || source.RequestedRef.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Git ref must be an explicit branch, tag or commit without revision expressions.");
        if (Path.IsPathFullyQualified(source.Location)) source = source with { Location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Location)) };
        else if (!Uri.TryCreate(source.Location, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Git source must be an HTTPS repository without embedded credentials, or a local absolute repository directory.");
        if (source.Subdirectory.Length != 0)
            foreach (var segment in source.Subdirectory.Split('/')) ValidateName(segment);
        return source;
    }

    internal static string Identity(SkillSource source)
    {
        var key = Path.IsPathFullyQualified(source.Location) && OperatingSystem.IsWindows()
            ? source with { Location = source.Location.ToUpperInvariant() } : source;
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(key, Json)));
    }
    private static void ValidateRevision(SkillRevision revision)
    {
        if (revision is null || !Guid.TryParseExact(revision.StorageId, "N", out _)) throw new InvalidDataException("Skill revision storage identity is invalid.");
        ValidateDigest(revision.Digest);
    }
    private static void ValidateDigest(string digest)
    {
        if (digest is null || digest.Length != 64 || digest.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("Skill digest must be SHA-256.");
    }
    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name is "." or ".." || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')))
            throw new ArgumentException("Skill name must be one bounded ASCII name (letters, digits, dot, dash, underscore).");
    }
    private static void ValidateIntent(SkillManagementIntent intent)
    {
        if (intent is null || intent.Channel is not (SkillManagementChannel.DirectUserCommand or SkillManagementChannel.AuthenticatedWeb))
            throw new UnauthorizedAccessException("Skill library management requires a direct user gesture.");
        if (!Path.IsPathFullyQualified(intent.Cwd)) throw new ArgumentException("Skill management requires an absolute project cwd.");
        OwnerOnlyPath.ValidateDirectory(intent.Cwd, tightenPermissions: false);
    }
    private static string ResolveProject(string cwd, Document state)
    {
        if (!Path.IsPathFullyQualified(cwd)) throw new ArgumentException("Project cwd must be absolute.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var identity = OwnerOnlyPath.CaptureDirectory(full, tightenPermissions: false);
        try { full = Path.TrimEndingDirectorySeparator(WorkspacePaths.CanonicalizeDirectory(full)); }
        catch (WorkspaceException error) { throw new IOException("Project directory could not be resolved.", error); }
        // 先验证普通路径，再解析受信系统别名；解析结果必须仍是同一个 exact 目录。
        OwnerOnlyPath.ValidateDirectory(full, identity, tightenPermissions: false);
        for (string? directory = full; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            var marker = Path.Combine(directory, ".git");
            if (OwnerOnlyPath.ValidateFileOrDirectoryIfExists(marker)) return directory;
        }
        return state.Activations.Select(item => item.Project).Where(project => project is not null &&
            (SamePath(project, full) || full.StartsWith(project + Path.DirectorySeparatorChar, PathComparison)))
            .OrderByDescending(project => project!.Length).FirstOrDefault() ?? full;
    }
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static bool SamePath(string? one, string? two) => string.Equals(one, two, PathComparison);
    /// <summary>快照 revisions/ 下现存目录名（不存在 revisions 根时为空集）。</summary>
    private HashSet<string> SnapshotRevisionDirectories()
    {
        var revisionsRoot = Path.Combine(_directory, "revisions");
        var names = new HashSet<string>(PathComparer);
        if (Directory.Exists(revisionsRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(revisionsRoot))
            {
                names.Add(Path.GetFileName(dir));
            }
        }
        return names;
    }

    /// <summary>
    /// 回收本次 mutate 期间在 revisions/ 下新建、且注册表未发布的孤儿目录；
    /// 清理失败只附加到主错误上，不得改写主错误本身。
    /// </summary>
    private void CleanupNewRevisionDirs(HashSet<string> preExisting, Exception primaryFailure)
    {
        var revisionsRoot = Path.Combine(_directory, "revisions");
        string[] orphans;
        try
        {
            orphans = Directory.Exists(revisionsRoot)
                ? Directory.EnumerateDirectories(revisionsRoot)
                    .Where(dir => !preExisting.Contains(Path.GetFileName(dir)))
                    .ToArray()
                : [];
        }
        catch (Exception enumerationFailure)
        {
            primaryFailure.Data["Longe.Skill.Library.RevisionCleanupFailure"] = enumerationFailure;
            return;
        }

        foreach (var orphan in orphans)
        {
            try
            {
                var identity = OwnerOnlyPath.CaptureDirectory(orphan, tightenPermissions: false);
                OwnerOnlyPath.DeletePrivateTree(orphan, identity);
            }
            catch (Exception cleanupFailure)
            {
                primaryFailure.Data["Longe.Skill.Library.RevisionCleanupFailure"] = cleanupFailure;
            }
        }

        if (orphans.Length > 0)
        {
            try { SyncDirectory(revisionsRoot); }
            catch { /* 同步失败不阻断主错误传播 */ }
        }
    }

    private static LibraryEntry RequireEntry(Document state, string identity)
        => state.Entries.FirstOrDefault(entry => entry.Identity == identity) ?? throw new KeyNotFoundException($"No library entry '{identity}'.");
    private static Document Replace(Document state, LibraryEntry entry)
        => state with { Entries = state.Entries.Select(item => item.Identity == entry.Identity ? entry : item).ToArray() };
    private static SkillLibrarySnapshot View(Document state)
        => new(state.Revision, Array.AsReadOnly(state.Entries), Array.AsReadOnly(state.Activations));
    private static void ExpectRevision(Document state, long expected)
    { if (expected < 0 || state.Revision != expected) throw Conflict($"Expected library revision {expected}; current revision is {state.Revision}."); }
    private static SkillLibraryConflictException Conflict(string message) => new(message);
    internal static readonly TimeSpan WriterWaitBudget = TimeSpan.FromSeconds(10);
    internal const string WriterContended = "Another process holds the skill library writer; retry shortly.";

    /// <summary>停止接收新操作并取消来源读取；异步宿主应使用 DisposeAsync 等待在途操作。</summary>
    public void Dispose()
    {
        lock (_watchGate) { if (_disposed) return; _disposed = true; _watchers.Clear(); }
        _lifetime.Cancel();
    }
    /// <summary>取消并等待在途读取/写入，确保 scope 卸载完成时不会继续发布。</summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }
}
