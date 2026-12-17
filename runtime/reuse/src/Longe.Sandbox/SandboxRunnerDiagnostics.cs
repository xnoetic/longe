using System.ComponentModel;

namespace Longe.Sandbox;

/// <summary>
/// Evidence that identifies a sandbox runner failing before it executes the
/// wrapped command（dsh <c>RunnerFailureRule</c>）。消费方先应用
/// <see cref="AllowedExitCodes"/>（存在时），再按大小写不敏感的整行相等
/// 排除 <see cref="InformationalLines"/>，最后在剩余 stderr 行内做
/// <see cref="FatalSignatures"/> 的大小写不敏感子串匹配。
/// 退出码本身永远不能证明 runner 失败。
/// </summary>
public sealed record RunnerFailureRule
{
    /// <summary>
    /// Nonzero process exit codes on which this rule may match;
    /// <see langword="null"/> permits any nonzero exit.
    /// </summary>
    public IReadOnlyList<int>? AllowedExitCodes { get; init; }

    /// <summary>Non-empty substrings identifying a fatal runner diagnostic on one stderr line.</summary>
    public required IReadOnlyList<string> FatalSignatures { get; init; }

    /// <summary>Benign stderr lines excluded by exact full-line equality before fatal matching.</summary>
    public IReadOnlyList<string>? InformationalLines { get; init; }
}

/// <summary>
/// Runner 失败与文件效果拒绝的分类辅助（dsh <c>diagnostics.ts</c> 移植）：
/// <c>classifyRunnerFailure</c>、<c>isRunnerSpawnFailure</c>、<c>matchesSignature</c>。
/// </summary>
public static class SandboxRunnerDiagnostics
{
    /// <summary>
    /// 可识别为可执行文件解析或权限失败的 spawn 错误码。Unix 上
    /// <see cref="Win32Exception.NativeErrorCode"/> 是 errno（ENOENT=2、EACCES=13）；
    /// Windows 上是 Win32 错误（ERROR_FILE_NOT_FOUND=2、ERROR_ACCESS_DENIED=5）。
    /// </summary>
    private static readonly HashSet<int> ExecutableSpawnCodes = [2, 5, 13];

    /// <summary>
    /// Classify one settled process against the selected backend's structured
    /// runner-failure rules. Each rule requires a nonzero exit, its optional
    /// exit-code gate, and a fatal signature on one stderr line after exact
    /// informational lines are excluded.
    /// </summary>
    /// <param name="exitCode">Process exit code; <see langword="null"/> means signal termination.</param>
    /// <param name="stderr">Collected stderr text, left unchanged.</param>
    /// <param name="rules">Structured runner-failure rules from the prepared launch.</param>
    /// <returns>The first matching fatal stderr line, or <see langword="null"/> when evidence is insufficient.</returns>
    public static string? ClassifyRunnerFailure(
        int? exitCode,
        string stderr,
        IReadOnlyList<RunnerFailureRule> rules)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        ArgumentNullException.ThrowIfNull(rules);
        if (exitCode is null or 0)
        {
            return null;
        }

        foreach (var rule in rules)
        {
            if (rule.AllowedExitCodes is { } allowed && !allowed.Contains(exitCode.Value))
            {
                continue;
            }

            var informationalLines = new HashSet<string>(
                (rule.InformationalLines ?? []).Select(static line => line.ToLowerInvariant()),
                StringComparer.Ordinal);
            // 空或纯空白子串不构成有意义的 runner 证据：忽略它，同时保留
            // 同规则内其余有效签名。
            var fatalSignatures = rule.FatalSignatures
                .Where(signature => signature.Trim().Length > 0)
                .Select(signature => signature.ToLowerInvariant())
                .ToArray();
            foreach (var rawLine in stderr.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                var lowered = line.ToLowerInvariant();
                if (informationalLines.Contains(lowered))
                {
                    continue;
                }

                if (fatalSignatures.Any(lowered.Contains))
                {
                    return line;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Match a non-zero exit against case-insensitive stderr signatures.
    /// </summary>
    /// <param name="exitCode">Process exit code; <see langword="null"/> means signal termination.</param>
    /// <param name="stderr">Collected stderr text.</param>
    /// <param name="signatures">Substrings identifying the selected backend's dialect.</param>
    /// <returns>Whether this is a non-zero exit whose stderr matches a signature.</returns>
    public static bool MatchesSignature(int? exitCode, string stderr, IReadOnlyList<string> signatures)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        ArgumentNullException.ThrowIfNull(signatures);
        if (exitCode is null or 0)
        {
            return false;
        }

        var lowered = stderr.ToLowerInvariant();
        return signatures.Any(signature => lowered.Contains(signature.ToLowerInvariant()));
    }

    /// <summary>
    /// Attribute only executable-resolution/permission spawn failures to the
    /// runner after independently ruling out the caller-owned cwd（对应 dsh
    /// <c>isRunnerSpawnFailure</c>：Node <c>ENOENT</c>/<c>EACCES</c> spawn code
    /// + path/syscall 归属 + workdir 可用性）。.NET 的 spawn 失败没有结构化
    /// path/syscall 字段——归属判定为错误链中存在可执行文件类
    /// <see cref="Win32Exception"/> 且异常文本点名 runner 程序本身。
    /// workdir 在分类时而非 spawn 原子点检查；并发路径替换可能改变归因，
    /// 但不可能放行未加圈的执行。
    /// </summary>
    /// <param name="error">The original spawn rejection.</param>
    /// <param name="runnerProgram">Provider argv[0], the executable that establishes confinement.</param>
    /// <param name="workdir">The caller-owned spawn cwd, checked independently for usability.</param>
    /// <returns>Whether the rejection has executable-specific runner evidence.</returns>
    public static bool IsRunnerSpawnFailure(Exception? error, string? runnerProgram, string workdir)
    {
        if (runnerProgram is null || !IsUsableWorkdir(workdir))
        {
            return false;
        }

        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is not Win32Exception win32 || !ExecutableSpawnCodes.Contains(win32.NativeErrorCode))
            {
                continue;
            }

            return error!.Message.Contains(runnerProgram, StringComparison.Ordinal);
        }

        return false;
    }

    /// <summary>Whether the caller-owned spawn cwd can be entered.</summary>
    private static bool IsUsableWorkdir(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return false;
            }

            if (!OperatingSystem.IsWindows())
            {
                // POSIX 的 X_OK 近似：目录必须对至少一类主体可搜索。
                const UnixFileMode execute =
                    UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                if ((File.GetUnixFileMode(path) & execute) == 0)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
