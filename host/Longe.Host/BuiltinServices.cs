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
    private sealed record Distribution(byte[] PublicKey,SignedBundle Bundle,string Editor,byte[] EditorSignature);
    private readonly string effects;
    private readonly string editor="";
    public IReadOnlyList<BundledPackage> Included { get; }=[];

    internal BuiltinServices(string home)
    {
        effects=Path.Combine(home,"document-receipts-v1");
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
            var current=assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .SingleOrDefault(m=>m.Key=="Longe.Editor")?.Value;
            if (current!=signed.Editor || signed.EditorSignature==null) return;
            using var key=ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(signed.PublicKey,out _);
            if (key.VerifyData(Encoding.UTF8.GetBytes("documents@1/"+current),signed.EditorSignature,
                HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                editor="1.0.0+"+current!.ToLowerInvariant();
        }
        catch (Exception error) when (error is HostError or JsonException or CryptographicException or
            IOException or ArgumentException or InvalidOperationException)
        {
            // A damaged optional catalogue must not make management, recovery or other apps unavailable.
        }
    }

    // D-27. Known public development fixture fingerprints through 4aa34ae. Export only.
    // No application code, editor capability or grants are carried to the new identity.
    public bool Retired(string identity)=>identity is
        "ai.longe.workbench@f2c5610604217b425212ada6e5a321798410df467fb8c3fa99719ee73dc36bca" or
        "ai.longe.workbench@6b7dab0a0abc150c6ed1a51228a4ccbf20136d306ffb9cf86a59436cf1185447" or
        "ai.longe.workbench@739b347a1538a718b006580f24fed3a2579af84ea080b367fe50bef055f8f808" or
        "ai.longe.workbench@06f274a135baa1ddbb07d3e7739b7eb47a04809965b51e81dd236645a8c2f7a6" or
        "ai.longe.workbench@f23900c4c9aa1fe328c9a29c2f2a612592ff788cb059893b2aa0d1157e939277";

    public string? Export(AppOwner owner)=>AgentDesk.Export(owner.Store,owner.Identity);
    public IScopedServices Bind(ServiceBinding binding)=>new Scope(new AgentDesk(new DeskBinding(binding.Owner.Identity,
        binding.Owner.Store,binding.Generation,binding.Digest,binding.Services,editor,binding.AtBoundary,effects)));

    private sealed class Scope(AgentDesk desk) : IScopedServices
    {
        public object Invoke(string operation,JsonElement input,bool trusted)=>desk.Invoke(operation,input,trusted);
        public ValueTask DisposeAsync()=>desk.DisposeAsync();
    }
}
