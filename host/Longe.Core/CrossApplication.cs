using Longe.LocalStorage;
using Longe.PluginArtifacts;

namespace Longe.Core;

/// <summary>R-6, R-16..R-21. One itemized reason in a cross-application refusal: the other
/// application's name when installed, its publisher fingerprint, package ID, the range involved and why.
/// <c>OtherPublisher</c> marks an application from another publisher than the one acted on (D-63 fifth point).</summary>
public sealed record DependencyIssue(string? Key, string? Name, string Publisher, string PackageId,
    string? Versions, string Reason, bool OtherPublisher);

/// <summary>R-16, R-20. One dependency and how it stands now. <c>OtherPublisher</c> marks a
/// dependency on another publisher's application (D-63 fifth point).</summary>
public sealed record DependencyStatus(string? Key, string? Name, string Publisher, string PackageId,
    string Versions, string Status, bool OtherPublisher);

/// <summary>R-24, R-61. The UI can pack in an initialized, writable profile. Only the public fingerprint is exposed.</summary>
public sealed record PackView(bool Available, string? Fingerprint, bool UseLocalDengxiaPublisher = false);
public sealed record PackRequest(string Folder);
public sealed record Packed(SignedBundle Package, Preview Preview);

// R-16..R-24. Decisions that read another application, and local packing.
public sealed partial class ApplicationCenter
{
    // R-21. One critical section for every decision that reads another application, together with
    // the state change it approves. Lock order: an application's Gate, then this, then service gates.
    // Nothing waits for an application's Gate while holding it.
    private readonly Lock crossApp = new();

    /// <summary>M4-25. Registered experimental interfaces. This Longe registers none yet; tests register their own.</summary>
    internal IReadOnlyCollection<string> Registered { get; init; } = Admission.Registered;

    // R-11, R-22, R-77. Only this Longe's facts, never another application's.
    private HostFacts Facts() => new(Registered, Admission.Registry)
    {
        LoopbackOrigins = CurrentLoopbackOrigins()
    };

    private sealed record Entry(string Key, Slot Slot, DependencyNode Node);

    private List<Entry> Nodes() => slots.OrderBy(p => p.Key,StringComparer.Ordinal)
        .Select(p => new Entry(p.Key,p.Value,p.Value.Service.Node())).ToList();

    private static (string PackageId, string Publisher) Split(string identity)
    {
        var at = identity.LastIndexOf('@');
        return at > 0 ? (identity[..at],identity[(at + 1)..]) : (identity,"");
    }

    // R-16, R-20, R-21. How one dependency stands: present, or why not.
    private static string Status(DependencyNode? target, Requirement d, string id) =>
        d.Target == id ? "self" :
        target == null || target.State is "fresh" or "removed" or "unknown" ? "absent" :
        target.Pending ? "pending" :
        target.State == "repair" ? "repair" :
        target.State == "disabled" ? "disabled" :
        !d.Range.Contains(target.Version) ? "version" : "present";

    private static DependencyStatus[] Statuses(List<Entry> nodes, string id, string fingerprint,
        IReadOnlyList<Requirement> requires) =>
        requires.Select(d =>
        {
            var found = nodes.FirstOrDefault(n => n.Node.Id == d.Target);
            var (packageId,publisher) = Split(d.Target);
            return new DependencyStatus(found?.Key,found?.Slot.Label.Name,publisher,packageId,d.Range.ToString(),
                Status(found?.Node,d,id),publisher != fingerprint);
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
                Issue(d.Target,d.Range.ToString(),Status(Find(d.Target)?.Node,d,id))).ToArray(),
            "DEPENDED_ON" => verdict.Detail.Select(dependent =>
            {
                var requirement = Find(dependent)!.Node.Deps.First(d => d.Target == id);
                var reason = candidate == null ? "enabled" : "range";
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

    // R-17..R-21. Cross-application checks are repeated when committing.
    private HostError? Judge(string id, string action, VerifiedPackage? candidate) =>
        Judge(Nodes(),id,action,candidate,candidate?.Application?.Name);

    private HostError? Judge(List<Entry> nodes, string id, string action, VerifiedPackage? candidate, string? name)
    {
        return Judge(nodes,id,action,candidate == null ? null :
            new DependencyCandidate(candidate.Semantic,candidate.Requires),name);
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
                "enable" => Judge(nodes,node.Id,"enable",new DependencyCandidate(node.Version,node.Deps),name),
                _ when candidates.TryGetValue(offer.Action,out var candidate) =>
                    Judge(nodes,node.Id,offer.Action,candidate,candidate.Application?.Name ?? name),
                _ => null
            }) is { } refused ? offer with { Allowed = false, Code = refused.Code, Detail = refused.Detail,
                TargetVersion = null, Digest = null } : offer).ToArray()
        };

    private Func<string,VerifiedPackage?,HostError?> CrossCheck(Slot slot) =>
        (action,candidate) => Judge(slot.Label.Identity,action,candidate);

    // R-87. Both pointer resolution and navigation use this opt-in, independent of the ability to sign.
    internal bool UseLocalDengxiaPublisher { get; init; }

    public PackView PackState() => new(!IsUnavailable && PrivateDirectory(directory), LocalKey.Fingerprint(home),
        UseLocalDengxiaPublisher);

    /// <summary>R-24. The owner's trusted UI chooses the folder. Signing returns a preview only.
    /// Installing still needs the user's confirmation.</summary>
    public async Task<Packed> PackAsync(PackRequest input)
    {
        if (IsUnavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input?.Folder is not { Length: > 1 and <= 4096 } folder || !Path.IsPathFullyQualified(folder) ||
            folder.Any(char.IsControl)) throw new HostError("BAD_INPUT",400);
        storage?.Require(StorageWork.Change);
        LocalContentSnapshot snapshot;
        try { snapshot = await PluginArtifactArchive.ReadDirectoryAsync(folder); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException) { throw new HostError("BAD_PACKAGE",400); }
        return PackSnapshot(snapshot,Facts());
    }

    /// <summary>R-111. Whether local surface packaging is currently available for this profile.</summary>
    public bool CanLocalPack() => !IsUnavailable && PrivateDirectory(directory);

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
        if (IsUnavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        storage?.Require(StorageWork.Change);
        return PackSnapshot(snapshot, Facts());
    }

    private Packed PackSnapshot(LocalContentSnapshot snapshot, HostFacts facts)
    {
        SignedBundle package;
        try { package = LocalKey.Pack(home,snapshot,facts,owner:true); }
        catch (Exception error) when (storage?.Report(error,"applications") == true) { throw; }
        return new Packed(package,Inspect(package));
    }
}
