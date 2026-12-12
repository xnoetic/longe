using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.Core;

// R-2. Neither a publisher label nor a version is an authority. The public development key
// and a stable app ID together identify the owner of the draft.
public sealed record SignedBundle(string Manifest, string Signature, string Runtime, string Html);

public sealed class VerifiedPackage
{
    public const string AppId = "com.xnoetic.longe.workbench";
    public const string Publisher = "Longe Development";
    public static readonly string Fingerprint = Hash(Convert.FromBase64String(DevelopmentTrust.PublicKey));
    public static readonly string Identity = AppId + "@" + Fingerprint;
    private sealed record Manifest(int Format, string Id, string Publisher, string Version,
        int Api, int Data, string Entry, string Digest);

    public SignedBundle Bundle { get; }
    public string Digest { get; }
    public string Version { get; }

    private readonly record struct Facts(bool Identity, bool Signature, bool Digest, bool Compatible);
    private readonly Facts evidence;

    private VerifiedPackage(SignedBundle bundle, Manifest manifest, Facts facts)
    {
        evidence = facts;
        Bundle = bundle;
        Version = manifest.Version;
        Digest = manifest.Digest;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static VerifiedPackage? Read(string folder, string file, string version)
    {
        try
        {
            return Check(DevelopmentProfile.Load<SignedBundle>(folder, file, 1_000_000), version);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static VerifiedPackage? Check(SignedBundle? bundle, string? expectedVersion = null)
    {
        if (bundle is null || bundle.Manifest is not { Length: > 0 and <= 2048 } ||
            bundle.Signature is not { Length: 88 } || bundle.Runtime is not { Length: > 0 and <= 65536 } ||
            bundle.Html is not { Length: > 0 and <= 262144 } ||
            bundle.Runtime.Contains('\0') || bundle.Html.Contains('\0')) return null;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(bundle.Manifest);
            var signature = Convert.FromBase64String(bundle.Signature);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(DevelopmentTrust.PublicKey), out _);
            var validSignature = signature.Length == 64 && Convert.ToBase64String(signature) == bundle.Signature &&
                key.VerifyData(bytes,signature,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            if (!validSignature) return null;

            var m = JsonSerializer.Deserialize<Manifest>(bytes, DevelopmentProfile.Json);
            if (m is null) return null;
            var identity = m.Id == AppId && m.Publisher == Publisher;
            var digest = Hash(Encoding.UTF8.GetBytes(bundle.Runtime + "\0" + bundle.Html)) == m.Digest;
            var compatible = m is { Format: 1, Api: 1, Data: 1, Entry: "index.html", Version: "1.0" or "2.0" }
                && (expectedVersion == null || m.Version == expectedVersion);
            return Lifecycle.Preflight(identity, validSignature, digest, compatible) ?
                new VerifiedPackage(bundle,m,new Facts(identity,validSignature,digest,compatible)) : null;
        }
        catch (Exception error) when (error is FormatException or JsonException or CryptographicException)
        {
            return null;
        }
    }

    // Values of this type can be created only after the four checks above. A positive startup
    // response is still necessary. Verifying a signature does not execute or activate a package.
    internal bool CanActivate(bool ready) => Lifecycle.Eligible(evidence.Identity, evidence.Signature,
        evidence.Digest, evidence.Compatible, ready);
}
