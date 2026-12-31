using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Longe.LocalStorage;

namespace Longe.Core;

// M15-11 (#339 Part 2), Host R-94, Shiye R-21 / R-22, Workbench R-65.
// Executable C# decision core mirroring `formal/Formal/ManuscriptTypeset.lean` 1:1,
// plus strict OS-level staged-file validation (no-follow regular file strictly inside
// the worker's private directory, st_nlink == 1, OwnerOnlyPath identity check,
// bounded size, constant-time SHA-256 verification, and immediate deletion).

public enum TypesetInitiator
{
    User,
    Agent
}

public enum TypesetActionKind
{
    Typeset,
    Publish
}

public enum TypesetStagedFileKind
{
    RegularInPrivateDir,
    OutsidePrivateDir,
    PathTraversal,
    Symlink,
    Hardlink,
    SpecialOrMissing
}

public enum TypesetStagedFileVerdict
{
    AdmitFile,
    RejectOutside,
    RejectTraversal,
    RejectSymlink,
    RejectHardlink,
    RejectMissing,
    RejectDigestMismatch,
    RejectSizeLimit
}

public enum TypesetVerdict
{
    Allow,
    DenyPublishNotAllowed,
    DenyAppInactive,
    DenyAccountNotSignedIn,
    DenyAccountSlotNotConsented,
    DenyConsentMissingOrMismatch,
    DenyAgentWriteGrantMissing,
    DenyTurnLimitExceeded,
    DenyRateLimited,
    DenyFileInvalid,
    DenyDigestMismatch,
    DenySizeLimit
}

public enum TypesetStaleStatus
{
    Fresh,
    Stale
}

public sealed record TypesetConsentBinding(
    string ManuscriptId,
    string DestinationId,
    string AccountKey);

public sealed record TypesetConsentRecord(
    TypesetConsentBinding Binding,
    bool Revoked);

public sealed record StagedFileInspection(
    TypesetStagedFileKind Kind,
    TypesetStagedFileVerdict Verdict,
    byte[]? Bytes,
    string? ComputedDigest);

public static class ManuscriptTypesetPolicy
{
    /// <summary>Workbench R-65. Maximum number of Agent-initiated typeset calls in a single turn.</summary>
    public const int MaxAgentTypesetsPerTurn = 20;

    /// <summary>Host R-94. Maximum allowed staged manuscript file size (1 MiB, aligned with R-79 &amp; Dengxia).</summary>
    public const int MaxStagedFileBytes = AppNetworkPolicy.DefaultMaxRequestBytes;

    /// <summary>Shiye R-21. Exact (manuscript, destination, account) consent match, never matching revoked records.</summary>
    public static bool ConsentMatches(TypesetConsentRecord? consent, TypesetConsentBinding target) =>
        consent is not null
        && !consent.Revoked
        && string.Equals(consent.Binding.ManuscriptId, target.ManuscriptId, StringComparison.Ordinal)
        && string.Equals(consent.Binding.DestinationId, target.DestinationId, StringComparison.Ordinal)
        && string.Equals(consent.Binding.AccountKey, target.AccountKey, StringComparison.Ordinal);

    /// <summary>Host R-94. Staged-file gate mirroring <c>Formal.ManuscriptTypeset.validateStagedFile</c>.</summary>
    public static TypesetStagedFileVerdict ValidateStagedFile(
        TypesetStagedFileKind kind,
        bool digestMatches,
        bool withinSize) => kind switch
    {
        TypesetStagedFileKind.OutsidePrivateDir => TypesetStagedFileVerdict.RejectOutside,
        TypesetStagedFileKind.PathTraversal => TypesetStagedFileVerdict.RejectTraversal,
        TypesetStagedFileKind.Symlink => TypesetStagedFileVerdict.RejectSymlink,
        TypesetStagedFileKind.Hardlink => TypesetStagedFileVerdict.RejectHardlink,
        TypesetStagedFileKind.SpecialOrMissing => TypesetStagedFileVerdict.RejectMissing,
        TypesetStagedFileKind.RegularInPrivateDir =>
            !withinSize ? TypesetStagedFileVerdict.RejectSizeLimit
            : !digestMatches ? TypesetStagedFileVerdict.RejectDigestMismatch
            : TypesetStagedFileVerdict.AdmitFile,
        _ => TypesetStagedFileVerdict.RejectMissing
    };

    /// <summary>Host R-94, Shiye R-21, Workbench R-65. Top-level admission gate mirroring
    /// <c>Formal.ManuscriptTypeset.admitAction</c>. Typeset consent NEVER authorizes publish.</summary>
    public static TypesetVerdict AdmitAction(
        TypesetActionKind action,
        TypesetInitiator initiator,
        bool appActive,
        bool accountSignedIn,
        bool accountSlotConsented,
        TypesetConsentRecord? consent,
        TypesetConsentBinding target,
        bool agentHasWriteGrant,
        int turnTypesetCount,
        bool withinRateLimit,
        TypesetStagedFileKind fileKind,
        bool fileDigestMatches,
        bool fileWithinSize)
    {
        if (action == TypesetActionKind.Publish) return TypesetVerdict.DenyPublishNotAllowed;
        if (!appActive) return TypesetVerdict.DenyAppInactive;
        if (!accountSignedIn) return TypesetVerdict.DenyAccountNotSignedIn;
        if (!accountSlotConsented) return TypesetVerdict.DenyAccountSlotNotConsented;
        if (!ConsentMatches(consent, target)) return TypesetVerdict.DenyConsentMissingOrMismatch;
        if (initiator == TypesetInitiator.Agent && !agentHasWriteGrant) return TypesetVerdict.DenyAgentWriteGrantMissing;
        if (initiator == TypesetInitiator.Agent && turnTypesetCount >= MaxAgentTypesetsPerTurn) return TypesetVerdict.DenyTurnLimitExceeded;
        if (!withinRateLimit) return TypesetVerdict.DenyRateLimited;
        return ValidateStagedFile(fileKind, fileDigestMatches, fileWithinSize) switch
        {
            TypesetStagedFileVerdict.AdmitFile => TypesetVerdict.Allow,
            TypesetStagedFileVerdict.RejectDigestMismatch => TypesetVerdict.DenyDigestMismatch,
            TypesetStagedFileVerdict.RejectSizeLimit => TypesetVerdict.DenySizeLimit,
            _ => TypesetVerdict.DenyFileInvalid
        };
    }

    /// <summary>Host R-94. Outbound HTTP requests are permitted if and only if verdict is <see cref="TypesetVerdict.Allow"/>.</summary>
    public static bool OutboundRequestsSent(TypesetVerdict verdict) => verdict == TypesetVerdict.Allow;

    /// <summary>Shiye R-22. Any edit changes the manuscript digest, immediately marking prior typeset output stale.</summary>
    public static TypesetStaleStatus ResultFreshness(bool recordedDigestMatchesCurrent) =>
        recordedDigestMatchesCurrent ? TypesetStaleStatus.Fresh : TypesetStaleStatus.Stale;

    /// <summary>Host R-94. Validates that <paramref name="relativePath"/> names a real regular file strictly
    /// inside <paramref name="workerPrivateDir"/> (no traversal, no absolute path, no symlink component,
    /// <c>st_nlink == 1</c>, bounded size, constant-time SHA-256 match). Reads the exact bytes and deletes
    /// the validated regular file inside <paramref name="workerPrivateDir"/> immediately; NEVER deletes or
    /// opens paths outside <paramref name="workerPrivateDir"/> or symlinks/hardlinks.</summary>
    public static StagedFileInspection InspectReadAndDeleteStagedFile(
        string workerPrivateDir,
        string? relativePath,
        string? expectedSha256Hex,
        int maxBytes = MaxStagedFileBytes)
    {
        if (string.IsNullOrWhiteSpace(workerPrivateDir))
            return new(TypesetStagedFileKind.OutsidePrivateDir, TypesetStagedFileVerdict.RejectOutside, null, null);
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Length > 256 ||
            relativePath.Any(c => char.IsControl(c) || c == '\\' || c == ':'))
            return new(TypesetStagedFileKind.PathTraversal, TypesetStagedFileVerdict.RejectTraversal, null, null);

        if (Path.IsPathRooted(relativePath) || relativePath.StartsWith('/') || relativePath.StartsWith('~'))
            return new(TypesetStagedFileKind.OutsidePrivateDir, TypesetStagedFileVerdict.RejectOutside, null, null);

        var segments = relativePath.Split('/');
        if (segments.Length == 0 || segments.Any(s =>
            string.IsNullOrEmpty(s) || s is "." or ".." || s.Trim() != s))
            return new(TypesetStagedFileKind.PathTraversal, TypesetStagedFileVerdict.RejectTraversal, null, null);

        var rootFull = Path.GetFullPath(workerPrivateDir);
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        if (LocalPathProbe.InspectKind(rootFull) != LocalPathEntryKind.Directory)
            return new(TypesetStagedFileKind.SpecialOrMissing, TypesetStagedFileVerdict.RejectMissing, null, null);

        // Walk each path segment so symlink directories or symlink leaf files are caught before open().
        var current = rootFull;
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            var fullCurrent = Path.GetFullPath(current);
            if (!fullCurrent.StartsWith(rootWithSep, StringComparison.Ordinal))
                return new(TypesetStagedFileKind.OutsidePrivateDir, TypesetStagedFileVerdict.RejectOutside, null, null);

            var kind = LocalPathProbe.InspectKind(fullCurrent);
            if (kind == LocalPathEntryKind.SymbolicLink)
                return new(TypesetStagedFileKind.Symlink, TypesetStagedFileVerdict.RejectSymlink, null, null);
            if (i < segments.Length - 1)
            {
                if (kind != LocalPathEntryKind.Directory)
                    return new(TypesetStagedFileKind.SpecialOrMissing, TypesetStagedFileVerdict.RejectMissing, null, null);
            }
            else
            {
                if (kind != LocalPathEntryKind.RegularFile)
                    return new(TypesetStagedFileKind.SpecialOrMissing, TypesetStagedFileVerdict.RejectMissing, null, null);
            }
        }

        var validatedPath = Path.GetFullPath(current);
        var safeToDeleteRegularFile = false;
        try
        {
            var rootInfo = LocalPathProbe.Inspect(rootFull);
            var parentPath = Path.GetDirectoryName(validatedPath)!;
            var parentInfo = LocalPathProbe.Inspect(parentPath);
            var leafInfo = LocalPathProbe.Inspect(validatedPath);
            if (leafInfo.Kind != LocalPathEntryKind.RegularFile)
                return new(TypesetStagedFileKind.SpecialOrMissing, TypesetStagedFileVerdict.RejectMissing, null, null);

            var entry = OwnerOnlyPath.CaptureFile(validatedPath, tightenPermissions: false);
            using var handle = RegularFileReader.OpenRead(validatedPath);
            OwnerOnlyPath.ValidateFile(handle, entry, tightenPermissions: false);

            var linkCount = LinkCount(handle);
            if (linkCount > 1)
                return new(TypesetStagedFileKind.Hardlink, TypesetStagedFileVerdict.RejectHardlink, null, null);
            if (linkCount != 1)
                return new(TypesetStagedFileKind.SpecialOrMissing, TypesetStagedFileVerdict.RejectMissing, null, null);

            // Confirmed single-link regular file owned strictly inside workerPrivateDir.
            safeToDeleteRegularFile = true;

            if (handle.Length > maxBytes)
                return new(TypesetStagedFileKind.RegularInPrivateDir, TypesetStagedFileVerdict.RejectSizeLimit, null, null);

            var version = OwnerOnlyPath.CaptureContentVersion(handle);
            var bytes = new byte[(int)handle.Length];
            handle.ReadExactly(bytes);

            OwnerOnlyPath.ValidateFile(handle, entry, tightenPermissions: false);
            if (LinkCount(handle) != 1)
                return new(TypesetStagedFileKind.Hardlink, TypesetStagedFileVerdict.RejectHardlink, null, null);
            if (!version.Equals(OwnerOnlyPath.CaptureContentVersion(handle)) ||
                LocalPathProbe.Inspect(rootFull) != rootInfo ||
                LocalPathProbe.Inspect(parentPath) != parentInfo ||
                LocalPathProbe.Inspect(validatedPath) != leafInfo)
            {
                return new(TypesetStagedFileKind.RegularInPrivateDir, TypesetStagedFileVerdict.RejectDigestMismatch, null, null);
            }

            var actualHex = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var expectedValid = expectedSha256Hex is { Length: 64 } && expectedSha256Hex.All(char.IsAsciiHexDigitLower);
            var digestMatch = expectedValid && CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actualHex),
                Encoding.ASCII.GetBytes(expectedSha256Hex!));

            if (!digestMatch)
                return new(TypesetStagedFileKind.RegularInPrivateDir, TypesetStagedFileVerdict.RejectDigestMismatch, null, actualHex);

            return new(TypesetStagedFileKind.RegularInPrivateDir, TypesetStagedFileVerdict.AdmitFile, bytes, actualHex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(TypesetStagedFileKind.SpecialOrMissing, TypesetStagedFileVerdict.RejectMissing, null, null);
        }
        finally
        {
            if (safeToDeleteRegularFile)
            {
                try
                {
                    if (LocalPathProbe.InspectKind(validatedPath) == LocalPathEntryKind.RegularFile)
                        File.Delete(validatedPath);
                }
                catch
                {
                    // Best-effort cleanup of validated staging file; never hide primary verdict.
                }
            }
        }
    }

    // Same POSIX fstat/statx st_nlink check used by Longe.Agent.ProjectFiles (fails closed on unknown OS).
    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int MacStat(int fd, [Out] byte[] result);

    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int Mac64Stat(int fd, [Out] byte[] result);

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int LinuxStat(int fd, string name, int flags, uint mask, [Out] byte[] result);

    private static long LinkCount(FileStream stream)
    {
        var fd = stream.SafeFileHandle.DangerousGetHandle().ToInt32();
        var buf = new byte[512];
        if (OperatingSystem.IsMacOS())
        {
            var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? MacStat(fd, buf)
                : Mac64Stat(fd, buf);
            if (result == 0) return BitConverter.ToUInt16(buf, 6);
        }
        else if (OperatingSystem.IsLinux())
        {
            const int atEmptyPath = 0x1000;
            const uint statxNlink = 4;
            if (LinuxStat(fd, "", atEmptyPath, statxNlink, buf) == 0 &&
                (BitConverter.ToUInt32(buf) & statxNlink) != 0)
            {
                return BitConverter.ToUInt32(buf, 16);
            }
        }
        return -1;
    }
}
