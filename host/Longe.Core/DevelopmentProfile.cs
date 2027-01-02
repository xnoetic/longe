using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Longe.Core;

/// <summary>Local debug builds only. No auto-migration, default credentials or remote listeners.</summary>
public static class DevelopmentProfile
{
    public const string Marker = ".longe-dev-v1";
    // D-59. Stable local development endpoint so a restart does not change browser origin or port.
    public const int DefaultPort = 17310;
    public const string OwnerKey = "owner.key";
    public const string Endpoint = "endpoint.json";
    public const string Registry = "registry.json";
    public const string Draft = "content.json";
    public const string Scratchpad = "scratchpad.json";
    public const string PreviousDraft = "workbench.json";
    const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    const UnixFileMode DirMode700 = FileMode600 | UnixFileMode.UserExecute;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        TypeInfoResolver = CoreJsonContext.Default
    };

    public static string Home()
    {
        var home = Environment.GetEnvironmentVariable("LONGE_DEV_HOME");
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") != "Development" ||
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") != "Development" ||
            string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home) ||
            Path.GetDirectoryName(home) is null)
            throw new InvalidOperationException("Explicit local development profile required.");
        return Path.GetFullPath(home);
    }

    public static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    // D-59. Explicit LONGE_DEV_PORT wins (0 means ephemeral). Otherwise only the default
    // development profile pins DefaultPort; custom and test profiles stay ephemeral.
    public static int Port(string home) => ResolvePort(home,
        Environment.GetEnvironmentVariable("LONGE_DEV_PORT"),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static int ResolvePort(string home,string? configured,string userProfile)
    {
        if (configured != null)
        {
            if (!int.TryParse(configured,System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,out var port) ||
                (port != 0 && port is < 1024 or > 65535))
                throw new InvalidOperationException("Invalid local development port.");
            return port;
        }
        var defaultHome = Path.GetFullPath(Path.Combine(
            userProfile,".local","share","longe-host","development"));
        return string.Equals(Path.GetFullPath(home),defaultHome,StringComparison.Ordinal)
            ? DefaultPort : 0;
    }

    // A brand new directory is published in one rename. Existing or unreadable data is never initialized here.
    public static void InitializeHost(string home) => Initialize<object?,object?>(home,null,null);

    public static void Initialize<TRegistry, TDraft>(string home, TRegistry registry, TDraft draft)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (Directory.Exists(home) || File.Exists(home)) throw new IOException("Profile exists.");
        var staging = home + ".new-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging, DirMode700);
        try
        {
            if (registry is null && draft is null)
                Directory.CreateDirectory(Path.Combine(staging,"applications"),DirMode700);
            else
            {
                Store(staging, Registry, registry);
                Store(staging, Draft, draft);
            }
            Write(staging, OwnerKey, System.Text.Encoding.ASCII.GetBytes(Secret()));
            Write(staging, Marker, "longe-dev-v1\n"u8);
            Directory.Move(staging, home);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    internal static void InitializeApp(string home, AppLabel label)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var staging = home + ".new-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging, DirMode700);
        try
        {
            Store(staging, "identity.json", label);
            Store(staging, Registry, Longe.Core.Registry.NewProfile(label.Identity));
            Store(staging, Draft, Longe.Core.Draft.Empty(label.Identity));
            Directory.Move(staging, home);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public static FileStream Acquire(string home)
    {
        ValidateMarker(home);
        return Hold(Path.Combine(home, "host.lock"));
    }

    // R-24. Signing can run while this profile is already held by the host.
    public static void ValidateMarker(string home)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var info = new DirectoryInfo(home);
        if (!info.Exists || info.LinkTarget != null || (info.UnixFileMode & ~DirMode700) != 0 ||
            ProductionProfile.HasMarker(home, ProductionProfile.Marker) ||
            !Read(home, Marker, 32).AsSpan().SequenceEqual("longe-dev-v1\n"u8))
            throw new IOException("Unreadable or unsafe development profile.");
    }

    /// <summary>An exclusive lock for as long as the stream is open. Throws when someone else holds it.</summary>
    internal static FileStream Hold(string path)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (new FileInfo(path).LinkTarget != null) throw new IOException("Invalid lock.");
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite,
            Share = FileShare.None, UnixCreateMode = FileMode600
        });
    }

    /// <summary>Whether anything is there, readable or not. A missing profile is an error, not an absent file.</summary>
    public static bool Stored(string home, string file)
    {
        try { File.GetAttributes(Path.Combine(home, file)); return true; }
        catch (FileNotFoundException) { return false; }
    }

    public static byte[] Read(string home, string file, int limit)
    {
        var info = new FileInfo(Path.Combine(home, file));
        if (!info.Exists || info.LinkTarget != null || info.Length > limit)
            throw new IOException("Invalid file.");
        return File.ReadAllBytes(info.FullName);
    }

    public static T Load<T>(string home, string file, int limit) where T : class
    {
        var typeInfo = CoreJsonContext.Strict.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
            ?? throw new NotSupportedException($"Type '{typeof(T).FullName}' is not registered in CoreJsonContext.");
        return JsonSerializer.Deserialize(Read(home, file, limit), typeInfo) ?? throw new JsonException("Missing document.");
    }

    public static T Load<T>(string home, string file, int limit, JsonTypeInfo<T> typeInfo) where T : class =>
        JsonSerializer.Deserialize(Read(home, file, limit), typeInfo) ?? throw new JsonException("Missing document.");

    public static void Store<T>(string home, string file, T value)
    {
        var typeInfo = CoreJsonContext.Strict.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
            ?? throw new NotSupportedException($"Type '{typeof(T).FullName}' is not registered in CoreJsonContext.");
        Write(home, file, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));
    }

    public static void Store<T>(string home, string file, T value, JsonTypeInfo<T> typeInfo) =>
        Write(home, file, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));

    /// <summary>A folder only this user can read, created when it is missing. Never a link to somewhere else.</summary>
    internal static void EnsureFolder(string path)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var info = new DirectoryInfo(path);
        if (info.LinkTarget != null) throw new IOException("Not a folder of its own.");
        if (!info.Exists) Directory.CreateDirectory(path, DirMode700);
        else if (info.UnixFileMode != DirMode700) info.UnixFileMode = DirMode700;
    }

    internal static void Write(string home, string file, ReadOnlySpan<byte> content)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var path = Path.Combine(home, file);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, UnixCreateMode = FileMode600
            }))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
