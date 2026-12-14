using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.PluginArtifacts;

// Development fixture only. The private part exists only in this process. Recreating a
// fixture changes its publisher, so ordinary builds verify the existing archive instead.
const string file="apps/development-catalog.json";
const string folder="apps/workbench";
var snapshot=await PluginArtifactArchive.ReadDirectoryAsync(folder);
var manifest=snapshot.ReadText(PluginArtifactArchive.ManifestPath);
var editor=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes("runtime/workbench/Longe.Agent/DocumentService.cs")));
var descriptor=Encoding.UTF8.GetBytes("documents@1/"+editor);
if (args is ["--write"] || args is ["--write","--rotate-development-fixture"])
{
    if (File.Exists(file) && args.Length<2) throw new InvalidOperationException("A new fixture changes the development publisher.");
    using var signer=ECDsa.Create(ECCurve.NamedCurves.nistP256);
    byte[] Sign(byte[] value)=>signer.SignData(value,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    var bytes=PluginArtifactArchive.Encode(snapshot);
    var bundle=new SignedBundle(manifest,Convert.ToBase64String(Sign(bytes)),Archive:Convert.ToBase64String(bytes));
    var built=new Distribution(signer.ExportSubjectPublicKeyInfo(),bundle,editor,Sign(descriptor));
    _=VerifiedPackage.Inspect(bundle,built.PublicKey);
    File.WriteAllText(file,JsonSerializer.Serialize(built,DevelopmentProfile.Json)+"\n");
}
else if (args.Length!=0) throw new ArgumentException("Expected a verification or an explicit development fixture update.");
var expected=JsonSerializer.Deserialize<Distribution>(File.ReadAllBytes(file),DevelopmentProfile.Json)!;
var actual=VerifiedPackage.Inspect(expected.Bundle,expected.PublicKey);
using var verifier=ECDsa.Create();
verifier.ImportSubjectPublicKeyInfo(expected.PublicKey,out _);
if (expected.Bundle.Manifest!=manifest || actual.Html!=snapshot.ReadText(actual.Application!.Entry) ||
    expected.Editor!=editor || !verifier.VerifyData(descriptor,expected.EditorSignature,HashAlgorithmName.SHA256,
    DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) throw new InvalidDataException("Stale bundled application or editor.");
Console.WriteLine("Verified bundled application and document service");
internal sealed record Distribution(byte[] PublicKey,SignedBundle Bundle,string Editor,byte[] EditorSignature);
