namespace Longe.Storage;

/// <summary>storage hub 稳定错误码。</summary>
public static class StorageErrorCodes
{
    /// <summary>重复注册同名 backend。</summary>
    public const string DuplicateBackend = "DUPLICATE_BACKEND";

    /// <summary>引用了不存在的 backend / domain / key 路由。</summary>
    public const string UnknownRoute = "UNKNOWN_ROUTE";

    /// <summary>同名 domain 以不同 payload 类型或版本重复声明。</summary>
    public const string DuplicateDomain = "DUPLICATE_DOMAIN";

    /// <summary>介质上的记录版本与 domain 声明的 schema 版本不一致。</summary>
    public const string FormatMismatch = "FORMAT_MISMATCH";

    /// <summary>介质内容无法解析（corrupt medium）。</summary>
    public const string CorruptMedium = "CORRUPT_MEDIUM";

    /// <summary>CAS 期望不满足或记录已被并发修改。</summary>
    public const string Conflict = "CONFLICT";

    /// <summary>payload 无法用 domain codec 解码。</summary>
    public const string DecodeFailure = "DECODE_FAILURE";

    /// <summary>domain 声明的 invalid-record policy 不被其 kind 或 backend capability 接受。</summary>
    public const string UnsupportedPolicy = "UNSUPPORTED_POLICY";

    /// <summary>exact-record quarantine 未能完成；整体失败，绝不降级为跳过或删除。</summary>
    public const string QuarantineFailure = "QUARANTINE_FAILURE";
}

/// <summary>storage hub 领域异常。</summary>
public sealed class StorageException(string code, string message, Exception? inner = null)
    : Exception($"[{code}] {message}", inner)
{
    /// <summary>稳定错误码。</summary>
    public string Code { get; } = code;
}
