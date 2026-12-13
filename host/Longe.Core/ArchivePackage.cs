using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.PluginArtifacts;

namespace Longe.Core;

// S-1/S-9. A local bundle carries its own application entry. The trusted key comes from the owner
// profile. No key in the supplied file ever becomes a trust root.
public sealed record ApplicationManifest(string PackageId, string Name, string Version,
    string Kind, string Entry, int Api, int Data, string[] Capabilities);

public sealed partial class VerifiedPackage
{
    public const int MaxPayload = 512 * 1024;
    public const string LocalPublisher = "本机开发者";
    public const string TrustFile = "author.spki";
    public ApplicationManifest? Application { get; }
    public string KeyFingerprint { get; }

    private VerifiedPackage(SignedBundle bundle, ApplicationManifest app, PluginArtifactDigests digests,
        string fingerprint, AdmissionFacts facts)
        : this(bundle,app.PackageId + "@" + fingerprint,fingerprint,app.Version,digests.ArtifactDigest,
            digests.Snapshot.ReadText(app.Entry),facts)
    {
        Application = app;
    }

    // This format deliberately admits neither native assemblies nor host scripts. Browser markup
    // is returned only through an owner-authorized open call and runs in an opaque, sandboxed frame.
    public static VerifiedPackage Inspect(SignedBundle? bundle, byte[] trustedKey)
    {
        if (bundle == null || bundle.Archive is not { Length: > 0 and <= 720000 } ||
            bundle.Signature is not { Length: 88 } || bundle.Manifest is not { Length: > 0 and <= 4096 } ||
            bundle.Runtime != "" || bundle.Html != "") throw new HostError("BAD_PACKAGE",400);
        try
        {
            var bytes = Convert.FromBase64String(bundle.Archive);
            var signature = Convert.FromBase64String(bundle.Signature);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(trustedKey,out var read);
            if (bytes.Length > MaxPayload || signature.Length != 64 || read != trustedKey.Length ||
                key.KeySize != 256 || Convert.ToBase64String(bytes) != bundle.Archive ||
                Convert.ToBase64String(signature) != bundle.Signature)
                throw new HostError("BAD_SIGNATURE",400);
            var signed = key.VerifyData(bytes,signature,HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            if (!signed) throw new HostError("BAD_SIGNATURE",400);

            var app = JsonSerializer.Deserialize<ApplicationManifest>(bundle.Manifest,DevelopmentProfile.Json);
            if (app == null || app.PackageId is not { Length: > 0 and <= 128 } ||
                app.Name is not { Length: > 0 and <= 48 } || app.Name.Trim() != app.Name ||
                app.Name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
                app.Version is not { Length: > 0 and <= 32 } ||
                !System.Version.TryParse(app.Version,out var version) || version.ToString(3) != app.Version ||
                app.Kind != "bundle" || app.Entry is not { Length: > 5 and <= 150 } ||
                !app.Entry.EndsWith(".html",StringComparison.Ordinal))
                throw new HostError("BAD_PACKAGE",400);
            // Reuse legacy archive validation: bounded, canonical, no duplicate or unsafe paths,
            // exact manifest identity. No extraction into an executable directory.
            var artifact = PluginArtifactArchive.Inspect(bytes,app.PackageId,app.Version);
            var frozen = artifact.Snapshot;
            if (frozen.Paths.Count != 2 || !frozen.Paths.Contains(app.Entry,StringComparer.Ordinal) ||
                frozen.TotalBytes > MaxPayload ||
                string.IsNullOrWhiteSpace(frozen.ReadText(app.Entry)) || frozen.ReadText(app.Entry).Contains('\0'))
                throw new HostError("BAD_PACKAGE",400);
            var facts = new AdmissionFacts(
                key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(trustedKey) &&
                    artifact.PackageId == app.PackageId && artifact.Version == app.Version && artifact.Kind == app.Kind,
                signed,
                artifact.ArtifactDigest == Hash(bytes) &&
                    frozen.ReadBytes(PluginArtifactArchive.ManifestPath).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(bundle.Manifest)),
                app.Api == 1 && app.Data == 1 || app.Api == 2 && app.Data == 2);
            if (!facts.Accepted)
                throw new HostError(facts.Identity && facts.Digest ? "INCOMPATIBLE" : "BAD_PACKAGE",400);
            if (app.Capabilities == null || app.Capabilities.Distinct().Count() != app.Capabilities.Length ||
                (app.Api == 1 ? app.Capabilities.Length > 2 ||
                    app.Capabilities.Any(c => c is not ("data.read" or "data.write")) :
                    !ServiceProtocol.Valid(app.Capabilities)))
                throw new HostError("UNSUPPORTED_PERMISSION",400);
            return new VerifiedPackage(bundle,app,artifact,Hash(trustedKey),facts);
        }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException
            or JsonException or IOException or InvalidDataException or CryptographicException or OverflowException
            or NotSupportedException)
        {
            throw new HostError("BAD_PACKAGE",400);
        }
    }

    public static PackageSource Local(string identity, byte[] key)
    {
        var trusted = key.ToArray();
        return new PackageSource(identity,LocalPublisher,Hash(trusted),bundle =>
        {
            if (bundle == null) return null;
            try
            {
                var candidate = Inspect(bundle,trusted);
                return candidate.Owner == identity ? candidate : null;
            }
            catch (HostError) { return null; }
        });
    }
}
