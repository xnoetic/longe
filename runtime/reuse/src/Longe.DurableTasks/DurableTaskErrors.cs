using System.Text.Json.Nodes;
using Longe.Core;

namespace Longe.DurableTasks;

/// <summary>
/// durable task 域的稳定 wire 错误码（#648）。全部以 <c>task/</c> 命名空间前缀出现；
/// 常量值即完整 wire 码，不再二次拼接。
/// </summary>
public static class DurableTaskErrorCodes
{
    /// <summary>缺少对应版本的任务定义代码；任务保持 pending，装回代码后恢复。</summary>
    public const string MissingDefinition = "task/missing-definition";

    /// <summary>存储中的定义版本高于当前代码支持的版本。</summary>
    public const string TooNew = "task/too-new";

    /// <summary>跨版本状态迁移抛错或返回非法结果；原字节保留。</summary>
    public const string MigrationFailed = "task/migration-failed";

    /// <summary>阶段执行返回但检查点与状态均未发生语义进展。</summary>
    public const string NoProgress = "task/no-progress";

    /// <summary>Revision/Etag CAS 并发冲突，或同 requestId 载荷冲突。</summary>
    public const string Conflict = "task/conflict";

    /// <summary>会话耐久准入投递未获持久化确认。</summary>
    public const string AdmissionFailed = "task/admission-failed";
}

/// <summary>durable task 域异常；实现 <see cref="IRemoteMarkedFailure"/> 供结构化失败判别。</summary>
/// <remarks><see cref="Code"/> 直接保存完整 wire 码（如 <c>task/conflict</c>）。</remarks>
public class DurableTaskException : Exception, IRemoteMarkedFailure
{
    /// <inheritdoc />
    public string RemoteCode => Code;

    /// <inheritdoc />
    public virtual JsonObject? RemoteDetails => Details;

    /// <summary>完整 wire 码，取 <see cref="DurableTaskErrorCodes"/> 之一。</summary>
    public string Code { get; }

    /// <summary>按码收窄的结构化细节；<see langword="null"/> 表示无。</summary>
    public JsonObject? Details { get; }

    /// <inheritdoc cref="DurableTaskException" />
    public DurableTaskException(string code, string message, JsonObject? details = null, Exception? inner = null)
        : base(message, inner)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        Code = code;
        Details = details;
    }
}

/// <summary>
/// Revision/Etag/claim CAS 冲突与同 requestId 载荷冲突（<c>task/conflict</c>）。
/// <see cref="IDurableTaskContext.CommitAsync"/>、<see cref="IDurableTasks.CreateAsync"/>
/// 与 <see cref="ISessionDurableAdmission.AdmitAsync"/>（同 admissionKey 不同 payload）
/// 均可能抛出；调用方须重新读取记录后再裁决。
/// </summary>
public sealed class DurableTaskConflictException : DurableTaskException
{
    /// <inheritdoc cref="DurableTaskConflictException" />
    public DurableTaskConflictException(string message, JsonObject? details = null, Exception? inner = null)
        : base(DurableTaskErrorCodes.Conflict, message, details, inner)
    {
    }
}
