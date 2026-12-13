using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis;
using Microsoft.Extensions.AI;
using Longe.Core;
using Longe.Core.Agent;
using Longe.Core.Session;
using Longe.Core.Tools;

namespace Longe.Extensions.Tests;

/// <summary>
/// <c>cordis_*</c> 工具的 dsh c291e79 上游合同：schema 校验先于 Agent 归属；Host-only
/// Package 同步激活，Client-bearing Package 经 <c>cordis/request-run</c> 审批，
/// 已准入的 mutation 不被工具取消回滚。
/// </summary>
public class CordisExtensionsPluginTests
{
    /// <summary>Domain mount 把宿主半边包进 <c>DynamicCordisRunPlugin</c>，fiber fact 报包装类型名。</summary>
    private const string RunPluginTypeName = "Longe.Extensions.DynamicCordisRunPlugin";

    private const string ProbeSource = """
        public sealed class ApprovalProbe : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context)
            {
            }
        }
        """;

    [Fact]
    public async Task Cordis_inspect_list_returns_the_host_provider_directory()
    {
        await using var context = new Context();
        await MountAsync(context, new ToolRegistryPlugin());
        await MountAsync(context, new Longe.Core.SystemPrompt.StaticSystemPromptPlugin());
        await MountAsync(context, new AgentRegistryPlugin());
        await MountAsync(context, new CordisExtensionsPlugin());

        var outcome = Assert.Single(await ExecuteBatchAsync(
            context.Require<IToolRegistry>(),
            [new ToolCall("inspect", "cordis_inspect", "{}")]));

        using var rendered = JsonDocument.Parse(RenderedText(outcome));
        Assert.False(string.IsNullOrWhiteSpace(rendered.RootElement.GetProperty("longeVersion").GetString()));
        var providers = rendered.RootElement.GetProperty("providers").EnumerateArray().ToArray();
        Assert.Equal(
            new string?[] { "Builtin", "Config", "Event", "Service", "Tool" },
            providers.Select(provider => provider.GetProperty("id").GetString()).Order().ToArray());
        Assert.All(providers, provider => Assert.Equal("host", provider.GetProperty("platform").GetString()));
    }

    [Theory]
    [InlineData("""{"provider":"Config"}""")]
    [InlineData("""{"query":null}""")]
    [InlineData("""{"query":{"platform":"vpn","provider":"Config","method":"listConfigs"}}""")]
    [InlineData("""{"query":{"platform":"host","provider":"Config"}}""")]
    [InlineData("""{"query":{"platform":"host","provider":"Config","method":"listConfigs","extra":1}}""")]
    public async Task Inspect_only_exposes_a_single_tool_and_rejects_invalid_queries_before_dispatch(string arguments)
    {
        await using var context = new Context();
        await MountAsync(context, new ToolRegistryPlugin());
        await MountAsync(context, new AgentRegistryPlugin());
        await MountAsync(context, new CordisExtensionsPlugin(new() { InspectOnly = true }));
        var tools = context.Require<IToolRegistry>();
        Assert.Equal(["cordis_inspect"], tools.GetDeclarations().Select(tool => tool.Name));
        Assert.Null(context.Get<IDynamicCordisRunner>());
        var result = Assert.Single(await ExecuteBatchAsync(tools, [new ToolCall("inspect", "cordis_inspect", arguments)]));
        Assert.Equal(ToolFailureCodes.InvalidArguments, result.Failure?.Code);
    }

    [Fact]
    public async Task Cordis_inspect_returns_detached_exception_free_runtime_snapshots()
    {
        await using var context = new Context();
        var handle = context.Plugin(Plugin.From(_ => throw new InvalidOperationException("inspect boom")));
        await Assert.ThrowsAsync<PluginApplyException>(() => handle.AwaitSettledAsync().AsTask());

        var fibers = await new CordisInspect(context).ListFibersAsync();

        var failed = Assert.Single(fibers, fiber => fiber.FiberId == handle.FiberId);
        Assert.Equal(FiberPhase.Failed, failed.Phase);
        var failure = Assert.IsType<CordisFiberFailure>(failed.Failure);
        Assert.Equal(typeof(PluginApplyException).FullName, failure.ExceptionTypeName);
        Assert.NotEmpty(failure.Message);
        Assert.DoesNotContain(
            failed.GetType().GetProperties(),
            property => typeof(Exception).IsAssignableFrom(property.PropertyType)
                || typeof(IPlugin).IsAssignableFrom(property.PropertyType));
    }

    [Fact]
    public async Task Cordis_run_validates_arguments_before_requiring_an_agent_backed_session()
    {
        await using var context = new Context();
        var (_, _) = await MountAgentHarnessAsync(context);
        var tools = context.Require<IToolRegistry>();

        // 上游 schema 先行：缺 packageId/mode 在 Agent 归属检查之前就是 INVALID_ARGS。
        var invalid = Assert.Single(await ExecuteBatchAsync(tools,
            [new ToolCall("bad-args", "cordis_run", """{"pluginId":"probe-1"}""")]));
        Assert.Equal(ToolFailureCodes.InvalidArguments, invalid.Failure?.Code);

        // 完整参数但调用不在 Agent pipeline 内：上游 requireAgent 的原文拒绝。
        var noAgent = Assert.Single(await ExecuteBatchAsync(tools,
            [new ToolCall("no-agent", "cordis_run", """{"pluginId":"probe-1","packageId":"pkg-1","mode":"run"}""")]));
        Assert.Equal(ToolFailureCodes.ToolError, noAgent.Failure?.Code);
        Assert.Equal("Cordis dynamic tools require an Agent-backed session", noAgent.Failure?.Message);
    }

    [Fact]
    public async Task Cordis_run_of_a_host_only_package_activates_synchronously_without_approval()
    {
        await using var context = new Context();
        var (extensions, session) = await MountAgentHarnessAsync(context);
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new FakeAgent(session, owner.Token);
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);
        var requests = new List<JsonObject>();
        using var requestRun = context.On<JsonObject>("cordis/request-run", requests.Add);
        var dynamicFacts = new List<FiberStatusFact>();
        using var status = context.On<FiberStatusFact>(
            FiberLifecycleEvents.Status,
            fact =>
            {
                if (fact.PluginTypeName == RunPluginTypeName)
                {
                    dynamicFacts.Add(fact);
                }
            });
        var receipt = await DefineAsync(extensions.Runner, session, host: ProbeSource);
        var scope = new AgentPipelineScope(session: session, owner: owner.Token);

        var outcome = Assert.Single(await ExecuteBatchAsync(
            context.Require<IToolRegistry>(),
            [new ToolCall("run", "cordis_run", RunArgs(receipt), scope)]));

        // Host-only Package 同步激活：没有 cordis/request-run，也没有 awaiting 状态。
        Assert.Empty(requests);
        Assert.Contains("is running", RenderedText(outcome));
        var row = Assert.Single(extensions.Runner.Snapshot(agent));
        Assert.NotNull(row.ActiveRun);
        Assert.Equal(receipt.PackageId, row.ActiveRun.PackageId);
        Assert.Equal(receipt.PackageId, row.CurrentPackageId);
        Assert.Equal(CordisRunStatus.Running, row.LatestRun?.Status);
        Assert.True(Assert.Single(extensions.Runner.Packages.List(), item => item.PluginId == receipt.PackageId).Running);
        Assert.Contains(dynamicFacts, fact => fact.Phase == FiberPhase.Active);
    }

    [Fact]
    public async Task Cordis_define_and_run_escalate_each_host_code_action_in_a_restricted_session()
    {
        await using var context = new Context();
        var (extensions, session) = await MountAgentHarnessAsync(
            context,
            Longe.Sandbox.SandboxPolicy.WorkspaceWrite,
            ApprovalPolicy.Ask);
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new FakeAgent(session, owner.Token);
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);
        var approvals = new List<ApprovalRequest>();
        using var answerer = context.Require<IApprovalService>().RegisterAnswerer((request, _) =>
        {
            approvals.Add(request);
            return ValueTask.FromResult<ApprovalOutcome?>(ApprovalOutcome.AllowedOnce);
        });
        var scope = new AgentPipelineScope(session: session, owner: owner.Token);
        var receipt = await DefineAsync(extensions.Runner, session, host: ProbeSource);
        var defineArgs = JsonSerializer.Serialize(new
        {
            plugin = new { kind = "new", idPrefix = "probe" },
            name = "Probe",
            purpose = "approval gate",
            code = new { host = ProbeSource },
        });

        var outcomes = await ExecuteBatchAsync(
            context.Require<IToolRegistry>(),
            [
                new ToolCall("define", "cordis_define", defineArgs, scope),
                new ToolCall("run", "cordis_run", RunArgs(receipt), scope),
            ]);

        Assert.All(outcomes, outcome => Assert.False(outcome.IsError, outcome.Failure?.Message));
        Assert.Equal(["cordis_define", "cordis_run"], approvals.Select(request => request.ToolName));
        Assert.All(approvals, request => Assert.Contains("danger-full-access", request.Reason));
    }

    [Fact]
    public async Task Cordis_run_fails_closed_when_the_sandbox_policy_service_is_missing()
    {
        await using var context = new Context();
        var (extensions, session) = await MountAgentHarnessAsync(
            context,
            includeSandboxPolicy: false);
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new FakeAgent(session, owner.Token);
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);
        var receipt = await DefineAsync(extensions.Runner, session, host: ProbeSource);
        var scope = new AgentPipelineScope(session: session, owner: owner.Token);

        var outcome = Assert.Single(await ExecuteBatchAsync(
            context.Require<IToolRegistry>(),
            [new ToolCall("run", "cordis_run", RunArgs(receipt), scope)]));

        Assert.Equal(ToolFailureCodes.ToolError, outcome.Failure?.Code);
        Assert.Equal(
            "ISandboxPolicyState is missing; permission check failed closed.",
            outcome.Failure?.Message);
        Assert.Null(Assert.Single(extensions.Runner.Snapshot(agent)).ActiveRun);
    }

    [Fact]
    public async Task Cordis_run_rejection_marks_the_attempt_rejected_without_mounting()
    {
        await using var context = new Context();
        var (extensions, session) = await MountAgentHarnessAsync(context);
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new FakeAgent(session, owner.Token);
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);
        var requests = new List<JsonObject>();
        using var requestRun = context.On<JsonObject>("cordis/request-run", requests.Add);
        var resolutions = new List<JsonObject>();
        using var requestResolved = context.On<JsonObject>("cordis/request-run-resolved", resolutions.Add);
        var receipt = await DefineAsync(extensions.Runner, session, host: ProbeSource, client: "export {};");
        var scope = new AgentPipelineScope(session: session, owner: owner.Token);

        var outcome = Assert.Single(await ExecuteBatchAsync(
            context.Require<IToolRegistry>(),
            [new ToolCall("run-rejected", "cordis_run", RunArgs(receipt), scope)]));

        Assert.Contains("awaiting user approval", RenderedText(outcome));
        var request = Assert.Single(requests);
        Assert.Equal(receipt.PluginId, request["pluginId"]!.GetValue<string>());
        Assert.Equal(receipt.PackageId, request["packageId"]!.GetValue<string>());
        Assert.Equal("run", request["mode"]!.GetValue<string>());
        Assert.True(request["requiresApproval"]!.GetValue<bool>());
        var requestId = request["requestId"]!.GetValue<string>();

        // 审批未决期间 Host 半边不得挂载。
        var pending = Assert.Single(extensions.Runner.Snapshot(agent));
        Assert.Null(pending.ActiveRun);
        Assert.Equal(CordisRunStatus.AwaitingApproval, pending.LatestRun?.Status);
        Assert.Equal(requestId, pending.LatestRun?.ApprovalRequestId);

        var ack = await extensions.Runner.ResolveRequestRunAsync(
            requestId,
            new DynamicCordisRunResolution { Ok = false, Reason = "rejected" });

        Assert.True(ack.Accepted);
        var row = Assert.Single(extensions.Runner.Snapshot(agent));
        Assert.Null(row.ActiveRun);
        Assert.Equal(CordisRunStatus.Rejected, row.LatestRun?.Status);
        Assert.Equal(CordisRunPhase.Approval, row.LatestRun?.Error?.Phase);
        Assert.Equal("rejected", Assert.Single(resolutions)["outcome"]!.GetValue<string>());
        Assert.Single(agent.Steered);
        Assert.False(Assert.Single(extensions.Runner.Packages.List(), item => item.PluginId == receipt.PackageId).Running);
    }

    [Fact]
    public async Task Cordis_run_approval_mounts_the_host_half_then_commits_on_client_resolution()
    {
        await using var context = new Context();
        var (extensions, session) = await MountAgentHarnessAsync(context);
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new FakeAgent(session, owner.Token);
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);
        var order = new ConcurrentQueue<string>();
        var requestRun = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolutions = new List<JsonObject>();
        using var requestResolved = context.On<JsonObject>("cordis/request-run-resolved", resolutions.Add);
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var requests = context.On<JsonObject>(
            "cordis/request-run",
            payload =>
            {
                order.Enqueue("request-run");
                requestRun.TrySetResult(payload);
            });
        using var status = context.On<FiberStatusFact>(
            FiberLifecycleEvents.Status,
            fact =>
            {
                if (fact.PluginTypeName != RunPluginTypeName)
                {
                    return;
                }

                order.Enqueue($"fiber/{fact.Phase}");
                if (fact.Phase == FiberPhase.Active)
                {
                    active.TrySetResult();
                }
            });
        var receipt = await DefineAsync(extensions.Runner, session, host: ProbeSource, client: "export {};");
        var scope = new AgentPipelineScope(session: session, owner: owner.Token);

        var outcome = Assert.Single(await ExecuteBatchAsync(
            context.Require<IToolRegistry>(),
            [new ToolCall("run-granted", "cordis_run", RunArgs(receipt), scope)]));

        // 审批请求先于任何 Host mount。
        Assert.Contains("awaiting user approval", RenderedText(outcome));
        var request = await requestRun.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["request-run"], order.ToArray());
        var requestId = request["requestId"]!.GetValue<string>();

        var host = await extensions.Runner.RunHostHalfAsync(
            agent,
            receipt.PluginId,
            receipt.PackageId,
            CordisDynamicRunMode.Run,
            requestId,
            approveFutureVersions: false);
        Assert.True(host.Ok);
        await active.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var ack = await extensions.Runner.ResolveRequestRunAsync(
            requestId,
            new DynamicCordisRunResolution { Ok = true, PluginRunId = host.PluginRunId });

        Assert.True(ack.Accepted);
        var row = Assert.Single(extensions.Runner.Snapshot(agent));
        Assert.Equal(host.PluginRunId, row.ActiveRun?.PluginRunId);
        Assert.Equal(receipt.PackageId, row.CurrentPackageId);
        Assert.Null(row.NextPackageId);
        Assert.Equal(CordisRunStatus.Running, row.LatestRun?.Status);
        Assert.Equal(["request-run", "fiber/Loading", "fiber/Active"], order.ToArray());
        Assert.Equal("approved", Assert.Single(resolutions)["outcome"]!.GetValue<string>());
        Assert.Single(agent.Steered);
    }

    [Fact]
    public async Task Cordis_extensions_scope_reactivation_and_disposal_do_not_leak_tools()
    {
        await using var context = new Context();
        await MountAsync(context, new ToolRegistryPlugin());
        await MountAsync(context, new Longe.Core.SystemPrompt.StaticSystemPromptPlugin());
        await MountAsync(context, new AgentRegistryPlugin());
        var tools = context.Require<IToolRegistry>();
        var extensions = new CordisExtensionsPlugin();
        var handle = await MountAsync(context, extensions);

        await handle.RestartAsync();
        await handle.AwaitSettledAsync();
        Assert.Single(tools.GetDeclarations(), item => item.Name == "cordis_run");

        var invalid = Assert.Single(await ExecuteBatchAsync(
            tools,
            [new ToolCall("reactivated", "cordis_run", """{"pluginId":"probe-1"}""")]));
        Assert.Equal(ToolFailureCodes.InvalidArguments, invalid.Failure?.Code);
        var inspect = Assert.Single(await ExecuteBatchAsync(
            tools,
            [new ToolCall("inspect", "cordis_inspect", "{}")]));
        Assert.False(inspect.IsError);

        await handle.DisposeAsync();
        Assert.DoesNotContain(
            tools.GetDeclarations(),
            item => item.Name.StartsWith("cordis_", StringComparison.Ordinal));

        var replacementCalls = 0;
        using var replacement = tools.Register(AIFunctionFactory.Create(
            () => ++replacementCalls,
            name: "cordis_run"));
        var replacementOutcome = Assert.Single(await ExecuteBatchAsync(
            tools,
            [new ToolCall("replacement", "cordis_run", "{}")]));

        Assert.False(replacementOutcome.IsError);
        Assert.Equal(1, replacementCalls);
    }

    /// <summary>
    /// 上游不为已派发的 mutation 提供取消通道：工具调用在 mutation 进行中（run 卡在
    /// apply、stop/undefine 卡在 cleanup）被取消时，mutation 仍然落定，模型侧只见
    /// aborted 结果（或批级取消）。
    /// </summary>
    [Theory]
    [InlineData("cordis_run")]
    [InlineData("cordis_stop")]
    [InlineData("cordis_undefine")]
    public async Task Cancelled_mutation_in_flight_still_settles(string tool)
    {
        await using var context = new Context();
        var (extensions, session) = await MountAgentHarnessAsync(context);
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new FakeAgent(session, owner.Token);
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var isRun = tool == "cordis_run";
        // run 的 in-flight 点是插件 apply；stop/undefine 是插件 cleanup。
        using var gate = context.On(isRun ? "tool-test/apply-block" : "tool-test/cleanup", async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        var receipt = await DefineAsync(extensions.Runner, session,
            host: isRun ? BlockingApplySource : BlockingCleanupSource);
        if (!isRun)
        {
            var started = await extensions.Runner.RunAsync(
                agent, receipt.PluginId, receipt.PackageId, CordisDynamicRunMode.Run);
            Assert.True(started.Ok);
        }

        using var cancellation = new CancellationTokenSource();
        var scope = new AgentPipelineScope(session: session, owner: owner.Token);
        var argsJson = isRun
            ? RunArgs(receipt)
            : $$"""{"pluginId":"{{receipt.PluginId}}"}""";
        var operation = ExecuteBatchAsync(context.Require<IToolRegistry>(),
            [new ToolCall("in-flight", tool, argsJson, scope)], cancellation.Token).AsTask();
        try
        {
            // 等 mutation 确实在途再取消。
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(operation.IsCompleted);
            cancellation.Cancel();
            release.TrySetResult();
            try
            {
                var outcome = Assert.Single(await operation.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(ToolFailureCodes.Aborted, outcome.Failure?.Code);
            }
            catch (OperationCanceledException)
            {
                // 批级取消整体抛 OCE；已准入的 mutation 不受影响。
            }
        }
        finally
        {
            release.TrySetResult();
            try { await operation; }
            catch (OperationCanceledException) { }
        }

        switch (tool)
        {
            case "cordis_run":
                Assert.True(Assert.Single(
                    extensions.Runner.Packages.List(),
                    item => item.PluginId == receipt.PackageId).Running);
                Assert.NotNull(Assert.Single(extensions.Runner.Snapshot(agent)).ActiveRun);
                break;
            case "cordis_stop":
                Assert.Equal(
                    Cordis.Scripting.DynamicPackagePhase.Stopped,
                    Assert.Single(extensions.Runner.Packages.List(), item => item.PluginId == receipt.PackageId).Phase);
                Assert.Null(Assert.Single(extensions.Runner.Snapshot(agent)).ActiveRun);
                break;
            case "cordis_undefine":
                Assert.Empty(extensions.Runner.ListPlugins(agent));
                Assert.DoesNotContain(
                    extensions.Runner.Packages.List(),
                    item => item.PluginId == receipt.PackageId);
                break;
        }
    }

    [Theory]
    [InlineData("cordis_stop", false)]
    [InlineData("cordis_undefine", false)]
    [InlineData("cordis_stop", true)]
    [InlineData("cordis_undefine", true)]
    public async Task Model_cleanup_awaits_authoritative_outcome_even_when_cancelled_after_admission(
        string tool, bool cancel)
    {
        await using var context = new Context();
        var (extensions, session) = await MountAgentHarnessAsync(context);
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new FakeAgent(session, owner.Token);
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cleanup = context.On("tool-test/cleanup", async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        var receipt = await DefineAsync(extensions.Runner, session, host: BlockingCleanupSource);
        var started = await extensions.Runner.RunAsync(
            agent, receipt.PluginId, receipt.PackageId, CordisDynamicRunMode.Run);
        Assert.True(started.Ok);
        using var cancellation = new CancellationTokenSource();
        var scope = new AgentPipelineScope(session: session, owner: owner.Token);
        var operation = ExecuteBatchAsync(context.Require<IToolRegistry>(),
            [new ToolCall("cleanup", tool, $$"""{"pluginId":"{{receipt.PluginId}}"}""", scope)], cancellation.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel) cancellation.Cancel();
            Assert.False(operation.IsCompleted);
            var draining = Assert.Single(extensions.Runner.Packages.List(), item => item.PluginId == receipt.PackageId);
            Assert.False(draining.Running);
            Assert.NotEqual(Cordis.Scripting.DynamicPackagePhase.Stopped, draining.Phase);
            Assert.Contains(context.Registry.SnapshotRuntime().Fibers,
                fiber => fiber.PluginTypeName == RunPluginTypeName && fiber.Phase == FiberPhase.Unloading);
        }
        finally
        {
            release.TrySetResult();
        }

        if (cancel)
        {
            try
            {
                var outcome = Assert.Single(await operation.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(ToolFailureCodes.Aborted, outcome.Failure?.Code);
            }
            catch (OperationCanceledException)
            {
                // 批级取消整体抛 OCE；cleanup 仍须落定。
            }
        }
        else
        {
            var outcome = Assert.Single(await operation.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(outcome.IsError);
        }
        if (tool == "cordis_undefine")
        {
            Assert.Empty(extensions.Runner.Packages.List());
            Assert.Empty(extensions.Runner.ListPlugins(agent));
        }
        else
        {
            Assert.Equal(
                Cordis.Scripting.DynamicPackagePhase.Stopped,
                Assert.Single(extensions.Runner.Packages.List(), item => item.PluginId == receipt.PackageId).Phase);
        }
        Assert.Equal(2, extensions.Runner.Packages.RetiredAssemblies.Count);
    }

    [Fact]
    public async Task Model_run_returns_real_async_apply_failure_not_early_success()
    {
        await using var context = new Context();
        var (extensions, session) = await MountAgentHarnessAsync(context);
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new FakeAgent(session, owner.Token);
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var apply = context.On("tool-test/apply", async () =>
        {
            entered.TrySetResult();
            await release.Task;
            throw new InvalidOperationException("actual async apply boom");
        });
        var receipt = await DefineAsync(extensions.Runner, session, host: """
            public sealed class AsyncFailure : Cordis.IPlugin
            {
                public async System.Threading.Tasks.ValueTask ApplyAsync(Cordis.Context context)
                    => await context.Events.EmitAsync("tool-test/apply");
            }
            """);
        var scope = new AgentPipelineScope(session: session, owner: owner.Token);
        var operation = ExecuteBatchAsync(context.Require<IToolRegistry>(),
            [new ToolCall("async-failure", "cordis_run", RunArgs(receipt), scope)]).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(operation.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        var outcome = Assert.Single(await operation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(outcome.IsError);
        Assert.NotNull(outcome.Failure);
        Assert.Equal(ToolFailureCodes.ToolError, outcome.Failure.Code);
        // Domain mount 包一层 DynamicCordisRunPlugin，apply 失败按挂载类型名上报。
        Assert.Equal(
            $"Plugin '{RunPluginTypeName}' failed to apply.",
            outcome.Failure.Message);
        var state = Assert.Single(extensions.Runner.Packages.List(), item => item.PluginId == receipt.PackageId);
        Assert.Equal(Cordis.Scripting.DynamicPackagePhase.Failed, state.Phase);
        Assert.NotNull(state.LastFailure);
        Assert.Equal(2, extensions.Runner.Packages.RetiredAssemblies.Count);
        var row = Assert.Single(extensions.Runner.Snapshot(agent));
        Assert.Equal(CordisRunStatus.Failed, row.LatestRun?.Status);
        Assert.Equal(CordisRunPhase.HostLoad, row.LatestRun?.Error?.Phase);
    }

    [Fact]
    public async Task Extensions_owner_unload_drains_active_package_before_finishing()
    {
        await using var context = new Context();
        await MountAsync(context, new ToolRegistryPlugin());
        await MountAsync(context, new Longe.Core.SystemPrompt.StaticSystemPromptPlugin());
        await MountAsync(context, new AgentRegistryPlugin());
        var tools = context.Require<IToolRegistry>();
        var extensions = new CordisExtensionsPlugin();
        var handle = await MountAsync(context, extensions);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cleanup = context.On("tool-test/cleanup", async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        extensions.Runner.Packages.Define("unloaded", BlockingCleanupSource, "cordis_extensions");
        await extensions.Runner.Packages.RunAsync("unloaded");
        var operation = handle.DisposeAsync().AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(operation.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Throws<ObjectDisposedException>(() => extensions.Runner.Packages.List());
        Assert.Equal(2, extensions.Runner.Packages.RetiredAssemblies.Count);
        Assert.DoesNotContain(tools.GetDeclarations(), item => item.Name.StartsWith("cordis_", StringComparison.Ordinal));
        Assert.DoesNotContain(context.Registry.SnapshotRuntime().Fibers, item => item.PluginTypeName == "BlockingCleanup");
    }

    private const string BlockingApplySource = """
        public sealed class BlockingApply : Cordis.IPlugin
        {
            public async System.Threading.Tasks.ValueTask ApplyAsync(Cordis.Context context)
                => await context.Events.EmitAsync("tool-test/apply-block");
        }
        """;

    private const string BlockingCleanupSource = """
        public sealed class BlockingCleanup : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context)
                => context.OnDispose(async () => await context.Events.EmitAsync("tool-test/cleanup"));
        }
        """;

    private static ValueTask<DynamicCordisDefineReceipt> DefineAsync(
        DynamicCordisRunnerService runner,
        ISession session,
        string host,
        string? client = null)
        => runner.DefineAsync(new DynamicCordisDefineRequest
        {
            SessionId = session.Id,
            Plugin = DynamicCordisPluginSelector.New("probe"),
            Name = "Probe",
            Purpose = "approval-flow probe",
            Code = new DynamicCordisCode { Host = host, Client = client },
        });

    private static string RunArgs(DynamicCordisDefineReceipt receipt)
        => $$"""{"pluginId":"{{receipt.PluginId}}","packageId":"{{receipt.PackageId}}","mode":"run"}""";

    /// <summary>模型可见结果是渲染后的文本块，不是工具内部 JSON。</summary>
    private static string RenderedText(ToolExecutionOutcome outcome)
    {
        Assert.Null(outcome.Failure);
        return outcome.Value.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    private static async ValueTask<(CordisExtensionsPlugin Extensions, ISession Session)>
        MountAgentHarnessAsync(
            Context context,
            Longe.Sandbox.SandboxPolicy sandboxPolicy = Longe.Sandbox.SandboxPolicy.DangerFullAccess,
            ApprovalPolicy approvalPolicy = ApprovalPolicy.Never,
            bool includeSandboxPolicy = true)
    {
        await MountAsync(context, new InMemorySessionPlugin());
        await MountAsync(context, new AgentRegistryPlugin());
        await MountAsync(context, new ToolRegistryPlugin());
        await MountAsync(context, new Longe.Core.SystemPrompt.StaticSystemPromptPlugin());
        await MountAsync(context, new Longe.Interaction.ApprovalPlugin(approvalPolicy));
        if (includeSandboxPolicy)
        {
            await MountAsync(context, new Longe.Sandbox.SandboxPolicyPlugin(sandboxPolicy));
            await MountAsync(context, new Longe.Session.Projection.SessionProjectionPlugin());
            await MountAsync(context, new Longe.Interaction.PermissionPresetPlugin(
                new Dictionary<string, Longe.Interaction.PermissionPresetSpec>
                {
                    ["read-only"] = new(Longe.Sandbox.SandboxPolicy.ReadOnly, ApprovalPolicy.Ask),
                    ["workspace-write"] = new(Longe.Sandbox.SandboxPolicy.WorkspaceWrite, ApprovalPolicy.Ask),
                    ["danger-full-access"] = new(Longe.Sandbox.SandboxPolicy.DangerFullAccess, ApprovalPolicy.Never),
                }));
        }
        var extensions = new CordisExtensionsPlugin();
        await MountAsync(context, extensions);
        var session = context.Require<ISession>();
        await session.AppendAsync(SessionEventTypes.TurnStart, new TurnStartEventData(1));
        return (extensions, session);
    }

    private static async ValueTask<PluginHandle> MountAsync(Context context, IPlugin plugin)
    {
        var handle = context.Plugin(plugin);
        await handle.AwaitSettledAsync();
        return handle;
    }

    private static async ValueTask<IReadOnlyList<ToolExecutionOutcome>> ExecuteBatchAsync(
        IToolRegistry registry,
        IReadOnlyList<ToolCall> calls,
        CancellationToken cancellation = default)
    {
        var scope = calls.FirstOrDefault()?.Scope;
        var owner = calls.FirstOrDefault()?.Owner;
        using var lease = registry.AcquireCatalog(scope, owner?.IsActive is true ? owner : null);
        return await registry.ExecuteBatchAsync(
            calls,
            lease.SealView(),
            maxParallelism: 1,
            cancellation: cancellation);
    }

    private sealed class FakeAgent(ISession session, AgentOwnerToken owner) : FakeAgentBase
    {
        public override SessionId Id => session.Id;
        public override AgentOwnerToken Owner => owner;
        public override AgentOptions Options { get; } = new() { Provider = "test", Model = "test" };
        public override ISession Session => session;
        public override AgentStatus Status => AgentStatus.Running;

        /// <summary>request-run 落定后对模型的 steering 记录。</summary>
        public List<InboxMessage> Steered { get; } = [];

        /// <summary>面板手势后对模型的注入记录。</summary>
        public List<InboxMessage> Injected { get; } = [];

        public override ValueTask SteerAsync(InboxMessage message)
        {
            Steered.Add(message);
            return ValueTask.CompletedTask;
        }

        public override ValueTask InjectAsync(InboxMessage message)
        {
            Injected.Add(message);
            return ValueTask.CompletedTask;
        }

        public override ValueTask WhenIdleAsync() => ValueTask.CompletedTask;
    }
}
