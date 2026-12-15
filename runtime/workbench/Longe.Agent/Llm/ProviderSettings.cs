using System.Text.Json;
using System.Text.Json.Nodes;

namespace Longe.Agent;

/// <summary>The default for new tasks (DSH agent-default-model, legacy ModelSelection).</summary>
internal sealed record ModelSelection(string Provider,string Model,string? ReasoningEffort=null)
{
    public string Id=>Provider+"/"+Model;
}

/// <summary>
/// D-30. The <c>providers</c> table of longe-legacy's llm-multi row and DSH's llm-pi-ai row, plus
/// the agent-default-model selection, kept in one owner-only file. Profile keys follow legacy
/// <c>MultiProviderPlugin.ProfileKeys</c> minus every credential and image field: keys live only in
/// the device secret store (R-8), and this workbench sends no images.
/// </summary>
internal sealed class ProviderSettings
{
    internal const int MaxRoutes=32, MaxModels=512;
    private static readonly string[] ProfileKeys=["kind","displayName","api","baseUrl","baseURL","headers","models",
        "modelMap","defaultMaxOutputTokens","defaultContextWindow","compat","modelCompat","retryPolicy"];
    private static readonly string[] ModelKeys=["id","name","description","contextWindow","maxTokens",
        "inputModalities","input","reasoningEfforts","defaultReasoningEffort","recommended"];
    private static readonly string[] TemplateModelKeys=[..ModelKeys,"compat"];
    private static readonly string[] CredentialKeys=["apiKey","apiKeyEnv","credentialId","credentialRecordKey","key","token"];

    internal JsonObject Providers { get; }
    internal ModelSelection? Default { get; }
    internal IReadOnlyDictionary<string,ProviderProfile> Profiles { get; }

    private ProviderSettings(JsonObject providers,ModelSelection? selection)
    {
        if (providers.Count>MaxRoutes) throw Invalid("too many providers");
        var profiles=new Dictionary<string,ProviderProfile>(StringComparer.Ordinal);
        foreach (var (route,node) in providers)
        {
            if (!ValidRoute(route)) throw Invalid("route id "+route+" must be lowercase letters, digits and dashes");
            using var doc=JsonDocument.Parse(node?.ToJsonString() ?? "null");
            profiles.Add(route,ParseProfile(route,doc.RootElement));
        }
        Providers=providers;
        Profiles=profiles;
        Default=selection;
    }

    internal static ProviderSettings Empty=>new([],null);

    internal static bool ValidRoute(string route)=>route.Length is >0 and <=64 && char.IsAsciiLetterLower(route[0]) &&
        route.All(c=>char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c=='-') && !route.EndsWith('-');

    internal static InvalidOperationException Invalid(string message)=>new ProviderSettingsException(message);

    internal static ProviderSettings Parse(byte[] bytes)
    {
        var root=JsonNode.Parse(bytes,documentOptions:new JsonDocumentOptions {AllowDuplicateProperties=false,MaxDepth=16}) as JsonObject
            ?? throw Invalid("settings must be an object");
        foreach (var (key,_) in root)
            if (key is not ("version" or "providers" or "default")) throw Invalid("unknown key "+key);
        if (root["version"]?.GetValue<int>()!=1) throw Invalid("version must be 1");
        var providers=root["providers"] as JsonObject ?? [];
        root.Remove("providers");
        ModelSelection? selection=null;
        if (root["default"] is JsonObject d)
        {
            selection=new(d["provider"]?.GetValue<string>() ?? throw Invalid("default.provider"),
                d["model"]?.GetValue<string>() ?? throw Invalid("default.model"),d["reasoningEffort"]?.GetValue<string>());
        }
        return new ProviderSettings(providers,selection);
    }

    internal byte[] Serialize()
    {
        var root=new JsonObject
        {
            ["version"]=1,
            ["providers"]=Providers.DeepClone()
        };
        if (Default!=null)
            root["default"]=new JsonObject
            {
                ["provider"]=Default.Provider,["model"]=Default.Model,
                ["reasoningEffort"]=Default.ReasoningEffort==null ? null : JsonValue.Create(Default.ReasoningEffort)
            };
        return JsonSerializer.SerializeToUtf8Bytes(root,new JsonSerializerOptions {WriteIndented=true});
    }

    internal ProviderSettings With(string route,JsonObject? profile)
    {
        if (!ValidRoute(route)) throw Invalid("route id must be lowercase letters, digits and dashes");
        var next=(JsonObject)Providers.DeepClone();
        if (profile==null) next.Remove(route);
        else next[route]=profile.DeepClone();
        var updated=new ProviderSettings(next,Default);
        var selection=updated.Default;
        if (selection?.Provider==route)
        {
            if (!updated.Profiles.TryGetValue(route,out var live) ||
                ModelCatalog.Resolve(live,selection.Model) is not { } model)
                selection=null;
            else if (selection.ReasoningEffort!=null && !model.ReasoningEfforts.Contains(selection.ReasoningEffort))
                selection=selection with { ReasoningEffort=null };
            if (selection!=updated.Default) updated=new ProviderSettings(next,selection);
        }
        return updated;
    }

    internal ProviderSettings WithDefault(ModelSelection? selection)=>
        new((JsonObject)Providers.DeepClone(),selection);

    private static ProviderProfile ParseProfile(string route,JsonElement node)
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
        var profile=new ProviderProfile
        {
            Route=route,DisplayName=Text(node,"displayName",route),Kind=kind,Api=api,BaseUrl=baseUrl,Headers=headers,
            Models=models,ModelMap=map,DefaultContextWindow=contextWindow,DefaultMaxOutputTokens=maxOutput,
            Compat=node.TryGetProperty("compat",out var c) ? LlmCompat.Parse(c,route) : null,
            ModelCompat=modelCompat,MaxRetries=retries,Template=template?.Id,
            Fingerprint=Wire.Hash(Wire.Utf8.GetBytes(node.GetRawText()))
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
        return new ModelDescriptor(id,Number("contextWindow"),Number("maxTokens"),input,efforts)
        {
            Name=Text(m,"name",where) ?? id,Description=Text(m,"description",where),DefaultReasoningEffort=preferred,
            Recommended=m.TryGetProperty("recommended",out var r) && r.ValueKind==JsonValueKind.True
        };
    }
}

internal sealed class ProviderSettingsException(string message) : InvalidOperationException(message);
