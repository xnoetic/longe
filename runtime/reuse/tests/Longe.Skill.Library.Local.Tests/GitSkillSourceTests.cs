using System.Text;
using Longe.LocalStorage;
using Longe.Subprocess;
using Longe.Subprocess.Local;

namespace Longe.Skill.Library.Local.Tests;

/// <summary>
/// 改进程级环境变量（<c>LANGUAGE</c>/<c>LC_ALL</c>）的测试串行 collection（#1437）：
/// 环境变量是进程全局状态，本类成员须与同套件其余测试互斥执行，并配 <see cref="EnvironmentScope"/>
/// 快照/恢复（漏挂 collection 的并行改写会在 scope 冲突检测处确定性失败）。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SkillLibraryEnvironmentCollection
{
    /// <summary>collection 名。</summary>
    public const string Name = "Skill library environment";
}

[Collection(SkillLibraryEnvironmentCollection.Name)]
public sealed class GitSkillSourceTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "longe-library-git-" + Guid.NewGuid().ToString("N"));
    private readonly LocalSubprocessRuntime _runtime = new();
    private readonly string _git = Environment.GetEnvironmentVariable("LONGE_TEST_GIT") ?? "git";
    private string Repo => Path.Combine(_root, "repo");
    private SkillManagementIntent Intent => new(SkillManagementChannel.DirectUserCommand, _root);
    public async Task InitializeAsync()
    {
        OwnerOnlyPath.EnsureDirectory(Repo);
        await Git("init", "-b", "main", Repo);
        await File.WriteAllTextAsync(Path.Combine(Repo, "SKILL.md"), "---\ndescription: git skill\n---\nfirst revision");
        await File.WriteAllBytesAsync(Path.Combine(Repo, "binary.dat"), [0, 255, 128, 42]);
        await Git("-C", Repo, "add", ".");
        await Git("-C", Repo, "commit", "-m", "first");
    }

    [Fact]
    public async Task Fixed_git_source_records_commit_keeps_binary_and_check_never_publishes()
    {
        await using var library = new LocalSkillLibrary(Path.Combine(_root, "library"), _runtime, _git);
        var imported = await library.ImportAsync(new(SkillSourceKind.Git, Repo, RequestedRef: "main"), "review", 0, Intent);
        var entry = Assert.Single(imported.Entries);
        Assert.Equal((await Git("-C", Repo, "rev-parse", "HEAD")).Trim(), entry.Current.ResolvedCommit);
        Assert.Equal(new byte[] { 0, 255, 128, 42 }, (await library.ReadContentAsync(entry.Identity, entry.Current.Digest)).ReadBytes("binary.dat"));
        await File.WriteAllTextAsync(Path.Combine(Repo, "SKILL.md"), "second revision");
        await Git("-C", Repo, "add", "."); await Git("-C", Repo, "commit", "-m", "second");
        var preview = await library.CheckAsync(entry.Identity, Intent);
        Assert.NotEqual(entry.Current.Digest, preview.CandidateDigest);
        Assert.Equal(entry.Current, (await library.ReadAsync()).Entries[0].Current);
        var updated = await library.UpdateAsync(entry.Identity, preview.CandidateDigest, imported.Revision, Intent);
        Assert.Equal("second revision", (await library.ReadContentAsync(entry.Identity, updated.Entries[0].Current.Digest)).ReadText("SKILL.md"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "library", "git-staging")));
    }

    [Fact]
    public async Task Repository_symlinks_are_rejected_without_checkout_or_partial_publication()
    {
        // 直接写 index mode，Windows 不需要 symlink 创建权限。
        var oid = (await Git("-C", Repo, "hash-object", "-w", "SKILL.md")).Trim();
        await Git("-C", Repo, "update-index", "--add", "--cacheinfo", "120000," + oid + ",link");
        await Git("-C", Repo, "commit", "-m", "link");
        await using var library = new LocalSkillLibrary(Path.Combine(_root, "library"), _runtime, _git);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await library.ImportAsync(new(SkillSourceKind.Git, Repo, RequestedRef: "main"), "review", 0, Intent));
        Assert.Empty((await library.ReadAsync()).Entries);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "library", "git-staging")));
    }

    [Fact]
    public async Task Tagged_subdirectory_is_fixed_and_does_not_import_sibling_files()
    {
        var directory = Path.Combine(Repo, "skills", "review"); OwnerOnlyPath.EnsureDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "SKILL.md"), "tagged body");
        await Git("-C", Repo, "add", "."); await Git("-C", Repo, "commit", "-m", "nested skill");
        await Git("-C", Repo, "tag", "v1");
        var commit = (await Git("-C", Repo, "rev-parse", "v1")).Trim();
        await File.WriteAllTextAsync(Path.Combine(directory, "SKILL.md"), "new branch body");
        await Git("-C", Repo, "add", "."); await Git("-C", Repo, "commit", "-m", "branch moves");
        await using var library = new LocalSkillLibrary(Path.Combine(_root, "library"), _runtime, _git);
        var entry = Assert.Single((await library.ImportAsync(new(SkillSourceKind.Git, Repo, "skills/review", "v1"), "review", 0, Intent)).Entries);
        Assert.Equal(commit, entry.Current.ResolvedCommit);
        var content = await library.ReadContentAsync(entry.Identity, entry.Current.Digest);
        Assert.Equal(new[] { "SKILL.md" }, content.Paths);
        Assert.Equal("tagged body", content.ReadText("SKILL.md"));
    }

    [Fact]
    public async Task Cancelled_fetch_joins_its_process_and_preserves_the_previous_revision()
    {
        if (OperatingSystem.IsWindows()) return; // shell wrapper 仅作为 POSIX 进程取消 fixture。
        var marker = Path.Combine(_root, "fetch-entered"); var wrapper = Path.Combine(_root, "pausing-git");
        var git = await _runtime.ResolveExecutableAsync(_git);
        static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        await File.WriteAllTextAsync(wrapper, "#!/bin/sh\ncase \" $* \" in *' fetch '*) echo entered > " + Quote(marker) + "; exec sleep 60;; esac\nexec " + Quote(git) + " \"$@\"\n");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var runtime = new RecordingRuntime(_runtime);
        await using var library = new LocalSkillLibrary(Path.Combine(_root, "library"), runtime, wrapper);
        var initial = await library.ImportAsync(new(SkillSourceKind.Local, Repo), "local", 0, Intent);
        using var cancel = new CancellationTokenSource();
        var importing = library.ImportAsync(new(SkillSourceKind.Git, Repo, RequestedRef: "main"), "remote", initial.Revision, Intent, cancel.Token).AsTask();
        try
        {
            var timeout = DateTime.UtcNow.AddSeconds(10);
            while (!File.Exists(marker) && !importing.IsCompleted && DateTime.UtcNow < timeout) await Task.Delay(10);
            Assert.True(File.Exists(marker), "The fetch process must enter before cancellation.");
        }
        finally { cancel.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importing.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.NotEmpty(runtime.Processes); Assert.All(runtime.Processes, process => Assert.True(process.Done.IsCompleted));
        var state = await library.ReadAsync(); Assert.Equal(initial.Revision, state.Revision); Assert.Single(state.Entries);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "library", "git-staging")));
    }

    /// <summary>
    /// #1437 回归：<c>git --version</c> 是人类可读输出，<c>AcquireAsync</c> 的版本门正则要求
    /// 英文文案。模拟非英文用户环境：ambient <c>LANGUAGE=zh_CN</c> 会经 <c>IsolatedEnvironment</c>
    /// 透传给 git 子进程；修复后子进程必须同时拿到 <c>LC_ALL=C</c>（gettext 下它让 LANGUAGE
    /// 失效）。wrapper 按 gettext 优先级模拟一台「会翻译 <c>--version</c>」的 git。
    /// </summary>
    [Fact]
    public async Task Git_version_gate_is_pinned_to_the_C_locale()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX shell wrapper 模拟 gettext 本地化。
        using var environment = new EnvironmentScope(nameof(GitSkillSourceTests))
            .Set("LANGUAGE", "zh_CN")
            .Set("LC_ALL", null);
        var wrapper = Path.Combine(_root, "localizing-git");
        var git = await _runtime.ResolveExecutableAsync(_git);
        static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        await File.WriteAllTextAsync(wrapper, "#!/bin/sh\ncase \" $* \" in *' --version '*)\n"
            + "  if [ \"$LC_ALL\" = \"C\" ] || [ \"$LC_ALL\" = \"POSIX\" ]; then echo \"git version 2.55.0\"\n"
            + "  elif [ -n \"$LANGUAGE\" ]; then echo \"git 版本 2.55.0\"\n"
            + "  else echo \"git version 2.55.0\"\n  fi\n  exit 0;;\nesac\nexec " + Quote(git) + " \"$@\"\n");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var library = new LocalSkillLibrary(Path.Combine(_root, "library"), _runtime, wrapper);
        var entry = Assert.Single(
            (await library.ImportAsync(new(SkillSourceKind.Git, Repo, RequestedRef: "main"), "review", 0, Intent)).Entries);
        Assert.Equal((await Git("-C", Repo, "rev-parse", "HEAD")).Trim(), entry.Current.ResolvedCommit);
    }

    private sealed class RecordingRuntime(ISubprocessRuntime inner) : ISubprocessRuntime
    {
        internal List<ISubprocessHandle> Processes { get; } = [];
        public ValueTask<string> ResolveExecutableAsync(string command, IReadOnlyDictionary<string, string?>? environment = null, CancellationToken cancellation = default)
            => inner.ResolveExecutableAsync(command, environment, cancellation);
        public ISubprocessHandle Spawn(SubprocessSpawnSpec spec)
        { var process = inner.Spawn(spec); Processes.Add(process); return process; }
    }

    private async Task<string> Git(params string[] args)
    {
        var executable = await _runtime.ResolveExecutableAsync(_git);
        var environment = new Dictionary<string, string?> { ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null" };
        var process = _runtime.Spawn(new([executable, "-c", "user.name=Longe fixture", "-c", "user.email=fixture@example.invalid", .. args], _root, SubprocessStdio.Collect(65536), 500, environment: environment));
        var outcome = await process.Done.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(outcome.Succeeded, process.CollectedStderr?.ReadFrom(0).Text);
        return process.CollectedStdout!.ReadFrom(0).Text;
    }

    [Fact]
    public async Task Existing_library_size_is_not_charged_to_one_git_acquisition()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(_root, "library"); OwnerOnlyPath.EnsureDirectory(directory);
        using (var existing = File.Create(Path.Combine(directory, "retained-history.bin"))) existing.SetLength(257L * 1024 * 1024);
        var wrapper = Path.Combine(_root, "slow-version-git");
        var git = await _runtime.ResolveExecutableAsync(_git);
        await File.WriteAllTextAsync(wrapper, "#!/bin/sh\ncase \"$*\" in *--version*) sleep 0.3;; esac\nexec '" + git.Replace("'", "'\\''", StringComparison.Ordinal) + "' \"$@\"\n");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var library = new LocalSkillLibrary(directory, _runtime, wrapper);
        Assert.Single((await library.ImportAsync(new(SkillSourceKind.Git, Repo, RequestedRef: "main"), "review", 0, Intent)).Entries);
    }

    [Fact]
    public void Budget_sampling_preserves_git_read_only_object_permissions()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(_root, "sampling"); OwnerOnlyPath.EnsureDirectory(directory);
        var file = Path.Combine(directory, "object"); File.WriteAllBytes(file, [1, 2, 3]);
        File.SetUnixFileMode(file, UnixFileMode.UserRead);
        Assert.Equal(3, GitSkillSource.DirectoryBytes(directory, 0));
        Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(file));
    }

    [Fact]
    public void Budget_sampling_retries_a_git_temporary_file_rename()
    {
        var temporary = Path.Combine(_root, "tmp_pack");
        File.WriteAllBytes(temporary, [1, 2, 3]);
        var moved = false;
        var size = GitSkillSource.DirectoryBytes(_root, 0, path =>
        {
            if (path != temporary || moved) return;
            File.Move(temporary, Path.Combine(_root, "pack")); moved = true;
        });
        Assert.True(moved);
        Assert.True(size >= 3);
    }
    [Fact]
    public void Budget_sampling_retries_a_temporary_file_removed_between_attributes_and_open()
    {
        var directory = Path.Combine(_root, "sampling"); OwnerOnlyPath.EnsureDirectory(directory);
        var temporary = Path.Combine(directory, "shallow.lock");
        File.WriteAllBytes(temporary, [1, 2, 3]);
        var moved = false;
        var size = GitSkillSource.DirectoryBytes(directory, 0, beforeOpen: path =>
        {
            if (path != temporary || moved) return;
            File.Move(temporary, Path.Combine(directory, "shallow")); moved = true;
        });
        Assert.True(moved);
        Assert.Equal(3, size);
    }

    [Fact]
    public void Budget_sampling_does_not_retry_nonmissing_native_io_errors()
    {
        var directory = Path.Combine(_root, "sampling"); OwnerOnlyPath.EnsureDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "object"), [1]);
        var failure = new IOException("access denied", new System.ComponentModel.Win32Exception(OperatingSystem.IsWindows() ? 5 : 13));
        var attempts = 0;
        var actual = Assert.Throws<IOException>(() => GitSkillSource.DirectoryBytes(directory, 0, beforeOpen: _ =>
        {
            attempts++; throw failure;
        }));
        Assert.Same(failure, actual);
        Assert.Equal(1, attempts);
    }

    public async Task DisposeAsync() { await _runtime.DisposeAsync(); LocalTestTree.ForceDeleteDirectory(_root); }
}
