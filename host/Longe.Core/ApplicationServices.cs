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
    Func<Action,CancellationToken,Task> AtBoundary);
public sealed record BundledPackage(byte[] PublicKey, string Publisher, SignedBundle Bundle);

public interface IApplicationServices
{
    IReadOnlyList<BundledPackage> Included { get; }
    IScopedServices Bind(ServiceBinding binding);
    string? Export(AppOwner owner);
}

public interface IScopedServices : IAsyncDisposable
{
    object Invoke(string operation, JsonElement input, bool trusted);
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
            [(false, "create")] = "sessions@1",
            [(false, "snapshot")] = "sessions@1",
            [(false, "draft")] = "sessions@1",
            [(false, "lookup")] = "sessions@1",
            [(false, "submit")] = "agent@1",
            [(false, "void")] = "agent@1",
            [(false, "stop")] = "agent@1",
            [(false, "compress")] = "agent@1",
            [(false, "reconcile")] = "agent@1",
            [(false, "skills")] = "agent@1",
            [(true, "review")] = "agent@1",
            [(true, "decide")] = "agent@1",
            [(true, "select")] = "materials@1",
            [(true, "grant")] = "materials@1",
            [(true, "revoke")] = "materials@1",
            [(true, "picker")] = "materials@1",
            [(true, "practice")] = "materials@1",
            [(true, "editor")] = "documents@1",
            [(true, "publication")] = "documents@1",
            [(true, "connection")] = "models@1",
            [(true, "credential")] = "models@1",
            [(true, "handoff")] = "models@1",
            [(true, "route")] = "models@1",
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
        var bundled = extensions?.Included.FirstOrDefault(p => p.Bundle == bundle);
        return VerifiedPackage.Inspect(bundle, bundled?.PublicKey ?? Trust());
    }

    public object[] Catalogue() => extensions?.Included.Select(p =>
    {
        var package = VerifiedPackage.Inspect(p.Bundle,p.PublicKey);
        return (object)new { key=Key(package.Owner), name=package.Application!.Name, package.Version,
            package.KeyFingerprint, p.Publisher, p.Bundle };
    }).ToArray() ?? [];

    private AppOwner Owner(string key, Slot slot) =>
        new(key,slot.Label.Identity,Path.Combine(directory,key,"sessions-v1"));

    public async Task<string?> ExportSessionsAsync(string key)
    {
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

    private async Task<object> InvokeServiceAsync(ServiceRequest call, bool trusted)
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
            slot.Extensions ??= extensions.Bind(new ServiceBinding(Owner(call.Key,slot),call.Generation,
                state.Digest!,[..lease.Capabilities],(begin,token) => BoundaryAsync(call.Key,slot,lease,begin,token)));
            var result = slot.Extensions.Invoke(call.Operation,call.Input,trusted);
            if (!IsCurrent(call.Key,slot,lease)) throw new HostError("DENIED",403);
            return result;
        }
        finally { slot.Gate.Release(); }
    }

    private static async ValueTask CloseServices(Slot slot)
    {
        if (slot.Extensions is not { } scope) return;
        slot.Extensions = null;
        await scope.DisposeAsync();
    }
}
