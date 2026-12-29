using System.Text.Json;

namespace Longe.Core;

/// <summary>
/// S-1..S-4. A process-wide lease owns the profile. The gate serializes local commits and
/// snapshot reads, never waiting on application code while held. All reads are side-effect free.
/// </summary>
public sealed partial class HostService(string home, PackageSource source, IStartupProbe probe,
    StorageHealth? storage = null, Func<VerifiedPackage,Task<bool>>? background = null)
{
    private readonly object gate = new();
    private static readonly string[] Actions = ["install","upgrade","replace","enable","reinstall","restore","disable","uninstall"];
    private const int RegistryLimit = 16 * 1024 * 1024;

    // R-26. The first layer that sees a full disk reports it. The caller still gets its own failure.
    private void Store<T>(string file, T value)
    {
        try { DevelopmentProfile.Store(home,file,value); }
        catch (Exception error) when (storage?.Report(error,"applications") == true) { throw; }
    }

    private T? Read<T>(string file, int limit) where T : class
    {
        try { return DevelopmentProfile.Load<T>(home,file,limit); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private Registry? Snapshot()
    {
        var value = Read<Registry>(DevelopmentProfile.Registry,RegistryLimit);
        return value is not null && value.Valid(source.Identity) ? value : null;
    }

    private Draft? Content()
    {
        var value = Read<Draft>(DevelopmentProfile.Draft,256 * 1024);
        return value != null && value.ReadableBy(source.Identity) ? value : null;
    }

    private Registry Required() => Snapshot() ?? throw new HostError("READ_ONLY");
    private Draft ReadDraft() => Content() ?? throw new HostError("READ_ONLY");

    // S-2. Also bind the installed copy to the last accepted activation. A different, validly
    // signed package cannot be swapped in simply by replacing its bytes on disk.
    private VerifiedPackage? Installed(Registry r) => Recorded(r,source.Verify);

    private static VerifiedPackage? Recorded(Registry r, Func<SignedBundle?, VerifiedPackage?> verify)
    {
        if (r.State is not ("active" or "disabled")) return null;
        var active = verify(r.Active);
        var last = r.Receipts.LastOrDefault(x => x.Phase == "applied" &&
            x.Action is "bootstrap" or "install" or "upgrade" or "replace" or "restore" or "enable" or "reinstall");
        return active != null && last != null && last.Digest == active.Digest &&
            last.TargetVersion == active.Version ? active : null;
    }

    // A recovery copy must correspond to the specific last accepted release (or, immediately
    // after an upgrade, the previous good release). Signing an unrelated build is insufficient.
    private VerifiedPackage? Recovery(Registry record)
    {
        var candidate = source.Verify(record.Recovery);
        if (candidate == null) return null;
        var accepted = record.Receipts.Reverse().TakeWhile(r => r is not { Action:"uninstall",Phase:"applied" })
            .Where(r => r.Phase == "applied" &&
                r.Action is "bootstrap" or "install" or "upgrade" or "replace" or "enable" or "reinstall" or "restore")
            .Take(2).ToArray();
        var expected = accepted.FirstOrDefault()?.Action is "upgrade" or "replace" ?
            accepted.ElementAtOrDefault(1) : accepted.FirstOrDefault();
        return expected != null && expected.TargetVersion == candidate.Version &&
            expected.Digest == candidate.Digest ? candidate : null;
    }

    private sealed record Plan(Offer Offer, VerifiedPackage? Candidate);

    // R-15, D-74 second point. The data version of the content the last uninstall left: recorded then, or,
    // for an uninstall without that record, known when the candidate is the very package in use before it.
    private static int? Retained(Registry r, VerifiedPackage candidate)
    {
        var at = Array.FindLastIndex(r.Receipts,x => x is { Action:"uninstall",Phase:"applied" });
        if (at < 0) return null;
        if (r.Receipts[at].Data is { } data) return data;
        var used = r.Receipts.Take(at).LastOrDefault(x => x.Phase == "applied" && x.Digest != null &&
            x.Action is "bootstrap" or "install" or "upgrade" or "replace" or "enable" or "reinstall" or "restore");
        return used?.Digest == candidate.Digest ? candidate.Contract.Data : null;
    }

    // R-6. The screen, lg why and actual commands all use this decision.
    private Plan Prepare(Registry r, string action, VerifiedPackage? installed, VerifiedPackage? selected)
    {
        Plan Block(string code, object? detail = null) => new(new Offer(action,false,code,null,null,detail),null);
        if (r.Pending != null) return Block("PENDING");
        if (Lifecycle.Transition(r.State,action,"user",true) is null) return Block("INVALID_COMMAND");
        if (action is "disable" or "uninstall")
            return new Plan(new Offer(action,true,"OK",null,null),null);
        var candidate = action switch
        {
            "enable" => installed,
            "restore" => selected ?? Recovery(r) ?? source.LocalCopy?.Invoke(action),
            _ => selected ?? source.LocalCopy?.Invoke(action)
        };
        // R-13, R-22. Enabling answers why the copy on record no longer passes admission.
        if (candidate == null && action == "enable")
            return Block(source.Diagnose(r.Active) ?? "BAD_PACKAGE");
        if (candidate == null || candidate.Owner != source.Identity)
            return Block("BAD_PACKAGE");
        // R-22 (versionGate). Newer is an upgrade. The same version with other content is a reinstall
        // of the same version, only while developer mode is on. Anything else conflicts.
        if (action is "upgrade" or "replace" && (installed == null || DeveloperMode.VersionGate(source.Facts().Mode,
                installed.Semantic,candidate.Semantic,candidate.Digest == installed.Digest) != action))
            return Block("VERSION_CONFLICT");
        // R-15. Upgrade, same-version reinstall and restore keep the data version of the content.
        if (action is "upgrade" or "replace" or "restore" &&
            (installed?.Contract.Data ?? VerifiedPackage.DataVersion(r.Active ?? r.Recovery,source.Facts().Contracts)) is { } data &&
            data != candidate.Contract.Data)
            return Block("DATA_VERSION_CHANGED",new DataVersionChangedDetail(data,candidate.Contract.Data));
        // R-15, D-74 second point. Reinstalling after an uninstall keeps the data version of what it left.
        // Unknown counts as different when content was saved; with nothing saved there is nothing to keep.
        if (action == "reinstall" && Retained(r,candidate) is var retained &&
            (retained is { } kept ? kept != candidate.Contract.Data : Content() is not { Revision: 0 }))
            return Block("DATA_VERSION_CHANGED",new DataVersionChangedDetail(retained,candidate.Contract.Data));
        return new Plan(new Offer(action,true,"OK",candidate.Version,candidate.Digest),candidate);
    }

    // A query must never imply an application is still starting if its preconditions have
    // diverged. Project the unresolved operation without changing the persisted evidence.
    private static Receipt? Outstanding(Registry? snapshot, Draft? draft)
    {
        if (snapshot?.Pending is not { } intent) return null;
        return snapshot.CanReconcile(intent) && draft != null && Hash(draft) == intent.DraftHash ?
            intent.Operation : intent.Operation with { Phase="reconciling" };
    }

    // R-6, R-27. Every page reads the same refusal that the command itself would get.
    private Offer Admitted(Offer offer) => !offer.Allowed || storage?.Snapshot.AdmissionPaused != true ? offer :
        offer with { Allowed=false, Code="STORAGE_PAUSED" };

    public HostState State(VerifiedPackage? selected = null) => Describe(out _,out _,selected);

    internal HostState Describe(out ApplicationManifest? manifest) => Describe(out manifest,out _);

    // S-3, R-6. Resolve both installation and declarations from one registry read.
    // A recovery copy is a candidate, never the installed package's declaration. `candidates` are the
    // packages the allowed offers would use, so the cross-application check judges the same ones (R-21).
    internal HostState Describe(out ApplicationManifest? manifest,
        out IReadOnlyDictionary<string,VerifiedPackage> candidates, VerifiedPackage? selected = null)
    {
        lock (gate)
        {
            var r = Snapshot();
            var draft = Content();
            var data = new DataSummary(draft != null,draft?.Revision > 0);
            var pkg = r == null ? null : Installed(r);
            manifest = pkg?.Application;
            var invalid = r == null || draft == null ||
                (r.State == "active" && pkg == null && r.Pending == null);
            var plans = Actions.Select(action => invalid ?
                new Plan(new Offer(action,false,"READ_ONLY",null,null),null) : Prepare(r!,action,pkg,selected)).ToArray();
            var offers = plans.Select(plan => Admitted(plan.Offer)).ToArray();
            candidates = plans.Where(plan => Admitted(plan.Offer).Allowed && plan.Candidate != null)
                .ToDictionary(plan => plan.Offer.Action,plan => plan.Candidate!);
            var diagnostic = invalid ? "READ_ONLY" : r!.Pending != null ? "PENDING" :
                r.State == "repair" ? r.Receipts.LastOrDefault(x => x.Phase != "voided") switch
                {
                    { Phase:"failed" } failed => failed.Code,
                    { Action:"damage", Reason:{ } reason } => reason,
                    _ => "BAD_PACKAGE"
                } : null;
            var view = invalid ? "diagnostics" : r!.Pending != null ? "management" : Lifecycle.Startup(r.State);
            return new HostState(invalid ? "diagnostics" : r!.State,view,pkg?.Version,r?.Generation,r?.Revision,
                source.Publisher,source.Fingerprint,pkg?.Digest,data,offers,diagnostic,
                r?.Receipts.Length ?? 0,r?.Receipts.LastOrDefault(),Outstanding(r,draft));
        }
    }

    // R-16..R-21. This application as the cross-application check sees it. An unresolved operation
    // counts as enabled with the union of the in-use and candidate packages' dependencies (R-18).
    internal DependencyNode Node()
    {
        lock (gate)
        {
            var r = Snapshot();
            if (r == null) return new DependencyNode(source.Identity,"unknown",false,default,[],false);
            var installed = Installed(r);
            var deps = (installed?.Requires ?? []).ToList();
            var dev = installed?.ReliesOnMode ?? false;
            if (r.Pending is { } pending)
            {
                deps.AddRange(Requirements(pending.Requires).Where(d => !deps.Contains(d)));
                dev |= pending.Dev;
            }
            return new DependencyNode(source.Identity,r.State,r.Pending != null,installed?.Semantic ?? default,deps,dev);
        }
    }

    // R-31, R-33. This application's own record as wiring sees it. Whether a page is there is not recorded.
    internal WiringNode WiringNode(bool serving = false)
    {
        lock (gate)
        {
            return Snapshot()?.Node(source.Fingerprint,serving) ?? Core.WiringNode.Blank(source.Identity) with { State="unknown" };
        }
    }

    // R-29, D-92 sixth point. What the owner reads before agreeing. Null when there is no package to read it from.
    internal string[]? Changes(string name)
    {
        lock (gate)
            return Snapshot() is { } r && Installed(r)?.Application?.Provides?.FirstOrDefault(p => p.Interface == name) is { } offer ?
                offer.Operations.Where(o => o.Effect == "write").Select(o => o.Name).ToArray() : null;
    }

    // M15 #336. Full declared structure of one provided interface from the active package (zero side effects,
    // works whether or not a page or worker is currently open).
    internal ProvidedInterface? Provided(string name)
    {
        lock (gate)
            return Snapshot() is { } r ? Installed(r)?.Application?.Provides?.FirstOrDefault(p => p.Interface == name) : null;
    }

    // R-2, R-37. The programs this record refers to: the package in use and the recovery copy.
    internal string[] Programs()
    {
        lock (gate)
        {
            var r = Required();
            return new[] { r.Active,r.Recovery }.Select(VerifiedPackage.ProgramDigest).OfType<string>().ToArray();
        }
    }

    // R-34. The takeovers this application's installs committed, for a consent file that missed one.
    internal WiringConsent[] Takeovers()
    {
        lock (gate) return (Snapshot()?.Receipts ?? []).SelectMany(x => x.Takeover ?? []).ToArray();
    }

    internal static string? Requirements(IReadOnlyList<Requirement> requires) =>
        requires.Count == 0 ? null : string.Join("\n",requires.Select(q => q.Target + " " + q.Range));

    internal static IEnumerable<Requirement> Requirements(string? text) =>
        (text ?? "").Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(line =>
            line.IndexOf(' ') is var space and > 0 && VersionRange.ParseDependency(line[(space + 1)..]) is { } range ?
                new Requirement(line[..space],range) : null).OfType<Requirement>();

    public Receipt Find(string requestId)
    {
        lock (gate)
        {
            var r = Required();
            if (r.Pending != null && Outstanding(r,Content()) is { } pending &&
                pending.RequestId == requestId) return pending;
            return r.Receipts.LastOrDefault(x => x.RequestId == requestId) ?? throw new HostError("PENDING",404);
        }
    }

    private VerifiedPackage RequireActive(Registry r)
    {
        if (r.Pending != null) throw new HostError("PENDING");
        if (r.State != "active") throw new HostError("NO_APP");
        return Installed(r) ?? throw new HostError("READ_ONLY");
    }

    internal VerifiedPackage Active()
    {
        lock (gate) return RequireActive(Required());
    }

    // R-78. Declared network destinations of the currently installed active/disabled package.
    internal IReadOnlyList<NetworkDestination> ActiveNetwork()
    {
        lock (gate)
        {
            var r = Snapshot();
            return r == null ? [] : Installed(r)?.Application?.Network ?? [];
        }
    }

    // R-82. Declared normalized account slots of the currently installed active/disabled package.
    internal IReadOnlyList<NormalizedAccountSlot> ActiveAccounts()
    {
        lock (gate)
        {
            var r = Snapshot();
            var app = r == null ? null : Installed(r)?.Application;
            return app == null ? [] : AppAccountPolicy.NormalizeAll(app.Network, app.Accounts);
        }
    }

    // R-48. The verified package on record, enabled or not, with developer mode on or closed. Reading it runs nothing.
    internal VerifiedPackage OnRecord()
    {
        lock (gate)
        {
            var r = Required();
            if (r.State is not ("active" or "disabled")) throw new HostError("NO_APP");
            return Recorded(r,source.Look) ?? throw new HostError("READ_ONLY");
        }
    }

    // S-3. Export belongs to the local owner. It is independent of both the installation and
    // the currently running app. The draft's publisher + app ID still have to match.
    public Draft Export()
    {
        lock (gate) return ReadDraft();
    }

    public Draft Save(DraftEdit edit)
    {
        lock (gate)
        {
            storage?.Require(StorageWork.Change);
            var r = Required();
            if (edit.Generation != r.Generation) throw new HostError("STALE");
            RequireActive(r);
            var draft = ReadDraft();
            if (draft.Revision != edit.Revision) throw new HostError("DRAFT_CONFLICT");
            var next = draft with { Text=edit.Text, Revision=checked(draft.Revision + 1) };
            if (!next.ReadableBy(source.Identity)) throw new HostError("BAD_INPUT",400);
            Store(DevelopmentProfile.Draft,next);
            return next;
        }
    }
}
