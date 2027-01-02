using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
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
// R-37. Program is the archive of the worker the signed manifest names. It is not part of the bundle.
public sealed record BundledPackage(byte[] PublicKey, string Publisher, SignedBundle Bundle, bool Home=false,
    byte[]? Program=null);
public sealed record LaunchPlan(string? Key, string Action);
// T-55, R-44. One application that came with this Longe. Offer: what its owner can do with that copy now
// (install, reinstall, restore, upgrade), null when nothing. Prepare: Longe installs it by itself this once.
public sealed record BundledView(string Key, string Name, string Version, string? Offer, bool Prepare);
public sealed record RetainedHistory(string Key, string Name);

public interface IApplicationServices
{
    IReadOnlyList<BundledPackage> Included { get; }
    // Retired development publishers can only be read for an owner export. Never grant trust.
    bool Retired(string identity) => false;
    // D-59. The composition root may place a bundled application's saved user content in a
    // profile-fixed store. A file-installed application always keeps its own partition.
    string Store(string home, string identity, string fallback) => fallback;
    // R-45. The same for the folder its worker keeps its files in. `fallback` is the application's own partition.
    string Place(string home, string identity, string fallback) => fallback;
    // R-35. Wirings between bundled applications, given once when both are installed.
    IReadOnlyList<WiringLink> DefaultWirings => [];
    IScopedServices Bind(ServiceBinding binding);
    string? Export(AppOwner owner);
}

public interface IScopedServices : IAsyncDisposable
{
    object Invoke(string operation, JsonElement input, bool trusted);
    // R-69. Only the Host's confirmation surface starts or stops an external handoff.
    Task<object> ExternalAgUiAsync(string operation, JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
    // Memory R-7 (#284). An explicit consolidation may need several model calls.
    Task<object> ConsolidateMemoryAsync(JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
    // D-78. Only the signed workbench prepares library reads. I/O completes outside the application gate.
    Task<Func<object>> PrepareLibraryAsync(string operation, JsonElement input) =>
        Task.FromResult<Func<object>>(() => Invoke(operation,input,false));
    // R-23. This call outlives the gate: it starts an external request and returns text.
    Task<string?> SuggestAsync(string grant, string line, CancellationToken token) => Task.FromResult<string?>(null);
    // D-43 / R-33. Read-only provider usage queries run outside the slot gate after generation and capability checks.
    Task<object> UsageAsync(JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
    // M6 #136. Trusted owner-only container listing runs outside the slot gate so waiting on a provider page never deadlocks.
    Task<object> ResourceContainersAsync(JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
    // M15 #338. Trusted owner-only write-grant container listing, diff-card accept/reject & unknown-outcome reconcile run outside slot.Gate.
    Task<object> ResourceWriteContainersAsync(JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
    Task<object> ResourceWriteDecideAsync(JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
    Task<object> ResourceWriteReconcileAsync(JsonElement input, CancellationToken token) => throw new HostError("DENIED", 403);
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
            [(true, "resolveReference")] = "sessions@1",
            [(false, "organize")] = "sessions@1",
            [(false, "organization")] = "sessions@1",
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
            [(false, "steer")] = "agent@1",
            [(false, "void")] = "agent@1",
            [(false, "stop")] = "agent@1",
            [(false, "answer")] = "agent@1",
            [(false, "output")] = "agent@1",
            [(false, "compress")] = "agent@1",
            [(false, "reconcile")] = "agent@1",
            [(false, "skills")] = "agent@1",
            [(false, "reattach")] = "agent@1",
            [(false, "materialCard")] = "agent@1",
            [(false, "resourceState")] = "agent@1",
            [(false, "resourceWriteState")] = "agent@1",
            [(false, "noteReferences")] = "agent@1",
            [(false, "coldReviewStop")] = "agent@1",
            [(false, "attributeDeviation")] = "agent@1",
            [(false, "liupeiJob")] = "agent@1",
            [(false, "triageColdReview")] = "agent@1",
            [(false, "memoryList")] = "agent@1",
            [(false, "memorySave")] = "agent@1",
            [(false, "memoryDelete")] = "agent@1",
            [(false, "memoryMaintain")] = "agent@1",
            [(false, "taskBoard")] = "agent@1",
            [(false, "leadState")] = "agent@1",
            [(false, "legionState")] = "agent@1",
            [(false, "files")] = "materials@1",
            [(false, "find")] = "materials@1",
            [(true, "review")] = "agent@1",
            [(true, "decide")] = "agent@1",
            [(true, "access")] = "agent@1",
            [(true, "coldReviewPreview")] = "agent@1",
            [(true, "coldReviewStart")] = "agent@1",
            [(true, "background")] = "agent@1",
            [(true, "stopBackground")] = "agent@1",
            [(true, "hostVerifyPreview")] = "agent@1",
            [(true, "hostVerify")] = "agent@1",
            [(true, "liupeiIrreversiblePreview")] = "agent@1",
            [(true, "liupeiIrreversibleConfirm")] = "agent@1",
            [(true, "leadConfigure")] = "agent@1",
            [(true, "leadDispatch")] = "agent@1",
            [(true, "leadStop")] = "agent@1",
            [(false, "externalAgUiList")] = "agent@1",
            [(true, "externalAgUiRegister")] = "agent@1",
            [(true, "externalAgUiSend")] = "agent@1",
            [(true, "externalAgUiStop")] = "agent@1",
            [(true, "legionScan")] = "agent@1",
            [(true, "legionConfirm")] = "agent@1",
            [(true, "legionVerify")] = "agent@1",
            [(true, "legionAdopt")] = "agent@1",
            [(true, "normsCheckupPreview")] = "agent@1",
            [(true, "normsCheckupStart")] = "agent@1",
            [(true, "resourceProviders")] = "agent@1",
            [(true, "resourceContainers")] = "agent@1",
            [(true, "resourceGrant")] = "agent@1",
            [(true, "resourceRevoke")] = "agent@1",
            [(true, "resourceStatus")] = "agent@1",
            [(true, "taskBoardAuth")] = "agent@1",
            [(true, "resourceWriteProviders")] = "agent@1",
            [(true, "resourceWriteContainers")] = "agent@1",
            [(true, "resourceWriteGrant")] = "agent@1",
            [(true, "resourceWriteRevoke")] = "agent@1",
            [(true, "resourceWriteStatus")] = "agent@1",
            [(true, "resourceWriteCard")] = "agent@1",
            [(true, "resourceWriteDecide")] = "agent@1",
            [(true, "resourceWriteReconcile")] = "agent@1",
            [(true, "project")] = "materials@1",
            [(true, "folder")] = "materials@1",
            [(true, "worktreePreview")] = "materials@1",
            [(true, "worktreeChoice")] = "materials@1",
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
            [(true, "webSettings")] = "models@1",
            [(true, "webSettingsChange")] = "models@1",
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

public sealed record CatalogueEntry(string Key, string Name, string Version, string KeyFingerprint, string Publisher, SignedBundle Bundle);

public sealed partial class ApplicationCenter
{
    private BundledPackage? Included(string identity) => extensions?.Included.FirstOrDefault(p =>
        identity.EndsWith("@" + VerifiedPackage.Hash(p.PublicKey),StringComparison.Ordinal));

    // Trust comes only from the composition root or this profile. Never accept key material from a bundle.
    private VerifiedPackage InspectSigned(SignedBundle bundle)
    {
        var facts = Facts();
        var bundled = extensions?.Included.FirstOrDefault(p => p.Bundle == bundle);
        if (bundled != null) return Complete(bundled,facts);
        // R-22. A local signature is verified only against this profile’s public key.
        byte[] key;
        try { key = Trust(); }
        catch (HostError) { key = []; }
        return VerifiedPackage.Inspect(bundle,key,Signer.Local,facts);
    }

    private readonly ConditionalWeakTable<BundledPackage,Lazy<VerifiedPackage?>> admitted=[];

    // R-11. A bundled package that does not pass admission is unavailable itself, and only it: null. What it says
    // never changes while Longe runs, and the state is read often, so each answer is worked out once.
    private VerifiedPackage? Admitted(BundledPackage item) =>
        admitted.GetValue(item, candidate => new Lazy<VerifiedPackage?>(() =>
        {
            try { return Complete(candidate,Facts()); }
            catch (HostError) { return null; }
        })).Value;

    public CatalogueEntry[] Catalogue() => extensions?.Included.Select(p => Admitted(p) is { } package ?
        new CatalogueEntry(Key(package.Owner), package.Application!.Name, package.Version,
            package.KeyFingerprint, p.Publisher, p.Bundle) : null).OfType<CatalogueEntry>().ToArray() ?? [];

    // D-27, R-44. What came with this Longe. Only the Host composition root can designate Home, and only that one
    // may be opened. The others wait until it is open.
    private (LaunchPlan Home,BundledView[] Bundled) Plan(List<AppSummary> apps, bool diagnostic)
    {
        // Never infer a fresh installation from an absent lease, an unreadable slot or a retired publisher's
        // explicit stop. "fresh" on record is an install that may still await reconciliation.
        string? Settled(string key, string owner) => apps.SingleOrDefault(a=>a.Key==key)?.Installation.State switch
        {
            null => !diagnostic && !slots.ContainsKey(key) && !Directory.Exists(Path.Combine(directory,key)) &&
                retired.Values.All(x=>x.Node.State=="active" || !SamePackage(x.Label.Identity,owner)) ? "fresh" : null,
            "fresh" => null,
            var state => state
        };
        var paused=storage?.Snapshot.AdmissionPaused==true;
        var home=new LaunchPlan(null,"management");
        if (extensions?.Included.SingleOrDefault(p=>p.Home) is { } first && Admitted(first) is { } workbench)
        {
            var key=Key(workbench.Owner);
            var next=Lifecycle.Home(Settled(key,workbench.Owner),!unavailable,apps.SingleOrDefault(a=>a.Key==key)?.Running==true);
            // R-27. Preparing the bundled workbench is an installation like any other.
            home=new(key,next=="prepare" && paused ? "management" : next);
        }
        return (home,(extensions?.Included ?? []).Select(item=>(item.Home,Package:Admitted(item))).Where(x=>x.Package!=null).Select(x=>
        {
            var key=Key(x.Package!.Owner);
            return new BundledView(key,x.Package.Application!.Name,x.Package.Version,
                Offer(key,x.Package,apps.SingleOrDefault(a=>a.Key==key)?.Installation),
                !x.Home && !paused && Lifecycle.Beside(home.Action,Settled(key,x.Package.Owner),!unavailable));
        }).ToArray());
    }

    // R-44. What the owner can still do with a bundled copy. The preview has the last word, and says why not.
    private string? Offer(string key, VerifiedPackage package, HostState? state) => state switch
    {
        _ when unavailable => null,
        null => slots.ContainsKey(key) || Directory.Exists(Path.Combine(directory,key)) ? null : "install",
        { Pending: not null } => null,
        { State: "fresh" } => "install",
        { State: "removed" } => "reinstall",
        { State: "repair" } => "restore",
        { State: "active" } => Version3.Parse(state.Version) is { } now && now < package.Semantic ? "upgrade" : null,
        _ => null
    };

    private static bool SamePackage(string left, string right) =>
        left.Split('@')[0].Equals(right.Split('@')[0],StringComparison.Ordinal);

    // D-27, R-45. What an earlier development signature of a bundled application left. It never runs again.
    private readonly Dictionary<string,(AppLabel Label,WiringNode Node)> retired=new();

    private bool Retain(string key, AppLabel label)
    {
        if (label.Identity==null || extensions?.Retired(label.Identity)!=true) return false;
        var path=Path.Combine(directory,key);
        var registry=DevelopmentProfile.Load<Registry>(path,DevelopmentProfile.Registry,16*1024*1024);
        if (key!=Key(label.Identity) || !registry.Valid(label.Identity) || registry.Pending!=null ||
            label.Name is not {Length:>0 and <=48}) throw new HostError("READ_ONLY");
        retired.Add(key,(label,registry.Node(label.Identity.Split('@')[^1])));
        // R-45. The program files are copies Longe made of what it once shipped. What the owner saved stays.
        try { WorkerProgram.Discard(path); }
        catch (Exception error) when (BadFile(error)) { }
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

    public Task<object> InvokeAsync(ServiceRequest call) => InvokeAsync(call, CancellationToken.None);

    public async Task<object> InvokeAsync(ServiceRequest call, CancellationToken token)
    {
        if (call.Operation=="memoryMaintain" && call.Input.ValueKind==JsonValueKind.Object &&
            call.Input.TryGetProperty("action", out var action) && action.ValueKind==JsonValueKind.String &&
            action.GetString()=="consolidate")
        {
            // Start under the current lease, then release slot.Gate before the
            // model wait. Each dispatch and commit must re-enter BoundaryAsync.
            var pending = await EnterAsync(call,false,scope => scope.ConsolidateMemoryAsync(call.Input,token));
            return await pending.ConfigureAwait(false);
        }
        return await InvokeServiceAsync(call,false).ConfigureAwait(false);
    }

    public Task<object> DecideAsync(ServiceRequest call, CancellationToken token = default) =>
        call.Operation is "externalAgUiSend" or "externalAgUiStop"
            ? ExternalAgUiAsync(call, token) : InvokeServiceAsync(call,true);

    private async Task<object> ExternalAgUiAsync(ServiceRequest call, CancellationToken token)
    {
        // R-69. Dispatch under the current lease. A slow SSE stream must not block Stop or revoke.
        var (owner, pending) = await EnterAsync(call, true, scope =>
            (scope, scope.ExternalAgUiAsync(call.Operation, call.Input, token)));
        var result = await pending.ConfigureAwait(false);
        return await EnterAsync(call, true, scope => ReferenceEquals(owner, scope) ? result : throw new HostError("DENIED", 403));
    }

    private async Task<object> InvokeServiceAsync(ServiceRequest call, bool trusted)
    {
        if (!trusted && call.Operation == "submit")
            return await SubmitWithReferencesAsync(call,CancellationToken.None);
        if (!trusted && call.Input.ValueKind == JsonValueKind.Object && call.Operation == "skills" &&
            call.Input.TryGetProperty("library",out var ask) && ask.ValueKind == JsonValueKind.True)
        {
            var (owner,read) = await EnterAsync(call,false,scope => (scope,scope.PrepareLibraryAsync(call.Operation,call.Input)));
            var finish = await read;
            // A new mount with the same application id must never inherit the old result.
            return await EnterAsync(call,false,scope => ReferenceEquals(owner,scope) ? finish() : throw new HostError("DENIED",403));
        }
        return await EnterAsync(call,trusted,scope => scope.Invoke(call.Operation,call.Input,trusted));
    }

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

    // M15 #338. Trusted write-side resource operations that contact the provider run outside slot.Gate.
    public async Task<object> ResourceWriteContainersAsync(ServiceRequest call, CancellationToken token)
    {
        if (call.Operation != "resourceWriteContainers") throw new HostError("DENIED",403);
        return await await EnterAsync(call,true,scope => scope.ResourceWriteContainersAsync(call.Input,token));
    }

    public async Task<object> ResourceWriteDecideAsync(ServiceRequest call, CancellationToken token)
    {
        if (call.Operation != "resourceWriteDecide") throw new HostError("DENIED",403);
        return await await EnterAsync(call,true,scope => scope.ResourceWriteDecideAsync(call.Input,token));
    }

    public async Task<object> ResourceWriteReconcileAsync(ServiceRequest call, CancellationToken token)
    {
        if (call.Operation != "resourceWriteReconcile") throw new HostError("DENIED",403);
        return await await EnterAsync(call,true,scope => scope.ResourceWriteReconcileAsync(call.Input,token));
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
        return await await EnterAsync(call,true,scope => scope.ResolveReferenceAsync(call.Input,token));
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
                    { Earlier=[..retired.Where(x => SamePackage(x.Value.Label.Identity,slot.Label.Identity))
                        .Select(x => new AppOwner(x.Key,x.Value.Label.Identity,Path.Combine(directory,x.Key,"sessions-v1")))] });
                slot.Runtime = mounted with { Extensions = scope };
            }
            var result = action(scope);
            if (!IsCurrent(call.Key,slot,lease)) throw new HostError("DENIED",403);
            return result;
        }
        finally { slot.Gate.Release(); }
    }
}
