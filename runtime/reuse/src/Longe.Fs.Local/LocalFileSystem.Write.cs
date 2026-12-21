using System.Text;
using Longe.LocalStorage;

namespace Longe.Fs.Local;

public sealed partial class LocalFileSystem
{
    /// <inheritdoc />
    public async ValueTask<FsWriteOutcome> WriteTextAsync(
        FsTarget target,
        string content,
        FsWriteIntent? intent = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        var (outcome, before) = await WriteAsync(
            target, Encoding.UTF8.GetBytes(normalized), true, intent, cancellation).ConfigureAwait(false);
        return new FsWriteOutcome(outcome.Created, outcome.Version, before, normalized);
    }

    /// <inheritdoc />
    public async ValueTask<FsBytesWriteOutcome> WriteBytesAsync(
        FsTarget target,
        ReadOnlyMemory<byte> content,
        FsWriteIntent? intent = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return (await WriteAsync(target, content, false, intent, cancellation).ConfigureAwait(false)).Outcome;
    }

    private async ValueTask<(FsBytesWriteOutcome Outcome, string? Before)> WriteAsync(
        FsTarget target,
        ReadOnlyMemory<byte> content,
        bool readBefore,
        FsWriteIntent? intent,
        CancellationToken cancellation)
    {
        return await WithLock(target.TargetKey, async () =>
        {
            cancellation.ThrowIfCancellationRequested();
            ValidateDisplaySpelling(target);
            var exists = File.Exists(target.TargetKey);

            if (intent is FsWriteIntent.CreateIfAbsentIntent && exists)
            {
                throw new FsException(FsErrorCodes.NotObserved, $"target already exists: {target.DisplayPath}");
            }

            var expectation = AtomicFileTargetExpectation.Any;
            GuardedTargetExpectation? guardedTarget = null;
            if (intent is FsWriteIntent.CreateIfAbsentIntent)
            {
                expectation = AtomicFileTargetExpectation.Missing;
            }
            else if (intent is FsWriteIntent.ReplaceIfVersionIntent replace)
            {
                if (!exists)
                {
                    throw new FsException(FsErrorCodes.StaleVersion, $"target is absent: {target.DisplayPath}");
                }

                guardedTarget = CaptureExistingExpectation(target, replace.Version);
                expectation = guardedTarget.Publication;
            }

            Report(new FsIdentityObservation(
                target.TargetKey,
                (intent as FsWriteIntent.ReplaceIfVersionIntent)?.Version,
                exists ? FsIdentityObservationKind.Replace : FsIdentityObservationKind.Create));

            string? before = null;
            if (exists && (readBefore || guardedTarget is not null))
            {
                try
                {
                    var bytes = guardedTarget is null
                        ? await File.ReadAllBytesAsync(target.TargetKey, cancellation).ConfigureAwait(false)
                        : await ReadGuardedFileAsync(target, guardedTarget, cancellation).ConfigureAwait(false);
                    if (readBefore) before = DecodeText(bytes, target.DisplayPath);
                }
                catch (FsException ex) when (ex.Code == FsErrorCodes.NotText)
                {
                    before = null;
                }
            }

            var outcome = await PublishAsync(target, content, exists, expectation, cancellation).ConfigureAwait(false);
            Report(new FsIdentityObservation(
                target.TargetKey,
                outcome.Version,
                FsIdentityObservationKind.Committed));
            return (outcome, before);
        }).ConfigureAwait(false);
    }

    private static async Task<FsBytesWriteOutcome> PublishAsync(
        FsTarget target,
        ReadOnlyMemory<byte> bytes,
        bool exists,
        AtomicFileTargetExpectation expectation,
        CancellationToken cancellation)
    {
        try
        {
            await AtomicFile.WriteAsync(
                target.TargetKey,
                (stream, token) => stream.WriteAsync(bytes, token),
                AtomicFilePermissions.PreserveExisting,
                expectation,
                cancellation).ConfigureAwait(false);
            return new FsBytesWriteOutcome(!exists, Info(target.TargetKey).Version);
        }
        catch (AtomicFileExpectationException ex)
        {
            throw new FsException(
                ex.Expectation == AtomicFileExpectationKind.Missing
                    ? FsErrorCodes.NotObserved
                    : FsErrorCodes.StaleVersion,
                $"guarded write target changed before publication: {target.DisplayPath}",
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Map(ex);
        }
    }
}
