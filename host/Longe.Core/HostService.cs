using System.Text.Json;

namespace Longe.Core;

/// <summary>
/// S-1..S-4. A process-wide lease owns the profile. The gate serializes local commits and
/// snapshot reads, never waiting on application code while held. All reads are side-effect free.
/// </summary>
public sealed partial class HostService(string home, string packages, IStartupProbe probe)
{
    private readonly object gate = new();
    private static readonly string[] Actions = ["upgrade","enable","reinstall","restore","disable","uninstall"];
    private const int RegistryLimit = 16 * 1024 * 1024;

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
        return value is not null && value.Valid() ? value : null;
    }

    private Draft? Content()
    {
        var value = Read<Draft>(DevelopmentProfile.Draft,256 * 1024);
        return value is { IsReadable:true } ? value : null;
    }

    private Registry Required() => Snapshot() ?? throw new HostError("READ_ONLY");
    private Draft ReadDraft() => Content() ?? throw new HostError("READ_ONLY");

    // S-2. Also bind the installed copy to the last accepted activation. A different, validly
    // signed package cannot be swapped in simply by replacing its bytes on disk.
    private static VerifiedPackage? Installed(Registry r)
    {
        if (r.State is not ("active" or "disabled")) return null;
        var active = VerifiedPackage.Check(r.Active);
        var last = r.Receipts.LastOrDefault(x => x.Phase == "applied" &&
            x.Action is "bootstrap" or "upgrade" or "restore" or "enable" or "reinstall");
        return active != null && last != null && last.Digest == active.Digest &&
            last.TargetVersion == active.Version ? active : null;
    }

    private sealed record Plan(Offer Offer, VerifiedPackage? Candidate);

    // R-6. The screen, lg why and actual commands all use this decision.
    private Plan Prepare(Registry r, string action, VerifiedPackage? installed)
    {
        Plan Block(string code) => new(new Offer(action,false,code,null,null),null);
        if (r.Pending != null) return Block("PENDING");
        if (Lifecycle.Transition(r.State,action,"user",true) is null) return Block("INVALID_COMMAND");
        if (action is "disable" or "uninstall")
            return new Plan(new Offer(action,true,"OK",null,null),null);
        if (action == "upgrade" && installed?.Version != "1.0")
            return Block(installed is null ? "BAD_PACKAGE" : "INVALID_COMMAND");

        var candidate = action switch
        {
            "upgrade" => VerifiedPackage.Read(packages,"candidate.json","2.0"),
            "enable" => installed,
            _ => VerifiedPackage.Read(packages,"bundled.json","1.0")
        };
        return candidate is null ? Block("BAD_PACKAGE") :
            new Plan(new Offer(action,true,"OK",candidate.Version,candidate.Digest),candidate);
    }

    // A query must never imply an application is still starting if its preconditions have
    // diverged. Project the unresolved operation without changing the persisted evidence.
    private static Receipt? Outstanding(Registry? snapshot, Draft? draft)
    {
        if (snapshot?.Pending is not { } intent) return null;
        return snapshot.CanReconcile(intent) && draft != null && Hash(draft) == intent.DraftHash ?
            intent.Operation : intent.Operation with { Phase="reconciling" };
    }

    public HostState State()
    {
        lock (gate)
        {
            var r = Snapshot();
            var draft = Content();
            var data = new DataSummary(draft != null,draft?.Revision > 0);
            var pkg = r == null ? null : Installed(r);
            var invalid = r == null || draft == null ||
                (r.State == "active" && pkg == null && r.Pending == null);
            var offers = Actions.Select(action => invalid ?
                new Offer(action,false,"READ_ONLY",null,null) : Prepare(r!,action,pkg).Offer).ToArray();
            var diagnostic = invalid ? "READ_ONLY" : r!.Pending != null ? "PENDING" :
                r.State == "repair" ? (r.Receipts.LastOrDefault() is { Phase:"failed" } failed ?
                    failed.Code : "BAD_PACKAGE") : null;
            var view = invalid ? "diagnostics" : r!.Pending != null ? "management" : Lifecycle.Startup(r.State);
            return new HostState(invalid ? "diagnostics" : r!.State,view,pkg?.Version,r?.Generation,r?.Revision,
                VerifiedPackage.Publisher,VerifiedPackage.Fingerprint,pkg?.Digest,data,offers,diagnostic,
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

    private static VerifiedPackage RequireActive(Registry r)
    {
        if (r.Pending != null) throw new HostError("PENDING");
        if (r.State != "active") throw new HostError("NO_APP");
        return Installed(r) ?? throw new HostError("READ_ONLY");
    }

    public WorkbenchView Open()
    {
        lock (gate)
        {
            var r = Required();
            var package = RequireActive(r);
            return new WorkbenchView(package.Bundle.Html,package.Version,r.Generation,ReadDraft());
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
            var r = Required();
            if (edit.Generation != r.Generation) throw new HostError("STALE");
            RequireActive(r);
            var draft = ReadDraft();
            if (draft.Revision != edit.Revision) throw new HostError("DRAFT_CONFLICT");
            var next = draft with { Text=edit.Text, Revision=checked(draft.Revision + 1) };
            if (!next.IsReadable) throw new HostError("BAD_INPUT",400);
            DevelopmentProfile.Store(home,DevelopmentProfile.Draft,next);
            return next;
        }
    }

    public bool Seed()
    {
        lock (gate)
        {
            var r = Required();
            RequireActive(r);
            if (ReadDraft() != Draft.Empty()) return false;
            Save(new DraftEdit("第一章",0,r.Generation));
            return true;
        }
    }
}
