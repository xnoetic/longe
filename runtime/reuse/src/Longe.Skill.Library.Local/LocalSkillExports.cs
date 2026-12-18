using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Longe.LocalStorage;

namespace Longe.Skill.Library.Local;

/// <summary>普通目录受控副本与 durable 操作记录；不跟随链接，不清理外部 winner。</summary>
public sealed class LocalSkillExports : ISkillExports, IAsyncDisposable
{
    private const string Marker = ".longe-skill-export.json";
    private readonly string _directory;
    private readonly LocalPathIdentity _directoryIdentity;
    private readonly ISkillLibrary _library;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Action<string>? _afterStep;
    private readonly Action<string>? _beforeSync;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, Converters = { new JsonStringEnumConverter() } };
    private sealed record Operation(string Id, SkillInstallation? Previous, SkillInstallation? Desired);
    private sealed record Document(int Schema, long Revision, SkillInstallation[] Installations, Operation? Pending);
    private sealed record Observed(Document State, LocalPathIdentity? Identity, string? Hash);

    /// <summary>打开导出操作 authority；它只记录副本，不保存第二份库启用状态。</summary>
    /// <param name="directory">私有导出记录目录。</param>
    /// <param name="library">中央库权威。</param>
    public LocalSkillExports(string directory, ISkillLibrary library) : this(directory, library, null) { }
    internal LocalSkillExports(string directory, ISkillLibrary library, Action<string>? afterStep, Action<string>? beforeSync = null)
    {
        // #122：导出记录目录由宿主显式传入，只收绝对路径；空白和相对路径会跟着进程的当前工作目录走，一律拒绝。
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Skill export directory must be an absolute path.", nameof(directory));
        _directory = Path.GetFullPath(directory); _library = library; _afterStep = afterStep; _beforeSync = beforeSync;
        var anchor = Path.GetDirectoryName(_directory) ?? throw new ArgumentException("Export authority needs a parent directory.");
        while (!OwnerOnlyPath.ValidateDirectoryIfExists(anchor, tightenPermissions: false))
            anchor = Path.GetDirectoryName(anchor) ?? throw new IOException("Export authority has no existing parent.");
        var anchorIdentity = OwnerOnlyPath.CaptureDirectory(anchor, tightenPermissions: false);
        OwnerOnlyPath.EnsureDirectory(_directory); _directoryIdentity = OwnerOnlyPath.CaptureDirectory(_directory);
        OwnerOnlyPath.ValidateDirectory(anchor, anchorIdentity, tightenPermissions: false);
        SyncChain(_directory, anchor);
    }

    /// <inheritdoc />
    public ValueTask<SkillExportSnapshot> ReadAsync(CancellationToken cancellation = default)
        => RunAsync(async token => View((await ReadDocumentAsync(token)).State), cancellation);

    /// <inheritdoc />
    public ValueTask<SkillExportSnapshot> ExportAsync(string identity, string alias, SkillExportTarget target, long expectedLibraryRevision, long expectedRevision,
        SkillManagementIntent intent, CancellationToken cancellation = default)
        => RunAsync(async token =>
        {
            var project = await ProjectAsync(intent, token); ValidateAlias(alias); TargetFolder(target);
            var observed = await ReadDocumentAsync(token); Expect(observed.State, expectedRevision);
            if (observed.State.Pending is not null) throw Conflict("An export operation needs explicit recovery first.");
            var library = await _library.ReadAsync(token);
            if (library.Revision != expectedLibraryRevision) throw Conflict("Library revision changed; refresh before export.");
            var entry = library.Entries.SingleOrDefault(entry => entry.Identity == identity) ?? throw new KeyNotFoundException("Skill is not in the library.");
            var content = await _library.ReadContentAsync(identity, entry.Current.Digest, token);
            if ((await _library.ReadAsync(token)).Revision != expectedLibraryRevision) throw Conflict("Library changed while preparing export.");
            var id = InstallationId(project, target, alias);
            var previous = observed.State.Installations.SingleOrDefault(item => item.Id == id);
            var destination = TargetPath(project, target, alias);
            EnsureTargetParent(project, target);
            if (previous is not null)
            {
                if (previous.SkillIdentity != identity) throw Conflict("Export alias is owned by another skill.");
                await VerifyAsync(destination, previous, token);
                if (previous.ContentDigest == content.Digest) return View(observed.State);
            }
            else if (OwnerOnlyPath.ValidateFileOrDirectoryIfExists(destination)) throw Conflict("Export target is occupied by an unmanaged entry.");
            if (content.Paths.Contains(Marker, StringComparer.OrdinalIgnoreCase)) throw Conflict("Skill source uses the reserved export ownership filename.");
            var ownership = Guid.NewGuid().ToString("N");
            var artifact = LocalContentSnapshot.FromFiles(content.Paths.Select(path => new KeyValuePair<string, byte[]>(path, content.ReadBytes(path)))
                .Append(new(Marker, JsonSerializer.SerializeToUtf8Bytes(new { ownership, skillIdentity = identity, contentDigest = content.Digest }, Json))));
            var desired = new SkillInstallation(id, project, target, alias, identity, content.Digest, artifact.Digest, ownership);
            var operation = new Operation(Guid.NewGuid().ToString("N"), previous, desired);
            var workspace = Workspace(operation); OwnerOnlyPath.EnsureDirectory(workspace);
            SyncChain(workspace, project);
            await WriteArtifactAsync(Path.Combine(workspace, "prepared"), artifact, token);
            var started = await SaveAsync(observed, observed.State with { Pending = operation }, token);
            _afterStep?.Invoke("prepared");
            return await ContinueAsync(started, token);
        }, cancellation);

    /// <inheritdoc />
    public ValueTask<SkillExportSnapshot> RemoveAsync(string installationId, long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default)
        => RunAsync(async token =>
        {
            var project = await ProjectAsync(intent, token);
            var observed = await ReadDocumentAsync(token); Expect(observed.State, expectedRevision);
            if (observed.State.Pending is not null) throw Conflict("An export operation needs explicit recovery first.");
            var previous = observed.State.Installations.SingleOrDefault(item => item.Id == installationId) ?? throw new KeyNotFoundException("Export is not managed.");
            if (!SamePath(previous.Project, project)) throw Conflict("Select the installation's project before removal.");
            await VerifyAsync(TargetPath(previous.Project, previous.Target, previous.Alias), previous, token);
            var operation = new Operation(Guid.NewGuid().ToString("N"), previous, null);
            OwnerOnlyPath.EnsureDirectory(Workspace(operation));
            SyncChain(Workspace(operation), project);
            var started = await SaveAsync(observed, observed.State with { Pending = operation }, token);
            return await ContinueAsync(started, token);
        }, cancellation);

    /// <inheritdoc />
    public ValueTask<SkillExportSnapshot> RecoverAsync(long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default)
        => RunAsync(async token =>
        {
            var project = await ProjectAsync(intent, token);
            var observed = await ReadDocumentAsync(token); Expect(observed.State, expectedRevision);
            if (observed.State.Pending is null) return View(observed.State);
            if (!SamePath((observed.State.Pending.Desired ?? observed.State.Pending.Previous)!.Project, project)) throw Conflict("Select the pending operation's project.");
            return await ContinueAsync(observed, token);
        }, cancellation);

    private async ValueTask<SkillExportSnapshot> ContinueAsync(Observed observed, CancellationToken token)
    {
        var operation = observed.State.Pending!; var record = operation.Desired ?? operation.Previous!;
        var destination = TargetPath(record.Project, record.Target, record.Alias);
        var workspace = Workspace(operation); OwnerOnlyPath.ValidateDirectory(workspace);
        var prepared = Path.Combine(workspace, "prepared"); var retired = Path.Combine(workspace, "retired");
        var destinationExists = OwnerOnlyPath.ValidateFileOrDirectoryIfExists(destination);
        if (operation.Desired is { } desired && destinationExists && await MatchesAsync(destination, desired, token))
        {
            // 崩溃发生在完整目录发布之后：验证它，随后补交记录，不重新下载或替换。
        }
        else
        {
            if (destinationExists)
            {
                var previous = operation.Previous ?? throw Conflict("An unmanaged target appeared during export.");
                await VerifyAsync(destination, previous, token);
                if (OwnerOnlyPath.ValidateFileOrDirectoryIfExists(retired)) throw Conflict("Both target and recovery directory are occupied; preserve both and inspect the conflict.");
                await AtomicDirectory.MoveVerifiedAsync(destination, OwnerOnlyPath.CaptureDirectory(destination, tightenPermissions: false), retired,
                    (path, ct) => VerifyAsync(path, previous, ct), token);
                _afterStep?.Invoke("retired");
            }
            if (operation.Previous is { } old) await VerifyAsync(retired, old, token);
            if (operation.Desired is { } next)
            {
                await VerifyAsync(prepared, next, token);
                await AtomicDirectory.MoveVerifiedAsync(prepared, OwnerOnlyPath.CaptureDirectory(prepared), destination,
                    (path, ct) => VerifyAsync(path, next, ct), token);
                _afterStep?.Invoke("published");
            }
        }
        if (operation.Previous is { } historical) await VerifyAsync(retired, historical, token);
        // 旧副本留在 .longe/skill-exports/history 的私有恢复目录，不留在外部 Agent 扫描根。
        // 初版不做历史 GC，避免把不可恢复删除和跨路径记录提交伪装成同一事务。
        var records = observed.State.Installations.Where(item => item.Id != record.Id).ToList();
        if (operation.Desired is not null) records.Add(operation.Desired);
        var committed = await SaveAsync(observed, observed.State with { Installations = records.ToArray(), Pending = null }, token);
        return View(committed.State);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SkillExportObservation>> ObserveAsync(SkillManagementIntent intent, CancellationToken cancellation = default)
        => RunAsync<IReadOnlyList<SkillExportObservation>>(async token =>
        {
            var project = await ProjectAsync(intent, token); var document = (await ReadDocumentAsync(token)).State;
            var library = await _library.ReadAsync(token); var result = new List<SkillExportObservation>();
            var aliasComparer = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
            foreach (var target in Enum.GetValues<SkillExportTarget>())
            {
                var managed = document.Installations.Where(item => SamePath(item.Project, project) && item.Target == target).ToArray();
                string? root;
                var names = new HashSet<string>(managed.Select(item => item.Alias), aliasComparer);
                try
                {
                    root = ExistingTargetParent(project, target);
                    if (root is not null)
                        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
                        {
                            token.ThrowIfCancellationRequested();
                            if (names.Count >= 1024) throw new InvalidDataException("External skill directory exceeds the observation limit.");
                            names.Add(Path.GetFileName(entry));
                        }
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                {
                    // 外部扫描根异常只影响本 target；不得伪装成缺失或吞掉 registry 损坏。
                    result.Add(new(Path.Combine(project, TargetFolder(target), "skills"), target, "", "invalid", null));
                    foreach (var item in managed)
                        result.Add(new(TargetPath(project, target, item.Alias), target, item.Alias, "invalid", item));
                    continue;
                }
                foreach (var alias in names.Order(StringComparer.Ordinal))
                {
                    var path = TargetPath(project, target, alias); var installation = managed.SingleOrDefault(item => aliasComparer.Equals(item.Alias, alias));
                    string status;
                    try
                    {
                        if (root is null || !OwnerOnlyPath.ValidateFileOrDirectoryIfExists(path)) status = "missing";
                        else if (installation is null) { await LocalContentSnapshot.CaptureArtifactDirectoryAsync(path, token); status = "unmanaged"; }
                        else if (!await MatchesAsync(path, installation, token)) status = "modified";
                        else
                        {
                            var entry = library.Entries.SingleOrDefault(item => item.Identity == installation.SkillIdentity);
                            status = entry is null ? "orphaned" : entry.Current.Digest == installation.ContentDigest ? "current" : "behind";
                        }
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { status = "invalid"; }
                    result.Add(new(path, target, alias, status, installation));
                }
            }
            return result;
        }, cancellation);

    private static async ValueTask<bool> MatchesAsync(string path, SkillInstallation record, CancellationToken token)
        => (await LocalContentSnapshot.CaptureArtifactDirectoryAsync(path, token)).Digest == record.ArtifactDigest;
    private static async ValueTask VerifyAsync(string path, SkillInstallation record, CancellationToken token)
    {
        try { if (!await MatchesAsync(path, record, token)) throw Conflict("Export content or ownership changed; preserve external edits."); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { throw Conflict("Export target cannot be verified: " + error.Message); }
    }
    private async ValueTask WriteArtifactAsync(string root, LocalContentSnapshot content, CancellationToken token)
    {
        OwnerOnlyPath.EnsureDirectory(root); var directories = new HashSet<string>(StringComparer.Ordinal) { root };
        foreach (var relative in content.Paths)
        {
            var target = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            var parent = Path.GetDirectoryName(target)!; OwnerOnlyPath.EnsureDirectory(parent);
            for (var folder = parent; !SamePath(folder, root); folder = Path.GetDirectoryName(folder)!) directories.Add(folder);
            var bytes = content.ReadBytes(relative);
            await AtomicFile.WriteAsync(target, (stream, ct) => stream.WriteAsync(bytes, ct), AtomicFilePermissions.OwnerOnly, AtomicFileTargetExpectation.Missing, token);
        }
        if ((await LocalContentSnapshot.CaptureArtifactDirectoryAsync(root, token)).Digest != content.Digest) throw new IOException("Prepared export content changed.");
        foreach (var directory in directories.OrderByDescending(item => item.Length)) Sync(directory);
        // 新建操作目录的祖先也需要 durability，避免 registry 指向重启后丢失的 prepared。
        for (var directory = Path.GetDirectoryName(root)!; ; directory = Path.GetDirectoryName(directory)!)
        { Sync(directory); if (Path.GetFileName(directory) == ".longe") { Sync(Path.GetDirectoryName(directory)!); break; } }
    }
    private async ValueTask<string> ProjectAsync(SkillManagementIntent intent, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (intent.Channel is not (SkillManagementChannel.DirectUserCommand or SkillManagementChannel.AuthenticatedWeb) || !Path.IsPathFullyQualified(intent.Cwd))
            throw new ArgumentException("Export requires a direct authenticated management intent and absolute project.");
        return await _library.ResolveProjectAsync(intent.Cwd, token);
    }
    private static string TargetFolder(SkillExportTarget target) => target switch { SkillExportTarget.Universal => ".agents", SkillExportTarget.Claude => ".claude", _ => throw new ArgumentException("Unsupported export target.") };
    private static string TargetPath(string project, SkillExportTarget target, string alias) => Path.Combine(project, TargetFolder(target), "skills", alias);
    private void EnsureTargetParent(string project, SkillExportTarget target)
    { var path = Path.Combine(project, TargetFolder(target), "skills"); OwnerOnlyPath.EnsureDirectory(path); SyncChain(path, project); }
    private void Sync(string path) { _beforeSync?.Invoke(path); OwnerOnlyPath.SyncDirectory(path); }
    private void SyncChain(string path, string boundary)
    {
        for (var current = path; ; current = Path.GetDirectoryName(current) ?? throw new IOException("Durability boundary is not an ancestor."))
        { Sync(current); if (SamePath(current, boundary)) break; }
    }
    private static string? ExistingTargetParent(string project, SkillExportTarget target)
    {
        var root = Path.Combine(project, TargetFolder(target));
        if (!OwnerOnlyPath.ValidateDirectoryIfExists(root, tightenPermissions: false)) return null;
        root = Path.Combine(root, "skills");
        return OwnerOnlyPath.ValidateDirectoryIfExists(root, tightenPermissions: false) ? root : null;
    }
    private static string Workspace(Operation operation) => Path.Combine((operation.Desired ?? operation.Previous)!.Project, ".longe", "skill-exports", "history", operation.Id);
    private static bool SamePath(string a, string b) => string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static string InstallationId(string project, SkillExportTarget target, string alias)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes((OperatingSystem.IsWindows() ? project.ToUpperInvariant() : project) + "\0" + target + "\0" + alias)));
    private static void ValidateAlias(string alias)
    { if (!Regex.IsMatch(alias, "^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)) throw new ArgumentException("Export alias must be 1–64 lowercase letters, digits, underscores or hyphens."); }
    private static SkillLibraryConflictException Conflict(string message) => new(message);
    private static void Expect(Document state, long revision)
    { if (state.Revision != revision) throw Conflict("Export management revision changed; refresh."); }
    private static SkillExportSnapshot View(Document state) => new(state.Revision, Array.AsReadOnly(state.Installations), state.Pending is null ? null : new((state.Pending.Desired ?? state.Pending.Previous)!.Project, (state.Pending.Desired ?? state.Pending.Previous)!.Alias, state.Pending.Desired is null));

    private async ValueTask<Observed> ReadDocumentAsync(CancellationToken token)
    {
        OwnerOnlyPath.ValidateDirectory(_directory, _directoryIdentity);
        using var opened = OwnerOnlyPath.OpenFileIfExists(Path.Combine(_directory, "exports.json"));
        if (opened is null) return new(new(1, 0, [], null), null, null);
        if (opened.Stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("Export registry exceeds its size limit.");
        var bytes = new byte[checked((int)opened.Stream.Length)]; await opened.Stream.ReadExactlyAsync(bytes, token);
        if (opened.Stream.ReadByte() != -1) throw new IOException("Export registry changed while reading.");
        OwnerOnlyPath.ValidateFile(opened.Stream, opened.Identity);
        Document document;
        try { document = JsonSerializer.Deserialize<Document>(bytes, Json) ?? throw new InvalidDataException("Export registry is null."); }
        catch (JsonException error) { throw new InvalidDataException("Export registry is corrupt.", error); }
        Validate(document);
        return new(document, opened.Identity, Convert.ToHexString(SHA256.HashData(bytes)));
    }
    private async ValueTask<Observed> SaveAsync(Observed observed, Document next, CancellationToken token)
    {
        next = next with { Revision = checked(observed.State.Revision + 1) }; Validate(next);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Json);
        if (bytes.Length > 8 * 1024 * 1024) throw new InvalidDataException("Export registry exceeds its size limit.");
        var expectation = observed.Identity is null ? AtomicFileTargetExpectation.Missing : AtomicFileTargetExpectation.Existing(observed.Identity, path =>
        {
            using var stream = OwnerOnlyPath.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            OwnerOnlyPath.ValidateFile(stream, observed.Identity);
            if (stream.Length > 8 * 1024 * 1024) return false;
            return Convert.ToHexString(SHA256.HashData(stream)) == observed.Hash;
        });
        await AtomicFile.WriteAsync(Path.Combine(_directory, "exports.json"), (stream, ct) => stream.WriteAsync(bytes, ct), AtomicFilePermissions.OwnerOnly, expectation, token);
        OwnerOnlyPath.SyncDirectory(_directory);
        return await ReadDocumentAsync(token);
    }
    private static void Validate(Document state)
    {
        if (state.Schema != 1 || state.Revision < 0 || state.Installations is null || state.Installations.Length > 1024) throw new InvalidDataException("Invalid export registry.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in state.Installations) { Check(entry); if (!ids.Add(entry.Id)) throw new InvalidDataException("Duplicate export identity."); }
        if (state.Pending is { } pending)
        {
            if (!Guid.TryParseExact(pending.Id, "N", out _) || pending.Previous is null && pending.Desired is null) throw new InvalidDataException("Invalid export operation.");
            if (pending.Previous is not null) { Check(pending.Previous); if (!state.Installations.Contains(pending.Previous)) throw new InvalidDataException("Recovery previous record differs from authority."); }
            if (pending.Desired is not null) Check(pending.Desired);
            if (pending.Previous is not null && pending.Desired is not null && pending.Previous.Id != pending.Desired.Id) throw new InvalidDataException("Recovery changes export target.");
        }
        static void Check(SkillInstallation entry)
        {
            if (entry is null || !Path.IsPathFullyQualified(entry.Project) || Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.Project)) != entry.Project) throw new InvalidDataException("Invalid export project.");
            ValidateAlias(entry.Alias); TargetFolder(entry.Target);
            if (entry.Id != InstallationId(entry.Project, entry.Target, entry.Alias) || !Guid.TryParseExact(entry.Ownership, "N", out _)
                || !Regex.IsMatch(entry.ArtifactDigest, "^[0-9a-f]{64}$") || !Regex.IsMatch(entry.ContentDigest, "^[0-9a-f]{64}$") || !Regex.IsMatch(entry.SkillIdentity, "^[0-9a-f]{64}$")) throw new InvalidDataException("Invalid export ownership or digest.");
        }
    }
    private async ValueTask<T> RunAsync<T>(Func<CancellationToken, ValueTask<T>> action, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime.Token);
        await _gate.WaitAsync(linked.Token);
        try
        {
            FileStream lease;
            try { lease = await ExclusiveLeaseWait.AcquireAsync(Path.Combine(_directory, ".writer"), LocalSkillLibrary.WriterWaitBudget, linked.Token, () => OwnerOnlyPath.ValidateDirectory(_directory, _directoryIdentity)); }
            catch (LocalPathLeaseException) { throw Conflict(LocalSkillLibrary.WriterContended); }
            using (lease) return await action(linked.Token);
        }
        finally { _gate.Release(); }
    }
    /// <summary>取消并等待当前操作；未完成的 durable intent 保留以供显式恢复。</summary>
    public async ValueTask DisposeAsync() { await _lifetime.CancelAsync(); await _gate.WaitAsync(); _gate.Release(); }
}
