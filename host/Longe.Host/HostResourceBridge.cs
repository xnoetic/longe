using System.Text.Json;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

// M6 #136, D-105, M15 #338. Adapts ApplicationCenter's trusted longe.resource.read@1 and longe.resource.write@1 wiring calls to Longe.Agent.
internal sealed class HostResourceBridge(ApplicationCenter center, string userKey, long userGeneration) : IExternalResourceBridge
{
    public long? AskConsent(string readerIdentity) => center.AskConsent(userKey, readerIdentity);

    public IReadOnlyList<ExternalResourceProvider> ListProviders() =>
        center.ResourceProviders(userKey).Select(ProjectProvider).ToArray();

    public IReadOnlyList<ExternalResourceProvider> ListWriteProviders() =>
        center.ResourceWriteProviders(userKey).Select(ProjectProvider).ToArray();

    private static ExternalResourceProvider ProjectProvider(ResourceProviderInfo p) => new(
        p.AppKey, p.AppIdentity, p.AppName, p.Publisher, p.AppGeneration,
        p.ProviderDigest, p.InterfaceId, p.StatusCode, p.Usable, p.ProviderUp,
        p.HasWorker, p.IsBundled, p.SupportsSearch, p.SupportsRange, p.DefaultReadEnabled);

    public bool IsBundledDefaultReadEnabled(string appIdentity) => center.IsBundledDefaultReadAllowed(appIdentity);

    public bool IsContainerBlocked(string appIdentity, string containerId) => center.IsContainerBlocked(appIdentity, containerId);

    public long AgentReadRevision(string appIdentity) => center.AgentReadRevision(appIdentity);

    public void RecordAppTouch(string appIdentity, string interfaceId, string? containerId = null) =>
        center.RecordAgentTouch(appIdentity, interfaceId, containerId);

    private static string Text(JsonElement obj, string prop, string fallback = "") =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? fallback : fallback;

    private static string? OptionalText(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int Int(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n : 0;

    private static int? OptionalInt(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n : null;

    private static bool Bool(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;

    private static ExternalResourceRange? ParseRange(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Object)
            return null;
        var start = OptionalInt(v, "start");
        var end = OptionalInt(v, "end");
        if (start is null or < 0 || end is null || end < start) return null;
        return new ExternalResourceRange(start.Value, end.Value);
    }

    private static ExternalResourceSearchHit? ParseSearchHit(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        var itemId = Text(el, "itemId");
        if (!ResourceGrantTools.ValidResourceId(itemId)) return null;
        var start = OptionalInt(el, "start");
        var end = OptionalInt(el, "end");
        if (start is null or < 0 || end is null || end < start) return null;
        // #336: Intentionally ignore any provider-supplied pointer/uri/href fields.
        // Citations are always assembled by Longe from the authorized container and validated range.
        return new ExternalResourceSearchHit(
            itemId,
            Text(el, "itemTitle", "无标题"),
            start.Value,
            end.Value,
            Text(el, "snippet"),
            Text(el, "digest"));
    }

    private static ExternalResourceContainer? ParseContainer(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        var id = Text(el, "id");
        if (!ResourceGrantTools.ValidResourceId(id)) return null;
        return new ExternalResourceContainer(id, Text(el, "name", "未命名"), Math.Max(0, Int(el, "itemCount")), Text(el, "updatedAt"), OptionalText(el, "sensitivity"));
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
            includeBody ? Text(el, "excerpt") : null,
            Bool(el, "truncated"),
            Text(el, "contentDigest", ""));
    }

    private async Task<JsonElement> CallAsync(string providerKey, long expectedGeneration, string operation,
        object input, Func<bool>? stillAllowed, CancellationToken token, bool compact = false)
    {
        var current = center.ResourceProviders(userKey).FirstOrDefault(p => p.AppKey == providerKey)
            ?? throw new DeskError("WIRING_MISSING");
        if (current.AppGeneration != expectedGeneration) throw new DeskError("STALE");
        if (operation == "search" && !current.SupportsSearch) throw new DeskError("INTERFACE_NOT_DECLARED");
        if (operation == "readItem" && input is ResourceItemRangeInput && !current.SupportsRange)
            throw new DeskError("INTERFACE_NOT_DECLARED");
        try
        {
            var typeInfo = compact
                ? HostJsonContext.ResolveCompact(input.GetType())
                : HostJsonContext.ResolveStrict(input.GetType());
            var payload = JsonSerializer.SerializeToElement(input, typeInfo);
            return await center.CallResourceWiringAsync(userKey, userGeneration, providerKey, operation,
                payload, stillAllowed, token).ConfigureAwait(false);
        }
        catch (HostError err) { throw new DeskError(err.Code); }
    }

    private async Task<JsonElement> CallWriteAsync(string providerKey, long expectedGeneration, string operation,
        object input, Func<bool>? stillAllowed, CancellationToken token)
    {
        var current = center.ResourceWriteProviders(userKey).FirstOrDefault(p => p.AppKey == providerKey)
            ?? throw new DeskError("WIRING_MISSING");
        if (current.AppGeneration != expectedGeneration) throw new DeskError("STALE");
        try
        {
            var payload = JsonSerializer.SerializeToElement(input, HostJsonContext.ResolveStrict(input.GetType()));
            return await center.CallResourceWriteWiringAsync(userKey, userGeneration, providerKey, operation,
                payload, stillAllowed, token).ConfigureAwait(false);
        }
        catch (HostError err) { throw new DeskError(err.Code); }
    }

    public async Task<ExternalResourceContainer[]> ListContainersAsync(
        string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token)
    {
        var raw = await CallAsync(providerKey, expectedGeneration, "listContainers", new ResourceListInput(), stillAllowed, token).ConfigureAwait(false);
        if (raw.ValueKind != JsonValueKind.Object || !raw.TryGetProperty("containers", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        return arr.EnumerateArray().Select(ParseContainer).OfType<ExternalResourceContainer>().ToArray();
    }

    public async Task<ExternalResourceListResult> ListItemsAsync(
        string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token)
    {
        var raw = await CallAsync(providerKey, expectedGeneration, "listItems", new ResourceContainerInput(containerId), stillAllowed, token).ConfigureAwait(false);
        var container = raw.TryGetProperty("container", out var c) ? ParseContainer(c) : null;
        var items = raw.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(el => ParseItem(el, false)).OfType<ExternalResourceItem>().ToArray()
            : [];
        return new ExternalResourceListResult(container, items, OptionalText(raw, "sensitivity"));
    }

    public async Task<ExternalResourceReadResult> ReadContainerAsync(
        string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token)
    {
        var raw = await CallAsync(providerKey, expectedGeneration, "readContainer", new ResourceContainerInput(containerId), stillAllowed, token).ConfigureAwait(false);
        var container = raw.TryGetProperty("container", out var c) ? ParseContainer(c) : null;
        var items = raw.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(el => ParseItem(el, true)).OfType<ExternalResourceItem>().ToArray()
            : [];
        return new ExternalResourceReadResult(container, items, Text(raw, "digest"), OptionalText(raw, "sensitivity"));
    }

    public Task<ExternalResourceItemResult> ReadItemAsync(
        string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token) =>
        ReadItemAsync(providerKey, expectedGeneration, containerId, itemId, null, null, stillAllowed, token);

    public async Task<ExternalResourceItemResult> ReadItemAsync(
        string providerKey, long expectedGeneration, string containerId, string itemId, int? start, int? end,
        Func<bool>? stillAllowed, CancellationToken token)
    {
        object payload = start is null && end is null
            ? new ResourceItemInput(containerId, itemId)
            : new ResourceItemRangeInput(containerId, itemId, start, end);
        var raw = await CallAsync(providerKey, expectedGeneration, "readItem", payload, stillAllowed, token,
            compact: start is not null || end is not null).ConfigureAwait(false);
        var container = raw.TryGetProperty("container", out var c) ? ParseContainer(c) : null;
        var item = raw.TryGetProperty("item", out var i) ? ParseItem(i, true) : null;
        var range = ParseRange(raw, "range");
        var totalLength = OptionalInt(raw, "totalLength");
        var nextStart = OptionalInt(raw, "nextStart");
        return new ExternalResourceItemResult(container, item, Text(raw, "digest"),
            range, totalLength, nextStart, OptionalText(raw, "sensitivity"));
    }

    public async Task<ExternalResourceSearchResult> SearchAsync(
        string providerKey, long expectedGeneration, string containerId, string query, string? cursor,
        Func<bool>? stillAllowed, CancellationToken token)
    {
        var raw = await CallAsync(providerKey, expectedGeneration, "search",
            new ResourceSearchInput(containerId, query, cursor), stillAllowed, token, compact: true).ConfigureAwait(false);
        var container = raw.TryGetProperty("container", out var c) ? ParseContainer(c) : null;
        var hits = raw.TryGetProperty("hits", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray()
                .Select(ParseSearchHit)
                .OfType<ExternalResourceSearchHit>()
                .Take(ResourceGrantPolicy.MaxSearchHits)
                .ToArray()
            : [];
        return new ExternalResourceSearchResult(container, hits, OptionalText(raw, "nextCursor"), OptionalText(raw, "sensitivity"));
    }

    public async Task<ExternalResourceWriteProposeResult> ProposeWriteAsync(
        string providerKey, long expectedGeneration, string containerId, string itemId, string mode,
        string expectedDigest, string title, string proposedDigest, int proposedBytes,
        Func<bool>? stillAllowed, CancellationToken token)
    {
        var raw = await CallWriteAsync(providerKey, expectedGeneration, "propose",
            new ResourceWriteProposeInput(containerId, itemId, mode, expectedDigest, title, proposedDigest, proposedBytes),
            stillAllowed, token).ConfigureAwait(false);
        var container = raw.TryGetProperty("container", out var c) ? ParseContainer(c) : null;
        var item = raw.TryGetProperty("item", out var i) ? ParseItem(i, false) : null;
        return new ExternalResourceWriteProposeResult(
            Bool(raw, "ok"), Text(raw, "code", "PROVIDER_FAILED"), container, item,
            Text(raw, "currentDigest"), Text(raw, "detail", ""));
    }

    public async Task<ExternalResourceWriteApplyResult> ApplyWriteAsync(
        string providerKey, long expectedGeneration, string containerId, string itemId, string mode,
        string expectedDigest, string proposedDigest, string receiptId, string title, string body,
        Func<bool>? stillAllowed, CancellationToken token)
    {
        var raw = await CallWriteAsync(providerKey, expectedGeneration, "apply",
            new ResourceWriteApplyInput(containerId, itemId, mode, expectedDigest, proposedDigest, receiptId, title, body),
            stillAllowed, token).ConfigureAwait(false);
        var container = raw.TryGetProperty("container", out var c) ? ParseContainer(c) : null;
        var item = raw.TryGetProperty("item", out var i) ? ParseItem(i, false) : null;
        return new ExternalResourceWriteApplyResult(
            Bool(raw, "ok"), Text(raw, "code", "PROVIDER_FAILED"), container, item,
            Text(raw, "previousDigest"), Text(raw, "newDigest"), Text(raw, "contentDigest"), Text(raw, "detail", ""));
    }

    public async Task<ExternalManuscriptTypesetResult> TypesetManuscriptAsync(
        string manuscriptId, bool agentHasWriteGrant, int agentTurnCount, Func<bool>? stillAllowed, CancellationToken token)
    {
        try
        {
            var res = await center.TypesetManuscriptAsync(
                manuscriptId,
                TypesetInitiator.Agent,
                agentHasWriteGrant: agentHasWriteGrant,
                agentTurnCount: agentTurnCount,
                confirmConsentFromTrustedUi: false,
                agentStillGranted: stillAllowed,
                cancellationToken: token).ConfigureAwait(false);
            return new ExternalManuscriptTypesetResult(
                Ok: res.Ok,
                ManuscriptId: res.ManuscriptId,
                ManuscriptDigest: res.ManuscriptDigest,
                FormatVersion: res.FormatVersion,
                FormatMarkdown: res.FormatMarkdown,
                CheckedAt: res.CheckedAt,
                DestinationOrigin: res.DestinationOrigin,
                Issues: res.Issues.Select(i => new ExternalManuscriptTypesetIssue(
                    i.VolumeId, i.VolumeTitle, i.Volume, i.Line, i.Code, i.Message, i.Fix)).ToArray(),
                Stale: res.Stale);
        }
        catch (HostError err)
        {
            ExternalManuscriptTypesetStatus? status = null;
            try
            {
                var st = center.ManuscriptTypesetStatus(manuscriptId);
                status = new ExternalManuscriptTypesetStatus(
                    st.Ready, st.AccountSignedIn, st.AccountSlotConsented, st.ManuscriptConsented,
                    st.DestinationOrigin, st.AccountDisplayName, st.BlockingCode, st.BlockingMessage);
            }
            catch { }
            return new ExternalManuscriptTypesetResult(
                Ok: false,
                ManuscriptId: manuscriptId,
                ManuscriptDigest: "",
                FormatVersion: "",
                FormatMarkdown: "",
                CheckedAt: "",
                DestinationOrigin: status?.DestinationOrigin ?? "https://dengxia.ai",
                Issues: [],
                ErrorCode: err.Code,
                ErrorMessage: status?.BlockingMessage,
                Status: status);
        }
    }
}

internal sealed record ResourceListInput;
internal sealed record ResourceContainerInput(string ContainerId);
internal sealed record ResourceItemInput(string ContainerId, string ItemId);
internal sealed record ResourceItemRangeInput(string ContainerId, string ItemId, int? Start = null, int? End = null);
internal sealed record ResourceSearchInput(string ContainerId, string Query, string? Cursor = null);
internal sealed record ResourceWriteProposeInput(
    string ContainerId, string ItemId, string Mode, string ExpectedDigest,
    string Title, string ProposedDigest, int ProposedBytes);
internal sealed record ResourceWriteApplyInput(
    string ContainerId, string ItemId, string Mode, string ExpectedDigest,
    string ProposedDigest, string ReceiptId, string Title, string Body);
