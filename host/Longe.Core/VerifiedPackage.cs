using System.Security.Cryptography;

namespace Longe.Core;

// R-2. Neither a publisher label nor a version is an authority. The public development key
// and a stable app ID together identify the owner of the draft.
public sealed record SignedBundle(string Manifest, string Signature,
    string Runtime = "", string Html = "",
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Archive = null);

public sealed record PackageSource(string Identity, string Publisher, string Fingerprint,
    Func<SignedBundle?, VerifiedPackage?> Verify, Func<string, VerifiedPackage?>? LocalCopy = null);

// The old owner is needed solely for read-only export. Its test signing public key, fixture
// verifier and version catalogue now live in the test project.
internal static class PreviousProfile
{
    internal const string Identity = "com.xnoetic.longe.workbench@a0bf8daec2ac6f68005baccebfaf2d612389763cd1d08302736458a5b59c64a2";
}

public sealed partial class VerifiedPackage
{
    public string Owner { get; }
    public string Html { get; }
    public SignedBundle Bundle { get; }
    public bool NewerThan(VerifiedPackage previous) =>
        Owner == previous.Owner && System.Version.TryParse(Version, out var next) &&
        System.Version.TryParse(previous.Version, out var old) && next > old;
    public string Digest { get; }
    public string Version { get; }

    internal VerifiedPackage(SignedBundle bundle, string owner, string fingerprint,
        string version, string digest, string html)
    {
        Owner = owner;
        KeyFingerprint = fingerprint;
        Bundle = bundle;
        Version = version;
        Digest = digest;
        Html = html;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal bool CanActivate(bool ready) => Lifecycle.Eligible(
        Owner.Length > 0, Bundle.Signature.Length > 0, Digest.Length == 64,
        Application is null or { Api:1,Data:1 }, ready);
}
