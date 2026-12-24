using System.Security.Cryptography;

namespace Longe.Core;

// R-2. Neither a publisher label nor a version is an authority. The public development key
// and a stable app ID together identify the owner of the draft.
public sealed record SignedBundle(string Manifest, string Signature,
    string Runtime = "", string Html = "",
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Archive = null);

public sealed record PackageSource(string Identity, string Publisher, string Fingerprint,
    Func<SignedBundle?, VerifiedPackage?> Verify, Func<string, VerifiedPackage?>? LocalCopy = null)
{
    // R-11, R-22. This Longe's facts at the moment of each check: developer mode and the registries.
    public Func<HostFacts> Facts { get; init; } = () => HostFacts.Closed;
    // R-48. The same checks and the same key, as if developer mode were on: only for showing the owner what is inside.
    // Nothing is installed, enabled or run on its answer.
    public Func<SignedBundle?, VerifiedPackage?> Look { get; init; } = _ => null;
    // R-13, R-25. Why a recorded copy no longer passes admission: the repair reason. Null when it passes.
    public Func<SignedBundle?, string?> Diagnose { get; init; } = _ => "BAD_PACKAGE";
}

// The old owner is needed solely for read-only export. Its test signing public key, fixture
// verifier and version catalogue now live in the test project.
internal static class PreviousProfile
{
    internal const string Identity = "com.xnoetic.longe.workbench@a0bf8daec2ac6f68005baccebfaf2d612389763cd1d08302736458a5b59c64a2";
}

// R-2. These are the verification results from the immutable bytes, not claims from a manifest.
internal readonly record struct AdmissionFacts(bool Identity, bool Signature, bool Digest, bool Compatible)
{
    internal bool Accepted => Lifecycle.Preflight(Identity, Signature, Digest, Compatible);
    internal bool Eligible(bool ready) => Lifecycle.Eligible(Identity, Signature, Digest, Compatible, ready);
}

public sealed partial class VerifiedPackage
{
    private readonly AdmissionFacts admission;
    public string Owner { get; }
    public string Html { get; }
    public SignedBundle Bundle { get; }
    public bool NewerThan(VerifiedPackage previous) =>
        Owner == previous.Owner && System.Version.TryParse(Version, out var next) &&
        System.Version.TryParse(previous.Version, out var old) && next > old;
    /// <summary>R-14. Admitted packages always have three segments. Only the pre-archive test fixtures,
    /// built through the internal constructor, carry a two-segment version.</summary>
    public Version3 Semantic => Version3.Parse(Version) ??
        (System.Version.TryParse(Version, out var v) ? new Version3(v.Major, v.Minor, Math.Max(v.Build, 0)) : default);
    public string Digest { get; }
    public string Version { get; }
    /// <summary>R-14. The supported contract version inside the package's range.</summary>
    public Contract Contract { get; }
    /// <summary>R-16. What must be present while this package is enabled.</summary>
    public IReadOnlyList<Requirement> Requires { get; }
    /// <summary>R-22. Experimental interfaces the package lists.</summary>
    public IReadOnlyList<string> Experimental { get; }
    public Signer Signer { get; }
    /// <summary>R-22 (reliesOnMode). Installed only because developer mode is on.</summary>
    public bool ReliesOnMode => DeveloperMode.ReliesOnMode(Signer, Experimental);

    internal VerifiedPackage(SignedBundle bundle, string owner, string fingerprint,
        string version, string digest, string html, AdmissionFacts facts, Contract? contract = null,
        IReadOnlyList<Requirement>? requires = null, IReadOnlyList<string>? experimental = null,
        Signer signer = Signer.Bundled)
    {
        if (!facts.Accepted) throw new HostError("BAD_PACKAGE",400);
        admission = facts;
        Owner = owner;
        KeyFingerprint = fingerprint;
        Bundle = bundle;
        Version = version;
        Digest = digest;
        Html = html;
        Contract = contract ?? Admission.Registry[0];
        Requires = requires ?? [];
        Experimental = experimental ?? [];
        Signer = signer;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal bool CanActivate(bool ready) => admission.Eligible(ready);
}
