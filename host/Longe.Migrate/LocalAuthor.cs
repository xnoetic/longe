using System.Security.Cryptography;
using System.Text.Json;
using Longe.Core;
using Longe.PluginArtifacts;

// S-9. Development authoring is a separate local tool. No HTTP signing or trust endpoints.
// The keypair is scoped to the user's private debug profile, never included in an application.
internal static class LocalAuthor
{
    private static void WriteNew(string path, ReadOnlySpan<byte> bytes)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var file = new FileStream(path,new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        file.Write(bytes);
        file.Flush(true);
    }

    public static async Task PackAsync(string home, string directory, string destination)
    {
        if (OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(directory) || !Path.IsPathFullyQualified(destination))
            throw new InvalidOperationException();
        var info = new DirectoryInfo(home);
        if (!info.Exists || info.LinkTarget != null || !File.Exists(Path.Combine(home,DevelopmentProfile.Marker)) ||
            (info.UnixFileMode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) != 0)
            throw new InvalidOperationException();
        var snapshot = await PluginArtifactArchive.ReadDirectoryAsync(directory);
        if (snapshot.Paths.Count != 2 || snapshot.TotalBytes > VerifiedPackage.MaxPayload)
            throw new InvalidDataException();
        var manifest = snapshot.ReadText(PluginArtifactArchive.ManifestPath);
        var archive = PluginArtifactArchive.Encode(snapshot);
        const string privateFile = "local-author.pk8";
        var file = Path.Combine(home,privateFile);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(file))
        {
            if ((File.GetUnixFileMode(file) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
                throw new IOException();
            var raw = DevelopmentProfile.Read(home,privateFile,512);
            try { signer.ImportPkcs8PrivateKey(raw,out _); }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        else
        {
            if (File.Exists(Path.Combine(home,VerifiedPackage.TrustFile))) throw new IOException();
            var bytes = signer.ExportPkcs8PrivateKey();
            try { WriteNew(file,bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        var publicKey = signer.ExportSubjectPublicKeyInfo();
        var trust = Path.Combine(home,VerifiedPackage.TrustFile);
        if (!File.Exists(trust)) WriteNew(trust,publicKey);
        if (!DevelopmentProfile.Read(home,VerifiedPackage.TrustFile,256).AsSpan().SequenceEqual(publicKey))
            throw new IOException();
        var signature = signer.SignData(archive, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var package = new SignedBundle(manifest,Convert.ToBase64String(signature),Archive:Convert.ToBase64String(archive));
        _ = VerifiedPackage.Inspect(package,publicKey);
        WriteNew(destination,JsonSerializer.SerializeToUtf8Bytes(package,DevelopmentProfile.Json));
    }
}
