using System.Runtime.InteropServices;
using Xunit.Abstractions;
using System.Security.AccessControl;
using System.Security.Principal;
using Longe.LocalStorage;

namespace Longe.LocalStorage.Tests;

public sealed class OwnerOnlyPathTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-owner-path-");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Unix_file_creation_requests_private_mode_before_any_normalization()
    {
        if (OperatingSystem.IsWindows()) return;
        for (var index = 0; index < 8; index++)
        {
            // 直接观察创建层，不经过 OwnerOnlyPath 后续的 Tighten，避免掩盖 syscall mode 传参错误。
            var path = Path.Combine(_root, $"initial-mode-{index}");
            using var stream = UnixPathSecurity.OpenFile(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.None);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(stream.SafeFileHandle));
        }
    }

    [Fact]
    public void Sync_directory_accepts_only_the_exact_owner_controlled_directory()
    {
        var directory = Path.Combine(_root, "sync-directory");
        OwnerOnlyPath.EnsureDirectory(directory);

        OwnerOnlyPath.SyncDirectory(directory);

        var file = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(file, "value");
        var wrongType = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.SyncDirectory(file));
        Assert.Equal(LocalPathSecurityFailure.UnexpectedType, wrongType.Failure);

        var link = Path.Combine(_root, "directory-link");
        Directory.CreateSymbolicLink(link, directory);
        var reparse = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.SyncDirectory(link));
        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, reparse.Failure);
    }

    [Fact]
    public void EnumerateFilesStrict_skips_a_validated_private_staging_directory()
    {
        var directory = Path.Combine(_root, "enumerate-staging");
        OwnerOnlyPath.EnsureDirectory(directory);
        var identity = OwnerOnlyPath.CaptureDirectory(directory);
        var staging = Path.Combine(directory, ".vault.staging-40c3a84dbd2b4173b63155b41db03481");
        OwnerOnlyPath.EnsureDirectory(staging);
        var file = Path.Combine(directory, "account.vault");
        using (var stream = OwnerOnlyPath.OpenFile(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.WriteByte(1);

        var files = OwnerOnlyPath.EnumerateFilesStrict(directory, identity);

        Assert.Equal(file, Assert.Single(files));
    }

    [Fact]
    public void EnumerateFilesStrict_rejects_a_staging_shaped_directory_link()
    {
        var directory = Path.Combine(_root, "enumerate-staging-link");
        var target = Path.Combine(_root, "staging-link-target");
        OwnerOnlyPath.EnsureDirectory(directory);
        OwnerOnlyPath.EnsureDirectory(target);
        var identity = OwnerOnlyPath.CaptureDirectory(directory);
        var link = Path.Combine(directory, ".vault.staging-40c3a84dbd2b4173b63155b41db03481");
        Directory.CreateSymbolicLink(link, target);

        var failure = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.EnumerateFilesStrict(directory, identity));

        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
    }

    [Fact]
    public void EnumerateFilesStrict_rejects_a_staging_shaped_regular_file()
    {
        var directory = Path.Combine(_root, "enumerate-staging-file");
        OwnerOnlyPath.EnsureDirectory(directory);
        var identity = OwnerOnlyPath.CaptureDirectory(directory);
        var path = Path.Combine(directory, ".vault.staging-40c3a84dbd2b4173b63155b41db03481");
        using (OwnerOnlyPath.OpenFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }

        var failure = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.EnumerateFilesStrict(directory, identity));

        Assert.Equal(LocalPathSecurityFailure.UnexpectedType, failure.Failure);
    }

    [Fact]
    public void EnumerateFilesStrict_rejects_an_unknown_directory()
    {
        var directory = Path.Combine(_root, "enumerate-unknown-directory");
        OwnerOnlyPath.EnsureDirectory(directory);
        var identity = OwnerOnlyPath.CaptureDirectory(directory);
        OwnerOnlyPath.EnsureDirectory(Path.Combine(directory, "unexpected"));

        var failure = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.EnumerateFilesStrict(directory, identity));

        Assert.Equal(LocalPathSecurityFailure.UnexpectedType, failure.Failure);
    }

    [Fact]
    public void EnumerateFilesStrict_allows_only_the_exact_private_child_directory()
    {
        var directory = Path.Combine(_root, "enumerate-allowed-directory");
        OwnerOnlyPath.EnsureDirectory(directory);
        var identity = OwnerOnlyPath.CaptureDirectory(directory);
        OwnerOnlyPath.EnsureDirectory(Path.Combine(directory, "delegations"));
        var file = Path.Combine(directory, "account.vault");
        using (var stream = OwnerOnlyPath.OpenFile(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.WriteByte(1);

        Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.EnumerateFilesStrict(directory, identity));
        Assert.Equal(file, Assert.Single(OwnerOnlyPath.EnumerateFilesStrict(
            directory, identity, allowedDirectoryName: "delegations")));

        OwnerOnlyPath.EnsureDirectory(Path.Combine(directory, "unexpected"));
        var failure = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.EnumerateFilesStrict(
            directory, identity, allowedDirectoryName: "delegations"));
        Assert.Equal(LocalPathSecurityFailure.UnexpectedType, failure.Failure);
    }

    [Fact]
    public void EnumerateFilesStrict_rejects_a_link_with_the_allowed_directory_name()
    {
        var directory = Path.Combine(_root, "enumerate-allowed-link");
        var target = Path.Combine(_root, "allowed-link-target");
        OwnerOnlyPath.EnsureDirectory(directory);
        OwnerOnlyPath.EnsureDirectory(target);
        var identity = OwnerOnlyPath.CaptureDirectory(directory);
        Directory.CreateSymbolicLink(Path.Combine(directory, "delegations"), target);

        var failure = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.EnumerateFilesStrict(
            directory, identity, allowedDirectoryName: "delegations"));
        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
    }

    [Fact]
    public void Sync_directory_accepts_a_stable_system_authority()
    {
        var directory = OperatingSystem.IsWindows()
            ? Path.GetPathRoot(_root)
            : OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp";
        Assert.False(string.IsNullOrEmpty(directory));

        OwnerOnlyPath.SyncDirectory(directory);
    }

    [Fact]
    public void Unix_sync_directory_rejects_a_shared_writable_non_sticky_authority()
    {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "shared-writable-sync-directory");
        OwnerOnlyPath.EnsureDirectory(directory);
        File.SetUnixFileMode(
            directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);

        var failure = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.SyncDirectory(directory));

        Assert.Equal(LocalPathSecurityFailure.Permissions, failure.Failure);
    }

    [Fact]
    public void Exclusive_file_lease_conflict_is_distinct_from_other_IO_failures()
    {
        var directory = Path.Combine(_root, "exclusive-lease");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "writer");
        using var owner = OwnerOnlyPath.OpenFile(
            path,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);

        var failure = Assert.ThrowsAny<IOException>(() =>
        {
            using var unexpected = OwnerOnlyPath.OpenFile(
                path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
        });

        Assert.Equal("LocalPathLeaseException", failure.GetType().Name);
    }

    [Fact]
    public void Exclusive_lease_normalizes_a_first_creation_race_to_lease_contention()
    {
        var directory = Path.Combine(_root, "exclusive-lease-create-race");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "writer");
        FileStream? winner = null;
        try
        {
            var failure = Assert.Throws<LocalPathLeaseException>(() =>
            {
                using var unexpected = OwnerOnlyPath.OpenExclusiveLease(
                    path,
                    new OwnerOnlyPathTestHooks
                    {
                        AfterInitialInspection = destination =>
                        {
                            winner = OwnerOnlyPath.OpenFile(
                                destination,
                                FileMode.CreateNew,
                                FileAccess.ReadWrite,
                                FileShare.None);
                        },
                    });
            });

            Assert.NotNull(failure.InnerException);
        }
        finally
        {
            winner?.Dispose();
        }
    }

    [Fact]
    public void Exclusive_lease_does_not_retry_an_existing_path_identity_change()
    {
        var directory = Path.Combine(_root, "exclusive-lease-replacement");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "writer");
        var displaced = path + ".displaced";
        using (OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None))
        {
        }

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
        {
            using var unexpected = OwnerOnlyPath.OpenExclusiveLease(
                path,
                new OwnerOnlyPathTestHooks
                {
                    AfterInitialInspection = destination =>
                    {
                        File.Move(destination, displaced);
                        using var replacement = OwnerOnlyPath.OpenFile(
                            destination,
                            FileMode.CreateNew,
                            FileAccess.ReadWrite,
                            FileShare.None);
                    },
                });
        });

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
    }

    [Fact]
    public void Optional_exact_open_returns_null_only_for_stable_missing()
    {
        var directory = Path.Combine(_root, "optional-exact-open");
        OwnerOnlyPath.EnsureDirectory(directory);
        var missingPath = Path.Combine(directory, "missing.bin");
        using (var missing = OwnerOnlyPath.OpenFileIfExists(missingPath))
        {
            Assert.Null(missing);
        }

        var existingPath = Path.Combine(directory, "existing.bin");
        OwnerOnlyTestFile.WriteAllText(existingPath, "value");
        using (var existing = OwnerOnlyPath.OpenFileIfExists(existingPath))
        {
            Assert.NotNull(existing);
            OwnerOnlyPath.ValidateFile(existing.Stream, existing.Identity);
            using var reader = new StreamReader(existing.Stream, leaveOpen: true);
            Assert.Equal("value", reader.ReadToEnd());
        }

        var dangling = Path.Combine(directory, "dangling.bin");
        File.CreateSymbolicLink(dangling, Path.Combine(directory, "absent-target.bin"));
        var reparse = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.OpenFileIfExists(dangling));
        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, reparse.Failure);

        var wrongType = Path.Combine(directory, "directory-entry");
        OwnerOnlyPath.EnsureDirectory(wrongType);
        var type = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.OpenFileIfExists(wrongType));
        Assert.Equal(LocalPathSecurityFailure.UnexpectedType, type.Failure);

        var appearing = Path.Combine(directory, "appearing.bin");
        LocalPathIdentity? winnerIdentity = null;
        var appearance = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.OpenFileIfExists(
                appearing,
                new OwnerOnlyPathTestHooks
                {
                    AfterInitialInspection = path =>
                    {
                        OwnerOnlyTestFile.WriteAllText(path, "winner");
                        winnerIdentity = OwnerOnlyPath.CaptureFile(path);
                    },
                }));
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, appearance.Failure);
        Assert.NotNull(winnerIdentity);
        OwnerOnlyPath.ValidateFile(appearing, winnerIdentity);
        Assert.Equal("winner", File.ReadAllText(appearing));
    }

    [Fact]
    public void Unix_optional_exact_open_rejects_parent_swap_after_final_missing_inspection()
    {
        if (OperatingSystem.IsWindows()) return;

        var parent = Path.Combine(_root, "optional-exact-open-missing-parent");
        var displacedParent = parent + ".displaced";
        OwnerOnlyPath.EnsureDirectory(parent);
        var path = Path.Combine(parent, "missing.bin");

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.OpenFileIfExists(
                path,
                new OwnerOnlyPathTestHooks
                {
                    AfterFinalInspection = _ =>
                    {
                        Directory.Move(parent, displacedParent);
                        OwnerOnlyPath.EnsureDirectory(parent);
                    },
                }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(Path.Combine(displacedParent, "missing.bin")));
    }

    [Fact]
    public void Unix_optional_exact_open_rejects_parent_swap_after_final_existing_inspection()
    {
        if (OperatingSystem.IsWindows()) return;

        var parent = Path.Combine(_root, "optional-exact-open-existing-parent");
        var displacedParent = parent + ".displaced";
        OwnerOnlyPath.EnsureDirectory(parent);
        var path = Path.Combine(parent, "payload.bin");
        OwnerOnlyTestFile.WriteAllText(path, "expected");

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.OpenFileIfExists(
                path,
                new OwnerOnlyPathTestHooks
                {
                    AfterFinalInspection = _ =>
                    {
                        Directory.Move(parent, displacedParent);
                        OwnerOnlyPath.EnsureDirectory(parent);
                        OwnerOnlyTestFile.WriteAllText(path, "replacement");
                    },
                }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal("expected", File.ReadAllText(Path.Combine(displacedParent, "payload.bin")));
        Assert.Equal("replacement", File.ReadAllText(path));
    }

    [Fact]
    public void Handle_only_validation_accepts_the_opened_snapshot_after_path_replacement()
    {
        var directory = Path.Combine(_root, "handle-only-snapshot");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        var displaced = path + ".opened";
        OwnerOnlyTestFile.WriteAllText(path, "snapshot");
        using var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var identity = OwnerOnlyPath.CaptureFile(stream);

        File.Move(path, displaced);
        OwnerOnlyTestFile.WriteAllText(path, "replacement");

        OwnerOnlyPath.ValidateFileHandle(stream, identity);
        Assert.Equal("snapshot", File.ReadAllText(displaced));
        Assert.Equal("replacement", File.ReadAllText(path));
        var pathFailure = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.ValidateFile(stream, identity));
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, pathFailure.Failure);
    }

    [Fact]
    public void Strict_delete_fails_when_expected_file_is_missing()
    {
        var directory = Path.Combine(_root, "strict-delete-missing");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        LocalPathIdentity identity;
        using (var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("expected"u8);
            identity = OwnerOnlyPath.CaptureFile(stream);
        }

        File.Delete(path);

        var failure = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.DeleteFileStrict(path, identity));
        Assert.Equal(LocalPathSecurityFailure.Missing, failure.Failure);
    }

    [Fact]
    public void Strict_delete_refuses_and_preserves_a_replacement()
    {
        var directory = Path.Combine(_root, "strict-delete-replacement");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        var displaced = path + ".expected";
        LocalPathIdentity identity;
        using (var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("expected"u8);
            identity = OwnerOnlyPath.CaptureFile(stream);
        }

        File.Move(path, displaced);
        OwnerOnlyTestFile.WriteAllText(path, "replacement");
        var replacementIdentity = OwnerOnlyPath.CaptureFile(path);

        var failure = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.DeleteFileStrict(path, identity));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        OwnerOnlyPath.ValidateFile(path, replacementIdentity);
        Assert.Equal("replacement", File.ReadAllText(path));
        OwnerOnlyPath.ValidateFile(displaced, identity);
        Assert.Equal("expected", File.ReadAllText(displaced));
    }

    [Fact]
    public void Strict_delete_reports_missing_when_the_target_vanishes_before_the_quarantine_open()
    {
        var directory = Path.Combine(_root, "strict-delete-vanished-at-open");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        LocalPathIdentity identity;
        using (var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("expected"u8);
            identity = OwnerOnlyPath.CaptureFile(stream);
        }

        // 检查与 quarantine 打开之间，合法竞争者完成了同一删除：这是 missing，不是 identity changed。
        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.DeleteFile(
                path,
                identity,
                new OwnerOnlyPathTestHooks { BeforeDeleteLinearization = File.Delete },
                requirePresent: true));

        Assert.Equal(LocalPathSecurityFailure.Missing, failure.Failure);
    }

    [Fact]
    public void Delete_file_is_a_no_op_when_the_target_vanishes_before_the_quarantine_open()
    {
        var directory = Path.Combine(_root, "delete-vanished-at-open");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        LocalPathIdentity identity;
        using (var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("expected"u8);
            identity = OwnerOnlyPath.CaptureFile(stream);
        }

        OwnerOnlyPath.DeleteFile(
            path,
            identity,
            new OwnerOnlyPathTestHooks { BeforeDeleteLinearization = File.Delete });

        Assert.False(File.Exists(path));
    }

    [SkippableFact]
    public void Delete_file_reports_an_external_hold_as_transient_contention_not_a_security_failure()
    {
        // POSIX 的 rename 不被 FileShare 阻挡：占用语义只在 Windows deny-delete sharing 下存在。
        Skip.IfNot(OperatingSystem.IsWindows(), "需要真实 Windows deny-delete sharing。");
        var directory = Path.Combine(_root, "delete-external-hold");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        LocalPathIdentity identity;
        using (var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("expected"u8);
            identity = OwnerOnlyPath.CaptureFile(stream);
        }

        // 外部持有者（索引器/杀毒软件）只给 FileShare.Read：占用是瞬时状态，不是 identity 变化。
        var holder = OwnerOnlyPath.OpenReadOnlyFile(path, FileShare.Read);
        try
        {
            var failure = Assert.ThrowsAny<IOException>(() => OwnerOnlyPath.DeleteFile(path, identity));
            Assert.IsNotType<LocalPathSecurityException>(failure);
            OwnerOnlyPath.ValidateFile(path, identity);
        }
        finally
        {
            holder.Dispose();
        }

        // 持有者释放后，同一次删除仍然可以完成。
        OwnerOnlyPath.DeleteFile(path, identity);
        Assert.False(File.Exists(path));
    }

    [SkippableFact]
    public void Delete_file_fails_closed_when_quarantine_disappears_after_the_move()
    {
        // Windows exact rename handle 不共享 delete，无法搬走 quarantine；此处验证 POSIX 观察窗口。
        Skip.If(OperatingSystem.IsWindows(), "Windows exact handle 阻止 quarantine 被搬走。");
        var directory = Path.Combine(_root, "delete-quarantine-vanished");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        LocalPathIdentity identity;
        using (var stream = OwnerOnlyPath.OpenFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write("expected"u8);
            identity = OwnerOnlyPath.CaptureFile(stream);
        }

        string? displaced = null;
        var failure = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.DeleteFile(
            path,
            identity,
            new OwnerOnlyPathTestHooks
            {
                AfterDeleteQuarantineMove = (_, quarantine) =>
                {
                    displaced = quarantine + ".displaced";
                    File.Move(quarantine, displaced);
                },
            },
            requirePresent: true));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.IsAssignableFrom<Exception>(failure.Data["Longe.LocalStorage.QuarantineRestoreFailure"]);
        Assert.False(File.Exists(path));
        Assert.NotNull(displaced);
        OwnerOnlyPath.ValidateFile(displaced, identity);
        Assert.Equal("expected", File.ReadAllText(displaced));
    }

    [Fact]
    public void Delete_file_refuses_a_same_owner_replacement_before_quarantine_linearization()
    {
        var directory = Path.Combine(_root, "delete-file-quarantine-linearization");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        var displacedExpected = path + ".expected";
        LocalPathIdentity expectedIdentity;
        using (var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("expected"u8);
            expectedIdentity = OwnerOnlyPath.CaptureFile(stream);
        }

        LocalPathIdentity? winnerIdentity = null;
        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.DeleteFile(
                path,
                expectedIdentity,
                new OwnerOnlyPathTestHooks
                {
                    BeforeDeleteLinearization = destination =>
                    {
                        File.Move(destination, displacedExpected);
                        using var winner = OwnerOnlyPath.OpenFile(
                            destination,
                            FileMode.CreateNew,
                            FileAccess.Write,
                            FileShare.None);
                        winner.Write("winner"u8);
                        winnerIdentity = OwnerOnlyPath.CaptureFile(winner);
                    },
                }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.NotNull(winnerIdentity);
        OwnerOnlyPath.ValidateFile(path, winnerIdentity);
        Assert.Equal("winner", File.ReadAllText(path));
        Assert.Equal("expected", File.ReadAllText(displacedExpected));
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory, ".longe-delete-*"));
    }

    [Fact]
    public void Delete_file_restore_is_no_replace_when_a_second_winner_arrives()
    {
        var directory = Path.Combine(_root, "delete-file-restore-gap");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        var displacedExpected = path + ".expected";
        LocalPathIdentity expectedIdentity;
        using (var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("expected"u8);
            expectedIdentity = OwnerOnlyPath.CaptureFile(stream);
        }

        LocalPathIdentity? firstWinnerIdentity = null;
        LocalPathIdentity? secondWinnerIdentity = null;
        string? quarantine = null;
        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.DeleteFile(
                path,
                expectedIdentity,
                new OwnerOnlyPathTestHooks
                {
                    BeforeDeleteLinearization = destination =>
                    {
                        File.Move(destination, displacedExpected);
                        using var winner = OwnerOnlyPath.OpenFile(
                            destination,
                            FileMode.CreateNew,
                            FileAccess.Write,
                            FileShare.None);
                        winner.Write("first-winner"u8);
                        firstWinnerIdentity = OwnerOnlyPath.CaptureFile(winner);
                    },
                    AfterDeleteQuarantineMove = (destination, quarantined) =>
                    {
                        quarantine = quarantined;
                        using var winner = OwnerOnlyPath.OpenFile(
                            destination,
                            FileMode.CreateNew,
                            FileAccess.Write,
                            FileShare.None);
                        winner.Write("second-winner"u8);
                        secondWinnerIdentity = OwnerOnlyPath.CaptureFile(winner);
                    },
                }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.IsAssignableFrom<Exception>(
            failure.Data["Longe.LocalStorage.QuarantineRestoreFailure"]);
        Assert.NotNull(secondWinnerIdentity);
        OwnerOnlyPath.ValidateFile(path, secondWinnerIdentity);
        Assert.Equal("second-winner", File.ReadAllText(path));
        Assert.NotNull(quarantine);
        Assert.NotNull(firstWinnerIdentity);
        OwnerOnlyPath.ValidateFile(quarantine, firstWinnerIdentity);
        Assert.Equal("first-winner", File.ReadAllText(quarantine));
        Assert.Equal("expected", File.ReadAllText(displacedExpected));
        Assert.Single(Directory.EnumerateFileSystemEntries(directory, ".longe-delete-*"));
    }

    [Fact]
    public void Unix_cleanup_fails_closed_for_an_observed_quarantine_identity_change()
    {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "delete-file-observed-quarantine-change");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        LocalPathIdentity expectedIdentity;
        using (var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("expected"u8);
            expectedIdentity = OwnerOnlyPath.CaptureFile(stream);
        }

        string? quarantine = null;
        string? displacedExpected = null;
        LocalPathIdentity? replacementIdentity = null;
        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.DeleteFile(
                path,
                expectedIdentity,
                new OwnerOnlyPathTestHooks
                {
                    BeforeDeleteQuarantineCleanup = (_, quarantined) =>
                    {
                        quarantine = quarantined;
                        displacedExpected = quarantined + ".expected";
                        File.Move(quarantined, displacedExpected);
                        using var replacement = OwnerOnlyPath.OpenFile(
                            quarantined,
                            FileMode.CreateNew,
                            FileAccess.Write,
                            FileShare.None);
                        replacement.Write("replacement"u8);
                        replacementIdentity = OwnerOnlyPath.CaptureFile(replacement);
                    },
                }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.False(File.Exists(path));
        Assert.NotNull(quarantine);
        Assert.NotNull(replacementIdentity);
        OwnerOnlyPath.ValidateFile(quarantine, replacementIdentity);
        Assert.Equal("replacement", File.ReadAllText(quarantine));
        Assert.NotNull(displacedExpected);
        OwnerOnlyPath.ValidateFile(displacedExpected, expectedIdentity);
        Assert.Equal("expected", File.ReadAllText(displacedExpected));
    }

    [Fact]
    public void Unix_restore_refuses_an_observed_quarantine_identity_change()
    {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "delete-file-replaced-quarantine-restore");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        LocalPathIdentity expectedIdentity;
        using (var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("expected"u8);
            expectedIdentity = OwnerOnlyPath.CaptureFile(stream);
        }

        var primary = new InvalidOperationException("synthetic quarantine cleanup failure");
        string? quarantine = null;
        string? displacedExpected = null;
        LocalPathIdentity? replacementIdentity = null;
        var failure = Assert.Throws<InvalidOperationException>(() =>
            OwnerOnlyPath.DeleteFile(
                path,
                expectedIdentity,
                new OwnerOnlyPathTestHooks
                {
                    BeforeDeleteQuarantineCleanup = (_, quarantined) =>
                    {
                        quarantine = quarantined;
                        displacedExpected = quarantined + ".expected";
                        File.Move(quarantined, displacedExpected);
                        using var replacement = OwnerOnlyPath.OpenFile(
                            quarantined,
                            FileMode.CreateNew,
                            FileAccess.Write,
                            FileShare.None);
                        replacement.Write("replacement"u8);
                        replacementIdentity = OwnerOnlyPath.CaptureFile(replacement);
                        throw primary;
                    },
                }));

        Assert.Same(primary, failure);
        Assert.IsAssignableFrom<Exception>(
            failure.Data["Longe.LocalStorage.QuarantineRestoreFailure"]);
        Assert.False(File.Exists(path));
        Assert.NotNull(quarantine);
        Assert.NotNull(replacementIdentity);
        OwnerOnlyPath.ValidateFile(quarantine, replacementIdentity);
        Assert.Equal("replacement", File.ReadAllText(quarantine));
        Assert.NotNull(displacedExpected);
        OwnerOnlyPath.ValidateFile(displacedExpected, expectedIdentity);
        Assert.Equal("expected", File.ReadAllText(displacedExpected));
    }

    [Fact]
    public void Windows_delete_file_blocks_quarantine_relocation_before_handle_disposition()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "delete-file-quarantine-handle-lock");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "payload.bin");
        var displaced = Path.Combine(directory, "relocated.bin");
        LocalPathIdentity expectedIdentity;
        using (var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("expected"u8);
            expectedIdentity = OwnerOnlyPath.CaptureFile(stream);
        }

        Assert.ThrowsAny<IOException>(() =>
            OwnerOnlyPath.DeleteFile(
                path,
                expectedIdentity,
                new OwnerOnlyPathTestHooks
                {
                    BeforeDeleteQuarantineCleanup = (_, quarantined) =>
                        File.Move(quarantined, displaced),
                }));

        OwnerOnlyPath.ValidateFile(path, expectedIdentity);
        Assert.Equal("expected", File.ReadAllText(path));
        Assert.False(File.Exists(displaced));
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory, ".longe-delete-*"));
    }

    [Fact]
    public void Unix_create_and_reopen_use_exact_owner_only_modes()
    {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "private");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "value.bin");
        using (OwnerOnlyPath.OpenFile(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
        }

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(directory));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(path));

        File.SetUnixFileMode(
            directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

        OwnerOnlyPath.EnsureDirectory(directory);
        OwnerOnlyPath.ValidateFile(path);

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(directory));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(path));
    }

    [Fact]
    public void Unix_first_creation_of_nested_directories_uses_exact_owner_only_modes()
    {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "nested", "leaf");
        OwnerOnlyPath.EnsureDirectory(directory);

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.Combine(_root, "nested")));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(directory));

        var path = Path.Combine(directory, "secret.bin");
        using (OwnerOnlyPath.OpenFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(path));
    }

    [Fact]
    public void Non_sensitive_open_preserves_existing_parent_permissions()
    {
        var directory = Path.Combine(_root, "ordinary-parent");
        OwnerOnlyPath.EnsureDirectory(directory);
        var expectedPermissions = WidenDirectoryAndCapturePermissions(directory);
        var path = Path.Combine(directory, "ordinary.bin");

        using (OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            FileOptions.None,
            tightenPermissions: false))
        {
        }

        Assert.Equal(expectedPermissions, CaptureDirectoryPermissions(directory));
        if (OperatingSystem.IsWindows())
        {
            AssertOwnerOnly(new FileInfo(path).GetAccessControl(), directory: false);
        }
        else
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(path));
        }
    }

    [Fact]
    public void Unix_non_sensitive_first_creation_is_normalized_to_0600()
    {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "ordinary-restrictive-create");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "ordinary.bin");

        using (OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            FileOptions.None,
            tightenPermissions: false))
        {
        }

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(path));
    }

    [Fact]
    public void Created_directory_identity_swap_before_normalization_is_rejected()
    {
        var directory = Path.Combine(_root, "created-swap");
        var displaced = directory + ".displaced";

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.EnsureDirectory(
                directory,
                tightenExisting: true,
                new OwnerOnlyPathTestHooks
                {
                    BeforeCreatedDirectoryNormalization = created =>
                    {
                        Directory.Move(created, displaced);
                        OwnerOnlyPath.EnsureDirectory(created);
                    },
                }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.True(Directory.Exists(directory));
        Assert.True(Directory.Exists(displaced));
    }

    [Fact]
    public void Unix_masked_created_directory_swap_does_not_chmod_the_replacement()
    {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "masked-created-swap");
        var displaced = directory + ".displaced";
        var replacementMode = UnixFileMode.UserRead | UnixFileMode.UserExecute;

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.EnsureDirectory(
                directory,
                tightenExisting: true,
                new OwnerOnlyPathTestHooks
                {
                    AfterDirectoryCreate = created =>
                        SetUnixMode(created, UnixFileMode.None),
                    BeforeCreatedDirectoryNormalization = created =>
                    {
                        // 顶替模拟本身要可移植：0000 的目录在 macOS 上无法被
                        // Directory.Move 读走（rename 只需父目录写权限，但实现会先读源目录）。
                        // 先把源放开到可遍历，移走后立刻恢复 0000——捕获的身份快照仍然成立，
                        // 断言针对的是**replacement** 的模式不被产品改动。
                        SetUnixMode(
                            created,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        Directory.Move(created, displaced);
                        SetUnixMode(displaced, UnixFileMode.None);
                        Directory.CreateDirectory(created);
                        SetUnixMode(created, replacementMode);
                    },
                }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal(replacementMode, File.GetUnixFileMode(directory));
    }

    [Fact]
    public void Unix_masked_created_directory_parent_swap_does_not_chmod_the_replacement_child()
    {
        if (OperatingSystem.IsWindows()) return;

        var parent = Path.Combine(_root, "masked-parent-swap");
        OwnerOnlyPath.EnsureDirectory(parent);
        var directory = Path.Combine(parent, "child");
        var displacedParent = parent + ".displaced";
        var replacementMode = UnixFileMode.UserRead | UnixFileMode.UserExecute;

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.EnsureDirectory(
                directory,
                tightenExisting: true,
                new OwnerOnlyPathTestHooks
                {
                    AfterDirectoryCreate = created =>
                        SetUnixMode(created, UnixFileMode.None),
                    BeforeCreatedDirectoryNormalization = created =>
                    {
                        Directory.Move(parent, displacedParent);
                        OwnerOnlyPath.EnsureDirectory(parent);
                        OwnerOnlyPath.EnsureDirectory(created);
                        SetUnixMode(created, replacementMode);
                    },
                }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal(replacementMode, File.GetUnixFileMode(directory));
    }

    [Fact]
    public void Unix_created_directory_normalization_rejects_an_in_place_parent_mode_change()
    {
        if (OperatingSystem.IsWindows()) return;

        var parent = Path.Combine(_root, "normalization-parent-mode");
        OwnerOnlyPath.EnsureDirectory(parent);
        var directory = Path.Combine(parent, "child");

        try
        {
            var failure = Assert.Throws<LocalPathSecurityException>(() =>
                OwnerOnlyPath.EnsureDirectory(
                    directory,
                    tightenExisting: true,
                    new OwnerOnlyPathTestHooks
                    {
                        AfterDirectoryCreate = created =>
                            SetUnixMode(created, UnixFileMode.None),
                        BeforeCreatedDirectoryNormalization = _ =>
                            SetUnixMode(
                                parent,
                                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute),
                    }));

            Assert.Equal(LocalPathSecurityFailure.Permissions, failure.Failure);
        }
        finally
        {
            SetUnixMode(
                parent,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (Directory.Exists(directory))
            {
                SetUnixMode(
                    directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Fact]
    public void Windows_created_directory_normalization_rejects_an_in_place_parent_dacl_change()
    {
        if (!OperatingSystem.IsWindows()) return;

        var parent = Path.Combine(_root, "normalization-parent-dacl");
        OwnerOnlyPath.EnsureDirectory(parent);
        var directory = Path.Combine(parent, "child");

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.EnsureDirectory(
                directory,
                tightenExisting: true,
                new OwnerOnlyPathTestHooks
                {
                    BeforeCreatedDirectoryNormalization = _ =>
                        GrantWindowsDirectoryReplacementAuthority(parent),
                }));

        Assert.Equal(LocalPathSecurityFailure.Permissions, failure.Failure);
        AssertOwnerOnly(new DirectoryInfo(directory).GetAccessControl(), directory: true);
    }

    [SkippableFact]
    public void Linux_restrictive_creation_normalization_never_chmods_a_symlink_target()
    {
        if (!OperatingSystem.IsLinux()) throw new SkipException("Linux 受限目录创建与符号链接保护。");

        var outside = Path.Combine(_root, "normalization-outside");
        OwnerOnlyPath.EnsureDirectory(outside);
        var outsideMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        File.SetUnixFileMode(outside, outsideMode);
        var directory = Path.Combine(_root, "normalization-link");
        var displaced = directory + ".displaced";

        try
        {
            Assert.ThrowsAny<IOException>(() =>
                OwnerOnlyPath.EnsureDirectory(
                    directory,
                    tightenExisting: true,
                    new OwnerOnlyPathTestHooks
                    {
                        AfterDirectoryCreate = created =>
                            SetUnixMode(created, UnixFileMode.None),
                        BeforeCreatedDirectoryNormalization = created =>
                        {
                            Directory.Move(created, displaced);
                            Directory.CreateSymbolicLink(created, outside);
                        },
                    }));

            Assert.Equal(outsideMode, File.GetUnixFileMode(outside));
        }
        finally
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            {
                File.Delete(directory);
            }

            if (Directory.Exists(displaced))
            {
                File.SetUnixFileMode(
                    displaced,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            File.SetUnixFileMode(
                outside,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [SkippableFact]
    public void Linux_restrictive_creation_checks_procfd_authority_on_older_kernels()
    {
        if (!OperatingSystem.IsLinux()) throw new SkipException("Linux procfs 兼容路径。");

        var directory = Path.Combine(_root, "linux-procfd-fallback");
        LocalEntry? restricted = null;
        LocalEntry Create(string path, bool forceFallback) =>
            OwnerOnlyPath.EnsureDirectory(path, tightenExisting: true, new OwnerOnlyPathTestHooks
            {
                AfterDirectoryCreate = child =>
                {
                    SetUnixMode(child, UnixFileMode.None);
                    restricted = PathSecurity.Inspect(child);
                },
                ForceLinuxProcFdChmodFallback = forceFallback,
            });

        void CheckNormalized(string path, LocalEntry created)
        {
            Assert.NotNull(restricted);
            Assert.True(restricted.SameObject(created));
            Assert.Equal(UnixFileMode.None, restricted.UnixMode);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, created.UnixMode);
            Assert.Equal(created, PathSecurity.Inspect(path));
        }

        // D-20. The ordinary exact-handle path must still work on this kernel.
        var native = Path.Combine(_root, "linux-native");
        CheckNormalized(native, Create(native, false));
        restricted = null;
        if (UnixPathSecurity.Inspect("/proc").Owner == "65534"
            && UnixPathSecurity.Inspect("/proc/self").Owner == "65534")
        {
            // Unmapped root in a user namespace. The forced fallback must refuse the untrusted link.
            try
            {
                var failure = Assert.Throws<LocalPathSecurityException>(() => Create(directory, true));
                Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
                Assert.EndsWith("/proc/self", failure.Message);
                Assert.NotNull(restricted);
                Assert.Equal(UnixFileMode.None, restricted.UnixMode);
                Assert.Equal(restricted, PathSecurity.Inspect(directory));
                output.WriteLine("unmapped-proc-refused");
            }
            finally
            {
                if (restricted?.SameObject(PathSecurity.Inspect(directory)) == true)
                    Directory.Delete(directory);
            }
            return;
        }
        CheckNormalized(directory, Create(directory, true));
        output.WriteLine("trusted-proc-normalized");
    }

    [Fact]
    public void Open_file_rejects_inheritable_handles_before_creating_the_parent()
    {
        var parent = Path.Combine(_root, "inheritable-parent");
        var path = Path.Combine(parent, "value.bin");

        Assert.Throws<ArgumentOutOfRangeException>(() => OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Inheritable));

        Assert.False(Directory.Exists(parent));
    }

    [Fact]
    public void Open_file_rejects_delete_on_close_before_creating_the_parent()
    {
        var parent = Path.Combine(_root, "delete-on-close-parent");
        var path = Path.Combine(parent, "value.bin");

        Assert.Throws<ArgumentOutOfRangeException>(() => OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            FileOptions.DeleteOnClose));

        Assert.False(Directory.Exists(parent));
    }

    [Fact]
    public void Unix_missing_directory_below_a_trusted_system_temp_directory_is_created_owner_only()
    {
        if (OperatingSystem.IsWindows()) return;

        var systemTemp = OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp";
        var directory = Path.Combine(systemTemp, "longe-owner-system-temp-" + Guid.NewGuid().ToString("N"));
        try
        {
            OwnerOnlyPath.EnsureDirectory(directory);

            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(directory));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory);
            }
        }
    }

    [SkippableFact]
    public void MacOS_missing_directory_below_the_trusted_tmp_symlink_is_created_owner_only()
    {
        if (!OperatingSystem.IsMacOS()) throw new SkipException("macOS 受信 /tmp 符号链接。");

        var directory = Path.Combine("/tmp", "longe-owner-tmp-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            OwnerOnlyPath.EnsureDirectory(directory);

            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(directory));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory);
            }
        }
    }

    [Fact]
    public void Existing_symlink_and_unexpected_type_fail_closed()
    {
        var directory = Path.Combine(_root, "private");
        OwnerOnlyPath.EnsureDirectory(directory);
        var outside = Path.Combine(_root, "outside.bin");
        OwnerOnlyTestFile.WriteAllText(outside, "outside");
        var link = Path.Combine(directory, "link.bin");
        File.CreateSymbolicLink(link, outside);

        var reparse = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.ValidateFile(link));
        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, reparse.Failure);
        var type = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.ValidateFile(directory));
        Assert.Equal(LocalPathSecurityFailure.UnexpectedType, type.Failure);
        Assert.Equal("outside", File.ReadAllText(outside));
    }

    [Fact]
    public void Intermediate_symlink_is_rejected_before_creating_an_outside_file()
    {
        var boundary = Path.Combine(_root, "boundary");
        var outside = Path.Combine(_root, "outside");
        var outsideChild = Path.Combine(outside, "child");
        OwnerOnlyPath.EnsureDirectory(boundary);
        OwnerOnlyPath.EnsureDirectory(outsideChild);
        var link = Path.Combine(boundary, "link");
        Directory.CreateSymbolicLink(link, outside);
        var escaped = Path.Combine(link, "child", "secret.bin");

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
        {
            using var unexpected = OwnerOnlyPath.OpenFile(
                escaped,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None);
        });

        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
        Assert.False(File.Exists(Path.Combine(outsideChild, "secret.bin")));
    }

    [Fact]
    public void Unix_world_writable_intermediate_directory_fails_closed()
    {
        if (OperatingSystem.IsWindows()) return;

        var boundary = Path.Combine(_root, "writable-boundary");
        var privateDirectory = Path.Combine(boundary, "private");
        Directory.CreateDirectory(boundary);
        File.SetUnixFileMode(
            boundary,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        Directory.CreateDirectory(privateDirectory);
        File.SetUnixFileMode(
            privateDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateDirectory(privateDirectory));

        Assert.Equal(LocalPathSecurityFailure.Permissions, failure.Failure);
    }

    [Fact]
    public void Optional_missing_file_still_rejects_an_intermediate_symlink()
    {
        var boundary = Path.Combine(_root, "optional-file-boundary");
        var outside = Path.Combine(_root, "optional-file-outside");
        OwnerOnlyPath.EnsureDirectory(boundary);
        OwnerOnlyPath.EnsureDirectory(outside);
        var link = Path.Combine(boundary, "link");
        Directory.CreateSymbolicLink(link, outside);

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateFileIfExists(Path.Combine(link, "missing.bin")));

        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
    }

    [Fact]
    public void Optional_missing_directory_still_rejects_an_intermediate_symlink()
    {
        var boundary = Path.Combine(_root, "optional-directory-boundary");
        var outside = Path.Combine(_root, "optional-directory-outside");
        OwnerOnlyPath.EnsureDirectory(boundary);
        OwnerOnlyPath.EnsureDirectory(outside);
        var link = Path.Combine(boundary, "link");
        Directory.CreateSymbolicLink(link, outside);

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateDirectoryIfExists(Path.Combine(link, "missing")));

        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
    }

    [Fact]
    public void Captured_file_identity_survives_rename_and_rejects_a_replacement()
    {
        var directory = Path.Combine(_root, "private");
        OwnerOnlyPath.EnsureDirectory(directory);
        var staging = Path.Combine(directory, "staging.bin");
        using (OwnerOnlyPath.OpenFile(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }

        var identity = OwnerOnlyPath.CaptureFile(staging);
        var target = Path.Combine(directory, "target.bin");
        File.Move(staging, target);
        OwnerOnlyPath.ValidateFile(target, identity);

        File.Move(target, staging);
        using (OwnerOnlyPath.OpenFile(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }

        var failure = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.ValidateFile(target, identity));
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
    }

    [Fact]
    public void File_identity_capture_rejects_a_post_validation_replacement()
    {
        var directory = Path.Combine(_root, "capture-file-race");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "value.bin");
        using (OwnerOnlyPath.OpenFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }

        var displaced = path + ".displaced";
        var failure = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.CaptureFile(
            path,
            tightenPermissions: true,
            new OwnerOnlyPathTestHooks
            {
                AfterIdentityValidation = destination =>
                {
                    File.Move(destination, displaced);
                    using var replacement = OwnerOnlyPath.OpenFile(
                        destination,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None);
                },
            }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
    }

    [Fact]
    public void Directory_identity_capture_rejects_a_post_validation_replacement()
    {
        var directory = Path.Combine(_root, "capture-directory-race");
        OwnerOnlyPath.EnsureDirectory(directory);
        var displaced = directory + ".displaced";

        var failure = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.CaptureDirectory(
            directory,
            tightenPermissions: true,
            new OwnerOnlyPathTestHooks
            {
                AfterIdentityValidation = destination =>
                {
                    Directory.Move(destination, displaced);
                    OwnerOnlyPath.EnsureDirectory(destination);
                },
            }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
    }

    [Fact]
    public void Open_or_create_rejects_a_regular_file_that_races_the_missing_inspection()
    {
        var directory = Path.Combine(_root, "private");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "raced.bin");

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
        {
            using var unexpected = OwnerOnlyPath.OpenFile(
                path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                FileOptions.None,
                new OwnerOnlyPathTestHooks
                {
                    AfterInitialInspection = destination =>
                    {
                        using var raced = OwnerOnlyPath.OpenFile(
                            destination,
                            FileMode.CreateNew,
                            FileAccess.Write,
                            FileShare.None);
                        raced.Write("raced"u8);
                    },
                });
        });

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal("raced", File.ReadAllText(path));
    }

    [Fact]
    public void Existing_directory_tightening_does_not_mutate_a_replacement()
    {
        var directory = Path.Combine(_root, "directory-tighten-race");
        var displaced = directory + ".displaced";
        OwnerOnlyPath.EnsureDirectory(directory);
        string? replacementPermissions = null;

        var failure = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.ValidateDirectory(
            directory,
            tightenPermissions: true,
            new OwnerOnlyPathTestHooks
            {
                BeforeDirectoryTighten = destination =>
                {
                    Directory.Move(destination, displaced);
                    Directory.CreateDirectory(destination);
                    replacementPermissions = WidenDirectoryAndCapturePermissions(destination);
                },
            }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal(replacementPermissions, CaptureDirectoryPermissions(directory));
    }

    [Fact]
    public void Truncate_rejects_a_symlink_race_without_truncating_its_target()
    {
        var directory = Path.Combine(_root, "truncate-race");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "value.bin");
        var outside = Path.Combine(_root, "outside.bin");
        OwnerOnlyTestFile.WriteAllText(outside, "outside");

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
        {
            using var unexpected = OwnerOnlyPath.OpenFile(
                path,
                FileMode.Truncate,
                FileAccess.Write,
                FileShare.None,
                FileOptions.None,
                new OwnerOnlyPathTestHooks
                {
                    AfterInitialInspection = destination => File.CreateSymbolicLink(destination, outside),
                });
        });

        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
        Assert.Equal("outside", File.ReadAllText(outside));
    }

    [Fact]
    public async Task Unix_open_rejects_a_fifo_race_without_blocking()
    {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "fifo-race");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "value.bin");
        using (OwnerOnlyPath.OpenFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }

        var displaced = path + ".displaced";
        var pending = Task.Run(() => Record.Exception(() =>
        {
            using var unexpected = OwnerOnlyPath.OpenFile(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None,
                FileOptions.None,
                new OwnerOnlyPathTestHooks
                {
                    AfterInitialInspection = destination =>
                    {
                        File.Move(destination, displaced);
                        Assert.Equal(0, MakeFifo(destination, 0x180));
                    },
                });
        }));

        var failure = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        var security = Assert.IsType<LocalPathSecurityException>(failure);
        Assert.Equal(LocalPathSecurityFailure.UnexpectedType, security.Failure);
    }

    [Fact]
    public void Unix_wrong_owner_fails_closed_on_privileged_runner()
    {
        if (OperatingSystem.IsWindows() || GetEffectiveUserId() != 0) return;

        var directory = Path.Combine(_root, "private");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "foreign.bin");
        File.WriteAllText(path, "foreign");
        Assert.Equal(0, ChangeOwner(path, 65534, 65534));

        var failure = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.ValidateFile(path));
        Assert.Equal(LocalPathSecurityFailure.WrongOwner, failure.Failure);

        var foreignDirectory = Path.Combine(directory, "foreign-directory");
        OwnerOnlyPath.EnsureDirectory(foreignDirectory);
        Assert.Equal(0, ChangeOwner(foreignDirectory, 65534, 65534));
        failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateDirectory(foreignDirectory));
        Assert.Equal(LocalPathSecurityFailure.WrongOwner, failure.Failure);
        failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateDirectory(foreignDirectory, tightenPermissions: false));
        Assert.Equal(LocalPathSecurityFailure.WrongOwner, failure.Failure);

        var foreignBoundary = Path.Combine(directory, "foreign-boundary");
        Directory.CreateDirectory(foreignBoundary);
        File.SetUnixFileMode(
            foreignBoundary,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        Assert.Equal(0, ChangeOwner(foreignBoundary, 65534, 65534));
        var protectedChild = Path.Combine(foreignBoundary, "protected-child");
        Directory.CreateDirectory(protectedChild);
        File.SetUnixFileMode(
            protectedChild,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateDirectory(protectedChild));
        Assert.Equal(LocalPathSecurityFailure.WrongOwner, failure.Failure);

        if (!string.Equals(
                Environment.GetEnvironmentVariable("LONGE_PRIVILEGED_OWNER_TESTS"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        File.SetUnixFileMode(
            _root,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var untrustedOuter = Path.Combine(_root, "untrusted-outer");
        Directory.CreateDirectory(untrustedOuter);
        File.SetUnixFileMode(
            untrustedOuter,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        Assert.Equal(0, ChangeOwner(untrustedOuter, 65533, 65533));
        var trustedRootChild = Path.Combine(untrustedOuter, "trusted-root");
        Directory.CreateDirectory(trustedRootChild);
        File.SetUnixFileMode(
            trustedRootChild,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var ownerOnlyGrandchild = Path.Combine(trustedRootChild, "owner-only");
        Directory.CreateDirectory(ownerOnlyGrandchild);
        File.SetUnixFileMode(
            ownerOnlyGrandchild,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal(0, ChangeOwner(ownerOnlyGrandchild, 65534, 65534));
        var trustedLink = Path.Combine(_root, "trusted-root-link");
        Directory.CreateSymbolicLink(trustedLink, trustedRootChild);

        Exception? nestedBoundaryFailure;
        Exception? linkedBoundaryFailure;
        var restoreResult = -1;
        Assert.Equal(0, SetEffectiveUserId(65534));
        try
        {
            nestedBoundaryFailure = Record.Exception(() =>
                OwnerOnlyPath.ValidateDirectory(ownerOnlyGrandchild));
            linkedBoundaryFailure = Record.Exception(() =>
                OwnerOnlyPath.ValidateDirectory(Path.Combine(trustedLink, "owner-only")));
        }
        finally
        {
            restoreResult = SetEffectiveUserId(0);
        }

        Assert.Equal(0, restoreResult);
        failure = Assert.IsType<LocalPathSecurityException>(nestedBoundaryFailure);
        Assert.Equal(LocalPathSecurityFailure.WrongOwner, failure.Failure);
        failure = Assert.IsType<LocalPathSecurityException>(linkedBoundaryFailure);
        Assert.Equal(LocalPathSecurityFailure.WrongOwner, failure.Failure);
    }

    [Fact]
    public void Windows_create_tighten_and_wrong_owner_use_real_security_descriptors()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "private");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "value.bin");
        using (OwnerOnlyPath.OpenFile(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
        }

        AssertOwnerOnly(new DirectoryInfo(directory).GetAccessControl(), directory: true);
        AssertOwnerOnly(new FileInfo(path).GetAccessControl(), directory: false);

        var directorySecurity = new DirectoryInfo(directory).GetAccessControl();
        directorySecurity.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.FullControl,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(directorySecurity);
        OwnerOnlyPath.EnsureDirectory(directory);
        AssertOwnerOnly(new DirectoryInfo(directory).GetAccessControl(), directory: true);

        var security = new FileInfo(path).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read,
            AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
        OwnerOnlyPath.ValidateFile(path);
        AssertOwnerOnly(new FileInfo(path).GetAccessControl(), directory: false);

        var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User
            ?? throw new InvalidOperationException("current Windows identity has no SID");
        if (identity.Owner is { } tokenOwner && !tokenOwner.Equals(currentUser))
        {
            security = new FileInfo(path).GetAccessControl();
            security.SetOwner(tokenOwner);
            new FileInfo(path).SetAccessControl(security);
            OwnerOnlyPath.ValidateFile(path);
            AssertOnlyCurrentUserAllows(new FileInfo(path).GetAccessControl(), currentUser);
        }

        // 非成员 SID 需要 restore 特权才能指定为 owner，但 owner-eligible 组
        // （token 里带 SE_GROUP_OWNER 的组 SID，如 BUILTIN\Users）无特权也可指派。
        // 两种 token 形状都造一次 foreign owner：指派被拒说明该环境造不出 fixture，
        // 以这条边界收口；成功则照常走下方真实 wrong-owner 校验。
        if (TryEnableRestorePrivilege())
        {
            security = new FileInfo(path).GetAccessControl();
            security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));
            new FileInfo(path).SetAccessControl(security);
        }
        else
        {
            var foreignAcl = new FileInfo(path).GetAccessControl();
            foreignAcl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));
            try
            {
                new FileInfo(path).SetAccessControl(foreignAcl);
            }
            catch (Exception)
            {
                return;
            }
        }

        var failure = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.ValidateFile(path));
        Assert.Equal(LocalPathSecurityFailure.WrongOwner, failure.Failure);

        var foreignDirectory = Path.Combine(directory, "foreign-directory");
        OwnerOnlyPath.EnsureDirectory(foreignDirectory);
        directorySecurity = new DirectoryInfo(foreignDirectory).GetAccessControl();
        directorySecurity.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));
        new DirectoryInfo(foreignDirectory).SetAccessControl(directorySecurity);
        failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateDirectory(foreignDirectory));
        Assert.Equal(LocalPathSecurityFailure.WrongOwner, failure.Failure);
    }

    [Fact]
    public void Windows_network_service_authority_is_only_trusted_at_a_local_volume_root()
    {
        if (!OperatingSystem.IsWindows()) return;

        var networkService = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
        var security = new DirectorySecurity();
        security.SetOwner(networkService);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            networkService,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        var entry = new LocalEntry(
            LocalEntryKind.Directory,
            "synthetic-network-service-directory",
            networkService.Value,
            UnixMode: null,
            security.GetSecurityDescriptorSddlForm(
                AccessControlSections.Owner | AccessControlSections.Access));
        var root = Path.GetPathRoot(AppContext.BaseDirectory)
            ?? throw new InvalidOperationException("test base directory has no volume root");

        WindowsPathSecurity.RequireStableDirectoryAuthority(entry, root);
        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            WindowsPathSecurity.RequireStableDirectoryAuthority(
                entry,
                Path.Combine(root, "ordinary-ancestor")));

        Assert.Equal(LocalPathSecurityFailure.WrongOwner, failure.Failure);
    }

    [Fact]
    public void Windows_permission_comparison_ignores_only_auto_inherited_dacl_provenance()
    {
        var expected = new LocalEntry(
            LocalEntryKind.RegularFile,
            "same-object",
            "same-owner",
            UnixMode: null,
            WindowsSecurity: "D:P(A;;FA;;;SY)");
        var published = expected with { WindowsSecurity = "D:PAI(A;;FA;;;SY)" };

        Assert.True(expected.SamePermissions(published));
    }

    [Fact]
    public void Windows_permission_comparison_preserves_dacl_protection()
    {
        var protectedEntry = new LocalEntry(
            LocalEntryKind.RegularFile,
            "same-object",
            "same-owner",
            UnixMode: null,
            WindowsSecurity: "D:P(A;;FA;;;SY)");
        var inheritedEntry = protectedEntry with { WindowsSecurity = "D:AI(A;;FA;;;SY)" };

        Assert.False(protectedEntry.SamePermissions(inheritedEntry));
    }

    [Fact]
    public void Windows_permission_comparison_rejects_changed_aces()
    {
        var fullControl = new LocalEntry(
            LocalEntryKind.RegularFile,
            "same-object",
            "same-owner",
            UnixMode: null,
            WindowsSecurity: "D:P(A;;FA;;;SY)");
        var readOnly = fullControl with { WindowsSecurity = "D:PAI(A;;FR;;;SY)" };

        Assert.False(fullControl.SamePermissions(readOnly));
    }

    [Fact]
    public void Windows_permission_comparison_ignores_ace_inherited_provenance()
    {
        // Windows File.Replace 会把发布目标的同一 DACL 重新报告为
        // auto-inherited 并把 ACE 标为 inherited：D:(A;;FA;;;SID) →
        // D:AI(A;ID;FA;;;SID)。同一 SID 与同一权限只有 provenance 差异，
        // 不一起归一会让 atomic publish receipt 校验产生假阴性。
        var publishedByReplace = new LocalEntry(
            LocalEntryKind.RegularFile,
            "same-object",
            "same-owner",
            UnixMode: null,
            WindowsSecurity: "D:(A;;FA;;;S-1-5-21-1-2-3-4)");
        var replacedEntry = publishedByReplace with
        {
            WindowsSecurity = "D:AI(A;ID;FA;;;S-1-5-21-1-2-3-4)",
        };

        Assert.True(publishedByReplace.SamePermissions(replacedEntry));
    }

    [Fact]
    public void Windows_permission_comparison_still_rejects_changed_rights_after_ace_normalization()
    {
        var fullControl = new LocalEntry(
            LocalEntryKind.RegularFile,
            "same-object",
            "same-owner",
            UnixMode: null,
            WindowsSecurity: "D:(A;;FA;;;S-1-5-21-1-2-3-4)");
        var readOnlyInherited = fullControl with
        {
            WindowsSecurity = "D:AI(A;ID;FR;;;S-1-5-21-1-2-3-4)",
        };

        Assert.False(fullControl.SamePermissions(readOnlyInherited));
    }

    [Fact]
    public void Windows_permission_comparison_keeps_ace_inherit_propagation_flags()
    {
        // ACE 的 CI/OI/IO/NP 传播标志决定该 ACE 对后代的语义，不是 provenance：
        // 剥 ID 时不得一并剥掉它们。
        var propagating = new LocalEntry(
            LocalEntryKind.Directory,
            "same-object",
            "same-owner",
            UnixMode: null,
            WindowsSecurity: "D:(A;OICI;FA;;;S-1-5-21-1-2-3-4)");
        var nonPropagating = propagating with
        {
            WindowsSecurity = "D:(A;;FA;;;S-1-5-21-1-2-3-4)",
        };

        Assert.False(propagating.SamePermissions(nonPropagating));
        Assert.True(propagating.SamePermissions(propagating with
        {
            WindowsSecurity = "D:AI(A;OICIID;FA;;;S-1-5-21-1-2-3-4)",
        }));
    }

    [Fact]
    public void Windows_permission_comparison_does_not_ignore_sacl_auto_inheritance()
    {
        var autoInheritedSacl = new LocalEntry(
            LocalEntryKind.RegularFile,
            "same-object",
            "same-owner",
            UnixMode: null,
            WindowsSecurity: "D:PS:AI(AU;SA;FA;;;SY)");
        var ordinarySacl = autoInheritedSacl with
        {
            WindowsSecurity = "D:PS:(AU;SA;FA;;;SY)",
        };

        Assert.False(autoInheritedSacl.SamePermissions(ordinarySacl));
    }

    [Fact]
    public void Windows_object_identity_keeps_owner_separate_from_dacl_permissions()
    {
        var original = new LocalEntry(
            LocalEntryKind.RegularFile,
            "same-object",
            "owner-a",
            UnixMode: null,
            WindowsSecurity: "D:P(A;;FA;;;SY)");
        var changedOwner = original with { Owner = "owner-b" };

        Assert.False(original.SameObject(changedOwner));
        Assert.True(original.SamePermissions(changedOwner));
    }

    [Fact]
    public void Windows_exclusive_file_handle_still_binds_to_its_path_identity()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "exclusive");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "value.bin");

        using var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None);
        var identity = OwnerOnlyPath.CaptureFile(stream);

        OwnerOnlyPath.ValidateFile(stream, identity);
    }

    [Fact]
    public void Generated_file_handoff_rejects_an_entry_that_appears_after_missing_capture()
    {
        var directory = Path.Combine(_root, "generated-appeared");
        OwnerOnlyPath.EnsureDirectory(directory);
        var directoryIdentity = OwnerOnlyPath.CaptureDirectory(directory);
        var path = Path.Combine(directory, "native-sidecar.bin");
        var captured = OwnerOnlyPath.CaptureGeneratedFileIfExists(path, directoryIdentity);
        using (OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete))
        {
        }

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateGeneratedFileHandoff(path, captured, directoryIdentity));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
    }

    [Fact]
    public void Generated_file_handoff_rejects_a_replacement_generation()
    {
        var directory = Path.Combine(_root, "generated-replaced");
        OwnerOnlyPath.EnsureDirectory(directory);
        var directoryIdentity = OwnerOnlyPath.CaptureDirectory(directory);
        var path = Path.Combine(directory, "native-sidecar.bin");
        var displaced = path + ".displaced";
        using (OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete))
        {
        }

        var captured = OwnerOnlyPath.CaptureGeneratedFile(path, directoryIdentity);
        File.Move(path, displaced);
        using (OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete))
        {
        }

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateGeneratedFileHandoff(path, captured, directoryIdentity));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
    }

    [Fact]
    public void Generated_file_handoff_accepts_the_captured_generation_disappearing()
    {
        var directory = Path.Combine(_root, "generated-disappeared");
        OwnerOnlyPath.EnsureDirectory(directory);
        var directoryIdentity = OwnerOnlyPath.CaptureDirectory(directory);
        var path = Path.Combine(directory, "native-sidecar.bin");
        var displaced = path + ".displaced";
        using (OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete))
        {
        }

        var captured = OwnerOnlyPath.CaptureGeneratedFile(path, directoryIdentity);
        File.Move(path, displaced);

        OwnerOnlyPath.ValidateGeneratedFileHandoff(path, captured, directoryIdentity);
    }

    [Fact]
    public async Task Windows_async_create_returns_a_path_bound_private_stream()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "async-create");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "value.bin");

        await using var stream = OwnerOnlyPath.OpenFile(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await stream.WriteAsync("value"u8.ToArray());
        var identity = OwnerOnlyPath.CaptureFile(stream);

        Assert.True(stream.IsAsync);
        Assert.Equal(Path.GetFullPath(path), stream.Name);
        OwnerOnlyPath.ValidateFile(stream, identity);
        AssertOwnerOnly(new FileInfo(path).GetAccessControl(), directory: false);
    }

    [Fact]
    public void Windows_generated_file_with_private_user_dacl_is_adopted_to_the_exact_user()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "generated-private");
        OwnerOnlyPath.EnsureDirectory(directory);
        var directoryIdentity = OwnerOnlyPath.CaptureDirectory(directory);
        var path = Path.Combine(directory, "native-sidecar.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User
            ?? throw new InvalidOperationException("current Windows identity has no user SID");
        var tokenOwner = identity.Owner
            ?? throw new InvalidOperationException("current Windows identity has no default owner SID");
        var before = new FileInfo(path).GetAccessControl();

        Assert.Equal(tokenOwner, before.GetOwner(typeof(SecurityIdentifier)));
        AssertOnlyCurrentUserAllows(before, user);

        var adopted = OwnerOnlyPath.CaptureGeneratedFile(path, directoryIdentity);

        OwnerOnlyPath.ValidateFile(path, adopted);
        AssertOwnerOnly(new FileInfo(path).GetAccessControl(), directory: false);
    }

    [Fact]
    public void Windows_permission_equivalence_ignores_auto_inheritance_provenance_only()
    {
        var protectedPermissions = WindowsPermissions("O:SYD:P(A;;FA;;;SY)");
        var protectedAutoInheritedPermissions = protectedPermissions with
        {
            WindowsSecurity = "O:SYD:PAI(A;;FA;;;SY)",
        };
        var unprotectedPermissions = protectedPermissions with
        {
            WindowsSecurity = "O:SYD:AI(A;;FA;;;SY)",
        };

        Assert.True(protectedPermissions.SamePermissions(protectedAutoInheritedPermissions));
        Assert.False(protectedPermissions.SamePermissions(unprotectedPermissions));
    }

    [Fact]
    public void Windows_permission_equivalence_rejects_a_different_descriptor_owner()
    {
        var expected = WindowsPermissions("O:SYD:P(A;;FA;;;SY)");
        var differentOwner = WindowsPermissions("O:BAD:P(A;;FA;;;SY)");

        Assert.False(expected.SamePermissions(differentOwner));
    }

    [Fact]
    public void Windows_permission_equivalence_rejects_a_different_ace()
    {
        var expected = WindowsPermissions("O:SYD:P(A;;FA;;;SY)");
        var differentAce = WindowsPermissions("O:SYD:P(A;;FR;;;SY)");

        Assert.False(expected.SamePermissions(differentAce));
    }

    [Fact]
    public void Windows_generated_file_with_token_owner_and_broad_dacl_fails_without_mutation()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User
            ?? throw new InvalidOperationException("current Windows identity has no user SID");
        var tokenOwner = identity.Owner
            ?? throw new InvalidOperationException("current Windows identity has no default owner SID");
        if (user.Equals(tokenOwner)) return;

        var directory = Path.Combine(_root, "generated-broad");
        OwnerOnlyPath.EnsureDirectory(directory);
        var directoryIdentity = OwnerOnlyPath.CaptureDirectory(directory);
        var path = Path.Combine(directory, "native-sidecar.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        var security = new FileInfo(path).GetAccessControl();
        Assert.Equal(tokenOwner, security.GetOwner(typeof(SecurityIdentifier)));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read,
            AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
        var before = CaptureFilePermissions(path);

        var failure = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.CaptureGeneratedFile(path, directoryIdentity));

        Assert.Equal(LocalPathSecurityFailure.Permissions, failure.Failure);
        Assert.Equal(before, CaptureFilePermissions(path));
    }

    [Fact]
    public void Windows_generated_file_requires_current_user_full_control_before_adoption()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User
            ?? throw new InvalidOperationException("current Windows identity has no user SID");
        var tokenOwner = identity.Owner
            ?? throw new InvalidOperationException("current Windows identity has no default owner SID");
        if (user.Equals(tokenOwner)) return;

        var directory = Path.Combine(_root, "generated-limited");
        OwnerOnlyPath.EnsureDirectory(directory);
        var directoryIdentity = OwnerOnlyPath.CaptureDirectory(directory);
        var path = Path.Combine(directory, "native-sidecar.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        var security = new FileSecurity();
        security.SetOwner(tokenOwner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.ReadAttributes
            | FileSystemRights.ReadPermissions
            | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership,
            AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
        var before = CaptureFilePermissions(path);

        var failure = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.CaptureGeneratedFile(path, directoryIdentity));

        Assert.Equal(LocalPathSecurityFailure.Permissions, failure.Failure);
        Assert.Equal(before, CaptureFilePermissions(path));
    }

    [Fact]
    public void Windows_generated_file_path_swap_fails_before_mutating_either_entry()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = Path.Combine(_root, "generated-race");
        OwnerOnlyPath.EnsureDirectory(directory);
        var directoryIdentity = OwnerOnlyPath.CaptureDirectory(directory);
        var path = Path.Combine(directory, "native-sidecar.bin");
        var displaced = path + ".displaced";
        File.WriteAllBytes(path, [1, 2, 3]);
        string? replacementPermissions = null;

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.CaptureGeneratedFile(
                path,
                directoryIdentity,
                new OwnerOnlyPathTestHooks
                {
                    BeforeGeneratedFileAdoption = destination =>
                    {
                        File.Move(destination, displaced);
                        File.WriteAllBytes(destination, [4, 5, 6]);
                        replacementPermissions = CaptureFilePermissions(destination);
                    },
                }));

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.NotNull(replacementPermissions);
        Assert.Equal(replacementPermissions, CaptureFilePermissions(path));
    }

    [Fact]
    public void Windows_delete_child_grant_on_intermediate_directory_fails_closed()
    {
        if (!OperatingSystem.IsWindows()) return;

        var boundary = Path.Combine(_root, "writable-boundary");
        var privateDirectory = Path.Combine(boundary, "private");
        OwnerOnlyPath.EnsureDirectory(boundary);
        OwnerOnlyPath.EnsureDirectory(privateDirectory);
        var security = new DirectoryInfo(boundary).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.DeleteSubdirectoriesAndFiles,
            AccessControlType.Allow));
        new DirectoryInfo(boundary).SetAccessControl(security);

        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateDirectory(privateDirectory));

        Assert.Equal(LocalPathSecurityFailure.Permissions, failure.Failure);

        var nullDaclBoundary = Path.Combine(_root, "null-dacl-boundary");
        var nullDaclChild = Path.Combine(nullDaclBoundary, "private");
        OwnerOnlyPath.EnsureDirectory(nullDaclBoundary);
        OwnerOnlyPath.EnsureDirectory(nullDaclChild);
        var current = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("current Windows identity has no SID");
        var nullDacl = new DirectorySecurity();
        nullDacl.SetSecurityDescriptorSddlForm(
            $"O:{current.Value}G:{current.Value}D:NO_ACCESS_CONTROL",
            AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
        new DirectoryInfo(nullDaclBoundary).SetAccessControl(nullDacl);

        failure = Assert.Throws<LocalPathSecurityException>(() =>
            OwnerOnlyPath.ValidateDirectory(nullDaclChild));

        Assert.Equal(LocalPathSecurityFailure.Permissions, failure.Failure);
    }

#pragma warning disable CA1416
    private static void SetUnixMode(string path, UnixFileMode mode)
        => File.SetUnixFileMode(path, mode);

    private static void AssertOwnerOnly(FileSystemSecurity security, bool directory)
    {
        var current = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("current Windows identity has no SID");
        Assert.Equal(current, security.GetOwner(typeof(SecurityIdentifier)));
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow)
            .ToArray();
        Assert.NotEmpty(rules);
        Assert.All(rules, rule => Assert.Equal(current, rule.IdentityReference));
        Assert.Contains(rules, rule => directory
            ? (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl
              && (rule.InheritanceFlags & (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit))
              == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)
            : (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl);
    }

    private static void AssertOnlyCurrentUserAllows(
        FileSystemSecurity security,
        SecurityIdentifier current)
    {
        var rules = security.GetAccessRules(
                includeExplicit: true,
                includeInherited: true,
                typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow)
            .ToArray();
        Assert.NotEmpty(rules);
        Assert.All(rules, rule => Assert.Equal(current, rule.IdentityReference));
    }

    private static LocalEntry WindowsPermissions(string security)
        => new(
            LocalEntryKind.RegularFile,
            "same-file",
            "same-owner",
            UnixMode: null,
            WindowsSecurity: security);

    private static string WidenDirectoryAndCapturePermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            return CaptureDirectoryPermissions(path);
        }

        var security = new DirectoryInfo(path).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
        return CaptureDirectoryPermissions(path);
    }

    private static void GrantWindowsDirectoryReplacementAuthority(string path)
    {
        var security = new DirectoryInfo(path).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.DeleteSubdirectoriesAndFiles,
            AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static string CaptureDirectoryPermissions(string path)
        => OperatingSystem.IsWindows()
            ? new DirectoryInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(
                AccessControlSections.Owner | AccessControlSections.Access)
            : ((int)File.GetUnixFileMode(path)).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string CaptureFilePermissions(string path)
        => OperatingSystem.IsWindows()
            ? new FileInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(
                AccessControlSections.Owner | AccessControlSections.Access)
            : ((int)File.GetUnixFileMode(path)).ToString(System.Globalization.CultureInfo.InvariantCulture);
#pragma warning restore CA1416

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "seteuid", SetLastError = true)]
    private static extern int SetEffectiveUserId(uint userId);

    [DllImport("libc", EntryPoint = "chown", SetLastError = true)]
    private static extern int ChangeOwner(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint owner,
        uint group);

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint mode);

    private static bool TryEnableRestorePrivilege()
    {
        const uint TokenAdjustPrivileges = 0x20;
        const uint TokenQuery = 0x8;
        const int ErrorNotAllAssigned = 1300;
        const uint SePrivilegeEnabled = 0x2;

        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token)
            || !LookupPrivilegeValue(null, "SeRestorePrivilege", out var luid))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            var state = new TokenPrivilege
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled,
            };
            return AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero)
                && Marshal.GetLastWin32Error() != ErrorNotAllAssigned;
        }
        finally
        {
            _ = CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivilege
    {
        public int PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool LookupPrivilegeValue(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? systemName,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr token,
        bool disableAllPrivileges,
        ref TokenPrivilege newState,
        int bufferLength,
        IntPtr previousState,
        IntPtr returnLength);
}
