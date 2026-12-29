using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace Longe.Core;

/// <summary>R-37. The worker an application brings: the assembly to start, the SHA-256 of its program archive
/// and what its own page may ask it for. The archive travels beside the signed package, never inside it.</summary>
public sealed record WorkerDeclaration(string Entry, string Digest, InterfaceOperation[] Operations);

/// <summary>R-37. What a program archive may hold: only <c>.dll</c> files, all at the top level.</summary>
internal static class WorkerArchive
{
    internal const int MaxBytes = 8 * 1024 * 1024, MaxFiles = 64;

    internal static bool Named(string? name) =>
        name is { Length: > 4 and <= 96 } && name.EndsWith(".dll",StringComparison.Ordinal) &&
        char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    /// <summary>The files of the archive the manifest was signed for. Null when the bytes are not that archive,
    /// or it does not keep to the format.</summary>
    internal static IReadOnlyDictionary<string,byte[]>? Read(byte[]? archive, WorkerDeclaration declaration)
    {
        if (archive is not { Length: > 0 and <= MaxBytes } || VerifiedPackage.Hash(archive) != declaration.Digest) return null;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(archive,writable:false),ZipArchiveMode.Read);
            if (zip.Entries.Count is 0 or > MaxFiles) return null;
            var files = new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
            var buffer = new byte[64 * 1024];
            var total = 0;
            foreach (var entry in zip.Entries)
            {
                if (!Named(entry.FullName)) return null;
                using var source = entry.Open();
                using var content = new MemoryStream();
                while (source.Read(buffer) is var count and > 0)
                {
                    // Counted while unpacking: the sizes an archive states are only claims.
                    if ((total += count) > MaxBytes) return null;
                    content.Write(buffer,0,count);
                }
                if (!files.TryAdd(entry.FullName,content.ToArray())) return null;
            }
            return files.Keys.Contains(declaration.Entry,StringComparer.Ordinal) ? files : null;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>R-37, R-41. One application's program in its own folder: the archive as it was signed, and the files
/// taken from it. Both are compared with the signed digest before every start. <c>supplied</c> finds a signed
/// archive that came with Longe; <c>recorded</c> reads the digests the installation record refers to.</summary>
internal sealed class WorkerProgram(string folder, Func<string,byte[]?> supplied, Func<IEnumerable<string>> recorded)
{
    internal const string Folder = "program";
    private readonly Lock gate = new();
    private string? candidate;

    /// <summary>The folder with exactly the signed files. Null when no copy matches the signed digest.</summary>
    internal string? Prepare(WorkerDeclaration declaration)
    {
        lock (gate)
        {
            DevelopmentProfile.EnsureFolder(folder);
            var name = declaration.Digest + ".zip";
            var files = WorkerArchive.Read(Stored(Path.Combine(folder,name)),declaration);
            if (files == null)
            {
                var signed = supplied(declaration.Digest);
                if ((files = WorkerArchive.Read(signed,declaration)) == null) return null;
                DevelopmentProfile.Write(folder,name,signed);
            }
            var place = Path.Combine(folder,declaration.Digest);
            if (!Same(place,files)) Replace(place,files);
            return place;
        }
    }

    /// <summary>The runtime settings a worker starts with, beside the programs.</summary>
    internal string Settings(byte[] settings)
    {
        lock (gate)
        {
            var path = Path.Combine(folder,WorkerRuntime.File);
            if (Stored(path) is not { } current || !current.AsSpan().SequenceEqual(settings))
                DevelopmentProfile.Write(folder,WorkerRuntime.File,settings);
            // The runtime would read this one as well. Longe never writes it.
            Remove(Path.ChangeExtension(path,".dev.json"));
            return path;
        }
    }

    /// <summary>R-2. The program of a package on trial is not on record yet, and stays until the record is settled.</summary>
    internal string? PrepareCandidate(WorkerDeclaration declaration)
    {
        lock (gate) candidate = declaration.Digest;
        return Prepare(declaration);
    }

    internal void Settle()
    {
        lock (gate) candidate = null;
    }

    /// <summary>R-2. Only what the record refers to stays: the package in use and the recovery copy. The record is
    /// read under the same lock, so a program that was just committed is never taken for an old one.</summary>
    internal void Tidy()
    {
        lock (gate)
        {
            if (new DirectoryInfo(folder) is not { Exists:true,LinkTarget:null }) return;
            var wanted = recorded().Append(candidate).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (wanted.Count == 0)
            {
                Directory.Delete(folder,recursive:true);
                return;
            }
            foreach (var entry in new DirectoryInfo(folder).GetFileSystemInfos())
                if (entry.Name != WorkerRuntime.File &&
                    !wanted.Contains(entry.Name.EndsWith(".zip",StringComparison.Ordinal) ? entry.Name[..^4] : entry.Name))
                    Remove(entry.FullName);
        }
    }

    /// <summary>R-45. The programs of an application that never runs again, in its own folder.</summary>
    internal static void Discard(string application)
    {
        var folder = Path.Combine(application,Folder);
        if (Directory.Exists(folder) || new FileInfo(folder).LinkTarget != null) Remove(folder);
    }

    private static byte[]? Stored(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && info.LinkTarget == null && info.Length <= WorkerArchive.MaxBytes ? File.ReadAllBytes(path) : null;
    }

    private static bool Same(string place, IReadOnlyDictionary<string,byte[]> files)
    {
        var info = new DirectoryInfo(place);
        return info.Exists && info.LinkTarget == null && info.GetFileSystemInfos().Length == files.Count &&
            files.All(f => new FileInfo(Path.Combine(place,f.Key)) is { Exists:true,LinkTarget:null } file &&
                file.Length == f.Value.Length && File.ReadAllBytes(file.FullName).AsSpan().SequenceEqual(f.Value));
    }

    private static void Replace(string place, IReadOnlyDictionary<string,byte[]> files)
    {
        var staging = place + ".new-" + Guid.NewGuid().ToString("N");
        DevelopmentProfile.EnsureFolder(staging);
        try
        {
            foreach (var (name,content) in files) DevelopmentProfile.Write(staging,name,content);
            Remove(place);
            Directory.Move(staging,place);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging,recursive:true);
        }
    }

    // A link is removed itself. What it points to is never touched.
    private static void Remove(string path)
    {
        var info = new DirectoryInfo(path);
        if (info.Exists && info.LinkTarget == null) info.Delete(recursive:true);
        else File.Delete(path);
    }
}

/// <summary>R-41, D-99. The runtime a worker runs on is the one Longe itself is running on, never another copy.</summary>
internal static class WorkerRuntime
{
    internal const string File = "runtime.json";

    // R-41 / D-99. A standalone (unpackaged) publish has no dotnet muxer. A
    // sibling worker apphost loads this exact self-contained runtime. Never
    // discover a worker via PATH, the current directory, or an app's own files.
    internal static (string Starter, byte[] Settings)? Published(string executable, string runtime)
    {
        if (!Path.IsPathFullyQualified(executable) || !Path.IsPathFullyQualified(runtime)) return null;
        var host = new FileInfo(executable);
        if (host is not { Exists:true, LinkTarget:null, Name:"Longe.Host",
            Directory: { Exists:true, LinkTarget:null } root } ||
            Path.TrimEndingDirectorySeparator(runtime) != root.FullName) return null;
        if (new FileInfo(Path.Combine(root.FullName,"Longe.Host.dll")) is not { Exists:true, LinkTarget:null }) return null;
        return Bundled(root, ".dylib");
    }

    // D-99. The native Host keeps a single managed runtime for all signed workers.
    internal static (string Starter, byte[] Settings)? Native(string executable)
    {
        if (!Path.IsPathFullyQualified(executable)) return null;
        if (new FileInfo(executable) is not { Exists:true, LinkTarget:null, Name:"Longe.Host",
            Directory: { Exists:true, LinkTarget:null } root }) return null;
        var worker = new DirectoryInfo(Path.Combine(root.FullName, "worker"));
        if (!worker.Exists || worker.LinkTarget != null) return null;
        var extension = OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        if (new FileInfo(Path.Combine(worker.FullName, "libhostpolicy" + extension)) is not { Exists:true, LinkTarget:null }) return null;
        return Bundled(worker, extension);
    }

    private static (string Starter, byte[] Settings)? Bundled(DirectoryInfo root, string extension)
    {
        foreach (var name in new[] { "libhostfxr" + extension, "libcoreclr" + extension,
            "System.Private.CoreLib.dll", "Longe.BundledWorker", "Longe.BundledWorker.dll",
            "Longe.BundledWorker.runtimeconfig.json", "Longe.BundledWorker.deps.json" })
            if (new FileInfo(Path.Combine(root.FullName,name)) is not { Exists:true, LinkTarget:null }) return null;
        if (new FileInfo(Path.Combine(root.FullName,"Longe.BundledWorker.runtimeconfig.dev.json"))
            is not { Exists:false, LinkTarget:null }) return null;
        return (Path.Combine(root.FullName,"Longe.BundledWorker"),"""{"longeWorker":1}"""u8.ToArray());
    }

    /// <summary>The <c>dotnet</c> that belongs to this runtime and the settings a worker starts with. Null when
    /// this Longe did not come with one.</summary>
    internal static (string Starter, byte[] Settings)? Current()
    {
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            return Environment.ProcessPath is { } nativeHost ? Native(nativeHost) : null;
        if (OperatingSystem.IsMacOS() && Environment.ProcessPath is { } executable &&
            Path.GetFileName(executable) == "Longe.Host" && Path.GetDirectoryName(executable) ==
            Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory()))
            return Published(executable, RuntimeEnvironment.GetRuntimeDirectory());
        // <root>/shared/Microsoft.NETCore.App/<version>/
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        if (runtime is not { Parent: { Name:"Microsoft.NETCore.App",Parent: { Name:"shared",Parent: { } root } } }) return null;
        var starter = Path.Combine(root.FullName,OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return System.IO.File.Exists(starter) ? (starter,Encoding.UTF8.GetBytes($$"""
            {
              "runtimeOptions": {
                "rollForward": "Disable",
                "framework": { "name": "Microsoft.NETCore.App", "version": "{{runtime.Name}}" },
                "configProperties": { "System.Globalization.Invariant": true }
              }
            }
            """)) : null;
    }
}
