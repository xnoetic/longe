using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cordis;
using Longe.Core;

namespace Longe.Extensions;

/// <summary>Whether a package starts the current version or replaces it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CordisDynamicRunMode>))]
public enum CordisDynamicRunMode
{
    /// <summary>Start the current version.</summary>
    [JsonStringEnumMemberName("run")]
    Run,

    /// <summary>Replace the current version.</summary>
    [JsonStringEnumMemberName("update")]
    Update,
}

/// <summary>Persisted state of the latest activation attempt.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CordisRunStatus>))]
public enum CordisRunStatus
{
    /// <summary>Waiting on an explicit user decision.</summary>
    [JsonStringEnumMemberName("awaiting-approval")]
    AwaitingApproval,

    /// <summary>Host half is starting.</summary>
    [JsonStringEnumMemberName("starting-host")]
    StartingHost,

    /// <summary>Host half is live; Client activation is pending.</summary>
    [JsonStringEnumMemberName("client-pending")]
    ClientPending,

    /// <summary>Both declared halves are live.</summary>
    [JsonStringEnumMemberName("running")]
    Running,

    /// <summary>At least one half is parked on missing services.</summary>
    [JsonStringEnumMemberName("waiting")]
    Waiting,

    /// <summary>The user declined the activation request.</summary>
    [JsonStringEnumMemberName("rejected")]
    Rejected,

    /// <summary>The activation failed.</summary>
    [JsonStringEnumMemberName("failed")]
    Failed,

    /// <summary>The pending request was cancelled before settlement.</summary>
    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    /// <summary>The plugin was stopped.</summary>
    [JsonStringEnumMemberName("stopped")]
    Stopped,
}

/// <summary>Lifecycle state of one platform half within an activation attempt.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CordisHalfStatus>))]
public enum CordisHalfStatus
{
    /// <summary>This package does not declare the half.</summary>
    [JsonStringEnumMemberName("absent")]
    Absent,

    /// <summary>The half is being activated.</summary>
    [JsonStringEnumMemberName("pending")]
    Pending,

    /// <summary>The half was stopped.</summary>
    [JsonStringEnumMemberName("stopped")]
    Stopped,

    /// <summary>The half is live.</summary>
    [JsonStringEnumMemberName("running")]
    Running,

    /// <summary>The half is parked on missing services.</summary>
    [JsonStringEnumMemberName("waiting")]
    Waiting,

    /// <summary>The half failed.</summary>
    [JsonStringEnumMemberName("failed")]
    Failed,
}

/// <summary>Stage of one activation attempt that produced a diagnostic.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CordisRunPhase>))]
public enum CordisRunPhase
{
    /// <summary>The approval gesture failed.</summary>
    [JsonStringEnumMemberName("approval")]
    Approval,

    /// <summary>The Host half failed to load.</summary>
    [JsonStringEnumMemberName("host-load")]
    HostLoad,

    /// <summary>The Host half apply failed.</summary>
    [JsonStringEnumMemberName("host-apply")]
    HostApply,

    /// <summary>The Client half failed to load.</summary>
    [JsonStringEnumMemberName("client-load")]
    ClientLoad,

    /// <summary>The Client half apply failed.</summary>
    [JsonStringEnumMemberName("client-apply")]
    ClientApply,

    /// <summary>The Client half failed while rendering.</summary>
    [JsonStringEnumMemberName("client-render")]
    ClientRender,
}

/// <summary>How a model-driven Client activation request left the pending state.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RequestRunOutcome>))]
public enum RequestRunOutcome
{
    /// <summary>The user approved activation.</summary>
    [JsonStringEnumMemberName("approved")]
    Approved,

    /// <summary>A no-approval request completed.</summary>
    [JsonStringEnumMemberName("completed")]
    Completed,

    /// <summary>The user rejected activation.</summary>
    [JsonStringEnumMemberName("rejected")]
    Rejected,

    /// <summary>The request was cancelled before settlement.</summary>
    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    /// <summary>Activation failed after approval.</summary>
    [JsonStringEnumMemberName("failed")]
    Failed,
}

/// <summary>Lifecycle response status of a run/settle call.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CordisRunResponseStatus>))]
public enum CordisRunResponseStatus
{
    /// <summary>Activation awaits an explicit user decision.</summary>
    [JsonStringEnumMemberName("awaiting-approval")]
    AwaitingApproval,

    /// <summary>Activation is starting in a Client.</summary>
    [JsonStringEnumMemberName("starting")]
    Starting,

    /// <summary>Activation completed synchronously.</summary>
    [JsonStringEnumMemberName("running")]
    Running,
}

/// <summary>Refusal reason vocabulary shared by run/settle responses and resolutions.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CordisRunFailureReason>))]
public enum CordisRunFailureReason
{
    /// <summary>No such plugin, or another Session owns it.</summary>
    [JsonStringEnumMemberName("plugin-missing")]
    PluginMissing,

    /// <summary>No such package version on the plugin.</summary>
    [JsonStringEnumMemberName("package-missing")]
    PackageMissing,

    /// <summary>The mode does not fit the current version pointer.</summary>
    [JsonStringEnumMemberName("invalid-mode")]
    InvalidMode,

    /// <summary>Another activation is already pending or in flight.</summary>
    [JsonStringEnumMemberName("transition-in-flight")]
    TransitionInFlight,

    /// <summary>The Host half failed.</summary>
    [JsonStringEnumMemberName("host-half-failed")]
    HostHalfFailed,

    /// <summary>The Client half failed.</summary>
    [JsonStringEnumMemberName("client-half-failed")]
    ClientHalfFailed,

    /// <summary>The user declined the request.</summary>
    [JsonStringEnumMemberName("rejected")]
    Rejected,

    /// <summary>The request was cancelled.</summary>
    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    /// <summary>The plugin is not running.</summary>
    [JsonStringEnumMemberName("not-running")]
    NotRunning,
}

/// <summary>Error fields preserved across the Host/Client transport.</summary>
/// <param name="Message">Original error message.</param>
/// <param name="Stack">Original stack when the thrown value supplied one.</param>
public sealed record CordisErrorDetails(
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("stack"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Stack)
{
    /// <summary>Extracts the wire error details of an exception.</summary>
    public static CordisErrorDetails Of(Exception error)
        => new(error.Message, error.StackTrace);
}

/// <summary>One platform half within an activation attempt.</summary>
public sealed class CordisHalfState
{
    /// <summary>Lifecycle state of this half.</summary>
    [JsonPropertyName("status")]
    public CordisHalfStatus Status { get; set; }

    /// <summary>Services still needed by a successfully created Fiber.</summary>
    [JsonPropertyName("waitingFor")]
    public List<string> WaitingFor { get; set; } = [];

    /// <summary>Failure text for this half.</summary>
    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }
}

/// <summary>Structured failure associated with an exact activation attempt.</summary>
public sealed class CordisRunDiagnostic
{
    /// <summary>Stage that failed.</summary>
    [JsonPropertyName("phase")]
    public required CordisRunPhase Phase { get; init; }

    /// <summary>Original failure text.</summary>
    [JsonPropertyName("message")]
    public required string Message { get; init; }

    /// <summary>Original failure stack when available.</summary>
    [JsonPropertyName("stack")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stack { get; init; }

    /// <summary>Stable Plugin identity.</summary>
    [JsonPropertyName("pluginId")]
    public required string PluginId { get; init; }

    /// <summary>Immutable Package identity.</summary>
    [JsonPropertyName("packageId")]
    public required string PackageId { get; init; }

    /// <summary>Exact attempt identity.</summary>
    [JsonPropertyName("pluginRunId")]
    public required string PluginRunId { get; init; }
}

/// <summary>Latest activation attempt retained independently from the physical run.</summary>
public sealed class DynamicCordisRunAttempt
{
    /// <summary>Exact attempt identity.</summary>
    [JsonPropertyName("pluginRunId")]
    public required string PluginRunId { get; init; }

    /// <summary>Target Package.</summary>
    [JsonPropertyName("packageId")]
    public required string PackageId { get; init; }

    /// <summary>Explicit run/update intent.</summary>
    [JsonPropertyName("mode")]
    public required CordisDynamicRunMode Mode { get; init; }

    /// <summary>Current attempt state.</summary>
    [JsonPropertyName("status")]
    public CordisRunStatus Status { get; set; }

    /// <summary>Pending Client activation request; it represents approval only when RequiresApproval is true.</summary>
    [JsonPropertyName("approvalRequestId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApprovalRequestId { get; set; }

    /// <summary>Whether the pending Client activation requires a user decision.</summary>
    [JsonPropertyName("requiresApproval")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RequiresApproval { get; set; }

    /// <summary>Host-half state.</summary>
    [JsonPropertyName("host")]
    public required CordisHalfState Host { get; set; }

    /// <summary>Client-half state.</summary>
    [JsonPropertyName("client")]
    public required CordisHalfState Client { get; set; }

    /// <summary>Most recent failure.</summary>
    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CordisRunDiagnostic? Error { get; set; }
}

/// <summary>One Host method exposed to this package's Client half.</summary>
public delegate ValueTask<JsonNode?> DynamicCordisHandler(JsonNode? args);

/// <summary>One live activation and everything its teardown owns.</summary>
public sealed class DynamicCordisRun
{
    /// <summary>Exact activation identity.</summary>
    public required string PluginRunId { get; init; }

    /// <summary>Immutable package version being run.</summary>
    public required string PackageId { get; init; }

    /// <summary>Host-half mount handle, absent for Client-only packages.</summary>
    public PluginHandle? Fiber { get; set; }

    /// <summary>Active Host methods; handler registration and the inspect surface cross threads.</summary>
    public ConcurrentDictionary<string, DynamicCordisHandler> Handlers { get; } = new(StringComparer.Ordinal);

    /// <summary>Method registration cleanup.</summary>
    public List<IDisposable> HandlerDisposers { get; } = [];

    /// <summary>Runtime failures already sent to the owning Agent during this activation.</summary>
    public ConcurrentDictionary<string, byte> ReportedRuntimeErrors { get; } = new(StringComparer.Ordinal);

    /// <summary>Last render failure observed for this version's current run.</summary>
    public DynamicCordisRenderFailure? RenderFailure { get; set; }

    /// <summary>Approval whose transition started this run, when model-driven.</summary>
    public string? StartedForRequest { get; set; }
}

/// <summary>One immutable package version.</summary>
public sealed class DynamicCordisDefinition
{
    /// <summary>Package identity.</summary>
    public required string PackageId { get; init; }

    /// <summary>Package label.</summary>
    public required string Name { get; init; }

    /// <summary>User-facing purpose.</summary>
    public required string Purpose { get; init; }

    /// <summary>Host source.</summary>
    public string? HostCode { get; init; }

    /// <summary>Client source.</summary>
    public string? ClientCode { get; init; }
}

/// <summary>Stable plugin instance containing immutable package versions.</summary>
public sealed class DynamicCordisPlugin
{
    /// <summary>Stable identity.</summary>
    public required string PluginId { get; init; }

    /// <summary>Owning session.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>
    /// Versions in define order. All access must hold <c>lock (Packages)</c>:
    /// writes arrive on agent tool threads while the inspect surface and the
    /// web remote face enumerate on their own threads; define order is part of
    /// the contract, so this is not a <see cref="ConcurrentDictionary{TKey, TValue}"/>.
    /// </summary>
    public Dictionary<string, DynamicCordisDefinition> Packages { get; } = new(StringComparer.Ordinal);

    /// <summary>Client-bearing Packages individually authorized by the user.</summary>
    public HashSet<string> ApprovedClientPackages { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether one user decision authorized future Package versions of this Plugin.</summary>
    public bool ClientVersionUpdatesApproved { get; set; }

    /// <summary>Last successfully activated version.</summary>
    public string? CurrentPackageId { get; set; }

    /// <summary>Failed or in-progress target version.</summary>
    public string? NextPackageId { get; set; }

    /// <summary>Current activation.</summary>
    public DynamicCordisRun? Run { get; set; }

    /// <summary>Latest activation attempt, including approval and asynchronous failure state.</summary>
    public DynamicCordisRunAttempt? LatestRun { get; set; }
}

/// <summary>One suspended model-driven activation.</summary>
public sealed class DynamicCordisPendingRequest
{
    /// <summary>Session whose model requested this activation.</summary>
    public required SessionId AgentId { get; init; }

    /// <summary>Stable Plugin identity.</summary>
    public required string PluginId { get; init; }

    /// <summary>Immutable Package identity.</summary>
    public required string PackageId { get; init; }

    /// <summary>Exact activation identity.</summary>
    public required string PluginRunId { get; init; }

    /// <summary>Explicit lifecycle intent.</summary>
    public required CordisDynamicRunMode Mode { get; init; }

    /// <summary>Whether this request must wait for an explicit user decision.</summary>
    public required bool RequiresApproval { get; init; }
}

/// <summary>Request accepted by <c>define</c>; it never crosses the Remote transport.</summary>
public sealed class DynamicCordisDefineRequest
{
    /// <summary>Session that owns the plugin.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Create a plugin or append to an existing one.</summary>
    public required DynamicCordisPluginSelector Plugin { get; init; }

    /// <summary>Package label.</summary>
    public required string Name { get; init; }

    /// <summary>User-facing purpose.</summary>
    public required string Purpose { get; init; }

    /// <summary>At least one source half.</summary>
    public required DynamicCordisCode Code { get; init; }
}

/// <summary>Whether <c>define</c> creates a Plugin or appends to one.</summary>
public sealed class DynamicCordisPluginSelector
{
    /// <summary>Creates a selector that mints a fresh Plugin under a semantic prefix.</summary>
    public static DynamicCordisPluginSelector New(string idPrefix)
        => new() { Kind = "new", IdPrefix = idPrefix };

    /// <summary>Creates a selector that appends a Package to an existing Plugin.</summary>
    public static DynamicCordisPluginSelector Existing(string pluginId)
        => new() { Kind = "existing", PluginId = pluginId };

    /// <summary>"new" or "existing".</summary>
    public required string Kind { get; init; }

    /// <summary>3–6 lowercase letters for a new Plugin.</summary>
    public string? IdPrefix { get; init; }

    /// <summary>Stable Plugin identity for an existing Plugin.</summary>
    public string? PluginId { get; init; }
}

/// <summary>The two source halves of a Package; at least one must be present.</summary>
public sealed class DynamicCordisCode
{
    /// <summary>Host C# source compiled into a collectible assembly.</summary>
    public string? Host { get; init; }

    /// <summary>Browser JavaScript source served to Client pages verbatim.</summary>
    public string? Client { get; init; }
}

/// <summary>Successful <c>define</c> result.</summary>
public sealed record DynamicCordisDefineReceipt(
    [property: JsonPropertyName("pluginId")] string PluginId,
    [property: JsonPropertyName("packageId")] string PackageId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("purpose")] string Purpose,
    [property: JsonPropertyName("hasHostHalf")] bool HasHostHalf,
    [property: JsonPropertyName("hasClientHalf")] bool HasClientHalf);

/// <summary>Source-free modification context for an explicit <c>@pluginId</c> reference.</summary>
public class DynamicCordisReference
{
    /// <summary>Stable plugin instance.</summary>
    [JsonPropertyName("pluginId")]
    public required string PluginId { get; init; }

    /// <summary>Preferred modification base.</summary>
    [JsonPropertyName("packageId")]
    public required string PackageId { get; init; }

    /// <summary>Package label.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>User-facing purpose.</summary>
    [JsonPropertyName("purpose")]
    public required string Purpose { get; init; }

    /// <summary>Last package that completed activation successfully.</summary>
    [JsonPropertyName("currentPackageId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentPackageId { get; init; }

    /// <summary>Package selected for a failed or in-progress transition.</summary>
    [JsonPropertyName("nextPackageId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextPackageId { get; init; }

    /// <summary>Current activation, absent while stopped.</summary>
    [JsonPropertyName("activeRun")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DynamicCordisActiveRun? ActiveRun { get; init; }

    /// <summary>Latest activation attempt.</summary>
    [JsonPropertyName("latestRun")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DynamicCordisRunAttempt? LatestRun { get; init; }
}

/// <summary>One exact live activation pointer.</summary>
public sealed record DynamicCordisActiveRun(
    [property: JsonPropertyName("pluginRunId")] string PluginRunId,
    [property: JsonPropertyName("packageId")] string PackageId);

/// <summary>Source-free Plugin summary returned by layered self inspection.</summary>
public sealed class DynamicCordisPluginInspection : DynamicCordisReference
{
    /// <summary>Immutable Package summaries in define order.</summary>
    [JsonPropertyName("packages")]
    public required IReadOnlyList<DynamicCordisPackageSummary> Packages { get; init; }
}

/// <summary>Exact immutable Package metadata and source returned by explicit inspection.</summary>
public sealed class DynamicCordisPackageInspection : DynamicCordisReference
{
    /// <summary>Host and Client function bodies stored for this Package.</summary>
    [JsonPropertyName("code")]
    public required DynamicCordisCode Code { get; init; }
}

/// <summary>Source-free Package summary inside a Plugin inspection.</summary>
public sealed record DynamicCordisPackageSummary(
    [property: JsonPropertyName("packageId")] string PackageId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("purpose")] string Purpose,
    [property: JsonPropertyName("hasHostHalf")] bool HasHostHalf,
    [property: JsonPropertyName("hasClientHalf")] bool HasClientHalf);

/// <summary>Host-only snapshot row consumed by inspect and tool result rendering.</summary>
public sealed class DynamicCordisSnapshotRow
{
    /// <summary>Stable plugin instance.</summary>
    public required string PluginId { get; init; }

    /// <summary>Last successfully activated version.</summary>
    public string? CurrentPackageId { get; init; }

    /// <summary>Failed or in-progress target version.</summary>
    public string? NextPackageId { get; init; }

    /// <summary>Immutable Package summaries in define order.</summary>
    public required IReadOnlyList<DynamicCordisPackageSummary> Packages { get; init; }

    /// <summary>Current activation with Host-only detail, absent while stopped.</summary>
    public DynamicCordisSnapshotRun? ActiveRun { get; init; }

    /// <summary>Latest activation attempt.</summary>
    public DynamicCordisRunAttempt? LatestRun { get; init; }
}

/// <summary>Host-only active-run detail inside a snapshot row.</summary>
public sealed class DynamicCordisSnapshotRun
{
    /// <summary>Exact activation identity.</summary>
    public required string PluginRunId { get; init; }

    /// <summary>Immutable package version being run.</summary>
    public required string PackageId { get; init; }

    /// <summary>Host-half mount handle, absent for Client-only packages.</summary>
    public PluginHandle? Fiber { get; init; }

    /// <summary>Active Host methods.</summary>
    public required IReadOnlyList<string> Handlers { get; init; }

    /// <summary>Last render failure observed for this run.</summary>
    public DynamicCordisRenderFailure? RenderFailure { get; init; }
}

/// <summary>One pending model-driven Client activation forwarded to browser pages.</summary>
public sealed record DynamicCordisRunRequest(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("agentId")] string AgentId,
    [property: JsonPropertyName("pluginId")] string PluginId,
    [property: JsonPropertyName("packageId")] string PackageId,
    [property: JsonPropertyName("mode")] CordisDynamicRunMode Mode,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("purpose")] string Purpose,
    [property: JsonPropertyName("requiresApproval")] bool RequiresApproval);

/// <summary>One settled model-driven Client activation request broadcast to all pages.</summary>
public sealed record DynamicCordisRequestResolved(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("outcome")] RequestRunOutcome Outcome);

/// <summary>One activation withdrawn from every page.</summary>
public sealed record DynamicCordisRetracted(
    [property: JsonPropertyName("pluginId")] string PluginId,
    [property: JsonPropertyName("packageId")] string PackageId,
    [property: JsonPropertyName("pluginRunId")] string PluginRunId);

/// <summary>One stable plugin row in the frame-wide inventory.</summary>
public sealed class DynamicCordisInventoryRow
{
    /// <summary>Stable plugin instance.</summary>
    [JsonPropertyName("pluginId")]
    public required string PluginId { get; init; }

    /// <summary>Session that owns this plugin.</summary>
    [JsonPropertyName("agentId")]
    public required string AgentId { get; init; }

    /// <summary>Immutable versions in define order.</summary>
    [JsonPropertyName("packages")]
    public required IReadOnlyList<DynamicCordisPackageSummary> Packages { get; init; }

    /// <summary>Last package that completed activation successfully.</summary>
    [JsonPropertyName("currentPackageId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentPackageId { get; init; }

    /// <summary>Package selected for a failed or in-progress transition.</summary>
    [JsonPropertyName("nextPackageId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextPackageId { get; init; }

    /// <summary>Current activation, absent while stopped.</summary>
    [JsonPropertyName("activeRun")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DynamicCordisActiveRun? ActiveRun { get; init; }

    /// <summary>Latest activation attempt, including pending approval and diagnostics.</summary>
    [JsonPropertyName("latestRun")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DynamicCordisRunAttempt? LatestRun { get; init; }
}

/// <summary>Answer to removing a plugin and all of its package versions.</summary>
public sealed record DynamicCordisUndefineReceipt
{
    /// <summary>Whether removal succeeded.</summary>
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    /// <summary>Whether removal stopped an active run.</summary>
    [JsonPropertyName("wasRunning")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? WasRunning { get; init; }

    /// <summary>Failure reason when not <see cref="Ok"/>.</summary>
    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    /// <summary>Failure text when not <see cref="Ok"/>.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }
}

/// <summary>One render failure observed after a Client half loaded.</summary>
public sealed record DynamicCordisRenderFailure(
    [property: JsonPropertyName("slot")] string Slot,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("stack"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Stack,
    [property: JsonPropertyName("abdicated")] bool Abdicated);

/// <summary>Result shared by model-driven and panel-driven activation.</summary>
public sealed class DynamicCordisRunResponse
{
    /// <summary>Whether the activation advanced.</summary>
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    /// <summary>Whether activation completed, is starting in a Client, or awaits approval.</summary>
    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CordisRunResponseStatus? Status { get; init; }

    /// <summary>Stable plugin instance.</summary>
    [JsonPropertyName("pluginId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginId { get; init; }

    /// <summary>Immutable Package version activated.</summary>
    [JsonPropertyName("packageId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PackageId { get; init; }

    /// <summary>Exact activation identity.</summary>
    [JsonPropertyName("pluginRunId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginRunId { get; init; }

    /// <summary>Missing Host services; a parked Fiber is a successful activation.</summary>
    [JsonPropertyName("waitingFor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? WaitingFor { get; init; }

    /// <summary>Missing Client services reported by the approving page.</summary>
    [JsonPropertyName("clientWaitingFor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ClientWaitingFor { get; init; }

    /// <summary>Last fully successful Package.</summary>
    [JsonPropertyName("currentPackageId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentPackageId { get; init; }

    /// <summary>Selected transition target.</summary>
    [JsonPropertyName("nextPackageId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextPackageId { get; init; }

    /// <summary>Explicit lifecycle intent.</summary>
    [JsonPropertyName("mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CordisDynamicRunMode? Mode { get; init; }

    /// <summary>Failure reason when not <see cref="Ok"/>.</summary>
    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    /// <summary>Failure text when not <see cref="Ok"/>.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>Original failure stack when available.</summary>
    [JsonPropertyName("stack")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stack { get; init; }
}

/// <summary>Result of stopping a Plugin without deleting its Packages.</summary>
public sealed record DynamicCordisStopResponse
{
    /// <summary>Whether a run was stopped.</summary>
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    /// <summary>Failure reason when not <see cref="Ok"/>.</summary>
    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    /// <summary>Failure text when not <see cref="Ok"/>.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }
}

/// <summary>Result of bringing up the Host half before loading the Client half.</summary>
public sealed class DynamicCordisHostHalfResult
{
    /// <summary>Whether the Host half is live.</summary>
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    /// <summary>Stable plugin instance.</summary>
    [JsonPropertyName("pluginId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginId { get; init; }

    /// <summary>Immutable Package version activated.</summary>
    [JsonPropertyName("packageId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PackageId { get; init; }

    /// <summary>Exact activation identity.</summary>
    [JsonPropertyName("pluginRunId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginRunId { get; init; }

    /// <summary>Missing Host services; a parked Fiber is a successful activation.</summary>
    [JsonPropertyName("waitingFor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? WaitingFor { get; init; }

    /// <summary>False when a panel merely attaches this page to an already active run; absent on failure.</summary>
    [JsonPropertyName("startedHere")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? StartedHere { get; init; }

    /// <summary>Failure text when not <see cref="Ok"/>.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>Original failure stack when available.</summary>
    [JsonPropertyName("stack")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stack { get; init; }
}

/// <summary>Client-half source for one exact activation.</summary>
public sealed record DynamicCordisClientSource(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("pluginId")] string PluginId,
    [property: JsonPropertyName("packageId")] string PackageId,
    [property: JsonPropertyName("pluginRunId")] string PluginRunId);

/// <summary>Browser verdict used for both approved tool runs and panel runs.</summary>
public sealed record DynamicCordisRunResolution
{
    /// <summary>Whether the Client half activated.</summary>
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    /// <summary>Exact activation identity.</summary>
    [JsonPropertyName("pluginRunId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginRunId { get; init; }

    /// <summary>Missing Client services on success.</summary>
    [JsonPropertyName("waitingFor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? WaitingFor { get; init; }

    /// <summary>Failure reason vocabulary when not <see cref="Ok"/>.</summary>
    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    /// <summary>Whether this page created the failed activation instead of attaching to it.</summary>
    [JsonPropertyName("startedHere")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? StartedHere { get; init; }

    /// <summary>Failure text.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>Original failure stack when available.</summary>
    [JsonPropertyName("stack")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stack { get; init; }

    /// <summary>Decodes the Client resolution payload arriving over the remote face.</summary>
    public static DynamicCordisRunResolution Parse(JsonNode? payload)
    {
        if (payload is not JsonObject record)
        {
            return new DynamicCordisRunResolution
            {
                Ok = false,
                Reason = "client-half-failed",
                Message = "run resolution is not an object",
            };
        }

        var ok = record.TryGetPropertyValue("ok", out var okNode)
            && KindOf(okNode) == JsonValueKind.True;
        return new DynamicCordisRunResolution
        {
            Ok = ok,
            PluginRunId = String(record, "pluginRunId"),
            WaitingFor = StringList(record, "waitingFor"),
            Reason = String(record, "reason"),
            StartedHere = record.TryGetPropertyValue("startedHere", out var startedHere)
                && KindOf(startedHere) is JsonValueKind.True or JsonValueKind.False
                && startedHere is JsonValue startedHereValue
                && startedHereValue.TryGetValue<bool>(out var flag)
                ? flag
                : null,
            Message = String(record, "message"),
            Stack = String(record, "stack"),
        };

        static string? String(JsonObject record, string key)
            => record.TryGetPropertyValue(key, out var node)
                && KindOf(node) == JsonValueKind.String
                && node is JsonValue value
                && value.TryGetValue<string>(out var text)
                ? text
                : null;

        static List<string>? StringList(JsonObject record, string key)
            => record.TryGetPropertyValue(key, out var node) && node is JsonArray array
                ? array.Select(entry =>
                        KindOf(entry) == JsonValueKind.String
                        && entry is JsonValue value
                        && value.TryGetValue<string>(out var text)
                            ? text
                            : "")
                    .ToList()
                : null;

        static JsonValueKind KindOf(JsonNode? node)
        {
            try
            {
                return node?.GetValueKind() ?? JsonValueKind.Null;
            }
            catch (InvalidOperationException)
            {
                return JsonValueKind.Undefined;
            }
        }
    }
}

/// <summary>Whether a Client activation resolution reached the still-pending request.</summary>
public sealed record DynamicCordisResolveAck(
    [property: JsonPropertyName("accepted")] bool Accepted);

/// <summary>Result of routing one Client call to the active Host half.</summary>
public sealed class DynamicCordisInvokeResult
{
    /// <summary>Whether the handler produced a value.</summary>
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    /// <summary>Handler JSON result on success.</summary>
    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? Value { get; init; }

    /// <summary>Failure code when not <see cref="Ok"/>.</summary>
    [JsonPropertyName("code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }

    /// <summary>Failure text when not <see cref="Ok"/>.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>Original failure stack when available.</summary>
    [JsonPropertyName("stack")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stack { get; init; }
}
