using System.Text.Json;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

// M6 #136, D-105. Adapts ApplicationCenter's trusted longe.resource.read@1 wiring calls to Longe.Agent.
internal sealed class HostResourceBridge(ApplicationCenter center, string userKey, long userGeneration) : IExternalResourceBridge
{
    public IReadOnlyList<ExternalResourceProvider> ListProviders() =>
        center.ResourceProviders(userKey).Select(p => new ExternalResourceProvider(
            p.AppKey, p.AppIdentity, p.AppName, p.Publisher, p.AppGeneration,
            p.ProviderDigest, p.InterfaceId, p.StatusCode, p.Usable, p.ProviderUp)).ToArray();

    private static string Text(JsonElement obj, string prop, string fallback = "") =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? fallback : fallback;

    private static int Int(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n : 0;

    private static ExternalResourceContainer? ParseContainer(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        var id = Text(el, "id");
        if (!ResourceGrantTools.ValidResourceId(id)) return null;
        return new ExternalResourceContainer(id, Text(el, "name", "未命名"), Math.Max(0, Int(el, "itemCount")), Text(el, "updatedAt"));
    }

    private static ExternalResourceItem? ParseItem(JsonElement el, bool includeBody)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        var id = Text(el, "id");
        if (!ResourceGrantTools.ValidResourceId(id)) return null;
        return new ExternalResourceItem(
            id,
            Text(el, "title", "无标题"),
            Text(el, "updatedAt"),
            Text(el, "digest"),
            includeBody ? Text(el, "body") : null,
            includeBody ? Text(el, "excerpt") : null);
    }

    private async Task<JsonElement> CallAsync(string providerKey, long expectedGeneration, string operation,
        object input, Func<bool>? stillAllowed, CancellationToken token)
    {
        var current = center.ResourceProviders(userKey).FirstOrDefault(p => p.AppKey == providerKey)
            ?? throw new DeskError("WIRING_MISSING");
        if (current.AppGeneration != expectedGeneration) throw new DeskError("STALE");
        try
        {
            var payload = JsonSerializer.SerializeToElement(input, DevelopmentProfile.Json);
            return await center.CallResourceWiringAsync(userKey, userGeneration, providerKey, operation,
                payload, stillAllowed, token).ConfigureAwait(false);
        }
        catch (HostError err) { throw new DeskError(err.Code); }
    }

    public async Task<ExternalResourceContainer[]> ListContainersAsync(
        string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token)
    {
        var raw = await CallAsync(providerKey, expectedGeneration, "listContainers", new { }, stillAllowed, token).ConfigureAwait(false);
        if (raw.ValueKind != JsonValueKind.Object || !raw.TryGetProperty("containers", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        return arr.EnumerateArray().Select(ParseContainer).OfType<ExternalResourceContainer>().ToArray();
    }

    public async Task<ExternalResourceListResult> ListItemsAsync(
        string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token)
    {
        var raw = await CallAsync(providerKey, expectedGeneration, "listItems", new { containerId }, stillAllowed, token).ConfigureAwait(false);
        var container = raw.TryGetProperty("container", out var c) ? ParseContainer(c) : null;
        var items = raw.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(el => ParseItem(el, false)).OfType<ExternalResourceItem>().ToArray()
            : [];
        return new ExternalResourceListResult(container, items);
    }

    public async Task<ExternalResourceReadResult> ReadContainerAsync(
        string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token)
    {
        var raw = await CallAsync(providerKey, expectedGeneration, "readContainer", new { containerId }, stillAllowed, token).ConfigureAwait(false);
        var container = raw.TryGetProperty("container", out var c) ? ParseContainer(c) : null;
        var items = raw.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(el => ParseItem(el, true)).OfType<ExternalResourceItem>().ToArray()
            : [];
        return new ExternalResourceReadResult(container, items, Text(raw, "digest"));
    }

    public async Task<ExternalResourceItemResult> ReadItemAsync(
        string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token)
    {
        var raw = await CallAsync(providerKey, expectedGeneration, "readItem", new { containerId, itemId }, stillAllowed, token).ConfigureAwait(false);
        var container = raw.TryGetProperty("container", out var c) ? ParseContainer(c) : null;
        var item = raw.TryGetProperty("item", out var i) ? ParseItem(i, true) : null;
        return new ExternalResourceItemResult(container, item, Text(raw, "digest"));
    }
}
