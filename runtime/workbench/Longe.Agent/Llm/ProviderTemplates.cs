using System.Text.Json;

namespace Longe.Agent;

// D-30. Ported from longe-legacy 7d9f6a6 src/Longe.Llm.Providers/ProviderTemplates.cs and
// src/Longe.Llm/ProviderTemplateJson.cs (MIT). provider-templates.json is copied byte for byte
// from the same commit; its header records the upstream catalogue it was generated from.

internal sealed record ProviderTemplate(string Id,string Name,string Api,string BaseUrl,bool RequiresApiKey,
    bool BaseUrlEditable,string? ModelsUrl,string? DocsUrl,string? RegionHint,IReadOnlyDictionary<string,string> Headers,
    IReadOnlyList<ModelDescriptor> Models,IReadOnlyDictionary<string,LlmCompat> ModelCompat,
    int? DefaultMaxImageDimension=null)
{
    /// <summary>Some endpoints embed an account id, so the user must supply the address.</summary>
    public bool NeedsBaseUrl=>BaseUrl.Contains('{');
}

internal static class ProviderTemplates
{
    private static readonly Lazy<(IReadOnlyList<ProviderTemplate> All,Dictionary<string,ProviderTemplate> ById)> Catalog=
        new(Load,LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly HashSet<string> Reserved=["deepseek","openai","anthropic","openai-compatible","custom","magpie"];

    public static IReadOnlyList<ProviderTemplate> All=>Catalog.Value.All;
    public static ProviderTemplate? Find(string? route)=>
        route!=null && Catalog.Value.ById.TryGetValue(route,out var t) ? t : null;

    private static (IReadOnlyList<ProviderTemplate>,Dictionary<string,ProviderTemplate>) Load()
    {
        using var stream=typeof(ProviderTemplates).Assembly.GetManifestResourceStream("llm/provider-templates.json") ??
            throw new InvalidOperationException("provider templates missing");
        using var doc=JsonDocument.Parse(stream);
        var root=doc.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32()!=1) throw new InvalidOperationException("schemaVersion");
        var list=new List<ProviderTemplate>();
        var byId=new Dictionary<string,ProviderTemplate>(StringComparer.Ordinal);
        foreach (var node in root.GetProperty("templates").EnumerateArray())
        {
            var id=node.GetProperty("id").GetString()!;
            if (Reserved.Contains(id) || byId.ContainsKey(id)) throw new InvalidOperationException("template "+id);
            var api=node.GetProperty("api").GetString()!;
            var headers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            if (node.TryGetProperty("headers",out var h))
                foreach (var p in h.EnumerateObject()) headers[p.Name]=p.Value.GetString()!;
            var models=new List<ModelDescriptor>();
            var compat=new Dictionary<string,LlmCompat>(StringComparer.Ordinal);
            foreach (var m in node.GetProperty("models").EnumerateArray())
            {
                var model=ProviderSettings.ParseModel(m,id,template:true);
                models.Add(model);
                if (m.TryGetProperty("compat",out var c)) compat[model.Id]=LlmCompat.Parse(c,id+"/"+model.Id);
            }
            var defaultMaxImageDimension=ProviderSettings.ParseImageDimension(node,"defaultMaxImageDimension","template "+id);
            var template=new ProviderTemplate(id,node.GetProperty("name").GetString()!,api,
                node.GetProperty("baseURL").GetString()!,node.GetProperty("authMethod").GetString()!="none",
                node.TryGetProperty("baseUrlEditable",out var e) && e.GetBoolean(),
                node.TryGetProperty("modelsUrl",out var mu) ? mu.GetString() : null,
                node.TryGetProperty("docsUrl",out var d) ? d.GetString() : null,
                node.TryGetProperty("regionHint",out var r) ? r.GetString() : null,headers,models,compat,
                defaultMaxImageDimension);
            list.Add(template);
            byId.Add(id,template);
        }
        return (list,byId);
    }
}
