using Longe.LocalStorage;
using Longe.PluginArtifacts;

namespace Longe.Core;

/// <summary>R-22, R-23. The persisted switch. <c>Closing</c> lists the applications an interrupted
/// close has not disabled yet; while it is not empty the mode still counts as on.</summary>
public sealed record DeveloperModeRecord(bool Enabled, string[] Closing)
{
    public const string File = "developer-mode.json";

    /// <summary>R-47, D-101. A profile that never chose starts with the mode on. An unreadable record is closed: a
    /// damaged file never relaxes anything. Reading writes nothing.</summary>
    public static DeveloperModeRecord Read(string home)
    {
        try
        {
            if (!DevelopmentProfile.Stored(home,File)) return new(DeveloperMode.Boot(DeveloperModeStored.Missing),[]);
            var value = DevelopmentProfile.Load<DeveloperModeRecord>(home,File,64 * 1024);
            if (value.Closing is not { } closing || (!value.Enabled && closing.Length > 0) ||
                !closing.All(key => key is { Length: 64 } && key.All(char.IsAsciiHexDigitLower)))
                return new(DeveloperMode.Boot(DeveloperModeStored.Unreadable),[]);
            return closing.Length > 0 ? new(true,closing) :
                new(DeveloperMode.Boot(value.Enabled ? DeveloperModeStored.On : DeveloperModeStored.Off),[]);
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or
            UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { return new(DeveloperMode.Boot(DeveloperModeStored.Unreadable),[]); }
    }

    /// <summary>Explicit 3-state phase: Off (false, []), On (true, []), Closing (true, non-empty).
    /// Derived, so never stored: the reader refuses unknown fields and an earlier Host must still read this file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DeveloperModePhase Phase => Closing.Length > 0 ? DeveloperModePhase.Closing :
        Enabled ? DeveloperModePhase.On : DeveloperModePhase.Off;

    /// <summary>R-22. While a close is unfinished the mode still counts as on.</summary>
    public bool On => Phase != DeveloperModePhase.Off;
}

public enum DeveloperModePhase { Off, On, Closing }

/// <summary>R-6, R-16..R-21. One itemized reason in a cross-application refusal: the other
/// application's name when installed, its publisher fingerprint, package ID, the range involved and why.
/// <c>OtherPublisher</c> marks an application from another publisher than the one acted on (D-63 fifth point).</summary>
public sealed record DependencyIssue(string? Key, string? Name, string Publisher, string PackageId,
    string? Versions, string Reason, bool OtherPublisher);

/// <summary>R-16, R-20. One dependency and how it stands now. <c>OtherPublisher</c> marks a
/// dependency on another publisher's application (D-63 fifth point).</summary>
public sealed record DependencyStatus(string? Key, string? Name, string Publisher, string PackageId,
    string Versions, string Status, bool OtherPublisher);

public sealed record AppRef(string Key, string Name);
/// <summary>R-22, R-23. What the management UI shows about developer mode. <c>Relying</c> are the
/// enabled applications a close would disable. The fingerprint is public; the private key never leaves.</summary>
public sealed record DeveloperModeView(bool Enabled, bool Closing, AppRef[] Relying, string? Fingerprint);
public sealed record DeveloperSwitch(bool Enabled, bool Confirmed);
public sealed record PackRequest(string Folder);
public sealed record Packed(SignedBundle Package, Preview Preview);

// R-16..R-24. Decisions that read another application, developer mode and packing.
public sealed partial class ApplicationCenter
{
    // R-21. One critical section for every decision that reads another application, together with
    // the state change it approves. Lock order: an application's Gate, then this, then service gates.
    // Nothing waits for an application's Gate while holding it.
    private readonly Lock crossApp = new();
    private readonly SemaphoreSlim modeGate = new(1,1);
    private DeveloperModeRecord mode = new(false,[]);

    /// <summary>M4-25. Registered experimental interfaces. This Longe registers none yet; tests register their own.</summary>
    internal IReadOnlyCollection<string> Registered { get; init; } = Admission.Registered;

    // R-11, R-22, R-77. Only this Longe's facts, never another application's.
    private HostFacts Facts()
    {
        var current = Volatile.Read(ref mode);
        return new HostFacts(current.On,Registered,Admission.Registry)
        {
            LoopbackOrigins = CurrentLoopbackOrigins(),
        };
    }

    private DeveloperModeRecord ReadMode() => DeveloperModeRecord.Read(home);

    private void WriteMode(DeveloperModeRecord value)
    {
        try { DevelopmentProfile.Store(home,DeveloperModeRecord.File,value); }
        catch (Exception error) when (storage?.Report(error,"applications") == true) { throw; }
        Volatile.Write(ref mode,value);
    }

    private sealed record Entry(string Key, Slot Slot, DependencyNode Node);

    private List<Entry> Nodes() => slots.OrderBy(p => p.Key,StringComparer.Ordinal)
        .Select(p => new Entry(p.Key,p.Value,p.Value.Service.Node())).ToList();

    private static (string PackageId, string Publisher) Split(string identity)
    {
        var at = identity.LastIndexOf('@');
        return at > 0 ? (identity[..at],identity[(at + 1)..]) : (identity,"");
    }

    // R-16, R-20, R-21. How one dependency stands: present, or why not.
    private static string Status(DependencyNode? target, Requirement d, bool dev, string id) =>
        d.Target == id ? "self" :
        target == null || target.State is "fresh" or "removed" or "unknown" ? "absent" :
        target.Pending ? "pending" :
        target.State == "repair" ? "repair" :
        target.State == "disabled" ? "disabled" :
        !d.Range.Contains(target.Version) ? "version" :
        !dev && target.Dev ? "developer" : "present";

    private static DependencyStatus[] Statuses(List<Entry> nodes, string id, string fingerprint,
        IReadOnlyList<Requirement> requires, bool dev) =>
        requires.Select(d =>
        {
            var found = nodes.FirstOrDefault(n => n.Node.Id == d.Target);
            var (packageId,publisher) = Split(d.Target);
            return new DependencyStatus(found?.Key,found?.Slot.Label.Name,publisher,packageId,d.Range.ToString(),
                Status(found?.Node,d,dev,id),publisher != fingerprint);
        }).ToArray();

    // R-18. Enabled applications that depend on this one, with the range each requires.
    private static DependencyIssue[] Dependents(List<Entry> nodes, string id) =>
        Dependencies.Dependents(nodes.Select(n => n.Node).ToArray(),id).Select(node =>
        {
            var found = nodes.First(n => n.Node.Id == node.Id);
            var (packageId,publisher) = Split(node.Id);
            return new DependencyIssue(found.Key,found.Slot.Label.Name,publisher,packageId,
                node.Deps.First(d => d.Target == id).Range.ToString(),"enabled",publisher != Split(id).Publisher);
        }).ToArray();

    private static DependencyIssue[] Explain(List<Entry> nodes, string id, DependencyVerdict verdict,
        DependencyCandidate? candidate, string? name)
    {
        Entry? Find(string target) => nodes.FirstOrDefault(n => n.Node.Id == target);
        DependencyIssue Issue(string target, string? versions, string reason)
        {
            var found = Find(target);
            var (packageId,publisher) = Split(target);
            return new DependencyIssue(found?.Key,found?.Slot.Label.Name ?? (target == id ? name : null),
                publisher,packageId,versions,reason,publisher != Split(id).Publisher);
        }
        return verdict.Code switch
        {
            "DEPENDENCY_UNMET" => candidate!.Deps.Where(d => verdict.Detail.Contains(d.Target)).Select(d =>
                Issue(d.Target,d.Range.ToString(),Status(Find(d.Target)?.Node,d,candidate.Dev,id))).ToArray(),
            "DEPENDED_ON" => verdict.Detail.Select(dependent =>
            {
                var requirement = Find(dependent)!.Node.Deps.First(d => d.Target == id);
                var reason = candidate == null ? "enabled" :
                    !requirement.Range.Contains(candidate.Version) ? "range" : "developer";
                return Issue(dependent,requirement.Range.ToString(),reason);
            }).ToArray(),
            _ => verdict.Detail.Select(member => Issue(member,null,"cycle")).ToArray()
        };
    }

    private static HostError? Judge(List<Entry> nodes, string id, string action, DependencyCandidate? candidate,
        string? name)
    {
        var world = nodes.Select(n => n.Node).ToArray();
        var verdict = action is "disable" or "uninstall" ? Dependencies.JudgeDeactivation(world,id) :
            candidate == null ? DependencyVerdict.Pass : Dependencies.JudgeActivation(world,id,candidate);
        return verdict.Ok ? null : new HostError(verdict.Code,409,Explain(nodes,id,verdict,candidate,name));
    }

    // R-17..R-21, R-22. The cross-application decision for one application's action. A candidate
    // admitted while developer mode was on is checked again: the mode may have closed since (R-23).
    private HostError? Judge(string id, string action, VerifiedPackage? candidate) =>
        Judge(Nodes(),id,action,candidate,candidate?.Application?.Name);

    private HostError? Judge(List<Entry> nodes, string id, string action, VerifiedPackage? candidate, string? name)
    {
        if (candidate is { ReliesOnMode: true } && !Facts().Mode)
            return new HostError(candidate.Signer == Signer.Local ? "BAD_SIGNATURE" : "UNSUPPORTED_PERMISSION",400);
        return Judge(nodes,id,action,candidate == null ? null :
            new DependencyCandidate(candidate.Semantic,candidate.Requires,candidate.ReliesOnMode),name);
    }

    // R-6, R-18, R-19, R-21. The screen and lg why show the refusal the commit would give, before any
    // confirmation: stopping, uninstalling and enabling the copy on record, and every offer that carries
    // a package (upgrade, reinstall, same-version reinstall, restore), judged on that package.
    private HostState Crossed(HostState state, List<Entry> nodes, DependencyNode node, string name,
        IReadOnlyDictionary<string,VerifiedPackage> candidates) =>
        state with
        {
            Actions = state.Actions.Select(offer => !offer.Allowed ? offer : (offer.Action switch
            {
                "disable" or "uninstall" => Judge(nodes,node.Id,offer.Action,(DependencyCandidate?)null,name),
                "enable" => Judge(nodes,node.Id,"enable",new DependencyCandidate(node.Version,node.Deps,node.Dev),name),
                _ when candidates.TryGetValue(offer.Action,out var candidate) =>
                    Judge(nodes,node.Id,offer.Action,candidate,candidate.Application?.Name ?? name),
                _ => null
            }) is { } refused ? offer with { Allowed = false, Code = refused.Code, Detail = refused.Detail,
                TargetVersion = null, Digest = null } : offer).ToArray()
        };

    private Func<string,VerifiedPackage?,HostError?> CrossCheck(Slot slot) =>
        (action,candidate) => Judge(slot.Label.Identity,action,candidate);

    public DeveloperModeView DeveloperState()
    {
        var current = Volatile.Read(ref mode);
        var relying = Nodes().Where(n => n.Node.Dev && n.Node.Enabled).Select(n => new AppRef(n.Key,n.Slot.Label.Name));
        return new DeveloperModeView(current.On,current.Closing.Length > 0,
            relying.ToArray(),LocalKey.Fingerprint(home));
    }

    /// <summary>R-22, R-23. Only the owner's trusted management UI calls this, after its one confirmation.
    /// Turning on changes no application. Turning off disables every enabled application relying on the mode.</summary>
    public async Task<DeveloperModeView> SwitchDeveloperModeAsync(DeveloperSwitch input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input is not { Confirmed: true }) throw new HostError("BAD_INPUT",400);
        storage?.Require(StorageWork.Change);
        await modeGate.WaitAsync();
        try
        {
            if (input.Enabled)
            {
                if (!Facts().Mode) WriteMode(new(true,[]));
            }
            else await CloseDeveloperModeAsync();
            return DeveloperState();
        }
        finally { modeGate.Release(); }
    }

    // R-23. Hold each affected application's own gate, then decide and act in one cross-application
    // update: refuse while any of them has an unresolved operation, journal the list, disable each with
    // its own receipt, then turn the switch off. An interruption is finished by ResumeClosing.
    private async Task CloseDeveloperModeAsync()
    {
        if (!Facts().Mode) return;
        var held = new Dictionary<string,Slot>(StringComparer.Ordinal);
        var disabled = new List<string>();
        try
        {
            while (true)
            {
                foreach (var target in Nodes().Where(n => n.Node.Dev && n.Node.Enabled && !held.ContainsKey(n.Key)))
                {
                    await target.Slot.Gate.WaitAsync();
                    held.Add(target.Key,target.Slot);
                }
                lock (crossApp)
                {
                    var nodes = Nodes();
                    var busy = Core.DeveloperMode.Busy(nodes.Select(n => n.Node).ToArray());
                    if (busy.Count > 0)
                        throw new HostError("PENDING",409,nodes.Where(n => busy.Contains(n.Node.Id))
                            .Select(n => new AppRef(n.Key,n.Slot.Label.Name)).ToArray());
                    var targets = nodes.Where(n => n.Node.Dev && n.Node.State == "active").ToList();
                    if (targets.Any(n => !held.ContainsKey(n.Key))) continue;
                    var closed = targets.Select(n => n.Key).ToArray();
                    WriteMode(new(true,closed));
                    foreach (var target in targets)
                    {
                        target.Slot.Service.DisableForClose();
                        disabled.Add(target.Key);
                    }
                    WriteMode(new(false,[]));
                }
                return;
            }
        }
        finally
        {
            // Synchronize every slot disabled on disk even if a later target threw mid-close, while still holding slot gates.
            try
            {
                foreach (var key in disabled)
                    if (held.TryGetValue(key,out var slot)) await SynchronizeAsync(key,slot);
            }
            finally
            {
                foreach (var slot in held.Values) slot.Gate.Release();
            }
        }
    }

    // R-23. Before any re-check or request: finish an interrupted close. An application still with an
    // unresolved operation keeps the journal, and the mode stays on until it is resolved (R-5).
    // Caller holds modeGate, the gate of every listed slot and crossApp.
    private void ResumeClosingLocked()
    {
        var current = Volatile.Read(ref mode);
        if (current.Phase != DeveloperModePhase.Closing) return;
        var left = new List<string>();
        foreach (var key in current.Closing)
        {
            if (!slots.TryGetValue(key,out var slot)) continue;
            try
            {
                slot.Service.Reconcile();
                slot.Service.DisableForClose();
            }
            catch (HostError) { left.Add(key); }
        }
        WriteMode(left.Count == 0 ? new(false,[]) : new(true,left.ToArray()));
    }

    private async Task ResumeClosingAsync()
    {
        await modeGate.WaitAsync();
        var held = new Dictionary<string,Slot>(StringComparer.Ordinal);
        try
        {
            while (true)
            {
                var current = Volatile.Read(ref mode);
                if (current.Phase != DeveloperModePhase.Closing) return;
                var missing = current.Closing.Where(k => !held.ContainsKey(k) && slots.ContainsKey(k))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                if (missing.Length > 0)
                {
                    foreach (var key in missing)
                    {
                        if (slots.TryGetValue(key,out var slot))
                        {
                            await slot.Gate.WaitAsync();
                            held.Add(key,slot);
                        }
                    }
                    continue;
                }
                lock (crossApp) ResumeClosingLocked();
                return;
            }
        }
        finally
        {
            // Also when the switch could not be written: an application already disabled on disk must not keep
            // running. During startup nothing is mounted yet, and StartAsync checks each application first.
            try
            {
                foreach (var (key,slot) in held)
                    if (slot.Runtime is not SlotRuntime.Unmounted) await SynchronizeAsync(key,slot);
            }
            finally
            {
                foreach (var slot in held.Values) slot.Gate.Release();
                modeGate.Release();
            }
        }
    }

    /// <summary>R-24. Only the owner's trusted UI, only while developer mode is on. Reads the chosen
    /// folder, decides, signs with the profile's local development key and returns the install preview.
    /// Nothing is installed: installing still needs the user's confirmation.</summary>
    public async Task<Packed> PackAsync(PackRequest input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        var facts = Facts();
        if (!facts.Mode) throw new HostError("DENIED",403,new DeveloperModeRefusalDetail(false));
        if (input?.Folder is not { Length: > 1 and <= 4096 } folder || !Path.IsPathFullyQualified(folder) ||
            folder.Any(char.IsControl)) throw new HostError("BAD_INPUT",400);
        storage?.Require(StorageWork.Change);
        LocalContentSnapshot snapshot;
        try { snapshot = await PluginArtifactArchive.ReadDirectoryAsync(folder); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException) { throw new HostError("BAD_PACKAGE",400); }
        return PackSnapshot(snapshot,facts);
    }

    /// <summary>R-111. Whether local surface packaging is currently available for this profile.</summary>
    public bool CanLocalPack() => !unavailable && PrivateDirectory(directory) && Facts().Mode;

    /// <summary>R-111. Locate the installed key for a locally packaged surface app, if currently installed.</summary>
    public string? FindInstalledPackageKey(string packageId)
    {
        if (IsUnavailable || LocalKey.Fingerprint(home) is not { } fp) return null;
        var key = Key(packageId + "@" + fp);
        if (!slots.TryGetValue(key, out var slot)) return null;
        try
        {
            var state = slot.Service.State().State;
            return state is "removed" or "fresh" ? null : key;
        }
        catch (Exception error) when (BadFile(error) || error is HostError) { return null; }
    }

    /// <summary>R-111. Mechanically pack an in-memory local bundle snapshot using the profile's local key
    /// and return the signed bundle and install preview without installing anything.</summary>
    public Packed PackLocalSnapshot(LocalContentSnapshot snapshot)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        var facts = Facts();
        if (!facts.Mode) throw new HostError("DENIED",403,new DeveloperModeRefusalDetail(false));
        storage?.Require(StorageWork.Change);
        return PackSnapshot(snapshot,facts);
    }

    private Packed PackSnapshot(LocalContentSnapshot snapshot, HostFacts facts)
    {
        SignedBundle package;
        try { package = LocalKey.Pack(home,snapshot,facts,owner:true); }
        catch (Exception error) when (storage?.Report(error,"applications") == true) { throw; }
        return new Packed(package,Inspect(package));
    }
}
