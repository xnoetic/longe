using System.Text;

namespace Longe.LocalStorage.Tests;

public sealed class AtomicDirectoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "longe-directory-" + Guid.NewGuid().ToString("N"));
    public AtomicDirectoryTests() => OwnerOnlyPath.EnsureDirectory(_root);
    private string Folder(string name, string body)
    {
        var path = Path.Combine(_root, name); OwnerOnlyPath.EnsureDirectory(path);
        OwnerOnlyTestFile.WriteAllText(Path.Combine(path, "SKILL.md"), body); return path;
    }
    [Fact]
    public async Task Complete_tree_moves_without_replacing_an_existing_directory()
    {
        var stage = Folder("stage", "first"); var target = Path.Combine(_root, "target");
        var identity = OwnerOnlyPath.CaptureDirectory(stage);
        var snapshot = await LocalContentSnapshot.CaptureDirectoryAsync(stage);
        await AtomicDirectory.MoveVerifiedAsync(stage, identity, target, (path, token) => Verify(path, snapshot.Digest, token));
        Assert.False(Directory.Exists(stage)); Assert.Equal("first", File.ReadAllText(Path.Combine(target, "SKILL.md")));
        stage = Folder("second", "second"); identity = OwnerOnlyPath.CaptureDirectory(stage);
        await Assert.ThrowsAsync<IOException>(async () => await AtomicDirectory.MoveVerifiedAsync(stage, identity, target, (_, _) => ValueTask.CompletedTask));
        Assert.Equal("first", File.ReadAllText(Path.Combine(target, "SKILL.md")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(stage, "SKILL.md")));
    }
    [Fact]
    public async Task Failed_displaced_content_check_restores_without_destroying_edits()
    {
        var source = Folder("owned", "first"); var target = Path.Combine(_root, "quarantine");
        var identity = OwnerOnlyPath.CaptureDirectory(source);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await AtomicDirectory.MoveVerifiedAsync(source, identity, target, (path, _) =>
        {
            if (path == target)
            {
                // move 期间 target 目录已被 LockDirectory 占住，不能走 owner-only open；
                // 直接写入后在 POSIX 下补私有 mode，避免依赖进程 umask。
                var edit = Path.Combine(path, "SKILL.md");
                File.WriteAllText(edit, "user edit");
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(edit, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                throw new InvalidDataException("changed");
            }
            return ValueTask.CompletedTask;
        }));
        Assert.Equal("user edit", File.ReadAllText(Path.Combine(source, "SKILL.md")));
        Assert.False(Directory.Exists(target));
    }
    [Fact]
    public async Task Recovery_never_overwrites_a_new_source_winner()
    {
        var source = Folder("owned", "first"); var target = Path.Combine(_root, "quarantine");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(async () => await AtomicDirectory.MoveVerifiedAsync(source, OwnerOnlyPath.CaptureDirectory(source), target, (path, _) =>
        {
            if (path == target) { Folder("owned", "winner"); throw new InvalidDataException("changed"); }
            return ValueTask.CompletedTask;
        }));
        Assert.Equal("winner", File.ReadAllText(Path.Combine(source, "SKILL.md")));
        Assert.Equal("first", File.ReadAllText(Path.Combine(target, "SKILL.md")));
        Assert.NotEmpty(failure.Data);
    }
    private static async ValueTask Verify(string path, string digest, CancellationToken token)
    { if ((await LocalContentSnapshot.CaptureDirectoryAsync(path, token)).Digest != digest) throw new InvalidDataException("changed"); }

    [Fact]
    [Trait("Category", "PosixOnly")]
    public async Task Exchange_swaps_two_directories_atomically_and_preserves_content()
    {
        if (OperatingSystem.IsWindows()) return;
        var first = Folder("install", "new-payload");
        var second = Folder("sibling", "old-payload");
        var firstIdentity = OwnerOnlyPath.CaptureDirectory(first);
        var secondIdentity = OwnerOnlyPath.CaptureDirectory(second);

        await AtomicDirectory.ExchangeVerifiedAsync(
            first, firstIdentity, second, secondIdentity,
            (path, _) => ValueTask.CompletedTask);

        // 交换后原名承载对方内容；两侧 entry 与父链仍通过安全复核。
        Assert.Equal("old-payload", File.ReadAllText(Path.Combine(first, "SKILL.md")));
        Assert.Equal("new-payload", File.ReadAllText(Path.Combine(second, "SKILL.md")));
        OwnerOnlyPath.ValidateDirectory(first, tightenPermissions: false);
        OwnerOnlyPath.ValidateDirectory(second, tightenPermissions: false);
    }

    [Fact]
    [Trait("Category", "PosixOnly")]
    public async Task Exchange_rejects_stale_identity_before_touching_either_side()
    {
        if (OperatingSystem.IsWindows()) return;
        var first = Folder("install", "new-payload");
        var second = Folder("sibling", "old-payload");
        var firstIdentity = OwnerOnlyPath.CaptureDirectory(first);
        OwnerOnlyPath.EnsureDirectory(Path.Combine(second, "mutated"));
        var mutatedSecond = OwnerOnlyPath.CaptureDirectory(second);
        var staleSecond = firstIdentity; // deliberately wrong identity for second

        await Assert.ThrowsAsync<LocalPathSecurityException>(async () =>
            await AtomicDirectory.ExchangeVerifiedAsync(
                first, firstIdentity, second, staleSecond,
                (path, _) => ValueTask.CompletedTask));
        Assert.Equal("new-payload", File.ReadAllText(Path.Combine(first, "SKILL.md")));
        Assert.Equal("old-payload", File.ReadAllText(Path.Combine(second, "SKILL.md")));
        Assert.True(Directory.Exists(Path.Combine(second, "mutated")));
        _ = mutatedSecond;
    }

    [Fact]
    public async Task Exchange_is_unsupported_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var first = Folder("install", "new-payload");
        var second = Folder("sibling", "old-payload");
        await Assert.ThrowsAsync<PlatformNotSupportedException>(async () =>
            await AtomicDirectory.ExchangeVerifiedAsync(
                first, OwnerOnlyPath.CaptureDirectory(first),
                second, OwnerOnlyPath.CaptureDirectory(second),
                (path, _) => ValueTask.CompletedTask));
    }

    [Fact]
    public async Task Source_replacement_at_move_is_restored_to_its_name()
    {
        var source = Folder("owned", "original");
        var parent = Path.Combine(_root, "recovery"); OwnerOnlyPath.EnsureDirectory(parent);
        var target = Path.Combine(parent, "retired"); var saved = Path.Combine(_root, "saved");
        await Assert.ThrowsAsync<LocalPathSecurityException>(async () => await AtomicDirectory.MoveVerifiedAsync(source,
            OwnerOnlyPath.CaptureDirectory(source), target, (_, _) => ValueTask.CompletedTask, default, () =>
            { Directory.Move(source, saved); Folder("owned", "replacement"); }));
        Assert.True(Directory.Exists(source));
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(source, "SKILL.md")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(saved, "SKILL.md")));
        Assert.False(Directory.Exists(target));
    }
    [Fact]
    public async Task Baseline_inspect_failure_after_move_still_enters_restore_path()
    {
        // quarantine 返回后 destination 名被同 euid 竞争者换走：首个 InspectBound
        // 必须落在 try 内——旧代码在 try 外捕获基线，异常整体跳过恢复与失败记录。
        //
        // 平台能力差异（实测，建模见 AtomicPublish.lean §6）：
        // - Windows 的 quarantine entry handle 不共享 FILE_SHARE_DELETE（WindowsPathSecurity.OpenEntryForRename），
        //   所以同 authority 对 destination 名的 rename 被 OS 拒绝—–「基线缺失」分支由构造不可达。
        //   这条用例因此改为真实断言「rename 被拒绝」+「target 仍是 original」。
        // - POSIX（Linux O_PATH / macOS 无 entry handle）可改名，保持原有恢复/记录不变式。
        var source = Folder("owned", "original");
        var parent = Path.Combine(_root, "recovery"); OwnerOnlyPath.EnsureDirectory(parent);
        var target = Path.Combine(parent, "retired"); var stash = Path.Combine(_root, "stash");
        if (OperatingSystem.IsWindows())
        {
            await AtomicDirectory.MoveVerifiedAsync(source,
                OwnerOnlyPath.CaptureDirectory(source), target, (_, _) => ValueTask.CompletedTask, default, null, () =>
                {
                    // 竞争者的 rename 必须被 OS 以 `IOException` + `ERROR_SHARING_VIOLATION(32)` 拒绝：quarantine
                    // handle 以 DeleteAccess 打开但不共享 FILE_SHARE_DELETE，所以该对象在句柄存活期间不能被改名。
                    // 不借 `AtomicReplaceRetry` 的可重试码（5/32/33）泛化本 fixture 因果：不是 32 就说明因不同，
                    // 必须拿原始异常回退诊断。
                    var refusal = Assert.Throws<IOException>(() => Directory.Move(target, stash));
                    Assert.Equal(32, refusal.HResult & 0xFFFF);
                });
            // 竞争没成功：move 正常完成，target 仍是原内容，stash 从未生成。
            Assert.Equal("original", File.ReadAllText(Path.Combine(target, "SKILL.md")));
            Assert.False(Directory.Exists(source));
            Assert.False(Directory.Exists(stash));

            // 反证：quarantine handle 释放后同一个 rename 立即成功 ⇒ 阻止竞争的是「持有的无 delete-share
            // 句柄」，不是 DACL/权限。
            Directory.Move(target, stash);
            Assert.Equal("original", File.ReadAllText(Path.Combine(stash, "SKILL.md")));
            Assert.False(Directory.Exists(target));
            return;
        }

        var failure = await Assert.ThrowsAnyAsync<Exception>(async () => await AtomicDirectory.MoveVerifiedAsync(source,
            OwnerOnlyPath.CaptureDirectory(source), target, (_, _) => ValueTask.CompletedTask, default, null, () =>
            {
                Directory.Move(target, stash);
                OwnerOnlyPath.EnsureDirectory(target);
                OwnerOnlyTestFile.WriteAllText(Path.Combine(target, "SKILL.md"), "decoy");
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(Path.Combine(target, "SKILL.md"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }));
        // 不变式：失败要么被如实恢复（source 名下有 entry），要么把恢复失败记录到
        // DirectoryRestoreFailure；绝不允许「move 已提交却什么都不尝试」。
        // POSIX 下 bound inspect 退化到按名比对，decoy 会被 no-replace 收回复 source
        // （same-euid helper 篡改属成文豁免）。
        Assert.True(Directory.Exists(source) || failure.Data["Longe.LocalStorage.DirectoryRestoreFailure"] is not null,
            "post-quarantine 检查失败必须进入恢复路径（恢复或记录失败），不得静默跳过。");
    }
    public void Dispose() => Directory.Delete(_root, true);
}
