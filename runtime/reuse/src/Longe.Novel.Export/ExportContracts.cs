namespace Longe.Novel.Export;

using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;

/// <summary>export 域的 core 附属记录类别（快照与回执均经 core 事务持久）。</summary>
public static class NovelExportRecordKinds
{
    /// <summary>完本验收快照。</summary>
    public const string Completion = "export.completion";

    /// <summary>导出回执（requestId 幂等）。</summary>
    public const string Receipt = "export.receipt";

    /// <summary>
    /// 导出意图：发布产物**之前**冻结的「这次导出到底导出什么」（标题、警告、章节与冻结修订、
    /// 正文字数、内容 hash、产物引用、时间）。崩溃窗口恢复必须重放这份意图，不能重新判定
    /// 出另一份结果（发布后回执前新增审校/改标题都不得污染已发布的字节）。
    /// </summary>
    public const string Intent = "export.intent";
}

/// <summary>导出格式（首期 TXT/Markdown；DOCX/EPUB 为后续 adapter，返回 Unsupported，不改扩展名冒充）。</summary>
public enum ExportFormat
{
    /// <summary>UTF-8 纯文本。</summary>
    Txt,

    /// <summary>Markdown。</summary>
    Markdown,

    /// <summary>DOCX（尚未实现 adapter；请求该格式返回 Unsupported + TXT/Markdown 替代建议）。</summary>
    Docx,

    /// <summary>EPUB（尚未实现 adapter；请求该格式返回 Unsupported + TXT/Markdown 替代建议）。</summary>
    Epub,
}

/// <summary>
/// 完本验收快照（#1054 CompletionSnapshot）：<see cref="SourceSnapshot"/> 是冻结的
/// <see cref="NovelSnapshot"/>，携带固定 DocumentRevisions、冻结 Structure 与
/// CanonRevision/IntentRevision；快照后继续改稿不影响旧快照。
/// </summary>
/// <param name="SnapshotId">快照 id。</param>
/// <param name="SourceSnapshot">冻结的源快照（结构/修订向量/基线引用的唯一权威）。</param>
/// <param name="OrderedChapterIds">章节顺序（按冻结结构排序的章节文档 id）。</param>
/// <param name="ReviewRunIds">纳入的审校报告 id（覆盖证据）。</param>
/// <param name="OutstandingChangeSetIds">未清账的 ChangeSet id（导出清单如实保留）。</param>
/// <param name="Waivers">已登记的豁免（带理由与证据指纹）。</param>
/// <param name="CoverageSummary">检查覆盖摘要（不把未查区当通过）。</param>
/// <param name="ManifestHash">清单哈希（绑定以上全部内容）。</param>
public sealed record CompletionSnapshot(
    string SnapshotId,
    NovelSnapshot SourceSnapshot,
    IReadOnlyList<string> OrderedChapterIds,
    IReadOnlyList<string> ReviewRunIds,
    IReadOnlyList<string> OutstandingChangeSetIds,
    IReadOnlyList<EvidenceWaiver> Waivers,
    string CoverageSummary,
    string ManifestHash)
{
    /// <summary>作品 id（固定源快照自带）。</summary>
    public string BookId => SourceSnapshot.BookId;

    /// <summary>分支 id（固定源快照自带）。</summary>
    public string BranchId => SourceSnapshot.BranchId;

    /// <summary>冻结时的分支 head 修订。</summary>
    public long BranchRevision => SourceSnapshot.Revision;
}

/// <summary>快照审计结论。</summary>
/// <param name="SnapshotId">快照 id。</param>
/// <param name="AllDeclaredScopesChecked">声明范围是否全部有检查结果。</param>
/// <param name="BlockingIssues">阻塞项（高影响未处理 / 未覆盖）。</param>
/// <param name="Warnings">非阻塞警告（含 Deferred/豁免/工作稿标记）。</param>
/// <param name="FinalExportAllowed">是否允许「审定成稿」导出。</param>
/// <param name="WorkingDraftExportAllowed">是否允许作者显式选择「工作稿导出」。</param>
public sealed record SnapshotAudit(
    string SnapshotId,
    bool AllDeclaredScopesChecked,
    IReadOnlyList<string> BlockingIssues,
    IReadOnlyList<string> Warnings,
    bool FinalExportAllowed,
    bool WorkingDraftExportAllowed);

/// <summary>导出选项。</summary>
/// <param name="AllowWorkingDraft">作者显式选择带警告的工作稿导出（不是审定通过）。</param>
/// <param name="Appendix">可选资料附录（显式勾选；单独文件，不混入正文）。</param>
public sealed record ExportOptions(
    bool AllowWorkingDraft = false,
    string? Appendix = null);

/// <summary>
/// 导出请求（#1054 ExportRequest）。<see cref="BookId"/>/<see cref="BranchId"/> 显式携带，
/// 调用者另行传可信 <see cref="NovelCaller"/>；同 <see cref="RequestId"/> 同载荷返回原回执，
/// 不同载荷拒绝。
/// </summary>
/// <param name="RequestId">幂等键。</param>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="SnapshotId">冻结快照 id（成品只来自该快照，不混当前 head）。</param>
/// <param name="Format">导出格式。</param>
/// <param name="Options">选项。</param>
public sealed record ExportRequest(
    string RequestId,
    string BookId,
    string BranchId,
    string SnapshotId,
    ExportFormat Format,
    ExportOptions Options);

/// <summary>导出回执（#1054 ExportReceipt）。</summary>
/// <param name="RequestId">幂等键。</param>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="SnapshotId">源快照 id。</param>
/// <param name="Format">输出格式。</param>
/// <param name="FormatVersion">格式版本（供 adapter 演进）。</param>
/// <param name="FileRef">已发布产物引用（导出私有目录内的稳定相对引用；不是物理路径）。</param>
/// <param name="ContentHash">产物内容 SHA-256（小写十六进制）。</param>
/// <param name="CharacterCount">正文字符数（去空白口径）。</param>
/// <param name="Warnings">导出清单警告（豁免/Deferred/工作稿等）。</param>
/// <param name="ExportedAt">导出时刻（UTC）。</param>
public sealed record ExportReceipt(
    string RequestId,
    string BookId,
    string BranchId,
    string SnapshotId,
    ExportFormat Format,
    string FormatVersion,
    string FileRef,
    string ContentHash,
    long CharacterCount,
    IReadOnlyList<string> Warnings,
    DateTimeOffset ExportedAt);

/// <summary>
/// 已验证产物内容句柄（Web/经典入口下载 seam）：只读流 + 元数据。
/// 物理路径不出现在合同里；打开时做作用域校验、owner-only/no-follow 路径安全与
/// 发布 hash 复核。只有稳定 missing（回执/产物确实不存在）或跨 scope（隐藏存在性）
/// 返回 null；I/O 错误、owner/类型/symlink 异常、identity 或 hash 不再匹配一律
/// 以 <c>NovelException</c>（如 <c>novel/corrupt</c>） fail closed，不得伪装成 NotFound。
/// </summary>
public sealed record NovelArtifactStream : IAsyncDisposable
{
    /// <summary>产物引用（回执 FileRef）。</summary>
    public required string FileRef { get; init; }

    /// <summary>建议下载文件名（来自快照书名/章节标题的安全化结果，不含路径分隔符）。</summary>
    public required string FileName { get; init; }

    /// <summary>MIME 类型（text/plain; charset=utf-8 或 text/markdown; charset=utf-8）。</summary>
    public required string ContentType { get; init; }

    /// <summary>内容 SHA-256（打开时已与文件字节复核一致）。</summary>
    public required string ContentHash { get; init; }

    /// <summary>内容字节长度。</summary>
    public required long Length { get; init; }

    /// <summary>只读内容流（调用方负责用 <see cref="DisposeAsync"/> 释放）。</summary>
    public required Stream Content { get; init; }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

/// <summary>完本验收服务（实现见 Longe.Novel.Export.Local；全部操作带可信调用者与显式书/分支）。</summary>
public interface INovelCompletionService
{
    /// <summary>
    /// 创建冻结快照（requestId 幂等）：采集当前分支快照（含冻结结构/修订向量/基线引用）、
    /// 章节顺序、审校运行、未清 ChangeSet、豁免与覆盖摘要，计算清单哈希。
    /// 快照后继续改稿不影响旧快照。
    /// </summary>
    /// <param name="requestId">幂等键。</param>
    /// <param name="caller">可信调用者（scope + actor）。</param>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="orderedChapterIds">章节顺序：
    /// 空列表 = 按冻结 <see cref="CompletionSnapshot.SourceSnapshot"/> 的 Structure 自动导出完整章节顺序
    ///（排序/重复遗漏/空章校验由 provider 单一权威完成）；
    /// 非空列表 = 严格按该分支冻结结构核验该范围（成员、顺序、归属缺失即拒绝）。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<CompletionSnapshot> CreateSnapshotAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        IReadOnlyList<string> orderedChapterIds,
        CancellationToken cancellation = default);

    /// <summary>读取快照（不存在或不属于调用作用域返回 null）。</summary>
    ValueTask<CompletionSnapshot?> GetSnapshotAsync(
        NovelCaller caller, string bookId, string branchId, string snapshotId,
        CancellationToken cancellation = default);

    /// <summary>审计：默认「审定成稿」门；未达标仅允许显式工作稿导出。</summary>
    ValueTask<SnapshotAudit> AuditAsync(
        NovelCaller caller, string bookId, string branchId, string snapshotId,
        CancellationToken cancellation = default);

    /// <summary>快照是否仍与工作书当前 head 一致（false =「工作稿有新修改」）。</summary>
    ValueTask<bool> IsSnapshotCurrentAsync(
        NovelCaller caller, string bookId, string branchId, string snapshotId,
        CancellationToken cancellation = default);
}

/// <summary>成书导出服务（#1054；原子发布、requestId 幂等、失败不残留伪完整文件）。</summary>
public interface INovelExportService
{
    /// <summary>
    /// 导出（requestId 幂等）：按快照冻结 revision 读取章节，渲染格式，
    /// 写临时→hash 校验→no-replace 原子发布；重放同 RequestId 返回原回执。
    /// DOCX/EPUB 返回 <see cref="NovelErrorCodes.UnsupportedFormat"/>。
    /// </summary>
    /// <param name="caller">可信调用者（scope + actor）。</param>
    /// <param name="request">导出请求（含显式书/分支/快照）。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<ExportReceipt> ExportAsync(
        NovelCaller caller, ExportRequest request, CancellationToken cancellation = default);

    /// <summary>按 RequestId 读取既有回执；不存在或不属于调用作用域返回 null。</summary>
    ValueTask<ExportReceipt?> GetReceiptAsync(
        NovelCaller caller, string bookId, string branchId, string requestId,
        CancellationToken cancellation = default);

    /// <summary>
    /// 按导出回执打开已验证产物：作用域校验、owner-only/no-follow 路径安全、
    /// 发布后 hash 复核。只有稳定 missing 或跨 scope（隐藏存在性）返回 null；
    /// I/O、owner/类型/symlink、identity 或 hash 变化必须抛 <see cref="NovelException"/>（fail closed），
    /// 不得全部伪装成 NotFound。不接受物理路径；下载路径由实现从回执 FileRef 解析。
    /// </summary>
    ValueTask<NovelArtifactStream?> OpenArtifactAsync(
        NovelCaller caller, string bookId, string branchId, string requestId,
        CancellationToken cancellation = default);
}
