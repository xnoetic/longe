using System.ComponentModel;
using System.Diagnostics;

namespace Longe.Agent;

internal sealed class CommandSandboxUnavailableException() : Win32Exception("无法限制命令的写入范围。");

/// <summary>R-22 (#307). The host probes the same supervisor shipped next to the
/// application. Every restricted launch must also install the actual policy.</summary>
internal static class CommandSandbox
{
    internal static string Helper => Path.Combine(AppContext.BaseDirectory, "longe-command");
    private static readonly Lazy<string?> VerifiedTemp = new(() => Probe(Helper));
    internal static bool Available => VerifiedTemp.Value != null;
    internal static string TemporaryDirectory => VerifiedTemp.Value ?? (OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp");

    internal static string? Probe(string helper)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return null;
        try
        {
            var info = new ProcessStartInfo(helper)
            {
                UseShellExecute = false, WorkingDirectory = "/", ArgumentList = { "--probe" },
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.Environment.Clear();
            using var probe = Process.Start(info);
            if (probe == null) return null;
            if (!probe.WaitForExit(5000))
            {
                probe.Kill();
                return null;
            }
            if (probe.ExitCode != 0) return null;
            var temp = probe.StandardOutput.ReadLine();
            return temp != null && Path.IsPathFullyQualified(temp) && temp != "/" && Directory.Exists(temp) ? temp : null;
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    // A command can print any error. This hint is for display only. Neither
    // Seatbelt nor Landlock returns a per-command authenticated denial record.
    internal static bool MayBeWriteDenied(int exitCode, string output) => exitCode != 0 &&
        (output.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase) ||
         output.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
         output.Contains("EACCES", StringComparison.Ordinal) || output.Contains("EPERM", StringComparison.Ordinal) ||
         output.Contains("不允许的操作", StringComparison.Ordinal) || output.Contains("权限不够", StringComparison.Ordinal));
}
