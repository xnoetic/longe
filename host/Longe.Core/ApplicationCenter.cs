using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cordis;
using Longe.LocalStorage;

namespace Longe.Core;

public sealed record AppLabel(string Identity, string Name);
// T-14, T-15. Capabilities is the verified declaration (when a package is installed).
// AvailableCapabilities is an observation for the owner, never a credential.
// R-16, R-18, R-20, R-22. Dependencies with how each stands, enabled applications depending on this one,
// and whether it relies on developer mode. Observations for the owner, never a credential.
public sealed record AppSummary(string Key, string Id, string Name, string[] Capabilities,
    HostState Installation, bool Running, string? Problem, string[] AvailableCapabilities, bool HasSessions=false,
    DependencyStatus[]? Dependencies=null, DependencyIssue[]? Dependents=null, bool Developer=false)
{
    // R-38, R-40. Its worker, while it is enabled and brings one.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkerView? Worker { get; init; }
    // R-43. It has files of its own to export, also after it was disabled or uninstalled.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Files { get; init; }
    // R-77. Declared outbound network destinations of the installed package.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NetworkDestination[]? Network { get; init; }
    // R-82. Declared normalized remote account slots of the installed package.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NormalizedAccountSlot[]? Accounts { get; init; }
}
public sealed record CenterView(string View, AppSummary[] Applications, RuntimeView Runtime,
    bool PreviousContent, string? Diagnostic, LaunchPlan Home, RetainedHistory[] Histories, BundledView[] Bundled);
// R-16, R-22. The preview also lists each dependency (marking another publisher's), the accepted
// contract version, who signed it and the experimental interfaces it uses.
public sealed record Preview(string Key, ApplicationManifest Application, string Publisher, string Fingerprint,
    string Action, string Digest, long Revision, long Generation, string? CurrentVersion, string Seal,
    DependencyStatus[]? Dependencies=null, string? Contract=null, Signer Signer=Signer.Bundled, string[]? Experimental=null)
{
    // R-34. Which applications this install takes over an interface of, and from whom.
    public TakeoverLine[] Takeover { get; init; } = [];
    // R-33. Which applications lose an interface with this version.
    public LosingLine[] Losing { get; init; } = [];
    // R-78. Non-null when upgrade or replace widens declared network destinations; commit requires matching digest.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NetworkWidening? NetworkWidened { get; init; }
    // R-82, D-119. Non-null when upgrade or replace widens or alters declared account slots (incl. clientId change).
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AccountWidening? AccountsWidened { get; init; }
}
// R-34. Takeover repeats the list the preview showed. The commit compares it with the list at that moment.
// R-78, R-82. NetworkWideningDigest and AccountWideningDigest confirm the exact digests shown in preview.
public sealed record Decision(string Key, Command Change, SignedBundle? Package = null, string? Seal = null,
    TrialResult? Trial = null, WiringMark[]? Takeover = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? NetworkWideningDigest = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? AccountWideningDigest = null);
public sealed record TrialResult(string Stamp, bool Ready);
// R-10. The original window sends back exactly the command it confirmed.
public sealed record VoidRequest(string Key, Command Change);
public sealed record TrialPage(string Stamp, string Html, string[] Capabilities, string? Text, long Revision);
public sealed record OpenedApplication(string Key, string Html, string Version, long Generation,
    string Token, string[] Capabilities,
    // R-31, R-39. It opens or wants interfaces, or brings a worker, so its page takes part in calls.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool Wired = false);
public sealed record AppCall(string Key, long Generation, string Token, string Operation, DraftEdit? Edit = null);

// S-1..S-9. One process lease, independent application journals. The directory is a projection,
// not a second database. A slow trial or unreadable slot must not block any other identity.
public sealed partial class ApplicationCenter(string home, HostRuntime runtime, IApplicationServices? extensions = null,
    StorageHealth? storage = null, RearviewLedger? rearview = null) : IAsyncDisposable
{
    private enum CenterPhase { Created, Starting, Running, Disposing, Disposed }

    private abstract record SlotRuntime
    {
        internal sealed record Unmounted : SlotRuntime;
        internal sealed record MountFailed(string Problem) : SlotRuntime;
        internal sealed record Mounted(PluginHandle Handle, IScopedServices? Extensions) : SlotRuntime;
        internal sealed record Disposed : SlotRuntime;
        internal static readonly Unmounted Empty = new();
        internal static readonly Disposed Gone = new();
    }

    private sealed class Slot(AppLabel label, HostService service, AppWorker worker)
    {
        internal AppLabel Label { get; } = label;
        internal HostService Service { get; } = service;
        internal AppWorker Worker { get; } = worker;
        internal SemaphoreSlim Gate { get; } = new(1,1);
        internal SemaphoreSlim Exporting { get; } = new(1,1);
        private SlotRuntime runtimeState = SlotRuntime.Empty;

        internal SlotRuntime Runtime
        {
            get => Volatile.Read(ref runtimeState);
            set => Volatile.Write(ref runtimeState,value);
        }

        internal PluginHandle? Handle => Runtime is SlotRuntime.Mounted m ? m.Handle : null;
        internal IScopedServices? Extensions => Runtime is SlotRuntime.Mounted m ? m.Extensions : null;
        internal string? Problem => Runtime is SlotRuntime.MountFailed f ? f.Problem : null;
    }

    private readonly ConcurrentDictionary<string,Slot> slots = new(StringComparer.Ordinal);
    private readonly Lock creation = new();
    private readonly Lock lifecycleGate = new();
    private readonly byte[] previewSecret = RandomNumberGenerator.GetBytes(32);
    // R-10. Voided first installs, which have no journal yet. Guarded by `creation`. The seal and
    // trial stamp an install needs are bound to `previewSecret`, so this process is their lifetime.
    private readonly Dictionary<(string Key,string RequestId),Receipt> voidedInstalls = new();
    private readonly ViewRegistry views = new();
    private readonly string directory = Path.Combine(home,"applications");
    // Filled by startup. Afterwards only ResumeAsync changes it, one call at a time.
    private readonly SemaphoreSlim resuming = new(1,1);
    private readonly HashSet<string> waiting = new(StringComparer.Ordinal);
    private CenterPhase centerPhase = CenterPhase.Created;
    private Task? disposeTask;
    private volatile bool legacy;
    private volatile bool unavailable;
    private volatile bool damaged;

    private bool IsUnavailable => unavailable || centerPhase is CenterPhase.Disposing or CenterPhase.Disposed;

    private static string Key(string identity) => VerifiedPackage.Hash(Encoding.UTF8.GetBytes(identity));
    private static bool IsKey(string? key) => key is { Length:64 } && key.All(char.IsAsciiHexDigitLower);
    private static bool BadFile(Exception error) => error is IOException or JsonException or
        UnauthorizedAccessException or InvalidDataException or ArgumentException or CryptographicException;
    private static bool PrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return false;
        var info = new DirectoryInfo(path);
        return info.Exists && info.LinkTarget == null &&
            (info.UnixFileMode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) == 0;
    }

    private byte[] Trust()
    {
        try { return DevelopmentProfile.Read(home,VerifiedPackage.TrustFile,256); }
        catch (Exception error) when (BadFile(error)) { throw new HostError("NO_PUBLISHER",400); }
    }

    private Slot Resolve(string key)
    {
        if (!IsKey(key) || !slots.TryGetValue(key,out var slot)) throw new HostError("NO_APP",404);
        if (!PrivateDirectory(directory) || !PrivateDirectory(Path.Combine(directory,key)))
            throw new HostError("READ_ONLY");
        return slot;
    }

    private Slot Load(string key, AppLabel label)
    {
        var bundle = Included(label.Identity ?? "");
        var trust = bundle?.PublicKey ?? Trust();
        if (label.Identity is not { Length: > 65 and <= 193 } || label.Name is not { Length: > 0 and <= 48 } ||
            key != Key(label.Identity) || !label.Identity.EndsWith("@" + VerifiedPackage.Hash(trust),StringComparison.Ordinal))
            throw new HostError("READ_ONLY");
        // R-11, R-22. The bundled catalogue's key stands for its publisher; this profile's key is the
        // local development key, trusted only while developer mode is on.
        var source = VerifiedPackage.Local(label.Identity,trust,bundle != null ? Signer.Bundled : Signer.Local,Facts) with
            { Publisher=bundle?.Publisher ?? VerifiedPackage.LocalPublisher };
        HostService service = null!;
        var worker = Watch(key,label.Identity,() => service);
        service = new HostService(Path.Combine(directory,key),source,runtime,storage,
            package => worker.TryAsync(package.Application!.Worker!));
        var slot = new Slot(label,service,worker);
        if (!slots.TryAdd(key,slot)) throw new HostError("CONFLICT");
        return slot;
    }

    public async Task StartAsync()
    {
        lock (lifecycleGate)
        {
            if (centerPhase != CenterPhase.Created) throw new InvalidOperationException("ApplicationCenter already started.");
            centerPhase = CenterPhase.Starting;
        }
        try
        {
            Volatile.Write(ref mode,ReadMode());
            LoadLoopbackOrigins();
            LoadAccounts();
            LoadManuscriptTypesetConsents();
            LoadExternalPublishLedger();
            // A pre-D-9 draft is never run or assigned to a new publisher. Offer its owner export
            // independently; unreadable early state never means a fresh install.
            var previous = Path.Combine(home,DevelopmentProfile.PreviousDraft);
            var oldRegistry = Path.Combine(home,DevelopmentProfile.Registry);
            if (File.Exists(previous) || File.Exists(oldRegistry))
            {
                try
                {
                    var content = PreviousContent();
                    legacy = content.Revision != 0 || content.Text.Length > 0;
                    if (!DevelopmentProfile.Load<Registry>(home,DevelopmentProfile.Registry,16*1024*1024)
                        .Valid(PreviousProfile.Identity)) unavailable = true;
                }
                catch (Exception error) when (BadFile(error) || error is HostError) { unavailable = true; }
                if (!unavailable && !OperatingSystem.IsWindows() && !Directory.Exists(directory) &&
                    new DirectoryInfo(directory).LinkTarget is null)
                    Directory.CreateDirectory(directory,UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            if (!PrivateDirectory(directory)) { unavailable = true; return; }
            string[] entries;
            try { entries = Directory.GetDirectories(directory); }
            catch (Exception error) when (BadFile(error)) { unavailable = true; return; }
            var loaded = new List<(string Key,Slot Slot)>();
            foreach (var path in entries)
            {
                try
                {
                    var key = Path.GetFileName(path);
                    if (!IsKey(key) || !PrivateDirectory(path)) { damaged = true; continue; }
                    var label=DevelopmentProfile.Load<AppLabel>(path,"identity.json",2048);
                    if (Retain(key,label)) continue;
                    loaded.Add((key,Load(key,label)));
                }
                catch (Exception error) when (BadFile(error) || error is HostError or InvalidOperationException)
                {
                    damaged = true;
                }
            }
            if (unavailable) return;
            LoadWiring();
            // R-23, R-28. An interrupted close of developer mode finishes before any re-check,
            // unless storage is paused (then start stays read-only and ResumeAsync finishes it).
            if (storage?.Snapshot.AdmissionPaused != true)
            {
                try { await ResumeClosingAsync(); }
                catch (Exception error) when (BadFile(error) || error is HostError) { damaged = true; }
            }
            foreach (var (key,slot) in loaded)
            {
                try
                {
                    if (!await slot.Service.StartAsync())
                        lock (waiting) waiting.Add(key);
                    await SynchronizeAsync(key,slot);
                }
                catch (Exception error) when (BadFile(error) || error is HostError or InvalidOperationException)
                {
                    damaged = true;
                }
            }
            lock (crossApp) GiveDefaults();
            ObserveWorkbenchModules("startup", notify: false);
        }
        finally
        {
            lock (lifecycleGate)
                if (centerPhase == CenterPhase.Starting) centerPhase = CenterPhase.Running;
        }
    }

    // R-28. Finish only the startup records that were held back while storage was paused. Each one closes
    // an interrupted operation or marks a damaged package. No request is sent or repeated.
    public async Task ResumeAsync()
    {
        if (IsUnavailable) return;
        await resuming.WaitAsync();
        try
        {
            if (IsUnavailable) return;
            if (storage?.Snapshot.AdmissionPaused != true && Volatile.Read(ref mode).Phase == DeveloperModePhase.Closing)
            {
                try { await ResumeClosingAsync(); }
                catch (Exception error) when (BadFile(error) || error is HostError) { }
            }
            string[] pendingKeys;
            lock (waiting) pendingKeys = waiting.ToArray();
            foreach (var key in pendingKeys)
            {
                try
                {
                    var slot = Resolve(key);
                    await slot.Gate.WaitAsync();
                    try
                    {
                        if (!await slot.Service.StartAsync()) continue;
                        lock (waiting) waiting.Remove(key);
                        await SynchronizeAsync(key,slot);
                    }
                    finally { slot.Gate.Release(); }
                }
                // One unreadable application must not hold back the others. It stays in the list.
                catch (Exception error) when (BadFile(error) || error is HostError or InvalidOperationException) { }
            }
            lock (crossApp) GiveDefaults();
            ObserveWorkbenchModules("startup", notify: false);
        }
        finally { resuming.Release(); }
    }

    public Draft PreviousContent()
    {
        var value = DevelopmentProfile.Load<Draft>(home,DevelopmentProfile.PreviousDraft,256*1024);
        return value.ReadableBy(PreviousProfile.Identity) ? value : throw new HostError("READ_ONLY");
    }

    private async Task SynchronizeAsync(string key, Slot slot)
    {
        try
        {
            var current = slot.Service.State();
            bool live = current.State == "active" && current.Pending == null;
            if (live && slot.Runtime is SlotRuntime.Mounted { Handle.IsActive:true } &&
                runtime.Lookup(key)?.Info.Generation == current.Generation) return;
            CancelNetworkFlights(key);
            Quiesce(slot);
            await UnmountSlotAsync(slot,SlotRuntime.Empty);
            if (!live)
            {
                var reason = current.State switch
                {
                    "disabled" => "disabled",
                    "removed" => "uninstalled",
                    "repair" => "damaged",
                    _ => "generation_changed"
                };
                views.RevokeApp(key, null, reason);
                OnPackageStopped?.Invoke(slot.Label.Identity.Split('@')[0]);
                return;
            }
            try
            {
                var handle = await runtime.MountAsync(key,current.Generation!.Value,slot.Service.Active());
                slot.Runtime = new SlotRuntime.Mounted(handle,null);
                CancelNetworkFlights(key, current.Generation!.Value);
                views.RevokeApp(key, current.Generation!.Value, "generation_changed");
                OnPackageGenerationChanged?.Invoke(slot.Label.Identity, current.Generation!.Value);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Keep the confirmed journal; do not report a missing provider as a running application.
                slot.Runtime = new SlotRuntime.MountFailed("NOT_READY");
                views.RevokeApp(key, null, "not_ready");
            }
        }
        finally
        {
            Supervise(key,slot);
            // R-34, R-36. A re-enabled taker or changed generation ends any in-flight call that is no longer valid.
            lock (crossApp) SweepFlights();
            ObserveWorkbenchModules("lifecycle");
        }
    }

    private static async ValueTask UnmountSlotAsync(Slot slot, SlotRuntime nextState)
    {
        var previous = slot.Runtime;
        slot.Runtime = nextState;
        if (previous is not SlotRuntime.Mounted mounted) return;
        try
        {
            if (mounted.Extensions is { } scope) await scope.DisposeAsync();
        }
        finally
        {
            await mounted.Handle.DisposeAsync();
        }
    }

    // S-3, R-7. The directory can still hold an earlier generation during a handoff.
    // Report only the provider that can serve this exact installation.
    private AppLease? CurrentLease(string key, Slot slot, HostState state)
    {
        if (IsUnavailable || state is not { State:"active", Pending:null } ||
            slot.Runtime is not SlotRuntime.Mounted { Handle.IsActive:true }) return null;
        var lease = runtime.Lookup(key);
        return lease != null && !lease.Stopping.IsCancellationRequested &&
            lease.Info.Key == key && lease.Info.Generation == state.Generation ?
            lease : null;
    }

    /// <summary>R-50, R-52. Notified when an application stops running (disabled, removed, repair, or pending) so
    /// the bundled workbench can cancel any in-flight local-agent turn tied to that shell.</summary>
    public Action<string>? OnPackageStopped { get; set; }
    /// <summary>M6 #136, R-5. Notified when an application mounts a new generation so stale resource grants expire.</summary>
    public Action<string, long>? OnPackageGenerationChanged { get; set; }

    /// <summary>Workbench R-50. Package ids of the applications running now. Takes no application's Gate, so a
    /// service may ask while its own application is being served.</summary>
    public string[] RunningPackages() => IsUnavailable ? [] : slots.Where(p =>
            p.Value.Runtime is SlotRuntime.Mounted { Handle.IsActive:true } &&
            runtime.Lookup(p.Key) is { Stopping.IsCancellationRequested:false })
        .Select(p => p.Value.Label.Identity.Split('@')[0]).ToArray();

    public CenterView State()
    {
        var summary = new List<AppSummary>();
        var broken = damaged;
        var nodes = Nodes();
        foreach (var pair in slots.OrderBy(p => p.Key,StringComparer.Ordinal))
        {
            try
            {
                var slot = Resolve(pair.Key);
                var state = slot.Service.Describe(out var meta,out var candidates);
                var lease = CurrentLease(pair.Key,slot,state);
                var node = nodes.FirstOrDefault(n => n.Key == pair.Key)?.Node ?? slot.Service.Node();
                state = Crossed(state,nodes,node,meta?.Name ?? slot.Label.Name,candidates);
                summary.Add(new AppSummary(pair.Key,slot.Label.Identity.Split('@')[0],meta?.Name ?? slot.Label.Name,
                    meta?.Capabilities ?? [],state,lease != null,slot.Problem,lease?.Capabilities.ToArray() ?? [],
                    extensions != null && Directory.Exists(Owner(pair.Key,slot).Store),
                    Statuses(nodes,node.Id,Split(node.Id).Publisher,node.Deps,node.Dev),Dependents(nodes,node.Id),node.Dev)
                    { Worker=lease == null ? null : slot.Worker.View(),Files=Keeps(slot,state.Data.Saved),
                      Network=meta?.Network is { Length: > 0 } net ? net : null,
                      Accounts=meta?.Accounts is { Length: > 0 } ? AppAccountPolicy.NormalizeAll(meta.Network, meta.Accounts) : null });
            }
            catch (Exception error) when (BadFile(error) || error is HostError) { broken = true; }
        }
        var plan = Plan(summary,broken || unavailable);
        return new CenterView(unavailable ? "diagnostics" : "management",summary.ToArray(),runtime.View(),
            legacy,unavailable ? "READ_ONLY" : broken ? "PARTIAL" : null,plan.Home,
            retired.Where(x=>Directory.Exists(Path.Combine(directory,x.Key,"sessions-v1")))
                .Select(x=>new RetainedHistory(x.Key,x.Value.Label.Name)).ToArray(),plan.Bundled);
    }

    private string Seal(string key, string action, string digest, long revision, long generation)
    {
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new SealPayload(key,action,digest,revision,generation),CoreJsonContext.Strict.SealPayload);
        return Convert.ToHexStringLower(HMACSHA256.HashData(previewSecret,canonical));
    }

    // A-37. No staging, no application code or instance creation while the user is reviewing.
    public Preview Inspect(SignedBundle package)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        var candidate = InspectSigned(package);
        var key = Key(candidate.Owner);
        var present = slots.ContainsKey(key);
        if (!present && Directory.Exists(Path.Combine(directory,key))) throw new HostError("READ_ONLY");
        var state = present ? Resolve(key).Service.State(candidate) : null;
        var action = state?.State switch
        {
            null or "fresh" => "install",
            // R-22 (versionGate). Newer upgrades; the same version with other content reinstalls in developer mode.
            "active" => Core.DeveloperMode.VersionGate(Facts().Mode,Version3.Parse(state.Version) ?? default,
                candidate.Semantic,candidate.Digest == state.Digest) is "replace" ? "replace" : "upgrade",
            "removed" => "reinstall",
            "repair" => "restore", "disabled" => throw new HostError("DISABLED"),
            _ => throw new HostError("READ_ONLY")
        };
        var choice = state?.Actions.Single(option => option.Action == action);
        if (choice is { Allowed:false }) throw new HostError(choice.Code,409,choice.Detail);
        // R-17..R-21. The preview checks the other applications too; the commit checks again under the lock.
        if (Judge(candidate.Owner,action,candidate) is { } refused) throw refused;
        var rev = state?.Revision ?? 0;
        var generation = state?.Generation ?? 0;
        var (takeover,losing) = WiringPreview(candidate,action,rev);
        var networkWidened = NetworkWideningFor(key,action,candidate);
        var accountsWidened = AccountWideningFor(key,action,candidate);
        return new Preview(key,candidate.Application!,Included(candidate.Owner)?.Publisher ?? VerifiedPackage.LocalPublisher,candidate.KeyFingerprint,
            action,candidate.Digest,rev,generation,state?.Version,Seal(key,action,candidate.Digest,rev,generation),
            Statuses(Nodes(),candidate.Owner,candidate.KeyFingerprint,candidate.Requires,candidate.ReliesOnMode),
            candidate.Contract.Version.ToString(),candidate.Signer,candidate.Experimental.ToArray())
            { Takeover=takeover,Losing=losing,NetworkWidened=networkWidened,AccountsWidened=accountsWidened };
    }

    private Receipt? VoidedInstall(string key, Command command)
    {
        if (!voidedInstalls.TryGetValue((key,command.RequestId),out var receipt)) return null;
        return receipt.Fingerprint == HostService.Fingerprint(command) ? receipt : throw new HostError("CONFLICT");
    }

    // R-10. Checked before the slot, under the same lock that creates it: a voided first install
    // cannot create a journal later, even after another confirmation created one.
    private (Slot? Slot,Receipt? Voided) GetOrCreate(Decision input, VerifiedPackage? selected)
    {
        lock (creation)
        {
            if (VoidedInstall(input.Key,input.Change) is { } voided) return (null,voided);
            if (slots.ContainsKey(input.Key)) return (Resolve(input.Key),null);
            if (selected == null || input.Change is not { Action:"install",Revision:0,Generation:0 })
                throw new HostError("NO_APP",404);
            var label = new AppLabel(selected.Owner,selected.Application!.Name);
            var path = Path.Combine(directory,input.Key);
            if (Directory.Exists(path) || new DirectoryInfo(path).LinkTarget != null)
                throw new HostError("READ_ONLY");
            // R-34. A changed takeover list writes nothing, not even the application's directory.
            lock (crossApp)
                if (TakeoverChanged(selected.Owner,"install",selected,input.Takeover,out _) is { } refused) throw refused;
            storage?.Require(StorageWork.Change);
            try { DevelopmentProfile.InitializeApp(path,label); }
            catch (Exception error) when (storage?.Report(error,"applications") == true) { throw; }
            return (Load(input.Key,label),null);
        }
    }

    private VerifiedPackage? Validate(Decision input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        var cmd = input.Change;
        if (!IsKey(input.Key) || cmd == null || cmd.RequestId is not { Length:32 } ||
            !cmd.RequestId.All(char.IsAsciiHexDigitLower)) throw new HostError("BAD_INPUT",400);
        VerifiedPackage? selected = null;
        if (input.Package != null)
        {
            selected = InspectSigned(input.Package);
            if (Key(selected.Owner) != input.Key || cmd.Digest != selected.Digest ||
                input.Seal != Seal(input.Key,cmd.Action,selected.Digest,cmd.Revision,cmd.Generation))
                throw new HostError("STALE");
        }
        else if (cmd.Action is "install" or "upgrade" or "replace" or "reinstall") throw new HostError("BAD_PACKAGE");
        return selected;
    }

    // A-12. An authenticated management client can run this copy only after confirmation.
    // Bind it to this process, command (including digest and request id), identity and exact data.
    // Never issue a live app lease or make any changes while preparing the copy.
    private string TrialStamp(Decision input, Draft copy)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new TrialStampPayload(input.Key,input.Change,copy),CoreJsonContext.Strict.TrialStampPayload);
        return Convert.ToHexStringLower(HMACSHA256.HashData(previewSecret,bytes));
    }

    public TrialPage PrepareTrial(Decision input)
    {
        var selected = Validate(input);
        if (input.Trial != null || input.Change.Digest == null) throw new HostError("BAD_INPUT",400);
        VerifiedPackage candidate;
        Draft copy;
        if (slots.ContainsKey(input.Key))
            (candidate,copy) = Resolve(input.Key).Service.TrialSource(input.Change,selected);
        else
        {
            if (selected == null || input.Change is not { Action:"install",Revision:0,Generation:0 } ||
                Directory.Exists(Path.Combine(directory,input.Key))) throw new HostError("STALE");
            candidate = selected;
            copy = Draft.Empty(candidate.Owner);
        }
        if (Judge(candidate.Owner,input.Change.Action,candidate) is { } refused) throw refused;
        if (CheckNetworkReconfirm(input.Key,input.Change.Action,candidate,input.NetworkWideningDigest) is { } netRefused) throw netRefused;
        if (CheckAccountReconfirm(input.Key,input.Change.Action,candidate,input.AccountWideningDigest) is { } accRefused) throw accRefused;
        var capabilities = candidate.Application?.Capabilities ?? throw new HostError("BAD_PACKAGE");
        return new TrialPage(TrialStamp(input,copy),candidate.Html,capabilities,
            capabilities.Contains("data.read") ? copy.Text : null,copy.Revision);
    }

    public async Task<Receipt> ApplyAsync(Decision input)
    {
        var selected = Validate(input);
        var cmd = input.Change;
        var activation = cmd.Action is "install" or "upgrade" or "replace" or "enable" or "restore" or "reinstall";
        if (activation != (input.Trial != null)) throw new HostError("STALE");
        bool VerifyTrial(Draft copy)
        {
            if (input.Trial is not { Stamp.Length:64 } trial || !trial.Stamp.All(char.IsAsciiHexDigitLower) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(trial.Stamp),
                    Encoding.ASCII.GetBytes(TrialStamp(input,copy)))) throw new HostError("STALE");
            return trial.Ready;
        }
        if (selected != null && !slots.ContainsKey(input.Key))
            _ = VerifyTrial(Draft.Empty(selected.Owner));
        var (slot,voided) = GetOrCreate(input,selected);
        if (voided != null) return voided;
        await slot!.Gate.WaitAsync();
        try
        {
            // R-21. The cross-application decision and this application's intent are one update. The
            // lock covers only that synchronous prefix; the trial runs after it is released.
            // R-34. The takeover list is part of the same decision; what it takes over is committed with the trial's end.
            var previousAccounts = cmd.Action is "upgrade" or "replace" or "uninstall"
                ? slot.Service.ActiveAccounts()
                : [];
            Task<Receipt> started;
            TakeoverRow[] rows = [];
            lock (crossApp)
                started = slot.Service.ApplyAsync(cmd,selected,activation ? VerifyTrial : null,(action,candidate) =>
                    CrossCheck(slot)(action,candidate) ??
                    CheckNetworkReconfirm(input.Key,action,candidate,input.NetworkWideningDigest) ??
                    CheckAccountReconfirm(input.Key,action,candidate,input.AccountWideningDigest) ??
                    AcceptTakeover(slot.Label.Identity,action,candidate,input.Takeover,out rows),Committing(() => rows));
            CancelNetworkFlights(input.Key);
            Quiesce(slot);
            var result = await started;
            await SynchronizeAsync(input.Key,slot);
            if (result.Phase == "applied")
            {
                if (cmd.Action == "uninstall")
                {
                    await OnAccountAppUninstalledAsync(input.Key, slot.Label.Identity, previousAccounts).ConfigureAwait(false);
                }
                else if (cmd.Action is "upgrade" or "replace")
                {
                    var nextAccounts = slot.Service.ActiveAccounts();
                    await OnAccountUpgradeCommittedAsync(input.Key, slot.Label.Identity, previousAccounts, nextAccounts).ConfigureAwait(false);
                }
            }
            return result;
        }
        finally { slot.Gate.Release(); }
    }

    public Receipt Find(string key,string request)
    {
        lock (creation)
            if (voidedInstalls.TryGetValue((key,request),out var voided)) return voided;
        return Resolve(key).Service.Find(request);
    }

    // R-10, S-4. Only the user's management window calls this, for its own unanswered request.
    // Takes the application's own gate (never another application's) and the same journal gate
    // as execution. Nothing is resent here: the window shows the current version again.
    public async Task<Receipt> VoidAsync(VoidRequest input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input == null || !IsKey(input.Key)) throw new HostError("BAD_INPUT",400);
        var cmd = input.Change;
        HostService.RequireWellFormed(cmd);
        lock (creation)
        {
            if (VoidedInstall(input.Key,cmd) is { } earlier) return earlier;
            if (!slots.ContainsKey(input.Key))
            {
                // The only request that could create this journal is a first install at 0/0.
                if (cmd is not { Action:"install",Revision:0,Generation:0 }) throw new HostError("NO_APP",404);
                if (Directory.Exists(Path.Combine(directory,input.Key))) throw new HostError("READ_ONLY");
                var receipt = new Receipt("user",cmd.RequestId,HostService.Fingerprint(cmd),cmd.Action,
                    "voided","VOIDED",null,cmd.Digest,0,0);
                voidedInstalls.Add((input.Key,cmd.RequestId),receipt);
                return receipt;
            }
        }
        var slot = Resolve(input.Key);
        await slot.Gate.WaitAsync();
        try { return slot.Service.Void(cmd); }
        finally { slot.Gate.Release(); }
    }
    public Draft Export(string key) => Resolve(key).Service.Export();

    public async Task<OpenedApplication> OpenAsync(string key)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        var slot = Resolve(key);
        await slot.Gate.WaitAsync();
        try
        {
            var active = slot.Service.Active();
            var lease = CurrentLease(key,slot,slot.Service.State()) ?? throw new HostError("NO_APP");
            return new OpenedApplication(key,active.Html,active.Version,lease.Info.Generation,lease.Token,
                lease.Capabilities.ToArray(),lease.Provides.Count + lease.Consumes.Count > 0 || lease.Worker != null);
        }
        finally { slot.Gate.Release(); }
    }

    // R-7. Serialize authorization with deactivation and the final write. A frame receives no
    // owner session, management endpoint or path. Its MessagePort exposes two operations only.
    public async Task<Draft> CallAsync(AppCall input)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        var slot = Resolve(input.Key);
        await slot.Gate.WaitAsync();
        try
        {
            var state = slot.Service.State();
            var lease = CurrentLease(input.Key,slot,state);
            var authorized = Lifecycle.CanCall(lease != null && input.Token is { Length:64 } &&
                    CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(lease.Token),Encoding.ASCII.GetBytes(input.Token)),
                lease?.Info.Key == input.Key,lease?.Info.Generation == input.Generation && state.Generation == input.Generation,
                state is { State:"active",Pending:null } && slot.Handle is { IsActive:true },
                input.Operation is "data.read" or "data.write" && lease?.Capabilities.Contains(input.Operation) == true);
            if (!authorized) throw new HostError("DENIED",403);
            if (input.Operation == "data.read") return slot.Service.Export();
            if (input.Edit == null || input.Edit.Generation != input.Generation) throw new HostError("STALE");
            return slot.Service.Save(input.Edit);
        }
        finally { slot.Gate.Release(); }
    }

    // D-127, R-103. Per-application temporary UI draft scratchpad stored in the local private profile.
    // Authorized by the exact same R-7 active lease as CallAsync (no extra manifest capability required),
    // never stored in browser storage, never mixed into formal Export/ExportFilesAsync, and strictly gated
    // by R-27 StorageHealth on write while keeping explicit clear available to reclaim space.
    private const int GeneralScratchpadMaxBytes = 256 * 1024;
    private const int BundledWorkerScratchpadMaxBytes = 2 * 1024 * 1024;
    // A-191. A single ASCII character such as '<' can occupy six bytes in JSON. Leave room for
    // the containing object and check the actual UTF-8 payload size after decoding it.
    private static int ScratchpadEnvelopeLimit(int maxBytes) => checked(maxBytes * 6 + 64 * 1024);
    internal static int ScratchpadRequestMaxBytes => ScratchpadEnvelopeLimit(BundledWorkerScratchpadMaxBytes);
    private static readonly AppScratchpadResult EmptyScratchpad = new(false,null,null);
    private static readonly AppScratchpadResult DamagedScratchpad = new(false,null,null,Corrupted:true);

    // R-6, R-103. Never initialize a missing folder when reading, or mistake damage for an empty slot.
    private static AppScratchpadResult ReadScratchpad(string folder,string ownerTag,int maxBytes)
    {
        try
        {
            var dir = LocalPathProbe.InspectKind(folder);
            if (dir == null) return EmptyScratchpad;
            if (dir != LocalPathEntryKind.Directory || !PrivateDirectory(folder)) return DamagedScratchpad;
            var kind = LocalPathProbe.InspectKind(Path.Combine(folder,DevelopmentProfile.Scratchpad));
            if (kind == null) return EmptyScratchpad;
            if (kind != LocalPathEntryKind.RegularFile) return DamagedScratchpad;

            var bytes = DevelopmentProfile.Read(folder,DevelopmentProfile.Scratchpad,ScratchpadEnvelopeLimit(maxBytes));
            var stored = JsonSerializer.Deserialize(bytes,CoreJsonContext.Strict.AppScratchpadStored);
            if (stored == null || !string.Equals(stored.Identity,ownerTag,StringComparison.Ordinal) ||
                stored.Payload == null || Encoding.UTF8.GetByteCount(stored.Payload) > maxBytes ||
                stored.UpdatedAt == default || stored.Revision != null && !Guid.TryParseExact(stored.Revision,"N",out _))
                return DamagedScratchpad;
            // Older scratchpads have no revision. The original bytes give readers a stable version
            // without rewriting anything until the next explicit mutation.
            var revision = stored.Revision ?? VerifiedPackage.Hash(bytes);
            return new AppScratchpadResult(true,stored.Payload,stored.UpdatedAt,Revision:revision);
        }
        catch (Exception error) when (BadFile(error)) { return DamagedScratchpad; }
    }

    public async Task<AppScratchpadResult> ScratchpadAsync(AppScratchpadRequest input)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || !IsKey(input.Key) || input.Operation is not ("read" or "write" or "clear"))
            throw new HostError("BAD_INPUT",400);
        var slot = Resolve(input.Key);
        await slot.Gate.WaitAsync();
        try
        {
            var state = slot.Service.State();
            var lease = CurrentLease(input.Key,slot,state);
            var authorized = Lifecycle.CanCall(
                lease != null && input.Token is { Length:64 } &&
                    CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(lease.Token),Encoding.ASCII.GetBytes(input.Token)),
                lease?.Info.Key == input.Key,
                lease?.Info.Generation == input.Generation && state.Generation == input.Generation,
                state is { State:"active",Pending:null } && slot.Handle is { IsActive:true },
                true);
            if (!authorized) throw new HostError("DENIED",403);

            var fallback = Path.Combine(directory,input.Key);
            var folder = extensions?.Place(home,slot.Label.Identity,fallback) ?? fallback;
            var isBundledFixed = !string.Equals(folder,fallback,StringComparison.Ordinal);
            var ownerTag = isBundledFixed ? "bundled:" + slot.Label.Identity.Split('@')[0] : slot.Label.Identity;
            var maxBytes = isBundledFixed && lease?.Worker != null
                ? BundledWorkerScratchpadMaxBytes : GeneralScratchpadMaxBytes;
            if (input.Operation == "write")
            {
                storage?.Require(StorageWork.Change);
                if (input.Payload == null) throw new HostError("BAD_INPUT",400);
                if (Encoding.UTF8.GetByteCount(input.Payload) > maxBytes)
                    throw new HostError("DRAFT_TOO_LARGE",413);
            }

            // A-189. Read, compare and replace under the same gate. A stale page cannot erase a
            // different window's draft, including when it automatically clears after a formal save.
            var current = ReadScratchpad(folder,ownerTag,maxBytes);
            if (input.Operation == "read") return current;
            if (current.Corrupted) throw new HostError("READ_ONLY");
            if (input.Operation == "clear" && !current.Exists) return current;
            if (!string.Equals(input.ExpectedRevision,current.Revision,StringComparison.Ordinal))
                throw new HostError("DRAFT_CHANGED",409);

            if (input.Operation == "clear")
            {
                // Reclaiming space stays allowed even under STORAGE_PAUSED.
                try { File.Delete(Path.Combine(folder,DevelopmentProfile.Scratchpad)); }
                catch (Exception error) when (BadFile(error)) { throw new HostError("READ_ONLY"); }
                return EmptyScratchpad;
            }

            try
            {
                if (isBundledFixed) DevelopmentProfile.EnsureFolder(folder);
                if (!PrivateDirectory(folder)) throw new HostError("READ_ONLY");
                var now = DateTimeOffset.UtcNow;
                var revision = Guid.NewGuid().ToString("N");
                DevelopmentProfile.Store(folder,DevelopmentProfile.Scratchpad,
                    new AppScratchpadStored(ownerTag,input.Payload!,now,revision));
                return new AppScratchpadResult(true,input.Payload,now,Revision:revision);
            }
            catch (HostError) { throw; }
            catch (Exception error) when (BadFile(error))
            {
                storage?.Report(error,"applications");
                throw new HostError("UNAVAILABLE",503);
            }
        }
        finally { slot.Gate.Release(); }
    }

    // S-10 / R-15. Host-issued view identity bound to (app, workspace, object, generation).
    // Never stores user drafts, message text, file paths or credentials.
    private long? LiveGeneration(string key)
    {
        if (unavailable || !IsKey(key) || !slots.TryGetValue(key, out var slot)) return null;
        try
        {
            var state = slot.Service.State();
            return CurrentLease(key, slot, state)?.Info.Generation;
        }
        catch (Exception error) when (BadFile(error) || error is HostError) { return null; }
    }

    public ViewSummary RegisterView(ViewOpenRequest request)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (request == null || string.IsNullOrWhiteSpace(request.AppKey) ||
            string.IsNullOrWhiteSpace(request.ObjectKind) || string.IsNullOrWhiteSpace(request.ObjectId))
            throw new HostError("BAD_INPUT", 400);
        if (request.ObjectKind == "tutorial")
        {
            if (request.AppKey != ViewRegistry.TutorialAppKey || !string.IsNullOrEmpty(request.Workspace))
                throw new HostError("BAD_INPUT", 400);
            return views.Register(ViewRegistry.TutorialAppKey, "Longe 帮助与教程", "tutorial",
                request.ObjectId, "", 0, request.Gap);
        }
        if (!IsKey(request.AppKey)) throw new HostError("BAD_INPUT", 400);
        var slot = Resolve(request.AppKey);
        var state = slot.Service.Describe(out var meta);
        var lease = CurrentLease(request.AppKey, slot, state) ?? throw new HostError("NO_APP");
        if (request.ObjectKind == "application")
        {
            if (request.ObjectId != request.AppKey || !string.IsNullOrEmpty(request.Workspace))
                throw new HostError("BAD_INPUT", 400);
        }
        else if (request.ObjectKind == "module")
        {
            if (request.ObjectId is not ("models" or "usage") || !string.IsNullOrEmpty(request.Workspace) ||
                string.IsNullOrEmpty(request.HostAppKey) || request.ConsentSerial is not { } serial)
                throw new HostError("BAD_INPUT", 400);
            var hostSlot = Resolve(request.HostAppKey);
            var hostState = hostSlot.Service.State();
            var hostLease = CurrentLease(request.HostAppKey, hostSlot, hostState) ?? throw new HostError("NO_APP");
            var expectedIface = request.ObjectId == "models" ? WorkbenchModuleRules.ModelsInterface : WorkbenchModuleRules.UsageInterface;
            lock (crossApp)
            {
                if (wiring == null) throw new HostError("WIRING_MISSING", 409);
                var consent = wiring.Consents.FirstOrDefault(c => c.Serial == serial);
                if (consent == null || consent.Interface != expectedIface ||
                    Key(consent.User) != request.HostAppKey || Key(consent.Provider) != request.AppKey)
                    throw new HostError("WIRING_MISSING", 409);
                var userNode = Side(consent.User, provider: false);
                var providerNode = Side(consent.Provider, provider: true);
                if (!Wiring.Live(userNode, providerNode, consent) || Wiring.Widened(userNode, providerNode, consent))
                    throw new HostError("WIRING_ENDED", 409);
                if (providerNode.State != "active" || providerNode.Pending)
                    throw new HostError("PROVIDER_STOPPED", 409);
            }
            var modName = meta?.Name ?? slot.Label.Name;
            return views.Register(request.AppKey, modName, request.ObjectKind, request.ObjectId,
                "", lease.Info.Generation, null, request.HostAppKey, hostLease.Info.Generation, serial);
        }
        else if (request.ObjectKind is "session" or "tools" or "review")
        {
            if (!lease.Capabilities.Contains("sessions@1")) throw new HostError("DENIED", 403);
        }
        else throw new HostError("BAD_INPUT", 400);
        var name = meta?.Name ?? slot.Label.Name;
        return views.Register(request.AppKey, name, request.ObjectKind, request.ObjectId,
            request.Workspace ?? "", lease.Info.Generation);
    }

    public ViewSummary AttachView(string viewId)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        // R-93. Match ObserveWorkbenchModules: acquire wiring before the view registry.
        ViewSummary view;
        ViewOutcome outcome;
        lock (crossApp)
            (view, outcome) = views.Attach(viewId, LiveGeneration, ModuleViewStillAlive);
        return outcome switch
        {
            ViewOutcome.Accepted or ViewOutcome.AlreadyActive => view,
            ViewOutcome.StaleRevoked => throw new HostError("STALE"),
            ViewOutcome.DeniedClosed => throw new HostError("NO_VIEW", 410),
            ViewOutcome.DeniedRevoked => throw new HostError("DENIED", 403),
            _ => throw new HostError("DENIED", 403)
        };
    }

    public ViewSummary VerifyView(string viewId)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        // R-93. Match ObserveWorkbenchModules: acquire wiring before the view registry.
        ViewSummary view;
        ViewOutcome outcome;
        lock (crossApp)
            (view, outcome) = views.Check(viewId, LiveGeneration, ModuleViewStillAlive);
        return outcome switch
        {
            ViewOutcome.Accepted => view,
            ViewOutcome.DeniedNotAttached => throw new HostError("DENIED", 403),
            ViewOutcome.StaleRevoked => throw new HostError("STALE"),
            ViewOutcome.DeniedClosed => throw new HostError("NO_VIEW", 410),
            ViewOutcome.DeniedRevoked => throw new HostError("DENIED", 403),
            _ => throw new HostError("DENIED", 403)
        };
    }

    public ViewSummary CloseView(string viewId, string? reason = null)
    {
        var (view, _) = views.Close(viewId, reason ?? "window_closed");
        return view;
    }

    public ViewSummary GetView(string viewId) =>
        views.Get(viewId) ?? throw new HostError("NO_VIEW", 404);

    public bool IsViewLive(string viewId) =>
        views.Get(viewId) is { Phase: "pending" or "active" };

    public ViewsSnapshot Views() => views.Snapshot();

    public ValueTask DisposeAsync()
    {
        Task? existing = null;
        TaskCompletionSource? gateTcs = null;
        lock (lifecycleGate)
        {
            if (centerPhase == CenterPhase.Disposed) return ValueTask.CompletedTask;
            if (centerPhase == CenterPhase.Disposing) existing = disposeTask!;
            else
            {
                centerPhase = CenterPhase.Disposing;
                unavailable = true;
                gateTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                disposeTask = gateTcs.Task;
            }
        }
        if (existing != null) return new ValueTask(existing);
        return new ValueTask(RunDisposeAsync(gateTcs!));
    }

    private async Task RunDisposeAsync(TaskCompletionSource gateTcs)
    {
        try { await DisposeCoreAsync().ConfigureAwait(false); }
        catch (Exception ex) { gateTcs.TrySetException(ex); throw; }
        gateTcs.TrySetResult();
    }

    private async Task DisposeCoreAsync()
    {
        CancelAllNetworkFlights();
        await DisposeAccountsAsync().ConfigureAwait(false);
        views.RevokeAll("shutdown");
        await resuming.WaitAsync();
        try
        {
            await modeGate.WaitAsync();
            try
            {
                Slot[] all;
                lock (crossApp)
                {
                    all = slots.Values.ToArray();
                    slots.Clear();
                }
                // R-38. Every worker is asked at once, so they stop side by side. Longe is gone after they are.
                foreach (var slot in all) slot.Worker.Follow(0,null);
                foreach (var slot in all)
                {
                    await slot.Gate.WaitAsync();
                    try
                    {
                        await UnmountSlotAsync(slot,SlotRuntime.Gone);
                        await slot.Worker.DisposeAsync();
                    }
                    finally
                    {
                        slot.Gate.Release();
                        slot.Gate.Dispose();
                    }
                }
            }
            finally
            {
                modeGate.Release();
                modeGate.Dispose();
            }
        }
        finally
        {
            resuming.Release();
            resuming.Dispose();
            CryptographicOperations.ZeroMemory(previewSecret);
            lock (lifecycleGate) centerPhase = CenterPhase.Disposed;
        }
    }
}
