using System.Security.Cryptography;
using System.Text;
using Longe.LocalStorage;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;

namespace Longe.Novel.Export.Local;

/// <summary>
/// 完本验收快照 + 成书导出（#1054）。
///
/// 纪律（Lead 2026-10-25 审查项 12 与整合验收）：
/// <list type="bullet">
/// <item>导出只读冻结 <see cref="CompletionSnapshot.SourceSnapshot"/> 的 Structure + 文档修订，
/// 渲染正文而不是聊天/设定/提示词；快照后改稿不影响旧快照。</item>
/// <item><see cref="INovelCompletionService.IsSnapshotCurrentAsync"/> 比较正文修订向量/冻结结构/
/// Canon/Intent，不比分支 head（保存快照/回执本身会推进 head 但没改工作稿）。</item>
/// <item>审定门：默认「审定成稿」要求每个声明章节都有覆盖该冻结修订的完整审校报告且无未解决
/// 高影响项；未达标只允许作者显式选择「工作稿导出」并保留 warnings。</item>
/// <item>产物 owner-only 原子发布 + SHA-256 复核 + requestId 幂等；回执 FileRef 不含物理路径，
/// Web 经 <see cref="INovelExportService.OpenArtifactAsync"/> 打开并复核 hash。</item>
/// </list>
/// C# 锚点（formal/lean/LongeFormal/Novel/ExportSnapshot.lean）：
/// CreateSnapshotAsync / IsSnapshotCurrentAsync / AuditAsync / ExportAsync / OpenArtifactAsync。
/// </summary>
public sealed class NovelExportService : INovelCompletionService, INovelExportService
{
    /// <summary>格式版本（写进回执，便于 adapter 演进）。</summary>
    public const string FormatVersion = "novel-export-1";

    private readonly INovelStore _store;
    private readonly string _root;

    /// <summary>构造服务。</summary>
    /// <param name="store">core 权威存储。</param>
    /// <param name="root">导出产物根目录（owner-only；由插件配置/宿主 home 决定）。</param>
    public NovelExportService(INovelStore store, string root)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _store = store;
        _root = Path.GetFullPath(root);
    }

    internal sealed record SnapshotRecordBody(
        string RequestId, string Fingerprint, CompletionSnapshot Snapshot);

    internal sealed record ReceiptRecordBody(
        string Fingerprint, ExportReceipt Receipt, string SnapshotId);

    /// <summary>意图里冻结的一章（文档 id + 冻结修订）。</summary>
    internal sealed record ExportIntentChapter(string DocumentId, long Revision);

    /// <summary>
    /// 导出意图（发布前持久化）。除内容 hash 外全部是「发布时的事实」，恢复时只重放不重算。
    /// </summary>
    internal sealed record ExportIntentBody(
        string RequestId,
        string Fingerprint,
        string SnapshotId,
        ExportFormat Format,
        string FileRef,
        string Title,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<ExportIntentChapter> Chapters,
        long CharacterCount,
        DateTimeOffset CreatedAt,
        string? ContentHash = null);

    internal sealed record ChapterText(string DocumentId, string Title, long Revision, string Text);

    /// <inheritdoc />
    public async ValueTask<CompletionSnapshot> CreateSnapshotAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        IReadOnlyList<string> orderedChapterIds,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        var snapshotId = SnapshotId(requestId);
        var fingerprint = Hash(Json(new
        {
            operation = "create-completion",
            bookId,
            branchId,
            orderedChapterIds,
            caller.Scope,
            caller.Actor,
        }));

        var existing = await _store.GetRecordAsync(
            bookId, branchId, NovelExportRecordKinds.Completion, snapshotId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (existing is not null)
        {
            var body = Json<SnapshotRecordBody>(existing.BodyJson)
                ?? throw new NovelException(NovelErrorCodes.Corrupt, "malformed completion snapshot record");
            if (!string.Equals(body.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"completion requestId {requestId} was reused with a different request payload");
            }

            return body.Snapshot;
        }

        var snapshot = await _store.GetSnapshotAsync(bookId, branchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");

        var derived = DeriveChapterOrder(snapshot);
        if (orderedChapterIds.Count > 0)
        {
            if (orderedChapterIds.Count != derived.Count ||
                !orderedChapterIds.SequenceEqual(derived, StringComparer.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.InvalidRequest,
                    "orderedChapterIds must match the frozen structure exactly " +
                    $"(expected [{string.Join(',', derived)}], got [{string.Join(',', orderedChapterIds)}])");
            }
        }

        // 冻结修订必须真实存在（空章/缺章在创建时显式失败，不生成半成品清单）。
        foreach (var documentId in derived)
        {
            var revision = snapshot.DocumentRevisions.GetValueOrDefault(documentId);
            var document = revision == 0
                ? null
                : await _store.GetDocumentAsync(
                    new NovelDocumentQuery(bookId, branchId, documentId, revision),
                    caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (document is null)
            {
                throw new NovelException(
                    NovelErrorCodes.NotFound,
                    $"chapter document {documentId} is missing at frozen revision r{revision}");
            }

            if (document.Kind != NovelDocumentKind.Manuscript)
            {
                throw new NovelException(
                    NovelErrorCodes.InvalidRequest,
                    $"chapter document {documentId} is {document.Kind}; only manuscript documents can be chapters");
            }
        }

        var audit = await BuildAuditAsync(caller, bookId, branchId, derived, snapshot, cancellation)
            .ConfigureAwait(false);
        var reviewIds = audit.CoveringReports.Select(report => report.ReportId).ToArray();
        var outstanding = audit.OutstandingChangeSets;
        var waivers = audit.Waivers;
        var coverage = BuildCoverageSummary(audit);
        var manifestHash = Hash(Json(new
        {
            snapshot,
            derived,
            reviewIds,
            outstanding,
            waivers,
            coverage,
        }));

        var completion = new CompletionSnapshot(
            snapshotId, snapshot, derived, reviewIds, outstanding, waivers, coverage, manifestHash);
        var appended = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"{requestId}:completion:{branchId}", bookId, branchId,
                [new NovelRecordChange(
                    NovelExportRecordKinds.Completion, snapshotId,
                    Json(new SnapshotRecordBody(requestId, fingerprint, completion)),
                    CreateOnly: true)]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (appended.Status != NovelCommitStatus.Committed)
        {
            throw new NovelException(
                appended.Conflict?.Code ?? appended.Denied?.Code ?? NovelErrorCodes.InvalidRequest,
                $"completion snapshot rejected: {appended.Conflict?.Message ?? appended.Denied?.Message}");
        }

        return completion;
    }

    /// <inheritdoc />
    public async ValueTask<CompletionSnapshot?> GetSnapshotAsync(
        NovelCaller caller, string bookId, string branchId, string snapshotId,
        CancellationToken cancellation = default)
    {
        var record = await _store.GetRecordAsync(
            bookId, branchId, NovelExportRecordKinds.Completion, snapshotId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        // 记录存在但解析失败 ≠ 不存在：坏 JSON 一律 fail closed，不能悄悄变成 missing。
        return Json<SnapshotRecordBody>(record.BodyJson)?.Snapshot
            ?? throw new NovelException(
                NovelErrorCodes.Corrupt, $"completion snapshot record {snapshotId} is malformed");
    }

    /// <inheritdoc />
    public async ValueTask<SnapshotAudit> AuditAsync(
        NovelCaller caller, string bookId, string branchId, string snapshotId,
        CancellationToken cancellation = default)
    {
        var completion = await RequireSnapshotAsync(caller, bookId, branchId, snapshotId, cancellation)
            .ConfigureAwait(false);
        var audit = await BuildAuditAsync(
            caller, bookId, branchId, completion.OrderedChapterIds, completion.SourceSnapshot, cancellation)
            .ConfigureAwait(false);
        var blocking = new List<string>(audit.BlockingIssues);
        var warnings = new List<string>(audit.Warnings);
        var allChecked = audit.UncoveredChapters.Count == 0;

        if (!allChecked)
        {
            blocking.Add($"未检查章节：{string.Join('、', audit.UncoveredChapters)}");
        }

        // 未清账改动集（含 Deferred / 扫描失败）：工作稿可以带走，但不得冒充「全书无矛盾」的
        // 审定成稿，因此同时进阻塞项与警告（#1054 反例与验收第 2 条）。
        var outstanding = new List<string>(audit.OutstandingChangeSets);
        foreach (var changeSet in completion.OutstandingChangeSetIds)
        {
            if (!outstanding.Contains(changeSet, StringComparer.Ordinal))
            {
                outstanding.Add(changeSet);
            }
        }

        foreach (var changeSet in outstanding)
        {
            blocking.Add($"未清账改动集：{changeSet}");
            warnings.Add($"未清账改动集：{changeSet}");
        }

        foreach (var waiver in completion.Waivers)
        {
            warnings.Add($"豁免：{waiver.FindingId}（{waiver.Reason}）");
        }

        // BuildAuditAsync 已经为「当前」未清账改动集与豁免写过同样的警告；上面又按「当前 ∪ 冻结」补了一遍，
        // 两边重叠的项会出现两次。导出清单与正文逐条列出警告，所以这里按字面（Ordinal）去重并保留首次出现顺序；
        // 阻塞项不去重——它们已按并集构造，每个改动集只出现一次。
        var distinctWarnings = new List<string>(warnings.Count);
        var seenWarnings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var warning in warnings)
        {
            if (seenWarnings.Add(warning))
            {
                distinctWarnings.Add(warning);
            }
        }

        return new SnapshotAudit(
            snapshotId,
            allChecked,
            blocking,
            distinctWarnings,
            FinalExportAllowed: blocking.Count == 0 && allChecked,
            WorkingDraftExportAllowed: true);
    }

    /// <inheritdoc />
    public async ValueTask<bool> IsSnapshotCurrentAsync(
        NovelCaller caller, string bookId, string branchId, string snapshotId,
        CancellationToken cancellation = default)
    {
        var completion = await RequireSnapshotAsync(caller, bookId, branchId, snapshotId, cancellation)
            .ConfigureAwait(false);
        var current = await _store.GetSnapshotAsync(bookId, branchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);
        if (current is null)
        {
            return false;
        }

        // 只比内容：保存快照/回执本身会推进分支 head，但工作稿没变时仍应判定为 current。
        return SameContent(completion.SourceSnapshot, current);
    }

    /// <inheritdoc />
    public async ValueTask<ExportReceipt> ExportAsync(
        NovelCaller caller, ExportRequest request, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RequestId);

        if (request.Format is ExportFormat.Docx or ExportFormat.Epub)
        {
            throw new NovelException(
                NovelErrorCodes.UnsupportedFormat,
                $"format {request.Format} has no adapter yet; export TXT or Markdown instead");
        }

        if (!string.IsNullOrEmpty(request.Options.Appendix))
        {
            // 资料附录需要单独的扩展名与显式勾选产物；本期未实现 adapter，明确拒绝而不是静默忽略。
            throw new NovelException(
                NovelErrorCodes.UnsupportedFormat,
                "appendix export is not implemented yet; export the manuscript without an appendix");
        }

        var fingerprint = Hash(Json(new
        {
            operation = "export",
            request.BookId,
            request.BranchId,
            request.SnapshotId,
            request.Format,
            request.Options,
            caller.Scope,
            caller.Actor,
        }));

        // 1) 回执重放：同 requestId 同 payload 返回原回执，不同 payload 拒绝。
        var stored = await ReadReceiptAsync(caller, request, cancellation).ConfigureAwait(false);
        if (stored is not null)
        {
            if (!string.Equals(stored.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"export requestId {request.RequestId} was reused with a different request payload");
            }

            return stored.Receipt;
        }

        // 2) 导出意图：发布前先把「要导出什么」持久化（标题/警告/章节与冻结修订/字/时间/hash）。
        //    恢复必须使用原意图，不能重新判定出另一份结果（发布后回执前新增审校、改标题都不会污染成品）。
        var intent = await ReadIntentAsync(caller, request, cancellation).ConfigureAwait(false);
        if (intent is not null)
        {
            if (!string.Equals(intent.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"export requestId {request.RequestId} was reused with a different request payload");
            }
        }
        else
        {
            var completion = await RequireSnapshotAsync(
                caller, request.BookId, request.BranchId, request.SnapshotId, cancellation)
                .ConfigureAwait(false);
            var audit = await AuditAsync(
                caller, request.BookId, request.BranchId, request.SnapshotId, cancellation)
                .ConfigureAwait(false);
            if (!audit.FinalExportAllowed && !request.Options.AllowWorkingDraft)
            {
                throw new NovelException(
                    NovelProductionErrorCodes.ExportBlocked,
                    "final export requires complete review coverage and no blocking issues; " +
                    "explicitly allow working-draft export to take your current manuscript: " +
                    string.Join("; ", audit.BlockingIssues));
            }

            var chapters = await ReadChaptersAsync(
                caller, request.BookId, request.BranchId, completion, cancellation).ConfigureAwait(false);
            var book = await _store.GetBookAsync(request.BookId, caller.Scope, caller.Actor, cancellation)
                .ConfigureAwait(false)
                ?? throw new NovelException(NovelErrorCodes.NotFound, "book not found");
            var warnings = new List<string>(audit.Warnings);
            if (!audit.FinalExportAllowed)
            {
                warnings.Add("working-draft-export");
            }

            var draft = new ExportIntentBody(
                request.RequestId,
                fingerprint,
                request.SnapshotId,
                request.Format,
                ArtifactRefFor(caller, request),
                book.Title,
                warnings,
                chapters.Select(chapter => new ExportIntentChapter(chapter.DocumentId, chapter.Revision)).ToArray(),
                ChapterCharacterCount(chapters),
                DateTimeOffset.UtcNow);
            var rendered = RenderIntent(draft, chapters);
            var bytes = Encoding.UTF8.GetBytes(rendered);
            intent = draft with { ContentHash = HashBytes(bytes) };

            var appendedIntent = await _store.AppendRecordsAsync(
                new NovelRecordAppendRequest(
                    $"{request.RequestId}:intent:{request.BranchId}", request.BookId, request.BranchId,
                    [new NovelRecordChange(
                        NovelExportRecordKinds.Intent, IntentRecordId(request.RequestId),
                        Json(intent), CreateOnly: true)]),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (appendedIntent.Status != NovelCommitStatus.Committed)
            {
                // 并发的同 requestId：赢家已经写了意图 ⇒ 用它（同字节），不各自判定另一份结果。
                var winner = await ReadIntentAsync(caller, request, cancellation).ConfigureAwait(false);
                if (winner is null || !string.Equals(winner.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    throw new NovelException(
                        appendedIntent.Conflict?.Code ?? appendedIntent.Denied?.Code ?? NovelErrorCodes.InvalidRequest,
                        $"export intent rejected: {appendedIntent.Conflict?.Message ?? appendedIntent.Denied?.Message}");
                }

                intent = winner;
            }

            // 磁盘上可能还留着更早一次未完成尝试的产物：按意图字节复核，不同即 fail closed。
            await PublishIntentAsync(caller, request, intent, chapters, cancellation).ConfigureAwait(false);
            return await AppendReceiptAsync(caller, request, fingerprint, intent, cancellation)
                .ConfigureAwait(false);
        }

        // 3) 已有意图（崩溃窗口恢复）：重放同一意图的字节与警告，不重新渲染另一份结果。
        var frozenChapters = await ReadChaptersAsync(
            caller,
            request.BookId,
            request.BranchId,
            await RequireSnapshotAsync(caller, request.BookId, request.BranchId, request.SnapshotId, cancellation)
                .ConfigureAwait(false),
            cancellation).ConfigureAwait(false);
        await PublishIntentAsync(caller, request, intent, frozenChapters, cancellation).ConfigureAwait(false);
        return await AppendReceiptAsync(caller, request, fingerprint, intent, cancellation)
            .ConfigureAwait(false);
    }

    /// <summary>读取已持久化的导出意图；缺失返回 null，坏 JSON fail closed。</summary>
    private async ValueTask<ExportIntentBody?> ReadIntentAsync(
        NovelCaller caller, ExportRequest request, CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            request.BookId, request.BranchId, NovelExportRecordKinds.Intent,
            IntentRecordId(request.RequestId), caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        var intent = Json<ExportIntentBody>(record.BodyJson)
            ?? throw new NovelException(
                NovelErrorCodes.Corrupt,
                $"export intent record {request.RequestId} is malformed");
        // 意图是恢复的唯一依据：缺 hash / 缺 fileRef / 章节表为空的意图不能拿来发布。
        if (intent.ContentHash is not { Length: 64 } ||
            string.IsNullOrWhiteSpace(intent.FileRef) ||
            intent.Chapters.Count == 0)
        {
            throw new NovelException(
                NovelErrorCodes.Corrupt,
                $"export intent record {request.RequestId} is incomplete; a new requestId is required");
        }

        return intent;
    }

    private async ValueTask<ReceiptRecordBody?> ReadReceiptAsync(
        NovelCaller caller, ExportRequest request, CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            request.BookId, request.BranchId, NovelExportRecordKinds.Receipt,
            request.RequestId, caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        return Json<ReceiptRecordBody>(record.BodyJson)
            ?? throw new NovelException(
                NovelErrorCodes.Corrupt,
                $"export receipt record {request.RequestId} is malformed");
    }

    /// <summary>按意图字节发布：目录用 LocalStorage 以 0700 创建，目标用 no-replace 原子发布。</summary>
    private async ValueTask PublishIntentAsync(
        NovelCaller caller, ExportRequest request, ExportIntentBody intent,
        IReadOnlyList<ChapterText> chapters, CancellationToken cancellation)
    {
        var rendered = RenderIntent(intent, chapters);
        var bytes = Encoding.UTF8.GetBytes(rendered);
        var contentHash = HashBytes(bytes);
        if (!string.Equals(contentHash, intent.ContentHash, StringComparison.Ordinal))
        {
            // 冻结修订的正文不可变：hash 不符说明存储/意图被篡改，fail closed。
            throw new NovelException(
                NovelErrorCodes.Corrupt,
                $"export intent {request.RequestId} does not reproduce its recorded content hash");
        }

        var absolutePath = ResolveArtifactPath(intent.FileRef);
        var directory = Path.GetDirectoryName(absolutePath)
            ?? throw new NovelException(NovelErrorCodes.InvalidRequest, "export artifact has no directory");
        // 敏感目录：直接由 LocalStorage 以 0700 创建（不先按 umask 建再收紧）。
        OwnerOnlyPath.EnsureDirectory(directory);
        try
        {
            await AtomicFile.WriteAsync(
                absolutePath,
                async (stream, token) => await stream.WriteAsync(bytes, token).ConfigureAwait(false),
                AtomicFilePermissions.OwnerOnly,
                AtomicFileTargetExpectation.Missing,
                cancellation).ConfigureAwait(false);
        }
        catch (AtomicFileExpectationException)
        {
            // 崩溃窗口候选：只按 exact handle 读回并复核字节，不用 File.Exists/ReadAllBytes 绕过校验。
            var existing = await ReadVerifiedArtifactAsync(absolutePath, cancellation).ConfigureAwait(false);
            if (!string.Equals(existing.ContentHash, intent.ContentHash, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.Corrupt,
                    $"export artifact {intent.FileRef} already exists with different content; " +
                    "the earlier attempt failed before its receipt was stored — export with a new requestId");
            }
        }

        var published = await ReadVerifiedArtifactAsync(absolutePath, cancellation).ConfigureAwait(false);
        if (!string.Equals(published.ContentHash, intent.ContentHash, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.Corrupt, $"export artifact {intent.FileRef} failed post-publication hash check");
        }
    }

    /// <summary>追加导出回执；并发同 requestId 时返回赢家的回执（幂等，不双写）。</summary>
    private async ValueTask<ExportReceipt> AppendReceiptAsync(
        NovelCaller caller, ExportRequest request, string fingerprint, ExportIntentBody intent,
        CancellationToken cancellation)
    {
        var receipt = new ExportReceipt(
            request.RequestId, request.BookId, request.BranchId, request.SnapshotId,
            request.Format, FormatVersion, intent.FileRef, intent.ContentHash!,
            intent.CharacterCount, intent.Warnings, intent.CreatedAt);
        var appended = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"{request.RequestId}:receipt:{request.BranchId}", request.BookId, request.BranchId,
                [new NovelRecordChange(
                    NovelExportRecordKinds.Receipt, request.RequestId,
                    Json(new ReceiptRecordBody(fingerprint, receipt, request.SnapshotId)),
                    CreateOnly: true)]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (appended.Status != NovelCommitStatus.Committed)
        {
            var winner = await ReadReceiptAsync(caller, request, cancellation).ConfigureAwait(false);
            if (winner is not null && string.Equals(winner.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return winner.Receipt;
            }

            throw new NovelException(
                appended.Conflict?.Code ?? appended.Denied?.Code ?? NovelErrorCodes.InvalidRequest,
                $"export receipt rejected: {appended.Conflict?.Message ?? appended.Denied?.Message}");
        }

        return receipt;
    }

    /// <summary>按 exact handle（no-follow/owner/type/权限）读取产物并复核可读性。</summary>
    private static async ValueTask<(long Length, string ContentHash)> ReadVerifiedArtifactAsync(
        string path, CancellationToken cancellation)
    {
        FileStream stream;
        try
        {
            stream = OwnerOnlyPath.OpenReadOnlyFile(path);
        }
        catch (Exception error) when (error is not NovelException)
        {
            throw new NovelException(
                NovelErrorCodes.Corrupt,
                $"export artifact could not be opened for verification: {error.Message}");
        }

        await using (stream)
        {
            try
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellation).ConfigureAwait(false);
                return (buffer.Length, HashBytes(buffer.ToArray()));
            }
            catch (Exception error) when (error is not NovelException)
            {
                throw new NovelException(
                    NovelErrorCodes.Corrupt,
                    $"export artifact could not be read for verification: {error.Message}");
            }
        }
    }

    /// <summary>按冻结章节与意图重放同一份渲染结果（标题/警告/顺序都来自意图）。</summary>
    internal static string RenderIntent(ExportIntentBody intent, IReadOnlyList<ChapterText> chapters)
    {
        var byId = chapters.ToDictionary(chapter => chapter.DocumentId, StringComparer.Ordinal);
        var ordered = new List<ChapterText>(intent.Chapters.Count);
        foreach (var expected in intent.Chapters)
        {
            if (!byId.TryGetValue(expected.DocumentId, out var chapter) ||
                chapter.Revision != expected.Revision)
            {
                throw new NovelException(
                    NovelErrorCodes.Corrupt,
                    $"export intent chapter {expected.DocumentId} r{expected.Revision} is not reproducible");
            }

            ordered.Add(chapter);
        }

        return intent.Format == ExportFormat.Markdown
            ? RenderMarkdown(intent.Title, ordered, intent.Warnings)
            : RenderText(intent.Title, ordered, intent.Warnings);
    }

    /// <summary>
    /// 正文字符数：只算章节**存储正文**的非空白字符（不含标题、导出清单、目录、章标题行）。
    /// #1120 之后导出时会去掉与章标题重复的正文首标题行，但计数口径不变（仍按存储正文计），
    /// 回执与界面披露的数字因此保持「作者真正写下的字数」。
    /// </summary>
    private static long ChapterCharacterCount(IReadOnlyList<ChapterText> chapters)
        => chapters.Sum(chapter => (long)chapter.Text.Count(character => !char.IsWhiteSpace(character)));

    /// <summary>产物引用：scope + 作品 + 分支 + 快照 + 请求指纹隔离，不含物理路径。</summary>
    private string ArtifactRefFor(NovelCaller caller, ExportRequest request)
    {
        var scope = Hash(
            $"{caller.Scope.OwnerId}\n{caller.Scope.AuthorityRef}\n{caller.Scope.TenantId}\n{caller.Scope.WorkspaceId}")[..16];
        var req = Hash(request.RequestId)[..16];
        var snapshot = Sanitize(request.SnapshotId);
        return $"books/{scope}/{Sanitize(request.BookId)}/{Sanitize(request.BranchId)}/{snapshot}/{req}.{Extension(request.Format)}";
    }

    private static string IntentRecordId(string requestId) => $"{requestId}:intent";

    /// <inheritdoc />
    public async ValueTask<ExportReceipt?> GetReceiptAsync(
        NovelCaller caller, string bookId, string branchId, string requestId,
        CancellationToken cancellation = default)
    {
        var record = await _store.GetRecordAsync(
            bookId, branchId, NovelExportRecordKinds.Receipt, requestId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        return Json<ReceiptRecordBody>(record.BodyJson)?.Receipt
            ?? throw new NovelException(
                NovelErrorCodes.Corrupt, $"export receipt record {requestId} is malformed");
    }

    /// <inheritdoc />
    public async ValueTask<NovelArtifactStream?> OpenArtifactAsync(
        NovelCaller caller, string bookId, string branchId, string requestId,
        CancellationToken cancellation = default)
    {
        var receipt = await GetReceiptAsync(caller, bookId, branchId, requestId, cancellation)
            .ConfigureAwait(false);
        if (receipt is null)
        {
            return null;
        }

        var path = ResolveArtifactPath(receipt.FileRef);
        // 只有「稳定 missing」才返回 null：先做一次 no-follow 类别探查（缺席 ⇒ null，
        // 元数据故障原样上抛），之后真正按 exact handle 打开。
        LocalPathEntryKind? entryKind;
        try
        {
            entryKind = LocalPathProbe.InspectKind(path);
        }
        catch (Exception probe)
        {
            throw new NovelException(
                NovelErrorCodes.Corrupt,
                $"export artifact {receipt.FileRef} could not be probed: {probe.Message}");
        }

        if (entryKind is null)
        {
            return null;
        }

        FileStream stream;
        try
        {
            stream = OwnerOnlyPath.OpenReadOnlyFile(path);
        }
        catch (LocalPathSecurityException error) when (error.Failure == LocalPathSecurityFailure.Missing)
        {
            // LocalStorage 把 ENOENT 归一为可分类的「稳定 missing」，只有这一种映射为 null。
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (NovelException)
        {
            throw;
        }
        catch (Exception error)
        {
            // 已经观察到 owner/type/symlink/权限/IO 失败之后，即使条目随后消失也不能降级成 missing：
            // 那是无法验证，必须 fail closed（不在 catch 里重新探查后返回 null）。
            throw new NovelException(
                NovelErrorCodes.Corrupt,
                $"export artifact {receipt.FileRef} could not be opened for verification: {error.Message}");
        }

        try
        {
            var length = stream.Length;
            var hash = HashBytes(await ReadAllAsync(stream).ConfigureAwait(false));
            if (!string.Equals(hash, receipt.ContentHash, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.IdentityChanged,
                    $"artifact {receipt.FileRef} no longer matches its receipt hash");
            }

            stream.Position = 0;
            return new NovelArtifactStream
            {
                FileRef = receipt.FileRef,
                FileName = Path.GetFileName(path),
                ContentType = receipt.Format == ExportFormat.Markdown
                    ? "text/markdown; charset=utf-8"
                    : "text/plain; charset=utf-8",
                ContentHash = hash,
                Length = length,
                Content = stream,
            };
        }
        catch (NovelException)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception error)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new NovelException(
                NovelErrorCodes.Corrupt,
                $"export artifact {receipt.FileRef} could not be read for verification: {error.Message}");
        }
    }

    private sealed record AuditData(
        IReadOnlyList<ReviewReport> CoveringReports,
        IReadOnlyList<string> UncoveredChapters,
        IReadOnlyList<string> BlockingIssues,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> OutstandingChangeSets,
        IReadOnlyList<EvidenceWaiver> Waivers);

    private async ValueTask<AuditData> BuildAuditAsync(
        NovelCaller caller, string bookId, string branchId, IReadOnlyList<string> chapterIds,
        NovelSnapshot frozen, CancellationToken cancellation)
    {
        var reportRecords = await QueryAllRecordsAsync(
            caller, bookId, branchId, NovelReviewRecordKinds.Report, cancellation).ConfigureAwait(false);
        var parsed = reportRecords
            .Select(record => ReviewReportReader.TryRead(record.BodyJson)
                ?? throw new NovelException(
                    NovelErrorCodes.Corrupt,
                    $"review report record {record.RecordId} is malformed; coverage cannot be trusted"))
            .ToArray();

        // 豁免必须先生效：已登记的豁免不带阻塞，但导出清单里仍然列出来（不伪装无问题）。
        var waiverRecords = await QueryAllRecordsAsync(
            caller, bookId, branchId, NovelReviewRecordKinds.Waiver, cancellation).ConfigureAwait(false);
        var waivers = waiverRecords
            .Select(record => Json<EvidenceWaiver>(record.BodyJson)
                ?? throw new NovelException(
                    NovelErrorCodes.Corrupt,
                    $"waiver record {record.RecordId} is malformed; exemptions cannot be trusted"))
            .ToArray();
        var waivedFindingIds = waivers
            .Select(waiver => waiver.FindingId)
            .ToHashSet(StringComparer.Ordinal);

        var covering = new List<ReviewReport>();
        var uncovered = new List<string>();
        var blocking = new List<string>();
        var warnings = new List<string>();
        foreach (var waiver in waivers)
        {
            warnings.Add($"豁免：{waiver.FindingId}（{waiver.Reason}）");
        }

        foreach (var chapterId in chapterIds)
        {
            // 成稿整理检查（#1054 步骤 1）：异常空章与未完成占位属于硬问题，
            // 阻塞「审定成稿」；工作稿导出把它们写进导出清单，作者看得见。
            var frozenDocument = await _store.GetDocumentAsync(
                new NovelDocumentQuery(bookId, branchId, chapterId, frozen.DocumentRevisions.GetValueOrDefault(chapterId)),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (frozenDocument is null)
            {
                blocking.Add($"{chapterId}: 冻结修订正文缺失");
                warnings.Add($"{chapterId}: 冻结修订正文缺失");
            }
            else
            {
                var chapterText = string.Join("\n", frozenDocument.Blocks.Select(block => block.Text));
                if (chapterText.Trim().Length == 0)
                {
                    blocking.Add($"{chapterId}: 空章（冻结修订没有正文）");
                    warnings.Add($"{chapterId}: 空章（冻结修订没有正文）");
                }
                else if (PlaceholderOf(chapterText) is { } marker)
                {
                    blocking.Add($"{chapterId}: 未完成占位（{marker}）");
                    warnings.Add($"{chapterId}: 未完成占位（{marker}）");
                }
            }

            // 证据分两层：
            // 1) 「读到这份冻结状态」的报告（同书同分支、readSet + 两个基线指针都对得上、扫描了该章）——
            //    它们的发现必须计入阻塞，哪怕报告没声明实际完成的检查种类（旧 clean 不能遮重大项）。
            // 2) 其中**实际完成**了审定所需检查类别的报告才算「覆盖」，才可能支撑审定成稿。
            var chapterReports = parsed
                .Where(report => MentionsFrozenChapter(report, frozen, chapterId))
                .ToArray();
            var coveringReports = chapterReports
                .Where(report => ReadsFrozenState(report, frozen, chapterId) && HasRequiredCheckKinds(report))
                .ToArray();
            // 未解决的高影响问题按**所有**读到这份冻结状态的报告取并集（不论它是否足以支撑审定）：
            // 后来的 clean 报告、或只做了 rules 的报告，都不能抹掉更早的重大发现。
            foreach (var finding in chapterReports
                .SelectMany(report => report.Findings)
                .Where(finding =>
                    finding.Kind == FindingKind.VerifiableConflict &&
                    finding.Severity is FindingSeverity.Critical or FindingSeverity.Major &&
                    finding.Status is FindingStatus.Open or FindingStatus.Acknowledged &&
                    !waivedFindingIds.Contains(finding.Id) &&
                    finding.Evidence.Any(evidence => evidence.DocumentId == chapterId))
                .GroupBy(finding => finding.Id, StringComparer.Ordinal)
                .Select(group => group.First()))
            {
                blocking.Add($"{chapterId}: 未解决高影响问题 {finding.Id}");
            }

            // 覆盖：必须有报告**实际完成**了审定所需的检查类别（rules-only 不能当语义审校）。
            if (coveringReports.Length == 0)
            {
                uncovered.Add(chapterId);
                continue;
            }

            covering.AddRange(coveringReports);
        }

        var changeSetRecords = await QueryAllRecordsAsync(
            caller, bookId, branchId, NovelReviewRecordKinds.ChangeSet, cancellation).ConfigureAwait(false);
        var outstanding = changeSetRecords
            .Select(record => (record.RecordId, Body: Json<ChangeSetProbe>(record.BodyJson)
                ?? throw new NovelException(
                    NovelErrorCodes.Corrupt,
                    $"change set record {record.RecordId} is malformed; outstanding work cannot be trusted")))
            .Where(item =>
                !string.Equals(item.Body.Status, nameof(ChangeSetStatus.Closed), StringComparison.Ordinal) &&
                !string.Equals(item.Body.Status, nameof(ChangeSetStatus.Superseded), StringComparison.Ordinal))
            .Select(item => item.RecordId)
            .ToArray();
        foreach (var changeSet in outstanding)
        {
            warnings.Add($"未清账改动集：{changeSet}");
        }

        return new AuditData(covering, uncovered, blocking, warnings, outstanding, waivers);
    }

    /// <summary>
    /// 报告是否**读到过**这一章的冻结修订（用于把已知的重大发现计入阻塞）：
    /// 同书同分支、扫描了该章且没有把它列进未扫区、扫描范围内每个文档的修订都等于冻结修订。
    /// 这里**不**要求覆盖完整：一份不完整报告里发现的重大冲突同样必须阻塞审定。
    /// </summary>
    private static bool MentionsFrozenChapter(ReviewReport report, NovelSnapshot frozen, string chapterId)
    {
        if (!report.ScannedDocumentIds.Contains(chapterId, StringComparer.Ordinal) ||
            report.UnscannedDocumentIds.Contains(chapterId, StringComparer.Ordinal) ||
            !string.Equals(report.InputSnapshot.BookId, frozen.BookId, StringComparison.Ordinal) ||
            !string.Equals(report.InputSnapshot.BranchId, frozen.BranchId, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var documentId in report.ScannedDocumentIds)
        {
            if (!frozen.DocumentRevisions.TryGetValue(documentId, out var frozenRevision) ||
                report.InputSnapshot.DocumentRevisions.GetValueOrDefault(documentId) != frozenRevision)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 报告是否读的确实是这份冻结状态（覆盖判定的前提）：完整覆盖 + IsCurrentFor
    /// （全部 readSet 修订与两个基线指针都对得上）。
    /// </summary>
    private static bool ReadsFrozenState(ReviewReport report, NovelSnapshot frozen, string chapterId)
    {
        if (!report.CoverageComplete ||
            !report.ScannedDocumentIds.Contains(chapterId, StringComparer.Ordinal) ||
            report.UnscannedDocumentIds.Contains(chapterId, StringComparer.Ordinal) ||
            !string.Equals(report.InputSnapshot.BookId, frozen.BookId, StringComparison.Ordinal) ||
            !string.Equals(report.InputSnapshot.BranchId, frozen.BranchId, StringComparison.Ordinal) ||
            !report.IsCurrentFor(frozen, frozen.CanonRevision, frozen.IntentRevision))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 报告是否**实际完成**了审定所需的检查类别：rules-only 不能当语义审校；
    /// 没有 CheckedKinds 的历史报告一律按「未审」处理（不能因为字段缺省就当通过）。
    /// </summary>
    private static bool HasRequiredCheckKinds(ReviewReport report)
    {
        var checkedKinds = report.EffectiveCheckedKinds;
        return RequiredCheckKinds.All(kind => checkedKinds.Contains(kind, StringComparer.Ordinal));
    }

    /// <summary>审定成稿要求的检查类别（与 <see cref="ReviewCheckKinds.Default"/> 同口径）。</summary>
    private static readonly string[] RequiredCheckKinds =
        [ReviewCheckKinds.Rules, ReviewCheckKinds.Semantic, ReviewCheckKinds.Placeholder];

    /// <summary>按 after 游标分页读完某类附属记录（不把第 501 条之后的记录当作不存在）。</summary>
    private async ValueTask<List<NovelRecordView>> QueryAllRecordsAsync(
        NovelCaller caller, string bookId, string branchId, string kind, CancellationToken cancellation)
    {
        const int PageSize = 200;
        var all = new List<NovelRecordView>();
        string? after = null;
        for (var page = 0; page < 500; page++)
        {
            var batch = await _store.QueryRecordsAsync(
                new NovelRecordQuery(bookId, branchId, kind, PageSize, after),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            all.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return all;
            }

            after = batch[^1].RecordId;
        }

        throw new NovelException(
            NovelErrorCodes.LimitExceeded,
            $"too many {kind} records to audit in one pass; the export snapshot would be unbounded");
    }

    internal sealed record ChangeSetProbe(string Status);

    private async ValueTask<List<ChapterText>> ReadChaptersAsync(
        NovelCaller caller, string bookId, string branchId, CompletionSnapshot completion,
        CancellationToken cancellation)
    {
        var chapters = new List<ChapterText>();
        foreach (var documentId in completion.OrderedChapterIds)
        {
            var revision = completion.SourceSnapshot.DocumentRevisions[documentId];
            var document = await _store.GetDocumentAsync(
                new NovelDocumentQuery(bookId, branchId, documentId, revision),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
                ?? throw new NovelException(
                    NovelErrorCodes.NotFound,
                    $"chapter {documentId} r{revision} is missing from the frozen snapshot");
            chapters.Add(new ChapterText(
                documentId, document.Title, document.Revision,
                string.Join("\n\n", document.Blocks.Select(block => block.Text.TrimEnd()))));
        }

        return chapters;
    }

    private static string RenderText(string title, IReadOnlyList<ChapterText> chapters, IReadOnlyList<string> warnings)
    {
        var builder = new StringBuilder();
        builder.AppendLine(title);
        builder.AppendLine();
        if (warnings.Count > 0)
        {
            builder.AppendLine("【导出清单】");
            foreach (var warning in warnings)
            {
                builder.AppendLine($"- {warning}");
            }

            builder.AppendLine();
        }

        for (var index = 0; index < chapters.Count; index++)
        {
            // TXT 只做 a/b 的标题去重（同义重复行 / 以正文首标题接管），不改其余正文的标题层级。
            var chapter = RenderChapter(index + 1, chapters[index], demoteHeadings: false);
            builder.AppendLine(chapter.Heading);
            builder.AppendLine();
            builder.AppendLine(chapter.Body);
            builder.AppendLine();
        }

        return builder.ToString();
    }

    /// <summary>
    /// Markdown 正文：标题、导出清单、**目录**，再按冻结顺序逐章正文。目录条目用稳定的
    /// <c>chapter-{n}</c> 锚点指到对应章节标题，不依赖各渲染器自带的标题 slug 算法；
    /// TXT 不带目录（纯正文交付）。正文字符数不计标题、清单与目录（见
    /// <see cref="ChapterCharacterCount"/>）。章标题文本与正文标题层级由
    /// <see cref="RenderChapter"/> 统一决定（#1120）。
    /// </summary>
    private static string RenderMarkdown(string title, IReadOnlyList<ChapterText> chapters, IReadOnlyList<string> warnings)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"# {title}");
        builder.AppendLine();
        if (warnings.Count > 0)
        {
            builder.AppendLine("> 导出清单");
            foreach (var warning in warnings)
            {
                builder.AppendLine($"> - {warning}");
            }

            builder.AppendLine();
        }

        var rendered = new List<RenderedChapter>(chapters.Count);
        for (var index = 0; index < chapters.Count; index++)
        {
            rendered.Add(RenderChapter(index + 1, chapters[index], demoteHeadings: true));
        }

        if (rendered.Count > 0)
        {
            builder.AppendLine("## 目录");
            builder.AppendLine();
            for (var index = 0; index < rendered.Count; index++)
            {
                builder.AppendLine(
                    $"{index + 1}. [{EscapeLinkText(rendered[index].Heading)}](#chapter-{index + 1})");
            }

            builder.AppendLine();
        }

        for (var index = 0; index < rendered.Count; index++)
        {
            builder.AppendLine($"<a id=\"chapter-{index + 1}\"></a>");
            builder.AppendLine();
            builder.AppendLine($"## {rendered[index].Heading}");
            builder.AppendLine();
            builder.AppendLine(rendered[index].Body);
            builder.AppendLine();
        }

        return builder.ToString();
    }

    /// <summary>目录链接文本转义：只处理会破坏 <c>[text](url)</c> 的字符。</summary>
    private static string EscapeLinkText(string text)
        => text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal);

    /// <summary>章标题的固定层级（Markdown 是 <c>##</c>；TXT 没有层级，仅做去重）。</summary>
    private const int ChapterHeadingLevel = 2;

    /// <summary>正文里 ATX 标题的最浅层级：必须深于章标题。</summary>
    private const int BodyHeadingLevel = ChapterHeadingLevel + 1;

    /// <summary>ATX 标题的最深层级。</summary>
    private const int DeepestHeadingLevel = 6;

    /// <summary>
    /// 导出后的一章：<see cref="Heading"/> 是章标题文本（Markdown 章标题行、目录条目与 TXT 章行共用同一文本），
    /// <see cref="Body"/> 是去重并按需降级后的正文。
    /// </summary>
    internal sealed record RenderedChapter(string Heading, string Body);

    /// <summary>
    /// 解析一章的导出形态（#1120）：
    /// <list type="number">
    /// <item>章标题文本：标题本身已以**与本章位置相同**的章序号开头时不再加 <c>第 N 章 </c> 前缀；
    /// 序号不同或没有序号时保留前缀（位置信息不能丢）。</item>
    /// <item>正文首个非空行若是 ATX 标题：与章标题同义（去序号与分隔符后相等）⇒ 去掉这一行；
    /// 带本章序号但文字不同（结构标题常是开书时的占位）⇒ 用这行当显示标题（目录同源）并去掉；
    /// 其它情况保留。</item>
    /// <item><paramref name="demoteHeadings"/> 为真（Markdown）时，把正文所有 ATX 标题整体降级，
    /// 使最浅一级深于章标题、相对层级不变、最深 <c>######</c>；TXT 不降级。</item>
    /// </list>
    /// </summary>
    internal static RenderedChapter RenderChapter(int position, ChapterText chapter, bool demoteHeadings)
    {
        var lines = new List<string>(
            chapter.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'));
        var title = chapter.Title;
        var dropped = false;

        var first = 0;
        while (first < lines.Count && string.IsNullOrWhiteSpace(lines[first]))
        {
            first++;
        }

        if (first < lines.Count && TryReadAtxHeading(lines[first], out _, out var headingText))
        {
            var normalizedHeading = NormalizeChapterTitle(headingText);
            var repeatsTitle = normalizedHeading.Length > 0 &&
                string.Equals(normalizedHeading, NormalizeChapterTitle(title), StringComparison.Ordinal);
            var carriesThisNumber =
                TryReadChapterNumberPrefix(headingText, out var headingNumber, out _) && headingNumber == position;
            if (repeatsTitle)
            {
                // a) 与章标题同义：正文这行是对章标题的重复，去掉（连同紧随的空行）。
                dropped = true;
            }
            else if (carriesThisNumber)
            {
                // b) 带本章序号但文字不同：以正文这行为本章显示标题，并去掉正文这行。
                title = headingText;
                dropped = true;
            }

            if (dropped)
            {
                var next = first + 1;
                while (next < lines.Count && string.IsNullOrWhiteSpace(lines[next]))
                {
                    next++;
                }

                lines.RemoveRange(first, next - first);
            }
        }

        var heading = ChapterHeadingText(position, title);
        var body = string.Join('\n', lines);
        if (dropped)
        {
            body = body.TrimEnd('\n');
        }

        return new RenderedChapter(heading, demoteHeadings ? DemoteChapterHeadings(body) : body);
    }

    /// <summary>章标题文本：标题自带本章序号时不再加前缀，否则补 <c>第 N 章 </c>。</summary>
    internal static string ChapterHeadingText(int position, string title)
    {
        var trimmed = title.Trim();
        return TryReadChapterNumberPrefix(trimmed, out var number, out _) && number == position
            ? trimmed
            : $"第 {position} 章 {trimmed}";
    }

    /// <summary>
    /// 把一章正文里的 ATX 标题整体降级，使最浅一级深于章标题（<c>##</c>），保持相对层级、最深六层；
    /// ``` / ~~~ 围栏代码块里的 <c>#</c> 行不是标题，原样保留。
    /// </summary>
    internal static string DemoteChapterHeadings(string body)
    {
        var lines = body.Split('\n');
        var levels = new int[lines.Length];
        var fenceChar = '\0';
        var fenceLength = 0;
        var minimum = int.MaxValue;
        for (var index = 0; index < lines.Length; index++)
        {
            if (TryReadFence(lines[index], out var candidateChar, out var candidateLength, out var bare))
            {
                if (fenceChar == '\0')
                {
                    fenceChar = candidateChar;
                    fenceLength = candidateLength;
                    continue;
                }

                if (bare && candidateChar == fenceChar && candidateLength >= fenceLength)
                {
                    fenceChar = '\0';
                    fenceLength = 0;
                    continue;
                }
            }

            if (fenceChar != '\0' || !TryReadAtxHeading(lines[index], out var level, out _))
            {
                continue;
            }

            levels[index] = level;
            minimum = Math.Min(minimum, level);
        }

        if (minimum >= BodyHeadingLevel)
        {
            return body;
        }

        var shift = BodyHeadingLevel - minimum;
        var builder = new StringBuilder(body.Length + lines.Length);
        for (var index = 0; index < lines.Length; index++)
        {
            if (index > 0)
            {
                builder.Append('\n');
            }

            if (levels[index] == 0)
            {
                builder.Append(lines[index]);
                continue;
            }

            var level = Math.Min(levels[index] + shift, DeepestHeadingLevel);
            builder.Append('#', level).Append(lines[index][levels[index]..]);
        }

        return builder.ToString();
    }

    /// <summary>读出 ATX 标题的层级与文本（<c>#</c>～<c>######</c> 后必须跟空格，可带闭合序列）。</summary>
    private static bool TryReadAtxHeading(string line, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        var hashes = 0;
        while (hashes < line.Length && line[hashes] == '#')
        {
            hashes++;
        }

        if (hashes is 0 or > DeepestHeadingLevel || hashes >= line.Length || line[hashes] != ' ')
        {
            return false;
        }

        level = hashes;
        var content = line[hashes..].Trim();
        var end = content.Length;
        while (end > 0 && content[end - 1] == '#')
        {
            end--;
        }

        if (end < content.Length && (end == 0 || content[end - 1] == ' '))
        {
            content = content[..end].Trim();
        }

        text = content;
        return true;
    }

    /// <summary>
    /// 围栏代码块行：<c>```</c> / <c>~~~</c> 至少三个；<paramref name="bare"/> 表示行尾没有信息串
    /// （只有这种形态才是闭合围栏）。
    /// </summary>
    private static bool TryReadFence(string line, out char fenceChar, out int fenceLength, out bool bare)
    {
        fenceChar = '\0';
        fenceLength = 0;
        bare = false;
        var start = 0;
        while (start < line.Length && line[start] == ' ')
        {
            start++;
        }

        if (start >= line.Length || (line[start] != '`' && line[start] != '~'))
        {
            return false;
        }

        var run = start;
        while (run < line.Length && line[run] == line[start])
        {
            run++;
        }

        if (run - start < 3)
        {
            return false;
        }

        fenceChar = line[start];
        fenceLength = run - start;
        bare = string.IsNullOrWhiteSpace(line[run..]);
        return true;
    }

    /// <summary>标题比较用的归一化：去章序号前缀、空白与 <c>·・:：—–-</c> 这类分隔符。</summary>
    internal static string NormalizeChapterTitle(string text)
    {
        var trimmed = text.Trim();
        if (TryReadChapterNumberPrefix(trimmed, out _, out var consumed))
        {
            trimmed = trimmed[consumed..];
        }

        var builder = new StringBuilder(trimmed.Length);
        foreach (var character in trimmed)
        {
            if (char.IsWhiteSpace(character) || IsChapterTitleSeparator(character))
            {
                continue;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    /// <summary>章标题里常见的前缀分隔符（与空白一起视为不承载意义）。</summary>
    private static bool IsChapterTitleSeparator(char character)
        => character is '·' or '・' or ':' or '：' or '—' or '–' or '-';

    /// <summary>
    /// 读出开头的章序号（<c>第 N 章</c>，N 是阿拉伯数字或中文数字，允许 <c>第 N 章</c> 里的空格）。
    /// 解析不出数字（如「第三十几章」）时返回 false，调用方按「没有序号」处理。
    /// </summary>
    internal static bool TryReadChapterNumberPrefix(string text, out int number, out int consumed)
    {
        number = 0;
        consumed = 0;
        var index = 0;
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        if (index >= text.Length || text[index] != '第')
        {
            return false;
        }

        index++;
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        var digitsStart = index;
        if (index < text.Length && text[index] is >= '0' and <= '9')
        {
            while (index < text.Length && text[index] is >= '0' and <= '9')
            {
                index++;
            }

            if (!int.TryParse(text.AsSpan(digitsStart, index - digitsStart), out number))
            {
                return false;
            }
        }
        else
        {
            while (index < text.Length && IsChineseNumeral(text[index]))
            {
                index++;
            }

            if (index == digitsStart ||
                !TryParseChineseNumeral(text.AsSpan(digitsStart, index - digitsStart), out number))
            {
                return false;
            }
        }

        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        if (index >= text.Length || text[index] != '章')
        {
            return false;
        }

        consumed = index + 1;
        return true;
    }

    private static bool IsChineseNumeral(char character)
        => character is '零' or '〇' or '一' or '二' or '三' or '四' or '五' or '六' or '七' or '八' or '九'
            or '十' or '百' or '千' or '两';

    /// <summary>中文数字（到千位）解析；形态有歧义（如「一二」）时返回 false。</summary>
    private static bool TryParseChineseNumeral(ReadOnlySpan<char> digits, out int value)
    {
        value = 0;
        var section = 0;
        var pending = -1;
        foreach (var character in digits)
        {
            switch (character)
            {
                case '零' or '〇':
                    pending = pending < 0 ? 0 : pending;
                    break;
                case '十' or '百' or '千':
                    var digit = pending < 0 ? 1 : pending;
                    section += character switch
                    {
                        '十' => digit * 10,
                        '百' => digit * 100,
                        _ => digit * 1000,
                    };
                    pending = -1;
                    break;
                default:
                    if (pending > 0)
                    {
                        return false;
                    }

                    pending = character switch
                    {
                        '一' => 1,
                        '二' or '两' => 2,
                        '三' => 3,
                        '四' => 4,
                        '五' => 5,
                        '六' => 6,
                        '七' => 7,
                        '八' => 8,
                        '九' => 9,
                        _ => -1,
                    };
                    if (pending < 0)
                    {
                        return false;
                    }

                    break;
            }
        }

        value = section + (pending < 0 ? 0 : pending);
        return true;
    }

    private async ValueTask<CompletionSnapshot> RequireSnapshotAsync(
        NovelCaller caller, string bookId, string branchId, string snapshotId,
        CancellationToken cancellation)
        => await GetSnapshotAsync(caller, bookId, branchId, snapshotId, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, $"completion snapshot {snapshotId} not found");

    /// <summary>
    /// 从冻结结构派生导出顺序：按父子关系深度优先遍历（卷 → 章 → 场景），同级按
    /// (OrderKey, NodeId) 稳定排序。只收 Chapter 节点的文档；没有章节、重复绑定、
    /// 环/悬挂节点都拒绝，不按全局 OrderKey 拍平（跨卷重置 order 会交错）。
    /// </summary>
    private static IReadOnlyList<string> DeriveChapterOrder(NovelSnapshot snapshot)
    {
        var children = snapshot.Structure
            .GroupBy(node => node.ParentId ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderBy(node => node.OrderKey, StringComparer.Ordinal)
                    .ThenBy(node => node.NodeId, StringComparer.Ordinal)
                    .ToArray(),
                StringComparer.Ordinal);
        var documents = new List<string>();
        var seenNodes = new HashSet<string>(StringComparer.Ordinal);
        var activePath = new HashSet<string>(StringComparer.Ordinal);

        void Visit(string parentId, string pathLabel)
        {
            if (!children.TryGetValue(parentId, out var nodes))
            {
                return;
            }

            foreach (var node in nodes)
            {
                if (!activePath.Add(node.NodeId))
                {
                    throw new NovelException(
                        NovelErrorCodes.InvalidRequest,
                        $"frozen structure has a cycle at node {node.NodeId} ({pathLabel})");
                }

                seenNodes.Add(node.NodeId);
                if (node.Kind == NovelStructureNodeKind.Chapter)
                {
                    if (string.IsNullOrWhiteSpace(node.DocumentId))
                    {
                        throw new NovelException(
                            NovelErrorCodes.InvalidRequest,
                            $"frozen chapter node {node.NodeId} binds no document");
                    }

                    documents.Add(node.DocumentId);
                }

                Visit(node.NodeId, pathLabel);
                activePath.Remove(node.NodeId);
            }
        }

        Visit(string.Empty, "root");
        if (seenNodes.Count != snapshot.Structure.Count)
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest,
                "frozen structure has nodes unreachable from the root (dangling parent or cycle)");
        }

        if (documents.Count == 0)
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest,
                "frozen structure has no chapter documents; there is nothing to export");
        }

        if (documents.Distinct(StringComparer.Ordinal).Count() != documents.Count)
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest,
                "frozen structure binds the same document to multiple chapters");
        }

        return documents;
    }

    private static bool SameContent(NovelSnapshot frozen, NovelSnapshot current)
    {
        if (frozen.DocumentRevisions.Count != current.DocumentRevisions.Count ||
            frozen.CanonRevision?.DocumentId != current.CanonRevision?.DocumentId ||
            frozen.CanonRevision?.Revision != current.CanonRevision?.Revision ||
            frozen.IntentRevision?.DocumentId != current.IntentRevision?.DocumentId ||
            frozen.IntentRevision?.Revision != current.IntentRevision?.Revision)
        {
            return false;
        }

        foreach (var entry in frozen.DocumentRevisions)
        {
            if (!current.DocumentRevisions.TryGetValue(entry.Key, out var revision) || revision != entry.Value)
            {
                return false;
            }
        }

        return frozen.Structure.Count == current.Structure.Count &&
            frozen.Structure.Zip(current.Structure).All(pair =>
                pair.First.NodeId == pair.Second.NodeId &&
                pair.First.Kind == pair.Second.Kind &&
                pair.First.ParentId == pair.Second.ParentId &&
                pair.First.OrderKey == pair.Second.OrderKey &&
                pair.First.DocumentId == pair.Second.DocumentId);
    }

    /// <summary>正文里遗留的未完成占位标记（存在即阻塞审定导出；不猜测语义）。</summary>
    private static readonly string[] PlaceholderMarkers =
        ["TODO", "TBD", "FIXME", "待补", "待定", "待写", "【待", "（待", "(待"];

    private static string? PlaceholderOf(string text)
        => PlaceholderMarkers.FirstOrDefault(
            marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static string BuildCoverageSummary(AuditData audit)
    {
        var total = audit.CoveringReports.Count + audit.UncoveredChapters.Count;
        return $"{audit.CoveringReports.Count}/{total} 章有覆盖该冻结修订的完整审校报告" +
            (audit.UncoveredChapters.Count > 0
                ? $"；未覆盖：{string.Join('、', audit.UncoveredChapters)}"
                : string.Empty);
    }

    private string ResolveArtifactPath(string fileRef)
    {
        var full = Path.GetFullPath(Path.Combine(_root, fileRef));
        var prefix = _root.EndsWith(Path.DirectorySeparatorChar)
            ? _root
            : _root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest, $"artifact reference escapes the export root: {fileRef}");
        }

        return full;
    }

    private static long CharacterCount(string text)
        => text.Count(character => !char.IsWhiteSpace(character));

    private static string Extension(ExportFormat format)
        => format == ExportFormat.Markdown ? "md" : "txt";

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(char.IsLetterOrDigit(character) || character is '-' or '_'
                ? character
                : '-');
        }

        var result = builder.ToString().Trim('-');
        return result.Length == 0 ? "novel" : result.Length > 60 ? result[..60] : result;
    }

    private static string SnapshotId(string requestId) => $"completion-{Hash(requestId)[..16]}";

    private static async ValueTask<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static string Hash(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string HashBytes(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Json<T>(T value)
        => System.Text.Json.JsonSerializer.Serialize(
            value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

    private static T? Json<T>(string json)
        where T : class
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<T>(
                json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

/// <summary>读取 core 里存放的审校报告（report 记录体包了一层 requestId/fingerprint）。</summary>
internal static class ReviewReportReader
{
    private sealed record Wrapper(string RequestId, string Fingerprint, ReviewReport Report);

    public static ReviewReport? TryRead(string bodyJson)
    {
        try
        {
            var options = new System.Text.Json.JsonSerializerOptions(
                System.Text.Json.JsonSerializerDefaults.Web);
            var wrapper = System.Text.Json.JsonSerializer.Deserialize<Wrapper>(bodyJson, options);
            return wrapper?.Report;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
