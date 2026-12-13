using System.Runtime.InteropServices;

namespace Cordis.Supervision;

/// <summary>
/// POSIX 信号处置的最小查询与重取（#1010）。
/// </summary>
/// <remarks>
/// <para>
/// .NET 运行时对启动时已忽略（<c>SIG_IGN</c>）的信号不安装托管 handler：runtime
/// <c>pal_signal.c</c> 的 <c>InstallSignalHandler</c> 原文 “We respect ignored
/// signals”——它直接返回而不调用 <c>sigaction</c>。于是 <c>PosixSignalRegistration</c>
/// 的注册对象存在，但 SIGHUP 既不触发托管回调、也不走默认处置。detached / nohup
/// 类启动链会把 SIGHUP 以 <c>SIG_IGN</c> 交给宿主；自 2026-10-24 起
/// <see cref="HostShutdownSignals"/> 默认尊重该忽略，仅显式
/// <c>reclaimInheritedSighup</c>（<c>--reclaim-sighup</c>）时才经本类重取。
/// </para>
/// <para>
/// <b>为什么用 <c>sigaction</c> 而不是 <c>signal()</c></b>：<c>signal()</c> 的返回值是
/// handler 联合字段，按 <c>sa_handler</c> 语义恢复会破坏带 <c>SA_SIGINFO</c> 的第三方
/// handler（其 <c>sa_sigaction</c> 与 <c>sa_handler</c> 共用存储但调用约定不同）。
/// 本类只读写完整的 <c>struct sigaction</c>，且调用方只在两种自洽时点使用：
/// 运行时注册安装之前（写 <c>SIG_DFL</c>）与全部注册退订之后（在确认当前处置仍是
/// <c>SIG_DFL</c> 的前提下写回 <c>SIG_IGN</c>）。
/// </para>
/// <para>
/// 查询与写入是两个 syscall，对并发的非协作第三方存在不可消除的 TOCTOU 窗口；
/// Longe 内部所有处置变更由 <see cref="HostShutdownSignals"/> 的进程级锁串行化，
/// 外部并发只能尽力而为，这是明确的接口假设。
/// </para>
/// <para>
/// <b>查询失败是独立结果</b>：<see cref="TryReadHandler"/> 把“sigaction 查询本身
/// 失败”与“查询成功但值不符”区分开——调用方（<see cref="HostShutdownSignals"/>）
/// 在查询失败时不写处置、不把失败混同为第三方接管、不清除可重试的 pending 状态，
/// 并输出稳定诊断。本类不提供把失败折叠成 <see langword="false"/> 的布尔便利方法，
/// 防止调用点重新引入混同（#1010 第三轮审查项 1）。
/// </para>
/// </remarks>
internal static class PosixSignalDisposition
{
    /// <summary><c>SIG_DFL</c> 是空 handler。</summary>
    internal const nint DefaultHandler = 0;

    /// <summary><c>SIG_IGN</c> 在 Linux 与 macOS 上都是 1。</summary>
    internal const nint IgnoredHandler = 1;

    /// <summary>
    /// <c>struct sigaction</c> 的读写缓冲区：Linux/glibc 约 152 字节，macOS 约 16 字节，
    /// 统一用 256 字节覆盖，避免托管侧声明平台相关布局。
    /// </summary>
    private const int ActionBufferSize = 256;

    /// <summary>
    /// 读取当前处置的 handler 值（<c>sa_handler</c>/<c>sa_sigaction</c> 联合首字段）。
    /// 查询失败（<c>sigaction</c> 返回非 0）返回 <see langword="false"/>，此时
    /// <paramref name="handler"/> 无意义；调用方必须把查询失败与任何具体处置区分开。
    /// </summary>
    internal static bool TryReadHandler(int signal, out nint handler)
    {
        handler = -1;
        var action = AllocateZeroed();
        try
        {
            if (sigaction(signal, IntPtr.Zero, action) != 0)
            {
                return false;
            }

            // sa_handler/sa_sigaction 是 struct sigaction 的首个联合字段（两者共享存储）。
            handler = Marshal.ReadIntPtr(action);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(action);
        }
    }

    /// <summary>把处置写为默认；成功返回 <see langword="true"/>。</summary>
    internal static bool TrySetDefault(int signal)
    {
        var action = AllocateZeroed();
        try
        {
            return sigaction(signal, action, IntPtr.Zero) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(action);
        }
    }

    /// <summary>把处置写为忽略；成功返回 <see langword="true"/>。</summary>
    internal static bool TrySetIgnored(int signal)
    {
        var action = AllocateZeroed();
        try
        {
            Marshal.WriteIntPtr(action, IgnoredHandler);
            return sigaction(signal, action, IntPtr.Zero) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(action);
        }
    }

    private static IntPtr AllocateZeroed()
    {
        var action = Marshal.AllocHGlobal(ActionBufferSize);
        Marshal.Copy(new byte[ActionBufferSize], 0, action, ActionBufferSize);
        return action;
    }

    [DllImport("libc", EntryPoint = "sigaction", SetLastError = true)]
    private static extern int sigaction(int signum, IntPtr act, IntPtr oldact);
}
