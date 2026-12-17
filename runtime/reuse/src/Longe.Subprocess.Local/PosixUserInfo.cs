using System.Runtime.InteropServices;

namespace Longe.Subprocess.Local;

/// <summary>
/// POSIX 账户记录访问（getpwuid）：上游 <c>userInfo().shell</c> 的对应物——
/// 取 effective uid 的 pw_shell 字段，不看 <c>$SHELL</c> 环境变量。
/// </summary>
public static class PosixUserInfo
{
    /// <summary>The user's login shell: the pw_shell field of the getpwuid
    /// record for the effective uid. Returns null when the account record is
    /// unreadable or the field is empty.</summary>
    public static string? UserShell()
    {
        var entry = GetPwUid(GetUid());
        if (entry == IntPtr.Zero)
        {
            return null;
        }

        // passwd layout (64-bit): pw_shell sits after name/passwd/uid/gid/gecos/dir
        // on Linux; macOS inserts pw_change and pw_class before gecos.
        var offset = OperatingSystem.IsMacOS() ? 56 : 40;
        var shell = Marshal.ReadIntPtr(entry, offset);
        return shell == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(shell);
    }

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUid();

    [DllImport("libc", EntryPoint = "getpwuid")]
    private static extern IntPtr GetPwUid(uint uid);
}
