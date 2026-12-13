#pragma warning disable CA1416 // Windows ACL 事实读取：仅当 entry 带 Windows 安全描述符时执行，POSIX 走权限位分支。
using System.Security.AccessControl;
using System.Security.Principal;

namespace Longe.LocalStorage;

/// <summary>一次私有产物事实快照：owner、平台权限位、DACL 保护与授权主体。</summary>
/// <param name="Path">被检查的绝对路径。</param>
/// <param name="Private">是否满足 owner-only 私有边界（POSIX 0600/0700，Windows protected owner DACL）。</param>
/// <param name="Owner">真实 owner 标识（POSIX uid 摘要，Windows owner SID）。</param>
/// <param name="OwnerMatchesCurrentUser">
/// owner 是否**精确**等于当前进程用户主体（POSIX effective UID / Windows <see cref="WindowsIdentity.User"/>）。
/// 注意区别于既有 authority 策略里的 <c>CurrentTokenOwner</c>（提升/SSH token 下可能是
/// Administrators）：这一列只回答“产物是不是当前用户的”。
/// </param>
/// <param name="UnixMode">POSIX 权限位（八进制字符串）；Windows 为 null。</param>
/// <param name="DaclProtected">Windows DACL 是否受保护；POSIX 恒为 true（无继承概念）。</param>
/// <param name="AllowedSids">Windows allow ACE 的主体 SID；POSIX 为空。</param>
public sealed record PrivatePathFacts(
    string Path,
    bool Private,
    string Owner,
    bool OwnerMatchesCurrentUser,
    string? UnixMode,
    bool DaclProtected,
    IReadOnlyList<string> AllowedSids);

/// <summary>供验收脚本消费的私有产物事实读取（复用既有 owner-only 判定，不另建一套 ACL 逻辑）。</summary>
public static partial class OwnerOnlyPath
{
    /// <summary>
    /// 读取 <paramref name="path"/> 的真实私有事实：owner、权限位、DACL 保护状态与授权主体。
    /// 只读且不修改任何权限；不可验证的 entry（非 owner、链接、非预期类型）按既有语义抛
    /// <see cref="LocalPathSecurityException"/>，不伪装成私有。
    /// <para>这是**按路径**读取，调用方若已持有 exact handle 应改用 <see cref="InspectPrivateFacts(FileStream, string)"/>，
    /// 否则路径被替换后会把另一个对象当成自己的产物。</para>
    /// </summary>
    /// <param name="path">要检查的绝对路径。</param>
    /// <returns>私有事实快照。</returns>
    public static PrivatePathFacts InspectPrivateFacts(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        var entry = PathSecurity.Inspect(full);
        PathSecurity.Require(entry, entry.Kind, full);
        return ToFacts(full, entry);
    }

    /// <summary>
    /// 从**仍打开的 exact handle** 读取私有事实，并在返回前复核该 handle 仍指向
    /// <paramref name="path"/>（identity 未改变）。路径被同一用户替换时抛
    /// <see cref="LocalPathSecurityException"/>（<c>IdentityChanged</c>），不把 winner 当成本次写入的产物。
    /// </summary>
    /// <param name="stream">持有中的 exact handle。</param>
    /// <param name="path">写入请求的权威路径。</param>
    /// <returns>私有事实快照。</returns>
    public static PrivatePathFacts InspectPrivateFacts(FileStream stream, string path)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        var opened = PathSecurity.Inspect(stream);
        // 同一 handle 的 identity 复核：handle 仍必须是 path 当前指向的对象。
        PathSecurity.RequireHandlePath(stream, full, opened);
        return ToFacts(full, opened);
    }

    private static PrivatePathFacts ToFacts(string full, LocalEntry entry)
    {
        var unixMode = entry.UnixMode is { } mode
            ? "0" + Convert.ToString((int)mode & 0x1FF, 8)
            : null;
        var protectedDacl = true;
        var allowedSids = new List<string>();
        if (entry.WindowsSecurity is not null)
        {
            FileSystemSecurity security = entry.Kind == LocalEntryKind.Directory
                ? new DirectorySecurity()
                : new FileSecurity();
            security.SetSecurityDescriptorSddlForm(entry.WindowsSecurity, AccessControlSections.Access);
            protectedDacl = security.AreAccessRulesProtected;
            foreach (var rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>())
            {
                if (rule.AccessControlType == AccessControlType.Allow)
                    allowedSids.Add(((SecurityIdentifier)rule.IdentityReference).Value);
            }
        }
        return new PrivatePathFacts(
            full,
            PathSecurity.IsPrivate(entry),
            entry.Owner,
            PathSecurity.IsCurrentOwner(entry),
            unixMode,
            protectedDacl,
            allowedSids);
    }
}
#pragma warning restore CA1416
