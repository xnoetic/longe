using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>R-6, D-92 first point. One application in a wiring as the owner sees it: always the real one, with
/// its publisher's key fingerprint. <c>Changes</c>: which operations of the interface it opens change data (R-29),
/// for a candidate whose package is there. Never sent to an application.</summary>
public sealed record WiringParty(string? Key, string Name, string Publisher, string PackageId, long Revision, string[]? Changes = null);

/// <summary>R-6, R-31. One interface an application wants, who it is wired to and what a call would get now.
/// <c>Own</c>: it uses the part it carries itself. <c>Idle</c>: the application that took that part over and is
/// disabled or in repair. <c>Ended</c>: why the last accepted call was dropped, in this run only.
/// <c>Carries</c>: it can go back to a part of its own. <c>Default</c>: given by the bundled plan (T-48).</summary>
public sealed record WiringRow(WiringParty User, string Interface, bool Many, string[] Scope, WiringParty? Provider, bool Own,
    string Code, WiringReason[] Reasons, WiringParty[] Candidates, WiringReason? Ended, WiringParty? Idle = null,
    bool Carries = false, bool Default = false);

/// <summary><c>Readable</c> is false when the consent file cannot be read: nothing is wired and nothing is overwritten.</summary>
public sealed record WiringView(bool Readable, WiringRow[] Rows);

/// <summary>R-34. One line of the takeover list in the install preview. <c>From</c> is the provider in place;
/// <c>Own</c> marks the part the application carries itself.</summary>
public sealed record TakeoverLine(string User, string Interface, WiringParty By, WiringParty From, bool Own);

/// <summary>R-33. An application that loses an interface when this package is installed, and why.</summary>
public sealed record LosingLine(WiringParty User, string Interface, WiringReason[] Reasons);

/// <summary>R-30. The owner's confirmation or withdrawal of one wiring, for the records shown to them.</summary>
public sealed record WiringChange(string User, string Provider, string Interface, long UserRevision, long ProviderRevision);

/// <summary>R-36 (#333). A call as its provider's page receives it. <c>CallerIdentity</c> is filled by Longe Host
/// from the verified calling application and cannot be modified or spoofed by the caller.</summary>
public sealed record WiringRequest(long Id, string Interface, string Operation, JsonElement Input, string CallerIdentity = "");

/// <summary>R-36, T-45. For a user of several providers: an opaque handle, never who is behind it.</summary>
public sealed record WiringConnection(string Connection, bool Usable);

/// <summary>M6 #136, R-4, D-105, M15 #332, #336, D-130. Wired provider snapshot for <c>longe.resource.read@1</c> on the Host side.</summary>
public sealed record ResourceProviderInfo(string AppKey, string AppIdentity, string AppName, string Publisher,
    long AppGeneration, string ProviderDigest, string InterfaceId, string StatusCode, bool Usable, bool ProviderUp,
    bool HasWorker = false, bool IsBundled = false, bool SupportsSearch = false, bool SupportsRange = false,
    bool DefaultReadEnabled = false);

/// <summary>M5 #135, R-90..R-93, D-71. Current ownership snapshot for one of the three workbench modules.</summary>
public sealed record WorkbenchModuleStatus(string Interface, string Kind, string Label, bool Replaceable, bool Own,
    WiringParty? Provider, WiringParty? Idle, string Status, string Code, long? ConsentSerial, long ModuleEpoch,
    long? ProviderGeneration = null, string? HostAppKey = null, long? HostGeneration = null);

public sealed record WorkbenchModulesView(bool Available, long ModuleEpoch, WorkbenchModuleStatus[] Modules);

/// <summary>R-31, R-36. One open page of one generation. Ends with the page, its window or its generation.</summary>
public sealed class WiringPage
{
    internal WiringPage(string key, AppLease lease, Action<WiringRequest> deliver) => (Key,Lease,Deliver) = (key,lease,deliver);
    internal string Key { get; }
    internal AppLease Lease { get; }
    internal Action<WiringRequest> Deliver { get; }
    internal long Generation => Lease.Info.Generation;
    // Both guarded by the cross-application lock; IsClosed is readable without it by transport cleanup.
    private volatile bool closed;
    internal bool Ready { get; set; }
    internal bool Closed { get => closed; set => closed = value; }
    public bool IsClosed => closed;
    internal CancellationTokenRegistration Ending { get; set; }
}

// R-29..R-36. One writer for every consent, and the calls that run on them. Everything here is decided under
// `crossApp`, which is never held while waiting for an application or a page.
public sealed partial class ApplicationCenter
{
    private const int MaxPages = 256, MaxFlights = 256, MaxBody = 64 * 1024, MaxWriteWireBody = 256 * 1024;

    // R-36. How long a provider's page may take. An answer after that is not delivered.
    internal TimeSpan WiringLimit { get; init; } = TimeSpan.FromSeconds(30);

    // Either a page or a worker answers. `Call` is null within one application; `Interface` is empty when its
    // page asks its own worker (R-39).
    private sealed record Flight(long Id, string User, WiringPage? Caller, WiringPage? Callee, AppWorker? Worker,
        WiringCall? Call, string Interface, InterfaceOperation Operation, Func<bool>? StillAllowed = null)
    {
        internal TaskCompletionSource<JsonElement> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record TakeoverRow(WiringNode User, string Interface, long? Serial, int Settled);

    // Guarded by crossApp. Null: the consent file cannot be read, so nothing is wired and nothing is written.
    private WiringLedger? wiring;
    private readonly List<WiringPage> pages = [];
    private readonly Dictionary<long,Flight> flights = [];
    private readonly Dictionary<(string User,string Interface),WiringReason> ended = [];
    private readonly Dictionary<string,(string? ProviderKey,bool Own)> lastModuleOwners = new(StringComparer.Ordinal);
    private long flightSequence;
    private long moduleEpoch;
    private bool moduleOwnersSeeded;

    /// <summary>M5 #135, R-92. Notified whenever the effective answering provider of a replaceable workbench module changes.</summary>
    public Action<string,string?,bool,string>? OnWorkbenchModuleChanged { get; set; }

    private string WiringPath => Path.Combine(home,WiringLedger.File);

    // R-34. Before any request. An install that took over is committed by its receipt; a consent file written
    // before the interruption is completed from there. The file always exists before such an install begins,
    // so a missing file beside such a receipt was removed and is not a fresh start.
    private void LoadWiring()
    {
        lock (crossApp)
        {
            var taken = slots.Values.SelectMany(s => s.Service.Takeovers()).OrderBy(c => c.Serial).ToArray();
            WiringLedger? value = null;
            try
            {
                if (File.Exists(WiringPath) || new FileInfo(WiringPath).LinkTarget != null)
                {
                    value = DevelopmentProfile.Load<WiringLedger>(home,WiringLedger.File,4 * 1024 * 1024);
                    if (!value.Valid) value = null;
                }
                else if (taken.Length == 0) value = WiringLedger.Empty;
            }
            catch (Exception error) when (BadFile(error)) { }
            wiring = value == null ? null : Adopted(value,taken.Where(c => c.Serial >= value.Next));
        }
    }

    private static WiringLedger Adopted(WiringLedger value, IEnumerable<WiringConsent> taken) =>
        taken.Aggregate(value,(l,c) => Wiring.Grant(l,c,many:false));

    // R-30. Durable first, then in effect. Calls accepted on a consent that is gone end here.
    private void StoreWiring(WiringLedger value)
    {
        try { DevelopmentProfile.Store(home,WiringLedger.File,value); }
        catch (Exception error) when (storage?.Report(error,"applications") == true) { throw; }
        wiring = value;
        SweepFlights();
    }

    private string? HomeIdentity()
    {
        if (extensions?.Included.FirstOrDefault(p => p.Home) is { } bundled)
        {
            var match = slots.Values.FirstOrDefault(s =>
                s.Label.Identity.EndsWith("@" + VerifiedPackage.Hash(bundled.PublicKey),StringComparison.Ordinal) &&
                s.Label.Identity.StartsWith("ai.longe.workbench@",StringComparison.Ordinal));
            if (match != null) return match.Label.Identity;
        }
        return slots.Values.FirstOrDefault(s => s.Label.Identity.StartsWith("ai.longe.workbench@",StringComparison.Ordinal))?.Label.Identity;
    }

    // M5 #135, R-90..R-93. Computes effective owner changes for workbench modules and notifies AgentDesk outside crossApp lock.
    private void ObserveWorkbenchModules(string reason, bool notify = true)
    {
        List<(string Interface,string? ProviderKey,bool Own)> changed = [];
        lock (crossApp)
        {
            var homeId = HomeIdentity();
            if (homeId == null || wiring == null) return;
            var world = WiringWorld();
            foreach (var iface in WorkbenchModuleRules.AllInterfaces)
            {
                if (!WorkbenchModuleRules.IsReplaceable(iface)) continue;
                var answering = Wiring.Answering(world,wiring,homeId,iface);
                var own = answering == null || answering == homeId;
                var key = own ? null : Key(answering!);
                var current = (key,own);
                if (!moduleOwnersSeeded)
                {
                    lastModuleOwners[iface] = current;
                }
                else if (!lastModuleOwners.TryGetValue(iface,out var prev) || prev != current)
                {
                    lastModuleOwners[iface] = current;
                    moduleEpoch++;
                    changed.Add((iface,key,own));
                }
            }
            moduleOwnersSeeded = true;
            views.RevokeModuleViews(ModuleViewStillAlive,reason);
        }
        if (!notify || changed.Count == 0) return;
        foreach (var item in changed)
            OnWorkbenchModuleChanged?.Invoke(item.Interface,item.ProviderKey,item.Own,reason);
    }

    // M5 #135, R-93. Triple liveness predicate for embedded workbench module views.
    private bool ModuleViewStillAlive(ViewSummary view)
    {
        if (view.ObjectKind != "module" || view.ConsentSerial is not { } serial ||
            string.IsNullOrEmpty(view.HostAppKey) || view.HostGeneration is not { } hostGen)
            return false;
        lock (crossApp)
        {
            if (wiring == null) return false;
            var consent = wiring.Consents.FirstOrDefault(c => c.Serial == serial);
            if (consent == null) return false;
            if (Key(consent.Provider) != view.AppKey || Key(consent.User) != view.HostAppKey) return false;
            var expectedIface = view.ObjectId == "models" ? WorkbenchModuleRules.ModelsInterface :
                view.ObjectId == "usage" ? WorkbenchModuleRules.UsageInterface : null;
            if (expectedIface == null || consent.Interface != expectedIface) return false;
            var user = Side(consent.User,provider:false);
            var provider = Side(consent.Provider,provider:true);
            var providerActive = provider.State == "active" && !provider.Pending;
            var hostActive = user.State == "active" && !user.Pending;
            var usable = Wiring.Live(user,provider,consent) && !Wiring.Widened(user,provider,consent) &&
                providerActive && hostActive;
            return WorkbenchModuleRules.IsModuleViewAlive(
                providerActive,provider.Generation == view.Generation,
                hostActive,user.Generation == hostGen,usable);
        }
    }

    /// <summary>M5 #135, R-90..R-93, D-71. Read-only status of the three workbench modules for trusted UI and lg why.</summary>
    public WorkbenchModulesView WorkbenchModules()
    {
        if (unavailable) throw new HostError("READ_ONLY");
        lock (crossApp)
        {
            var homeId = HomeIdentity();
            if (homeId == null || !slots.ContainsKey(Key(homeId)) || wiring == null)
                return new WorkbenchModulesView(false,moduleEpoch,[]);
            var homeNode = Side(homeId,provider:false);
            var homeKey = Key(homeId);
            var list = new List<WorkbenchModuleStatus>(3);
            foreach (var iface in WorkbenchModuleRules.AllInterfaces)
            {
                var replaceable = WorkbenchModuleRules.IsReplaceable(iface);
                var kind = WorkbenchModuleRules.KindOf(iface);
                var label = WorkbenchModuleRules.LabelOf(iface);
                if (!replaceable)
                {
                    list.Add(new WorkbenchModuleStatus(iface,kind,label,false,true,
                        Party(homeId,homeNode.Revision),null,"builtin","OK",null,moduleEpoch,
                        homeNode.Generation,homeKey,homeNode.Generation));
                    continue;
                }
                var consent = wiring.Consents.FirstOrDefault(c => c.User == homeId && c.Interface == iface &&
                    Wiring.Live(homeNode,Side(c.Provider,provider:true),c));
                if (consent == null)
                {
                    list.Add(new WorkbenchModuleStatus(iface,kind,label,true,true,
                        Party(homeId,homeNode.Revision),null,"builtin","OK",null,moduleEpoch,
                        homeNode.Generation,homeKey,homeNode.Generation));
                    continue;
                }
                var provider = Side(consent.Provider,provider:true);
                if (Wiring.OwnMeanwhile(homeNode,provider,iface))
                {
                    list.Add(new WorkbenchModuleStatus(iface,kind,label,true,true,
                        Party(homeId,homeNode.Revision),Party(consent.Provider,provider.Revision),
                        "fallback","OK",consent.Serial,moduleEpoch,
                        homeNode.Generation,homeKey,homeNode.Generation));
                    continue;
                }
                var status = Wiring.Status(homeNode,provider,consent);
                var code = Refusal(status,provider);
                var labelStatus = status == WiringStatus.Reconfirm ? "reconfirm" :
                    status == WiringStatus.Void ? "builtin" :
                    provider.Up ? "replaced" : "stopped";
                list.Add(new WorkbenchModuleStatus(iface,kind,label,true,false,
                    Party(consent.Provider,provider.Revision),null,labelStatus,code,consent.Serial,moduleEpoch,
                    provider.Generation,homeKey,homeNode.Generation));
            }
            return new WorkbenchModulesView(true,moduleEpoch,list.ToArray());
        }
    }

    // R-35. Each bundled default once. Never blocks starting or installing: the next start tries again.
    private void GiveDefaults()
    {
        if (wiring == null || extensions?.DefaultWirings is not { Count: > 0 } plan || storage?.Snapshot.AdmissionPaused == true) return;
        var world = WiringWorld();
        var value = wiring;
        foreach (var link in plan)
        {
            // R-45. To its owner, a bundled application with a new development key is the same one. What stood under
            // the key before carries on. What had ended there, withdrawn or by an uninstall, is not given again.
            var before = value.Settled.Contains(link) ? null : value.Settled.LastOrDefault(l =>
                l.Interface == link.Interface && Earlier(l.User,link.User) && Earlier(l.Provider,link.Provider));
            if (before == null) value = Wiring.Boot(world,value,[link]);
            else if (value.Consents.FirstOrDefault(c => c.Link == before) is { } stood &&
                Wiring.Live(Then(stood.User),Then(stood.Provider),stood))
                value = Wiring.Confirm(world,value,link,stood.Given) ?? value;
        }
        if (ReferenceEquals(value,wiring)) return;
        try { StoreWiring(value); }
        catch (Exception error) when (BadFile(error)) { }

        bool Earlier(string id, string now) => id == now || SamePackage(id,now) && extensions.Retired(id);
        WiringNode Then(string id) => retired.Values.FirstOrDefault(r => r.Label.Identity == id).Node ?? Side(id,provider:false);
    }

    private List<WiringNode> WiringWorld() => slots.OrderBy(p => p.Key,StringComparer.Ordinal)
        .Select(p => p.Value.Service.WiringNode()).ToList();

    private WiringPage? ReadyPage(string key, long generation) =>
        pages.LastOrDefault(p => p.Key == key && p.Generation == generation && p.Ready);

    // R-31, R-39. A provider is running when its worker or a page of its current generation answers calls; a user
    // when a page is open.
    private WiringNode Side(string identity, bool provider)
    {
        var key = Key(identity);
        if (!slots.TryGetValue(key,out var slot)) return WiringNode.Blank(identity);
        var node = slot.Service.WiringNode();
        if (!provider) return node with { Serving = pages.Any(p => p.Key == key && p.Generation == node.Generation) };
        var worker = slot.Worker.Current(node.Generation);
        return node with { Serving = Answers(worker,ReadyPage(key,node.Generation) != null), Held = worker is { Held:true } };
    }

    private WiringParty Party(string identity, long revision = 0)
    {
        var key = Key(identity);
        var (packageId,publisher) = Split(identity);
        return slots.TryGetValue(key,out var slot) ? new(key,slot.Label.Name,publisher,packageId,revision) :
            new(null,packageId,publisher,packageId,revision);
    }

    /// <summary>R-6, R-31. What the management page and lg why read. Decided the same way as a call.</summary>
    public WiringView WiringState()
    {
        if (unavailable) throw new HostError("READ_ONLY");
        lock (crossApp)
        {
            if (unavailable) throw new HostError("READ_ONLY");
            if (wiring == null) return new WiringView(false,[]);
            var rows = new List<WiringRow>();
            var world = WiringWorld();
            foreach (var node in world)
            foreach (var use in node.Claims?.Uses ?? [])
            {
                var user = Side(node.Id,provider:false);
                var candidates = world.Where(n => n.Id != node.Id && n.Offer(use.Interface) != null)
                    .Select(n => Party(n.Id,n.Revision) with
                    {
                        Changes = slots.TryGetValue(Key(n.Id),out var slot) ? slot.Service.Changes(use.Interface) : null
                    }).ToArray();
                ended.TryGetValue((node.Id,use.Interface),out var last);
                WiringRow Row(WiringParty? provider, bool own, string code, WiringReason[] reasons) =>
                    new(Party(node.Id,node.Revision),use.Interface,use.Many,use.Scope,provider,own,code,reasons,candidates,last,
                        Carries:!use.Many && node.Offer(use.Interface) != null);
                var consents = wiring.Consents.Where(c => c.User == node.Id && c.Interface == use.Interface).ToArray();
                if (node.Offer(use.Interface) != null && !consents.Any(c => Wiring.Live(user,Side(c.Provider,provider:true),c)))
                    rows.Add(Row(Party(node.Id,node.Revision),true,"OK",[]));
                else if (consents.Length == 0)
                    rows.Add(Row(null,false,"WIRING_MISSING",[new("user","unconfirmed",[])]));
                else rows.AddRange(consents.Select(c =>
                {
                    var provider = Side(c.Provider,provider:true);
                    var reasons = Wiring.Explain(user,provider,c);
                    // R-34. It uses its own meanwhile. The owner still sees who took it over and why that one is out.
                    if (Wiring.Live(user,provider,c) && Wiring.OwnMeanwhile(user,provider,use.Interface))
                    {
                        var outReason = new WiringReason("provider",provider.State,[]);
                        var ownReasons = new[] { outReason }.Concat(reasons.Where(r => r.Side == "provider" && r.Reason != provider.State)).ToArray();
                        return Row(Party(node.Id,node.Revision),true,"OK",ownReasons) with { Idle=Party(c.Provider,provider.Revision),Default=c.Given };
                    }
                    return Row(Party(c.Provider,provider.Revision),false,Refusal(Wiring.Status(user,provider,c),provider),reasons) with { Default=c.Given };
                }));
            }
            return new WiringView(true,rows.ToArray());
        }
    }

    // R-31. The code a call would get. Only the user's own page being closed is not the provider's doing.
    private static string Refusal(WiringStatus status, WiringNode provider) => status switch
    {
        WiringStatus.Usable => "OK",
        WiringStatus.Reconfirm => "WIRING_RECONFIRM",
        WiringStatus.Void => "WIRING_MISSING",
        _ => provider.Up ? "NO_APP" : "PROVIDER_STOPPED"
    };

    /// <summary>R-30. Only the owner's trusted UI calls this. No application, Agent or executor can reach it.</summary>
    public WiringView ConfirmWiring(WiringChange input)
    {
        RequireWiring(input);
        if (WorkbenchModuleRules.IsTerminalInterface(input.Interface))
            throw new HostError("TERMINAL_TAKEOVER_FORBIDDEN",409,new WiringReason[] { new("provider","terminal_locked",[input.Interface]) });
        lock (crossApp)
        {
            var ledger = wiring ?? throw new HostError("READ_ONLY");
            var user = slots.TryGetValue(input.User,out var u) ? u.Service.WiringNode() : null;
            var provider = slots.TryGetValue(input.Provider,out var p) ? p.Service.WiringNode() : null;
            var missing = new[] { user?.Use(input.Interface) == null ? "user" : null, provider?.Offer(input.Interface) == null ? "provider" : null }
                .OfType<string>().Select(side => new WiringReason(side,"undeclared",[input.Interface])).ToArray();
            if (missing.Length > 0 || user!.Id == provider!.Id) throw new HostError("INTERFACE_NOT_DECLARED",409,missing);
            // The user agreed to what the page showed. A record that moved on may declare something else.
            if (user.Revision != input.UserRevision || provider.Revision != input.ProviderRevision) throw new HostError("STALE");
            storage?.Require(StorageWork.Change);
            StoreWiring(Wiring.Confirm([user,provider],ledger,new(user.Id,provider.Id,input.Interface))!);
        }
        ObserveWorkbenchModules("replaced");
        return WiringState();
    }

    /// <summary>R-30, R-35. Takes effect at once, and a default wiring does not come back.</summary>
    public WiringView RevokeWiring(WiringChange input)
    {
        RequireWiring(input);
        lock (crossApp)
        {
            var ledger = wiring ?? throw new HostError("READ_ONLY");
            // Also for a side that was uninstalled since: its identity is still in the consent.
            var link = ledger.Consents.Select(c => c.Link).FirstOrDefault(l => Key(l.User) == input.User &&
                Key(l.Provider) == input.Provider && l.Interface == input.Interface) ?? throw new HostError("WIRING_MISSING",404);
            var revoked = Wiring.Revoke(ledger,link);
            // R-27, R-30. Withdrawal is never held back by STORAGE_PAUSED and takes effect in memory at once.
            wiring = revoked;
            SweepFlights();
            StoreWiring(revoked);
        }
        ObserveWorkbenchModules("revoked");
        return WiringState();
    }

    private void RequireWiring(WiringChange input)
    {
        if (unavailable || !PrivateDirectory(directory)) throw new HostError("READ_ONLY");
        if (input == null || !IsKey(input.User) || !IsKey(input.Provider) || !Interfaces.Named(input.Interface))
            throw new HostError("BAD_INPUT",400);
    }

    private static (string Interface,string Digest)[] Offers(VerifiedPackage package) =>
        (package.Application?.Provides ?? []).Select(p => (p.Interface,Interfaces.Digest(p))).ToArray();

    // R-34. The list the preview shows and the commit computes again.
    private WiringMark[] Taken(IReadOnlyList<WiringNode> world, string id, string action, VerifiedPackage? candidate) =>
        wiring == null || candidate?.Application is not { Supersedes: { Length: > 0 } supersedes } ? [] :
            Wiring.Taken(world,wiring,id,Offers(candidate),supersedes,action);

    private TakeoverLine[] TakeoverLines(IReadOnlyList<WiringNode> world, WiringMark[] marks) =>
        marks.Select(m =>
        {
            var now = Wiring.Current(world,wiring!,m.User,m.Interface)!.Value.Provider;
            return new TakeoverLine(m.User,m.Interface,Party(m.User),Party(now),now == m.User);
        }).ToArray();

    private (TakeoverLine[] Takeover,LosingLine[] Losing) WiringPreview(VerifiedPackage candidate, string action, long revision)
    {
        lock (crossApp)
        {
            var world = WiringWorld();
            var taken = TakeoverLines(world,Taken(world,candidate.Owner,action,candidate));
            // R-33. Withdrawing or changing an interface does not stop the upgrade. It says who loses it.
            var before = Side(candidate.Owner,provider:true);
            var after = before with { Claims=Wiring.Carry(before.Claims,candidate.Application,revision + 1) };
            var losing = (wiring?.Consents ?? []).Where(c => c.Provider == candidate.Owner)
                .Select(c => (Consent:c,User:Side(c.User,provider:false)))
                .Where(x => Wiring.Live(x.User,before,x.Consent) && !Wiring.Live(x.User,after,x.Consent))
                .Select(x => new LosingLine(Party(x.Consent.User),x.Consent.Interface,Wiring.Explain(x.User,after,x.Consent))).ToArray();
            return (taken,losing);
        }
    }

    // R-34. The user confirms the install for the list they saw. Any difference goes back to the preview.
    private HostError? TakeoverChanged(string id, string action, VerifiedPackage? candidate, WiringMark[]? seen,
        out WiringMark[] marks, out List<WiringNode> world)
    {
        world = WiringWorld();
        marks = Taken(world,id,action,candidate);
        return marks.ToHashSet().SetEquals(seen ?? []) ? null : new HostError("TAKEOVER_CHANGED",409,TakeoverLines(world,marks));
    }

    private HostError? TakeoverChanged(string id, string action, VerifiedPackage? candidate, WiringMark[]? seen, out WiringMark[] marks) =>
        TakeoverChanged(id,action,candidate,seen,out marks,out _);

    // R-21, R-34. Decided with the intent of the install, under the same lock. The rows remember what each user
    // declared and which decision count it had, so whatever the owner decides during the trial still comes after this.
    private HostError? AcceptTakeover(string id, string action, VerifiedPackage? candidate, WiringMark[]? seen, out TakeoverRow[] rows)
    {
        rows = [];
        if (TakeoverChanged(id,action,candidate,seen,out var marks,out var world) is { } refused) return refused;
        if (marks.Length == 0) return null;
        rows = marks.Select(m => new TakeoverRow(world.First(n => n.Id == m.User),m.Interface,
            Latest(m.User,m.Interface),SettledCount(m.User,m.Interface))).ToArray();
        return null;
    }

    private long? Latest(string user, string name) =>
        wiring?.Consents.LastOrDefault(c => c.User == user && c.Interface == name)?.Serial;

    private int SettledCount(string user, string name) =>
        wiring?.Settled.Count(s => s.User == user && s.Interface == name) ?? 0;

    // R-34, R-35. The end of a trial and what it takes over are one step for everyone else. The receipt is the
    // commit; the consent file follows it and can be completed from it.
    private HostService.Commit Committing(Func<TakeoverRow[]> rows) => finish =>
    {
        lock (crossApp)
        {
            WiringConsent[] taken = [];
            var receipt = finish(node =>
            {
                if (wiring == null) return taken = [];
                var next = wiring.Next;
                var list = new List<WiringConsent>();
                foreach (var r in rows())
                {
                    if (Latest(r.User.Id,r.Interface) != r.Serial || SettledCount(r.User.Id,r.Interface) != r.Settled) continue;
                    if (Side(r.User.Id,provider:false).Use(r.Interface) is not { Many: false }) continue;
                    if (Wiring.Mint(r.User,node,r.Interface,next) is { } consent)
                    {
                        list.Add(consent);
                        next++;
                    }
                }
                // R-34. Ensure wiring.json exists before committing a receipt with takeovers, never on failed trials.
                if (list.Count > 0 && !File.Exists(WiringPath)) StoreWiring(wiring);
                return taken = list.ToArray();
            });
            if (receipt.Phase != "applied") return receipt;
            if (taken.Length > 0)
            {
                var value = Adopted(wiring!,taken);
                try { StoreWiring(value); }
                catch (Exception error) when (BadFile(error))
                {
                    wiring = value;
                    SweepFlights();
                }
            }
            GiveDefaults();
            return receipt;
        }
    };

    /// <summary>R-31. A page of the current generation opened. The credential is the one it was opened with.</summary>
    public WiringPage AttendWiring(string key, long generation, string token, Action<WiringRequest> deliver)
    {
        if (IsUnavailable) throw new HostError("READ_ONLY");
        var slot = Resolve(key);
        var lease = CurrentLease(key,slot,slot.Service.State());
        if (lease == null || token is not { Length:64 } || lease.Info.Generation != generation ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(lease.Token),Encoding.ASCII.GetBytes(token)))
            throw new HostError("DENIED",403);
        var page = new WiringPage(key,lease,deliver);
        lock (crossApp)
        {
            if (pages.Count >= MaxPages) throw new HostError("UNAVAILABLE",429);
            pages.Add(page);
        }
        // Runs at once when the generation has already ended.
        page.Ending = lease.Stopping.Register(() => LeaveWiring(page));
        return page;
    }

    /// <summary>R-31. This page answers calls from now on.</summary>
    public void ReadyWiring(WiringPage page)
    {
        // R-39. An application with a worker is answered by it, also while its page is open.
        lock (crossApp) page.Ready = !page.Closed && page.Lease is { Provides.Count: > 0,Worker: null };
    }

    /// <summary>R-36. The page is gone. What it was asked, and what it asked for, ends undelivered.</summary>
    public void LeaveWiring(WiringPage page)
    {
        lock (crossApp)
        {
            if (page.Closed) return;
            (page.Closed,page.Ready) = (true,false);
            pages.Remove(page);
            foreach (var flight in flights.Values.Where(f => f.Caller == page || f.Callee == page).ToArray())
                End(flight,Why(flight) ?? new(flight.Callee == page ? "provider" : "user","closed",[]));
        }
        // Never waits for a callback that is itself waiting for the lock.
        page.Ending.Unregister();
    }

    /// <summary>T-45. The wirings of one interface, for a user that takes several providers.</summary>
    public WiringConnection[] WiringConnections(WiringPage page, string name)
    {
        lock (crossApp)
        {
            var user = Caller(page);
            if (user.Use(name) == null) throw new HostError("INTERFACE_NOT_DECLARED");
            return (wiring?.Consents ?? []).Where(c => c.User == user.Id && c.Interface == name)
                .Select(c => (Consent:c,Status:Wiring.Status(user,Side(c.Provider,provider:true),c)))
                .Where(x => x.Status != WiringStatus.Void)
                .Select(x => new WiringConnection(Connection(x.Consent),x.Status == WiringStatus.Usable)).ToArray();
        }
    }

    private string Connection(WiringConsent consent) => Convert.ToHexStringLower(HMACSHA256.HashData(previewSecret,
        JsonSerializer.SerializeToUtf8Bytes(new ConnectionTag("wiring",consent.User,consent.Interface,consent.Serial),CoreJsonContext.Strict.ConnectionTag)))[..32];

    private WiringNode Caller(WiringPage page)
    {
        if (IsUnavailable) throw new HostError("READ_ONLY");
        if (page.Closed || page.Lease.Stopping.IsCancellationRequested || !slots.TryGetValue(page.Key,out var slot))
            throw new HostError("DENIED",403);
        var node = slot.Service.WiringNode(serving:true);
        return node.Up && node.Generation == page.Generation ? node : throw new HostError("DENIED",403);
    }

    /// <summary>R-36. Accepted under the lock, awaited without any. The answer is checked again before it is
    /// handed over. A refusal carries only its code: never who the other application is.</summary>
    public async Task<JsonElement> CallWiringAsync(WiringPage page, string name, string operation, JsonElement input, string? connection = null)
    {
        // R-51, R-52 (#225). Observe the outcome only after LandAsync has completed its
        // authorization checks. The worker and page providers keep the same dispatch path.
        var trail = rearview?.Begin(RearviewWaypoint.AppWire);
        rearview?.TouchCollapsed(trail, RearviewFamily.App);
        var receipt = RearviewSlotEvent.ObserveUnknown;
        try
        {
            string caller;
            lock (crossApp) caller = Caller(page).Id;
            input = await GradeGitHubOfferAsync(caller,name,operation,input);
            Flight flight;
            lock (crossApp) flight = Accept(page,name,operation,input,connection);
            var result = await LandAsync(flight);
            receipt = RearviewSlotEvent.ObserveOk;
            return result;
        }
        catch (HostError err)
        {
            if (err.Code != "WIRING_ENDED" && err.HttpStatus != 504) receipt = RearviewSlotEvent.ObserveFail;
            throw;
        }
        finally
        {
            rearview?.Mark(trail, RearviewWaypoint.AppWire, receipt);
            rearview?.MarkCollapsed(trail, RearviewFamily.App, receipt);
            rearview?.Finish(trail);
        }
    }

    // The last checks, then it is on its way. The caller holds the cross-application lock.
    private Flight Fly(WiringPage? page, string user, WiringPage? callee, AppWorker? worker, WiringCall? call, string name,
        InterfaceOperation operation, JsonElement input, bool callerTrustedProxy = false)
    {
        if (name == Admission.NoteCaptureInterface && operation.Name == "capture")
        {
            if (input.ValueKind != JsonValueKind.Object) throw new HostError("BAD_INPUT",400);
            if (Encoding.UTF8.GetByteCount(input.GetRawText()) > MaxBody)
                throw new HostError("CAPTURE_TOO_LARGE",400);
        }
        if (!Shaped(input,operation.Input) || worker != null && !Written(input)) throw new HostError("BAD_INPUT",400);
        // R-27. A worker writes its files itself, so a change is refused before it hears of it. A page saves
        // through Longe and is refused there.
        // Calendar R-7 lets its own page still dismiss a waiting reminder: that only takes something away.
        if (worker != null && operation.Effect == "write" && !(name.Length == 0 && DismissesCalendarReminder(user,operation.Name,input)))
            storage?.Require(StorageWork.Change);
        if (flights.Values.Count(f => f.Caller == page) >= MaxFlights) throw new HostError("UNAVAILABLE",429);
        var callerIdentity = call?.Consent.User ?? user;
        var flight = new Flight(++flightSequence,user,page,callee,worker,call,name,operation);
        flights.Add(flight.Id,flight);
        if (worker != null)
        {
            // A dropped page still leaves a write in flight. Do not trust a previous read until
            // the supervisor itself reports completion, even if the flight was already removed.
            if (operation.Effect == "write" && extensions?.DefaultWirings.Any(link =>
                link.Interface == LibraryInterface && link.Provider == (call?.Consent.Provider ?? user)) == true)
            {
                libraryWrites.Add(flight.Id);
                libraryBarrier++;
            }
            worker.Call(name.Length == 0 ? null : name,operation.Name,input.Clone(),WiringLimit,
                (end,output) => AnswerWorker(flight,end,output),
                callerIdentity:name.Length == 0 ? null : callerIdentity,
                callerTrustedProxy:name.Length != 0 && callerTrustedProxy);
        }
        else callee!.Deliver(new WiringRequest(flight.Id,name,operation.Name,input.Clone(),callerIdentity));
        return flight;
    }

    private bool DismissesCalendarReminder(string user, string operation, JsonElement input) =>
        operation == "resolveInboxReminder" && input.TryGetProperty("action",out var action) &&
        action.ValueKind == JsonValueKind.String && action.ValueEquals("dismiss") && user == BundledCalendarIdentity();

    private async Task<JsonElement> LandAsync(Flight flight)
    {
        try { return await flight.Done.Task.WaitAsync(WiringLimit); }
        catch (TimeoutException)
        {
            lock (crossApp) flights.Remove(flight.Id);
            // The provider may have acted. Only its answer is missing.
            throw new HostError("PROVIDER_FAILED",504);
        }
    }

    private Flight Accept(WiringPage page, string name, string operation, JsonElement input, string? connection)
    {
        // M6 #136, R-4, M15 #338, D-121. Sandboxed app pages may never invoke resource/calendar Host-mediated interfaces directly;
        // every call must enter via the trusted Host bridge after scope & confirmation verification.
        if (name is Admission.ResourceReadInterface or Admission.ResourceWriteInterface or Admission.CalendarReminderInterface) throw new HostError("DENIED",403);
        // Skills R-11. Local references are available only via the signed workbench host bridge.
        if (name == LibraryInterface && operation is "localList" or "localRead") throw new HostError("DENIED",403);
        var user = Caller(page);
        if (page.Lease.Consumes.FirstOrDefault(c => c.Interface == name) is not { } use || !use.Scope.Contains(operation))
            throw new HostError("INTERFACE_NOT_DECLARED");
        // M15 #333, Shiye R-11. Sandboxed app pages invoking longe.note.capture@1 may only write under their own
        // verified callerIdentity prefix (or omit sourceKey for uncategorized). Proxying another provider's sourceKey
        // is restricted exclusively to the Host-trusted bundled workbench capture path backed by authoritative turn provenance.
        if (name == Admission.NoteCaptureInterface && operation == "capture")
        {
            if (input.ValueKind != JsonValueKind.Object) throw new HostError("BAD_INPUT",400);
            if (Encoding.UTF8.GetByteCount(input.GetRawText()) > MaxBody)
                throw new HostError("CAPTURE_TOO_LARGE",400);
            if (input.TryGetProperty("sourceKey", out var skEl) && skEl.ValueKind != JsonValueKind.Null)
            {
                if (skEl.ValueKind != JsonValueKind.String) throw new HostError("BAD_INPUT",400);
                var rawSk = skEl.GetString() ?? "";
                if (rawSk.Length > 0)
                {
                    if (!Wiring.TryParseSourceKey(rawSk, out var providerId, out _))
                        throw new HostError("BAD_INPUT",400);
                    if (!string.Equals(providerId, user.Id, StringComparison.Ordinal))
                        throw new HostError("DENIED",403);
                }
            }
        }
        var ledger = wiring ?? throw new HostError("UNAVAILABLE",503);
        var consents = ledger.Consents.Where(c => c.User == user.Id && c.Interface == name)
            .Select(c => (Consent:c,Provider:Side(c.Provider,provider:true))).Where(x => Wiring.Live(user,x.Provider,x.Consent)).ToArray();
        if (connection != null) consents = consents.Where(x => Connection(x.Consent) == connection).ToArray();
        // R-34. The application that took over this part is out: its user answers itself.
        else if (consents is [var only] && Wiring.OwnMeanwhile(user,only.Provider,name)) consents = [];
        WiringPage? callee = null;
        WiringCall? call = null;
        (AppWorker Worker,AppLease Lease)? worker;
        if (consents.Length == 0)
        {
            // T-43. Its own interface needs no wiring.
            if (connection != null || page.Lease.Provides.All(p => p.Interface != name)) throw new HostError("WIRING_MISSING");
            if ((worker = Worker(page.Key,page.Generation)) is not { } own)
                callee = page.Ready ? page : ReadyPage(page.Key,page.Generation) ?? throw new HostError("PROVIDER_STOPPED");
            else if (!Answers(own.Worker.Current(page.Generation),false)) throw new HostError("PROVIDER_STOPPED");
        }
        else
        {
            // Several providers are wired and the application did not say which.
            if (consents.Length > 1) throw new HostError("BAD_INPUT",400);
            var (consent,provider) = consents[0];
            var dispatch = Wiring.Dispatch(user,provider,ledger,consent,user.Id);
            call = (dispatch == null ? null : Wiring.Begin(user,provider,ledger,consent)) ??
                throw new HostError(Refusal(Wiring.Status(user,provider,consent),provider));
            if ((worker = Worker(Key(provider.Id),provider.Generation)) == null)
                callee = ReadyPage(Key(provider.Id),provider.Generation) ?? throw new HostError("PROVIDER_STOPPED");
        }
        var structure = (worker?.Lease ?? callee!.Lease).Provides.First(p => p.Interface == name).Operations
            .FirstOrDefault(o => o.Name == operation) ?? throw new HostError("INTERFACE_NOT_DECLARED");
        return Fly(page,user.Id,callee,worker?.Worker,call,name,structure,input);
    }

    // R-29. Only the fields the structure names, within the byte cap.
    private static bool Shaped(JsonElement value, string[] fields, int maxBytes = MaxBody)
    {
        try
        {
            return value.ValueKind == JsonValueKind.Object && Encoding.UTF8.GetByteCount(value.GetRawText()) <= maxBytes &&
                value.EnumerateObject().All(p => fields.Contains(p.Name));
        }
        // A name with half of a character in it is none of them.
        catch (InvalidOperationException) { return false; }
    }

    // R-39. A page gets the text as it was sent. For a worker it is written again as UTF-8, and half of a
    // character, which a page gets by cutting a text, cannot be.
    private static bool Written(JsonElement value)
    {
        try { return JsonSerializer.SerializeToUtf8Bytes(value,CoreJsonContext.Strict.JsonElement).Length > 0; }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return false; }
    }

    /// <summary>M15 #332, Shiye T-11 / R-8. Deterministic provider priority independent of startup or consent order:
    /// bundled <c>ai.longe.biji</c> first, then other bundled providers, then external <c>ai.longe.biji</c> / legacy <c>ai.longe.shiye</c>,
    /// then other external providers, tie-broken by ordinal <c>AppIdentity</c>.</summary>
    public static int CompareResourceProviders(ResourceProviderInfo a, ResourceProviderInfo b)
    {
        static int Rank(ResourceProviderInfo p)
        {
            var pkg = p.AppIdentity.Split('@')[0];
            if (p.IsBundled && pkg == "ai.longe.biji") return 0;
            if (p.IsBundled) return 1;
            if (pkg is "ai.longe.biji" or "ai.longe.shiye") return 2;
            return 3;
        }
        var cmp = Rank(a).CompareTo(Rank(b));
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.AppIdentity, b.AppIdentity);
    }

    // S-97. Bind the reverse offer consent independently of the read consent.
    // A closed reader may be reopened, a disabled or re-wired one invalidates the card.
    public long? AskConsent(string workbenchKey, string readerIdentity)
    {
        lock (crossApp)
        {
            if (wiring == null || !slots.TryGetValue(workbenchKey, out var slot)) return null;
            var provider = slot.Service.WiringNode(serving:true);
            var reader = Side(readerIdentity, provider:false) with { Serving = true };
            return wiring.Consents.FirstOrDefault(c => c.Interface == "ai.longe.workbench.ask@1" &&
                c.User == reader.Id && c.Provider == provider.Id && Wiring.Status(reader,provider,c) == WiringStatus.Usable)?.Serial;
        }
    }

    /// <summary>M6 #136, R-4, D-105, M15 #332. Providers wired to <paramref name="userKey"/> for <c>longe.resource.read@1</c>,
    /// sorted deterministically (bundled Shiye first, never dependent on startup or wiring order).</summary>
    public ResourceProviderInfo[] ResourceProviders(string userKey) =>
        ResourceProvidersFor(userKey, Admission.ResourceReadInterface);

    /// <summary>M15 #338. Providers wired to <paramref name="userKey"/> for <c>longe.resource.write@1</c>,
    /// sorted deterministically.</summary>
    public ResourceProviderInfo[] ResourceWriteProviders(string userKey) =>
        ResourceProvidersFor(userKey, Admission.ResourceWriteInterface);

    private ResourceProviderInfo[] ResourceProvidersFor(string userKey, string interfaceId)
    {
        if (IsUnavailable || !IsKey(userKey)) return [];
        lock (crossApp)
        {
            if (wiring == null || !slots.TryGetValue(userKey,out var userSlot)) return [];
            var user = userSlot.Service.WiringNode(serving:true);
            var list = new List<ResourceProviderInfo>();
            foreach (var c in wiring.Consents.Where(x => x.User == user.Id && x.Interface == interfaceId))
            {
                var provider = Side(c.Provider,provider:true);
                if (!Wiring.Live(user,provider,c)) continue;
                var status = Wiring.Status(user,provider,c);
                var party = Party(c.Provider,provider.Revision);
                var providerKey = Key(c.Provider);
                var hasWorker = slots.TryGetValue(providerKey,out var providerSlot) &&
                    providerSlot.Worker.Current(provider.Generation) != null;
                var isBundled = Included(c.Provider) != null;
                // R-98. A user can independently restore a wiring on the application page.
                // It never undoes an explicit Agent read denial, including manual grants.
                var mode = interfaceId == Admission.ResourceReadInterface
                    ? ReadModeFor(isBundled ? PackageOf(c.Provider) : c.Provider, isBundled) : "on";
                var provided = interfaceId == Admission.ResourceReadInterface && slots.TryGetValue(providerKey, out var capSlot)
                    ? capSlot.Service.Provided(interfaceId)
                    : null;
                var supportsSearch = provided?.Operations.Any(o => o.Name == "search" && o.Effect == "read") == true;
                var supportsRange = provided?.Operations.FirstOrDefault(o => o.Name == "readItem" && o.Effect == "read") is { } readItemOp &&
                    readItemOp.Input.Contains("start", StringComparer.Ordinal) &&
                    readItemOp.Input.Contains("end", StringComparer.Ordinal);
                list.Add(new ResourceProviderInfo(
                    providerKey,
                    c.Provider,
                    party.Name,
                    party.Publisher,
                    provider.Generation,
                    // A reconfirmation can have the very same interface digest. Do not revive
                    // receipts tied to the previous consent, even within one application generation.
                    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                        c.Digest + ":" + c.Serial.ToString(System.Globalization.CultureInfo.InvariantCulture)))),
                    c.Interface,
                    mode == "off" ? "WIRING_MISSING" : Refusal(status,provider),
                    mode != "off" && status == WiringStatus.Usable,
                    provider.Up,
                    hasWorker,
                    isBundled,
                    supportsSearch,
                    supportsRange,
                    mode == "default" && isBundled && status == WiringStatus.Usable));
            }
            list.Sort(CompareResourceProviders);
            return list.ToArray();
        }
    }

    /// <summary>M6 #136, M15 #332, #336, R-3, R-4, R-6, Host R-39. Host-trusted read-only wiring invocation for
    /// <c>longe.resource.read@1</c> (including M15-4 optional <c>search</c> and ranged <c>readItem</c>).
    /// Dispatches to the provider's worker when it brings one (window open or closed), never auto-launches a
    /// closed pure-page provider (returns PROVIDER_STOPPED), rejects unknown fields via manifest shape checks,
    /// and drops any late answer if revocation, wiring change or generation change occurred while in flight.</summary>
    public async Task<JsonElement> CallResourceWiringAsync(string userKey, long userGeneration, string providerKey,
        string operation, JsonElement input, Func<bool>? stillAllowed = null, CancellationToken token = default)
    {
        if (operation is not ("listContainers" or "listItems" or "readContainer" or "readItem" or "search"))
            throw new HostError("INTERFACE_NOT_DECLARED",400);
        Flight flight;
        lock (crossApp)
        {
            if (IsUnavailable || !IsKey(userKey) || !IsKey(providerKey)) throw new HostError("DENIED",403);
            if (!slots.TryGetValue(userKey,out var userSlot)) throw new HostError("DENIED",403);
            var userNode = userSlot.Service.WiringNode(serving:true);
            if (userNode.State != "active" || userNode.Pending || userNode.Generation != userGeneration)
                throw new HostError("DENIED",403);
            var ledger = wiring ?? throw new HostError("UNAVAILABLE",503);
            var providerSlot = slots.TryGetValue(providerKey,out var ps) ? ps : throw new HostError("WIRING_MISSING",404);
            var provider = Side(providerSlot.Label.Identity,provider:true);
            var consent = ledger.Consents.FirstOrDefault(c =>
                c.User == userNode.Id && Key(c.Provider) == providerKey &&
                c.Interface == Admission.ResourceReadInterface && Wiring.Live(userNode,provider,c))
                ?? throw new HostError("WIRING_MISSING",404);
            if (Wiring.Widened(userNode,provider,consent)) throw new HostError("WIRING_RECONFIRM",409);
            if (token.IsCancellationRequested || stillAllowed?.Invoke() == false) throw new HostError("REVOKED",403);
            if (flights.Values.Count(f => f.Caller == null && f.User == userNode.Id) >= MaxFlights)
                throw new HostError("UNAVAILABLE",429);
            if (!provider.Up) throw new HostError("PROVIDER_STOPPED",409);
            var worker = Worker(providerKey,provider.Generation);
            WiringPage? callee = null;
            AppLease providerLease;
            if (worker is { } w)
            {
                providerLease = w.Lease;
            }
            else
            {
                callee = ReadyPage(providerKey,provider.Generation) ?? throw new HostError("PROVIDER_STOPPED",409);
                providerLease = callee.Lease;
            }
            var structure = providerLease.Provides.FirstOrDefault(p => p.Interface == Admission.ResourceReadInterface)?
                .Operations.FirstOrDefault(o => o.Name == operation)
                ?? throw new HostError("INTERFACE_NOT_DECLARED",400);
            if (structure.Effect != "read") throw new HostError("DENIED",403);
            if (!Shaped(input,structure.Input) || (worker != null && !Written(input))) throw new HostError("BAD_INPUT",400);
            if (!ValidResourceReadInput(operation,input)) throw new HostError("BAD_INPUT",400);
            var call = new WiringCall(consent,userNode.Generation,provider.Generation);
            flight = new Flight(++flightSequence,userNode.Id,null,callee,worker?.Worker,call,Admission.ResourceReadInterface,structure,stillAllowed);
            flights.Add(flight.Id,flight);
            if (worker is { } target)
                target.Worker.Call(Admission.ResourceReadInterface,operation,input.Clone(),WiringLimit,
                    (end,output) => AnswerWorker(flight,end,output),callerIdentity:userNode.Id);
            else
                callee!.Deliver(new WiringRequest(flight.Id,Admission.ResourceReadInterface,operation,input.Clone(),userNode.Id));
        }
        try
        {
            var result = await flight.Done.Task.WaitAsync(WiringLimit,token).ConfigureAwait(false);
            if (stillAllowed?.Invoke() == false) throw new HostError("REVOKED",403);
            return result;
        }
        catch (TimeoutException)
        {
            lock (crossApp) flights.Remove(flight.Id);
            throw new HostError("PROVIDER_FAILED",504);
        }
        catch (OperationCanceledException)
        {
            lock (crossApp) flights.Remove(flight.Id);
            throw new HostError("REVOKED",403);
        }
    }

    // M15 #336. Pre-dispatch validation for optional readItem code point range [start, end) and search query/cursor.
    private static bool ValidResourceReadInput(string operation, JsonElement input)
    {
        if (operation == "readItem")
        {
            int? start = null;
            int? end = null;
            if (input.TryGetProperty("start", out var sEl) && sEl.ValueKind != JsonValueKind.Null)
            {
                if (sEl.ValueKind != JsonValueKind.Number || !sEl.TryGetInt32(out var s) || s < 0) return false;
                start = s;
            }
            if (input.TryGetProperty("end", out var eEl) && eEl.ValueKind != JsonValueKind.Null)
            {
                if (eEl.ValueKind != JsonValueKind.Number || !eEl.TryGetInt32(out var e) || e < 0) return false;
                end = e;
            }
            if (end is { } eVal && eVal < (start ?? 0)) return false;
        }
        else if (operation == "search")
        {
            if (!input.TryGetProperty("query", out var qEl) || qEl.ValueKind != JsonValueKind.String) return false;
            var q = qEl.GetString()?.Trim() ?? "";
            if (q.Length == 0 || q.EnumerateRunes().Count() > 256 || q.Any(c => c < 0x20 || c == 0x7F)) return false;
            if (input.TryGetProperty("cursor", out var cEl) && cEl.ValueKind != JsonValueKind.Null)
            {
                if (cEl.ValueKind != JsonValueKind.String) return false;
                var cur = cEl.GetString() ?? "";
                if (cur.Length > 128 || cur.Any(c => c < 0x20 || c == 0x7F)) return false;
            }
        }
        return true;
    }

    /// <summary>M15 #338, Shiye R-14 / R-15, Workbench R-60. Host-trusted write-side resource wiring invocation
    /// for <c>longe.resource.write@1</c> (<c>propose</c> and <c>apply</c> only). <c>propose</c> must declare
    /// <c>effect == "read"</c> and never writes; <c>apply</c> requires <c>effect == "write"</c> and storage
    /// change admission. Wire JSON accepts up to <c>MaxWriteWireBody</c> so a full 64 KiB UTF-8 body fits after
    /// JSON escaping; providers still enforce the exact 64 KiB payload ceiling.</summary>
    public async Task<JsonElement> CallResourceWriteWiringAsync(string userKey, long userGeneration, string providerKey,
        string operation, JsonElement input, Func<bool>? stillAllowed = null, CancellationToken token = default)
    {
        if (operation is not ("propose" or "apply"))
            throw new HostError("INTERFACE_NOT_DECLARED",400);
        Flight flight;
        lock (crossApp)
        {
            if (IsUnavailable || !IsKey(userKey) || !IsKey(providerKey)) throw new HostError("DENIED",403);
            if (!slots.TryGetValue(userKey,out var userSlot)) throw new HostError("DENIED",403);
            var userNode = userSlot.Service.WiringNode(serving:true);
            if (userNode.State != "active" || userNode.Pending || userNode.Generation != userGeneration)
                throw new HostError("DENIED",403);
            var ledger = wiring ?? throw new HostError("UNAVAILABLE",503);
            var providerSlot = slots.TryGetValue(providerKey,out var ps) ? ps : throw new HostError("WIRING_MISSING",404);
            var provider = Side(providerSlot.Label.Identity,provider:true);
            var consent = ledger.Consents.FirstOrDefault(c =>
                c.User == userNode.Id && Key(c.Provider) == providerKey &&
                c.Interface == Admission.ResourceWriteInterface && Wiring.Live(userNode,provider,c))
                ?? throw new HostError("WIRING_MISSING",404);
            if (Wiring.Widened(userNode,provider,consent)) throw new HostError("WIRING_RECONFIRM",409);
            if (token.IsCancellationRequested || stillAllowed?.Invoke() == false) throw new HostError("REVOKED",403);
            if (flights.Values.Count(f => f.Caller == null && f.User == userNode.Id) >= MaxFlights)
                throw new HostError("UNAVAILABLE",429);
            if (!provider.Up) throw new HostError("PROVIDER_STOPPED",409);
            var worker = Worker(providerKey,provider.Generation);
            WiringPage? callee = null;
            AppLease providerLease;
            if (worker is { } w)
            {
                providerLease = w.Lease;
            }
            else
            {
                callee = ReadyPage(providerKey,provider.Generation) ?? throw new HostError("PROVIDER_STOPPED",409);
                providerLease = callee.Lease;
            }
            var structure = providerLease.Provides.FirstOrDefault(p => p.Interface == Admission.ResourceWriteInterface)?
                .Operations.FirstOrDefault(o => o.Name == operation)
                ?? throw new HostError("INTERFACE_NOT_DECLARED",400);
            var expectedEffect = operation == "propose" ? "read" : "write";
            if (structure.Effect != expectedEffect) throw new HostError("DENIED",403);
            if (operation == "apply") storage?.Require(StorageWork.Change);
            if (!Shaped(input,structure.Input,MaxWriteWireBody) || (worker != null && !Written(input)))
                throw new HostError("BAD_INPUT",400);
            var call = new WiringCall(consent,userNode.Generation,provider.Generation);
            flight = new Flight(++flightSequence,userNode.Id,null,callee,worker?.Worker,call,Admission.ResourceWriteInterface,structure,stillAllowed);
            flights.Add(flight.Id,flight);
            if (worker is { } target)
                target.Worker.Call(Admission.ResourceWriteInterface,operation,input.Clone(),WiringLimit,
                    (end,output) => AnswerWorker(flight,end,output),callerIdentity:userNode.Id);
            else
                callee!.Deliver(new WiringRequest(flight.Id,Admission.ResourceWriteInterface,operation,input.Clone(),userNode.Id));
        }
        try
        {
            var result = await flight.Done.Task.WaitAsync(WiringLimit,token).ConfigureAwait(false);
            if (stillAllowed?.Invoke() == false) throw new HostError("REVOKED",403);
            return result;
        }
        catch (TimeoutException)
        {
            lock (crossApp) flights.Remove(flight.Id);
            throw new HostError("PROVIDER_FAILED",504);
        }
        catch (OperationCanceledException)
        {
            lock (crossApp) flights.Remove(flight.Id);
            throw new HostError("REVOKED",403);
        }
    }

    public void AnswerWiring(WiringPage page, long id, JsonElement? output)
    {
        lock (crossApp)
        {
            if (!flights.TryGetValue(id,out var flight) || flight.Callee != page) return;
            if (flight.StillAllowed?.Invoke() == false) End(flight,new("user","revoked",[]));
            else if (Why(flight) is { } reason) End(flight,reason);
            else
            {
                flights.Remove(id);
                if (output is { } value && Shaped(value,flight.Operation.Output)) flight.Done.TrySetResult(value.Clone());
                else flight.Done.TrySetException(new HostError("PROVIDER_FAILED",502));
            }
        }
    }

    private void End(Flight flight, WiringReason reason)
    {
        flights.Remove(flight.Id);
        if (flight.Interface.Length > 0) ended[(flight.User,flight.Interface)] = reason;
        flight.Done.TrySetException(new HostError("WIRING_ENDED"));
        // The caller may be gone with its page. Its failure is expected and already recorded.
        _ = flight.Done.Task.Exception;
    }

        // R-36 (delivers). Null while the result may still be handed over.
    private WiringReason? Why(Flight flight)
    {
        if (flight.StillAllowed?.Invoke() == false) return new("user","revoked",[]);
        // Its own part answered. Dropped when the user changed generation/state or another application is in place by now.
        if (flight.Call is not { } call)
        {
            if (flight.Caller is not { Closed:false } || flight.Callee is { Closed:true }) return new("user","closed",[]);
            var ownUser = Side(flight.User,provider:false);
            if (ownUser.Generation != flight.Caller.Generation || flight.Callee is { } own && ownUser.Generation != own.Generation)
                return new("user","generation",[]);
            if (!ownUser.Up) return new("user",ownUser.Pending ? "pending" : ownUser.State == "disabled" ? "disabled" :
                ownUser.State == "repair" ? "repair" : "closed",[]);
            // R-39. Its page asked its own worker. No wiring is part of that.
            if (flight.Interface.Length == 0) return null;
            if (wiring == null) return new("user","revoked",[]);
            return Wiring.Answering(WiringWorld(),wiring,flight.User,flight.Interface) == flight.User ? null : new("user","replaced",[]);
        }
        if (wiring == null) return new("user","revoked",[]);
        // Host-originated trusted resource or signed library read (Caller == null).
        if (flight.Caller == null)
        {
            var (u,p) = (Side(call.Consent.User,provider:true),Side(call.Consent.Provider,provider:true));
            if (!wiring.Consents.Any(c => c.Serial == call.Consent.Serial)) return new("user","revoked",[]);
            if (u.State != "active" || u.Pending || u.Generation != call.UserGeneration) return new("user","generation",[]);
            if (!Wiring.Live(u,p,call.Consent)) return new("provider","withdrawn",[]);
            if (Wiring.Widened(u,p,call.Consent)) return new("provider","scope",[]);
            if (p.Generation != call.ProviderGeneration) return new("provider","generation",[]);
            return p.Up ? null : new("provider",p.Pending ? "pending" : p.State == "disabled" ? "disabled" : p.State == "repair" ? "repair" : "closed",[]);
        }
        var (user,provider) = (Side(call.Consent.User,provider:false),Side(call.Consent.Provider,provider:true));
        // R-40. Its supervisor ends the calls of a worker that failed, and says how. Here only the wiring counts.
        if (flight.Worker != null) provider = provider with { Serving = true };
        if (Wiring.Delivers(user,provider,wiring,call)) return null;
        if (!wiring.Consents.Any(c => c.Serial == call.Consent.Serial))
            return new("user",wiring.Consents.FirstOrDefault(c => c.User == user.Id && c.Interface == call.Consent.Interface) is { } other ?
                other.Provider == provider.Id ? "reconfirmed" : "replaced" : "revoked",[]);
        if (Wiring.Explain(user,provider,call.Consent) is [var first,..] &&
            (first.Reason != "closed" || user.Generation == call.UserGeneration && provider.Generation == call.ProviderGeneration))
            return first;
        return new(user.Generation != call.UserGeneration ? "user" : "provider","generation",[]);
    }

    /// <summary>R-57, R-59 (#228). Live wiring check for structured read-only reference resolution.
    /// Returns Void whenever the ledger is unreadable, consent is missing, or either generation is stale.</summary>
    public WiringStatus CheckReferenceWiring(string userKey, string providerKey, string interfaceName,
        long userGeneration, long providerGeneration)
    {
        if (unavailable) return WiringStatus.Void;
        lock (crossApp)
        {
            if (unavailable || wiring == null || !IsKey(userKey) || !IsKey(providerKey) || !Interfaces.Named(interfaceName))
                return WiringStatus.Void;
            if (!slots.TryGetValue(userKey, out var userSlot) || !slots.TryGetValue(providerKey, out var providerSlot))
                return WiringStatus.Void;
            var userId = userSlot.Service.WiringNode().Id;
            var providerId = providerSlot.Service.WiringNode().Id;
            var consent = wiring.Consents.FirstOrDefault(c =>
                c.User == userId && c.Provider == providerId && c.Interface == interfaceName);
            if (consent == null) return WiringStatus.Void;
            var user = Side(userId, provider: false);
            var provider = Side(providerId, provider: true);
            if (user.Generation != userGeneration || provider.Generation != providerGeneration)
                return WiringStatus.Void;
            return Wiring.Status(user, provider, consent);
        }
    }

    private void SweepFlights()
    {
        foreach (var flight in flights.Values.ToArray())
            if (Why(flight) is { } reason) End(flight,reason);
    }
}
