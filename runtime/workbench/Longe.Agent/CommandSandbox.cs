using System.ComponentModel;
using System.Diagnostics;

namespace Longe.Agent;

internal sealed class CommandSandboxUnavailableException() : Win32Exception("无法限制命令的写入范围。");

/// <summary>
/// R-22 (#307), M18 D-115 (#428). The host probes the same supervisor shipped next to the
/// application. Every restricted launch installs both write restrictions and read-deny rules
/// protecting master keys, vault-v1/, owner.key, cli-admin.key, and CREDENTIALS_DIRECTORY.
/// </summary>
internal static class CommandSandbox
{
    internal static string Helper => Path.Combine(AppContext.BaseDirectory, "longe-command");
    private static readonly Lazy<string?> VerifiedTemp = new(() => Probe(Helper));
    private static readonly Lazy<bool> VerifiedReadDeny = new(() => ProbeReadDeny(Helper));
    private static readonly Lock ProtectedLock = new();
    private static readonly List<string> ExtraProtectedPaths = [];

    internal static bool Available => VerifiedTemp.Value != null;
    internal static bool ReadDenyAvailable => VerifiedReadDeny.Value;
    internal static string TemporaryDirectory => VerifiedTemp.Value ?? (OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp");

    internal static void RegisterProtectedPaths(params string[] paths)
    {
        lock (ProtectedLock)
        {
            foreach (var raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw)) continue;
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
                if (!ExtraProtectedPaths.Contains(full, StringComparer.Ordinal))
                    ExtraProtectedPaths.Add(full);
            }
        }
    }

    internal static void ClearExtraProtectedPathsForTest()
    {
        lock (ProtectedLock) ExtraProtectedPaths.Clear();
    }

    /// <summary>Collects all sensitive credential/vault paths that agent commands must be denied from reading.</summary>
    internal static string[] CollectProtectedDenyReadPaths()
    {
        var list = new List<string>(12);
        void AddUnique(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw)) return;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            if (full == "/" || list.Count >= 16) return;
            if (!list.Contains(full, StringComparer.Ordinal)) list.Add(full);
        }

        var profileHome = DeviceSecretFactory.DefaultProfileHome;
        if (!string.IsNullOrWhiteSpace(profileHome))
        {
            AddUnique(Path.Combine(profileHome, HeadlessEnvelopeSecretStore.VaultFolderName));
            AddUnique(Path.Combine(profileHome, "owner.key"));
            AddUnique(Path.Combine(profileHome, "cli-admin.key"));
            AddUnique(Path.Combine(profileHome, "host-identity-v1.json"));
            var headlessCfg = HeadlessEnvelopeSecretStore.TryReadConfig(profileHome);
            if (!string.IsNullOrWhiteSpace(headlessCfg?.MasterKeyPath))
                AddUnique(headlessCfg.MasterKeyPath);
        }

        var credDir = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(credDir))
            AddUnique(credDir);

        lock (ProtectedLock)
        {
            foreach (var extra in ExtraProtectedPaths)
                AddUnique(extra);
        }
        return [.. list];
    }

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

    internal static bool ProbeReadDeny(string helper)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return false;
        var probeFile = Path.Combine(Path.GetTempPath(), "longe-probe-deny-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(probeFile, "probe");
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(probeFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var info = new ProcessStartInfo(helper)
            {
                UseShellExecute = false, WorkingDirectory = "/",
                ArgumentList = { "--probe-read-deny", probeFile },
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.Environment.Clear();
            using var probe = Process.Start(info);
            if (probe == null) return false;
            if (!probe.WaitForExit(5000))
            {
                probe.Kill();
                return false;
            }
            if (probe.ExitCode != 0) return false;
            var reply = probe.StandardOutput.ReadLine();
            return string.Equals(reply, "read-deny-ok", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(probeFile)) File.Delete(probeFile); } catch { }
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
