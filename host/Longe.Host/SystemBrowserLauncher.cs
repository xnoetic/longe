using System.Diagnostics;
using Longe.Core;

namespace Longe.Host;

/// <summary>R-83. Opens the OAuth authorization URL directly in the OS default browser from the Host
/// process, without loosening macOS <c>NavigationGate</c> or embedding third-party login pages inside Longe.</summary>
internal sealed class SystemBrowserLauncher(bool productionMode) : ISystemBrowserLauncher
{
    public async Task LaunchAsync(Uri authorizeUri, CancellationToken cancellationToken = default)
    {
        if (authorizeUri == null || !authorizeUri.IsAbsoluteUri)
            throw new HostError("ACCOUNT_LOGIN_FAILED", 400);

        var isHttps = string.Equals(authorizeUri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
        var isLoopbackHttp = string.Equals(authorizeUri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
            (authorizeUri.Host is "127.0.0.1" or "localhost" or "::1" or "[::1]");
        if (!isHttps && !isLoopbackHttp)
            throw new HostError("ACCOUNT_LOGIN_FAILED", 400);

        ProcessStartInfo psi;
        if (OperatingSystem.IsMacOS())
        {
            psi = new ProcessStartInfo(productionMode ? "/usr/bin/open" : "open")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add(authorizeUri.AbsoluteUri);
        }
        else if (OperatingSystem.IsLinux())
        {
            psi = new ProcessStartInfo(productionMode ? "/usr/bin/xdg-open" : "xdg-open")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add(authorizeUri.AbsoluteUri);
        }
        else if (OperatingSystem.IsWindows())
        {
            psi = new ProcessStartInfo(authorizeUri.AbsoluteUri) { UseShellExecute = true };
        }
        else
        {
            throw new HostError("ACCOUNT_LOGIN_FAILED", 502);
        }

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch
        {
            throw new HostError("ACCOUNT_LOGIN_FAILED", 502);
        }

        if (proc == null) throw new HostError("ACCOUNT_LOGIN_FAILED", 502);
        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                if (proc.ExitCode != 0)
                    throw new HostError("ACCOUNT_LOGIN_FAILED", 502);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // On some Linux desktops xdg-open stays attached to the launched browser process.
            }
        }
        finally
        {
            proc.Dispose();
        }
    }
}
