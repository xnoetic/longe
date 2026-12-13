using System.Text.Json.Nodes;
using Cordis;
using Longe.Core;
using Longe.Core.Agent;
using Longe.Core.Session;
using Longe.Core.Tools;

namespace Longe.Extensions.Tests;

/// <summary>
/// Devin #533/#534/#535 regression: inspect surface concurrent reads, lossless-JSON
/// number semantics, and fire-and-forget steer/inject observation.
/// </summary>
public class DynamicCordisRunnerRegressionTests
{
    private const string ProbeSource = """
        public sealed class ApprovalProbe : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context)
            {
            }
        }
        """;

    /// <summary>#534: CLR 数字与 JsonElement 数字走同一套精确判定。</summary>
    [Theory]
    [InlineData("5")]                    // CLR int
    [InlineData("5.5")]                  // CLR double (non-integral)
    [InlineData("9007199254740993")]     // CLR long — must NOT be silently rounded; rejected
    [InlineData("1e30")]                 // finite non-integral, JsonElement path
    public void LosslessJson_accepts_and_rejects_the_right_numbers(string literal)
    {
        // CLR 包裹的 int/long：过去被 TryGetValue<double> 误拒。
        Assert.True(JsonSchemaSubset.IsLosslessJsonValue(JsonValue.Create(5)));
        Assert.True(JsonSchemaSubset.IsLosslessJsonValue(JsonValue.Create(5L)));
        Assert.True(JsonSchemaSubset.IsLosslessJsonValue(JsonValue.Create(5.5)));

        // 超出 double 精确域的整数（雪花 ID 路径）必须被拒绝，不能静默舍入。
        Assert.False(JsonSchemaSubset.IsLosslessJsonValue(JsonValue.Create(9007199254740993L)));
        Assert.False(JsonSchemaSubset.IsLosslessJsonValue(JsonValue.Create(18446744073709551615UL)));

        // JsonElement 背板：>2^53 整数与无法 double 往返的 decimal 同判。
        var parsed = JsonNode.Parse($"[{literal}]")![0];
        var expected = literal is "9007199254740993" ? false : true;
        Assert.Equal(expected, JsonSchemaSubset.IsLosslessJsonValue(parsed));
    }

    /// <summary>#534: -0 在 schema 语义下仍按上游 Object.is(-0) 排除。</summary>
    [Fact]
    public void LosslessJson_negative_zero_stays_excluded_for_schema()
    {
        Assert.False(JsonSchemaSubset.IsLosslessJsonValue(JsonValue.Create(-0.0)));
        Assert.False(JsonSchemaSubset.IsLosslessJsonValue(JsonNode.Parse("[-0]")![0]));
    }

    /// <summary>#533: 检视面在 run 活跃时读取 handlers/packages，并发停/取消不得炸掉。</summary>
    [Fact]
    public async Task Snapshot_and_Inventory_under_concurrent_stop_do_not_throw()
    {
        await using var context = new Context();
        await MountAsync(context, new InMemorySessionPlugin());
        await MountAsync(context, new AgentRegistryPlugin());
        await MountAsync(context, new ToolRegistryPlugin());
        await using var runner = new DynamicCordisRunnerService(context);
        var session = context.Require<ISession>();
        await session.AppendAsync(SessionEventTypes.TurnStart, new TurnStartEventData(1));
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new FaultingStubAgent(session, owner.Token);
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);

        var receipt = await runner.DefineAsync(new DynamicCordisDefineRequest
        {
            SessionId = session.Id,
            Plugin = DynamicCordisPluginSelector.New("probe"),
            Name = "Probe",
            Purpose = "concurrency probe",
            Code = new DynamicCordisCode { Host = ProbeSource },
        });

        var started = await runner.RunAsync(agent, receipt.PluginId, receipt.PackageId, CordisDynamicRunMode.Run);
        Assert.True(started.Ok);

        // 并发读快照 + 并发 stop/retract：不得抛 NRE 或集合修改异常。
        var stop = runner.StopAsync(agent, receipt.PluginId);
        for (var i = 0; i < 64; i++)
        {
            var snapshot = runner.Snapshot(agent);
            var inventory = runner.Inventory();
            var inspection = runner.InspectPlugin(agent, receipt.PluginId);
            var reference = runner.Reference(agent, receipt.PluginId);
            _ = runner.InspectPackage(agent, receipt.PluginId, receipt.PackageId);
            Assert.NotNull(snapshot);
            Assert.NotNull(inventory);
            Assert.NotNull(inspection);
            Assert.NotNull(reference);
        }

        await stop;
        var row = Assert.Single(runner.Snapshot(agent));
        Assert.Null(row.ActiveRun);
        Assert.Equal(CordisRunStatus.Stopped, row.LatestRun?.Status);
    }

    /// <summary>#535: SteerAsync/InjectAsync fault 走 lifecycle 错误面，不无声丢失。</summary>
    [Fact]
    public async Task Faulted_inject_reports_to_lifecycle_error_channel()
    {
        await using var context = new Context();
        await MountAsync(context, new InMemorySessionPlugin());
        await MountAsync(context, new AgentRegistryPlugin());
        await using var runner = new DynamicCordisRunnerService(context);
        var session = context.Require<ISession>();
        await session.AppendAsync(SessionEventTypes.TurnStart, new TurnStartEventData(1));
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new FaultingStubAgent(session, owner.Token) { SteerThrows = true, InjectThrows = true };
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);

        var observed = new List<object?[]>();
        using var errorListener = context.On<Exception, string, LifecycleCorrelation>(
            LifecycleEvents.Error,
            (failure, source, correlation) => observed.Add([failure, source, correlation]));

        // UndefineFromPanelAsync 成功后经 InjectUserContext 触发注入；fault 必须被观察。
        var receipt = await runner.DefineAsync(new DynamicCordisDefineRequest
        {
            SessionId = session.Id,
            Plugin = DynamicCordisPluginSelector.New("probe"),
            Name = "Probe",
            Purpose = "fault probe",
            Code = new DynamicCordisCode { Host = ProbeSource },
        });
        var ack = await runner.UndefineFromPanelAsync(agent, receipt.PluginId);
        Assert.True(ack.Ok);

        // 观察是 contained 派发：给 ObserveCoreAsync 让出调度。
        for (var i = 0; i < 50 && observed.Count == 0; i++)
        {
            await Task.Delay(20);
        }

        Assert.Single(observed, args =>
            args[0] is ObjectDisposedException
            && (string?)args[1] == "cordis-host-runner");
    }

    private static async ValueTask<PluginHandle> MountAsync(Context context, IPlugin plugin)
    {
        var handle = context.Plugin(plugin);
        await handle.AwaitSettledAsync();
        return handle;
    }

    /// <summary>可注入故障的 IAgent 桩：Steer/Inject 模拟 dispose 竞态。</summary>
    private sealed class FaultingStubAgent(ISession session, AgentOwnerToken owner) : FakeAgentBase
    {
        public override SessionId Id => session.Id;
        public override AgentOwnerToken Owner => owner;
        public override AgentOptions Options { get; } = new() { Provider = "test", Model = "test" };
        public override ISession Session => session;
        public override AgentStatus Status => AgentStatus.Idle;
        public bool SteerThrows { get; set; }
        public bool InjectThrows { get; set; }

        public override ValueTask SteerAsync(InboxMessage message)
            => SteerThrows
                ? ValueTask.FromException(new ObjectDisposedException(nameof(FaultingStubAgent)))
                : ValueTask.CompletedTask;

        public override ValueTask InjectAsync(InboxMessage message)
            => InjectThrows
                ? ValueTask.FromException(new ObjectDisposedException(nameof(FaultingStubAgent)))
                : ValueTask.CompletedTask;

        public override ValueTask<AgentDeliveryOutcome> DeliverAsync(
            InboxMessage message,
            AgentWakeBudget? idleWakeBudget = null)
            => ValueTask.FromResult(AgentDeliveryOutcome.QueuedNextStep);

        public override ValueTask CancelAsync(AgentCancelCause cause, CancelOptions? options = null)
            => ValueTask.CompletedTask;

        public override ValueTask WhenIdleAsync() => ValueTask.CompletedTask;
    }
}
