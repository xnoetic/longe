using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Longe.LocalStorage;

namespace Longe.LocalStorage.Tests;

public sealed class AtomicFileTests : IDisposable
{
    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-atomic-file-");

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
    public async Task Publication_capture_claims_exactly_one_write_before_staging_or_publication()
    {
        var firstTarget = Path.Combine(_root, "capture-first.txt");
        var secondTarget = Path.Combine(_root, "capture-second.txt");
        var capture = new AtomicFilePublicationCapture();
        var firstPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFirst = new ManualResetEventSlim(initialState: false);
        var first = Task.Run(async () => await AtomicFile.WriteAsync(
            firstTarget,
            Text("first"),
            AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Missing,
            capture,
            new AtomicFileTestHooks
            {
                BeforeFinalValidation = (_, _) =>
                {
                    firstPaused.TrySetResult();
                    releaseFirst.Wait();
                },
            }));
        await firstPaused.Task.WaitAsync(TimeSpan.FromSeconds(15));

        var secondWriterCalls = 0;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => AtomicFile.WriteAsync(
                secondTarget,
                async (stream, cancellation) =>
                {
                    Interlocked.Increment(ref secondWriterCalls);
                    await stream.WriteAsync("second"u8.ToArray(), cancellation);
                },
                AtomicFilePermissions.OwnerOnly,
                AtomicFileTargetExpectation.Missing,
                capture).AsTask());

            Assert.Equal(0, secondWriterCalls);
            Assert.False(File.Exists(secondTarget));
            Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".capture-second.txt.staging-*"));
        }
        finally
        {
            releaseFirst.Set();
        }

        await first.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(capture.Receipt);
        Assert.Equal(Path.GetFullPath(firstTarget), capture.Receipt.Path);
        Assert.Equal("first", await File.ReadAllTextAsync(firstTarget));
    }

    [Fact]
    public async Task Receipt_remains_absent_when_syscall_moves_a_replacement_staging_entry()
    {
        var target = Path.Combine(_root, "receipt-staging-swap.txt");
        var displaced = Path.Combine(_root, "receipt-staging-original.txt");
        var capture = new AtomicFilePublicationCapture();

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("expected"),
            AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Missing,
            capture,
            new AtomicFileTestHooks
            {
                BeforePublicationSyscall = (staging, _) =>
                {
                    File.Move(staging, displaced);
                    OwnerOnlyTestFile.WriteAllText(staging, "replacement");
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Null(capture.Receipt);
        Assert.Equal("replacement", await File.ReadAllTextAsync(target));
        Assert.Equal("expected", await File.ReadAllTextAsync(displaced));
    }

    [Fact]
    public async Task Publication_started_is_monotonic_when_no_replace_loses_and_capture_stays_one_use()
    {
        var target = Path.Combine(_root, "publication-started-no-replace.txt");
        var secondTarget = Path.Combine(_root, "publication-started-no-replace-second.txt");
        var capture = new AtomicFilePublicationCapture();
        Assert.False(capture.PublicationStarted);

        var conflict = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("candidate"),
            AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Missing,
            capture,
            new AtomicFileTestHooks
            {
                BeforeNoReplaceMove = (_, destination) =>
                    OwnerOnlyTestFile.WriteAllText(destination, "winner"),
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Missing, conflict.Expectation);
        Assert.True(capture.PublicationStarted);
        Assert.Null(capture.Receipt);
        Assert.Equal("winner", await File.ReadAllTextAsync(target));

        var writerCalls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => AtomicFile.WriteAsync(
            secondTarget,
            async (stream, cancellation) =>
            {
                Interlocked.Increment(ref writerCalls);
                await stream.WriteAsync("second"u8.ToArray(), cancellation);
            },
            AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Missing,
            capture).AsTask());
        Assert.True(capture.PublicationStarted);
        Assert.Equal(0, writerCalls);
        Assert.False(File.Exists(secondTarget));
    }

    [Fact]
    public async Task Publication_started_precedes_replace_receipt_and_survives_failure_recovery()
    {
        var target = Path.Combine(_root, "publication-started-replace.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var identity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var capture = new AtomicFilePublicationCapture();
        var primary = new IOException("synthetic post-syscall pre-receipt failure");
        Assert.False(capture.PublicationStarted);

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                identity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            capture,
            new AtomicFileTestHooks
            {
                AfterPublicationSyscallBeforeReceipt = (_, _) =>
                {
                    Assert.True(capture.PublicationStarted);
                    Assert.Null(capture.Receipt);
                    throw primary;
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.Same(primary, failure.InnerException);
        Assert.True(capture.PublicationStarted);
        Assert.Null(capture.Receipt);
        Assert.Equal("original", await File.ReadAllTextAsync(target));

        await Assert.ThrowsAsync<InvalidOperationException>(() => AtomicFile.WriteAsync(
            Path.Combine(_root, "publication-started-replace-second.txt"),
            Text("second"),
            AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Missing,
            capture).AsTask());
        Assert.True(capture.PublicationStarted);
    }

    [Fact]
    public async Task Publication_receipt_survives_post_publication_cleanup_failure_and_identifies_exact_entry()
    {
        var target = Path.Combine(_root, "receipt-target.txt");
        var displaced = target + ".published";
        var cleanupFailure = new IOException("synthetic post-publication cleanup failure");
        LocalPathIdentity? replacementIdentity = null;
        var capture = new AtomicFilePublicationCapture();

        var failure = await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Missing,
            capture,
            new AtomicFileTestHooks
            {
                BeforeCleanup = () =>
                {
                    File.Move(target, displaced);
                    OwnerOnlyTestFile.WriteAllText(target, "replacement");
                    replacementIdentity = OwnerOnlyPath.CaptureFile(target);
                    throw cleanupFailure;
                },
            }).AsTask());

        Assert.Same(cleanupFailure, failure);
        Assert.NotNull(capture.Receipt);
        var receipt = capture.Receipt;
        Assert.Equal(Path.GetFullPath(target), receipt.Path);
        OwnerOnlyPath.ValidateFile(displaced, receipt.Identity);
        Assert.Equal("published", await File.ReadAllTextAsync(displaced));
        Assert.NotNull(replacementIdentity);
        OwnerOnlyPath.ValidateFile(target, replacementIdentity);
        var replacement = Assert.Throws<LocalPathSecurityException>(
            () => OwnerOnlyPath.ValidateFile(target, receipt.Identity));
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, replacement.Failure);
        Assert.Equal("replacement", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Staging_is_private_before_publication_and_new_target_stays_owner_only()
    {
        var target = Path.Combine(_root, "new.txt");
        var observed = false;

        await AtomicFile.WriteAsync(
            target,
            Text("value"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforeFinalValidation = (staging, _) =>
                {
                    observed = true;
                    if (OperatingSystem.IsWindows())
                    {
                        AssertWindowsOwnerOnly(new DirectoryInfo(Path.GetDirectoryName(staging)!).GetAccessControl());
                        AssertWindowsOwnerOnly(new FileInfo(staging).GetAccessControl());
                    }
                    else
                    {
                        Assert.Equal(
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                            File.GetUnixFileMode(Path.GetDirectoryName(staging)!));
                        Assert.Equal(
                            UnixFileMode.UserRead | UnixFileMode.UserWrite,
                            File.GetUnixFileMode(staging));
                    }
                },
            });

        Assert.True(observed);
        Assert.Equal("value", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".*.staging-*"));
    }

    [Fact]
    public void No_replace_publication_never_overwrites_a_target_created_after_validation()
    {
        var directory = Path.Combine(_root, "no-replace");
        OwnerOnlyPath.EnsureDirectory(directory);
        var staging = Path.Combine(directory, "staging.bin");
        LocalPathIdentity stagingIdentity;
        using (var stream = OwnerOnlyPath.OpenFile(
            staging,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("candidate"u8);
            stagingIdentity = OwnerOnlyPath.CaptureFile(stream);
        }

        var target = Path.Combine(directory, "target.bin");
        var published = AtomicFile.TryPublishNewFile(
            staging,
            stagingIdentity,
            target,
            new AtomicFileTestHooks
            {
                BeforeNoReplaceMove = (_, destination) =>
                {
                    using var winner = OwnerOnlyPath.OpenFile(
                        destination,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None);
                    winner.Write("winner"u8);
                },
            });

        Assert.False(published);
        Assert.Equal("candidate", File.ReadAllText(staging));
        Assert.Equal("winner", File.ReadAllText(target));

        File.Delete(target);
        Assert.True(AtomicFile.TryPublishNewFile(staging, stagingIdentity, target));
        Assert.False(File.Exists(staging));
        Assert.Equal("candidate", File.ReadAllText(target));
    }

    [Fact]
    public void No_replace_publication_rejects_staging_widened_before_move()
    {
        var directory = Path.Combine(_root, "no-replace-permissions");
        OwnerOnlyPath.EnsureDirectory(directory);
        var staging = Path.Combine(directory, "staging.bin");
        LocalPathIdentity stagingIdentity;
        using (var stream = OwnerOnlyPath.OpenFile(
            staging,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("candidate"u8);
            stagingIdentity = OwnerOnlyPath.CaptureFile(stream);
        }

        var target = Path.Combine(directory, "target.bin");
        var failure = Assert.Throws<LocalPathSecurityException>(() =>
            AtomicFile.TryPublishNewFile(
                staging,
                stagingIdentity,
                target,
                new AtomicFileTestHooks
                {
                    BeforeNoReplaceMove = (source, _) =>
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            AddWorldReadAndGetDacl(source);
                        }
                        else
                        {
                            SetUnixMode(
                                source,
                                UnixFileMode.UserRead | UnixFileMode.UserWrite
                                | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                        }
                    },
                }));

        Assert.Equal(LocalPathSecurityFailure.Permissions, failure.Failure);
        Assert.True(File.Exists(staging));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Unix_replace_preserves_existing_mode_inside_private_staging()
    {
        if (OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "mode.txt");
        await File.WriteAllTextAsync(target, "before");
        const UnixFileMode expected = UnixFileMode.UserRead
            | UnixFileMode.UserWrite
            | UnixFileMode.GroupRead;
        File.SetUnixFileMode(target, expected);

        await AtomicFile.WriteAsync(target, Text("after"), AtomicFilePermissions.PreserveExisting);

        Assert.Equal(expected, File.GetUnixFileMode(target));
        Assert.Equal("after", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Unix_replace_preserves_a_write_only_mode_while_content_is_fenced()
    {
        if (OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "write-only-mode.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "before");
        const UnixFileMode expected = UnixFileMode.UserWrite;
        File.SetUnixFileMode(target, expected);

        await AtomicFile.WriteAsync(target, Text("after"), AtomicFilePermissions.PreserveExisting);

        Assert.Equal(expected, File.GetUnixFileMode(target));
        File.SetUnixFileMode(
            target,
            UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal("after", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Unix_preserved_mode_application_does_not_chmod_replacement_staging_file()
    {
        if (OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "mode-race.txt");
        await File.WriteAllTextAsync(target, "before");
        const UnixFileMode targetMode = UnixFileMode.UserRead
            | UnixFileMode.UserWrite
            | UnixFileMode.GroupRead;
        const UnixFileMode replacementMode = UnixFileMode.UserRead
            | UnixFileMode.UserWrite
            | UnixFileMode.GroupRead
            | UnixFileMode.GroupWrite;
        File.SetUnixFileMode(target, targetMode);
        string? replacement = null;

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("after"),
            AtomicFilePermissions.PreserveExisting,
            new AtomicFileTestHooks
            {
                BeforePreservedPermissions = staging =>
                {
                    File.Move(staging, staging + ".original");
                    File.WriteAllText(staging, "replacement");
                    SetUnixMode(staging, replacementMode);
                    replacement = staging;
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.NotNull(replacement);
        Assert.Equal(replacementMode, File.GetUnixFileMode(replacement));
        Assert.Equal("before", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Target_symlink_swap_before_replace_fails_without_fallback_or_outside_write()
    {
        var target = Path.Combine(_root, "target.txt");
        var outside = Path.Combine(_root, "outside.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(outside, "outside");

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("escaped"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforeFinalValidation = (_, destination) => File.CreateSymbolicLink(destination, outside),
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
        Assert.Equal("outside", await File.ReadAllTextAsync(outside));
        // macOS 会把进程 umask 应用到 symlink mode；lstat 的 ReparsePoint 属性不受其影响。
        Assert.True((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".*.staging-*"));
    }

    [Fact]
    public async Task Owner_only_publish_rejects_a_parent_widened_before_publication()
    {
        if (OperatingSystem.IsWindows()) return;

        var parent = Path.Combine(_root, "private");
        var target = Path.Combine(parent, "target.txt");

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("secret"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforeFinalValidation = (_, _) => SetUnixMode(
                    parent,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute),
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.Permissions, failure.Failure);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Intermediate_parent_symlink_swap_is_rejected_even_when_it_resolves_to_the_same_inode()
    {
        var boundary = Path.Combine(_root, "parent-chain");
        var target = Path.Combine(boundary, "nested", "target.txt");
        var displaced = Path.Combine(_root, "parent-chain-displaced");

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("secret"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforeFinalValidation = (_, _) =>
                {
                    Directory.Move(boundary, displaced);
                    Directory.CreateSymbolicLink(boundary, displaced);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
        Assert.False(File.Exists(Path.Combine(displaced, "nested", "target.txt")));
    }

    [Fact]
    public async Task Existing_target_parent_symlink_swap_in_the_replace_syscall_gap_does_not_publish()
    {
        var parent = Path.Combine(_root, "replace-parent-gap");
        OwnerOnlyPath.EnsureDirectory(parent);
        var target = Path.Combine(parent, "target.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var displacedParent = Path.Combine(_root, "replace-parent-gap-displaced");

        try
        {
            var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
                target,
                Text("published"),
                AtomicFilePermissions.OwnerOnly,
                new AtomicFileTestHooks
                {
                    BeforeReplaceOperation = (_, _) =>
                    {
                        Directory.Move(parent, displacedParent);
                        Directory.CreateSymbolicLink(parent, displacedParent);
                    },
                }).AsTask());

            Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
            Assert.False(
                failure.Data.Contains("Longe.LocalStorage.ReplaceRollbackFailure"),
                failure.Data["Longe.LocalStorage.ReplaceRollbackFailure"]?.ToString());
            Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(displacedParent, "target.txt")));
            Assert.IsAssignableFrom<Exception>(
                failure.Data["Longe.LocalStorage.StagingCleanupFailure"]);
        }
        finally
        {
            RestoreSwappedDirectory(parent, displacedParent);
        }
    }

    [Fact]
    public async Task Unix_existing_target_parent_swap_after_final_validation_is_rolled_back()
    {
        if (OperatingSystem.IsWindows()) return;

        var parent = Path.Combine(_root, "replace-parent-final-gap");
        OwnerOnlyPath.EnsureDirectory(parent);
        var target = Path.Combine(parent, "target.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var displacedParent = Path.Combine(_root, "replace-parent-final-gap-displaced");
        var rollbackObserved = false;

        try
        {
            var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
                target,
                Text("published"),
                AtomicFilePermissions.OwnerOnly,
                new AtomicFileTestHooks
                {
                    BeforePublicationSyscall = (_, _) =>
                    {
                        Directory.Move(parent, displacedParent);
                        Directory.CreateSymbolicLink(parent, displacedParent);
                    },
                    BeforeRollback = (_, _) => rollbackObserved = true,
                }).AsTask());

            Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
            Assert.True(rollbackObserved);
            Assert.False(
                failure.Data.Contains("Longe.LocalStorage.ReplaceRollbackFailure"),
                failure.Data["Longe.LocalStorage.ReplaceRollbackFailure"]?.ToString());
            Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(displacedParent, "target.txt")));
        }
        finally
        {
            RestoreSwappedDirectory(parent, displacedParent);
        }
    }

    [Fact]
    public void Missing_target_parent_symlink_swap_in_the_no_replace_syscall_gap_does_not_publish()
    {
        var sourceParent = Path.Combine(_root, "no-replace-source");
        var targetParent = Path.Combine(_root, "no-replace-target");
        OwnerOnlyPath.EnsureDirectory(sourceParent);
        OwnerOnlyPath.EnsureDirectory(targetParent);
        var staging = Path.Combine(sourceParent, "payload");
        LocalPathIdentity stagingIdentity;
        using (var stream = OwnerOnlyPath.OpenFile(
            staging,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("candidate"u8);
            stagingIdentity = OwnerOnlyPath.CaptureFile(stream);
        }

        var target = Path.Combine(targetParent, "target.txt");
        var displacedParent = Path.Combine(_root, "no-replace-target-displaced");
        try
        {
            var failure = Assert.Throws<LocalPathSecurityException>(() => AtomicFile.TryPublishNewFile(
                staging,
                stagingIdentity,
                target,
                new AtomicFileTestHooks
                {
                    BeforeNoReplaceMove = (_, _) =>
                    {
                        Directory.Move(targetParent, displacedParent);
                        Directory.CreateSymbolicLink(targetParent, displacedParent);
                    },
                }));

            Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
            OwnerOnlyPath.ValidateFile(staging, stagingIdentity);
            Assert.Equal("candidate", File.ReadAllText(staging));
            Assert.False(File.Exists(Path.Combine(displacedParent, "target.txt")));
        }
        finally
        {
            RestoreSwappedDirectory(targetParent, displacedParent);
        }
    }

    [Fact]
    public void Unix_missing_target_parent_swap_after_final_validation_is_rolled_back()
    {
        if (OperatingSystem.IsWindows()) return;

        var sourceParent = Path.Combine(_root, "no-replace-final-source");
        var targetParent = Path.Combine(_root, "no-replace-final-target");
        OwnerOnlyPath.EnsureDirectory(sourceParent);
        OwnerOnlyPath.EnsureDirectory(targetParent);
        var staging = Path.Combine(sourceParent, "payload");
        LocalPathIdentity stagingIdentity;
        using (var stream = OwnerOnlyPath.OpenFile(
            staging,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            stream.Write("candidate"u8);
            stagingIdentity = OwnerOnlyPath.CaptureFile(stream);
        }

        var target = Path.Combine(targetParent, "target.txt");
        var displacedParent = Path.Combine(_root, "no-replace-final-target-displaced");
        try
        {
            var failure = Assert.Throws<LocalPathSecurityException>(() => AtomicFile.TryPublishNewFile(
                staging,
                stagingIdentity,
                target,
                new AtomicFileTestHooks
                {
                    BeforePublicationSyscall = (_, _) =>
                    {
                        Directory.Move(targetParent, displacedParent);
                        Directory.CreateSymbolicLink(targetParent, displacedParent);
                    },
                }));

            Assert.Equal(LocalPathSecurityFailure.ReparsePoint, failure.Failure);
            Assert.Equal("candidate", File.ReadAllText(staging));
            Assert.False(File.Exists(Path.Combine(displacedParent, "target.txt")));
        }
        finally
        {
            RestoreSwappedDirectory(targetParent, displacedParent);
        }
    }

    [Fact]
    public async Task Target_swap_after_publication_is_detected()
    {
        var target = Path.Combine(_root, "target-after.txt");
        var attacker = Path.Combine(_root, "attacker.txt");
        var published = Path.Combine(_root, "published.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(attacker, "attacker");

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                AfterPublication = (_, destination) =>
                {
                    File.Move(destination, published);
                    File.Move(attacker, destination);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal("attacker", await File.ReadAllTextAsync(target));
        Assert.Equal("published", await File.ReadAllTextAsync(published));
    }

    [Fact]
    public async Task Existing_owner_only_target_swap_during_initial_tightening_is_rejected()
    {
        var target = Path.Combine(_root, "initial-target-swap.txt");
        using (var original = OwnerOnlyPath.OpenFile(
            target,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            original.Write("original"u8);
        }

        var displaced = target + ".displaced";
        UnixFileMode? expectedUnixMode = null;
        string? expectedWindowsDacl = null;
        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforeTargetTighten = destination =>
                {
                    File.Move(destination, displaced);
                    using var replacement = OwnerOnlyPath.OpenFile(
                        destination,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None);
                    replacement.Write("replacement"u8);
                    replacement.Dispose();
                    if (OperatingSystem.IsWindows())
                    {
                        expectedWindowsDacl = AddWorldReadAndGetDacl(destination);
                    }
                    else
                    {
                        expectedUnixMode = UnixFileMode.UserRead
                            | UnixFileMode.UserWrite
                            | UnixFileMode.GroupRead;
                        SetUnixMode(destination, expectedUnixMode.Value);
                    }
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal("replacement", await File.ReadAllTextAsync(target));
        Assert.Equal("original", await File.ReadAllTextAsync(displaced));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(expectedWindowsDacl, GetWindowsDacl(target));
        }
        else
        {
            Assert.Equal(expectedUnixMode, File.GetUnixFileMode(target));
        }
    }

    [Fact]
    public async Task Existing_target_swap_in_the_replace_syscall_gap_is_rolled_back()
    {
        var target = Path.Combine(_root, "replace-gap-target.txt");
        using (var original = OwnerOnlyPath.OpenFile(
            target,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None))
        {
            original.Write("original"u8);
        }

        var displaced = target + ".displaced";
        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforePublication = (_, destination) =>
                {
                    File.Move(destination, displaced);
                    using var replacement = OwnerOnlyPath.OpenFile(
                        destination,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None);
                    replacement.Write("replacement"u8);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal("replacement", await File.ReadAllTextAsync(target));
        Assert.Equal("original", await File.ReadAllTextAsync(displaced));
    }

    [Theory]
    [InlineData(PublicationRace.InPlaceModify)]
    [InlineData(PublicationRace.EntryReplacement)]
    [InlineData(PublicationRace.DeleteRecreate)]
    public async Task Guarded_existing_restores_the_winner_from_the_final_replace_syscall_gap(
        PublicationRace race)
    {
        var target = Path.Combine(_root, $"guarded-gap-{race}.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var competitor = $"competitor-{race}";
        LocalPathIdentity? winnerIdentity = null;

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                BeforeReplaceOperation = (_, destination) =>
                {
                    RacePublicationTarget(destination, race, competitor);
                    winnerIdentity = OwnerOnlyPath.CaptureFile(destination, tightenPermissions: false);
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.NotNull(winnerIdentity);
        OwnerOnlyPath.ValidateFile(target, winnerIdentity, tightenPermissions: false);
        Assert.Equal(competitor, await File.ReadAllTextAsync(target));
        if (OperatingSystem.IsWindows())
        {
            AssertWindowsOwnerOnly(new FileInfo(target).GetAccessControl());
        }
        else
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(target));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".*.staging-*"));
    }

    [Fact]
    public async Task Guarded_existing_rolls_back_when_replace_reports_unauthorized_after_displacement()
    {
        var target = Path.Combine(_root, "guarded-replace-reported-failure.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var replaceFailure = new UnauthorizedAccessException("synthetic replace completion failure");

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                AfterReplaceOperation = (_, _) => throw replaceFailure,
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.Same(replaceFailure, failure.InnerException);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".*.staging-*"));
    }

    [Fact]
    public async Task Posix_rollback_exchange_preserves_a_winner_swapped_into_the_exchange_gap()
    {
        if (OperatingSystem.IsWindows())
        {
            return;   // POSIX 专属分支：check→RENAME_EXCHANGE 之间存在 syscall gap
        }

        var target = Path.Combine(_root, "posix-exchange-gap-winner.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var injected = false;
        var winner = Path.Combine(_root, "posix-exchange-gap-winner-sidecar.tmp");

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                AfterReplaceOperation = (_, _) =>
                    throw new InvalidOperationException("synthetic post-replace failure"),
                BeforeRollbackExchange = (_, destination) =>
                {
                    if (injected)
                    {
                        return;
                    }

                    injected = true;
                    // syscall gap：竞争者把已提交的 winner rename 到 target（换 inode，
                    // 而非原地写）——旧的无条件 Exchange 会把它挤进私有 staging 槽位，
                    // 让它的已提交公开名凭空消失。
                    OwnerOnlyTestFile.WriteAllText(winner, "committed-winner");
                    File.Move(winner, destination, overwrite: true);
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.IsAssignableFrom<Exception>(failure.Data["Longe.LocalStorage.ReplaceRollbackFailure"]);
        // winner 的已提交公开名被保住：target 上是 winner 而不是被换回的旧内容。
        Assert.Equal("committed-winner", await File.ReadAllTextAsync(target));
    }

    [Theory]
    [InlineData(PublicationRace.InPlaceModify)]
    [InlineData(PublicationRace.EntryReplacement)]
    [InlineData(PublicationRace.DeleteRecreate)]
    public async Task Guarded_existing_preserves_the_winner_from_the_post_replace_authority_gap(
        PublicationRace race)
    {
        var target = Path.Combine(_root, $"guarded-post-replace-authority-gap-{race}.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var winnerContent = $"post-replace-winner-{race}";
        LocalPathIdentity? winnerIdentity = null;

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                AfterPublicationSyscall = (_, destination) =>
                {
                    RacePublicationTarget(destination, race, winnerContent);
                    winnerIdentity = OwnerOnlyPath.CaptureFile(destination, tightenPermissions: false);
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.False(failure.Data.Contains("Longe.LocalStorage.ReplaceRollbackFailure"));
        Assert.False(failure.Data.Contains("Longe.LocalStorage.StagingCleanupFailure"));
        Assert.NotNull(winnerIdentity);
        OwnerOnlyPath.ValidateFile(target, winnerIdentity, tightenPermissions: false);
        Assert.Equal(winnerContent, await File.ReadAllTextAsync(target));
        if (OperatingSystem.IsWindows())
        {
            AssertWindowsOwnerOnly(new FileInfo(target).GetAccessControl());
        }
        else
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(target));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".*.staging-*"));
    }

    [Fact]
    public async Task Guarded_existing_classifies_a_nonfatal_replace_gap_failure_without_touching_the_winner()
    {
        var target = Path.Combine(_root, "guarded-replace-gap-failure.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var replaceFailure = new UnauthorizedAccessException("synthetic replace gap failure");

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                BeforeReplaceOperation = (_, destination) =>
                {
                    OwnerOnlyTestFile.WriteAllText(destination, "competitor");
                    throw replaceFailure;
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.Same(replaceFailure, failure.InnerException);
        Assert.Equal("competitor", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".*.staging-*"));
    }

    [Fact]
    public async Task Windows_guarded_existing_classifies_a_DACL_change_in_the_replace_gap()
    {
        if (!OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "guarded-windows-dacl-gap.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var replaceFailure = new UnauthorizedAccessException("synthetic Windows replace access failure");
        string? winnerDacl = null;

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(expectedIdentity),
            new AtomicFileTestHooks
            {
                BeforeReplaceOperation = (_, destination) =>
                {
                    winnerDacl = AddWorldReadAndGetDacl(destination);
                    throw replaceFailure;
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.Same(replaceFailure, failure.InnerException);
        Assert.NotNull(winnerDacl);
        Assert.True(WindowsPathSecurity.HaveEquivalentPermissions(winnerDacl, GetWindowsDacl(target)));
        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".*.staging-*"));
    }

    [Fact]
    public async Task Guarded_existing_keeps_the_primary_error_when_rollback_fails()
    {
        var target = Path.Combine(_root, "guarded-rollback-failure.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        string? displacedWinner = null;

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                BeforeReplaceOperation = (_, destination) =>
                    OwnerOnlyTestFile.WriteAllText(destination, "competitor"),
                BeforeRollback = (published, displaced) =>
                {
                    displacedWinner = displaced + ".winner";
                    File.Move(displaced, displacedWinner);
                    OwnerOnlyTestFile.WriteAllText(displaced, "rollback-racer");
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.IsAssignableFrom<Exception>(failure.Data["Longe.LocalStorage.ReplaceRollbackFailure"]);
        Assert.IsAssignableFrom<Exception>(failure.Data["Longe.LocalStorage.StagingCleanupFailure"]);
        Assert.NotNull(displacedWinner);
        Assert.Equal("competitor", await File.ReadAllTextAsync(displacedWinner));
    }

    [Fact]
    public async Task Guarded_existing_keeps_the_primary_error_when_cleanup_fails_after_rollback()
    {
        var target = Path.Combine(_root, "guarded-cleanup-failure.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var cleanupFailure = new IOException("synthetic guarded cleanup failure");

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                BeforeReplaceOperation = (_, destination) =>
                    OwnerOnlyTestFile.WriteAllText(destination, "competitor"),
                BeforeCleanup = () => throw cleanupFailure,
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.Same(
            cleanupFailure,
            failure.Data["Longe.LocalStorage.StagingCleanupFailure"]);
        Assert.Equal("competitor", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Guarded_existing_keeps_the_primary_error_for_a_non_io_cleanup_failure()
    {
        var target = Path.Combine(_root, "guarded-non-io-cleanup-failure.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var cleanupFailure = new InvalidOperationException("synthetic non-I/O cleanup failure");

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                BeforeReplaceOperation = (_, destination) =>
                    OwnerOnlyTestFile.WriteAllText(destination, "competitor"),
                BeforeCleanup = () => throw cleanupFailure,
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.Same(
            cleanupFailure,
            failure.Data["Longe.LocalStorage.StagingCleanupFailure"]);
        Assert.Equal("competitor", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Guarded_existing_rolls_back_when_displaced_freshness_throws()
    {
        var target = Path.Combine(_root, "guarded-displaced-freshness-exception.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        var freshnessFailure = new InvalidOperationException("synthetic displaced freshness failure");

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(candidate, target, StringComparison.Ordinal)
                    ? true
                    : throw freshnessFailure),
            new AtomicFileTestHooks()).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.Same(freshnessFailure, failure.InnerException);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".*.staging-*"));
    }

    [Fact]
    public async Task Guarded_existing_preserves_an_in_place_writer_that_wins_before_rollback()
    {
        var target = Path.Combine(_root, "guarded-published-in-place-race.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        LocalPathIdentity? winnerIdentity = null;

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                BeforeReplaceOperation = (_, destination) =>
                    OwnerOnlyTestFile.WriteAllText(destination, "competitor"),
                BeforeRollback = (published, _) =>
                {
                    OwnerOnlyTestFile.WriteAllText(published, "rollback-winner");
                    winnerIdentity = OwnerOnlyPath.CaptureFile(published, tightenPermissions: false);
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.IsAssignableFrom<Exception>(failure.Data["Longe.LocalStorage.ReplaceRollbackFailure"]);
        Assert.NotNull(winnerIdentity);
        OwnerOnlyPath.ValidateFile(target, winnerIdentity, tightenPermissions: false);
        Assert.Equal("rollback-winner", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Windows_guarded_rollback_preserves_a_target_swapped_after_validation()
    {
        if (!OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "guarded-windows-rollback-race.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        LocalPathIdentity? rollbackWinnerIdentity = null;

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                BeforeReplaceOperation = (_, destination) =>
                    OwnerOnlyTestFile.WriteAllText(destination, "competitor"),
                BeforeRollback = (published, _) =>
                {
                    File.Move(published, published + ".moved");
                    OwnerOnlyTestFile.WriteAllText(published, "rollback-racer");
                    rollbackWinnerIdentity = OwnerOnlyPath.CaptureFile(
                        published,
                        tightenPermissions: false);
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.IsAssignableFrom<Exception>(failure.Data["Longe.LocalStorage.ReplaceRollbackFailure"]);
        Assert.NotNull(rollbackWinnerIdentity);
        OwnerOnlyPath.ValidateFile(target, rollbackWinnerIdentity, tightenPermissions: false);
        Assert.Equal("rollback-racer", await File.ReadAllTextAsync(target));
        var contents = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Select(File.ReadAllText)
            .ToArray();
        Assert.Contains("published", contents);
        Assert.Contains("rollback-racer", contents);
        Assert.Contains("competitor", contents);
    }

    [Fact]
    public async Task Windows_guarded_rollback_restores_a_wide_dacl_winner()
    {
        if (!OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "guarded-windows-wide-dacl.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var expectedDacl = AddWorldReadAndGetDacl(target);
        var expectedIdentity = OwnerOnlyPath.CaptureFile(target, tightenPermissions: false);
        LocalPathIdentity? winnerIdentity = null;

        var failure = await Assert.ThrowsAsync<AtomicFileExpectationException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.PreserveExisting,
            AtomicFileTargetExpectation.Existing(
                expectedIdentity,
                candidate => string.Equals(File.ReadAllText(candidate), "original", StringComparison.Ordinal)),
            new AtomicFileTestHooks
            {
                BeforeReplaceOperation = (_, destination) =>
                {
                    File.WriteAllText(destination, "competitor");
                    winnerIdentity = OwnerOnlyPath.CaptureFile(destination, tightenPermissions: false);
                },
            }).AsTask());

        Assert.Equal(AtomicFileExpectationKind.Existing, failure.Expectation);
        Assert.False(failure.Data.Contains("Longe.LocalStorage.ReplaceRollbackFailure"));
        Assert.NotNull(winnerIdentity);
        OwnerOnlyPath.ValidateFile(target, winnerIdentity, tightenPermissions: false);
        Assert.Equal("competitor", await File.ReadAllTextAsync(target));
        Assert.True(WindowsPathSecurity.HaveEquivalentPermissions(expectedDacl, GetWindowsDacl(target)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".*.staging-*"));
    }

    [Fact]
    public async Task Replace_failure_after_displacing_the_target_restores_the_original_path()
    {
        var target = Path.Combine(_root, "replace-partial-target.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        string? displaced = null;

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforePublication = (staging, destination) =>
                {
                    displaced = Path.Combine(Path.GetDirectoryName(staging)!, "displaced");
                    File.Move(destination, displaced);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Empty(failure.Data);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.NotNull(displaced);
        Assert.False(File.Exists(displaced));
    }

    [Fact]
    public async Task Target_symlink_swap_in_the_replace_syscall_gap_is_rolled_back()
    {
        var target = Path.Combine(_root, "replace-gap-link.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        if (!OperatingSystem.IsWindows())
        {
            SetUnixMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var displaced = target + ".displaced";
        var outside = Path.Combine(_root, "replace-gap-outside.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(outside, "outside");
        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforePublication = (_, destination) =>
                {
                    File.Move(destination, displaced);
                    File.CreateSymbolicLink(destination, outside);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.True(
            failure.Data.Count == 0,
            string.Join(", ", failure.Data.Keys.Cast<object>().Select(key => $"{key}: {failure.Data[key]}")));
        Assert.Equal("outside", await File.ReadAllTextAsync(outside));
        Assert.Equal("original", await File.ReadAllTextAsync(displaced));
        var targetAttributes = File.GetAttributes(target);
        Assert.True(
            (targetAttributes & FileAttributes.ReparsePoint) != 0,
            $"target attributes: {targetAttributes}; target content: {await File.ReadAllTextAsync(target)}; "
            + $"entries: {string.Join(", ", Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName))}");
        var restoredLink = Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.ValidateFile(target));
        Assert.Equal(LocalPathSecurityFailure.ReparsePoint, restoredLink.Failure);
    }

    [Fact]
    public async Task Staging_swap_before_publication_fails_without_publishing_the_replacement()
    {
        var target = Path.Combine(_root, "staging-swap-target.txt");
        string? original = null;
        string? replacement = null;

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforeFinalValidation = (staging, _) =>
                {
                    original = staging + ".original";
                    replacement = staging;
                    File.Move(staging, original);
                    OwnerOnlyTestFile.WriteAllText(staging, "attacker");
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.False(File.Exists(target));
        Assert.NotNull(original);
        Assert.Equal("published", await File.ReadAllTextAsync(original));
        Assert.NotNull(replacement);
        Assert.Equal("attacker", await File.ReadAllTextAsync(replacement));
    }

    [Fact]
    public async Task Staging_directory_swap_is_rejected_without_deleting_the_replacement_directory()
    {
        var target = Path.Combine(_root, "staging-directory-swap-target.txt");
        string? replacement = null;
        string? displaced = null;

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforeFinalValidation = (staging, _) =>
                {
                    replacement = Path.GetDirectoryName(staging)!;
                    displaced = replacement + ".displaced";
                    Directory.Move(replacement, displaced);
                    OwnerOnlyPath.EnsureDirectory(replacement);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.Missing, failure.Failure);
        Assert.False(File.Exists(target));
        Assert.NotNull(replacement);
        Assert.True(Directory.Exists(replacement));
        Assert.NotNull(displaced);
        Assert.Equal("published", await File.ReadAllTextAsync(Path.Combine(displaced, "payload")));
    }

    [Fact]
    public async Task Staging_directory_cleanup_refuses_a_replacement_before_quarantine_linearization()
    {
        var target = Path.Combine(_root, "staging-directory-quarantine-linearization-target.txt");
        string? stagingDirectory = null;
        string? displacedExpected = null;
        LocalPathIdentity? winnerIdentity = null;

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforeDirectoryDeleteLinearization = directory =>
                {
                    stagingDirectory = directory;
                    displacedExpected = directory + ".expected";
                    Directory.Move(directory, displacedExpected);
                    OwnerOnlyPath.EnsureDirectory(directory);
                    winnerIdentity = OwnerOnlyPath.CaptureDirectory(directory);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal("published", await File.ReadAllTextAsync(target));
        Assert.NotNull(stagingDirectory);
        Assert.NotNull(winnerIdentity);
        OwnerOnlyPath.ValidateDirectory(stagingDirectory, winnerIdentity);
        Assert.NotNull(displacedExpected);
        Assert.True(Directory.Exists(displacedExpected));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".longe-delete-*"));
    }

    [Fact]
    public async Task Primary_operation_error_survives_directory_cleanup_restore_collision()
    {
        var target = Path.Combine(_root, "primary-and-directory-cleanup-failure.txt");
        var primary = new InvalidOperationException("synthetic primary operation failure");
        string? stagingDirectory = null;
        string? displacedExpected = null;
        string? quarantine = null;
        LocalPathIdentity? firstWinnerIdentity = null;
        LocalPathIdentity? secondWinnerIdentity = null;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => AtomicFile.WriteAsync(
            target,
            Text("unpublished"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforePublication = (_, _) => throw primary,
                BeforeDirectoryDeleteLinearization = directory =>
                {
                    stagingDirectory = directory;
                    displacedExpected = directory + ".expected";
                    Directory.Move(directory, displacedExpected);
                    OwnerOnlyPath.EnsureDirectory(directory);
                    firstWinnerIdentity = OwnerOnlyPath.CaptureDirectory(directory);
                },
                AfterDirectoryDeleteQuarantineMove = (directory, quarantined) =>
                {
                    quarantine = quarantined;
                    OwnerOnlyPath.EnsureDirectory(directory);
                    secondWinnerIdentity = OwnerOnlyPath.CaptureDirectory(directory);
                },
            }).AsTask());

        Assert.Same(primary, failure);
        var cleanupFailure = Assert.IsType<LocalPathSecurityException>(
            failure.Data["Longe.LocalStorage.StagingCleanupFailure"]);
        Assert.IsAssignableFrom<Exception>(
            cleanupFailure.Data["Longe.LocalStorage.QuarantineRestoreFailure"]);
        Assert.False(File.Exists(target));
        Assert.NotNull(stagingDirectory);
        Assert.NotNull(secondWinnerIdentity);
        OwnerOnlyPath.ValidateDirectory(stagingDirectory, secondWinnerIdentity);
        Assert.NotNull(quarantine);
        Assert.NotNull(firstWinnerIdentity);
        OwnerOnlyPath.ValidateDirectory(quarantine, firstWinnerIdentity);
        Assert.NotNull(displacedExpected);
        Assert.True(Directory.Exists(displacedExpected));
        Assert.Single(Directory.EnumerateFileSystemEntries(_root, ".longe-delete-*"));
    }

    [Fact]
    public async Task Unix_staging_cleanup_fails_closed_for_an_observed_quarantine_identity_change()
    {
        if (OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "staging-directory-observed-quarantine-change-target.txt");
        string? stagingDirectory = null;
        string? quarantine = null;
        string? displacedExpected = null;
        LocalPathIdentity? replacementIdentity = null;

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforeDirectoryDeleteLinearization = directory => stagingDirectory = directory,
                BeforeDirectoryDeleteQuarantineCleanup = (_, quarantined) =>
                {
                    quarantine = quarantined;
                    displacedExpected = quarantined + ".expected";
                    Directory.Move(quarantined, displacedExpected);
                    OwnerOnlyPath.EnsureDirectory(quarantined);
                    replacementIdentity = OwnerOnlyPath.CaptureDirectory(quarantined);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal("published", await File.ReadAllTextAsync(target));
        Assert.NotNull(stagingDirectory);
        Assert.False(Directory.Exists(stagingDirectory));
        Assert.NotNull(quarantine);
        Assert.NotNull(replacementIdentity);
        OwnerOnlyPath.ValidateDirectory(quarantine, replacementIdentity);
        Assert.NotNull(displacedExpected);
        Assert.True(Directory.Exists(displacedExpected));
    }

    [Fact]
    public async Task Windows_staging_directory_cleanup_blocks_quarantine_relocation_before_handle_disposition()
    {
        if (!OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "staging-directory-quarantine-handle-lock-target.txt");
        string? stagingDirectory = null;
        string? displaced = null;

        await Assert.ThrowsAnyAsync<IOException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                BeforeDirectoryDeleteLinearization = directory => stagingDirectory = directory,
                BeforeDirectoryDeleteQuarantineCleanup = (_, quarantined) =>
                {
                    displaced = quarantined + ".relocated";
                    Directory.Move(quarantined, displaced);
                },
            }).AsTask());

        Assert.Equal("published", await File.ReadAllTextAsync(target));
        Assert.NotNull(stagingDirectory);
        Assert.True(Directory.Exists(stagingDirectory));
        Assert.NotNull(displaced);
        Assert.False(Directory.Exists(displaced));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".longe-delete-*"));
    }

    [Fact]
    public async Task Unix_staging_swap_while_writer_holds_the_open_handle_is_rejected()
    {
        if (OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "writer-swap-target.txt");
        string? displaced = null;

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            async (stream, cancellation) =>
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes("original"), cancellation);
                displaced = stream.Name + ".displaced";
                File.Move(stream.Name, displaced);
                await File.WriteAllTextAsync(stream.Name, "replacement", cancellation);
                SetUnixMode(
                    stream.Name,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.False(File.Exists(target));
        Assert.NotNull(displaced);
        Assert.Equal("original", await File.ReadAllTextAsync(displaced));
    }

#pragma warning disable CA1416
    [Fact]
    public async Task Windows_replace_preserves_the_existing_dacl()
    {
        if (!OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "dacl.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "before");
        var info = new FileInfo(target);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read,
            AccessControlType.Allow));
        info.SetAccessControl(security);
        var expected = info.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(
            AccessControlSections.Access);
        var observedPrivateStaging = false;

        await AtomicFile.WriteAsync(
            target,
            Text("after"),
            AtomicFilePermissions.PreserveExisting,
            new AtomicFileTestHooks
            {
                BeforeFinalValidation = (staging, _) =>
                {
                    observedPrivateStaging = true;
                    AssertWindowsOwnerOnly(new FileInfo(staging).GetAccessControl());
                },
            });

        var actual = new FileInfo(target).GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        Assert.True(observedPrivateStaging);
        Assert.Equal(expected, actual);
        Assert.Equal("after", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Windows_preserve_existing_replaces_an_owner_only_target_without_treating_owner_as_dacl()
    {
        if (!OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "private-dacl.txt");
        await AtomicFile.WriteAsync(target, Text("before"), AtomicFilePermissions.OwnerOnly);
        var expected = GetWindowsDacl(target);

        await AtomicFile.WriteAsync(
            target,
            Text("after"),
            AtomicFilePermissions.PreserveExisting,
            new AtomicFileTestHooks
            {
                AfterPublication = (_, published) =>
                {
                    var publishedDacl = GetWindowsDacl(published);
                    Assert.True(
                        WindowsPathSecurity.HaveEquivalentPermissions(expected, publishedDacl),
                        $"Expected equivalent DACL: {expected}{Environment.NewLine}Actual: {publishedDacl}");
                },
            });

        var actual = GetWindowsDacl(target);
        Assert.True(
            WindowsPathSecurity.HaveEquivalentPermissions(expected, actual),
            $"Expected equivalent DACL: {expected}{Environment.NewLine}Actual: {actual}");
        AssertWindowsOwnerOnly(new FileInfo(target).GetAccessControl());
        Assert.Equal("after", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Windows_preserve_existing_replaces_an_inherited_target_without_rejecting_duplicate_equivalent_aces()
    {
        if (!OperatingSystem.IsWindows()) return;

        var testRoot = Path.Combine(Path.GetTempPath(), "longe-acl-os-" + Guid.NewGuid().ToString("N"));
        try
        {
            var directory = Path.Combine(testRoot, "PreserveExisting", "inherited");
            OwnerOnlyPath.EnsureDirectory(directory);
            var target = Path.Combine(directory, "inherited-dacl.txt");
            await File.WriteAllTextAsync(target, "before");
            var expected = GetWindowsDacl(target);

            await AtomicFile.WriteAsync(
                target,
                Text("after"),
                AtomicFilePermissions.PreserveExisting,
                new AtomicFileTestHooks
                {
                    AfterPublication = (_, published) =>
                    {
                        var publishedDacl = GetWindowsDacl(published);
                        Assert.True(
                            WindowsPathSecurity.HaveEquivalentPermissions(expected, publishedDacl),
                            $"Expected equivalent DACL: {expected}{Environment.NewLine}Actual: {publishedDacl}");
                    },
                });

            var actual = GetWindowsDacl(target);
            Assert.True(
                WindowsPathSecurity.HaveEquivalentPermissions(expected, actual),
                $"Expected equivalent DACL: {expected}{Environment.NewLine}Actual: {actual}");
            Assert.Equal("after", await File.ReadAllTextAsync(target));
        }
        finally
        {
            try
            {
                if (Directory.Exists(testRoot))
                {
                    Directory.Delete(testRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup for test-created root.
            }
        }
    }
#pragma warning restore CA1416

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Existing_permissions_are_applied_to_staging_only_on_unix(
        bool isWindows,
        bool expected)
    {
        Assert.Equal(
            expected,
            AtomicFile.ShouldApplyExistingPermissionsToStaging(
                AtomicFilePermissions.PreserveExisting,
                targetExists: true,
                isWindows));
    }

    private static Func<FileStream, CancellationToken, ValueTask> Text(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return async (stream, cancellation) =>
            await stream.WriteAsync(bytes, cancellation).ConfigureAwait(false);
    }

    private static void RestoreSwappedDirectory(string path, string displaced)
    {
        if (Path.Exists(path)
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(path);
        }

        if (Directory.Exists(displaced) && !Path.Exists(path))
        {
            Directory.Move(displaced, path);
        }
    }

    private static void RacePublicationTarget(string path, PublicationRace race, string content)
    {
        switch (race)
        {
            case PublicationRace.InPlaceModify:
                OwnerOnlyTestFile.WriteAllText(path, content);
                break;
            case PublicationRace.EntryReplacement:
                var old = path + ".old";
                File.Move(path, old);
                OwnerOnlyTestFile.WriteAllText(path, content);
                File.Delete(old);
                break;
            case PublicationRace.DeleteRecreate:
                File.Delete(path);
                OwnerOnlyTestFile.WriteAllText(path, content);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(race), race, null);
        }
    }

    public enum PublicationRace
    {
        InPlaceModify,
        EntryReplacement,
        DeleteRecreate,
    }

#pragma warning disable CA1416
    private static void SetUnixMode(string path, UnixFileMode mode)
        => File.SetUnixFileMode(path, mode);
#pragma warning restore CA1416

#pragma warning disable CA1416
    private static void AssertWindowsOwnerOnly(FileSystemSecurity security)
    {
        var current = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("current Windows identity has no SID");
        Assert.Equal(current, security.GetOwner(typeof(SecurityIdentifier)));
        var allowed = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow)
            .ToArray();
        Assert.NotEmpty(allowed);
        Assert.All(allowed, rule => Assert.Equal(current, rule.IdentityReference));
    }

    [Theory]
    [InlineData(".ct_a.json.staging-40c3a84dbd2b4173b63155b41db03481", true)]
    [InlineData(".ct.staging-name.json.staging-40c3a84dbd2b4173b63155b41db03481", true)]
    [InlineData(".a.b.c.staging-0000000000000000000000000000000f", true)]
    [InlineData("ct_a.json.staging-40c3a84dbd2b4173b63155b41db03481", false)]
    [InlineData(".staging-40c3a84dbd2b4173b63155b41db03481", false)]
    [InlineData("..staging-40c3a84dbd2b4173b63155b41db03481", false)]
    [InlineData(".ct_a.json.staging-40C3A84DBD2B4173B63155B41DB03481", false)]
    [InlineData(".ct_a.json.staging-40c3a84dbd2b4173b63155b41db0348", false)]
    [InlineData(".ct_a.json.staging-40c3a84dbd2b4173b63155b41db034810", false)]
    [InlineData(".ct_a.json.staging-zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz0", false)]
    [InlineData(".ct_a.json.staging-", false)]
    [InlineData(".ct_a.json", false)]
    [InlineData("", false)]
    [InlineData(".staging-40c3a84dbd2b4173b63155b41db03481extra", false)]
    public void IsStagingDirectoryName_contract(string name, bool expected)
        => Assert.Equal(expected, AtomicFile.IsStagingDirectoryName(name));

    [Theory]
    [InlineData("dir/.ct_a.json.staging-40c3a84dbd2b4173b63155b41db03481")]
    [InlineData(".ct_a.json.staging-40c3a84dbd2b4173b63155b41db03481/extra")]
    [InlineData(".ct\\a.json.staging-40c3a84dbd2b4173b63155b41db03481")]
    [InlineData("dir\\.ct_a.json.staging-40c3a84dbd2b4173b63155b41db03481")]
    public void IsStagingDirectoryName_rejects_path_separators(string name)
        => Assert.False(AtomicFile.IsStagingDirectoryName(name));

    private static string AddWorldReadAndGetDacl(string path)
    {
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read,
            AccessControlType.Allow));
        info.SetAccessControl(security);
        return GetWindowsDacl(path);
    }

    private static string GetWindowsDacl(string path)
        => new FileInfo(path).GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
#pragma warning restore CA1416
}
