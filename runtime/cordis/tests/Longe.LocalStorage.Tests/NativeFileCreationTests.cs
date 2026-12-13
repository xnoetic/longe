using System.Diagnostics;

namespace Longe.LocalStorage.Tests;

public sealed class NativeFileCreationTests
{
    [Fact]
    public async Task Native_creation_sets_owner_mode_before_normalization()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = OwnerOnlyTempDirectory.Create("longe-native-mode-");
        try
        {
            var start = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            foreach (var argument in new[] { "-c", "umask 077; exec \"$@\"", "longe-native-mode-child",
                "dotnet", "test", typeof(NativeFileCreationTests).Assembly.Location, "--nologo", "--filter",
                "FullyQualifiedName=Longe.LocalStorage.Tests.NativeFileCreationTests.Native_creation_child",
                "--results-directory", Path.Combine(root, "results") })
                start.ArgumentList.Add(argument);
            var marker = Path.Combine(root, "verified");
            start.Environment["LONGE_NATIVE_MODE_MARKER"] = marker;
            using var child = Process.Start(start)!;
            var output = child.StandardOutput.ReadToEndAsync();
            var error = child.StandardError.ReadToEndAsync();
            try
            {
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
                Assert.True(child.ExitCode == 0, await output + await error);
                Assert.Equal("verified", await File.ReadAllTextAsync(marker));
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await Task.WhenAll(output, error);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Native_creation_child()
    {
        if (OperatingSystem.IsWindows()) return;
        if (Environment.GetEnvironmentVariable("LONGE_NATIVE_MODE_MARKER") is not { } marker) return;
        var root = OwnerOnlyTempDirectory.Create("longe-native-mode-child-");
        try
        {
            for (var index = 0; index < 8; index++)
            {
                var path = Path.Combine(root, index.ToString());
                // 直接行使 native 层，不能让外层 fchmod 掩盖创建 syscall 的 mode。
                using var first = UnixPathSecurity.OpenFile(path, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.ReadWrite, FileOptions.None);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
                using var second = UnixPathSecurity.OpenFile(path, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.ReadWrite, FileOptions.None);
                Assert.True(second.CanWrite);
            }
            File.WriteAllText(marker, "verified");
        }
        finally { Directory.Delete(root, true); }
    }
}
