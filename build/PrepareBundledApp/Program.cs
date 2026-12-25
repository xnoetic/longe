using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;

// Development fixture only. The private part exists only in this process. Recreating a
// fixture changes its publisher, so ordinary builds verify the existing archive instead.
const string file="apps/development-catalog.json";
const string retiredFile="apps/retired-workbench-identities.json";
const string folder="apps/workbench";
var catalogJson=new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    PropertyNameCaseInsensitive=false,
    RespectRequiredConstructorParameters=true,
    AllowDuplicateProperties=false,
    NumberHandling=System.Text.Json.Serialization.JsonNumberHandling.Strict,
    Converters={new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase,allowIntegerValues:false)}
};
// D-28. Keep sources reviewable and deliver exactly the same two signed files.
// Only named local modules are allowed. No runtime loader or extra sandbox origin.
var source=await PluginArtifactArchive.ReadDirectoryAsync(folder);
string[] modules=["workbench.css","trajectory.css","liupei.css","files.css","attachments.css","render.js","projection.js","trajectory.js",
    "conversation.js","dialogue.js","project.js","attachments.js","navigation.js","controls.js","files.js","skills.js","liupei.js","workbench.js"];
var html=source.ReadText("index.html");
if (source.Paths.Count!=modules.Length+2) throw new InvalidDataException("Unexpected workbench source.");
foreach (var name in modules)
{
    var marker="/* @"+name+" */";
    var module=source.ReadText(name);
    if (html.Split(marker,StringSplitOptions.None).Length!=2 ||
        module.Contains("</script",StringComparison.OrdinalIgnoreCase) ||
        module.Contains("</style",StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Invalid inline module: "+name);
    html=html.Replace(marker,module,StringComparison.Ordinal);
}
var snapshot=LocalContentSnapshot.FromFiles(new Dictionary<string,byte[]>
{
    [PluginArtifactArchive.ManifestPath]=source.ReadBytes(PluginArtifactArchive.ManifestPath),
    ["index.html"]=Encoding.UTF8.GetBytes(html)
});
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
    var publicKey=signer.ExportSubjectPublicKeyInfo();
    var package=VerifiedPackage.Inspect(bundle,publicKey);
    var built=new Distribution(publicKey,bundle,editor,Sign(descriptor),Sign(AgentDesk.BundledSkillDescriptor(package.Digest)));
    if (args.Length==2 && File.Exists(file))
    {
        using var previous=JsonDocument.Parse(File.ReadAllBytes(file));
        var previousKey=Convert.FromBase64String(previous.RootElement.GetProperty("publicKey").GetString()!);
        var previousBundle=previous.RootElement.GetProperty("bundle").Deserialize<SignedBundle>(catalogJson)!;
        // R-13. The previous fixture may use a manifest form this build no longer admits. Its owner is
        // still its package ID and publisher key.
        using var previousManifest=JsonDocument.Parse(previousBundle.Manifest);
        var previousOwner=previousManifest.RootElement.GetProperty("packageId").GetString()+"@"+
            Convert.ToHexStringLower(SHA256.HashData(previousKey));
        var retired=File.Exists(retiredFile)
            ? JsonSerializer.Deserialize<List<string>>(File.ReadAllBytes(retiredFile),catalogJson) ?? []
            : [];
        if (previousOwner!=package.Owner && !retired.Contains(previousOwner))
        {
            retired.Add(previousOwner);
            retired.Sort(StringComparer.Ordinal);
            var indented=new JsonSerializerOptions(catalogJson){WriteIndented=true};
            File.WriteAllText(retiredFile,JsonSerializer.Serialize(retired,indented)+"\n");
        }
    }
    File.WriteAllText(file,JsonSerializer.Serialize(built,catalogJson)+"\n");
}
else if (args.Length!=0) throw new ArgumentException("Expected a verification or an explicit development fixture update.");
var expected=JsonSerializer.Deserialize<Distribution>(File.ReadAllBytes(file),catalogJson)!;
var actual=VerifiedPackage.Inspect(expected.Bundle,expected.PublicKey);
using var verifier=ECDsa.Create();
verifier.ImportSubjectPublicKeyInfo(expected.PublicKey,out _);
if (expected.Bundle.Manifest!=manifest || actual.Html!=snapshot.ReadText(actual.Application!.Entry) ||
    expected.Editor!=editor || !verifier.VerifyData(descriptor,expected.EditorSignature,HashAlgorithmName.SHA256,
    DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) throw new InvalidDataException("Stale bundled application or editor.");
if (expected.SkillsSignature==null || !verifier.VerifyData(AgentDesk.BundledSkillDescriptor(actual.Digest),
    expected.SkillsSignature,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
    throw new InvalidDataException("Stale bundled skills.");
Console.WriteLine("Verified bundled application, skills and document service");
internal sealed record Distribution(byte[] PublicKey,SignedBundle Bundle,string Editor,byte[] EditorSignature,byte[] SkillsSignature);
