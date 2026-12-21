using System.ComponentModel;
using Longe.Subprocess;

namespace Longe.Sandbox.Local.Tests;

public sealed class SandboxRunnerDiagnosticsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("longe-runner-diag-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void ClassifyRunnerFailure_ignores_null_and_zero_exits()
    {
        var rules = new[] { new RunnerFailureRule { FatalSignatures = ["sandbox-exec: "] } };
        Assert.Null(SandboxRunnerDiagnostics.ClassifyRunnerFailure(null, "sandbox-exec: died", rules));
        Assert.Null(SandboxRunnerDiagnostics.ClassifyRunnerFailure(0, "sandbox-exec: died", rules));
    }

    [Fact]
    public void ClassifyRunnerFailure_honours_the_exit_code_gate()
    {
        var rules = new[]
        {
            new RunnerFailureRule
            {
                AllowedExitCodes = [125],
                FatalSignatures = ["launcher: "],
            },
        };
        Assert.Null(SandboxRunnerDiagnostics.ClassifyRunnerFailure(1, "launcher: died", rules));
        Assert.Equal(
            "launcher: died",
            SandboxRunnerDiagnostics.ClassifyRunnerFailure(125, "launcher: died", rules));
    }

    [Fact]
    public void ClassifyRunnerFailure_excludes_exact_informational_lines_case_insensitively()
    {
        var rules = new[]
        {
            new RunnerFailureRule
            {
                FatalSignatures = ["launcher: "],
                InformationalLines = ["launcher: partial enforcement (older landlock abi)"],
            },
        };
        // 纯 informational 输出不构成 runner 失败。
        Assert.Null(SandboxRunnerDiagnostics.ClassifyRunnerFailure(
            125, "Launcher: partial enforcement (older Landlock ABI)", rules));
        // informational 行被排除后，剩余行里的 fatal 签名仍然命中。
        Assert.Equal(
            "launcher: fatal: no abi",
            SandboxRunnerDiagnostics.ClassifyRunnerFailure(
                125,
                "launcher: partial enforcement (older Landlock ABI)\nlauncher: fatal: no abi",
                rules));
    }

    [Fact]
    public void ClassifyRunnerFailure_matches_fatal_signatures_case_insensitively_per_line()
    {
        var rules = new[] { new RunnerFailureRule { FatalSignatures = ["sandbox-exec: "] } };
        Assert.Equal(
            "Fatal: SANDBOX-EXEC: profile rejected",
            SandboxRunnerDiagnostics.ClassifyRunnerFailure(
                1, "noise\nFatal: SANDBOX-EXEC: profile rejected", rules));
        Assert.Null(SandboxRunnerDiagnostics.ClassifyRunnerFailure(
            1, "the profile was rejected", rules));
    }

    [Fact]
    public void ClassifyRunnerFailure_skips_whitespace_only_signatures()
    {
        var rules = new[]
        {
            new RunnerFailureRule { FatalSignatures = ["", "   "] },
            new RunnerFailureRule { FatalSignatures = [" ", "bwrap: "] },
        };
        // 第一条规则没有任何有效签名，不得命中。
        Assert.Equal(
            "bwrap: died",
            SandboxRunnerDiagnostics.ClassifyRunnerFailure(1, "text\nbwrap: died", rules));
        Assert.Null(SandboxRunnerDiagnostics.ClassifyRunnerFailure(1, "anything at all", rules[..1]));
    }

    [Fact]
    public void MatchesSignature_requires_a_nonzero_exit_and_matches_case_insensitively()
    {
        var signatures = new[] { "operation not permitted" };
        Assert.False(SandboxRunnerDiagnostics.MatchesSignature(null, "operation not permitted", signatures));
        Assert.False(SandboxRunnerDiagnostics.MatchesSignature(0, "operation not permitted", signatures));
        Assert.True(SandboxRunnerDiagnostics.MatchesSignature(1, "sh: Operation Not Permitted", signatures));
        Assert.False(SandboxRunnerDiagnostics.MatchesSignature(1, "exit one", signatures));
    }

    [Fact]
    public void IsRunnerSpawnFailure_requires_a_named_runner_and_usable_workdir()
    {
        var failure = new SubprocessSpawnException(
            "failed to start /usr/bin/sandbox-exec", new Win32Exception(2));
        Assert.False(SandboxRunnerDiagnostics.IsRunnerSpawnFailure(failure, null, _root));
        Assert.False(SandboxRunnerDiagnostics.IsRunnerSpawnFailure(
            failure, "/usr/bin/sandbox-exec", Path.Combine(_root, "missing")));
        Assert.True(SandboxRunnerDiagnostics.IsRunnerSpawnFailure(
            failure, "/usr/bin/sandbox-exec", _root));
    }

    [Fact]
    public void IsRunnerSpawnFailure_attributes_only_executable_failures_naming_the_runner()
    {
        // 非可执行文件类错误码：不归 runner。
        Assert.False(SandboxRunnerDiagnostics.IsRunnerSpawnFailure(
            new SubprocessSpawnException(
                "failed to start /usr/bin/sandbox-exec", new Win32Exception(50)),
            "/usr/bin/sandbox-exec", _root));
        // 可执行文件类错误码但点名的是别的程序：不归 runner。
        Assert.False(SandboxRunnerDiagnostics.IsRunnerSpawnFailure(
            new SubprocessSpawnException(
                "failed to start /usr/bin/other", new Win32Exception(2)),
            "/usr/bin/sandbox-exec", _root));
        // 裸 Win32Exception（无 runner 名字）：不归 runner。
        Assert.False(SandboxRunnerDiagnostics.IsRunnerSpawnFailure(
            new Win32Exception(2), "/usr/bin/sandbox-exec", _root));
    }
}
