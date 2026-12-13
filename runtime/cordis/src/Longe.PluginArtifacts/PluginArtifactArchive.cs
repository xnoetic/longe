using System.Buffers.Binary;
using System.IO.Compression;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Longe.LocalStorage;
using Longe.PluginPackages;

namespace Longe.PluginArtifacts;

/// <summary>Bounded ZIP transport for an immutable plugin package snapshot.</summary>
public static class PluginArtifactArchive
{
    public const int MaximumFileBytes = 8 * 1024 * 1024;
    public const int MaximumTotalBytes = 64 * 1024 * 1024;
    public const int MaximumEntries = 1024;
    public const int MaximumDepth = 32;
    public const int MaximumArchiveBytes = 64 * 1024 * 1024;
    public const string ManifestPath = "longe-plugin.json";

    private const int MaximumManifestBytes = MaximumFileBytes;
    private const int UnixFileTypeMask = 0xf000;
    private const int UnixRegularFile = 0x8000;
    private const int WindowsDirectory = 0x10;
    private const int WindowsDevice = 0x40;
    private const int WindowsReparsePoint = 0x400;
    private const uint CentralDirectorySignature = 0x02014b50;
    private const uint EndOfCentralDirectorySignature = 0x06054b50;
    private const uint Zip64EndOfCentralDirectoryLocatorSignature = 0x07064b50;
    private const ushort Zip64ExtraFieldId = 0x0001;

    /// <summary>Creates a stable ZIP containing only the snapshot's exact files.</summary>
    public static byte[] Encode(LocalContentSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var path in snapshot.Paths.Order(StringComparer.Ordinal))
            {
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                entry.LastWriteTime = DateTimeOffset.UnixEpoch.AddYears(10);
                entry.ExternalAttributes = 0;
                using var stream = entry.Open();
                var bytes = snapshot.ReadBytes(path);
                stream.Write(bytes);
            }
        }

        if (output.Length > MaximumArchiveBytes)
            throw new InvalidDataException("Compressed plugin archive exceeds 64 MiB.");
        return output.ToArray();
    }

    /// <summary>Reads a bounded ZIP into an immutable portable snapshot; directories and links are rejected.</summary>
    public static LocalContentSnapshot Decode(ReadOnlyMemory<byte> archiveBytes)
    {
        if (archiveBytes.Length is 0 or > MaximumArchiveBytes)
            throw new InvalidDataException("Plugin archive size is invalid.");

        PreflightCentralDirectory(archiveBytes.Span);
        using var input = new MemoryStream(archiveBytes.ToArray(), writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count is 0 or > MaximumEntries)
            throw new InvalidDataException("Plugin archive entry count is invalid.");

        var files = new List<KeyValuePair<string, byte[]>>(archive.Entries.Count);
        long total = 0;
        long actualTotal = 0;
        foreach (var entry in archive.Entries)
        {
            var path = entry.FullName;
            ValidateEntry(path, entry.ExternalAttributes);
            if (entry.Length is < 0 or > MaximumFileBytes)
                throw new InvalidDataException("Plugin archive entry exceeds 8 MiB.");
            total = checked(total + entry.Length);
            if (total > MaximumTotalBytes)
                throw new InvalidDataException("Plugin archive exceeds 64 MiB expanded.");

            using var source = entry.Open();
            using var destination = new MemoryStream((int)entry.Length);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = source.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                if (destination.Length + read > MaximumFileBytes
                    || actualTotal + read > MaximumTotalBytes)
                    throw new InvalidDataException("Plugin archive expands beyond the bounded snapshot limits.");
                destination.Write(buffer, 0, read);
                actualTotal += read;
            }

            if (destination.Length != entry.Length)
                throw new InvalidDataException("Plugin archive entry length does not match its directory record.");
            files.Add(new(path, destination.ToArray()));
        }

        try
        {
            return LocalContentSnapshot.FromFiles(files);
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("Plugin archive contains an invalid or colliding path.", error);
        }
    }

    /// <summary>Checks raw manifest identity and calculates the two package digests used by publication.</summary>
    public static PluginArtifactDigests Inspect(
        ReadOnlyMemory<byte> archiveBytes,
        string expectedPackageId,
        string expectedVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedPackageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedVersion);
        var snapshot = Decode(archiveBytes);
        byte[] manifest;
        try
        {
            manifest = snapshot.ReadBytes(ManifestPath);
        }
        catch (FileNotFoundException error)
        {
            throw new InvalidDataException("Plugin archive has no root longe-plugin.json.", error);
        }

        if (manifest.Length is 0 or > MaximumManifestBytes)
            throw new InvalidDataException("Plugin manifest size is invalid.");

        using var document = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = MaximumDepth });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Plugin manifest must be a JSON object.");
        ValidateUniqueProperties(root);
        var packageId = RequiredString(root, "packageId");
        var version = RequiredString(root, "version");
        var kind = RequiredString(root, "kind");
        if (!string.Equals(packageId, expectedPackageId, StringComparison.Ordinal)
            || !string.Equals(version, expectedVersion, StringComparison.Ordinal)
            || !IsValidPackageId(packageId) || !IsCanonicalVersion(version)
            || kind is not ("assembly" or "bundle"))
            throw new InvalidDataException("Plugin manifest identity does not match the requested release.");

        var payload = LocalContentSnapshot.FromFiles(snapshot.Paths
            .Where(static path => !string.Equals(path, ManifestPath, StringComparison.Ordinal))
            .Select(path => new KeyValuePair<string, byte[]>(path, snapshot.ReadBytes(path))));
        return new(
            snapshot,
            packageId,
            version,
            kind,
            PackageContent.ComputeManifestDigest(manifest),
            PackageContent.ComputeDigest(payload),
            Convert.ToHexStringLower(SHA256.HashData(archiveBytes.Span)));
    }

    /// <summary>Safely captures a generated package directory using LocalStorage identity fences.</summary>
    public static ValueTask<LocalContentSnapshot> ReadDirectoryAsync(
        string directory,
        CancellationToken cancellationToken = default)
        => LocalContentSnapshot.CaptureArtifactDirectoryAsync(directory, cancellationToken);

    /// <summary>Publishes snapshot files through owner-only atomic file writes beneath an exact private root.</summary>
    public static async ValueTask WriteDirectoryAsync(
        LocalContentSnapshot snapshot,
        string directory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var root = Path.GetFullPath(directory);
        OwnerOnlyPath.EnsureDirectory(root);
        var rootIdentity = OwnerOnlyPath.CaptureDirectory(root);
        foreach (var path in snapshot.Paths.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var components = path.Split('/');
            var current = root;
            for (var index = 0; index < components.Length - 1; index++)
            {
                current = Path.Combine(current, components[index]);
                OwnerOnlyPath.EnsureDirectory(current);
            }

            OwnerOnlyPath.ValidateDirectory(root, rootIdentity);
            var target = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            var bytes = snapshot.ReadBytes(path);
            await AtomicFile.WriteAsync(
                target,
                (stream, token) => stream.WriteAsync(bytes, token),
                AtomicFilePermissions.OwnerOnly,
                AtomicFileTargetExpectation.Missing,
                cancellationToken).ConfigureAwait(false);
        }

        OwnerOnlyPath.ValidateDirectory(root, rootIdentity);
    }

    private static void ValidateEntry(string path, int attributes)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.EndsWith('/')
            || path.StartsWith('/')
            || path.Contains('\\') || path.Contains('\0')
            || path.Contains(':')
            || path.Split('/').Length > MaximumDepth
            || path.Split('/').Any(static component => component is "" or "." or ".."))
            throw new InvalidDataException("Plugin archive contains a rooted, directory, or traversing path.");

        var unixType = (attributes >> 16) & UnixFileTypeMask;
        if ((unixType != 0 && unixType != UnixRegularFile)
            || (attributes & (WindowsDirectory | WindowsDevice | WindowsReparsePoint)) != 0)
            throw new InvalidDataException("Plugin archive contains a link or non-regular entry.");
    }

    private static void PreflightCentralDirectory(ReadOnlySpan<byte> bytes)
    {
        const int endRecordLength = 22;
        var firstCandidate = Math.Max(0, bytes.Length - endRecordLength - ushort.MaxValue);
        var endRecord = -1;
        for (var index = bytes.Length - endRecordLength; index >= firstCandidate; index--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[index..]) != EndOfCentralDirectorySignature)
                continue;
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(index + 20)..]);
            if (index + endRecordLength + commentLength != bytes.Length)
                throw new InvalidDataException("Plugin archive ZIP end record has an inconsistent comment length.");
            endRecord = index;
            break;
        }

        if (endRecord < 0)
            throw new InvalidDataException("Plugin archive has no valid ZIP end record.");
        if (endRecord >= 20
            && BinaryPrimitives.ReadUInt32LittleEndian(bytes[(endRecord - 20)..]) == Zip64EndOfCentralDirectoryLocatorSignature)
            throw new InvalidDataException("ZIP64 plugin archives are not supported.");

        var diskNumber = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(endRecord + 4)..]);
        var centralDisk = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(endRecord + 6)..]);
        var diskEntryCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(endRecord + 8)..]);
        var totalEntryCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(endRecord + 10)..]);
        var centralDirectorySize = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(endRecord + 12)..]);
        var centralDirectoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(endRecord + 16)..]);
        if (diskNumber != 0 || centralDisk != 0 || diskEntryCount != totalEntryCount)
            throw new InvalidDataException("Multidisk plugin archives are not supported.");
        if (totalEntryCount == ushort.MaxValue || centralDirectorySize == uint.MaxValue
            || centralDirectoryOffset == uint.MaxValue)
            throw new InvalidDataException("ZIP64 plugin archives are not supported.");

        var directoryEnd = (long)centralDirectoryOffset + centralDirectorySize;
        if (directoryEnd != endRecord || directoryEnd < centralDirectoryOffset)
            throw new InvalidDataException("Plugin archive central-directory bounds are invalid.");

        long cursor = centralDirectoryOffset;
        var recordCount = 0;
        while (cursor < directoryEnd)
        {
            if (directoryEnd - cursor < 46
                || BinaryPrimitives.ReadUInt32LittleEndian(bytes[(int)cursor..]) != CentralDirectorySignature)
                throw new InvalidDataException("Plugin archive central-directory record is invalid.");

            var record = bytes[(int)cursor..];
            var compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(record[20..]);
            var uncompressedSize = BinaryPrimitives.ReadUInt32LittleEndian(record[24..]);
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(record[28..]);
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(record[30..]);
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(record[32..]);
            var entryDisk = BinaryPrimitives.ReadUInt16LittleEndian(record[34..]);
            var localHeaderOffset = BinaryPrimitives.ReadUInt32LittleEndian(record[42..]);
            if (entryDisk != 0)
                throw new InvalidDataException("Multidisk plugin archives are not supported.");
            if (compressedSize == uint.MaxValue || uncompressedSize == uint.MaxValue
                || localHeaderOffset == uint.MaxValue)
                throw new InvalidDataException("ZIP64 plugin archives are not supported.");

            var recordLength = 46L + nameLength + extraLength + commentLength;
            if (cursor + recordLength > directoryEnd)
                throw new InvalidDataException("Plugin archive central-directory record exceeds its bounds.");
            var extraStart = checked((int)cursor + 46 + nameLength);
            var extraEnd = extraStart + extraLength;
            for (var extra = extraStart; extra < extraEnd;)
            {
                if (extraEnd - extra < 4)
                    throw new InvalidDataException("Plugin archive extra field is malformed.");
                var fieldId = BinaryPrimitives.ReadUInt16LittleEndian(bytes[extra..]);
                var fieldLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(extra + 2)..]);
                if (fieldId == Zip64ExtraFieldId)
                    throw new InvalidDataException("ZIP64 plugin archives are not supported.");
                extra += 4 + fieldLength;
                if (extra > extraEnd)
                    throw new InvalidDataException("Plugin archive extra field exceeds its bounds.");
            }

            cursor += recordLength;
            if (++recordCount > MaximumEntries)
                throw new InvalidDataException("Plugin archive entry count is invalid.");
        }

        if (cursor != directoryEnd || recordCount == 0 || recordCount != totalEntryCount)
            throw new InvalidDataException("Plugin archive central-directory count is invalid.");
    }

    private static bool IsValidPackageId(string value)
    {
        if (value.Length is 0 or > 214) return false;
        var labels = value.Split('.');
        return labels.Length >= 2 && labels.All(static label => label.Length > 0
            && label[0] != '-' && label[^1] != '-'
            && label.All(static character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'));
    }

    private static bool IsCanonicalVersion(string value)
    {
        if (value.Length is 0 or > 128 || value != value.Trim() || value.Any(static character => character is < ' ' or > '~'))
            return false;
        var build = value.Split('+');
        if (build.Length > 2 || build.Length == 2 && !IsIdentifiers(build[1], allowNumericLeadingZero: true))
            return false;
        var prerelease = build[0].Split('-', 2);
        if (prerelease.Length == 2 && !IsIdentifiers(prerelease[1], allowNumericLeadingZero: false))
            return false;
        var core = prerelease[0].Split('.');
        return core.Length == 3 && core.All(static component => component.Length > 0
            && (component.Length == 1 || component[0] != '0')
            && component.All(static character => character is >= '0' and <= '9')
            && int.TryParse(component, NumberStyles.None, CultureInfo.InvariantCulture, out _));
    }

    private static bool IsIdentifiers(string value, bool allowNumericLeadingZero)
        => value.Split('.').All(identifier => identifier.Length > 0
            && identifier.All(static character => character is >= '0' and <= '9'
                or >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '-')
            && (allowNumericLeadingZero || identifier.Length == 1 || identifier[0] != '0'
                || identifier.Any(static character => character is < '0' or > '9')));

    private static string RequiredString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new InvalidDataException($"Plugin manifest field '{name}' is invalid.");

    private static void ValidateUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Plugin manifest contains duplicate properties.");
                ValidateUniqueProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray()) ValidateUniqueProperties(child);
        }
    }
}

/// <summary>Exact package identity and existing dual digests calculated from raw archive bytes.</summary>
public sealed record PluginArtifactDigests(
    LocalContentSnapshot Snapshot,
    string PackageId,
    string Version,
    string Kind,
    string ManifestDigest,
    string ContentDigest,
    string ArtifactDigest);
