using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;

namespace Longe.Host.Tests;

// Historical fixture lookup is linked only into the test runner. Real installations require a chosen package.
internal static class TestPackages
{
    public const string AppId = "com.xnoetic.longe.workbench";
    public const string Publisher = "Longe Development";
    public static readonly string Fingerprint = VerifiedPackage.Hash(Convert.FromBase64String(DevelopmentTrust.PublicKey));
    public static readonly string Identity = AppId + "@" + Fingerprint;
    private sealed record Manifest(int Format, string Id, string Publisher, string Version,
        int Api, int Data, string Entry, string Digest);


    // Dynamic fixtures are built in the JIT test process only. Keep their independent
    // wire representation separate from the bounded production source generators.
    internal static readonly JsonSerializerOptions FixtureJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal static PackageSource From(string folder) => new(Identity,
        Publisher, Fingerprint, p => Check(p),
        action => action == "upgrade" ? Read(folder, "candidate.json", "2.0") :
            Read(folder, "bundled.json", "1.0"));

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
        if (bundle is null || bundle.Archive != null || bundle.Manifest is not { Length: > 0 and <= 2048 } ||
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

            var m = JsonSerializer.Deserialize<Manifest>(bytes, FixtureJson);
            if (m is null) return null;
            var identity = m.Id == AppId && m.Publisher == Publisher;
            var digest = VerifiedPackage.Hash(Encoding.UTF8.GetBytes(bundle.Runtime + "\0" + bundle.Html)) == m.Digest;
            var compatible = m is { Format: 1, Api: 1, Data: 1, Entry: "index.html", Version.Length: > 0 and <= 32 }
                && (expectedVersion == null || m.Version == expectedVersion);
            var facts = new AdmissionFacts(identity,validSignature,digest,compatible);
            return facts.Accepted ?
                new VerifiedPackage(bundle,Identity,Fingerprint,m.Version,m.Digest,bundle.Html,facts) : null;
        }
        catch (Exception error) when (error is FormatException or JsonException or CryptographicException)
        {
            return null;
        }
    }
}
