using System.Text.Json;

namespace Longe.Core;

public sealed class ProductionProfileException(string code, string message, bool readOnly = false) : Exception(message)
{
    public string Code { get; } = code;
    public bool ReadOnly { get; } = readOnly;
}

public sealed record ProductionProfileMarker(int FormatVersion, string Kind);

/// <summary>
/// S-54, R-51 (D-103 §9 #3, #8; D-16). Formal desktop profile stored separately from .longe-dev-v1
/// with explicit format versioning, 0700 directory mode, no owner.key and no endpoint.json.
/// </summary>
public static class ProductionProfile
{
    public const string Marker = ".longe-profile-v1";
    public const string KindProduction = "production";
    public const int CurrentFormatVersion = 1;
    public static readonly TimeSpan DefaultLockWait = TimeSpan.FromSeconds(5);

    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode DirMode700 = FileMode600 | UnixFileMode.UserExecute;

    public static string DefaultHome() => ResolveDefaultHome(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        OperatingSystem.IsMacOS());

    internal static string ResolveDefaultHome(string userProfile, bool isMacOs) =>
        Path.GetFullPath(isMacOs
            ? Path.Combine(userProfile, "Library", "Application Support", "Longe")
            : Path.Combine(userProfile, ".local", "share", "longe"));

    /// <summary>Whether anything exists at the path (directory, file, or even a broken symlink).</summary>
    public static bool ExistsAtPath(string path)
    {
        try
        {
            if (Directory.Exists(path) || File.Exists(path)) return true;
            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget != null) return true;
            var fileInfo = new FileInfo(path);
            return fileInfo.LinkTarget != null;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static bool HasMarker(string home, string name)
    {
        var path = Path.Combine(home, name);
        return ExistsAtPath(path);
    }

    /// <summary>
    /// R-51 (S-1). Only called on the "Longe" (home) entry when the directory genuinely does not exist.
    /// Existing, broken, symlinked or unreadable paths are never initialized or overwritten.
    /// </summary>
    public static void InitializeIfAbsentForHome(string home)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (ExistsAtPath(home))
            throw new ProductionProfileException("READ_ONLY", "Existing profile directory cannot be reinitialized.", readOnly: true);

        var parent = Path.GetDirectoryName(Path.GetFullPath(home));
        if (string.IsNullOrEmpty(parent))
            throw new ProductionProfileException("INVALID_PROFILE", "Invalid profile path.", readOnly: true);
        Directory.CreateDirectory(parent);

        var staging = Path.GetFullPath(home) + ".new-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging, DirMode700);
        try
        {
            File.SetUnixFileMode(staging, DirMode700);
            var appsDir = Path.Combine(staging, "applications");
            Directory.CreateDirectory(appsDir, DirMode700);
            File.SetUnixFileMode(appsDir, DirMode700);
            WriteMarker(staging, new ProductionProfileMarker(CurrentFormatVersion, KindProduction));
            // Deliberately NO owner.key and NO endpoint.json in production profiles (R-51).
            Directory.Move(staging, home);
        }
        catch
        {
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    public static ProductionProfileMarker ReadAndValidateMarker(string home)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var info = new DirectoryInfo(home);
        if (!info.Exists || info.LinkTarget != null)
            throw new ProductionProfileException("READ_ONLY", "Profile directory is missing or unsafe.", readOnly: true);
        if ((info.UnixFileMode & ~DirMode700) != 0)
            throw new ProductionProfileException("INVALID_PROFILE", "Profile directory permissions must be 0700 or stricter.", readOnly: true);

        // Hard mutual exclusion against development profiles (R-51, R-54).
        if (HasMarker(home, DevelopmentProfile.Marker))
            throw new ProductionProfileException("INVALID_PROFILE", "Development profile marker is forbidden in production mode.", readOnly: true);
        if (HasMarker(home, DevelopmentProfile.OwnerKey))
            throw new ProductionProfileException("INVALID_PROFILE", "owner.key is forbidden in production profile.", readOnly: true);

        var markerPath = Path.Combine(home, Marker);
        var markerInfo = new FileInfo(markerPath);
        if (!markerInfo.Exists || markerInfo.LinkTarget != null || markerInfo.Length is <= 0 or > 4096)
            throw new ProductionProfileException("READ_ONLY", "Profile marker is missing, symlinked, or invalid.", readOnly: true);

        ProductionProfileMarker marker;
        try
        {
            var bytes = File.ReadAllBytes(markerPath);
            marker = JsonSerializer.Deserialize<ProductionProfileMarker>(bytes, DevelopmentProfile.Json)
                ?? throw new JsonException("Missing marker document.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new ProductionProfileException("READ_ONLY", "Profile marker cannot be parsed.", readOnly: true);
        }

        if (!string.Equals(marker.Kind, KindProduction, StringComparison.Ordinal))
            throw new ProductionProfileException("INVALID_PROFILE", "Unexpected profile kind.", readOnly: true);
        if (marker.FormatVersion < 1)
            throw new ProductionProfileException("READ_ONLY", "Invalid profile format version.", readOnly: true);
        if (marker.FormatVersion > CurrentFormatVersion)
            throw new ProductionProfileException(
                "PROFILE_TOO_NEW",
                $"Profile format v{marker.FormatVersion} is newer than supported v{CurrentFormatVersion}; upgrade Longe to write.",
                readOnly: true);
        return marker;
    }

    /// <summary>
    /// R-51. Validates profile safety/compatibility and acquires host.lock with bounded wait.
    /// Never writes anything when the directory is damaged, mismatched, or from a newer format version.
    /// </summary>
    public static FileStream Acquire(string home, TimeSpan? lockWait = null)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        _ = ReadAndValidateMarker(home);
        var path = Path.Combine(home, "host.lock");
        if (new FileInfo(path).LinkTarget != null)
            throw new ProductionProfileException("INVALID_PROFILE", "Invalid host.lock symlink.", readOnly: true);

        var limit = lockWait ?? DefaultLockWait;
        var deadline = Environment.TickCount64 + Math.Max(0, (long)limit.TotalMilliseconds);
        while (true)
        {
            try
            {
                return new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    UnixCreateMode = FileMode600
                });
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(50);
            }
            catch (IOException)
            {
                throw new ProductionProfileException("HOST_LOCKED", "Another Longe Host instance holds host.lock.");
            }
        }
    }

    internal static void WriteMarker(string home, ProductionProfileMarker marker)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(marker, DevelopmentProfile.Json);
        var path = Path.Combine(home, Marker);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = FileMode600
            }))
            {
                stream.Write(bytes);
                stream.Write("\n"u8);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
