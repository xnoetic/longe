using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Agent.Core;
using Longe.LocalStorage;

namespace Longe.Agent;

internal sealed record ProviderAction(string Action,string? Route=null,JsonElement? Profile=null,string? Secret=null,
    string? Provider=null,string? Model=null,string? ReasoningEffort=null,string[]? Models=null,
    JsonElement? Group=null,string? Id=null,string[]? Order=null,bool? Enabled=null);

// D-43 / R-33. Secret-free snapshot of a configured provider route exposed to UsageService for auto/explicit linking.
internal sealed record UsageRouteEntry(string Route,string DisplayName,string Kind,string BaseUrl,
    string Fingerprint,long KeyRevision,bool HasKey,bool Keyless);

/// <summary>
/// D-30. The multi-provider directory: longe-legacy's llm-multi row (route table, templates,
/// model discovery) with DSH's agent-default-model. The owner surface edits it; tasks only resolve
/// a route and model from it. Keys stay in the device secret store, one entry per route (R-8).
/// Opening the settings never unlocks the keychain: only sending, discovery and saving do.
/// </summary>
internal sealed partial class ProviderHub : IAsyncDisposable
{
    private enum HubLifecycle { Open, Disposing, Disposed }
    private enum DiscoveryState { Running, Done, Failed }
    private sealed record DiscoveryEntry(DiscoveryState State,long Generation,string Fingerprint,string[] Models,string? Issue)
    {
        internal string StateName=>State switch
        {
            DiscoveryState.Running=>"running",
            DiscoveryState.Done=>"done",
            _=>"failed"
        };
    }

    private readonly DeskBinding app;
    private readonly string folder;
    private readonly Func<string,IDeviceSecret> vault;
    private readonly Func<string,IDeviceSecret> earlier;
    private readonly bool vaultAvailable;
    private readonly HttpClient http;
    private readonly object gate=new();
    private readonly CancellationTokenSource stop=new();
    private readonly Dictionary<string,DiscoveryEntry> discovered=new(StringComparer.Ordinal);
    private readonly Dictionary<string,long> keyRevisions=new(StringComparer.Ordinal);
    private readonly HashSet<Task> probes=[];
    private readonly HashSet<Task> inFlight=[];
    private readonly Dictionary<string,Health> health=new(StringComparer.Ordinal);
    private long sends;
    private readonly Dictionary<string,GroupMemory> memories=new(StringComparer.Ordinal);
    private readonly RefusedFieldMemory refusedFields=new();
    private readonly TimeProvider clock;
    private readonly LocalStallMonitor stallMonitor;
    private ProviderSettings settings=ProviderSettings.Empty;
    private HashSet<string> keys=new(StringComparer.Ordinal);
    // D-41. Keys saved before the settings moved here stay where the device keeps them. Route to place.
    private Dictionary<string,string> places=new(StringComparer.Ordinal);
    private string? issue,rejected;
    private long discoveryGen;
    private HubLifecycle lifecycle=HubLifecycle.Open;
    private Task? disposeTask;
    private bool IsClosed=>lifecycle!=HubLifecycle.Open;
    // Optional override for deterministic stream-timeout tests; production uses 15 minutes.
    internal TimeSpan? StreamTimeout { get; set; }

    private string SettingsFile=>Path.Combine(folder,"providers.json");
    private string KeysFile=>Path.Combine(folder,"provider-keys.json");
    private string PlacesFile=>Path.Combine(folder,"provider-key-places.json");

    internal ProviderHub(DeskBinding binding,Func<string,IDeviceSecret>? secrets=null,TimeProvider? time=null,
        Func<string,IDeviceSecret>? earlierSecrets=null,HttpMessageHandler? httpHandler=null,
        LocalStallMonitor? stallMonitor=null)
    {
        clock=time ?? TimeProvider.System;
        this.stallMonitor=stallMonitor ?? (time==null || ReferenceEquals(time,TimeProvider.System)
            ? LocalStallMonitor.Shared
            : new LocalStallMonitor(clock,autoStart:false));
        app=binding;
        folder=app.Providers==null ? Own(app.Store) : Wire.Absolute(app.Providers.Folder);
        // The publisher of the bundled workbench is not part of the shared place. Other apps keep theirs.
        var owner=app.Providers==null ? app.Identity : "bundled-workbench";
        vault=secrets ?? (route=>Device(Place(owner,folder,route)));
        earlier=earlierSecrets ?? (secrets==null ? Device : _=>throw new DeskError("KEYCHAIN"));
        vaultAvailable=secrets!=null || vault("probe").Available;
        http=new HttpClient(httpHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect=false,UseCookies=false,UseProxy=false,MaxResponseHeadersLength=64,
            ConnectTimeout=TimeSpan.FromSeconds(15),PooledConnectionLifetime=TimeSpan.FromMinutes(2),
            AutomaticDecompression=DecompressionMethods.None
        }) { Timeout=Timeout.InfiniteTimeSpan };
        Load();
    }

    private AgentGuardSettings CurrentGuards()=>(app.GuardSettings?.Invoke() ?? AgentGuardSettings.Default).Normalize();

    internal int HealthFailuresOf(string id)
    {
        lock (gate) return health.TryGetValue(id,out var h) ? h.Failures : 0;
    }

    internal static string FormatQuotaDetail(DateTimeOffset? resetAt,TimeProvider clock)
    {
        if (resetAt is { } at)
        {
            var local=TimeZoneInfo.ConvertTime(at,clock.LocalTimeZone);
            var nowLocal=clock.GetLocalNow();
            var when=local.Date==nowLocal.Date
                ? local.ToString("HH:mm",CultureInfo.InvariantCulture)
                : local.ToString("M月d日 HH:mm",CultureInfo.InvariantCulture);
            return $"额度已用尽，约 {when} 恢复。可在「用量与额度」查看详情。";
        }
        return "额度已用尽，已冷却约 10 分钟。可在「用量与额度」查看详情。";
    }

    private static string Own(string store)=>Path.Combine(Wire.Absolute(store),"connection");
    internal static string Place(string identity,string folder,string route)=>
        Wire.Digest(new ProviderPlacePayload(identity,folder,route));
    private static IDeviceSecret Device(string place)=>
        OperatingSystem.IsLinux() ? new LinuxSecretService(place) : new DeviceKeychain(place);
    private IDeviceSecret Key(string route)=>places.TryGetValue(route,out var place) ? earlier(place) : vault(route);

    /// <summary>
    /// D-41. Once, when the shared place is still empty: take the settings the bundled workbench saved last.
    /// No key is read or copied here, only where it is kept, so this never unlocks the keychain.
    /// </summary>
    private void TakeOver(ProviderStore shared)
    {
        var last=shared.Earlier.Select(e=>(e.Identity,Folder:Own(e.Store)))
            .Select(e=>(e.Identity,e.Folder,File:Path.Combine(e.Folder,"providers.json")))
            .Where(e=>LocalPathProbe.InspectKind(e.File)!=null)
            .OrderByDescending(e=>File.GetLastWriteTimeUtc(e.File)).FirstOrDefault();
        // A damaged file is reported by Load. Older settings never stand in for it.
        if (last.File==null) return;
        var found=ProviderSettings.Parse(Wire.Read(last.File,4*1024*1024));
        var marker=Path.Combine(last.Folder,"provider-keys.json");
        var saved=LocalPathProbe.InspectKind(marker)==null ? [] :
            JsonSerializer.Deserialize(Wire.Read(marker,64*1024),AgentJsonContext.Strict.StringArray) ?? [];
        var nextKeys=new HashSet<string>(saved.Where(found.Profiles.ContainsKey),StringComparer.Ordinal);
        var nextPlaces=nextKeys.ToDictionary(route=>route,route=>Place(last.Identity,last.Folder,route),StringComparer.Ordinal);
        // The settings file comes last. Until it exists, the next start does all of this again.
        OwnerOnlyPath.EnsureDirectory(folder);
        Wire.Write(PlacesFile,JsonSerializer.SerializeToUtf8Bytes(nextPlaces,AgentJsonContext.Strict.DictionaryStringString));
        Wire.Write(KeysFile,JsonSerializer.SerializeToUtf8Bytes(nextKeys.Order(StringComparer.Ordinal).ToArray(),AgentJsonContext.Strict.StringArray));
        Wire.Write(SettingsFile,found.Serialize());
        places=nextPlaces;
        keys=nextKeys;
        settings=found;
        issue=null;
    }

    private void Load()
    {
        try
        {
            if (app.Providers is { } shared && LocalPathProbe.InspectKind(SettingsFile)==null) TakeOver(shared);
            var nextPlaces=new Dictionary<string,string>(StringComparer.Ordinal);
            if (LocalPathProbe.InspectKind(PlacesFile)!=null)
            {
                nextPlaces=new(JsonSerializer.Deserialize(Wire.Read(PlacesFile,256*1024),AgentJsonContext.Strict.DictionaryStringString) ?? [],
                    StringComparer.Ordinal);
                if (nextPlaces.Values.Any(p=>p is not {Length:64} || !p.All(char.IsAsciiHexDigitLower))) throw new DeskError("STORAGE");
            }
            var nextSettings=LocalPathProbe.InspectKind(SettingsFile)!=null
                ? ProviderSettings.Parse(Wire.Read(SettingsFile,4*1024*1024))
                : ProviderSettings.Empty;
            var nextKeys=LocalPathProbe.InspectKind(KeysFile)!=null
                ? new HashSet<string>(JsonSerializer.Deserialize(Wire.Read(KeysFile,64*1024),AgentJsonContext.Strict.StringArray) ?? [],StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            places=nextPlaces;
            settings=nextSettings;
            keys=nextKeys;
            issue=null;
        }
        catch (Exception e) when (e is ProviderSettingsException or JsonException or DeskError or IOException or
            InvalidOperationException or FormatException)
        {
            // A damaged settings file never falls back to another destination. Owners fix or replace it.
            settings=ProviderSettings.Empty;
            keys=new(StringComparer.Ordinal);
            places=new(StringComparer.Ordinal);
            issue=e is ProviderSettingsException ? e.Message : "设置文件无法读取。";
        }
    }

    private void Persist(ProviderSettings next)
    {
        OwnerOnlyPath.EnsureDirectory(folder);
        InvalidateChangedSelections(next);
        Wire.Write(SettingsFile,next.Serialize());
        settings=next;
        issue=null;
    }

    private void PersistPlaces()
    {
        OwnerOnlyPath.EnsureDirectory(folder);
        Wire.Write(PlacesFile,JsonSerializer.SerializeToUtf8Bytes(places,AgentJsonContext.Strict.DictionaryStringString));
    }

    private void PersistKeys()
    {
        OwnerOnlyPath.EnsureDirectory(folder);
        Wire.Write(KeysFile,JsonSerializer.SerializeToUtf8Bytes(keys.Order(StringComparer.Ordinal).ToArray(),AgentJsonContext.Strict.StringArray));
    }

    // New conversations persist the configured preference so removing compat restores it.
    internal ModelSelection? Default { get { lock (gate) return settings.Default; } }

    private ModelSelection? EffectiveDefault
    {
        get
        {
            lock (gate)
            {
                var selected=settings.Default;
                if (selected?.ReasoningEffort is not { } wanted ||
                    !settings.Profiles.TryGetValue(selected.Provider,out var profile) ||
                    ModelCatalog.Resolve(profile,selected.Model) is not { } model)
                    return selected;
                return selected with { ReasoningEffort=ModelCatalog.EffectiveEffort(profile,model,wanted) };
            }
        }
    }
    internal bool HasProviders { get { lock (gate) return settings.Profiles.Count>0; } }
    // D-43 / R-33. Raised outside gate with the affected route (or null for order) so UsageService drops stale readings.
    internal event Action<string?>? Changed;

    private long KeyRevisionOf(string route)=>keyRevisions.TryGetValue(route,out var v) ? v : 0;

    internal UsageRouteEntry[] ListUsageRoutes()
    {
        lock (gate)
        {
            if (IsClosed) return [];
            return settings.Profiles.Values.Where(p=>!p.Suspended).Select(p=>new UsageRouteEntry(
                p.Route,p.Label,ProviderDefaults.NameOf(p.Kind),p.EffectiveBaseUrl().AbsoluteUri,
                p.Fingerprint,KeyRevisionOf(p.Route),keys.Contains(p.Route),Keyless(p))).ToArray();
        }
    }

    internal string ResolveUsageApiKey(string route,string expectedFingerprint,long expectedKeyRevision)
    {
        IDeviceSecret secret;
        lock (gate)
        {
            if (IsClosed || !settings.Profiles.TryGetValue(route,out var live) || live.Suspended ||
                live.Fingerprint!=expectedFingerprint || KeyRevisionOf(route)!=expectedKeyRevision)
                throw new DeskError("REVOKED");
            if (!keys.Contains(route)) throw new DeskError("NO_CREDENTIAL");
            secret=Key(route);
        }
        var bytes=secret.Resolve();
        string key;
        try
        {
            DeviceKeychain.Check(bytes);
            key=Wire.Utf8.GetString(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        lock (gate)
        {
            if (IsClosed || !settings.Profiles.TryGetValue(route,out var live) || live.Suspended ||
                live.Fingerprint!=expectedFingerprint || KeyRevisionOf(route)!=expectedKeyRevision)
                throw new DeskError("REVOKED");
            return key;
        }
    }

    internal string KeyState(ProviderProfile p)
    {
        lock (gate) return keys.Contains(p.Route) ? "saved" : Keyless(p) ? "none" : "missing";
    }

    internal IEnumerable<IModel> Models()
    {
        lock (gate)
            return settings.Groups.Select(g=>(IModel)Bundle(g)).Concat(
                settings.Profiles.Values.Where(p=>!p.Suspended).SelectMany(p=>ModelCatalog.CatalogFor(p)
                    .Where(m=>p.IsVisible(m) && !p.DisabledModels.Contains(m.Id))
                    .Select(m=>(IModel)new RouteModel(this,p,m,KeyRevisionOf(p.Route))))).ToArray();
    }

    /// <param name="effort">The conversation's own level; empty follows the model, null is not chosen.</param>
    internal IModel? Find(string id,string? effort=null,bool forNew=false)
    {
        lock (gate)
        {
            if (id.StartsWith(ModelGroup.Prefix,StringComparison.Ordinal))
                return settings.Group(id[ModelGroup.Prefix.Length..]) is { } group ? Bundle(group,effort,forNew) : null;
            return Source(id,effort);
        }
    }

    private RouteModel? Source(string id,string? effort=null)
    {
        var slash=id.IndexOf('/');
        if (slash<=0 || !settings.Profiles.TryGetValue(id[..slash],out var profile)) return null;
        var model=ModelCatalog.Resolve(profile,id[(slash+1)..]);
        return model==null ? null : new RouteModel(this,profile,model,KeyRevisionOf(profile.Route),effort);
    }

    // D-35. Every destination the group can reach, including those behind an hour exception, so that
    // choosing the group confirms all of them at once. Active holds the currently in-force sources.
    private GroupModel Bundle(ModelGroup group,string? effort=null,bool forNew=false)
    {
        var activeGroup=InForce(group);
        var all=new[]{group}.Concat(group.Hours.Select(h=>settings.Group(h.Group)).OfType<ModelGroup>())
            .SelectMany(g=>g.Sources.Where(s=>!s.Off).Select(s=>(s.Id,
                Effort:string.IsNullOrEmpty(effort) ? s.Effort ?? g.Effort ?? "" : effort)))
            .DistinctBy(s=>s.Id).Select(s=>Source(s.Id,s.Effort)).OfType<RouteModel>().ToArray();
        var active=activeGroup.Sources.Where(s=>!s.Off)
            .Select(s=>Source(s.Id,string.IsNullOrEmpty(effort) ? s.Effort ?? activeGroup.Effort ?? "" : effort))
            .OfType<RouteModel>().ToArray();
        return new(this,group,all,active,forNew);
    }

    /// <summary>Binds one source for a new task. The destination set is fixed from here on.</summary>
    internal GroupTask Start(GroupModel chosen,string? last,int bytes,string? effort=null,int requiredImageDimension=0,
        Func<RouteModel,int>? estimate=null)
    {
        lock (gate)
        {
            var group=InForce(settings.Group(chosen.Group.Id) ?? throw new DeskError("MODEL"));
            var sources=group.Sources.Where(s=>!s.Off)
                .Select(s=>Source(s.Id,string.IsNullOrEmpty(effort) ? s.Effort ?? group.Effort ?? "" : effort))
                .OfType<RouteModel>().ToArray();
            var first=PickSource(group,sources,last,bytes,effort,out var commit,skipDisabled:true,requiredImageDimension,estimate);
            // D-66: an already-bound session keeps working if every active source was later disabled, preferring its last source.
            if (first==null && !chosen.ForNew)
            {
                if (last!=null && sources.FirstOrDefault(s=>s.Id==last && BlockOf(s)==null &&
                    (requiredImageDimension<=0 || (s.Profile.Images && (s.Profile.MaxImageDimension<=0 || requiredImageDimension<=s.Profile.MaxImageDimension)))) is { } kept)
                    first=kept;
                else
                    first=PickSource(group,sources,last,bytes,effort,out commit,skipDisabled:false,requiredImageDimension,estimate);
            }
            if (first==null) throw new DeskError("NO_SOURCE");
            return new GroupTask(this,chosen.Group.ModelId,group,sources,first,effort,commit,requiredImageDimension);
        }
    }

    // One step only: an exception of the group that takes over is not followed again.
    private ModelGroup InForce(ModelGroup group)
    {
        var local=clock.GetLocalNow().DateTime;
        return group.Hours.FirstOrDefault(h=>h.Covers(local)) is { } rule && settings.Group(rule.Group) is { } other ? other : group;
    }

    internal RouteModel? Choose(ModelGroup group,IReadOnlyList<RouteModel> sources,string? last,int bytes,
        string? effort=null,int requiredImageDimension=0)
    {
        lock (gate)
        {
            var picked=PickSource(group,sources,last,bytes,effort,out var commit,skipDisabled:true,requiredImageDimension);
            commit?.Invoke();
            return picked;
        }
    }

    private RouteModel? PickSource(ModelGroup group,IReadOnlyList<RouteModel> sources,string? last,int bytes,
        string? effort,out Action? commit,bool skipDisabled=false,int requiredImageDimension=0,Func<RouteModel,int>? estimate=null)
    {
        commit=null;
        var memory=memories.TryGetValue(group.Id,out var m) ? m : memories[group.Id]=new();
        var pick=GroupPicker.Pick(group,Facts(group,sources,bytes,effort,skipDisabled,requiredImageDimension,estimate),memory,last);
        if (pick.Index is not { } index) return null;
        var id=group.Sources[index].Id;
        commit=()=>
        {
            lock (gate)
            {
                var live=memories.TryGetValue(group.Id,out var cur) ? cur : memories[group.Id]=new();
                live.Last=id;
                live.Counts[id]=live.Counts.GetValueOrDefault(id)+1;
            }
        };
        return sources.First(s=>s.Id==id);
    }

    private SourceFacts[] Facts(ModelGroup group,IReadOnlyList<RouteModel> sources,int bytes,string? effort=null,
        bool skipDisabled=false,int requiredImageDimension=0,Func<RouteModel,int>? estimate=null)=>
        group.Sources.Select(s=>
    {
        if (sources.FirstOrDefault(x=>x.Id==s.Id) is not { } live) return new SourceFacts("unavailable");
        if (skipDisabled && IsDisabled(live)) return new SourceFacts("disabled");
        var known=health.GetValueOrDefault(s.Id);
        var block=BlockOf(live);
        var until=block!=null && known?.Until is { } u && u>clock.GetUtcNow() ? u : (DateTimeOffset?)null;
        var wanted=string.IsNullOrEmpty(effort) ? s.Effort ?? group.Effort : effort;
        // D-114 (#304): Check both context window capacity and single-side image limit for current message images.
        var imageFit=requiredImageDimension<=0 ||
            (live.Profile.Images && (live.Profile.MaxImageDimension<=0 || requiredImageDimension<=live.Profile.MaxImageDimension));
        return new SourceFacts(block,until,known?.Running ?? 0,known?.Failures ?? 0,
            imageFit && ContextBudgetCore.EvaluateProfile(live.Profile.Capacity,live.Profile.Reserve,
                live.Profile.MaxInput,live.Profile.DynamicOutputCeiling,estimate?.Invoke(live) ?? bytes).Fits,
            wanted==null || live.SupportsEffort(wanted));
    }).ToArray();

    private sealed class Health
    {
        internal int Running,Failures;
        internal long QuotaAt;
        internal string? Code;
        internal DateTimeOffset? Until;
    }

    /// <summary>Why a source cannot take a request now; null when it can.</summary>
    internal string? BlockOf(RouteModel source)
    {
        lock (gate)
        {
            if (!settings.Profiles.TryGetValue(source.Route,out var live) ||
                live.Fingerprint!=source.RouteFingerprint || KeyRevisionOf(source.Route)!=source.KeyRevision ||
                ModelCatalog.Resolve(live,source.ModelId)==null) return "unavailable";
            if (live.Suspended) return "suspended";
            if (!keys.Contains(source.Route) && !Keyless(live)) return "noKey";
            return health.TryGetValue(source.Id,out var h) && h.Until>clock.GetUtcNow() ? h.Code switch
            {
                "QUOTA"=>"quota","RATE_LIMIT"=>"limited","UNREACHABLE"=>"unreachable",
                "AUTH" or "FORBIDDEN"=>"refused","MODEL"=>"notFound",_=>"unstable"
            } : null;
        }
    }

    internal DateTimeOffset? BlockUntil(RouteModel source)
    {
        lock (gate)
            return health.TryGetValue(source.Id,out var h) && h.Until>clock.GetUtcNow() ? h.Until : null;
    }

    internal bool IsDisabled(RouteModel model)
    {
        lock (gate)
            return settings.Profiles.TryGetValue(model.Route,out var live) && live.DisabledModels.Contains(model.ModelId);
    }

    internal bool IsSuspended(RouteModel model)
    {
        lock (gate)
            return settings.Profiles.TryGetValue(model.Route,out var live) && live.Suspended;
    }

    internal bool IsVisible(RouteModel model)
    {
        lock (gate)
            return settings.Profiles.TryGetValue(model.Route,out var live) && live.IsVisible(model.Descriptor);
    }

    /// <summary>D-66: visibility is only presentational; disabled sources are barred from new routes.</summary>
    internal bool IsOffered(IModel model)
    {
        lock (gate)
        {
            if (model is GroupModel group) return group.Active.Any(IsOffered);
            return model is not RouteModel r ||
                settings.Profiles.TryGetValue(r.Route,out var live) && !live.Suspended && !live.DisabledModels.Contains(r.ModelId);
        }
    }

    /// <summary>The groups, by model id, that can reach this provider.</summary>
    internal string[] GroupsUsing(string route)
    {
        lock (gate)
            return settings.Groups.Where(g=>new[]{g}.Concat(g.Hours.Select(h=>settings.Group(h.Group)).OfType<ModelGroup>())
                .Any(x=>x.Sources.Any(s=>s.Provider==route))).Select(g=>g.ModelId).ToArray();
    }

    /// <summary>Every destination each group can reach now.</summary>
    internal Dictionary<string,HashSet<string>> Reach()
    {
        lock (gate)
            return settings.Groups.ToDictionary(g=>g.ModelId,
                g=>Bundle(g).Sources.Select(s=>s.Profile.Destination).ToHashSet(),StringComparer.Ordinal);
    }

    internal string[] Widened(Dictionary<string,HashSet<string>> before)=>Reach()
        .Where(now=>!before.TryGetValue(now.Key,out var old) || !now.Value.IsSubsetOf(old)).Select(x=>x.Key).ToArray();

    private Health HealthOf(string id)=>health.TryGetValue(id,out var h) ? h : health[id]=new();

    private void Settle(string route,string id,string fingerprint,long keyRevision,long sent,ModelError? error)
    {
        lock (gate)
        {
            var liveMatches=!IsClosed && settings.Profiles.TryGetValue(route,out var live) &&
                live.Fingerprint==fingerprint && KeyRevisionOf(route)==keyRevision;
            if (!health.TryGetValue(id,out var h))
            {
                if (!liveMatches) return;
                h=health[id]=new();
            }
            h.Running=Math.Max(0,h.Running-1);
            if (!liveMatches) return;
            var now=clock.GetUtcNow();
            // D-108. A request sent before the quota ran out cannot lift its cooldown. One sent later and answered
            // proves the source works again, for example after a top-up; a later short failure proves nothing.
            var quotaActive=h.Code=="QUOTA" && h.Until>now;
            if (quotaActive && (error==null ? sent<=h.QuotaAt : error.Code!="QUOTA")) return;
            if (error==null) { h.Failures=0; h.Code=null; h.Until=null; return; }
            // D-108 (#274): Local threadpool/event-loop stall never increments provider Health.Failures or cools down healthy sources.
            if (error.LocalStall) return;
            TimeSpan? rest=error.Code switch
            {
                "QUOTA"=>error.ResetAt is { } resetAt && resetAt>now && resetAt-now<=TimeSpan.FromDays(31)
                    ? resetAt-now
                    : TimeSpan.FromMinutes(10),
                "RATE_LIMIT"=>error.RetryAfter is { } wait && wait>TimeSpan.Zero && wait<TimeSpan.FromDays(1) ? wait : TimeSpan.FromMinutes(1),
                "SERVER" or "TIMEOUT" or "STREAM_IDLE" or "TRANSPORT" or "UNREACHABLE"=>TimeSpan.FromSeconds(30),
                "AUTH" or "FORBIDDEN" or "MODEL"=>TimeSpan.FromMinutes(10),
                _=>null
            };
            if (rest==null) return;
            h.Failures++;
            h.Code=error.Code;
            if (error.Code=="QUOTA") h.QuotaAt=sends;
            if (!quotaActive || now+rest>h.Until) h.Until=now+rest;
        }
    }

    internal int FailureCount(string id)
    {
        lock (gate) return health.TryGetValue(id,out var h) ? h.Failures : 0;
    }

    internal void Forget(string route,bool remove=false)
    {
        lock (gate) ForgetLocked(route,remove);
    }

    private void ForgetLocked(string route,bool remove=false)
    {
        refusedFields.ForgetRoute(route);
        if (remove)
        {
            foreach (var id in health.Keys.Where(k=>k.StartsWith(route+"/",StringComparison.Ordinal)).ToArray())
                health.Remove(id);
            return;
        }
        foreach (var (id,h) in health)
            if (id.StartsWith(route+"/",StringComparison.Ordinal)) { h.Failures=0; h.Code=null; h.Until=null; }
    }

    private ProviderGroupView DescribeGroup(ModelGroup group)
    {
        var bundle=Bundle(group);
        var active=InForce(group);
        var pick=GroupPicker.Pick(active,Facts(active,bundle.Sources,0,skipDisabled:true),
            memories.GetValueOrDefault(active.Id) ?? new GroupMemory(),null);
        return new ProviderGroupView(
            group.Id,group.ModelId,group.Name,group.Note,group.Strategy,group.Effort,group.AutoSwitch,
            bundle.Efforts.ToArray(),pick.Index!=null,
            group.Sources.Select(s=>
            {
                var live=Source(s.Id);
                return new ProviderGroupSourceView(
                    s.Id,s.Provider,s.Model,s.Off,s.Weight,s.Tier,s.Effort,
                    live?.Descriptor.Name ?? s.Model,live?.ProviderLabel ?? s.Provider,
                    live?.Descriptor.ReasoningEfforts.ToArray() ?? [],
                    live==null ? "unavailable" : IsDisabled(live) ? "disabled" : BlockOf(live),
                    live==null || IsDisabled(live) ? null : BlockUntil(live));
            }).ToArray(),
            group.Hours.Select(h=>new ProviderGroupHoursView(h.From,h.To,h.Days,h.Group,settings.Group(h.Group)?.Name)).ToArray(),
            new ProviderGroupPreviewView(
                active.Id==group.Id ? null : active.Name,
                pick.Trace.Select(t=>
                {
                    var s=active.Sources[t.Index];
                    var live=Source(s.Id);
                    return new ProviderGroupTraceView(s.Id,live?.Descriptor.Name ?? s.Model,live?.ProviderLabel ?? s.Provider,
                        t.State,t.Why,t.Until);
                }).ToArray()));
    }

    private static bool Keyless(ProviderProfile p)=>p.EffectiveBaseUrl().IsLoopback ||
        ProviderTemplates.Find(p.Template) is {RequiresApiKey:false};

    /// <summary>Cheap admission: no keychain access, only the saved-key marker.</summary>
    internal void Require(ProviderProfile profile,long keyRevision)
    {
        try { RequireCurrent(profile,keyRevision); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            error.Data[BeforeTransport]=true;
            throw;
        }
    }

    private void RequireCurrent(ProviderProfile profile,long keyRevision)
    {
        lock (gate)
        {
            if (IsClosed) throw new DeskError("DENIED");
            // Editing this route (address, protocol, headers) or changing its key revokes tasks bound to the old one.
            if (!settings.Profiles.TryGetValue(profile.Route,out var live) || live.Fingerprint!=profile.Fingerprint ||
                KeyRevisionOf(profile.Route)!=keyRevision)
                throw new DeskError("REVOKED");
            if (live.Suspended) throw new DeskError("SUSPENDED");
            if (!keys.Contains(profile.Route) && !Keyless(profile)) throw new DeskError("NO_CREDENTIAL");
        }
    }

    internal string? EffortFor(string id,ModelDescriptor model)
    {
        var selected=EffectiveDefault;
        var effort=selected?.Id==id ? selected.ReasoningEffort ?? model.DefaultReasoningEffort : model.DefaultReasoningEffort;
        return effort!=null && model.ReasoningEfforts.Contains(effort) ? effort : null;
    }

    public object Describe()
    {
        lock (gate)
        {
            var selected=EffectiveDefault;
            return new ProviderDirectoryView(
                vaultAvailable,issue,rejected,
                selected==null ? null : new ProviderDefaultView(selected.Provider,selected.Model,
                    selected.ReasoningEffort,selected.Id),
                settings.Groups.Select(DescribeGroup).ToArray(),
                settings.Profiles.Values.Select(p=>
                {
                    var tmpl=p.Template==null ? null : ProviderTemplates.Find(p.Template);
                    return new ProviderItemView(
                        p.Route,p.Label,p.DisplayName,ProviderDefaults.NameOf(p.Kind),p.Api,
                        p.EffectiveBaseUrl().AbsoluteUri,tmpl?.BaseUrl ?? ProviderDefaults.BaseUrlFor(p.Kind),
                        p.Template==null || tmpl is {BaseUrlEditable:true} or {NeedsBaseUrl:true},
                        p.MaxRetries,p.DefaultMaxImageDimension,p.Template,p.Suspended,
                        Longe.Agent.Memory.DesktopEgressTrustMapper.FormatWireTrust(
                            Longe.Agent.Memory.DesktopEgressTrustMapper.ResolveForProfile(p)),p.EffectiveBaseUrl().IsLoopback,
                        p.Models!=null,
                        tmpl is {Models.Count:>0} || ModelCatalog.CatalogFor(p.Kind) is {Count:>0},
                        p.DisabledModels.Count,
                        p.ModelVisibility.Count,
                        keys.Contains(p.Route) ? "saved" : Keyless(p) ? "none" : "missing",
                        settings.Providers[p.Route]?.DeepClone(),DescribeRefusedFallbacks(p),
                        discovered.TryGetValue(p.Route,out var d) ? new ProviderDiscoveryView(d.StateName,d.Models,d.Issue) : null,
                        ModelCatalog.CatalogFor(p).Select(m=>new ProviderModelView(
                            p.Route+"/"+m.Id,m.Id,m.Name,m.Description,m.ContextTokens,
                            m.MaxOutputTokens,ModelCatalog.EffectiveMaxImageDimension(p,m),m.InputModalities.ToArray(),m.ReasoningEfforts.ToArray(),
                            m.DefaultReasoningEffort,m.DefaultEnabled,
                            p.IsVisible(m),p.DisabledModels.Contains(m.Id),
                            p.IsVisible(m))).ToArray());
                }).ToArray(),
                ProviderTemplates.All.Select(t=>new ProviderTemplateView(
                    t.Id,t.Name,t.Api,t.BaseUrl,t.NeedsBaseUrl,t.BaseUrlEditable,t.RequiresApiKey,t.DocsUrl,t.RegionHint,
                    t.DefaultMaxImageDimension,t.Models.Count,settings.Profiles.ContainsKey(t.Id))).ToArray(),
                ProviderDefaults.All.Select(k=>new ProviderKindView(
                    ProviderDefaults.NameOf(k),ProviderDefaults.DisplayNameOf(k,"OpenAI Compatible"),
                    ProviderDefaults.ApiOf(k),ProviderDefaults.BaseUrlFor(k),
                    settings.Profiles.ContainsKey(ProviderDefaults.NameOf(k)))).ToArray());
        }
    }

    public object Update(JsonElement input)
    {
        var request=input.Input<ProviderAction>();
        object described;
        var notify=false;
        lock (gate)
        {
            if (IsClosed) throw new DeskError("DENIED");
            try
            {
                var route=request.Route;
                switch (request.Action)
                {
                    case "save":
                        if (route==null || request.Profile is not {ValueKind:JsonValueKind.Object} raw) throw new DeskError("BAD_INPUT");
                    {
                        var before=settings.Profiles.TryGetValue(route,out var old) ? old.Fingerprint : null;
                        Persist(settings.With(route,JsonNode.Parse(raw.GetRawText()) as JsonObject));
                        // A rename keeps the model list, and one still loading. Another address or protocol does not.
                        if (!settings.Profiles.TryGetValue(route,out var now) || now.Fingerprint!=before) discovered.Remove(route);
                        notify=true;
                        break;
                    }
                    case "remove":
                        Known(route);
                        InvalidateChat([route!]);
                        if (keys.Remove(route!))
                        {
                            Key(route!).Clear();
                            if (places.Remove(route!)) PersistPlaces();
                            PersistKeys();
                        }
                        keyRevisions[route!]=KeyRevisionOf(route!)+1;
                        discovered.Remove(route!);
                        Persist(settings.With(route!,null));
                        notify=true;
                        break;
                    case "key":
                    {
                        Known(route);
                        if (!vaultAvailable) throw new DeskError("NO_KEYCHAIN");
                        var value=Wire.Utf8.GetBytes(Wire.Plain(request.Secret,4096));
                        try
                        {
                            DeviceKeychain.Check(value);
                            OwnerOnlyPath.EnsureDirectory(folder);
                            InvalidateChat([route!]);
                            vault(route!).Save(value);
                        }
                        finally { CryptographicOperations.ZeroMemory(value); }
                        if (places.Remove(route!,out var old))
                        {
                            PersistPlaces();
                            // The new key already works. A leftover of the replaced one is no reason to report a failure.
                            try { earlier(old).Clear(); } catch (DeskError) { }
                        }
                        keys.Add(route!);
                        keyRevisions[route!]=KeyRevisionOf(route!)+1;
                        discovered.Remove(route!);
                        PersistKeys();
                        notify=true;
                        break;
                    }
                    case "clearKey":
                        Known(route);
                        InvalidateChat([route!]);
                        Key(route!).Clear();
                        if (places.Remove(route!)) PersistPlaces();
                        keys.Remove(route!);
                        keyRevisions[route!]=KeyRevisionOf(route!)+1;
                        discovered.Remove(route!);
                        PersistKeys();
                        notify=true;
                        break;
                    case "default":
                        if (request.Id!=null) Remember(request.Id,request.ReasoningEffort);
                        else Remember(request.Provider,request.Model,request.ReasoningEffort);
                        break;
                    case "order":
                        Persist(settings.WithOrder(request.Order ?? throw new DeskError("BAD_INPUT")));
                        notify=true;
                        break;
                    case "suspend":
                    {
                        Known(route);
                        var node=(JsonObject)settings.Providers[route!]!.DeepClone();
                        if (request.Enabled==true) node.Remove("suspended"); else node["suspended"]=true;
                        Persist(settings.With(route!,node));
                        discovered.Remove(route!);
                        notify=true;
                        break;
                    }
                    case "visibility":
                    {
                        // D-66: persist only overrides that differ from each entry's catalog default;
                        // disabled models have no visibility switch and keep their prior overrides untouched.
                        var profile=Known(route);
                        var catalog=ModelCatalog.CatalogFor(profile);
                        var wanted=(request.Models ?? throw new DeskError("BAD_INPUT")).ToHashSet(StringComparer.Ordinal);
                        if (wanted.Except(catalog.Select(m=>m.Id)).Any()) throw new DeskError("BAD_INPUT");
                        var disabled=profile.DisabledModels.ToHashSet(StringComparer.Ordinal);
                        var node=(JsonObject)settings.Providers[route!]!.DeepClone();
                        var overrides=new JsonObject();
                        foreach (var model in catalog)
                        {
                            if (disabled.Contains(model.Id))
                            {
                                if (profile.ModelVisibility.TryGetValue(model.Id,out var kept)) overrides[model.Id]=kept;
                                continue;
                            }
                            var visible=wanted.Contains(model.Id);
                            if (visible!=model.DefaultEnabled) overrides[model.Id]=visible;
                        }
                        node.Remove("modelVisibility");
                        if (overrides.Count>0) node["modelVisibility"]=overrides;
                        Persist(settings.With(route!,node));
                        break;
                    }
                    case "disable":
                    {
                        var profile=Known(route);
                        if (request.Model==null || ModelCatalog.Resolve(profile,request.Model)==null || request.Enabled==null)
                            throw new DeskError("BAD_INPUT");
                        var node=(JsonObject)settings.Providers[route!]!.DeepClone();
                        var disabled=profile.DisabledModels.ToHashSet(StringComparer.Ordinal);
                        if (request.Enabled==true) disabled.Remove(request.Model); else disabled.Add(request.Model);
                        node.Remove("disabledModels");
                        if (disabled.Count>0)
                            node["disabledModels"]=new JsonArray(disabled.Order(StringComparer.Ordinal).Select(x=>(JsonNode)x).ToArray());
                        Persist(settings.With(route!,node));
                        break;
                    }
                    case "resetVisibility":
                    {
                        Known(route);
                        var node=(JsonObject)settings.Providers[route!]!.DeepClone();
                        node.Remove("modelVisibility");
                        Persist(settings.With(route!,node));
                        break;
                    }
                    case "enableAll":
                    {
                        Known(route);
                        var node=(JsonObject)settings.Providers[route!]!.DeepClone();
                        node.Remove("disabledModels");
                        Persist(settings.With(route!,node));
                        break;
                    }
                    case "group":
                        if (request.Group is not {ValueKind:JsonValueKind.Object} definition) throw new DeskError("BAD_INPUT");
                        Persist(settings.WithGroup(ModelGroup.Parse(JsonNode.Parse(definition.GetRawText()))));
                        break;
                    case "removeGroup":
                        if (settings.Group(request.Id)==null) throw new DeskError("BAD_INPUT");
                        memories.Remove(request.Id!);
                        Persist(settings.WithoutGroup(request.Id!));
                        break;
                    case "models":
                    {
                        var profile=Known(route);
                        var current=ModelCatalog.ConfiguredCatalog(profile);
                        var known=current.Concat(ProviderTemplates.Find(profile.Template)?.Models ?? [])
                            .Concat(ModelCatalog.CatalogFor(profile.Kind) ?? []).GroupBy(m=>m.Id).ToDictionary(g=>g.Key,g=>g.First());
                        var wanted=(request.Models ?? throw new DeskError("BAD_INPUT")).Distinct().ToArray();
                        if (wanted.Length>ProviderSettings.MaxModels || wanted.Any(id=>id.Length is 0 or >256))
                            throw new DeskError("BAD_INPUT");
                        var node=(JsonObject)settings.Providers[route!]!.DeepClone();
                        node["models"]=new JsonArray(wanted.Select(id=>(JsonNode)Entry(known.GetValueOrDefault(id),id)).ToArray());
                        var existingIds=current.Select(m=>m.Id).ToHashSet(StringComparer.Ordinal);
                        var wantedSet=wanted.ToHashSet(StringComparer.Ordinal);
                        var keptOff=profile.DisabledModels.Where(id=>existingIds.Contains(id) && wantedSet.Contains(id)).ToArray();
                        if (keptOff.Length==0) node.Remove("disabledModels");
                        else node["disabledModels"]=new JsonArray(keptOff.Select(x=>(JsonNode)x).ToArray());
                        var keptVisibility=profile.ModelVisibility.Where(x=>existingIds.Contains(x.Key) && wantedSet.Contains(x.Key))
                            .ToDictionary(x=>x.Key,x=>x.Value,StringComparer.Ordinal);
                        node.Remove("modelVisibility");
                        if (keptVisibility.Count>0)
                            node["modelVisibility"]=new JsonObject(keptVisibility.Select(x=>
                                KeyValuePair.Create<string,JsonNode?>(x.Key,x.Value)).ToArray());
                        Persist(settings.With(route!,node));
                        break;
                    }
                    case "resetModels":
                    {
                        Known(route);
                        var node=(JsonObject)settings.Providers[route!]!.DeepClone();
                        node.Remove("models");
                        Persist(settings.With(route!,node));
                        discovered.Remove(route!);
                        break;
                    }
                    case "applyCompat":
                    {
                        var profile=Known(route);
                        if (string.IsNullOrWhiteSpace(request.Model)) throw new DeskError("BAD_INPUT");
                        var modelId=request.Model;
                        var wireModel=ModelCatalog.WireId(profile,modelId);
                        var locks=BuildExplicitLocks(profile.ExplicitCompat(modelId));
                        var dropped=refusedFields.GetDropped(profile.Route,profile.Fingerprint,wireModel)
                            .Where(field=>!locks.IsLocked(field)).ToArray();
                        if (dropped.Length==0)
                        {
                            if (ModelCatalog.Resolve(profile,modelId)==null) throw new DeskError("BAD_INPUT");
                            break;
                        }
                        var patch=RefusedFieldFallback.BuildCompatPatch(dropped);
                        var node=(JsonObject)settings.Providers[route!]!.DeepClone();
                        var mc=node["modelCompat"] as JsonObject ?? new JsonObject();
                        JsonObject entry;
                        if (mc[modelId] is JsonObject existing)
                            entry=(JsonObject)existing.DeepClone();
                        else if (profile.Template!=null &&
                                 ProviderTemplates.Find(profile.Template)?.ModelCompat.TryGetValue(modelId,out var tmplCompat)==true)
                            entry=tmplCompat.ToJsonObject();
                        else
                            entry=new JsonObject();
                        if (patch.SupportsUsageInStreaming!=null) entry["supportsUsageInStreaming"]=patch.SupportsUsageInStreaming.Value;
                        if (patch.SupportsToolChoiceAuto!=null) entry["supportsToolChoiceAuto"]=patch.SupportsToolChoiceAuto.Value;
                        if (patch.SupportsReasoningEffort!=null) entry["supportsReasoningEffort"]=patch.SupportsReasoningEffort.Value;
                        if (patch.ThinkingFormat!=null) entry["thinkingFormat"]=patch.ThinkingFormat;
                        if (patch.SupportsCacheControl!=null) entry["supportsCacheControl"]=patch.SupportsCacheControl.Value;
                        mc[modelId]=entry;
                        node["modelCompat"]=mc;
                        var oldFingerprint=profile.Fingerprint;
                        Persist(settings.With(route!,node));
                        var newFingerprint=settings.Profiles[route!].Fingerprint;
                        refusedFields.RebindRouteAfterSolidify(route!,oldFingerprint,newFingerprint,wireModel);
                        break;
                    }
                    case "dismissDiscovery":
                        Known(route);
                        discovered.Remove(route!);
                        break;
                    case "discover":
                    {
                        var profile=Known(route);
                        if (discovered.TryGetValue(route!,out var d) && d.State==DiscoveryState.Running) throw new DeskError("BUSY");
                        var gen=++discoveryGen;
                        var keyRev=KeyRevisionOf(route!);
                        discovered[route!]=new(DiscoveryState.Running,gen,profile.Fingerprint,[],null);
                        var probe=Task.Run(()=>DiscoverAsync(profile,gen,keyRev,stop.Token));
                        probes.Add(probe);
                        _=probe.ContinueWith(t=>{lock (gate) probes.Remove(t);},TaskScheduler.Default);
                        break;
                    }
                    default: throw new DeskError("BAD_INPUT");
                }
            }
            catch (ProviderSettingsException e)
            {
                // The page has only the code; the validation detail is shown on the next read.
                rejected=e.Message;
                throw new DeskError("SETTINGS");
            }
            rejected=null;
            if (request.Route!=null && request.Action is not ("visibility" or "disable" or "resetVisibility" or
                "enableAll" or "discover" or "dismissDiscovery" or "applyCompat"))
                ForgetLocked(request.Route,request.Action=="remove");
            described=Describe();
        }
        if (notify) Changed?.Invoke(request.Action=="order" ? null : request.Route);
        return described;
    }

    private static JsonObject Entry(ModelDescriptor? m,string id)
    {
        var node=new JsonObject {["id"]=id};
        if (m==null) return node;
        if (m.Name!=m.Id) node["name"]=m.Name;
        if (m.Description!=null) node["description"]=m.Description;
        node["contextWindow"]=m.ContextTokens;
        node["maxTokens"]=m.MaxOutputTokens;
        node["inputModalities"]=new JsonArray(m.InputModalities.Select(x=>(JsonNode)x).ToArray());
        if (m.ReasoningEfforts.Count>0) node["reasoningEfforts"]=new JsonArray(m.ReasoningEfforts.Select(x=>(JsonNode)x).ToArray());
        if (m.DefaultReasoningEffort!=null) node["defaultReasoningEffort"]=m.DefaultReasoningEffort;
        if (!m.DefaultEnabled) node["defaultEnabled"]=false;
        if (m.MaxImageDimension is { } maxDim) node["maxImageDimension"]=maxDim;
        return node;
    }

    private ProviderProfile Known(string? route)=>route!=null && settings.Profiles.TryGetValue(route,out var p) ? p :
        throw new DeskError("BAD_INPUT");

    /// <summary>DSH selectModel: a confirmed choice also becomes the default for the next session.</summary>
    internal void Remember(string? provider,string? model,string? effort,bool restoreEffort=false)
    {
        lock (gate)
        {
            if (provider==null || model==null) { Persist(settings.WithDefault(null)); return; }
            var profile=Known(provider);
            var descriptor=(restoreEffort ? ModelCatalog.ConfiguredCatalog(profile).FirstOrDefault(m=>m.Id==model)
                : ModelCatalog.Resolve(profile,model)) ?? throw new DeskError("MODEL");
            if (effort!=null && !descriptor.ReasoningEfforts.Contains(effort)) throw new DeskError("UNSUPPORTED");
            var next=new ModelSelection(provider,model,effort);
            if (next!=settings.Default) Persist(settings.WithDefault(next));
        }
    }

    internal void Remember(string id)
    {
        if (id.IndexOf('/')<=0 && !id.StartsWith(ModelGroup.Prefix,StringComparison.Ordinal)) return;
        lock (gate)
        {
            // Re-selecting the same model without an effort change preserves its stored preference.
            if (settings.Default?.Id!=id) Remember(id,null);
        }
    }

    internal void Remember(string id,string? effort,bool restoreEffort=false)
    {
        if (id.StartsWith(ModelGroup.Prefix,StringComparison.Ordinal))
            lock (gate)
            {
                var group=settings.Group(id[ModelGroup.Prefix.Length..]) ?? throw new DeskError("MODEL");
                if (effort!=null && !ModelGroup.Efforts.Contains(effort)) throw new DeskError("UNSUPPORTED");
                var next=new ModelSelection("",group.Id,effort);
                if (next!=settings.Default) Persist(settings.WithDefault(next));
                return;
            }
        var slash=id.IndexOf('/');
        if (slash<=0) throw new DeskError("MODEL");
        Remember(id[..slash],id[(slash+1)..],effort,restoreEffort);
    }

    // Require and request construction run inside the async adapter. Their
    // failures can arrive as faulted tasks even though no call reached HTTP.
    // Keep the original exception type and never infer delivery from retryability.
    private static readonly object BeforeTransport=new();
    internal static bool WasNotSent(Exception? error)=>error?.Data.Contains(BeforeTransport)==true;

    private HttpRequestMessage Request(HttpMethod method,ProviderProfile profile,string url,string? session=null)
    {
        try { return PrepareRequest(method,profile,url,session); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            error.Data[BeforeTransport]=true;
            throw;
        }
    }

    private HttpRequestMessage PrepareRequest(HttpMethod method,ProviderProfile profile,string url,string? session)
    {
        var message=new HttpRequestMessage(method,url);
        if (!profile.Headers.ContainsKey("User-Agent"))
            message.Headers.UserAgent.ParseAdd("Longe/"+(typeof(ProviderHub).Assembly.GetName().Version?.ToString() ?? "1.0"));
        foreach (var (name,value) in profile.Headers) message.Headers.TryAddWithoutValidation(name,value);
        if (session!=null && profile.NeedsConversationId && !profile.Headers.ContainsKey(GoClient.SessionHeader))
            message.Headers.Add(GoClient.SessionHeader,GoClient.ConversationId(app,session));
        var anthropic=profile.Api==Protocols.Messages;
        if (anthropic && !profile.Headers.ContainsKey("anthropic-version"))
            message.Headers.Add("anthropic-version","2023-06-01");
        IDeviceSecret? secret;
        lock (gate) secret=keys.Contains(profile.Route) ? Key(profile.Route) : null;
        if (secret==null)
        {
            if (!Keyless(profile)) throw new DeskError("NO_CREDENTIAL");
            return message;
        }
        var bytes=secret.Resolve();
        try
        {
            DeviceKeychain.Check(bytes);
            var key=Wire.Utf8.GetString(bytes);
            if (anthropic) message.Headers.Add("x-api-key",key);
            else message.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return message;
    }

    private RefusedFallbackView[] DescribeRefusedFallbacks(ProviderProfile p)
    {
        var records=refusedFields.SnapshotForRoute(p.Route,p.Fingerprint);
        if (records.Count==0) return [];
        var catalog=ModelCatalog.CatalogFor(p);
        return records.Select(rec=>
        {
            var descriptor=catalog.FirstOrDefault(m=>m.Id==rec.ModelId) ??
                           catalog.FirstOrDefault(m=>ModelCatalog.WireId(p,m.Id)==rec.WireModel);
            var modelId=descriptor?.Id ?? rec.ModelId;
            var modelName=descriptor?.Name ?? modelId;
            var locks=BuildExplicitLocks(p.ExplicitCompat(modelId));
            var fields=rec.Fields.Where(field=>!locks.IsLocked(field)).ToArray();
            if (fields.Length==0) return null;
            var fieldNames=fields.Select(RefusedFieldFallback.WireName).ToArray();
            var patch=RefusedFieldFallback.BuildCompatPatch(fields);
            var patchNode=new JsonObject();
            if (patch.SupportsUsageInStreaming!=null) patchNode["supportsUsageInStreaming"]=patch.SupportsUsageInStreaming.Value;
            if (patch.SupportsToolChoiceAuto!=null) patchNode["supportsToolChoiceAuto"]=patch.SupportsToolChoiceAuto.Value;
            if (patch.SupportsReasoningEffort!=null) patchNode["supportsReasoningEffort"]=patch.SupportsReasoningEffort.Value;
            if (patch.ThinkingFormat!=null) patchNode["thinkingFormat"]=patch.ThinkingFormat;
            if (patch.SupportsCacheControl!=null) patchNode["supportsCacheControl"]=patch.SupportsCacheControl.Value;
            var notice=$"此来源的 {modelName} 模型已自动不发送 {string.Join("、",fieldNames)}"+
                       (patch.UsageUnreported ? "（该来源不提供用量）" : "");
            return new RefusedFallbackView(p.Route,modelId,modelName,rec.WireModel,
                fieldNames,patchNode,patch.UsageUnreported,notice);
        }).OfType<RefusedFallbackView>().ToArray();
    }

    private static RefusedFieldExplicitLocks BuildExplicitLocks(LlmCompat explicitCompat)=>new(
        StreamOptionsLocked:explicitCompat.SupportsUsageInStreaming==true,
        ToolChoiceAutoLocked:explicitCompat.SupportsToolChoiceAuto==true,
        ReasoningEffortLocked:explicitCompat.SupportsReasoningEffort==true ||
                              string.Equals(explicitCompat.ThinkingFormat,"openai",StringComparison.OrdinalIgnoreCase),
        ThinkingFormatLocked:!string.IsNullOrEmpty(explicitCompat.ThinkingFormat) &&
                             !string.Equals(explicitCompat.ThinkingFormat,"none",StringComparison.OrdinalIgnoreCase),
        CacheControlLocked:explicitCompat.SupportsCacheControl==true);

    private async Task<IReadOnlyList<RefusedFieldKind>?> CheckResponseAsync(HttpResponseMessage response,
        CancellationToken token,RefusedFieldContext? refusedContext=null,ProviderIds ids=default)
    {
        if (response.StatusCode==HttpStatusCode.OK) return null;
        var status=(int)response.StatusCode;
        string? bodyPrefix=null;
        // R-8, R-9, #227, D-108 (#275): read at most 4 KiB on 400/402/403/422/429 strictly for the refused-field
        // fallback check, closed classification and optional recovery timestamp extraction.
        // Upstream body text is NEVER written to errors, logs, traces or UI.
        if (status is 400 or 402 or 403 or 422 or 429)
        {
            try
            {
                await using var stream=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var buf=new byte[Math.Max(ProviderErrorClass.MaxBodyPrefixBytes,RefusedFieldFallback.MaxErrorBodyBytes)];
                var read=await stream.ReadAtLeastAsync(buf,buf.Length,false,token).ConfigureAwait(false);
                if (read>0)
                {
                    bodyPrefix=System.Text.Encoding.UTF8.GetString(buf,0,read);
                    // An oversized context is reported as CAPACITY; dropping a request field cannot fix it.
                    if (refusedContext!=null && status is 400 or 422 &&
                        !(status==400 && ProviderErrorClass.MatchesCapacity(bodyPrefix)))
                    {
                        var decision=RefusedFieldFallback.DetectHttpRefusal(status,bodyPrefix,refusedContext);
                        if (decision.ShouldFallback) return decision.Fields;
                    }
                }
            }
            // The status alone still says the request was refused.
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException) { }
        }
        var headerMap=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in response.Headers)
        {
            var first=h.Value.FirstOrDefault(v=>!string.IsNullOrWhiteSpace(v));
            if (first!=null) headerMap[h.Key]=first;
        }
        foreach (var h in response.Content.Headers)
        {
            if (headerMap.ContainsKey(h.Key)) continue;
            var first=h.Value.FirstOrDefault(v=>!string.IsNullOrWhiteSpace(v));
            if (first!=null) headerMap[h.Key]=first;
        }
        var classified=ProviderErrorClass.Classify(status,headerMap,bodyPrefix,now:clock.GetUtcNow());
        bodyPrefix=null;
        var refused=status is 400 or 401 or 403 or 404 or 413 or 415 or 422 or 429;
        if (classified.Code=="QUOTA")
        {
            throw new ModelError("QUOTA",settled:true,after:null,refused:refused,resetAt:classified.ResetAt,
                detail:FormatQuotaDetail(classified.ResetAt,clock),
                providerRequestId:ids.RequestId,providerTraceId:ids.TraceId);
        }
        // A timeout, proxy failure or lost connection is retryable but not proof
        // that the provider refused the prompt. Only mark explicit rejections.
        throw new ModelError(classified.Code,classified.Retryable,classified.RetryAfter,refused:refused,resetAt:classified.ResetAt,
            providerRequestId:ids.RequestId,providerTraceId:ids.TraceId);
    }

    private static string DiscoveryUrl(ProviderProfile profile)
    {
        var baseUri=profile.EffectiveBaseUrl();
        var tmpl=profile.Template==null ? null : ProviderTemplates.Find(profile.Template);
        if (tmpl is {ModelsUrl:{Length:>0} modelsUrl} && (profile.BaseUrl==null ||
            string.Equals(profile.BaseUrl.TrimEnd('/'),tmpl.BaseUrl.TrimEnd('/'),StringComparison.OrdinalIgnoreCase)))
            return ProviderProfile.CheckUrl(modelsUrl,profile.Route).AbsoluteUri;
        return profile.Api==Protocols.Messages ? AnthropicMessagesWire.Root(baseUri)+"/models" :
            baseUri.AbsoluteUri.TrimEnd('/')+"/models";
    }

    private sealed record DiscoveredModel(string Id,string? Name,int? ContextWindow);

    private static DiscoveredModel[] ParseDiscovered(JsonElement root)
    {
        JsonElement list;
        if (root.ValueKind==JsonValueKind.Array) list=root;
        else if (root.ValueKind==JsonValueKind.Object && root.TryGetProperty("data",out var data) && data.ValueKind==JsonValueKind.Array)
            list=data;
        else if (root.ValueKind==JsonValueKind.Object && root.TryGetProperty("models",out var models) && models.ValueKind==JsonValueKind.Array)
            list=models;
        else throw new ModelError("MODEL_ERROR");
        var seen=new Dictionary<string,DiscoveredModel>(StringComparer.Ordinal);
        foreach (var row in list.EnumerateArray())
        {
            string? id=null,name=null;
            int? context=null;
            if (row.ValueKind==JsonValueKind.String) id=row.GetString();
            else if (row.ValueKind==JsonValueKind.Object)
            {
                if (row.TryGetProperty("id",out var p) && p.ValueKind==JsonValueKind.String) id=p.GetString();
                if ((row.TryGetProperty("name",out var n) || row.TryGetProperty("display_name",out n)) &&
                    n.ValueKind==JsonValueKind.String && n.GetString() is {Length:>0 and <=256} text && !text.Any(char.IsControl))
                    name=text;
                foreach (var field in new[]{"contextWindow","context_window","context_length","max_context_length"})
                    if (row.TryGetProperty(field,out var c) && c.ValueKind==JsonValueKind.Number && c.TryGetInt32(out var v) &&
                        v>0 && v<=100_000_000) { context=v; break; }
            }
            if (id is {Length:>0 and <=256} && !seen.ContainsKey(id)) seen[id]=new(id,name,context);
        }
        return seen.Values.OrderBy(x=>x.Id,StringComparer.Ordinal).Take(ProviderSettings.MaxModels).ToArray();
    }

    /// <summary>D-66: discovery is additions-only; new custom entries start hidden without touching existing overrides.</summary>
    private void MergeDiscovered(ProviderProfile profile,DiscoveredModel[] items)
    {
        var current=ModelCatalog.ConfiguredCatalog(profile);
        var known=current.Select(m=>m.Id).ToHashSet(StringComparer.Ordinal);
        var additions=items.Where(item=>!known.Contains(item.Id)).Select(item=>
        {
            var entry=Entry(null,item.Id);
            if (item.Name!=null && item.Name!=item.Id) entry["name"]=item.Name;
            if (item.ContextWindow is >0 and var ctx) entry["contextWindow"]=ctx;
            entry["defaultEnabled"]=false;
            return entry;
        }).ToArray();
        if (additions.Length==0) return;
        var node=(JsonObject)settings.Providers[profile.Route]!.DeepClone();
        node["models"]=new JsonArray(current.Select(m=>(JsonNode)Entry(m,m.Id)).Concat(additions).ToArray());
        Persist(settings.With(profile.Route,node));
    }

    private async Task DiscoverAsync(ProviderProfile profile,long gen,long keyRev,CancellationToken token)
    {
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var request=Request(HttpMethod.Get,profile,DiscoveryUrl(profile));
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false);
            await CheckResponseAsync(response,timeout.Token).ConfigureAwait(false);
            await response.Content.LoadIntoBufferAsync(2*1024*1024,timeout.Token).ConfigureAwait(false);
            using var doc=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false),
                new JsonDocumentOptions {MaxDepth=32});
            var items=ParseDiscovered(doc.RootElement);
            var ids=items.Select(x=>x.Id).ToArray();
            lock (gate)
                if (!IsClosed &&
                    discovered.TryGetValue(profile.Route,out var cur) && cur.State==DiscoveryState.Running && cur.Generation==gen &&
                    settings.Profiles.TryGetValue(profile.Route,out var live) &&
                    live.Fingerprint==profile.Fingerprint && KeyRevisionOf(profile.Route)==keyRev)
                {
                    // Template catalogues keep following product updates; only a user-owned catalogue is persisted.
                    if (profile.Kind==ProviderKind.OpenAiCompatible && (profile.Template==null || profile.Models!=null))
                        MergeDiscovered(live,items);
                    discovered[profile.Route]=new(DiscoveryState.Done,gen,profile.Fingerprint,ids,null);
                }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            lock (gate)
                if (!IsClosed && !token.IsCancellationRequested &&
                    discovered.TryGetValue(profile.Route,out var cur) && cur.State==DiscoveryState.Running && cur.Generation==gen &&
                    settings.Profiles.TryGetValue(profile.Route,out var live) &&
                    live.Fingerprint==profile.Fingerprint && KeyRevisionOf(profile.Route)==keyRev)
                {
                    discovered[profile.Route]=new(DiscoveryState.Failed,gen,profile.Fingerprint,[],e switch
                    {
                        ModelError m=>m.Code, DeskError d=>d.Code, JsonException=>"MODEL_ERROR",
                        HttpRequestException hre=>ProviderErrorClass.ClassifyException(hre).Code,
                        OperationCanceledException=>"TIMEOUT", _=>"TRANSPORT"
                    });
                }
        }
    }

    internal Task<Completion> SendAsync(WireCall call,long keyRevision,Turn turn,Action<string> display,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var route=call.Route.Route;
        var id=route+"/"+call.Model.Id;
        var fingerprint=call.Route.Fingerprint;
        var tracker=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long sent;
        lock (gate)
        {
            if (IsClosed) throw new DeskError("DENIED");
            sent=++sends;
            HealthOf(id).Running++;
            inFlight.Add(tracker.Task);
        }
        return SendCoreAsync(call,route,id,fingerprint,keyRevision,sent,turn,display,token,tracker);
    }

    private async Task<Completion> SendCoreAsync(WireCall call,string route,string id,string fingerprint,
        long keyRevision,long sent,Turn turn,Action<string> display,CancellationToken token,TaskCompletionSource tracker)
    {
        ModelError? failure=new("INTERRUPTED");
        try
        {
            var reply=await DeliverAsync(call,keyRevision,turn,display,token).ConfigureAwait(false);
            failure=null;
            return reply;
        }
        catch (ModelError e) { failure=e; throw; }
        finally
        {
            Settle(route,id,fingerprint,keyRevision,sent,failure);
            lock (gate) inFlight.Remove(tracker.Task);
            tracker.TrySetResult();
        }
    }

    private async Task<Completion> DeliverAsync(WireCall call,long keyRevision,Turn turn,Action<string> display,CancellationToken token)
    {
        void RequireFallbackRetry()
        {
            Require(call.Route,keyRevision);
            token.ThrowIfCancellationRequested();
            if (turn.CacheRetryWatermark is not { } watermark ||
                !Longe.Agent.Core.Ports.SensitivityPolicy.AllowsEgress(watermark,
                    Longe.Agent.Memory.DesktopEgressTrustMapper.ResolveForProfile(call.Route)))
                throw new DeskError("WATERMARK_EXCEEDED");
        }

        // Never start a request already known to violate its bound transport ceiling (#227).
        if (turn.CacheRetryWatermark.HasValue) RequireFallbackRetry();

        var dropped=new HashSet<RefusedFieldKind>(refusedFields.GetDropped(call.Route.Route,call.Route.Fingerprint,call.WireModel));
        var locks=BuildExplicitLocks(call.Route.ExplicitCompat(call.Model.Id));
        // #282. Aliases can share a wire model while requiring different compat settings.
        dropped.RemoveWhere(locks.IsLocked);
        var baseUrl=call.Route.EffectiveBaseUrl();
        var messages=call.Route.Api==Protocols.Messages;

        void RememberRefused(IReadOnlyCollection<RefusedFieldKind> newlyDropped)
        {
            lock (gate)
            {
                RequireFallbackRetry();
                if (!IsClosed && settings.Profiles.TryGetValue(call.Route.Route,out var live) &&
                    live.Fingerprint==call.Route.Fingerprint)
                    refusedFields.Record(call.Route.Route,call.Route.Fingerprint,call.Model.Id,call.WireModel,newlyDropped);
            }
        }

        // #282 / #227: Compatible fallback retries up to 4 rounds inside DeliverAsync so it neither increments
        // Health.Failures nor emits attemptFailed; SSE first-event fallback strictly requires !emitted (R-9).
        for (var retry=0;;retry++)
        {
            // A fallback is a new physical send. Recheck route and key before resolving credentials and again at dispatch.
            if (retry>0) RequireFallbackRetry();
            else Require(call.Route,keyRevision);
            var payload=messages
                ? AnthropicMessagesWire.SerializeWithInfo(call,turn,dropped)
                : ChatCompletionsWire.SerializeWithInfo(call,turn,dropped);
            var canFallback=retry<RefusedFieldFallback.MaxRetries;
            var context=new RefusedFieldContext(payload.SentFields,locks);
            using var request=Request(HttpMethod.Post,call.Route,messages ? AnthropicMessagesWire.Path(baseUrl) : ChatCompletionsWire.Path(baseUrl),turn.Session);
            request.Headers.Accept.ParseAdd("text/event-stream");
            request.Content=new ByteArrayContent(payload.Bytes);
            request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            using var headerCts=CancellationTokenSource.CreateLinkedTokenSource(token,stop.Token);
            // D-108. Drain queued callbacks before disposing their cancellation source.
            await using var headerTimer=clock.CreateTimer(static s=>((CancellationTokenSource)s!).Cancel(),headerCts,
                TimeSpan.FromSeconds(300),Timeout.InfiniteTimeSpan);
            HttpResponseMessage response;
            try
            {
                Task<HttpResponseMessage> dispatch;
                // R-11. A compatibility retry never passes through AgentDesk.BeginAsync again.
                // Check the library outside the provider lock and never hold its lock across HTTP.
                if (turn.SkillDataLink is { } expected && app.LibrarySource?.Current()!=expected)
                    throw new DeskError("REVOKED");
                lock (gate)
                {
                    if (retry>0) RequireFallbackRetry();
                    else Require(call.Route,keyRevision);
                    headerCts.Token.ThrowIfCancellationRequested();
                    dispatch=http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,headerCts.Token);
                }
                response=await dispatch.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && !stop.IsCancellationRequested) { throw new ModelError("TIMEOUT",true); }
            catch (HttpRequestException hre)
            {
                var classified=ProviderErrorClass.ClassifyException(hre);
                if (classified.Code=="UNREACHABLE")
                {
                    var error=new ModelError("UNREACHABLE",settled:true,
                        detail:"连不上这个地址，请核对「模型提供方」中的服务地址，或确认本机服务已启动。");
                    error.Data[BeforeTransport]=true;
                    throw error;
                }
                throw new ModelError("TRANSPORT",true);
            }
            using (response)
            {
                // D-112, R-8 (#302). Extract sanitized provider ids immediately on response headers before
                // status validation or body streaming so errors, disconnects, and cancellations preserve them.
                var ids=ProviderResponseIds.Extract(call.Route,response);
                turn.OnResponseIds?.Invoke(ids.RequestId,ids.TraceId);
                var refused=await CheckResponseAsync(response,headerCts.Token,canFallback ? context : null,ids).ConfigureAwait(false);
                if (refused is { Count:>0 })
                {
                    var newlyDropped=new List<RefusedFieldKind>();
                    foreach (var field in refused)
                        if (dropped.Add(field)) newlyDropped.Add(field);
                    if (newlyDropped.Count>0 && canFallback)
                    {
                        RememberRefused(newlyDropped);
                        turn.OnResponseIds?.Invoke(null,null);
                        continue;
                    }
                    throw new ModelError("MODEL_ERROR",false);
                }
                if (!string.Equals(response.Content.Headers.ContentType?.MediaType,"text/event-stream",StringComparison.OrdinalIgnoreCase))
                    throw new ModelError("BAD_STREAM",providerRequestId:ids.RequestId,providerTraceId:ids.TraceId);
                headerTimer.Change(Timeout.InfiniteTimeSpan,Timeout.InfiniteTimeSpan);

                // D-108 (#273, #274): per-chunk inactivity watchdog (60s base, 4x reasoning, 30s keepalive dead-socket,
                // 60m whole-stream backstop, local stall attribution) and streaming degeneration guards.
                var guards=CurrentGuards();
                var isReasoning=StreamWatchdogPolicy.IsReasoningRequest(call.Model.ReasoningEfforts.Count,call.Effort);
                var watchdogOptions=StreamWatchdogPolicy.FromSettings(guards,isReasoning,clock,stallMonitor);
                if (StreamTimeout is { } overrideCap)
                    watchdogOptions=watchdogOptions with { AbsoluteTimeout=overrideCap };
                using var watchdog=new StreamInactivityWatchdog(watchdogOptions,token,stop.Token);
                watchdog.Start();
                // R-9. Reasoning and tool fragments are never shown, yet the provider has spent tokens on them.
                // Once any of it arrived the outcome is unknown, so nothing is sent again by itself.
                var emitted=false;
                void Generated()=>emitted=true;
                Func<string?,string,IReadOnlyList<RefusedFieldKind>?>? sseDetector=canFallback
                    ? (eventType,data)=>emitted ? null : RefusedFieldFallback.DetectSseErrorRefusal(eventType,data,context).Fields
                    : null;
                try
                {
                    await using var body=await response.Content.ReadAsStreamAsync(watchdog.Token).ConfigureAwait(false);
                    var reply=messages
                        ? await AnthropicMessagesWire.ReadAsync(body,display,watchdog.Token,Generated,sseDetector,
                            watchdog.OnDataFrame,watchdog.OnKeepalive,guards,clock).ConfigureAwait(false)
                        : await ChatCompletionsWire.ReadAsync(body,display,watchdog.Token,Generated,sseDetector,turn.Tools,
                            watchdog.OnDataFrame,watchdog.OnKeepalive,guards,clock).ConfigureAwait(false);
                    var stallMs=watchdog.TotalLocalStallMs;
                    return reply with {
                        LocalStallMs=stallMs>0 ? stallMs : null,
                        ProviderRequestId=ids.RequestId,
                        ProviderTraceId=ids.TraceId
                    };
                }
                catch (RefusedFieldSignal signal) when (!emitted && canFallback)
                {
                    var newlyDropped=new List<RefusedFieldKind>();
                    foreach (var field in signal.Fields)
                        if (dropped.Add(field)) newlyDropped.Add(field);
                    if (newlyDropped.Count==0) throw new ModelError("MODEL_ERROR",false);
                    RememberRefused(newlyDropped);
                    turn.OnResponseIds?.Invoke(null,null);
                    continue;
                }
                catch (ModelError err) when (emitted && err.Settled &&
                    err.Code is "SERVER" or "RATE_LIMIT" or "AUTH" or "FORBIDDEN" or "MODEL_ERROR")
                {
                    // R-9 covers SSE error events. A completed max_tokens stop remains settled for #300.
                    throw err.WithProviderIds(ids.RequestId,ids.TraceId,settled:false);
                }
                catch (ModelError err) when (ids.Any && (err.ProviderRequestId==null || err.ProviderTraceId==null))
                {
                    throw err.WithProviderIds(ids.RequestId,ids.TraceId);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && !stop.IsCancellationRequested)
                {
                    if (watchdog.FiredResult is { } fired)
                    {
                        long? stallMs=fired.LocalStallMs>0 ? fired.LocalStallMs : null;
                        if (fired.Kind==StreamTimeoutKind.AbsoluteCap)
                        {
                            var mins=Math.Max(1,(int)Math.Round(fired.Threshold.TotalMinutes));
                            throw new ModelError("TIMEOUT",!emitted,
                                detail:$"单次流式回复已达 {mins} 分钟后备上限，已停下。",
                                localStall:false,localStallMs:stallMs,
                                providerRequestId:ids.RequestId,providerTraceId:ids.TraceId);
                        }
                        var secs=Math.Max(1,(int)Math.Round(fired.Threshold.TotalSeconds));
                        var detail=fired.Kind==StreamTimeoutKind.KeepaliveDead
                            ? $"连接保活中断，已 {secs} 秒没有收到任何数据，已停下。"
                            : fired.LocalStall
                                ? $"已 {secs} 秒没有收到数据（期间本机阻塞约 {Math.Max(1,(int)Math.Round(fired.LocalStallMs/1000.0))} 秒），已停下。"
                                : $"已 {secs} 秒没有收到数据，已停下。";
                        throw new ModelError("STREAM_IDLE",!emitted,detail:detail,idleSeconds:secs,
                            localStall:fired.LocalStall,localStallMs:stallMs,
                            providerRequestId:ids.RequestId,providerTraceId:ids.TraceId);
                    }
                    throw new ModelError("TIMEOUT",!emitted,providerRequestId:ids.RequestId,providerTraceId:ids.TraceId);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException)
                {
                    throw new ModelError("TRANSPORT",!emitted,providerRequestId:ids.RequestId,providerTraceId:ids.TraceId);
                }
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Task[] pending;
        TaskCompletionSource gateTcs;
        Task toAwait;
        lock (gate)
        {
            if (disposeTask!=null) return new(disposeTask);
            lifecycle=HubLifecycle.Disposing;
            stop.Cancel();
            pending=[..probes,..inFlight];
            gateTcs=new(TaskCreationOptions.RunContinuationsAsynchronously);
            toAwait=disposeTask=gateTcs.Task;
        }
        _=DrainDisposeAsync(pending,gateTcs);
        return new(toAwait);
    }

    private async Task DrainDisposeAsync(Task[] pending,TaskCompletionSource gateTcs)
    {
        try
        {
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            finally
            {
                http.Dispose();
                stop.Dispose();
                lock (gate) lifecycle=HubLifecycle.Disposed;
            }
        }
        finally { gateTcs.TrySetResult(); }
    }
}

/// <summary>One catalogue model on one route, as the task driver sees it.</summary>
internal sealed class RouteModel(ProviderHub hub,ProviderProfile route,ModelDescriptor model,long keyRevision,
    string? effort=null) : IModel
{
    // D-111 (#299), R-10. Declared output ceiling O = min(MaxOutputTokens, 65536, W) (no W/2 cut);
    // per-request max_tokens is dynamically clamped in ContextBudgetCore.EvaluateBudget.
    private int DeclaredCeiling=>ContextBudgetCore.DeclaredCeiling(model.ContextTokens,model.MaxOutputTokens);
    private int EffectiveMaxInput=>ContextBudgetCore.EffectiveMaxInput(model.ContextTokens,model.MaxOutputTokens);
    internal string Id=>route.Route+"/"+model.Id;
    internal string Route=>route.Route;
    internal ProviderProfile RouteProfile=>route;
    internal string RouteFingerprint=>route.Fingerprint;
    internal long KeyRevision=>keyRevision;
    internal string ModelId=>model.Id;
    internal string ProviderLabel=>route.Label;
    internal ModelDescriptor Descriptor=>model;
    internal string KeyState=>hub.KeyState(route);
    internal bool Disabled=>hub.IsDisabled(this);
    internal bool Suspended=>hub.IsSuspended(this);
    internal bool Visible=>hub.IsVisible(this);
    internal bool ConfiguredEffort(string level)=>ModelCatalog.ConfiguredCatalog(route)
        .Any(m=>m.Id==model.Id && m.ReasoningEfforts.Contains(level));
    internal bool SupportsEffort(string level)=>model.ReasoningEfforts.Contains(level);
    /// <summary>The conversation's level, then the saved default for this model, then the model's own.</summary>
    internal string? Effort=>effort switch
    {
        null=>hub.EffortFor(Id,model),
        ""=>model.DefaultReasoningEffort,
        _=>ModelCatalog.EffectiveEffort(route,model,effort) ?? model.DefaultReasoningEffort
    };

    public ModelProfile Profile=>new(Id,model.Name+" · "+route.Label,route.Label+" · "+route.EffectiveBaseUrl().AbsoluteUri,
        true,model.ContextTokens,DeclaredCeiling,true,EffectiveMaxInput,true,
        model.InputModalities.Contains("image"),
        ProtocolId:route.Api==Protocols.Messages ? "anthropic-messages-sse" : "openai-chat-completions-sse",
        ProviderId:route.Route,
        AdapterBuild:route.Kind.ToString().ToLowerInvariant()+"-1.0",
        MaxImageDimension:ModelCatalog.EffectiveMaxImageDimension(route,model),
        DynamicOutputCeiling:true);
    public bool AllowRetry=>route.MaxRetries>0;
    public int MaxRetries=>route.MaxRetries;
    public void Check(string session,string? task)=>hub.Require(route,keyRevision);
    public void Preflight(Turn turn)
    {
        // D-114 (#304): Defense-in-depth invariant — never dispatch an image exceeding this route's single-side limit.
        var limit=Profile.MaxImageDimension;
        if (limit<=0) return;
        foreach (var f in turn.Messages.SelectMany(m=>m.Files ?? []))
        {
            if (f.Data is not {Length:>0} data) continue;
            var (width,height)=Attachments.Measure(data);
            if (Math.Max(width,height)>limit)
                throw new DeskError("IMAGE_DIMENSION_LIMIT",
                    Attachments.DimensionLimitMessage(f.Stamp.Name,width,height,Profile.Label,limit));
        }
    }

    internal WireCall Call(int? maxTokensOverride=null)=>new(route,model,ModelCatalog.WireId(route,model.Id),route.ResolveCompat(model.Id),
        Effort,maxTokensOverride ?? DeclaredCeiling);

    public int Measure(Turn turn)=>Estimate(turn).Input;

    // R-10. Fingerprint exactly what the adapter counted, including the tool schemas and system head.
    internal (int Input,byte[] Payload) Estimate(Turn turn)
    {
        (turn,var images)=Attachments.Outline(turn);
        var payload=route.Api==Protocols.Messages ? AnthropicMessagesWire.Serialize(Call(),turn) :
            ChatCompletionsWire.Serialize(Call(),turn);
        return (checked(GoModel.EstimateTokens(payload,turn)+images),payload);
    }

    // R-23. One shell line, no tools, no conversation, no reasoning and no retry. R-8: the consent
    // stands in for a conversation where the provider needs a stable id. Enabling again or restarting changes it.
    internal Task<Completion> SuggestAsync(string grant,string line,int tokens,CancellationToken token)=>
        hub.SendAsync(Call(Math.Min(tokens,DeclaredCeiling)) with {Effort="off"},keyRevision,
            new(grant,"","",Stage.Answer,line,[new("user",ShellContinuation.Prompt(line))],[],null,[]),_=>{},token);

    public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
    {
        // D-111 (#299): send per-request clamped max_tokens computed by ContextBudgetCore.
        int maxTokens;
        if (turn.EffectiveMaxTokens is >0 and var overridden)
        {
            maxTokens=Math.Min(overridden,DeclaredCeiling);
        }
        else
        {
            var budget=ContextBudgetCore.EvaluateBudget(model.ContextTokens,model.MaxOutputTokens,Measure(turn));
            maxTokens=budget.Fits ? budget.EffectiveMaxTokens : DeclaredCeiling;
        }
        return hub.SendAsync(Call(maxTokens),keyRevision,turn,onText,token);
    }
}
