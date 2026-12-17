using System.Text.Json.Nodes;
using Longe.Core;

namespace Longe.Novel.Core;

/// <summary>结构化小说领域失败（跨 ALC 可判别：只走结构化形状 + 码，不做类型判别）。</summary>
/// <param name="Code">稳定 wire 码（<c>novel/&lt;kebab&gt;</c>）。</param>
/// <param name="Message">已脱敏的可读说明。</param>
/// <param name="Retryable">是否可安全重试。</param>
/// <param name="Details">结构化细节（如 currentRevisions、documentId、blockId）。</param>
public sealed record NovelFailure(
    string Code,
    string Message,
    bool Retryable = false,
    JsonObject? Details = null);

/// <summary>小说领域的稳定失败码。</summary>
public static class NovelErrorCodes
{
    /// <summary>作品、分支或文档不存在，或调用作用域无权看到它（不泄漏存在性）。</summary>
    public const string NotFound = "novel/not-found";

    /// <summary>owner 不是 <c>human:</c> 主体，或缺少 authority。</summary>
    public const string ScopeRequired = "novel/scope-required";

    /// <summary>角色或操作被领域规则拒绝（如 Agent 无授权改作者块）。</summary>
    public const string Forbidden = "novel/forbidden";

    /// <summary>业务写范围不覆盖本次改动，或声明与实际不符。</summary>
    public const string ScopeDenied = "novel/scope-denied";

    /// <summary>CAS 失败：目标文档/读集版本已变化（details 带 currentRevisions）。</summary>
    public const string StaleRevision = "novel/stale-revision";

    /// <summary>读依赖未完全声明（保守冲突）或读集本身已变化。</summary>
    public const string ReadSetChanged = "novel/read-set-changed";

    /// <summary>同一 requestId 绑定了不同载荷。</summary>
    public const string RequestConflict = "novel/request-conflict";

    /// <summary>请求形状非法（details 带 reason）。</summary>
    public const string InvalidRequest = "novel/invalid-request";

    /// <summary>超出领域限额（details 带 limit/actual）。</summary>
    public const string LimitExceeded = "novel/limit-exceeded";

    /// <summary>跨进程租约等待超时（可重试）。</summary>
    public const string Busy = "novel/busy";

    /// <summary>日志、修订文件或快照损坏（fail closed，绝不静默跳过）。</summary>
    public const string Corrupt = "novel/corrupt";

    /// <summary>作品目录 identity 变化（fail closed）。</summary>
    public const string IdentityChanged = "novel/identity-changed";

    /// <summary>信封或 schema 版本不受支持，或请求的导出格式没有 adapter（如 DOCX/EPUB）。</summary>
    public const string UnsupportedFormat = "novel/unsupported-format";

    /// <summary>SourceRef 的 QuoteHash/span 与不可变原文不一致（派生结果不得悄悄引用新段落）。</summary>
    public const string SourceUnresolved = "novel/source-unresolved";

    /// <summary>块被锁定或 ownership 不允许本次写入。</summary>
    public const string BlockLocked = "novel/block-locked";

    /// <summary>派生结果试图写入作者管理块或把 provisional 直接升为 canon。</summary>
    public const string OwnershipDenied = "novel/ownership-denied";

    /// <summary>能力不可用（如未配置模型提取器），调用方不得把不可用当已同步。</summary>
    public const string Unavailable = "novel/unavailable";

    /// <summary>
    /// 外部调用**可能已发生/已计费**但结果不可知（超时、传输中断、流提前关闭、5xx、未分类失败）：
    /// 禁止自动重试，必须由人工/后续裁决；不能报成“未配置”或“确定失败”。
    /// </summary>
    public const string OutcomeUnknown = "novel/outcome-unknown";

    /// <summary>上下文预算不足且不可降级裁剪。</summary>
    public const string InsufficientBudget = "novel/insufficient-budget";

    /// <summary>跨分支引用/应用：必须显式合并且重新验证 scope/read set。</summary>
    public const string CrossBranch = "novel/cross-branch";

    /// <summary>已经存在（重复创建、同名稳定 id 冲突）。</summary>
    public const string AlreadyExists = "novel/already-exists";
}

/// <summary>结构化小说领域失败异常。</summary>
public sealed class NovelException : Exception, IRemoteMarkedFailure
{
    /// <summary>创建结构化失败。</summary>
    /// <param name="failure">失败描述。</param>
    /// <param name="inner">内层异常。</param>
    public NovelException(NovelFailure failure, Exception? inner = null)
        : base(failure?.Message ?? "novel failure", inner)
    {
        Failure = failure ?? throw new ArgumentNullException(nameof(failure));
    }

    /// <summary>以码与说明创建失败。</summary>
    /// <param name="code">稳定 wire 码。</param>
    /// <param name="message">已脱敏说明。</param>
    /// <param name="retryable">是否可安全重试。</param>
    /// <param name="details">结构化细节。</param>
    /// <param name="inner">内层异常。</param>
    public NovelException(
        string code,
        string message,
        bool retryable = false,
        JsonObject? details = null,
        Exception? inner = null)
        : this(new NovelFailure(code, message, retryable, details), inner)
    {
    }

    /// <summary>结构化失败描述。</summary>
    public NovelFailure Failure { get; }

    /// <inheritdoc />
    public string RemoteCode => Failure.Code;

    /// <inheritdoc />
    public JsonObject? RemoteDetails => Failure.Details;
}
