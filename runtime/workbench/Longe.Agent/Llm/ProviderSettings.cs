using System.Text.Json;
using System.Text.Json.Nodes;

namespace Longe.Agent;

/// <summary>
/// What a new conversation starts with (DSH agent-default-model, legacy ModelSelection). An empty
/// provider means a model group (D-35).
/// </summary>
internal sealed record ModelSelection(string Provider,string Model,string? ReasoningEffort=null)
{
    public string Id=>Provider.Length==0 ? ModelGroup.Prefix+Model : Provider+"/"+Model;
}

/// <summary>
/// D-30. The <c>providers</c> table of longe-legacy's llm-multi row and DSH's llm-pi-ai row, plus
/// the agent-default-model selection, kept in one owner-only file. Profile keys follow legacy
/// <c>MultiProviderPlugin.ProfileKeys</c> minus every credential field: keys live only in
/// the device secret store (R-8).
/// </summary>
internal sealed class ProviderSettings
{
    internal const int MaxRoutes=32, MaxModels=512;
    private static readonly string[] ProfileKeys=["kind","displayName","api","baseUrl","baseURL","headers","models",
        "modelMap","defaultMaxOutputTokens","defaultContextWindow","defaultMaxImageDimension","compat","modelCompat","retryPolicy",
        "suspended","disabledModels","modelVisibility","egressTrustLevel"];
    private static readonly string[] ModelKeys=["id","name","description","contextWindow","maxTokens",
        "inputModalities","input","reasoningEfforts","defaultReasoningEffort","recommended","defaultEnabled","maxImageDimension"];
    private static readonly string[] TemplateModelKeys=[..ModelKeys,"compat"];
    private static readonly string[] CredentialKeys=["apiKey","apiKeyEnv","credentialId","credentialRecordKey","key","token"];

    internal JsonObject Providers { get; }
    internal ModelSelection? Default { get; }
    internal IReadOnlyDictionary<string,ProviderProfile> Profiles { get; }
    internal IReadOnlyList<ModelGroup> Groups { get; }

    private ProviderSettings(JsonObject providers,ModelSelection? selection,IReadOnlyList<ModelGroup> groups,bool legacyVisibility=false)
    {
        if (groups.Count>ModelGroup.MaxGroups) throw Invalid("智能路由最多 "+ModelGroup.MaxGroups+" 条");
        if (groups.Select(g=>g.Id).Distinct().Count()!=groups.Count) throw Invalid("group id is used twice");
        if (providers.Count>MaxRoutes) throw Invalid("too many providers");
        var profiles=new Dictionary<string,ProviderProfile>(StringComparer.Ordinal);
        foreach (var (route,node) in providers)
        {
            if (!ValidRoute(route)) throw Invalid("route id "+route+" must be lowercase letters, digits and dashes");
            using var doc=JsonDocument.Parse(node?.ToJsonString() ?? "null");
            profiles.Add(route,ParseProfile(route,doc.RootElement,legacyVisibility));
        }
        Providers=providers;
        Profiles=profiles;
        Groups=groups;
        Default=selection;
    }

    internal static ProviderSettings Empty=>new([],null,[]);

    internal ModelGroup? Group(string? id)=>Groups.FirstOrDefault(g=>g.Id==id);

    internal static bool ValidRoute(string route)=>route.Length is >0 and <=64 && char.IsAsciiLetterLower(route[0]) &&
        route.All(c=>char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c=='-') && !route.EndsWith('-');

    internal static InvalidOperationException Invalid(string message)=>new ProviderSettingsException(message);

    internal static ProviderSettings Parse(byte[] bytes)
    {
        var root=JsonNode.Parse(bytes,documentOptions:new JsonDocumentOptions {AllowDuplicateProperties=false,MaxDepth=16}) as JsonObject
            ?? throw Invalid("settings must be an object");
        foreach (var (key,_) in root)
            if (key is not ("version" or "providers" or "default" or "groups")) throw Invalid("unknown key "+key);
        var version=root["version"]?.GetValue<int>();
        if (version is not (1 or 2)) throw Invalid("version must be 1 or 2");
        var rawProviders=root["providers"];
        if (rawProviders!=null && rawProviders is not JsonObject) throw Invalid("providers must be an object");
        var providers=rawProviders as JsonObject ?? [];
        if (version==1)
            foreach (var (_,node) in providers)
                if (node is JsonObject profile && profile.TryGetPropertyValue("disabledModels",out var legacy) &&
                    legacy is JsonArray off && off.All(x=>x?.GetValueKind()==JsonValueKind.String))
                {
                    profile.Remove("disabledModels");
                    var visibility=profile["modelVisibility"] as JsonObject ?? [];
                    foreach (var id in off.Select(x=>x?.GetValue<string>()).OfType<string>()) visibility.TryAdd(id,false);
                    if (visibility.Count>0) profile["modelVisibility"]=visibility;
                }
        root.Remove("providers");
        ModelSelection? selection=null;
        var rawDefault=root["default"];
        if (rawDefault!=null && rawDefault is not JsonObject) throw Invalid("default must be an object");
        if (rawDefault is JsonObject d)
        {
            var group=d["group"]?.GetValue<string>();
            selection=new(group!=null ? "" : d["provider"]?.GetValue<string>() ?? throw Invalid("default.provider"),
                group ?? d["model"]?.GetValue<string>() ?? throw Invalid("default.model"),d["reasoningEffort"]?.GetValue<string>());
        }
        var rawGroups=root["groups"];
        if (rawGroups!=null && rawGroups is not JsonArray) throw Invalid("groups must be an array");
        var groups=(rawGroups as JsonArray ?? []).Select(ModelGroup.Parse).ToArray();
        return new ProviderSettings(providers,selection,groups,version==1);
    }

    internal byte[] Serialize()
    {
        var root=new JsonObject
        {
            ["version"]=2,
            ["providers"]=Providers.DeepClone()
        };
        if (Groups.Count>0) root["groups"]=new JsonArray(Groups.Select(g=>(JsonNode)g.ToJson()).ToArray());
        if (Default!=null)
        {
            var chosen=Default.Provider.Length==0 ? new JsonObject {["group"]=Default.Model} :
                new JsonObject {["provider"]=Default.Provider,["model"]=Default.Model};
            chosen["reasoningEffort"]=Default.ReasoningEffort==null ? null : JsonValue.Create(Default.ReasoningEffort);
            root["default"]=chosen;
        }
        return JsonSerializer.SerializeToUtf8Bytes(root,AgentJsonContext.Indented.JsonObject);
    }

    internal ProviderSettings With(string route,JsonObject? profile)
    {
        if (!ValidRoute(route)) throw Invalid("route id must be lowercase letters, digits and dashes");
        var next=(JsonObject)Providers.DeepClone();
        var nextGroups=Groups;
        if (profile==null)
        {
            next.Remove(route);
            nextGroups=Groups.Select(g=>g.Sources.Any(s=>s.Provider==route) ?
                g with {Sources=g.Sources.Where(s=>s.Provider!=route).ToArray()} : g).ToArray();
        }
        else next[route]=profile.DeepClone();
        var updated=new ProviderSettings(next,Default,nextGroups);
        var selection=updated.Default;
        if (selection?.Provider==route)
        {
            if (!updated.Profiles.TryGetValue(route,out var live) ||
                ModelCatalog.ConfiguredCatalog(live).FirstOrDefault(m=>m.Id==selection.Model) is not { } model)
                selection=null;
            else if (selection.ReasoningEffort!=null && !model.ReasoningEfforts.Contains(selection.ReasoningEffort))
                selection=selection with { ReasoningEffort=null };
            if (selection!=updated.Default) updated=new ProviderSettings(next,selection,nextGroups);
        }
        return updated;
    }

    internal ProviderSettings WithDefault(ModelSelection? selection)=>
        new((JsonObject)Providers.DeepClone(),selection,Groups);

    /// <summary>The order the user dragged the providers into. Every provider must be named once.</summary>
    internal ProviderSettings WithOrder(string[] routes)
    {
        if (routes.Length!=Providers.Count || !routes.ToHashSet().SetEquals(Providers.Select(p=>p.Key)))
            throw Invalid("the order must name every provider once");
        return new(new JsonObject(routes.Select(r=>KeyValuePair.Create(r,Providers[r]?.DeepClone()))),Default,Groups);
    }

    internal ProviderSettings WithGroup(ModelGroup group)
    {
        if (group.Hours.Any(h=>Group(h.Group)==null)) throw Invalid("时段例外指向的路由已不存在");
        return new((JsonObject)Providers.DeepClone(),Default,
            Group(group.Id)==null ? [..Groups,group] : Groups.Select(g=>g.Id==group.Id ? group : g).ToArray());
    }

    /// <summary>Also removes the hour exceptions of other groups that pointed to it, and a default on it.</summary>
    internal ProviderSettings WithoutGroup(string id)=>new((JsonObject)Providers.DeepClone(),
        Default is {Provider:""} d && d.Model==id ? null : Default,
        Groups.Where(g=>g.Id!=id).Select(g=>g with {Hours=g.Hours.Where(h=>h.Group!=id).ToArray()}).ToArray());

    private static ProviderProfile ParseProfile(string route,JsonElement node,bool legacyVisibility)
    {
        if (node.ValueKind!=JsonValueKind.Object) throw Invalid("route "+route+" must be an object");
        foreach (var p in node.EnumerateObject())
        {
            if (CredentialKeys.Contains(p.Name))
                throw Invalid("route "+route+": keys are stored on this device only, never in settings");
            if (!ProfileKeys.Contains(p.Name)) throw Invalid("route "+route+" has unknown key "+p.Name);
        }
        if (node.TryGetProperty("baseUrl",out _) && node.TryGetProperty("baseURL",out _))
            throw Invalid("route "+route+" has both baseUrl and baseURL");
        var template=ProviderTemplates.Find(route);
        var declared=ProviderDefaults.Parse(Text(node,"kind",route));
        var api=Text(node,"api",route);
        // Legacy kind inference: explicit kind, the route naming a built-in kind, the template, else compatible.
        var kind=declared ?? (route switch
        {
            "deepseek"=>ProviderKind.DeepSeek, "openai"=>ProviderKind.OpenAi, "anthropic"=>ProviderKind.Anthropic,
            _=>ProviderKind.OpenAiCompatible
        });
        api??=template?.Api ?? ProviderDefaults.ApiOf(kind);
        if (!Protocols.Known(api)) throw Invalid("route "+route+" api "+api+" is not supported");
        var baseUrl=Text(node,"baseURL",route) ?? Text(node,"baseUrl",route) ??
            (template is {NeedsBaseUrl:false} ? template.BaseUrl : null);
        if (baseUrl==null && ProviderDefaults.BaseUrlFor(kind)==null) throw Invalid("route "+route+" requires baseURL");
        var headers=new Dictionary<string,string>(template?.Headers ?? new Dictionary<string,string>(),StringComparer.OrdinalIgnoreCase);
        if (node.TryGetProperty("headers",out var h))
        {
            if (h.ValueKind!=JsonValueKind.Object) throw Invalid("route "+route+" headers must be an object");
            foreach (var p in h.EnumerateObject())
            {
                if (!IsHeaderName(p.Name))
                    throw Invalid("route "+route+" header "+p.Name+" has an invalid name");
                if (p.Name.ToLowerInvariant() is "authorization" or "x-api-key" or "api-key" or "cookie" or "host" or
                    "content-length" or "proxy-authorization" or "transfer-encoding" or "connection" or "te" or "upgrade")
                    throw Invalid("route "+route+" header "+p.Name+" is not allowed");
                var value=p.Value.ValueKind==JsonValueKind.String ? p.Value.GetString()! :
                    throw Invalid("route "+route+" headers must be strings");
                if (!IsHeaderValue(value))
                    throw Invalid("route "+route+" header "+p.Name+" has an invalid value");
                headers[p.Name]=value;
            }
        }
        int? Count(string name,int max)
        {
            if (!node.TryGetProperty(name,out var v)) return null;
            return v.ValueKind==JsonValueKind.Number && v.TryGetInt32(out var n) && n>0 && n<=max ? n :
                throw Invalid("route "+route+" "+name+" must be a positive integer");
        }
        var contextWindow=Count("defaultContextWindow",100_000_000);
        var maxOutput=Count("defaultMaxOutputTokens",10_000_000);
        var defaultMaxImageDimension=ParseImageDimension(node,"defaultMaxImageDimension","route "+route);
        IReadOnlyList<ModelDescriptor>? models=null;
        if (node.TryGetProperty("models",out var list))
        {
            if (list.ValueKind!=JsonValueKind.Array || list.GetArrayLength()>MaxModels)
                throw Invalid("route "+route+" models must be an array");
            var parsed=list.EnumerateArray().Select(m=>Fill(ParseModel(m,route,false),contextWindow,maxOutput)).ToArray();
            if (parsed.Select(m=>m.Id).Distinct().Count()!=parsed.Length) throw Invalid("route "+route+" lists a model twice");
            models=parsed;
        }
        var map=new Dictionary<string,string>(StringComparer.Ordinal);
        if (node.TryGetProperty("modelMap",out var mm))
        {
            if (mm.ValueKind!=JsonValueKind.Object) throw Invalid("route "+route+" modelMap must be an object");
            foreach (var p in mm.EnumerateObject())
                map[p.Name]=p.Value.ValueKind==JsonValueKind.String && p.Value.GetString() is {Length:>0} v ? v :
                    throw Invalid("route "+route+" modelMap values must be strings");
        }
        var modelCompat=new Dictionary<string,LlmCompat>(template?.ModelCompat ?? new Dictionary<string,LlmCompat>(),StringComparer.Ordinal);
        if (node.TryGetProperty("modelCompat",out var mc))
        {
            if (mc.ValueKind!=JsonValueKind.Object) throw Invalid("route "+route+" modelCompat must be an object");
            foreach (var p in mc.EnumerateObject()) modelCompat[p.Name]=LlmCompat.Parse(p.Value,route+"/"+p.Name);
        }
        var retries=5;
        if (node.TryGetProperty("retryPolicy",out var rp))
        {
            if (rp.ValueKind!=JsonValueKind.Object) throw Invalid("route "+route+" retryPolicy must be an object");
            foreach (var p in rp.EnumerateObject())
                if (p.Name is not ("mode" or "maxRetries")) throw Invalid("route "+route+" retryPolicy has unknown key "+p.Name);
            // R-9. DSH also has mode "always"; unbounded retries are forbidden here.
            if (rp.TryGetProperty("mode",out var mode) && mode.GetString()!="normal")
                throw Invalid("route "+route+" retryPolicy.mode must be normal");
            if (rp.TryGetProperty("maxRetries",out var max))
                retries=max.ValueKind==JsonValueKind.Number && max.TryGetInt32(out var n) && n is >=0 and <=5 ? n :
                    throw Invalid("route "+route+" retryPolicy.maxRetries must be 0 to 5");
        }
        var suspended=node.TryGetProperty("suspended",out var sp) && (sp.ValueKind is JsonValueKind.True or JsonValueKind.False ?
            sp.GetBoolean() : throw Invalid("route "+route+" suspended must be a boolean"));
        string[] disabled=[];
        if (node.TryGetProperty("disabledModels",out var dm))
            disabled=dm.ValueKind==JsonValueKind.Array && dm.GetArrayLength()<=MaxModels &&
                dm.EnumerateArray().All(x=>x.ValueKind==JsonValueKind.String) ?
                dm.EnumerateArray().Select(x=>x.GetString()!).Distinct().ToArray() :
                throw Invalid("route "+route+" disabledModels must be a list of strings");
        var visibility=new Dictionary<string,bool>(StringComparer.Ordinal);
        if (node.TryGetProperty("modelVisibility",out var mv))
        {
            if (mv.ValueKind!=JsonValueKind.Object) throw Invalid("route "+route+" modelVisibility must be an object");
            foreach (var p in mv.EnumerateObject())
            {
                if (visibility.Count>=MaxModels) throw Invalid("route "+route+" has too many modelVisibility entries");
                visibility[p.Name]=p.Value.ValueKind switch
                {
                    JsonValueKind.True=>true,JsonValueKind.False=>false,
                    _=>throw Invalid("route "+route+" modelVisibility values must be booleans")
                };
            }
        }
        // D-66. In v1 disabledModels meant picker visibility; only v2 gives it the admission meaning.
        if (legacyVisibility)
        {
            foreach (var id in disabled) visibility.TryAdd(id,false);
            disabled=[];
        }
        // Visibility, admission and pausing do not change the destination fingerprint.
        var connection=(JsonObject)JsonNode.Parse(node.GetRawText())!;
        connection.Remove("suspended");
        connection.Remove("disabledModels");
        connection.Remove("modelVisibility");
        connection.Remove("models");
        Longe.Agent.Core.Ports.EgressTrustLevel? egressTrust=null;
        if (node.TryGetProperty("egressTrustLevel",out var et) && et.ValueKind!=JsonValueKind.Null)
        {
            var rawTrust=et.ValueKind==JsonValueKind.String ? et.GetString() : null;
            egressTrust=Longe.Agent.Memory.DesktopEgressTrustMapper.ParseWireTrust(rawTrust)
                ?? throw Invalid("route "+route+" egressTrustLevel must be external-byok, standard-cloud, or internal-only");
        }
        var profile=new ProviderProfile
        {
            Suspended=suspended,DisabledModels=disabled,ModelVisibility=visibility,
            Route=route,DisplayName=Text(node,"displayName",route),Kind=kind,Api=api,BaseUrl=baseUrl,Headers=headers,
            Models=models,ModelMap=map,DefaultContextWindow=contextWindow,DefaultMaxOutputTokens=maxOutput,
            DefaultMaxImageDimension=defaultMaxImageDimension,
            Compat=node.TryGetProperty("compat",out var c) ? LlmCompat.Parse(c,route) : null,
            ModelCompat=modelCompat,MaxRetries=retries,Template=template?.Id,EgressTrustLevel=egressTrust,
            Fingerprint=Wire.Hash(Wire.Utf8.GetBytes(connection.ToJsonString()))
        };
        _=profile.EffectiveBaseUrl();
        return profile;
    }

    private static ModelDescriptor Fill(ModelDescriptor m,int? context,int? output)=>m with
    {
        ContextTokens=m.ContextTokens>0 ? m.ContextTokens : context ?? ProviderProfile.FallbackContextWindow,
        MaxOutputTokens=m.MaxOutputTokens>0 ? m.MaxOutputTokens : output ?? ProviderProfile.FallbackMaxOutputTokens
    };

    private static bool IsHeaderName(string name)=>name.Length is >0 and <=128 && name.All(static c=>
        char.IsAsciiLetterOrDigit(c) || c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~');

    private static bool IsHeaderValue(string value)=>value.Length<=4096 && value.All(static c=>
        c!='\r' && c!='\n' && c!='\0' && (c=='\t' || (c>=' ' && c!='\u007f')));

    private static string? Text(JsonElement node,string name,string where)
    {
        if (!node.TryGetProperty(name,out var v)) return null;
        return v.ValueKind==JsonValueKind.String && v.GetString() is {Length:>0 and <=2048} s && !s.Any(char.IsControl) ? s :
            throw Invalid(where+" "+name+" must be a non-empty string");
    }

    /// <summary>D-114 (#304): optional single-side pixel limit must be an integer within [64, 8192].</summary>
    internal static int? ParseImageDimension(JsonElement node,string name,string where)
    {
        if (!node.TryGetProperty(name,out var v)) return null;
        return v.ValueKind==JsonValueKind.Number && v.TryGetInt32(out var n) &&
            n>=Attachments.MinImageDimension && n<=Attachments.MaxSide
            ? n
            : throw Invalid($"{where} {name} must be an integer between {Attachments.MinImageDimension} and {Attachments.MaxSide}");
    }

    /// <summary>Model entry of a route or template. Missing capacities stay 0 until the route fills them.</summary>
    internal static ModelDescriptor ParseModel(JsonElement m,string where,bool template)
    {
        if (m.ValueKind!=JsonValueKind.Object) throw Invalid(where+" model entries must be objects");
        foreach (var p in m.EnumerateObject())
            if (!(template ? TemplateModelKeys : ModelKeys).Contains(p.Name)) throw Invalid(where+" model has unknown key "+p.Name);
        var id=Text(m,"id",where) ?? throw Invalid(where+" model id is required");
        if (id.Length>256) throw Invalid(where+" model id is too long");
        int Number(string name)
        {
            if (!m.TryGetProperty(name,out var v)) return template ? name=="contextWindow" ?
                ProviderProfile.FallbackContextWindow : ProviderProfile.FallbackMaxOutputTokens : 0;
            return v.ValueKind==JsonValueKind.Number && v.TryGetInt32(out var n) && n>0 ? n :
                throw Invalid(where+"/"+id+" "+name+" must be a positive integer");
        }
        string[] Strings(string name)
        {
            if (!m.TryGetProperty(name,out var v) || v.ValueKind==JsonValueKind.False) return [];
            if (v.ValueKind!=JsonValueKind.Array || v.EnumerateArray().Any(x=>x.ValueKind!=JsonValueKind.String))
                throw Invalid(where+"/"+id+" "+name+" must be a list of strings");
            return v.EnumerateArray().Select(x=>x.GetString()!).Distinct().ToArray();
        }
        if (m.TryGetProperty("inputModalities",out _) && m.TryGetProperty("input",out _))
            throw Invalid(where+"/"+id+" has both input and inputModalities");
        var input=m.TryGetProperty("input",out _) ? Strings("input") : Strings("inputModalities");
        if (input.Length==0) input=["text"];
        if (input.Any(x=>x is not ("text" or "image"))) throw Invalid(where+"/"+id+" input must be text or image");
        var efforts=Strings("reasoningEfforts");
        var preferred=Text(m,"defaultReasoningEffort",where);
        if (preferred!=null && !efforts.Contains(preferred))
            throw Invalid(where+"/"+id+" defaultReasoningEffort must be one of reasoningEfforts");
        var defaultEnabled=!m.TryGetProperty("defaultEnabled",out var enabled) || (enabled.ValueKind switch
        {
            JsonValueKind.True=>true,JsonValueKind.False=>false,
            _=>throw Invalid(where+"/"+id+" defaultEnabled must be a boolean")
        });
        var maxImageDimension=ParseImageDimension(m,"maxImageDimension",where+"/"+id);
        return new ModelDescriptor(id,Number("contextWindow"),Number("maxTokens"),input,efforts)
        {
            Name=Text(m,"name",where) ?? id,Description=Text(m,"description",where),DefaultReasoningEffort=preferred,
            DefaultEnabled=defaultEnabled,MaxImageDimension=maxImageDimension
        };
    }
}

internal sealed class ProviderSettingsException(string message) : InvalidOperationException(message);
