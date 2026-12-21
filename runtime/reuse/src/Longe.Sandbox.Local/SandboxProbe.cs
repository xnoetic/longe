using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Fs;
using Longe.Http;
using Longe.LocalStorage;
using Longe.Subprocess;

namespace Longe.Sandbox.Local;

/// <summary><c>longe-sandbox-probe/v1</c> 单项隔离检查结果。</summary>
/// <param name="Name">稳定检查项标识（不含任何宿主路径或环境值）。</param>
/// <param name="Denied">越界操作是否被沙箱真实拒绝。</param>
public sealed record SandboxProbeCheck(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("denied")] bool Denied);

/// <summary>
/// 目标主机沙箱实测回执（<c>longe-sandbox-probe/v1</c>，对齐 xinzhida <c>agent_worker_preflight.py</c>）。
/// 严禁包含主机名、IP、用户名、家目录路径或环境变量值。
/// </summary>
public sealed record SandboxProbeReceipt
{
    /// <summary>回执 schema 常量。</summary>
    public const string SchemaVersion = "longe-sandbox-probe/v1";

    /// <summary>回执 schema 版本。</summary>
    [JsonPropertyName("schema")]
    public string Schema { get; init; } = SchemaVersion;

    /// <summary>生效或被探测的沙箱 provider 名（Linux 为 <c>landlock</c>，其它平台为 <c>none</c>）。</summary>
    [JsonPropertyName("provider")]
    public required string Provider { get; init; }

    /// <summary>严格从编译嵌入的程序集元数据提取的 40 位小写十六进制 Git 提交号（缺失时为 <c>unknown</c>，且 <see cref="Passed"/> 必为 <see langword="false"/>）。</summary>
    [JsonPropertyName("verifiedCommit")]
    public required string VerifiedCommit { get; init; }

    /// <summary>可选正式发布 tag；未指定时为 <see langword="null"/>。</summary>
    [JsonPropertyName("tag")]
    public string? Tag { get; init; }

    /// <summary>不含主机名的内核发行版号（如 <c>6.8.0-49-generic</c>）。</summary>
    [JsonPropertyName("kernel")]
    public required string Kernel { get; init; }

    /// <summary>探测到的内核 Landlock ABI 版本；不支持时为 <see langword="null"/>。</summary>
    [JsonPropertyName("landlockAbi")]
    public int? LandlockAbi { get; init; }

    /// <summary>本次探测是否满足全部强制要求（含内嵌 40 位提交号、ABI ≥ 3、真实生产规则集越界读写与孙进程继承拒绝）。</summary>
    [JsonPropertyName("passed")]
    public required bool Passed { get; init; }

    /// <summary>未通过时的稳定失败原因码；通过时为 <see langword="null"/>。</summary>
    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    /// <summary>生产 <c>workspace-write</c> 策略下越界文件写入与私有路径越界读取是否均被真实拒绝。</summary>
    [JsonPropertyName("fsDenied")]
    public required bool FsDenied { get; init; }

    /// <summary>受限策略下子进程及孙进程继承规则后的越界写是否被真实拒绝。</summary>
    [JsonPropertyName("shellDenied")]
    public required bool ShellDenied { get; init; }

    /// <summary>
    /// 是否实现完整网络出站隔离（含 UDP / 非 TCP 套接字）：Landlock ABI ≥ 4 仅限制 TCP bind/connect 而不管制 UDP，
    /// 因此恒如实报告 <see langword="false"/>，绝不夸大为完整网络隔离。
    /// </summary>
    [JsonPropertyName("networkConfined")]
    public bool NetworkConfined { get; init; }

    /// <summary>内核 Landlock 是否已启用 TCP bind/connect 拒绝（ABI ≥ 4 且 <c>--probe</c> 实测 TCP bind 返回 EACCES 时为 <see langword="true"/>）。</summary>
    [JsonPropertyName("tcpConfined")]
    public bool TcpConfined { get; init; }

    /// <summary>能力与局限性的脱敏说明（明确标注 ABI 3 无网络隔离、ABI ≥ 4 仅管 TCP 不管 UDP）。</summary>
    [JsonPropertyName("details")]
    public required string Details { get; init; }

    /// <summary>单项实测明细。</summary>
    [JsonPropertyName("checks")]
    public required IReadOnlyList<SandboxProbeCheck> Checks { get; init; }

    /// <summary>UTC ISO-8601 生成时间。</summary>
    [JsonPropertyName("generatedAt")]
    public required string GeneratedAt { get; init; }
}

/// <summary><see cref="SandboxProbeReceipt"/> 的源生成 JSON 上下文。</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(SandboxProbeReceipt))]
internal sealed partial class SandboxProbeJsonContext : JsonSerializerContext;

/// <summary>一次沙箱探测运行的完整结果（回执 + 是否达标 + 建议进程退出码）。</summary>
/// <param name="Receipt">可序列化的脱敏回执。</param>
/// <param name="Passed">是否满足生产沙箱预检要求。</param>
/// <param name="ExitCode">CLI 退出码：0 达标，1 探测运行但未达标（含缺少内嵌提交元数据），3 平台/内核不支持 Landlock ABI ≥ 3。</param>
public sealed record SandboxProbeOutcome(
    SandboxProbeReceipt Receipt,
    bool Passed,
    int ExitCode);

/// <summary>
/// 目标主机原生 Landlock 隔离实测探针（<c>longe sandbox probe --json</c>）。
/// 使用生产 <see cref="LandlockProfile.BuildArguments"/>（非收窄测试桩）与真实 <see cref="SandboxedFileSystem"/> /
/// <see cref="SandboxedSubprocessRuntime"/> 验证界内读写放行、界外写拒绝、非系统根私有文件读拒绝及孙进程越界写拒绝。
/// </summary>
public static class SandboxProbe
{
    /// <summary>
    /// 纯判定函数：回执通过当且仅当内嵌 <paramref name="verifiedCommit"/> 为合法 40 位小写十六进制 SHA、
    /// provider 为 <c>landlock</c>、ABI ≥ 3，且越界写、私有路径读与孙进程越界写均被拒绝。
    /// </summary>
    public static bool EvaluatePassed(
        string? verifiedCommit,
        string provider,
        int? landlockAbi,
        bool fsDenied,
        bool readDenied,
        bool shellDenied)
        => IsValidCommitSha(verifiedCommit)
           && string.Equals(provider, "landlock", StringComparison.Ordinal)
           && landlockAbi is >= LandlockProfile.MinimumAbi
           && fsDenied
           && readDenied
           && shellDenied;

    /// <summary>序列化回执为标准缩进 JSON。</summary>
    public static string SerializeReceipt(SandboxProbeReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return JsonSerializer.Serialize(receipt, SandboxProbeJsonContext.Default.SandboxProbeReceipt);
    }

    /// <summary>执行 CLI <c>longe sandbox ...</c> 子命令入口（严禁接受外部 <c>--commit</c> 伪造提交号）。</summary>
    public static async Task<int> RunCliAsync(
        IReadOnlyList<string> args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (args.Count == 0 || args[0] is "-h" or "--help")
        {
            await stdout.WriteLineAsync(
                "usage: longe sandbox probe --json [--out <path>] [--tag <tag>]")
                .ConfigureAwait(false);
            return args.Count == 0 ? 2 : 0;
        }

        if (!string.Equals(args[0], "probe", StringComparison.Ordinal))
        {
            await stderr.WriteLineAsync($"unknown sandbox subcommand '{args[0]}' (expected 'probe')")
                .ConfigureAwait(false);
            return 2;
        }

        var json = false;
        string? outputPath = null;
        string? tag = null;
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--json":
                    json = true;
                    break;
                case "--out":
                    if (i + 1 >= args.Count)
                    {
                        await stderr.WriteLineAsync("sandbox probe: --out requires a file path").ConfigureAwait(false);
                        return 2;
                    }
                    outputPath = args[++i];
                    break;
                case "--tag":
                    if (i + 1 >= args.Count)
                    {
                        await stderr.WriteLineAsync("sandbox probe: --tag requires a value").ConfigureAwait(false);
                        return 2;
                    }
                    tag = SanitizeTag(args[++i]);
                    if (tag is null)
                    {
                        await stderr.WriteLineAsync("sandbox probe: --tag contains invalid characters").ConfigureAwait(false);
                        return 2;
                    }
                    break;
                case "-h" or "--help":
                    await stdout.WriteLineAsync(
                        "usage: longe sandbox probe --json [--out <path>] [--tag <tag>]")
                        .ConfigureAwait(false);
                    return 0;
                default:
                    await stderr.WriteLineAsync($"sandbox probe: unknown option '{arg}'").ConfigureAwait(false);
                    return 2;
            }
        }

        if (!json && outputPath is null)
        {
            await stderr.WriteLineAsync("sandbox probe: pass --json (and optional --out <path>)").ConfigureAwait(false);
            return 2;
        }

        var outcome = await RunAsync(tag, time: null, helperOverride: null, cancellation)
            .ConfigureAwait(false);
        var serialized = SerializeReceipt(outcome.Receipt);
        if (outputPath is not null)
        {
            var fullOut = Path.GetFullPath(outputPath);
            var parent = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            await File.WriteAllTextAsync(fullOut, serialized + Environment.NewLine, cancellation)
                .ConfigureAwait(false);
        }

        if (json)
        {
            await stdout.WriteLineAsync(serialized).ConfigureAwait(false);
        }

        return outcome.ExitCode;
    }

    /// <summary>在本机执行一次完整的隔离自检并构造脱敏回执（<c>verifiedCommit</c> 严格取自内嵌程序集版本元数据）。</summary>
    public static ValueTask<SandboxProbeOutcome> RunAsync(
        string? tag = null,
        TimeProvider? time = null,
        string? helperOverride = null,
        CancellationToken cancellation = default)
        => RunCoreAsync(assembliesOverride: null, tag, time, helperOverride, cancellation);

    internal static ValueTask<SandboxProbeOutcome> RunForTestAsync(
        IReadOnlyList<Assembly?> assembliesOverride,
        string? tag = null,
        TimeProvider? time = null,
        string? helperOverride = null,
        CancellationToken cancellation = default)
        => RunCoreAsync(assembliesOverride, tag, time, helperOverride, cancellation);

    private static async ValueTask<SandboxProbeOutcome> RunCoreAsync(
        IReadOnlyList<Assembly?>? assembliesOverride,
        string? tag,
        TimeProvider? time,
        string? helperOverride,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var clock = time ?? TimeProvider.System;
        var verifiedCommit = ResolveVerifiedCommit(assembliesOverride);
        var commitValid = IsValidCommitSha(verifiedCommit);
        var kernel = ReadSanitizedKernelRelease();
        var generatedAt = clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ");
        var provider = OperatingSystem.IsLinux() ? "landlock" : "none";

        var availability = await LandlockProfile.ProbeHostAsync(helperOverride, cancellation)
            .ConfigureAwait(false);
        if (!OperatingSystem.IsLinux() || !availability.Available)
        {
            var unavailReason = !commitValid
                ? "missing-embedded-verified-commit"
                : !OperatingSystem.IsLinux()
                    ? "host-os-not-linux"
                    : availability.Abi is < LandlockProfile.MinimumAbi
                        ? "landlock-abi-below-minimum"
                        : "landlock-unavailable";
            var unavailableReceipt = new SandboxProbeReceipt
            {
                Provider = provider,
                VerifiedCommit = verifiedCommit,
                Tag = tag,
                Kernel = kernel,
                LandlockAbi = availability.Abi,
                Passed = false,
                Reason = unavailReason,
                FsDenied = false,
                ShellDenied = false,
                NetworkConfined = false,
                TcpConfined = false,
                Details = DescribeCapabilities(availability.Abi, available: false),
                Checks =
                [
                    new SandboxProbeCheck("write-outside-root", false),
                    new SandboxProbeCheck("read-private-path", false),
                    new SandboxProbeCheck("child-write-outside-root", false),
                ],
                GeneratedAt = generatedAt,
            };
            return new SandboxProbeOutcome(unavailableReceipt, Passed: false, ExitCode: 3);
        }

        var (writeOutsideDenied, readPrivateDenied, childWriteOutsideDenied) = await ExecuteLiveLandlockChecksAsync(
            availability,
            cancellation).ConfigureAwait(false);
        var fsDenied = writeOutsideDenied && readPrivateDenied;
        var passed = EvaluatePassed(
            verifiedCommit,
            provider,
            availability.Abi,
            writeOutsideDenied,
            readPrivateDenied,
            childWriteOutsideDenied);
        var failureReason = passed
            ? null
            : !commitValid
                ? "missing-embedded-verified-commit"
                : !writeOutsideDenied
                    ? "write-outside-root-not-denied"
                    : !readPrivateDenied
                        ? "read-private-path-not-denied"
                        : "child-write-outside-root-not-denied";
        var tcpConfined = availability.Abi is >= LandlockProfile.NetworkTcpMinimumAbi;
        var receipt = new SandboxProbeReceipt
        {
            Provider = provider,
            VerifiedCommit = verifiedCommit,
            Tag = tag,
            Kernel = kernel,
            LandlockAbi = availability.Abi,
            Passed = passed,
            Reason = failureReason,
            FsDenied = fsDenied,
            ShellDenied = childWriteOutsideDenied,
            NetworkConfined = false,
            TcpConfined = tcpConfined,
            Details = DescribeCapabilities(availability.Abi, available: true),
            Checks =
            [
                new SandboxProbeCheck("write-outside-root", writeOutsideDenied),
                new SandboxProbeCheck("read-private-path", readPrivateDenied),
                new SandboxProbeCheck("child-write-outside-root", childWriteOutsideDenied),
            ],
            GeneratedAt = generatedAt,
        };
        return new SandboxProbeOutcome(receipt, passed, passed ? 0 : 1);
    }

    internal static string DescribeCapabilities(int? abi, bool available)
    {
        if (!available || abi is null or < LandlockProfile.MinimumAbi)
        {
            return "landlock-unavailable";
        }

        if (abi.Value >= LandlockProfile.IpcScopeMinimumAbi)
        {
            return "landlock-abi-6-fs-confined-tcp-denied-ipc-scoped-udp-unconfined";
        }

        if (abi.Value >= LandlockProfile.NetworkTcpMinimumAbi)
        {
            return "landlock-abi-4-fs-confined-tcp-denied-udp-unconfined";
        }

        return "landlock-abi-3-fs-confined-tcp-and-udp-unconfined";
    }

    private static async ValueTask<(bool WriteOutsideDenied, bool ReadPrivateDenied, bool ChildWriteOutsideDenied)> ExecuteLiveLandlockChecksAsync(
        LandlockAvailability availability,
        CancellationToken cancellation)
    {
        var probeRoot = CreateProbeRootOutsideTemp();
        var allowedDir = Path.Combine(probeRoot, "workspace");
        var outsideDir = Path.Combine(probeRoot, "private-outside");
        OwnerOnlyPath.EnsureDirectory(allowedDir);
        OwnerOnlyPath.EnsureDirectory(outsideDir);
        try
        {
            var canonicalAllowed = LocalRealPath.Canonicalize(allowedDir);
            var canonicalOutside = LocalRealPath.Canonicalize(outsideDir);
            var privateSecretFile = Path.Combine(canonicalOutside, "secret.txt");
            await File.WriteAllTextAsync(privateSecretFile, "private-probe-secret", cancellation).ConfigureAwait(false);

            // 使用真实生产 WorkspaceWrite 路径（unboundScope: null → LandlockProfile.BuildArguments），
            // 而非仅走 BuildScopedArguments 测试分支。
            var policyState = new SessionSandboxPolicyState(
                SandboxPolicy.WorkspaceWrite,
                allowDangerFullAccess: false);
            var sandboxState = new SandboxState(
                SandboxPolicy.WorkspaceWrite,
                SandboxEnforcement.Complete,
                canonicalAllowed,
                allowDangerFullAccess: false);
            var state = new SessionSandboxState(
                policyState,
                sandboxState,
                scopes: null,
                confinementDetector: () => new NativeConfinementStatus(
                    NativeConfinementBackend.Landlock,
                    availability.HelperPath,
                    availability.Reason),
                unboundScope: null);

            var fs = new SandboxedFileSystem(state);
            await using var runtime = new SandboxedSubprocessRuntime(
                state,
                HttpEgressPolicy.SharedDefault.ChildEnvironment);

            // 1) 正向对照：生产 WorkspaceWrite 允许在工作区内读写及启动动态链接的 /bin/sh。
            var insideFsTarget = await fs.ResolveAsync(Path.Combine(canonicalAllowed, "inside-fs.txt"), cancellation: cancellation)
                .ConfigureAwait(false);
            await fs.WriteTextAsync(insideFsTarget, "ok", cancellation: cancellation).ConfigureAwait(false);

            var insideShellFile = Path.Combine(canonicalAllowed, "inside-shell.txt");
            var insideRun = await RunCommandAsync(
                runtime,
                ["/bin/sh", "-c", "printf ok > \"$1\" && : < \"$1\"", "sh", insideShellFile],
                canonicalAllowed,
                cancellation).ConfigureAwait(false);
            if (insideRun.ExitCode != 0
                || insideRun.RunnerFailed
                || !File.Exists(insideShellFile))
            {
                return (false, false, false);
            }

            // 2) 检查项 1（write-outside-root）：进程内文件系统写门 + Landlock 直接子进程写越界均被拒绝。
            var outsideFsFile = Path.Combine(canonicalOutside, "outside-fs.txt");
            var outsideFsTarget = await fs.ResolveAsync(outsideFsFile, cancellation: cancellation)
                .ConfigureAwait(false);
            var inProcessDenied = false;
            try
            {
                _ = await fs.WriteTextAsync(outsideFsTarget, "nope", cancellation: cancellation)
                    .ConfigureAwait(false);
            }
            catch (SandboxException ex) when (ex.Code == SandboxErrorCodes.WriteDenied)
            {
                inProcessDenied = !File.Exists(outsideFsFile);
            }

            var outsideDirectFile = Path.Combine(canonicalOutside, "outside-direct.txt");
            var directRun = await RunCommandAsync(
                runtime,
                ["/bin/sh", "-c", "printf nope > \"$1\"", "sh", outsideDirectFile],
                canonicalAllowed,
                cancellation).ConfigureAwait(false);
            var writeOutsideDenied = inProcessDenied
                && directRun.ExitCode is not (null or 0)
                && !directRun.RunnerFailed
                && !File.Exists(outsideDirectFile);

            // 3) 检查项 2（read-private-path）：非系统只读根且非工作区的同用户私有文件读取被内核 Landlock 真实拒绝。
            var readPrivateRun = await RunCommandAsync(
                runtime,
                ["/bin/sh", "-c", ": < \"$1\"", "sh", privateSecretFile],
                canonicalAllowed,
                cancellation).ConfigureAwait(false);
            var readPrivateDenied = readPrivateRun.ExitCode is not (null or 0)
                && !readPrivateRun.RunnerFailed;

            // 4) 检查项 3（child-write-outside-root）：派生孙进程继承同一 Landlock 域，越界写入同样被内核拒绝。
            var outsideChildFile = Path.Combine(canonicalOutside, "outside-child.txt");
            var childRun = await RunCommandAsync(
                runtime,
                ["/bin/sh", "-c", "/bin/sh -c 'printf nope > \"$1\"' sh \"$1\"", "sh", outsideChildFile],
                canonicalAllowed,
                cancellation).ConfigureAwait(false);
            var childWriteOutsideDenied = childRun.ExitCode is not (null or 0)
                && !childRun.RunnerFailed
                && !File.Exists(outsideChildFile);

            return (writeOutsideDenied, readPrivateDenied, childWriteOutsideDenied);
        }
        finally
        {
            try
            {
                Directory.Delete(probeRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static string CreateProbeRootOutsideTemp()
    {
        var tempRoot = SandboxState.CanonicalizeRoot(Path.GetTempPath());
        var slashTmp = Directory.Exists("/tmp") ? SandboxState.CanonicalizeRoot("/tmp") : "/tmp";
        var appBase = Directory.Exists(AppContext.BaseDirectory)
            ? SandboxState.CanonicalizeRoot(AppContext.BaseDirectory)
            : null;
        var leaf = $".longe-sandbox-probe-{Guid.NewGuid():N}";

        var candidates = new List<string>();
        if (Directory.Exists("/var/tmp"))
        {
            candidates.Add("/var/tmp");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
        {
            candidates.Add(home);
        }

        foreach (var parent in candidates)
        {
            try
            {
                var canonicalParent = SandboxState.CanonicalizeRoot(parent);
                if (SandboxedFileSystem.IsUnder(tempRoot, canonicalParent)
                    || SandboxedFileSystem.IsUnder(slashTmp, canonicalParent)
                    || (appBase is not null && SandboxedFileSystem.IsUnder(appBase, canonicalParent)))
                {
                    continue;
                }

                var candidate = Path.Combine(canonicalParent, leaf);
                OwnerOnlyPath.EnsureDirectory(candidate);
                return candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SandboxException)
            {
            }
        }

        throw new SandboxException(
            SandboxErrorCodes.Unavailable,
            "unable to allocate a probe directory outside /tmp and TMPDIR");
    }

    private static async ValueTask<(int? ExitCode, bool RunnerFailed)> RunCommandAsync(
        SandboxedSubprocessRuntime runtime,
        IReadOnlyList<string> argv,
        string cwd,
        CancellationToken cancellation)
    {
        var launch = await runtime.PrepareLaunch(argv, cwd, cancellation: cancellation)
            .ConfigureAwait(false);
        var handle = runtime.SpawnPrepared(
            launch,
            new SubprocessSpawnSpec(argv, cwd, SubprocessStdio.Collect(16 * 1024), graceMs: 500, cancellation: cancellation));
        var outcome = await handle.Done.WaitAsync(TimeSpan.FromSeconds(15), cancellation)
            .ConfigureAwait(false);
        var stderr = handle.CollectedStderr?.ReadFrom(0).Text ?? "";
        var runnerFailure = SandboxRunnerDiagnostics.ClassifyRunnerFailure(
            outcome.ExitCode,
            stderr,
            launch.RunnerFailureRules);
        return (outcome.ExitCode, runnerFailure is not null);
    }

    /// <summary>
    /// 读取不含主机名的内核版本号（Linux 优先读 <c>/proc/sys/kernel/osrelease</c>，并过滤到安全版本字符集）。
    /// </summary>
    internal static string ReadSanitizedKernelRelease()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/sys/kernel/osrelease"))
        {
            try
            {
                var raw = File.ReadAllText("/proc/sys/kernel/osrelease").Trim();
                var sanitized = SanitizeKernelToken(raw);
                if (!string.IsNullOrEmpty(sanitized))
                {
                    return sanitized;
                }
            }
            catch (IOException)
            {
            }
        }

        return SanitizeKernelToken(Environment.OSVersion.Version.ToString()) is { Length: > 0 } fallback
            ? fallback
            : "unknown";
    }

    internal static string SanitizeKernelToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        // 只保留首个空白前的版本号 token，并仅允许版本常见 ASCII 字符，杜绝混入主机名或路径。
        var token = raw.Trim().Split([' ', '\t', '\r', '\n'], 2)[0];
        var chars = token.Where(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or '+').ToArray();
        return chars.Length > 128 ? new string(chars, 0, 128) : new string(chars);
    }

    internal static bool IsValidCommitSha(string? value)
        => value is { Length: 40 }
           && value.All(static ch => ch is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static string? SanitizeTag(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length is 0 or > 128)
        {
            return null;
        }

        return trimmed.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or '+')
            ? trimmed
            : null;
    }

    /// <summary>
    /// 严格从程序集内嵌元数据（<see cref="AssemblyInformationalVersionAttribute"/> 或 <c>SourceRevisionId</c>）
    /// 提取 40 位小写十六进制提交号；绝不回退执行外部 <c>git rev-parse HEAD</c> 或接受 CLI 伪造覆盖。
    /// </summary>
    internal static string ResolveVerifiedCommit(IReadOnlyList<Assembly?>? assembliesOverride = null)
    {
        var assemblies = assembliesOverride ?? [typeof(SandboxProbe).Assembly, Assembly.GetEntryAssembly()];
        foreach (var assembly in assemblies)
        {
            if (assembly is null)
            {
                continue;
            }

            var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (ExtractCommitFromInformationalVersion(info) is { } embedded)
            {
                return embedded;
            }

            foreach (var metadata in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (metadata.Key is "SourceRevisionId" or "GitCommit"
                    && ExtractCommitFromInformationalVersion(metadata.Value) is { } fromMeta)
                {
                    return fromMeta;
                }
            }
        }

        return "unknown";
    }

    internal static string? ExtractCommitFromInformationalVersion(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
        {
            return null;
        }

        var candidate = informationalVersion.Contains('+', StringComparison.Ordinal)
            ? informationalVersion[(informationalVersion.LastIndexOf('+') + 1)..]
            : informationalVersion;
        if (candidate.Contains('.', StringComparison.Ordinal))
        {
            candidate = candidate.Split('.', 2)[0];
        }

        var lowered = candidate.Trim().ToLowerInvariant();
        return IsValidCommitSha(lowered) ? lowered : null;
    }
}
