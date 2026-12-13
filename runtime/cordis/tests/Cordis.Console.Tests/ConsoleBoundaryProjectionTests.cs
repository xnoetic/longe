using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Scripting;
using Cordis.Supervision;

namespace Cordis.Console.Tests;

/// <summary>
/// #1030 R04：Console state 的版本化边界/调用证据投影。
/// 覆盖注册表/证据来源缺席显式的不可用语义、两轴不合并、旧 epoch 与 activation
/// generation 不互替，以及投影只含声明字段（不泄漏凭据或原始 payload）。
/// </summary>
public class ConsoleBoundaryProjectionTests
{
    private static ConsoleApi CreateApi(Context context)
    {
        var packages = new DynamicPackageRegistry(
            (_, _) => throw new InvalidOperationException("state projection must not mount packages"));
        return new ConsoleApi(new StubManagement(), packages, new ConsoleLog(), context, "self", "owner");
    }

    private static async ValueTask<JsonObject> ReadStateAsync(ConsoleApi api)
    {
        var state = await api.InvokeAsync("state", new JsonObject());
        return Assert.IsType<JsonObject>(state);
    }

    private static BoundaryStateView View(
        BoundaryLifecycleState state = BoundaryLifecycleState.Ready,
        string? lastErrorCode = null) => new(
        new BoundaryIdentityView(
            AdapterKind: "mcp",
            InstanceId: "instance-1",
            MountId: "fiber-7",
            ActivationGeneration: 42,
            ConnectionEpoch: "epoch-9",
            ContractVersion: "mcp/2025-06-18"),
        state,
        new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero),
        "Longe.Mcp.McpServerConnection.Generations",
        lastErrorCode);

    [Fact]
    public async Task State_projects_boundary_entries_with_separate_activation_and_epoch()
    {
        await using var context = new Context();
        context.Provide<IBoundaryStateRegistry>(new FakeRegistry([View()]));
        var api = CreateApi(context);

        var state = await ReadStateAsync(api);
        var boundary = Assert.IsType<JsonObject>(state["boundary"]);
        Assert.Equal(ConsoleBoundaryProjection.Version, boundary["version"]!.GetValue<int>());
        Assert.True(boundary["available"]!.GetValue<bool>());
        var entry = Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(boundary["entries"])[0]);
        Assert.Equal("mcp", entry["adapterKind"]!.GetValue<string>());
        Assert.Equal("instance-1", entry["instanceId"]!.GetValue<string>());
        Assert.Equal("fiber-7", entry["mountId"]!.GetValue<string>());
        Assert.Equal(42, entry["activationGeneration"]!.GetValue<long>());
        Assert.Equal("epoch-9", entry["connectionEpoch"]!.GetValue<string>());
        Assert.Equal("mcp/2025-06-18", entry["contractVersion"]!.GetValue<string>());
        Assert.Equal("ready", entry["state"]!.GetValue<string>());
        Assert.Equal("Longe.Mcp.McpServerConnection.Generations", entry["source"]!.GetValue<string>());
        Assert.Null(entry["lastErrorCode"]);
    }

    [Fact]
    public async Task State_reports_absent_boundary_registry_as_unavailable_not_empty_success()
    {
        await using var context = new Context();
        var api = CreateApi(context);

        var state = await ReadStateAsync(api);
        var boundary = Assert.IsType<JsonObject>(state["boundary"]);
        Assert.False(boundary["available"]!.GetValue<bool>());
        Assert.Equal(ConsoleBoundaryProjection.RegistryAbsentReason, boundary["reason"]!.GetValue<string>());
        Assert.Empty(Assert.IsType<JsonArray>(boundary["entries"]));
    }

    [Fact]
    public async Task State_reports_boundary_registry_snapshot_failure_as_unavailable()
    {
        await using var context = new Context();
        context.Provide<IBoundaryStateRegistry>(new ThrowingRegistry());
        var api = CreateApi(context);

        var state = await ReadStateAsync(api);
        var boundary = Assert.IsType<JsonObject>(state["boundary"]);
        Assert.False(boundary["available"]!.GetValue<bool>());
        Assert.Equal("boundary-registry-failed", boundary["reason"]!.GetValue<string>());
        Assert.Empty(Assert.IsType<JsonArray>(boundary["entries"]));
    }

    [Fact]
    public async Task State_reports_absent_evidence_source_as_unavailable_without_history_claim()
    {
        await using var context = new Context();
        var api = CreateApi(context);

        var state = await ReadStateAsync(api);
        var evidence = Assert.IsType<JsonObject>(state["invocationEvidence"]);
        Assert.False(evidence["available"]!.GetValue<bool>());
        // 来源缺席是「不可观察」，不得据此断言权威不保留历史。
        Assert.Null(evidence["historyRetained"]);
        Assert.Null(evidence["authority"]);
        Assert.Equal(ConsoleBoundaryProjection.EvidenceSourceAbsentReason, evidence["reason"]!.GetValue<string>());
        Assert.Empty(Assert.IsType<JsonArray>(evidence["entries"]));
    }

    [Fact]
    public async Task State_projects_unknown_invocation_evidence_without_success_or_auto_retry()
    {
        await using var context = new Context();
        var entry = new ConsoleInvocationEvidenceEntryProjection(
            OperationId: "op-1",
            Attempt: 2,
            RowKey: "session-a:7",
            Boundary: new BoundaryIdentityView("mcp", "instance-1", "fiber-7", 42, "epoch-9", "mcp/2025-06-18"),
            DispatchStage: "request-sent",
            ObservationSource: "request-frame-write-completed",
            ExecutionCertainty: "outcome-unknown",
            DeliveryStatus: "delivery-unknown",
            BusinessOutcome: null,
            RetryDisposition: "manual-verification-required",
            QueryEntry: null,
            Cause: "transport-closed",
            ObservedAt: new DateTimeOffset(2026, 10, 24, 12, 0, 1, TimeSpan.Zero));
        context.Provide<IConsoleInvocationEvidenceSource>(new FakeEvidence(entry));
        var api = CreateApi(context);

        var state = await ReadStateAsync(api);
        var evidence = Assert.IsType<JsonObject>(state["invocationEvidence"]);
        Assert.True(evidence["available"]!.GetValue<bool>());
        Assert.True(evidence["historyRetained"]!.GetValue<bool>());
        Assert.Equal("session-event-store/test", evidence["authority"]!.GetValue<string>());
        var projected = Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(evidence["entries"])[0]);
        Assert.Equal("op-1", projected["operationId"]!.GetValue<string>());
        Assert.Equal(2, projected["attempt"]!.GetValue<int>());
        Assert.Equal("session-a:7", projected["rowKey"]!.GetValue<string>());
        Assert.Equal("request-sent", projected["dispatchStage"]!.GetValue<string>());
        Assert.Equal("request-frame-write-completed", projected["observationSource"]!.GetValue<string>());
        Assert.Equal("outcome-unknown", projected["executionCertainty"]!.GetValue<string>());
        Assert.Equal("delivery-unknown", projected["deliveryStatus"]!.GetValue<string>());
        Assert.Null(projected["businessOutcome"]);
        Assert.Equal("manual-verification-required", projected["retryDisposition"]!.GetValue<string>());
        Assert.Null(projected["queryEntry"]);
        Assert.Equal("transport-closed", projected["cause"]!.GetValue<string>());
        var identity = Assert.IsType<JsonObject>(projected["boundary"]);
        Assert.Equal("epoch-9", identity["connectionEpoch"]!.GetValue<string>());
        Assert.Equal(42, identity["activationGeneration"]!.GetValue<long>());
    }

    [Fact]
    public async Task State_rejects_unsupported_evidence_projection_version()
    {
        await using var context = new Context();
        context.Provide<IConsoleInvocationEvidenceSource>(new FakeEvidence(null, version: ConsoleBoundaryProjection.Version + 1));
        var api = CreateApi(context);

        var state = await ReadStateAsync(api);
        var evidence = Assert.IsType<JsonObject>(state["invocationEvidence"]);
        Assert.False(evidence["available"]!.GetValue<bool>());
        Assert.Equal(ConsoleBoundaryProjection.UnsupportedEvidenceVersionReason, evidence["reason"]!.GetValue<string>());
        Assert.Empty(Assert.IsType<JsonArray>(evidence["entries"]));
    }

    [Fact]
    public async Task State_reports_source_declared_unavailable_without_empty_success()
    {
        await using var context = new Context();
        context.Provide<IConsoleInvocationEvidenceSource>(new FakeEvidence(
            null, available: false, unavailableReason: "session-observation-unavailable:InvalidOperationException"));
        var api = CreateApi(context);

        var state = await ReadStateAsync(api);
        var evidence = Assert.IsType<JsonObject>(state["invocationEvidence"]);
        Assert.False(evidence["available"]!.GetValue<bool>());
        Assert.Equal(
            "session-observation-unavailable:InvalidOperationException",
            evidence["reason"]!.GetValue<string>());
        Assert.Null(evidence["historyRetained"]);
        Assert.Empty(Assert.IsType<JsonArray>(evidence["entries"]));
    }

    [Fact]
    public async Task Boundary_projection_carries_only_declared_fields()
    {
        await using var context = new Context();
        context.Provide<IBoundaryStateRegistry>(new FakeRegistry([View(lastErrorCode: "stale-generation")]));
        context.Provide<IConsoleInvocationEvidenceSource>(new FakeEvidence(new ConsoleInvocationEvidenceEntryProjection(
            "op-1", 1, "session-a:7", null, "local-precheck", "policy-decision", "definitely-not-dispatched", "not-delivered",
            null, "safe-to-retry-not-dispatched", null, null, new DateTimeOffset(2026, 10, 24, 12, 0, 2, TimeSpan.Zero))));
        var api = CreateApi(context);

        var state = await ReadStateAsync(api);
        var boundary = Assert.IsType<JsonObject>(state["boundary"]);
        var boundaryEntry = Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(boundary["entries"])[0]);
        Assert.Equal(
            new[]
            {
                "adapterKind", "instanceId", "mountId", "activationGeneration", "connectionEpoch",
                "contractVersion", "state", "observedAt", "source", "lastErrorCode",
            }.Order(StringComparer.Ordinal),
            boundaryEntry.Select(pair => pair.Key).Order(StringComparer.Ordinal));
        Assert.Equal("stale-generation", boundaryEntry["lastErrorCode"]!.GetValue<string>());

        var evidence = Assert.IsType<JsonObject>(state["invocationEvidence"]);
        var evidenceEntry = Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(evidence["entries"])[0]);
        Assert.Equal(
            new[]
            {
                "operationId", "attempt", "rowKey", "boundary", "dispatchStage", "observationSource",
                "executionCertainty", "deliveryStatus", "businessOutcome", "retryDisposition",
                "queryEntry", "cause", "observedAt",
            }.Order(StringComparer.Ordinal),
            evidenceEntry.Select(pair => pair.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Boundary_projection_reads_the_registry_exactly_once_per_state()
    {
        await using var context = new Context();
        var registry = new FakeRegistry([View()]);
        context.Provide<IBoundaryStateRegistry>(registry);
        var api = CreateApi(context);

        _ = await ReadStateAsync(api);
        Assert.Equal(1, registry.Snapshots);
    }

    private sealed class StubManagement : IConsoleManagement
    {
        public ValueTask<ConsolePanelState> GetStateAsync(CancellationToken cancellation = default)
            => ValueTask.FromResult(new ConsolePanelState(
                Source: "test",
                Yaml: "plugins: []",
                Revision: 1,
                Generation: 1,
                RegistryGeneration: 1,
                Health: "healthy",
                DisposalRequired: false,
                LastUpdate: null,
                Rows: [],
                Fibers: [],
                Services: [],
                Catalog: []));

        public ValueTask<ConsolePatchPreview> PreviewAsync(string yaml, CancellationToken cancellation = default)
            => throw new NotSupportedException();

        public ValueTask<ConsoleApplyResult> ApplyAsync(string yaml, long baseRevision, CancellationToken cancellation = default)
            => throw new NotSupportedException();

        public ValueTask<ConsoleFiberRestartResult> RestartFiberAsync(
            string fiberId, long generation, long expectedRevision, string? forbiddenRowId = null, CancellationToken cancellation = default)
            => throw new NotSupportedException();

        public ValueTask<ConsoleEnvPreview> PreviewEnvironmentAsync(string yaml, CancellationToken cancellation = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeRegistry(IReadOnlyList<BoundaryStateView> views) : IBoundaryStateRegistry
    {
        public int Snapshots { get; private set; }

        public IDisposable Register(string ownerId, Func<IReadOnlyList<BoundaryStateView>> factory)
            => throw new NotSupportedException();

        public IReadOnlyList<BoundaryStateView> Snapshot()
        {
            Snapshots++;
            return views;
        }
    }

    private sealed class ThrowingRegistry : IBoundaryStateRegistry
    {
        public IDisposable Register(string ownerId, Func<IReadOnlyList<BoundaryStateView>> factory)
            => throw new NotSupportedException();

        public IReadOnlyList<BoundaryStateView> Snapshot()
            => throw new InvalidOperationException("factory contract violated");
    }

    private sealed class FakeEvidence(
        ConsoleInvocationEvidenceEntryProjection? entry,
        int version = ConsoleBoundaryProjection.Version,
        bool available = true,
        string? unavailableReason = null) : IConsoleInvocationEvidenceSource
    {
        public int ProjectionVersion { get; } = version;

        public ValueTask<ConsoleInvocationEvidenceSnapshot> SnapshotAsync(CancellationToken cancellation = default)
            => ValueTask.FromResult(new ConsoleInvocationEvidenceSnapshot(
                available,
                unavailableReason,
                "session-event-store/test",
                true,
                entry is null ? [] : [entry]));
    }
}
