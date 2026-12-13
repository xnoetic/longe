using System.Diagnostics;
using System.Text;

namespace Longe.LocalStorage.Tests;

public sealed class AtomicFileReplaceRetryTests : IDisposable
{
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorFileNotFound = 2;

    private readonly string _root = OwnerOnlyTempDirectory.Create("longe-atomic-replace-retry-");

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

    [Theory]
    [InlineData(ErrorAccessDenied)]
    [InlineData(ErrorSharingViolation)]
    [InlineData(ErrorLockViolation)]
    public void Short_lived_windows_target_holds_are_the_only_transient_replace_failures(int code)
    {
        Assert.True(AtomicReplaceRetry.IsTransientHold(Hold(code)));
        Assert.True(AtomicReplaceRetry.IsTransientHold(Denied(code)));
    }

    [Fact]
    public void Replace_failures_outside_the_windows_hold_codes_are_never_transient()
    {
        Assert.False(AtomicReplaceRetry.IsTransientHold(new IOException("no win32 code")));
        Assert.False(AtomicReplaceRetry.IsTransientHold(Hold(ErrorFileNotFound)));
        Assert.False(AtomicReplaceRetry.IsTransientHold(Hold(80)));
        Assert.False(AtomicReplaceRetry.IsTransientHold(
            new InvalidOperationException("not an io failure")
            {
                HResult = HResultFor(ErrorSharingViolation),
            }));
        Assert.False(AtomicReplaceRetry.IsTransientHold(
            new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                "identity changed")
            {
                HResult = HResultFor(ErrorSharingViolation),
            }));
        Assert.False(AtomicReplaceRetry.IsTransientHold(
            new AtomicFileExpectationException(
                AtomicFileExpectationKind.Existing,
                "expectation broken")
            {
                HResult = HResultFor(ErrorLockViolation),
            }));
    }

    [Fact]
    public void Bounded_backoff_doubles_from_twenty_milliseconds_and_caps_at_two_hundred()
    {
        Assert.Equal(8, AtomicReplaceRetry.MaxRetries);
        var schedule = Enumerable
            .Range(1, AtomicReplaceRetry.MaxRetries)
            .Select(retry => AtomicReplaceRetry.BackoffBeforeRetry(retry).TotalMilliseconds)
            .ToArray();

        Assert.Equal(new[] { 20d, 40d, 80d, 160d, 200d, 200d, 200d, 200d }, schedule);
        Assert.Equal(1100d, schedule.Sum());
    }

    [Fact]
    public async Task Transient_target_holds_retry_until_a_single_atomic_replacement_succeeds()
    {
        var target = Path.Combine(_root, "retry-success.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var attempts = 0;
        var replacements = 0;
        var delays = new List<TimeSpan>();
        var capture = new AtomicFilePublicationCapture();

        await AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Any,
            capture,
            new AtomicFileTestHooks
            {
                ForceTransientReplaceRetry = true,
                ReplaceRetryDelay = delays.Add,
                BeforeReplaceSyscallAttempt = (_, _) =>
                {
                    if (++attempts <= 3)
                    {
                        throw Hold(ErrorSharingViolation);
                    }
                },
                AfterPublicationSyscallBeforeReceipt = (_, _) => replacements++,
            });

        Assert.Equal(4, attempts);
        Assert.Equal(1, replacements);
        Assert.Equal(new[] { 20d, 40d, 80d }, delays.Select(delay => delay.TotalMilliseconds));
        Assert.Equal("published", await File.ReadAllTextAsync(target));
        Assert.True(capture.PublicationStarted);
        Assert.NotNull(capture.Receipt);
        Assert.Equal(Path.GetFullPath(target), capture.Receipt.Path);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".retry-success.txt.staging-*"));
    }

    [Fact]
    public async Task Access_denied_target_holds_retry_from_the_same_staging_sibling()
    {
        var target = Path.Combine(_root, "retry-access-denied.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var attempts = 0;
        var stagingSources = new HashSet<string>(StringComparer.Ordinal);
        var delays = new List<TimeSpan>();

        await AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                ForceTransientReplaceRetry = true,
                ReplaceRetryDelay = delays.Add,
                BeforeReplaceSyscallAttempt = (staging, _) =>
                {
                    stagingSources.Add(staging);
                    if (++attempts <= 2)
                    {
                        throw Denied(ErrorAccessDenied);
                    }
                },
            });

        Assert.Equal(3, attempts);
        Assert.Single(stagingSources);
        Assert.Equal(new[] { 20d, 40d }, delays.Select(delay => delay.TotalMilliseconds));
        Assert.Equal("published", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Exhausted_transient_retries_rethrow_the_last_failure_without_touching_the_target()
    {
        var target = Path.Combine(_root, "retry-exhausted.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var attempts = 0;
        var replacements = 0;
        var delays = new List<TimeSpan>();
        IOException? lastInjected = null;
        var elapsed = Stopwatch.StartNew();

        var failure = await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                ForceTransientReplaceRetry = true,
                ReplaceRetryDelay = delays.Add,
                BeforeReplaceSyscallAttempt = (_, _) =>
                {
                    attempts++;
                    throw lastInjected = Hold(ErrorLockViolation);
                },
                AfterPublicationSyscallBeforeReceipt = (_, _) => replacements++,
            }).AsTask());
        elapsed.Stop();

        Assert.Equal(9, attempts);
        Assert.Equal(0, replacements);
        Assert.Same(lastInjected, failure);
        Assert.Equal(
            new[] { 20d, 40d, 80d, 160d, 200d, 200d, 200d, 200d },
            delays.Select(delay => delay.TotalMilliseconds));
        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".retry-exhausted.txt.staging-*"));
        Assert.True(
            elapsed.Elapsed < TimeSpan.FromMilliseconds(1000),
            $"bounded backoff must use the injected clock, but the write took {elapsed.Elapsed}");
    }

    [Fact]
    public async Task Replace_failures_without_a_windows_hold_code_fail_on_the_first_attempt()
    {
        var target = Path.Combine(_root, "retry-non-transient.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var attempts = 0;
        var delays = new List<TimeSpan>();
        IOException? injected = null;

        var failure = await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                ForceTransientReplaceRetry = true,
                ReplaceRetryDelay = delays.Add,
                BeforeReplaceSyscallAttempt = (_, _) =>
                {
                    attempts++;
                    throw injected = Hold(ErrorFileNotFound);
                },
            }).AsTask());

        Assert.Equal(1, attempts);
        Assert.Empty(delays);
        Assert.Same(injected, failure);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".retry-non-transient.txt.staging-*"));
    }

    [Fact]
    public async Task Non_windows_hosts_never_retry_a_transient_replace_failure()
    {
        if (OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "retry-posix.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var attempts = 0;
        var delays = new List<TimeSpan>();
        IOException? injected = null;

        var failure = await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                ReplaceRetryDelay = delays.Add,
                BeforeReplaceSyscallAttempt = (_, _) =>
                {
                    attempts++;
                    throw injected = Hold(ErrorSharingViolation);
                },
            }).AsTask());

        Assert.Equal(1, attempts);
        Assert.Empty(delays);
        Assert.Same(injected, failure);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".retry-posix.txt.staging-*"));
    }

    [Fact]
    public async Task Staging_identity_change_inside_the_retry_window_fails_closed()
    {
        var target = Path.Combine(_root, "retry-staging-swap.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var stolen = Path.Combine(_root, "retry-staging-swap-original");
        var attempts = 0;
        var delays = new List<TimeSpan>();

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                ForceTransientReplaceRetry = true,
                ReplaceRetryDelay = delays.Add,
                BeforeReplaceSyscallAttempt = (staging, _) =>
                {
                    attempts++;
                    File.Move(staging, stolen);
                    OwnerOnlyTestFile.WriteAllText(staging, "replacement");
                    throw Hold(ErrorSharingViolation);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Contains("changed between bounded replace retries", failure.Message);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.Equal(1, attempts);
        Assert.Empty(delays);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Displaced_sibling_appearing_inside_the_retry_window_fails_closed()
    {
        var target = Path.Combine(_root, "retry-displaced-intruder.txt");
        await OwnerOnlyTestFile.WriteAllTextAsync(target, "original");
        var attempts = 0;
        var delays = new List<TimeSpan>();

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => AtomicFile.WriteAsync(
            target,
            Text("published"),
            AtomicFilePermissions.OwnerOnly,
            new AtomicFileTestHooks
            {
                ForceTransientReplaceRetry = true,
                ReplaceRetryDelay = delays.Add,
                BeforeReplaceSyscallAttempt = (staging, _) =>
                {
                    attempts++;
                    var displaced = Path.Combine(
                        Path.GetDirectoryName(staging) ?? _root,
                        "displaced");
                    if (!File.Exists(displaced))
                    {
                        OwnerOnlyTestFile.WriteAllText(displaced, "intruder");
                    }

                    throw Hold(ErrorSharingViolation);
                },
            }).AsTask());

        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Contains("displaced sibling appeared between bounded replace retries", failure.Message);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.Equal(1, attempts);
        Assert.Empty(delays);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
    }

    private static int HResultFor(int win32Code) => unchecked((int)0x80070000) | win32Code;

    private static IOException Hold(int win32Code)
        => new($"win32 replace failure {win32Code}", HResultFor(win32Code));

    private static UnauthorizedAccessException Denied(int win32Code)
        => new($"win32 replace denial {win32Code}")
        {
            HResult = HResultFor(win32Code),
        };

    private static Func<FileStream, CancellationToken, ValueTask> Text(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return async (stream, cancellation) =>
            await stream.WriteAsync(bytes, cancellation).ConfigureAwait(false);
    }
}
