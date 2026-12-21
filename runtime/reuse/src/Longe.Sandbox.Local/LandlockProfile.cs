using System.Diagnostics;
using System.Runtime.InteropServices;
using Longe.LocalStorage;

namespace Longe.Sandbox.Local;

/// <summary>Linux Landlock 原生隔离可用性探测结果。</summary>
/// <param name="Available">当前宿主是否具备完整可用的 Landlock（ABI ≥ 3 且启动器功能自检通过）。</param>
/// <param name="Abi">内核报告的 Landlock ABI 版本；非 Linux 或内核未启用 Landlock 时为 <see langword="null"/>。</param>
/// <param name="HelperPath">解析到的 <c>longe-landlock-run</c> 辅助程序路径。</param>
/// <param name="Reason">结构化可用/拒绝原因（包含探测到的 ABI 或失败阶段，供 <c>SANDBOX_UNAVAILABLE</c> 诊断使用）。</param>
public sealed record LandlockAvailability(
    bool Available,
    int? Abi,
    string? HelperPath,
    string Reason);

/// <summary>
/// Linux Landlock（ABI ≥ 3，含 <c>LANDLOCK_ACCESS_FS_TRUNCATE</c>）探测与启动参数构造。
/// 子进程由 <c>longe-landlock-run</c> 在单线程内施加 <c>prctl(PR_SET_NO_NEW_PRIVS)</c> 与
/// <c>landlock_restrict_self</c> 后 <c>execvp</c> 目标命令，使整棵后代进程树继承同一内核文件域。
/// </summary>
public static partial class LandlockProfile
{
    /// <summary>要求最低 Landlock ABI 版本（v3 引入 <c>LANDLOCK_ACCESS_FS_TRUNCATE</c>）。</summary>
    public const int MinimumAbi = 3;

    /// <summary>Linux 统一系统调用号：<c>landlock_create_ruleset</c>（x86_64 与 aarch64 相同）。</summary>
    public const int SyscallCreateRuleset = 444;

    /// <summary>Linux 统一系统调用号：<c>landlock_add_rule</c>（x86_64 与 aarch64 相同）。</summary>
    public const int SyscallAddRule = 445;

    /// <summary>Linux 统一系统调用号：<c>landlock_restrict_self</c>（x86_64 与 aarch64 相同）。</summary>
    public const int SyscallRestrictSelf = 446;

    /// <summary>Linux <c>prctl</c> 常量：<c>PR_SET_NO_NEW_PRIVS</c>。</summary>
    public const int PrSetNoNewPrivs = 38;

    /// <summary>支持 TCP bind/connect 规则的最低 Landlock ABI 版本（Linux 6.7+）。</summary>
    public const int NetworkTcpMinimumAbi = 4;

    /// <summary>支持信号与抽象 UNIX 套接字隔离的最低 Landlock ABI 版本（Linux 6.12+）。</summary>
    public const int IpcScopeMinimumAbi = 6;

    /// <summary>
    /// 普通受限策略显式授予只读访问的 Linux 系统根（不放通根 <c>/</c>、不放通 <c>/home</c>、<c>/root</c> 或 <c>/var</c>，
    /// 使宿主家目录凭据如 <c>~/.ssh</c> 及非工作区私有目录在内核层真实不可读，同时保证动态链接器与标准工具链正常工作）。
    /// </summary>
    private static readonly string[] SystemReadRoots =
    [
        "/usr",
        "/bin",
        "/sbin",
        "/lib",
        "/lib32",
        "/lib64",
        "/libx32",
        "/etc",
        "/opt",
        "/proc",
        "/sys",
    ];

    private static readonly string[] SafeReadDevices =
    [
        "/dev/null",
        "/dev/zero",
        "/dev/full",
        "/dev/random",
        "/dev/urandom",
    ];

    private const uint CreateRulesetVersionFlag = 1U;

    private static readonly Lazy<LandlockAvailability> CachedHostAvailability =
        new(() => ProbeHost());

    /// <summary>当前进程缓存的宿主 Landlock 可用性快照。</summary>
    internal static LandlockAvailability CurrentAvailability => CachedHostAvailability.Value;

    /// <summary>
    /// 纯判定函数：根据平台、探测到的内核 ABI、辅助程序存在性与功能探针结果给出 fail-closed 可用性结论。
    /// </summary>
    /// <param name="isLinux">当前操作系统是否为 Linux。</param>
    /// <param name="kernelAbi">内核返回的 Landlock ABI 版本；未启用或不支持时为 <see langword="null"/> 或负数。</param>
    /// <param name="helperExists">本地 <c>longe-landlock-run</c> 可执行文件是否存在。</param>
    /// <param name="probeSucceeded"><c>longe-landlock-run --probe</c> 真实建立并施加规则集是否成功。</param>
    /// <param name="helperPath">辅助程序路径（诊断用）。</param>
    /// <param name="detail">系统调用错误码或探针 stderr 摘要。</param>
    /// <returns>可用性判定结果。</returns>
    public static LandlockAvailability EvaluateAvailability(
        bool isLinux,
        int? kernelAbi,
        bool helperExists,
        bool probeSucceeded,
        string? helperPath = null,
        string? detail = null)
    {
        if (!isLinux)
        {
            return new LandlockAvailability(
                false,
                null,
                helperPath,
                "host OS is not Linux");
        }

        if (kernelAbi is null or < 0)
        {
            var suffix = string.IsNullOrWhiteSpace(detail) ? "" : $" ({detail})";
            return new LandlockAvailability(
                false,
                null,
                helperPath,
                $"Linux kernel does not enforce Landlock{suffix}");
        }

        if (kernelAbi.Value < MinimumAbi)
        {
            return new LandlockAvailability(
                false,
                kernelAbi.Value,
                helperPath,
                $"Linux Landlock ABI v{kernelAbi.Value} is below minimum required ABI v{MinimumAbi} (truncate support required)");
        }

        if (!helperExists)
        {
            return new LandlockAvailability(
                false,
                kernelAbi.Value,
                helperPath,
                $"native Landlock helper is missing: {helperPath ?? "longe-landlock-run"}");
        }

        if (!probeSucceeded)
        {
            var suffix = string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}";
            return new LandlockAvailability(
                false,
                kernelAbi.Value,
                helperPath,
                $"native Landlock functional probe failed (ABI v{kernelAbi.Value}){suffix}");
        }

        return new LandlockAvailability(
            true,
            kernelAbi.Value,
            helperPath,
            $"Linux Landlock ABI v{kernelAbi.Value} enforced");
    }

    /// <summary>在 Linux 上经原始系统调用探测内核支持的最高 Landlock ABI 版本。</summary>
    /// <param name="errorCode">探测失败时的底层 errno；成功或非 Linux 时为 0。</param>
    /// <returns>内核 Landlock ABI 版本；不支持或未启用时返回 <see langword="null"/>。</returns>
    public static int? DetectKernelAbi(out int errorCode)
    {
        errorCode = 0;
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            return null;
        }

        try
        {
            var result = NativeSyscall(SyscallCreateRuleset, IntPtr.Zero, UIntPtr.Zero, CreateRulesetVersionFlag);
            if (result < 0)
            {
                errorCode = Marshal.GetLastPInvokeError();
                return null;
            }

            return (int)result;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>解析随程序集分发的 <c>longe-landlock-run</c> 辅助程序路径。</summary>
    public static string ResolveHelperPath()
    {
        var baseDir = Path.GetDirectoryName(typeof(LandlockProfile).Assembly.Location);
        if (string.IsNullOrEmpty(baseDir))
        {
            baseDir = AppContext.BaseDirectory;
        }

        return Path.Combine(baseDir, "longe-landlock-run");
    }

    /// <summary>对当前宿主做一次完整的 Landlock ABI 与 <c>--probe</c> 真实建规自检。</summary>
    /// <param name="helperOverride">可选的测试辅助程序路径覆盖。</param>
    public static LandlockAvailability ProbeHost(string? helperOverride = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            return EvaluateAvailability(isLinux: false, kernelAbi: null, helperExists: false, probeSucceeded: false);
        }

        var abi = DetectKernelAbi(out var errno);
        var helper = helperOverride ?? ResolveHelperPath();
        if (abi is null)
        {
            return EvaluateAvailability(
                isLinux: true,
                kernelAbi: null,
                helperExists: File.Exists(helper),
                probeSucceeded: false,
                helperPath: helper,
                detail: $"errno={errno}");
        }

        if (abi.Value < MinimumAbi || !File.Exists(helper))
        {
            return EvaluateAvailability(
                isLinux: true,
                kernelAbi: abi,
                helperExists: File.Exists(helper),
                probeSucceeded: false,
                helperPath: helper);
        }

        var (probeOk, probeError) = RunHelperProbe(helper);
        return EvaluateAvailability(
            isLinux: true,
            kernelAbi: abi,
            helperExists: true,
            probeSucceeded: probeOk,
            helperPath: helper,
            detail: probeError);
    }

    /// <summary>异步执行完整的宿主 Landlock ABI 与 <c>--probe</c> 自检。</summary>
    /// <param name="helperOverride">可选的辅助程序路径覆盖。</param>
    /// <param name="cancellation">协作取消令牌。</param>
    public static async ValueTask<LandlockAvailability> ProbeHostAsync(
        string? helperOverride = null,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux())
        {
            return EvaluateAvailability(isLinux: false, kernelAbi: null, helperExists: false, probeSucceeded: false);
        }

        var abi = DetectKernelAbi(out var errno);
        var helper = helperOverride ?? ResolveHelperPath();
        if (abi is null)
        {
            return EvaluateAvailability(
                isLinux: true,
                kernelAbi: null,
                helperExists: File.Exists(helper),
                probeSucceeded: false,
                helperPath: helper,
                detail: $"errno={errno}");
        }

        if (abi.Value < MinimumAbi || !File.Exists(helper))
        {
            return EvaluateAvailability(
                isLinux: true,
                kernelAbi: abi,
                helperExists: File.Exists(helper),
                probeSucceeded: false,
                helperPath: helper);
        }

        try
        {
            var start = new ProcessStartInfo
            {
                FileName = helper,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("--probe");
            using var process = Process.Start(start);
            if (process is null)
            {
                return EvaluateAvailability(true, abi, true, false, helper, "failed to start helper");
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            linked.CancelAfter(TimeSpan.FromSeconds(5));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(linked.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(linked.Token);
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            _ = await stdoutTask.ConfigureAwait(false);
            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
            return EvaluateAvailability(
                isLinux: true,
                kernelAbi: abi,
                helperExists: true,
                probeSucceeded: process.ExitCode == 0,
                helperPath: helper,
                detail: process.ExitCode == 0 ? null : stderr);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return EvaluateAvailability(true, abi, true, false, helper, ex.Message);
        }
    }

    /// <summary>
    /// 为普通受限策略（<c>read-only</c> 或 <c>workspace-write</c>）构造传给 <c>longe-landlock-run</c>
    /// 的授权参数（不含末尾 <c>--</c> 与被包装命令）。只读根按显式系统工具链目录 + 工作区白名单授予（绝不放通 <c>--ro /</c>），
    /// 可写根与 <see cref="SeatbeltProfile.Build"/> 及 <see cref="SandboxedFileSystem"/> 共用 <see cref="SandboxWritableRoots"/>，
    /// 并在默认禁网时追加 <c>--deny-net</c>（ABI ≥ 4 内核层阻断 TCP bind/connect）。
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        SandboxPolicy policy,
        string workspaceRoot,
        IReadOnlyList<string>? additionalWritableRoots = null,
        bool denyNetwork = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(workspaceRoot);
        if (policy is not (SandboxPolicy.ReadOnly or SandboxPolicy.WorkspaceWrite))
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                $"policy {policy} does not use a Landlock confinement profile");
        }

        var args = new List<string>(48);
        if (denyNetwork)
        {
            args.Add("--deny-net");
        }

        var seenReadRoots = new HashSet<string>(StringComparer.Ordinal);
        void AddReadRootIfDirectoryExists(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
            {
                return;
            }

            var canonical = LocalRealPath.Canonicalize(candidate);
            if (canonical != "/" && seenReadRoots.Add(canonical))
            {
                args.Add("--ro");
                args.Add(canonical);
            }
        }

        foreach (var sysRoot in SystemReadRoots)
        {
            AddReadRootIfDirectoryExists(sysRoot);
        }

        AddReadRootIfDirectoryExists(AppContext.BaseDirectory);
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot)
        {
            AddReadRootIfDirectoryExists(dotnetRoot);
        }

        var canonicalWorkspace = SandboxState.CanonicalizeRoot(workspaceRoot);
        if (seenReadRoots.Add(canonicalWorkspace))
        {
            args.Add("--ro");
            args.Add(canonicalWorkspace);
        }

        foreach (var device in SafeReadDevices)
        {
            if (File.Exists(device))
            {
                args.Add("--ro");
                args.Add(device);
            }
        }

        if (File.Exists("/dev/null"))
        {
            args.Add("--rw");
            args.Add("/dev/null");
        }

        var requiredRoots = SandboxWritableRoots.WorkspaceRoots(
            policy,
            workspaceRoot,
            additionalWritableRoots ?? []);
        var allRoots = SandboxWritableRoots.For(
            policy,
            workspaceRoot,
            additionalWritableRoots ?? []);
        var requiredSet = new HashSet<string>(requiredRoots, StringComparer.Ordinal);
        foreach (var root in allRoots)
        {
            // workspaceRoot 与显式额外目录必须存在（缺席由启动器再做内核级 fail-closed）；
            // 可选平台临时目录若因自定义 TMPDIR 尚未建出目录则跳过，不误炸合法命令。
            if (!requiredSet.Contains(root) && !Directory.Exists(root))
            {
                continue;
            }

            args.Add("--rw");
            args.Add(root);
        }

        return args;
    }

    /// <summary>
    /// 为控制器收窄域（<see cref="SessionSandboxScope"/>）构造 <c>longe-landlock-run</c> 授权参数：
    /// 仅授予显式声明的可读根与有效可写根（加 <c>/dev/null</c> 与随机源设备），并默认启用 <c>--deny-net</c>。
    /// </summary>
    public static IReadOnlyList<string> BuildScopedArguments(
        IReadOnlyList<string> readRoots,
        IReadOnlyList<string> writeRoots,
        bool denyNetwork = true)
    {
        ArgumentNullException.ThrowIfNull(readRoots);
        ArgumentNullException.ThrowIfNull(writeRoots);
        if (readRoots.Count == 0)
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                "scoped Landlock profile requires at least one readable root");
        }

        var args = new List<string>(readRoots.Count * 2 + writeRoots.Count * 2 + 10);
        if (denyNetwork)
        {
            args.Add("--deny-net");
        }

        foreach (var root in readRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                throw new SandboxException(
                    SandboxErrorCodes.BadWorkspace,
                    $"scoped Landlock read root must be absolute: '{root}'");
            }

            args.Add("--ro");
            args.Add(LocalRealPath.Canonicalize(root));
        }

        foreach (var device in SafeReadDevices)
        {
            if (File.Exists(device))
            {
                args.Add("--ro");
                args.Add(device);
            }
        }

        if (File.Exists("/dev/null"))
        {
            args.Add("--rw");
            args.Add("/dev/null");
        }

        foreach (var root in writeRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                throw new SandboxException(
                    SandboxErrorCodes.BadWorkspace,
                    $"scoped Landlock write root must be absolute: '{root}'");
            }

            args.Add("--rw");
            args.Add(LocalRealPath.Canonicalize(root));
        }

        return args;
    }

    private static (bool Succeeded, string? Detail) RunHelperProbe(string helper)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = helper,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("--probe");
            using var process = Process.Start(start);
            if (process is null)
            {
                return (false, "failed to start helper");
            }

            var stderr = process.StandardError.ReadToEnd();
            _ = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (false, "helper --probe timed out");
            }

            return process.ExitCode == 0
                ? (true, null)
                : (false, stderr.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial nint NativeSyscall(nint number, IntPtr attr, UIntPtr size, uint flags);
}
