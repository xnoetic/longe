using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

// W03/W11. Both the bundled public key and the code run by the editor are part of the
// installed Host. A file chosen in the browser can never add another trusted key or assembly.
internal sealed class BuiltinServices : IApplicationServices
{
    // R-13. Decode this optional signature separately. Missing or malformed catalogue data
    // must disable the skills without discarding an independently verified workbench.
    internal sealed record Distribution(byte[] PublicKey,SignedBundle Bundle,string Editor,byte[] EditorSignature,
        JsonElement SkillsSignature=default)
    {
        internal bool VerifySkills(VerifiedPackage package,ECDsa key)=>
            SkillsSignature.ValueKind==JsonValueKind.String && SkillsSignature.TryGetBytesFromBase64(out var bytes) &&
            key.VerifyData(AgentDesk.BundledSkillDescriptor(package.Digest),bytes,
                HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
    private readonly VerifiedPackage? skillPackage;
    private readonly string effects;
    private readonly string providers;
    private readonly string? workbench;
    private readonly string editor="";
    public IReadOnlyList<BundledPackage> Included { get; }=[];

    internal BuiltinServices(string home)
    {
        effects=Path.Combine(home,"document-receipts-v1");
        providers=Path.Combine(home,"model-providers-v1");
        try
        {
            var assembly=typeof(BuiltinServices).Assembly;
            using var input=assembly.GetManifestResourceStream("Longe.BundledCatalog");
            if (input==null) return;
            var signed=JsonSerializer.Deserialize<Distribution>(input,DevelopmentProfile.Json);
            if (signed is not {PublicKey.Length:>0,Bundle:not null}) return;
            var package=VerifiedPackage.Inspect(signed.Bundle,signed.PublicKey);
            Included=[new(signed.PublicKey,"Longe · 开发版",signed.Bundle,
                Home:package.Application?.PackageId=="ai.longe.workbench")];
            if (Included[0].Home) workbench=package.Owner;
            var current=assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .SingleOrDefault(m=>m.Key=="Longe.Editor")?.Value;
            using var key=ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(signed.PublicKey,out _);
            if (current!=null && current==signed.Editor && signed.EditorSignature!=null &&
                key.VerifyData(Encoding.UTF8.GetBytes("documents@1/"+current),signed.EditorSignature,
                HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                editor="1.0.0+"+current.ToLowerInvariant();
            if (package.Application?.PackageId=="ai.longe.workbench" && signed.VerifySkills(package,key))
                skillPackage=package;
        }
        catch (Exception error) when (error is HostError or JsonException or CryptographicException or
            InvalidDataException or IOException or ArgumentException or InvalidOperationException)
        {
            // A damaged optional catalogue must not make management, recovery or other apps unavailable.
        }
    }

    // D-27. Known public development fixture fingerprints published on main. Export only.
    // No application code, editor capability or grants are carried to the new identity.
    public bool Retired(string identity)=>identity is
        "ai.longe.workbench@0070d912bbcfceec1e7be4ce4857496a6234bae68e55e018e44a5a72f9d49943" or
        "ai.longe.workbench@71476cd2d0f31774585355cd934381a4d311cf88210371be2158ced6f4d959dd" or
        "ai.longe.workbench@6c0fdf1cbb14ced1cf6d08f1729bc05d22a84e1bdc6a0ac53f5987719d6d14b5" or
        "ai.longe.workbench@02407bffe7fd17f39777d04e76ccc0c797cd882df5d77a652a9cc791ebf58102" or
        "ai.longe.workbench@f2c5610604217b425212ada6e5a321798410df467fb8c3fa99719ee73dc36bca" or
        "ai.longe.workbench@6b7dab0a0abc150c6ed1a51228a4ccbf20136d306ffb9cf86a59436cf1185447" or
        "ai.longe.workbench@739b347a1538a718b006580f24fed3a2579af84ea080b367fe50bef055f8f808" or
        "ai.longe.workbench@06f274a135baa1ddbb07d3e7739b7eb47a04809965b51e81dd236645a8c2f7a6" or
        "ai.longe.workbench@f23900c4c9aa1fe328c9a29c2f2a612592ff788cb059893b2aa0d1157e939277" or
        "ai.longe.workbench@5abaa60304f77f7fec6619ec89b0fe7969c11f44158ccb8b63dddd15c1c2da57" or
        "ai.longe.workbench@38a3b94713df6714d686e580c5510d60d8d9d4dc3239fb5ebefc851a1a078926" or
        "ai.longe.workbench@07eca7b6a0da8f33a5aef35d182a8813198f6a4d06862c67e56a0c57cf1950cc" or
        "ai.longe.workbench@fb2c38aa273190ef759499d7b12f211759348173038884dbb3b2ef8b76a03441" or
        "ai.longe.workbench@271c5438b8b7bf383097bd95a32621db7c9f148734660c6cc3215a3fbdb1249f" or
        "ai.longe.workbench@7b6cb0979eeede805c64ad232baf29d01e8d99e90d995589ae0d7d5409bb7a3b" or
        "ai.longe.workbench@4be83d6e75e549f8d2a4afaee01b95378fbdc3c84b74ed2589da18a971581f8a" or
        "ai.longe.workbench@a9d4e292f2288f049e0ef9cd96ee0595aca922fa63ab1c4fc97349dfbe525f0a" or
        "ai.longe.workbench@7408d5f8c00f1b7be0330410d6c5de5f4cf2cee5aa791ba60e8fd1f01e7d72f7" or
        "ai.longe.workbench@98e17064a927a1b38a42ca16a45f5b70ad3148ed91f9ba65040bad36611f636e" or
        "ai.longe.workbench@7d59012a646ae7503145d56740df19b5ddb6f73631dec04d94df15250bfd642b" or
        "ai.longe.workbench@422eb39279576fec803afe06c05bff7462769995390503baeea3e23dd5b9574f" or
        "ai.longe.workbench@3552b3f6c0a82e107f741f4c73de64ac7fae4220d5f0273e6c71b467e822869d" or
        "ai.longe.workbench@af1f96dec8a9010237ecdcaccbf10fa4a38efa90dbac6cde5b82950f0897795f" or
        "ai.longe.workbench@c808e2ba09c2c154482a771991c70cdc0702362c953b6bf488b086682031e5f3" or
        "ai.longe.workbench@e5de1682d0c8b812999250c5421dc5888318077ea02a6d47ab87b622d16c70a3" or
        "ai.longe.workbench@14e861fc6dffca384da86dec3b0903b81a3a7b6529e12100d40ac6a1b5d1d7da" or
        "ai.longe.workbench@4fade3a267c82673a4e1f3caf423d6929b62db2479a9e0fa0755fd6fdc7a8b4c";

    public string? Export(AppOwner owner)=>AgentDesk.Export(owner.Store,owner.Identity);
    public IScopedServices Bind(ServiceBinding binding)=>new Scope(new AgentDesk(new DeskBinding(binding.Owner.Identity,
        binding.Owner.Store,binding.Generation,binding.Digest,binding.Services,editor,binding.AtBoundary,effects,
        // D-41. The catalogue inside this Host is what vouches for the workbench, not the throwaway development
        // key it was last signed with. An application installed from a file keeps its own settings.
        workbench==binding.Owner.Identity ? new(providers,[new(binding.Owner.Identity,binding.Owner.Store),
            ..binding.Earlier.Select(e=>new EarlierStore(e.Identity,e.Store))]) : null),
        useBundledSkills:skillPackage?.Owner==binding.Owner.Identity && skillPackage.Digest==binding.Digest));

    private sealed class Scope(AgentDesk desk) : IScopedServices
    {
        public object Invoke(string operation,JsonElement input,bool trusted)=>desk.Invoke(operation,input,trusted);
        public Task<string?> SuggestAsync(string grant,string line,CancellationToken token)=>desk.SuggestAsync(grant,line,token);
        public Task<object> UsageAsync(JsonElement input,CancellationToken token)=>desk.UsageAsync(input,token);
        public ValueTask DisposeAsync()=>desk.DisposeAsync();
    }
}
