using System.Text.Json.Nodes;
using Longe.Core;

namespace Longe.Extensions;

/// <summary>
/// Dynamic Cordis Plugin runner contract consumed by remote faces and host callers.
/// </summary>
public interface IDynamicCordisRunner
{
    /// <summary>Remove a Plugin from the user panel and queue the resulting state change for the model's next step.</summary>
    ValueTask<DynamicCordisUndefineReceipt> UndefineFromPanelAsync(IAgent agent, string pluginId);

    /// <summary>Start Host code for an approved request or a direct panel gesture.</summary>
    ValueTask<DynamicCordisHostHalfResult> RunHostHalfAsync(
        IAgent agent,
        string pluginId,
        string packageId,
        CordisDynamicRunMode mode,
        string? requestId,
        bool approveFutureVersions);

    /// <summary>Fetch Client code for the exact active run.</summary>
    DynamicCordisClientSource GetClientCode(IAgent agent, string pluginId, string pluginRunId);

    /// <summary>Resolve one model-driven Client activation request.</summary>
    ValueTask<DynamicCordisResolveAck> ResolveRequestRunAsync(
        string requestId,
        DynamicCordisRunResolution resolution);

    /// <summary>Settle a direct panel run after this page loaded or failed its Client half.</summary>
    ValueTask<DynamicCordisRunResponse> SettleUserRunAsync(
        IAgent agent,
        string pluginId,
        DynamicCordisRunResolution resolution);

    /// <summary>Stop a Plugin from the user panel and queue the resulting state change for the model's next step.</summary>
    ValueTask<DynamicCordisStopResponse> StopFromPanelAsync(IAgent agent, string pluginId);

    /// <summary>Replace the Host mirror of the Client inspect provider directory.</summary>
    void SyncInspectManifest(IReadOnlyList<CordisInspectProviderManifest> providers);

    /// <summary>Claim one pending Client inspect query with its live result.</summary>
    CordisInspectResolveAck ResolveInspectQuery(
        IAgent agent,
        string requestId,
        CordisInspectQueryResolution resolution);

    /// <summary>Frame-wide inventory, grouped as one row per stable Plugin.</summary>
    IReadOnlyList<DynamicCordisInventoryRow> Inventory();

    /// <summary>Record a post-load render failure for the exact active run.</summary>
    ValueTask ReportRenderFailureAsync(
        IAgent agent,
        string pluginId,
        string pluginRunId,
        DynamicCordisRenderFailure failure);

    /// <summary>Report a Client guard rejection that happened after the Package completed activation.</summary>
    ValueTask ReportClientGuardFailureAsync(
        IAgent agent,
        string pluginId,
        string pluginRunId,
        CordisErrorDetails failure);

    /// <summary>Invoke an active Host method while rejecting stale Client runs.</summary>
    ValueTask<DynamicCordisInvokeResult> InvokeAsync(
        string pluginId,
        string pluginRunId,
        string method,
        JsonNode? args);
}
