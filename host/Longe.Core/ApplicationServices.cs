using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.Core;

// S-1/S-5, W03. The UI transports a closed vocabulary. It cannot supply a provider,
// service version, actor, target identity, trust root or a callback for confirmation.
public sealed record ServiceRequest(string Key, long Generation, string Token, string Operation, JsonElement Input);
public sealed record AppOwner(string Key, string Identity, string Store);
public sealed record ServiceBinding(AppOwner Owner, long Generation, string Digest, string[] Services,
    Func<Action,CancellationToken,Task> AtBoundary)
{
    // D-41. Partitions of retired development publishers in this profile. Only the composition root
    // may use them, and only for the workbench it bundles. Never sessions or grants.
    public IReadOnlyList<AppOwner> Earlier { get; init; }=[];
}
public sealed record BundledPackage(byte[] PublicKey, string Publisher, SignedBundle Bundle, bool Home=false);
public sealed record LaunchPlan(string? Key, string Action);
public sealed record RetainedHistory(string Key, string Name);

public interface IApplicationServices
{
    IReadOnlyList<BundledPackage> Included { get; }
    // Retired development publishers can only be read for an owner export. Never grant trust.
    bool Retired(string identity) => false;
    // D-59. The composition root may place a bundled application's saved user content in a
    // profile-fixed store. A file-installed application always keeps its own partition.
    string Store(string home, string identity, string fallback) => fallback;
    // R-35. Wirings between bundled applications, given once when both are installed.
    IReadOnlyList<WiringLink> DefaultWirings => [];
    IScopedServices Bind(ServiceBinding binding);
    string? Export(AppOwner owner);
}

public interface IScopedServices : IAsyncDisposable
{
    object Invoke(string operation, JsonElement input, bool trusted);
    // R-23. The one call that outlives the gate: it starts an external request and returns text.
    Task<string?> SuggestAsync(string grant, string line, CancellationToken token) => Task.FromResult<string?>(null);
    // D-43 / R-33. Read-only provider usage queries run outside the slot gate after generation and capability checks.
    Task<object> UsageAsync(JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
    // M6 #136. Trusted owner-only container listing runs outside the slot gate so waiting on a provider page never deadlocks.
    Task<object> ResourceContainersAsync(JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
    // M6 #229. Live pointer references run outside slot.Gate so waiting on a pure-page provider never deadlocks.
    Task<object> NoteReferencesAsync(JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
    Task<object> ResolveReferenceAsync(JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
    Task<object> SubmitWithReferencesAsync(JsonElement input, CancellationToken token) => Task.FromResult(Invoke("submit", input, false));
}

// Version 1 remains the original two-method draft API. No implicit fallthrough.
internal static class ServiceProtocol
{
    internal static bool Valid(string[] grants) =>
        grants.Length is > 0 and <= 5 && grants.Contains("sessions@1") &&
        grants.All(g => g is "sessions@1" or "agent@1" or "materials@1" or "documents@1" or "models@1") &&
        (!grants.Contains("documents@1") || grants.Contains("materials@1") && grants.Contains("agent@1")) &&
        (!grants.Contains("models@1") || grants.Contains("agent@1"));

    // T19. One immutable method table is used for dispatch and the complete surface audit.
    internal static readonly FrozenDictionary<(bool Owner, string Method), string> Operations =
        new Dictionary<(bool, string), string>
        {
            [(false, "list")] = "sessions@1",
            [(false, "search")] = "sessions@1",
            [(false, "reference")] = "sessions@1",
            [(false, "organize")] = "sessions@1",
            [(false, "fork")] = "sessions@1",
            [(false, "create")] = "sessions@1",
            [(false, "snapshot")] = "sessions@1",
            [(false, "draft")] = "sessions@1",
            [(false, "attach")] = "sessions@1",
            [(false, "detach")] = "sessions@1",
            [(false, "attachment")] = "sessions@1",
            [(false, "erase")] = "sessions@1",
            [(false, "lookup")] = "sessions@1",
            [(false, "submit")] = "agent@1",
            [(false, "void")] = "agent@1",
            [(false, "stop")] = "agent@1",
            [(false, "answer")] = "agent@1",
            [(false, "output")] = "agent@1",
            [(false, "compress")] = "agent@1",
            [(false, "reconcile")] = "agent@1",
            [(false, "skills")] = "agent@1",
            [(false, "reattach")] = "agent@1",
            [(false, "resourceState")] = "agent@1",
            [(false, "noteReferences")] = "agent@1",
            [(false, "resolveReference")] = "agent@1",
            [(false, "coldReviewStop")] = "agent@1",
            [(false, "attributeDeviation")] = "agent@1",
            [(false, "triageColdReview")] = "agent@1",
            [(false, "files")] = "materials@1",
            [(false, "find")] = "materials@1",
            [(true, "review")] = "agent@1",
            [(true, "decide")] = "agent@1",
            [(true, "access")] = "agent@1",
            [(true, "coldReviewPreview")] = "agent@1",
            [(true, "coldReviewStart")] = "agent@1",
            [(true, "hostVerifyPreview")] = "agent@1",
            [(true, "hostVerify")] = "agent@1",
            [(true, "normsCheckupPreview")] = "agent@1",
            [(true, "normsCheckupStart")] = "agent@1",
            [(true, "resourceProviders")] = "agent@1",
            [(true, "resourceContainers")] = "agent@1",
            [(true, "resourceGrant")] = "agent@1",
            [(true, "resourceRevoke")] = "agent@1",
            [(true, "resourceStatus")] = "agent@1",
            [(true, "project")] = "materials@1",
            [(true, "folder")] = "materials@1",
            [(true, "material")] = "materials@1",
            [(true, "artifact")] = "materials@1",
            [(true, "preview")] = "materials@1",
            [(true, "select")] = "materials@1",
            [(true, "grant")] = "materials@1",
            [(true, "revoke")] = "materials@1",
            [(true, "picker")] = "materials@1",
            [(true, "practice")] = "materials@1",
            [(true, "editor")] = "documents@1",
            [(true, "publication")] = "documents@1",
            [(true, "providers")] = "models@1",
            [(true, "provider")] = "models@1",
            [(true, "handoff")] = "models@1",
            [(true, "route")] = "models@1",
            [(true, "nod")] = "models@1",
            [(true, "suggest")] = "models@1",
            [(true, "usage")] = "models@1",
        }.ToFrozenDictionary();

    internal static string? Required(string method, bool owner) => Operations.GetValueOrDefault((owner, method));
}

public sealed partial class ApplicationCenter
{
    private BundledPackage? Included(string identity) => extensions?.Included.FirstOrDefault(p =>
        identity.EndsWith("@" + VerifiedPackage.Hash(p.PublicKey),StringComparison.Ordinal));

    // Trust comes only from the composition root or this profile. Never accept key material from a bundle.
    private VerifiedPackage InspectSigned(SignedBundle bundle)
    {
        var facts = Facts();
        var bundled = extensions?.Included.FirstOrDefault(p => p.Bundle == bundle);
        if (bundled != null) return VerifiedPackage.Inspect(bundle,bundled.PublicKey,Signer.Bundled,facts);
        // R-22. This profile's development key is trusted only while developer mode is on. Otherwise
        // the signature is simply untrusted, and the answer does not mention the mode.
        byte[] key;
        try { key = facts.Mode ? Trust() : []; }
        catch (HostError) { key = []; }
        return VerifiedPackage.Inspect(bundle,key,Signer.Local,facts);
    }

    // R-11. A bundled package that does not pass admission makes the catalogue unavailable for it only.
    public object[] Catalogue() => extensions?.Included.Select(p =>
    {
        try
        {
            var package = VerifiedPackage.Inspect(p.Bundle,p.PublicKey,Signer.Bundled,Facts());
            return (object?)new { key=Key(package.Owner), name=package.Application!.Name, package.Version,
                package.KeyFingerprint, p.Publisher, p.Bundle };
        }
        catch (HostError) { return null; }
    }).OfType<object>().ToArray() ?? [];

    // D-27. Never infer a fresh installation from an absent lease, an unreadable slot or a
    // retired publisher's explicit stop. Only the Host composition root can designate Home.
    private LaunchPlan Plan(List<AppSummary> apps, bool diagnostic)
    {
        var item=extensions?.Included.SingleOrDefault(p=>p.Home);
        if (item==null) return new(null,"management");
        var key=Key(VerifiedPackage.Inspect(item.Bundle,item.PublicKey).Owner);
        var current=apps.SingleOrDefault(a=>a.Key==key);
        var state=current?.Installation.State;
        if (current==null && !diagnostic && !slots.ContainsKey(key) &&
            !Directory.Exists(Path.Combine(directory,key)) && retired.Values.All(x=>x.State=="active"))
            state="fresh";
        else if (state=="fresh") state=null; // Pre-existing record, possibly awaiting reconciliation.
        var next=Lifecycle.Home(state,!unavailable,current?.Running==true);
        // R-27. Preparing the bundled workbench is an installation like any other.
        return new(key,next=="prepare" && storage?.Snapshot.AdmissionPaused==true ? "management" : next);
    }

    private readonly Dictionary<string,(AppLabel Label,string State)> retired=new();

    private bool Retain(string key, AppLabel label)
    {
        if (label.Identity==null || extensions?.Retired(label.Identity)!=true) return false;
        var registry=DevelopmentProfile.Load<Registry>(Path.Combine(directory,key),DevelopmentProfile.Registry,16*1024*1024);
        if (key!=Key(label.Identity) || !registry.Valid(label.Identity) || registry.Pending!=null ||
            label.Name is not {Length:>0 and <=48}) throw new HostError("READ_ONLY");
        retired.Add(key,(label,registry.State));
        return true;
    }

    private AppOwner Owner(string key, Slot slot)
    {
        var fallback=Path.Combine(directory,key,"sessions-v1");
        return new(key,slot.Label.Identity,extensions?.Store(home,slot.Label.Identity,fallback) ?? fallback);
    }

    public async Task<string?> ExportSessionsAsync(string key)
    {
        if (retired.TryGetValue(key,out var archive))
        {
            var path=Path.Combine(directory,key);
            if (unavailable || !PrivateDirectory(directory) || !PrivateDirectory(path) ||
                DevelopmentProfile.Load<AppLabel>(path,"identity.json",2048)!=archive.Label)
                throw new HostError("READ_ONLY");
            return extensions?.Export(new(key,archive.Label.Identity,Path.Combine(path,"sessions-v1")));
        }
        var slot = Resolve(key);
        await slot.Gate.WaitAsync();
        try
        {
            if (Resolve(key) != slot || Key(slot.Label.Identity) != key ||
                DevelopmentProfile.Load<AppLabel>(Path.Combine(directory,key),"identity.json",2048) != slot.Label)
                throw new HostError("READ_ONLY");
            return extensions?.Export(Owner(key,slot));
        }
        finally { slot.Gate.Release(); }
    }

    private bool IsCurrent(string key, Slot slot, AppLease lease)
    {
        var state = slot.Service.State();
        return ReferenceEquals(Resolve(key),slot) && ReferenceEquals(CurrentLease(key,slot,state),lease);
    }

    // Never hold the slot gate across a model wait. The producer takes the same gate as ApplyAsync
    // only to check an effect and start it. Revocation cancels waiting producers before draining them.
    private async Task BoundaryAsync(string key, Slot slot, AppLease lease, Action begin, CancellationToken token)
    {
        await slot.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(key,slot,lease)) throw new HostError("DENIED",403);
            begin();
        }
        finally { slot.Gate.Release(); }
    }

    public Task<object> InvokeAsync(ServiceRequest call) => InvokeServiceAsync(call,false);
    public Task<object> DecideAsync(ServiceRequest call) => InvokeServiceAsync(call,true);

    private Task<object> InvokeServiceAsync(ServiceRequest call, bool trusted) =>
        EnterAsync(call,trusted,scope => scope.Invoke(call.Operation,call.Input,trusted));

    // R-23. Same identity, generation and capability checks, then wait for the model outside the gate.
    public async Task<string?> SuggestAsync(ServiceRequest call, string grant, string line, CancellationToken token)
    {
        if (call.Operation != "suggest") throw new HostError("DENIED",403);
        return await await EnterAsync(call,true,scope => scope.SuggestAsync(grant,line,token));
    }

    // D-43 / R-33. Same identity, generation and capability checks, then run read-only usage queries outside the gate.
    public async Task<object> UsageAsync(ServiceRequest call, CancellationToken token)
    {
        if (call.Operation != "usage") throw new HostError("DENIED",403);
        return await await EnterAsync(call,true,scope => scope.UsageAsync(call.Input,token));
    }

    // M6 #136. Trusted container listing runs outside slot.Gate after identity/generation/capability checks.
    public async Task<object> ResourceContainersAsync(ServiceRequest call, CancellationToken token)
    {
        if (call.Operation != "resourceContainers") throw new HostError("DENIED",403);
        return await await EnterAsync(call,true,scope => scope.ResourceContainersAsync(call.Input,token));
    }

    // M6 #229. Live note reference operations run outside slot.Gate after identity/generation/capability checks.
    public async Task<object> NoteReferencesAsync(ServiceRequest call, CancellationToken token)
    {
        if (call.Operation != "noteReferences") throw new HostError("DENIED",403);
        return await await EnterAsync(call,false,scope => scope.NoteReferencesAsync(call.Input,token));
    }

    public async Task<object> ResolveReferenceAsync(ServiceRequest call, CancellationToken token)
    {
        if (call.Operation != "resolveReference") throw new HostError("DENIED",403);
        return await await EnterAsync(call,false,scope => scope.ResolveReferenceAsync(call.Input,token));
    }

    public async Task<object> SubmitWithReferencesAsync(ServiceRequest call, CancellationToken token)
    {
        if (call.Operation != "submit") throw new HostError("DENIED",403);
        return await await EnterAsync(call,false,scope => scope.SubmitWithReferencesAsync(call.Input,token));
    }

    private async Task<T> EnterAsync<T>(ServiceRequest call, bool trusted, Func<IScopedServices,T> action)
    {
        if (unavailable || extensions == null) throw new HostError("NOT_READY");
        var slot = Resolve(call.Key);
        await slot.Gate.WaitAsync();
        try
        {
            var state = slot.Service.State();
            var lease = CurrentLease(call.Key,slot,state);
            var grant = ServiceProtocol.Required(call.Operation,trusted);
            if (lease == null || !Lifecycle.CanCall(
                call.Token is {Length:64} && CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(lease.Token),Encoding.ASCII.GetBytes(call.Token)),
                lease.Info.Key == call.Key, lease.Info.Generation == call.Generation,
                IsCurrent(call.Key,slot,lease), grant != null && lease.Capabilities.Contains(grant)))
                throw new HostError("DENIED",403);
            if (call.Input.ValueKind != JsonValueKind.Object) throw new HostError("BAD_INPUT",400);
            if (slot.Runtime is not SlotRuntime.Mounted mounted) throw new HostError("DENIED",403);
            var scope = mounted.Extensions;
            if (scope == null)
            {
                scope = extensions.Bind(new ServiceBinding(Owner(call.Key,slot),call.Generation,
                    state.Digest!,[..lease.Capabilities],(begin,token) => BoundaryAsync(call.Key,slot,lease,begin,token))
                    { Earlier=[..retired.Select(x => new AppOwner(x.Key,x.Value.Label.Identity,Path.Combine(directory,x.Key,"sessions-v1")))] });
                slot.Runtime = mounted with { Extensions = scope };
            }
            var result = action(scope);
            if (!IsCurrent(call.Key,slot,lease)) throw new HostError("DENIED",403);
            return result;
        }
        finally { slot.Gate.Release(); }
    }
}
