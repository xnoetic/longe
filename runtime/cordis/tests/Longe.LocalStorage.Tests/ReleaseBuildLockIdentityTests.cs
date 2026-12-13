using System.Diagnostics;
using System.Security;

namespace Longe.LocalStorage.Tests;

/// <summary>#1007：锁身份取决于检出，而不是路径拼写或各测试进程的临时目录。</summary>
public sealed class ReleaseBuildLockIdentityTests : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-release-lock-");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("trailing-separator")]
    [InlineData("dot")]
    [InlineData("relative")]
    public async Task Equivalent_repository_paths_cannot_acquire_a_second_lease(string spelling)
    {
        var alias = spelling switch
        {
            "trailing-separator" => _root + Path.DirectorySeparatorChar,
            "dot" => Path.Combine(_root, "."),
            _ => Path.GetRelativePath(Environment.CurrentDirectory, _root),
        };
        await using var first = await ReleaseBuildLock.AcquireAsync(_root);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        // 即使错误地拿到了第二个流也释放它，失败用例不得遗留后台等待者或 lease。
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var second = await ReleaseBuildLock.AcquireAsync(alias, cancellation.Token);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Other_process_shares_the_lease_even_with_a_different_temp_directory(bool differentTemp)
    {
        var probe = await BuildProbeAsync();
        var temp = differentTemp ? OwnerOnlyTestDirectory.Ensure(Path.Combine(_root, "temp")) : null;
        await using (var first = await ReleaseBuildLock.AcquireAsync(_root))
        {
            Assert.Equal("blocked", await RunProbeAsync(probe, _root, temp));
        }

        // 同一子进程入口在 holder 释放后可获取，不能靠「probe 总是失败」让互斥检查空过。
        Assert.Equal("acquired", await RunProbeAsync(probe, _root, temp));
    }

    [Fact]
    public async Task Invalid_checkout_lock_directory_fails_without_falling_back_to_a_temp_lock()
    {
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(_root, ".longe-test-locks"), "not a directory");
        await Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            await using var lease = await ReleaseBuildLock.AcquireAsync(_root);
        });
    }

    [Fact]
    public async Task Cancelled_waiter_does_not_release_the_holder_or_poison_the_next_acquire()
    {
        await using var first = await ReleaseBuildLock.AcquireAsync(_root);
        using var cancellation = new CancellationTokenSource();
        var waiter = ReleaseBuildLock.AcquireAsync(_root, cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var unexpectedLease = await waiter;
        });
        using var secondCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var blocked = await ReleaseBuildLock.AcquireAsync(_root, secondCancellation.Token);
        });

        await first.DisposeAsync();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var successor = await ReleaseBuildLock.AcquireAsync(_root, budget.Token);
    }

    private async Task<string> BuildProbeAsync()
    {
        // scratch 工程只引用已编好的 LocalStorage DLL，绝不递归构建真实仓库的 Release obj。
        var directory = OwnerOnlyTestDirectory.Ensure(Path.Combine(_root, "probe"));
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "Longe.slnx")))
            repository = repository.Parent;
        Assert.NotNull(repository);
        var helper = Path.Combine(repository.FullName, "tests", "TestSupport", "OwnerOnlyTempDirectory.cs");
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(directory, "Probe.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="{SecurityElement.Escape(helper)}" Link="OwnerOnlyTempDirectory.cs" />
                <Reference Include="Longe.LocalStorage">
                  <HintPath>{SecurityElement.Escape(typeof(OwnerOnlyPath).Assembly.Location)}</HintPath>
                </Reference>
              </ItemGroup>
            </Project>
            """);
        await OwnerOnlyTestFile.WriteAllTextAsync(Path.Combine(directory, "Program.cs"), """
            using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try
            {
                await using var lease = await ReleaseBuildLock.AcquireAsync(args[0], budget.Token);
                Console.WriteLine("acquired");
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                Console.WriteLine("blocked");
            }
            """);
        var start = NewProcess(directory);
        foreach (var argument in new[] { "build", "Probe.csproj", "--nologo", "--disable-build-servers" })
            start.ArgumentList.Add(argument);
        await RunAsync(start);
        return Path.Combine(directory, "bin", "Debug", "net10.0", "Probe.dll");
    }

    private static async Task<string> RunProbeAsync(string probe, string root, string? temp)
    {
        var start = NewProcess(root);
        start.ArgumentList.Add(probe);
        start.ArgumentList.Add(root);
        if (temp is not null)
        {
            // 只改子进程环境；不污染 xUnit 并发类的进程级 TMPDIR/TEMP。
            start.Environment["TMPDIR"] = temp;
            start.Environment["TEMP"] = temp;
            start.Environment["TMP"] = temp;
        }
        return (await RunAsync(start)).Trim();
    }

    private static ProcessStartInfo NewProcess(string directory)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        return start;
    }

    private static async Task<string> RunAsync(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start lock probe.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(process.ExitCode == 0, $"Lock probe failed: {await stdout}\n{await stderr}");
            return await stdout;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }
}
