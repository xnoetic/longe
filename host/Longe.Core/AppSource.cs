using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.LocalStorage;
using Longe.PluginArtifacts;

namespace Longe.Core;

/// <summary>R-48, S-51. What is inside an installed application: its manifest and page, as signed. Never what it has
/// stored. <c>Own</c> means it was packed on this computer and holds only those two files, so it can be changed here.
/// <c>Active</c> reflects whether it is currently active without a pending operation (upgradeable now).</summary>
public sealed record AppSource(string Name, string Version, string Manifest, string Entry, string Text, bool Own, bool Active = true);
/// <summary>The changed page and name. <c>Version</c> is the one the owner was reading.</summary>
public sealed record AppRewrite(string Text, string Name, string Version);

// D-101. Only the owner's trusted management UI reaches these two: never an application page, an agent or lg.
public sealed partial class ApplicationCenter
{
    private const int MaxSource = 400_000;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public AppSource Source(string key)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        var slot = Resolve(key);
        var state = slot.Service.State();
        var active = slot.Service.OnRecord();
        var app = active.Application ?? throw new HostError("NO_APP");
        var manifest = Manifest(active,out var simple);
        var live = state.State == "active" && state.Pending == null;
        return new(app.Name,app.Version,manifest,app.Entry,active.Html,
            simple && active.Signer == Signer.Local && active.KeyFingerprint == LocalKey.Fingerprint(home),live);
    }

    /// <summary>Packs the changed copy as the next version (R-24) entirely in memory without touching temp files.
    /// Nothing is installed: the same review and the owner's confirmation follow, and the version in use stays until then.</summary>
    public Task<Packed> RewriteAsync(string key, AppRewrite input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input is not { Text: { Length: > 0 and <= MaxSource } rawText, Name: { } rawName, Version: not null })
            throw new HostError("BAD_INPUT",400);
        var name = rawName.Trim();
        if (name.Length is 0 or > 48 || name.Any(char.IsControl) || string.IsNullOrWhiteSpace(rawText) || rawText.Contains('\0'))
            throw new HostError("BAD_INPUT",400);
        var facts = Facts();
        if (!facts.Mode) throw new HostError("DENIED",403,new DeveloperModeRefusalDetail(false));
        storage?.Require(StorageWork.Change);
        var slot = Resolve(key);
        var state = slot.Service.State();
        var source = Source(key);
        if (!source.Own) throw new HostError("DENIED",403);
        if (state.Pending != null) throw new HostError("PENDING",409);
        if (state.State != "active") throw new HostError("DISABLED",409);
        if (source.Version != input.Version) throw new HostError("STALE");
        // Everything else the author declared stays as written: dependencies, interfaces, capabilities.
        var manifest = JsonNode.Parse(source.Manifest)!.AsObject();
        var parts = source.Version.Split('.');
        manifest["version"] = $"{parts[0]}.{parts[1]}.{long.Parse(parts[2]) + 1}";
        manifest["name"] = name;
        byte[] manifestBytes, htmlBytes;
        try
        {
            manifestBytes = StrictUtf8.GetBytes(manifest.ToJsonString(Readable));
            htmlBytes = StrictUtf8.GetBytes(rawText);
        }
        catch (EncoderFallbackException) { throw new HostError("BAD_INPUT",400); }
        if (manifestBytes.Length + htmlBytes.Length > VerifiedPackage.MaxPayload)
            throw new HostError("BAD_INPUT",400);
        var snapshot = LocalContentSnapshot.FromFiles([
            new(PluginArtifactArchive.ManifestPath,manifestBytes),
            new(source.Entry,htmlBytes)
        ]);
        return Task.FromResult(PackSnapshot(snapshot,facts));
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
