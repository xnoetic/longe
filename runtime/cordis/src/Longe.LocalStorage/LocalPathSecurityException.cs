namespace Longe.LocalStorage;

/// <summary>描述本地路径拒绝使用某个 entry 的原因。</summary>
public enum LocalPathSecurityFailure
{
    /// <summary>调用方要求的路径在安全复核时缺失。</summary>
    Missing,

    /// <summary>路径解析到 symlink 或 Windows reparse point。</summary>
    ReparsePoint,

    /// <summary>bounded read 的末段（exact target）解析到 link；与祖先段的 <see cref="ReparsePoint"/> 区分。</summary>
    ReparsePointTarget,

    /// <summary>路径存在，但不是调用方要求的 regular file 或 directory。</summary>
    UnexpectedType,

    /// <summary>entry owner 与当前有效 principal 不同。</summary>
    WrongOwner,

    /// <summary>entry 或 parent 的 filesystem identity 在操作期间发生变化。</summary>
    IdentityChanged,

    /// <summary>entry 的 mode 或 DACL 不满足请求的 owner-only 边界。</summary>
    Permissions,
}

/// <summary>表示本地路径 entry 违反所要求的类型、链接或权限边界。</summary>
public sealed class LocalPathSecurityException : IOException
{
    internal LocalPathSecurityException(
        LocalPathSecurityFailure failure,
        string message,
        Exception? inner = null,
        bool secureCreationRace = false,
        bool targetReplacement = false)
        : base(message, inner)
    {
        Failure = failure;
        IsSecureCreationRace = secureCreationRace;
        IsTargetReplacement = targetReplacement;
    }

    /// <summary>获取触发拒绝的安全边界。</summary>
    public LocalPathSecurityFailure Failure { get; }

    internal bool IsSecureCreationRace { get; }

    /// <summary>
    /// bounded read 的末段名字在 exact read 期间被整体重绑定到另一个 regular file，且目录
    /// authority 链复核仍一致——原子替换发布的正常形态，只有显式的 published-file 读可据此重读。
    /// </summary>
    internal bool IsTargetReplacement { get; }
}
