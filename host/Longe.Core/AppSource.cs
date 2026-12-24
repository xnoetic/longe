using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.PluginArtifacts;

namespace Longe.Core;

/// <summary>R-48, S-51. What is inside an installed application: its manifest and page, as signed. Never what it has
/// stored. <c>Own</c> means it was packed on this computer and holds only those two files, so it can be changed here.</summary>
public sealed record AppSource(string Name, string Version, string Manifest, string Entry, string Text, bool Own);
/// <summary>The changed page and name. <c>Version</c> is the one the owner was reading.</summary>
public sealed record AppRewrite(string Text, string Name, string Version);

// D-101. Only the owner's trusted management UI reaches these two: never an application page, an agent or lg.
public sealed partial class ApplicationCenter
{
    private const int MaxSource = 400_000;
    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public AppSource Source(string key)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        var active = Resolve(key).Service.OnRecord();
        var app = active.Application ?? throw new HostError("NO_APP");
        var manifest = Manifest(active,out var simple);
        return new(app.Name,app.Version,manifest,app.Entry,active.Html,
            simple && active.KeyFingerprint == LocalKey.Fingerprint(home));
    }

    /// <summary>Packs the changed copy as the next version (R-24). Nothing is installed: the same review and the
    /// owner's confirmation follow, and the version in use stays until then.</summary>
    public async Task<Packed> RewriteAsync(string key, AppRewrite input)
    {
        if (input is not { Text.Length: > 0 and <= MaxSource, Name.Length: > 0 and <= 48, Version: not null })
            throw new HostError("BAD_INPUT",400);
        var source = Source(key);
        if (!source.Own) throw new HostError("DENIED",403);
        if (source.Version != input.Version) throw new HostError("STALE");
        // Everything else the author declared stays as written: dependencies, interfaces, capabilities.
        var manifest = JsonNode.Parse(source.Manifest)!.AsObject();
        var parts = source.Version.Split('.');
        manifest["version"] = $"{parts[0]}.{parts[1]}.{long.Parse(parts[2]) + 1}";
        manifest["name"] = input.Name.Trim();
        var folder = Directory.CreateTempSubdirectory("longe-edit-");
        try
        {
            var plain = new UTF8Encoding(false);
            await File.WriteAllTextAsync(Path.Combine(folder.FullName,PluginArtifactArchive.ManifestPath),manifest.ToJsonString(Readable),plain);
            await File.WriteAllTextAsync(Path.Combine(folder.FullName,source.Entry),input.Text,plain);
            return await PackAsync(new(folder.FullName));
        }
        finally { folder.Delete(true); }
    }

    // The archive was verified against its signature when it was installed and again when it was read back.
    private static string Manifest(VerifiedPackage package, out bool simple)
    {
        using var zip = new ZipArchive(new MemoryStream(Convert.FromBase64String(package.Bundle.Archive!)));
        simple = zip.Entries.Count == 2 && !package.Application!.Entry.Contains('/');
        using var reader = new StreamReader(zip.GetEntry(PluginArtifactArchive.ManifestPath)!.Open(),Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
