using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.LocalStorage;

namespace Longe.Agent;

internal sealed record ProviderAction(string Action,string? Route=null,JsonElement? Profile=null,string? Secret=null,
    string? Provider=null,string? Model=null,string? ReasoningEffort=null,string[]? Models=null);

/// <summary>
/// D-30. The multi-provider directory: longe-legacy's llm-multi row (route table, templates,
/// model discovery) with DSH's agent-default-model. The owner surface edits it; tasks only resolve
/// a route and model from it. Keys stay in the device secret store, one entry per route (R-8).
/// Opening the settings never unlocks the keychain: only sending, discovery and saving do.
/// </summary>
internal sealed class ProviderHub : IAsyncDisposable
{
    private readonly DeskBinding app;
    private readonly string folder;
    private readonly Func<string,IDeviceSecret> vault;
    private readonly bool vaultAvailable;
    private readonly HttpClient http;
    private readonly object gate=new();
    private readonly CancellationTokenSource stop=new();
    private readonly Dictionary<string,(string State,string[] Models,string? Issue)> discovered=new(StringComparer.Ordinal);
    private readonly Dictionary<string,long> keyRevisions=new(StringComparer.Ordinal);
    private readonly HashSet<Task> probes=[];
    private ProviderSettings settings=ProviderSettings.Empty;
    private HashSet<string> keys=new(StringComparer.Ordinal);
    private string? issue,rejected;
    private bool closed;

    private string SettingsFile=>Path.Combine(folder,"providers.json");
    private string KeysFile=>Path.Combine(folder,"provider-keys.json");

    internal ProviderHub(DeskBinding binding,Func<string,IDeviceSecret>? secrets=null)
    {
        app=binding;
        folder=Path.Combine(Wire.Absolute(app.Store),"connection");
        IDeviceSecret Make(string route)
        {
            var partition=Wire.Digest(new {app.Identity,folder,provider=route});
            return OperatingSystem.IsLinux() ? new LinuxSecretService(partition) : new DeviceKeychain(partition);
        }
        vault=secrets ?? Make;
        vaultAvailable=secrets!=null || vault("probe").Available;
        http=new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect=false,UseCookies=false,UseProxy=false,MaxResponseHeadersLength=64,
            ConnectTimeout=TimeSpan.FromSeconds(15),PooledConnectionLifetime=TimeSpan.FromMinutes(2),
            AutomaticDecompression=DecompressionMethods.None
        }) { Timeout=Timeout.InfiniteTimeSpan };
        Load();
    }

    private void Load()
    {
        try
        {
            if (LocalPathProbe.InspectKind(SettingsFile)!=null) settings=ProviderSettings.Parse(Wire.Read(SettingsFile,4*1024*1024));
            if (LocalPathProbe.InspectKind(KeysFile)!=null)
                keys=new(JsonSerializer.Deserialize<string[]>(Wire.Read(KeysFile,64*1024),Wire.Json) ?? [],StringComparer.Ordinal);
        }
        catch (Exception e) when (e is ProviderSettingsException or JsonException or DeskError or IOException or
            InvalidOperationException or FormatException)
        {
            // A damaged settings file never falls back to another destination. Owners fix or replace it.
            settings=ProviderSettings.Empty;
            issue=e is ProviderSettingsException ? e.Message : "设置文件无法读取。";
        }
    }

    private void Persist(ProviderSettings next)
    {
        OwnerOnlyPath.EnsureDirectory(folder);
        Wire.Write(SettingsFile,next.Serialize());
        settings=next;
        issue=null;
    }

    private void PersistKeys()
    {
        OwnerOnlyPath.EnsureDirectory(folder);
        Wire.Write(KeysFile,JsonSerializer.SerializeToUtf8Bytes(keys.Order(StringComparer.Ordinal).ToArray(),Wire.Json));
    }

    internal ModelSelection? Default { get { lock (gate) return settings.Default; } }
    internal bool HasProviders { get { lock (gate) return settings.Profiles.Count>0; } }

    private long KeyRevisionOf(string route)=>keyRevisions.TryGetValue(route,out var v) ? v : 0;

    internal string KeyState(ProviderProfile p)
    {
        lock (gate) return keys.Contains(p.Route) ? "saved" : Keyless(p) ? "none" : "missing";
    }

    internal IEnumerable<IModel> Models()
    {
        lock (gate)
            return settings.Profiles.Values.SelectMany(p=>ModelCatalog.CatalogFor(p)
                .Select(m=>(IModel)new RouteModel(this,p,m,KeyRevisionOf(p.Route)))).ToArray();
    }

    internal IModel? Find(string id)
    {
        var slash=id.IndexOf('/');
        if (slash<=0) return null;
        lock (gate)
        {
            if (!settings.Profiles.TryGetValue(id[..slash],out var profile)) return null;
            var model=ModelCatalog.Resolve(profile,id[(slash+1)..]);
            return model==null ? null : new RouteModel(this,profile,model,KeyRevisionOf(profile.Route));
        }
    }

    private static bool Keyless(ProviderProfile p)=>p.EffectiveBaseUrl().IsLoopback ||
        ProviderTemplates.Find(p.Template) is {RequiresApiKey:false};

    /// <summary>Cheap admission: no keychain access, only the saved-key marker.</summary>
    internal void Require(ProviderProfile profile,long keyRevision)
    {
        lock (gate)
        {
            if (closed) throw new DeskError("DENIED");
            // Editing this route (address, protocol, models) or changing its key revokes tasks bound to the old one.
            if (!settings.Profiles.TryGetValue(profile.Route,out var live) || live.Fingerprint!=profile.Fingerprint ||
                KeyRevisionOf(profile.Route)!=keyRevision)
                throw new DeskError("REVOKED");
            if (!keys.Contains(profile.Route) && !Keyless(profile)) throw new DeskError("NO_CREDENTIAL");
        }
    }

    internal string? EffortFor(string id,ModelDescriptor model)
    {
        var selected=Default;
        var effort=selected?.Id==id ? selected.ReasoningEffort ?? model.DefaultReasoningEffort : model.DefaultReasoningEffort;
        return effort!=null && model.ReasoningEfforts.Contains(effort) ? effort : null;
    }

    public object Describe()
    {
        lock (gate)
        {
            return new
            {
                available=vaultAvailable,issue,rejected,
                @default=settings.Default==null ? null : new {settings.Default.Provider,settings.Default.Model,
                    settings.Default.ReasoningEffort,id=settings.Default.Id},
                providers=settings.Profiles.Values.Select(p=>
                {
                    var tmpl=p.Template==null ? null : ProviderTemplates.Find(p.Template);
                    return new
                    {
                        route=p.Route,label=p.Label,displayName=p.DisplayName,kind=ProviderDefaults.NameOf(p.Kind),api=p.Api,
                        baseUrl=p.EffectiveBaseUrl().AbsoluteUri,defaultBaseUrl=tmpl?.BaseUrl ?? ProviderDefaults.BaseUrlFor(p.Kind),
                        baseUrlEditable=p.Template==null || tmpl is {BaseUrlEditable:true} or {NeedsBaseUrl:true},
                        maxRetries=p.MaxRetries,template=p.Template,
                        hasCustomModels=p.Models!=null,
                        hasCatalogDefault=tmpl is {Models.Count:>0} || ModelCatalog.CatalogFor(p.Kind) is {Count:>0},
                        key=keys.Contains(p.Route) ? "saved" : Keyless(p) ? "none" : "missing",
                        profile=settings.Providers[p.Route]?.DeepClone(),
                        discovery=discovered.TryGetValue(p.Route,out var d) ? new {state=d.State,models=d.Models,issue=d.Issue} : null,
                        models=ModelCatalog.CatalogFor(p).Select(m=>new
                        {
                            id=p.Route+"/"+m.Id,model=m.Id,m.Name,m.Description,contextWindow=m.ContextTokens,
                            maxTokens=m.MaxOutputTokens,input=m.InputModalities,reasoningEfforts=m.ReasoningEfforts,
                            defaultReasoningEffort=m.DefaultReasoningEffort,m.Recommended
                        })
                    };
                }),
                templates=ProviderTemplates.All.Select(t=>new
                {
                    t.Id,t.Name,t.Api,baseUrl=t.BaseUrl,t.NeedsBaseUrl,t.BaseUrlEditable,t.RequiresApiKey,t.DocsUrl,t.RegionHint,
                    models=t.Models.Count,added=settings.Profiles.ContainsKey(t.Id)
                }),
                kinds=ProviderDefaults.All.Select(k=>new
                {
                    id=ProviderDefaults.NameOf(k),name=ProviderDefaults.DisplayNameOf(k,"OpenAI Compatible"),
                    api=ProviderDefaults.ApiOf(k),baseUrl=ProviderDefaults.BaseUrlFor(k),
                    added=settings.Profiles.ContainsKey(ProviderDefaults.NameOf(k))
                })
            };
        }
    }

    public object Update(JsonElement input)
    {
        var request=input.Input<ProviderAction>();
        lock (gate)
        {
            if (closed) throw new DeskError("DENIED");
            try
            {
                var route=request.Route;
                switch (request.Action)
                {
                    case "save":
                        if (route==null || request.Profile is not {ValueKind:JsonValueKind.Object} raw) throw new DeskError("BAD_INPUT");
                        Persist(settings.With(route,JsonNode.Parse(raw.GetRawText()) as JsonObject));
                        break;
                    case "remove":
                        Known(route);
                        if (keys.Remove(route!)) { vault(route!).Clear(); PersistKeys(); }
                        keyRevisions[route!]=KeyRevisionOf(route!)+1;
                        discovered.Remove(route!);
                        Persist(settings.With(route!,null));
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
                            vault(route!).Save(value);
                        }
                        finally { CryptographicOperations.ZeroMemory(value); }
                        keys.Add(route!);
                        keyRevisions[route!]=KeyRevisionOf(route!)+1;
                        PersistKeys();
                        break;
                    }
                    case "clearKey":
                        Known(route);
                        vault(route!).Clear();
                        keys.Remove(route!);
                        keyRevisions[route!]=KeyRevisionOf(route!)+1;
                        PersistKeys();
                        break;
                    case "default":
                        Remember(request.Provider,request.Model,request.ReasoningEffort);
                        break;
                    case "models":
                    {
                        var profile=Known(route);
                        var current=ModelCatalog.CatalogFor(profile);
                        var known=current.Concat(ProviderTemplates.Find(profile.Template)?.Models ?? [])
                            .Concat(ModelCatalog.CatalogFor(profile.Kind) ?? []).GroupBy(m=>m.Id).ToDictionary(g=>g.Key,g=>g.First());
                        var wanted=(request.Models ?? throw new DeskError("BAD_INPUT")).Distinct().ToArray();
                        if (wanted.Length>ProviderSettings.MaxModels || wanted.Any(id=>id.Length is 0 or >256))
                            throw new DeskError("BAD_INPUT");
                        var node=(JsonObject)settings.Providers[route!]!.DeepClone();
                        node["models"]=new JsonArray(wanted.Select(id=>(JsonNode)Entry(known.GetValueOrDefault(id),id)).ToArray());
                        Persist(settings.With(route!,node));
                        discovered.Remove(route!);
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
                    case "dismissDiscovery":
                        Known(route);
                        discovered.Remove(route!);
                        break;
                    case "discover":
                    {
                        var profile=Known(route);
                        if (discovered.TryGetValue(route!,out var d) && d.State=="running") throw new DeskError("BUSY");
                        discovered[route!]=("running",[],null);
                        var probe=Task.Run(()=>DiscoverAsync(profile,stop.Token));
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
            return Describe();
        }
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
        if (m.Recommended) node["recommended"]=true;
        return node;
    }

    private ProviderProfile Known(string? route)=>route!=null && settings.Profiles.TryGetValue(route,out var p) ? p :
        throw new DeskError("BAD_INPUT");

    /// <summary>DSH selectModel: a confirmed choice also becomes the default for the next session.</summary>
    internal void Remember(string? provider,string? model,string? effort)
    {
        lock (gate)
        {
            if (provider==null || model==null) { Persist(settings.WithDefault(null)); return; }
            var descriptor=ModelCatalog.Resolve(Known(provider),model) ?? throw new DeskError("MODEL");
            if (effort!=null && !descriptor.ReasoningEfforts.Contains(effort)) throw new DeskError("UNSUPPORTED");
            var next=new ModelSelection(provider,model,effort);
            if (next!=settings.Default) Persist(settings.WithDefault(next));
        }
    }

    internal void Remember(string id)
    {
        var slash=id.IndexOf('/');
        if (slash<=0) return;
        var keep=Default is { } d && d.Id==id ? d.ReasoningEffort : null;
        Remember(id[..slash],id[(slash+1)..],keep);
    }

    private HttpRequestMessage Request(HttpMethod method,ProviderProfile profile,string url)
    {
        var message=new HttpRequestMessage(method,url);
        if (!profile.Headers.ContainsKey("User-Agent"))
            message.Headers.UserAgent.ParseAdd("Longe/"+(typeof(ProviderHub).Assembly.GetName().Version?.ToString() ?? "1.0"));
        foreach (var (name,value) in profile.Headers) message.Headers.TryAddWithoutValidation(name,value);
        var anthropic=profile.Api==Protocols.Messages;
        if (anthropic && !profile.Headers.ContainsKey("anthropic-version"))
            message.Headers.Add("anthropic-version","2023-06-01");
        bool saved;
        lock (gate) saved=keys.Contains(profile.Route);
        if (!saved)
        {
            if (!Keyless(profile)) throw new DeskError("NO_CREDENTIAL");
            return message;
        }
        var bytes=vault(profile.Route).Resolve();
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

    private static void CheckResponse(HttpResponseMessage response)
    {
        if (response.StatusCode==HttpStatusCode.OK) return;
        var status=(int)response.StatusCode;
        var code=status switch
        {
            401=>"AUTH",403=>"FORBIDDEN",404=>"MODEL",408=>"TIMEOUT",429=>"RATE_LIMIT",>=300 and <400=>"REDIRECT",
            >=500=>"SERVER",_=>"MODEL_ERROR"
        };
        var delay=response.Headers.RetryAfter;
        var after=delay?.Delta ?? delay?.Date-DateTimeOffset.UtcNow;
        // The provider rejected the request before generating anything (DSH normal retry classes).
        throw new ModelError(code,code is "RATE_LIMIT" or "SERVER" or "TIMEOUT",after);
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

    private static string[] ParseDiscoveredIds(JsonElement root)
    {
        JsonElement list;
        if (root.ValueKind==JsonValueKind.Array) list=root;
        else if (root.ValueKind==JsonValueKind.Object && root.TryGetProperty("data",out var data) && data.ValueKind==JsonValueKind.Array)
            list=data;
        else if (root.ValueKind==JsonValueKind.Object && root.TryGetProperty("models",out var models) && models.ValueKind==JsonValueKind.Array)
            list=models;
        else throw new ModelError("MODEL_ERROR");
        var ids=new List<string>();
        foreach (var row in list.EnumerateArray())
        {
            string? id=row.ValueKind==JsonValueKind.String ? row.GetString() :
                row.ValueKind==JsonValueKind.Object && row.TryGetProperty("id",out var p) && p.ValueKind==JsonValueKind.String ?
                p.GetString() : null;
            if (id is {Length:>0 and <=256}) ids.Add(id);
        }
        return ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(ProviderSettings.MaxModels).ToArray();
    }

    private async Task DiscoverAsync(ProviderProfile profile,CancellationToken token)
    {
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var request=Request(HttpMethod.Get,profile,DiscoveryUrl(profile));
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false);
            CheckResponse(response);
            await response.Content.LoadIntoBufferAsync(2*1024*1024,timeout.Token).ConfigureAwait(false);
            using var doc=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false),
                new JsonDocumentOptions {MaxDepth=32});
            var ids=ParseDiscoveredIds(doc.RootElement);
            lock (gate) if (!closed) discovered[profile.Route]=("done",ids,null);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            lock (gate)
                if (!closed) discovered[profile.Route]=("failed",[],e switch
                {
                    ModelError m=>m.Code, DeskError d=>d.Code, JsonException=>"MODEL_ERROR",
                    OperationCanceledException=>"TIMEOUT", _=>"TRANSPORT"
                });
        }
    }

    internal async Task<Completion> SendAsync(WireCall call,long keyRevision,Turn turn,Action<string> display,CancellationToken token)
    {
        Require(call.Route,keyRevision);
        var baseUrl=call.Route.EffectiveBaseUrl();
        var messages=call.Route.Api==Protocols.Messages;
        var payload=messages ? AnthropicMessagesWire.Serialize(call,turn) : ChatCompletionsWire.Serialize(call,turn);
        using var request=Request(HttpMethod.Post,call.Route,messages ? AnthropicMessagesWire.Path(baseUrl) : ChatCompletionsWire.Path(baseUrl));
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Content=new ByteArrayContent(payload);
        request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token,stop.Token);
        // Legacy ProviderProfile: 300 s to the first header; the whole stream is bounded as well.
        timeout.CancelAfter(TimeSpan.FromSeconds(300));
        HttpResponseMessage response;
        try { response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !stop.IsCancellationRequested) { throw new ModelError("TIMEOUT",true); }
        catch (HttpRequestException) { throw new ModelError("TRANSPORT",true); }
        using (response)
        {
            CheckResponse(response);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType,"text/event-stream",StringComparison.OrdinalIgnoreCase))
                throw new ModelError("BAD_STREAM");
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            try
            {
                await using var body=await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                return messages ? await AnthropicMessagesWire.ReadAsync(body,display,timeout.Token).ConfigureAwait(false) :
                    await ChatCompletionsWire.ReadAsync(body,display,timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && !stop.IsCancellationRequested) { throw new ModelError("TIMEOUT"); }
            catch (Exception ex) when (ex is IOException or HttpRequestException) { throw new ModelError("TRANSPORT"); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (gate) { closed=true; stop.Cancel(); pending=probes.ToArray(); }
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        finally { http.Dispose(); stop.Dispose(); }
    }
}

/// <summary>One catalogue model on one route, as the task driver sees it.</summary>
internal sealed class RouteModel(ProviderHub hub,ProviderProfile route,ModelDescriptor model,long keyRevision) : IModel
{
    // Reserve the model's declared output, capped so a mis-declared catalogue cannot demand more than
    // the provider accepts; the task driver also needs this to fit beside the input (Fits).
    private int Reserve=>Math.Max(1,Math.Min(model.MaxOutputTokens,Math.Min(65_536,model.ContextTokens/2)));
    internal string Id=>route.Route+"/"+model.Id;
    internal string Route=>route.Route;
    internal string ModelId=>model.Id;
    internal string ProviderLabel=>route.Label;
    internal ModelDescriptor Descriptor=>model;
    internal string KeyState=>hub.KeyState(route);
    internal bool SupportsEffort(string effort)=>model.ReasoningEfforts.Contains(effort);

    public ModelProfile Profile=>new(Id,model.Name+" · "+route.Label,route.Label+" · "+route.EffectiveBaseUrl().AbsoluteUri,
        true,model.ContextTokens,Reserve,true,Math.Max(0,model.ContextTokens-Reserve),true);
    public bool AllowRetry=>route.MaxRetries>0;
    public int MaxRetries=>route.MaxRetries;
    public void Check(string session,string? task)=>hub.Require(route,keyRevision);

    internal WireCall Call()=>new(route,model,ModelCatalog.WireId(route,model.Id),route.ResolveCompat(model.Id),
        hub.EffortFor(Id,model),Reserve);

    public int Measure(Turn turn)
    {
        var payload=route.Api==Protocols.Messages ? AnthropicMessagesWire.Serialize(Call(),turn) :
            ChatCompletionsWire.Serialize(Call(),turn);
        return GoModel.UpperBound(payload,turn);
    }

    // R-23. One shell line, no tools, no conversation, no reasoning and no retry.
    internal Task<Completion> SuggestAsync(string line,int tokens,CancellationToken token)=>
        hub.SendAsync(Call() with {Effort="off",MaxTokens=Math.Min(tokens,Reserve)},keyRevision,
            new("","","",Stage.Answer,line,[new("user",ShellContinuation.Prompt(line))],[],null,[]),_=>{},token);

    public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)=>
        hub.SendAsync(Call(),keyRevision,turn,onText,token);
}
