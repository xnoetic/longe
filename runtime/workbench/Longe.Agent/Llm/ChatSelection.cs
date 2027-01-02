using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

internal sealed record ChatChoice(string Binding,string[] Sources);

// D-136, R-8, R-10, R-21. One non-secret version per selected provider/group, never per
// conversation. Changing a connection invalidates even conversations not opened this run.
internal sealed partial class ProviderHub
{
    private string ChatVersionsFile=>Path.Combine(folder,"chat-selection-versions.json");
    private Dictionary<string,string>? chatVersions;

    private Dictionary<string,string> ChatVersions()
    {
        if (chatVersions!=null) return chatVersions;
        if (LocalPathProbe.InspectKind(ChatVersionsFile)==null) return chatVersions=new(StringComparer.Ordinal);
        var stored=JsonSerializer.Deserialize(Wire.Read(ChatVersionsFile,128*1024),AgentJsonContext.Strict.DictionaryStringString);
        if (stored==null || stored.Values.Any(value=>!Wire.ValidId(value))) throw new DeskError("STORAGE");
        return chatVersions=stored;
    }

    private void SaveChatVersions(Dictionary<string,string> versions)
    {
        OwnerOnlyPath.EnsureDirectory(folder);
        Wire.Write(ChatVersionsFile,JsonSerializer.SerializeToUtf8Bytes(versions,AgentJsonContext.Strict.DictionaryStringString));
        chatVersions=versions;
    }

    internal (string Fingerprint,bool Suspended)? ChatConnection(string route)
    {
        lock (gate) return settings.Profiles.TryGetValue(route,out var profile)
            ? (profile.Fingerprint,profile.Suspended) : null;
    }

    internal ChatChoice? ChatReceipt(string session,IModel model,bool create)
    {
        lock (gate)
        {
            IReadOnlyList<RouteModel> sources=model switch
            {
                RouteModel single=>[single],
                GroupModel group=>group.Sources, // includes every hour exception, not just today's active source
                _=>[]
            };
            if (sources.Count==0 || IsClosed || issue!=null) return null;
            Dictionary<string,string> versions;
            try { versions=ChatVersions(); }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or DeskError)
            {
                // An explicit new choice can replace unreadable metadata. Never synthesize it on open.
                if (!create) return null;
                versions=new(StringComparer.Ordinal);
            }
            var ids=sources.Select(s=>s.Route).Distinct(StringComparer.Ordinal);
            if (model is GroupModel groupModel) ids=ids.Append(groupModel.Group.ModelId);
            var missing=ids.Where(id=>!versions.ContainsKey(id)).ToArray();
            if (missing.Length>0)
            {
                if (!create) return null;
                versions=new(versions,StringComparer.Ordinal);
                foreach (var id in missing) versions.Add(id,Wire.Id());
                SaveChatVersions(versions);
            }
            var parts=new List<string>{"chat-selection-v1",app.Identity,app.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
                app.PackageHash,session,model.Profile.Id};
            if (model is GroupModel g) parts.Add(versions[g.Group.ModelId]);
            // R-21. Consent covers destinations. A single model is pinned by Profile.Id above. Another model
            // of a provider the group already reached is not a new destination, matching Widened in this run.
            var destinations=sources.DistinctBy(source=>source.Route).Select(source=>Wire.Digest(new[]{source.Route,source.Profile.Destination,
                source.RouteFingerprint,versions[source.Route],source.KeyState,source.RouteProfile.Suspended ? "off" : "on"}));
            return new(Wire.Digest(parts.ToArray()),destinations.Order(StringComparer.Ordinal).ToArray());
        }
    }

    // Invalidate BEFORE the underlying write. Restoring the old address or replacing a
    // credential twice must not resurrect the previous permission, even across restarts.
    private void InvalidateChat(IEnumerable<string> ids)
    {
        var drop=ids.ToArray();
        if (drop.Length==0) return;
        Dictionary<string,string> current;
        try { current=ChatVersions(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or DeskError)
        {
            SaveChatVersions(new(StringComparer.Ordinal));
            return;
        }
        if (!drop.Any(current.ContainsKey)) return;
        var next=new Dictionary<string,string>(current,StringComparer.Ordinal);
        foreach (var id in drop) next.Remove(id);
        SaveChatVersions(next);
    }

    private void InvalidateChangedSelections(ProviderSettings next)
    {
        static HashSet<string> Providers(ProviderSettings config,ModelGroup group)=>
            new[]{group}.Concat(group.Hours.Select(h=>config.Group(h.Group)).OfType<ModelGroup>())
                .SelectMany(g=>g.Sources).Where(s=>!s.Off).Select(s=>s.Provider).ToHashSet(StringComparer.Ordinal);
        var routes=settings.Profiles.Values.Where(old=>!next.Profiles.TryGetValue(old.Route,out var updated) ||
            old.Fingerprint!=updated.Fingerprint || old.Suspended!=updated.Suspended).Select(old=>old.Route);
        var groups=settings.Groups.Where(old=>next.Group(old.Id) is not { } updated ||
            !Providers(next,updated).IsSubsetOf(Providers(settings,old))).Select(old=>old.ModelId);
        InvalidateChat(routes.Concat(groups));
    }
}
