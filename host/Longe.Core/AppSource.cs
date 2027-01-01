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
public sealed record AppSource(string Name, string Version, string Digest, string Manifest, string Entry, string Text, bool Own, bool Active);
/// <summary>R-22, R-48. The version and digest identify the copy the owner opened. Older editors
/// send no digest and must reopen the source before it can be changed.</summary>
public sealed record AppRewrite(string Text, string Name, string Version, string? Digest = null);

// D-101. Only the owner's trusted management UI reaches these two: never an application page, an agent or lg.
public sealed partial class ApplicationCenter
{
    private const int MaxSource = 400_000;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public AppSource Source(string key)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        return ReadSource(Resolve(key),out _);
    }

    private AppSource ReadSource(Slot slot, out bool pending)
    {
        var (active,enabled,hasPending) = slot.Service.OnRecord();
        pending = hasPending;
        var app = active.Application ?? throw new HostError("NO_APP");
        var manifest = Manifest(active,out var simple);
        return new(app.Name,app.Version,active.Digest,manifest,app.Entry,active.Html,
            simple && active.Signer == Signer.Local && active.KeyFingerprint == LocalKey.Fingerprint(home),enabled && !pending);
    }

    /// <summary>Packs the changed copy as the next version (R-24) entirely in memory without touching temp files.
    /// Nothing is installed: the same review and the owner's confirmation follow, and the version in use stays until then.</summary>
    public async Task<Packed> RewriteAsync(string key, AppRewrite input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input is not { Text: { Length: > 0 and <= MaxSource } rawText, Name: { } rawName, Version: not null })
            throw new HostError("BAD_INPUT",400);
        var name = rawName.Trim();
        if (name.Length is 0 or > 48 || name.Any(char.IsControl) || string.IsNullOrWhiteSpace(rawText) || rawText.Contains('\0'))
            throw new HostError("BAD_INPUT",400);
        var slot = Resolve(key);
        // R-48. A same-version replacement cannot slip between checking the editor's copy
        // and binding the preview to its revision. Release before waiting for user confirmation.
        await slot.Gate.WaitAsync();
        try
        {
            storage?.Require(StorageWork.Change);
            var source = ReadSource(slot,out var pending);
            if (!source.Own) throw new HostError("DENIED",403);
            if (pending) throw new HostError("PENDING",409);
            if (!source.Active) throw new HostError("DISABLED",409);
            if (source.Version != input.Version || source.Digest != input.Digest) throw new HostError("STALE");
            return PackSnapshot(Rewritten(source,name,rawText),Facts());
        }
        finally { slot.Gate.Release(); }
    }

    private static LocalContentSnapshot Rewritten(AppSource source, string name, string rawText)
    {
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
        return LocalContentSnapshot.FromFiles([
            new(PluginArtifactArchive.ManifestPath,manifestBytes),
            new(source.Entry,htmlBytes)
        ]);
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
