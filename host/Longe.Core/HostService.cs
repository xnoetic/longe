using System.Text.Json;

namespace Longe.Core;

/// <summary>
/// S-1..S-4. A process-wide lease owns the profile. The gate serializes local commits and
/// snapshot reads, never waiting on application code while held. All reads are side-effect free.
/// </summary>
public sealed partial class HostService(string home, PackageSource source, IStartupProbe probe,
    StorageHealth? storage = null)
{
    private readonly object gate = new();
    private static readonly string[] Actions = ["install","upgrade","enable","reinstall","restore","disable","uninstall"];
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
    private VerifiedPackage? Installed(Registry r)
    {
        if (r.State is not ("active" or "disabled")) return null;
        var active = source.Verify(r.Active);
        var last = r.Receipts.LastOrDefault(x => x.Phase == "applied" &&
            x.Action is "bootstrap" or "install" or "upgrade" or "restore" or "enable" or "reinstall");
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
                r.Action is "bootstrap" or "install" or "upgrade" or "enable" or "reinstall" or "restore")
            .Take(2).ToArray();
        var expected = accepted.FirstOrDefault()?.Action == "upgrade" ?
            accepted.ElementAtOrDefault(1) : accepted.FirstOrDefault();
        return expected != null && expected.TargetVersion == candidate.Version &&
            expected.Digest == candidate.Digest ? candidate : null;
    }

    private sealed record Plan(Offer Offer, VerifiedPackage? Candidate);

    // R-6. The screen, lg why and actual commands all use this decision.
    private Plan Prepare(Registry r, string action, VerifiedPackage? installed, VerifiedPackage? selected)
    {
        Plan Block(string code) => new(new Offer(action,false,code,null,null),null);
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
        if (candidate == null || candidate.Owner != source.Identity)
            return Block("BAD_PACKAGE");
        if (action == "upgrade" && (installed == null || !candidate.NewerThan(installed)))
            return Block("VERSION_CONFLICT");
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

    public HostState State(VerifiedPackage? selected = null) => Describe(out _,selected);

    // S-3, R-6. Resolve both installation and declarations from one registry read.
    // A recovery copy is a candidate, never the installed package's declaration.
    internal HostState Describe(out ApplicationManifest? manifest, VerifiedPackage? selected = null)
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
            var offers = Actions.Select(action => invalid ?
                new Offer(action,false,"READ_ONLY",null,null) : Admitted(Prepare(r!,action,pkg,selected).Offer)).ToArray();
            var diagnostic = invalid ? "READ_ONLY" : r!.Pending != null ? "PENDING" :
                r.State == "repair" ? (r.Receipts.LastOrDefault(x => x.Phase != "voided") is { Phase:"failed" } failed ?
                    failed.Code : "BAD_PACKAGE") : null;
            var view = invalid ? "diagnostics" : r!.Pending != null ? "management" : Lifecycle.Startup(r.State);
            return new HostState(invalid ? "diagnostics" : r!.State,view,pkg?.Version,r?.Generation,r?.Revision,
                source.Publisher,source.Fingerprint,pkg?.Digest,data,offers,diagnostic,
                r?.Receipts.Length ?? 0,r?.Receipts.LastOrDefault(),Outstanding(r,draft));
        }
    }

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
