using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis;
using Cordis.Loader;
using Longe.Composition;
using Longe.Core;
using Longe.Core.Agent;
using Longe.Core.Session;
using Longe.Core.Tools;

namespace Longe.Extensions.Tests;

/// <summary>
/// <c>cordis_inspect {query:{platform:'host', provider:'Config', method:'listConfigs'}}</c> —
/// the D2-5 port of upstream <c>tool-cordis/src/config.ts</c> (<c>queryLiveConfig</c>) over
/// <see cref="ICompositionManagement"/> rows. The entry schema is projected by the same
/// <see cref="ConfigTypeProjector"/> that powers <c>--dump-config-schema</c> (D-1).
/// </summary>
public sealed class ConfigInspectProviderTests
{
    private const string Composition =
        "plugins:\n" +
        "  - { id: on, name: probe }\n" +
        "  - { id: bare, name: bare }\n" +
        "  - { id: off, name: probe, disabled: true }\n" +
        "  - { id: packaged, name: probe }\n";

    [Fact]
    public async Task ListConfigs_without_input_returns_one_entry_per_composition_row()
    {
        var rows = State().Rows;
        var outcome = await QueryAsync(
            """{"platform":"host","provider":"Config","method":"listConfigs"}""");

        using var rendered = JsonDocument.Parse(RenderedText(outcome));
        var data = rendered.RootElement.GetProperty("data");
        var entries = data.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(rows.Count, entries.Length);
        Assert.Equal(rows.Count, data.GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("nextOffset").ValueKind);
        Assert.Equal(
            new string?[] { "on", "bare", "off", "packaged" },
            entries.Select(entry => entry.GetProperty("id").GetString()).ToArray());
        Assert.All(
            entries,
            entry => Assert.Equal(entry.GetProperty("id").GetString(), entry.GetProperty("patchId").GetString()));
        Assert.Equal(
            new string?[] { "probe", "bare", "probe", "probe" },
            entries.Select(entry => entry.GetProperty("name").GetString()).ToArray());
        Assert.Equal(
            new string?[] { "schema", "absent", "inactive", "schema" },
            entries.Select(entry => entry.GetProperty("status").GetString()).ToArray());
        Assert.All(
            entries,
            entry => Assert.False(entry.TryGetProperty("schema", out _)));
    }

    [Fact]
    public async Task ListConfigs_paginates_and_filters_by_plugin_name()
    {
        var filtered = await QueryAsync(
            """{"platform":"host","provider":"Config","method":"listConfigs","input":{"name":"probe","limit":2}}""");
        using (var rendered = JsonDocument.Parse(RenderedText(filtered)))
        {
            var data = rendered.RootElement.GetProperty("data");
            var entries = data.GetProperty("entries").EnumerateArray().ToArray();
            Assert.Equal(new string?[] { "on", "off" }, entries.Select(entry => entry.GetProperty("id").GetString()).ToArray());
            Assert.Equal(3, data.GetProperty("total").GetInt32());
            Assert.Equal(2, data.GetProperty("nextOffset").GetInt32());
        }

        var tail = await QueryAsync(
            """{"platform":"host","provider":"Config","method":"listConfigs","input":{"name":"probe","offset":2,"limit":2}}""");
        using var renderedTail = JsonDocument.Parse(RenderedText(tail));
        var tailData = renderedTail.RootElement.GetProperty("data");
        var tailEntries = tailData.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(new string?[] { "packaged" }, tailEntries.Select(entry => entry.GetProperty("id").GetString()).ToArray());
        Assert.Equal(JsonValueKind.Null, tailData.GetProperty("nextOffset").ValueKind);
    }

    [Fact]
    public async Task ListConfigs_entry_returns_the_same_projection_as_dump_config_schema()
    {
        var catalog = new PluginCatalog();
        catalog.Register<ProbeConfig>("probe", _ => Plugin.From(_ => { }));
        var collection = new CompositionLoader(catalog, name => Environment.GetEnvironmentVariable(name))
            .Collect(Composition, [], "test");
        var dump = ConfigSchemaCollector.Generate(
            "test",
            collection,
            row => (catalog.ConfigTypeOf(row.Name!), catalog.Contains(row.Name!)));

        var outcome = await QueryAsync(
            """{"platform":"host","provider":"Config","method":"listConfigs","input":{"entry":"on"}}""");

        using var rendered = JsonDocument.Parse(RenderedText(outcome));
        var data = rendered.RootElement.GetProperty("data");
        Assert.Equal("on", data.GetProperty("id").GetString());
        Assert.Equal("schema", data.GetProperty("status").GetString());
        Assert.False(data.TryGetProperty("packageDir", out _));
        var dumpEntry = dump.Document["x-cordis"]!["entries"]!.AsArray()
            .Single(entry => entry!["id"]!.GetValue<string>() == "on");
        Assert.Equal(
            dumpEntry!["configRef"]!.GetValue<string>(),
            data.GetProperty("schema").GetProperty("$ref").GetString());
        Assert.Equal(
            "https://json-schema.org/draft/2020-12/schema",
            data.GetProperty("schema").GetProperty("$schema").GetString());
        // 逐字节相同：provider 与 --dump-config-schema 共享 ConfigTypeProjector，同一行的
        // 投影定义与 envExpression 共享定义序列化完全一致。
        var dumpDefs = dump.Document["$defs"]!;
        var schemaDefs = data.GetProperty("schema").GetProperty("$defs");
        var configRef = dumpEntry["configRef"]!.GetValue<string>()!.Substring("#/$defs/".Length);
        Assert.Equal(
            dumpDefs[configRef]!.ToJsonString(),
            JsonNode.Parse(schemaDefs.GetProperty(configRef).GetRawText())!.ToJsonString());
        Assert.Equal(
            dumpDefs["envExpression"]!.ToJsonString(),
            JsonNode.Parse(schemaDefs.GetProperty("envExpression").GetRawText())!.ToJsonString());
        Assert.True(data.GetProperty("acceptsMissing").GetBoolean());
        Assert.Empty(data.GetProperty("limitations").EnumerateArray());
    }

    [Fact]
    public async Task ListConfigs_entry_resolves_the_package_directory_for_packaged_rows()
    {
        var outcome = await QueryAsync(
            """{"platform":"host","provider":"Config","method":"listConfigs","input":{"entry":"packaged"}}""");

        using var rendered = JsonDocument.Parse(RenderedText(outcome));
        var data = rendered.RootElement.GetProperty("data");
        Assert.Equal("schema", data.GetProperty("status").GetString());
        Assert.Equal(
            "/pkgs/pkg-probe/1.0.0",
            data.GetProperty("packageDir").GetString());
    }

    [Fact]
    public async Task ListConfigs_entry_for_a_disabled_row_reports_inactive_without_a_schema()
    {
        var outcome = await QueryAsync(
            """{"platform":"host","provider":"Config","method":"listConfigs","input":{"entry":"off"}}""");

        using var rendered = JsonDocument.Parse(RenderedText(outcome));
        var data = rendered.RootElement.GetProperty("data");
        Assert.Equal("off", data.GetProperty("id").GetString());
        Assert.Equal("inactive", data.GetProperty("status").GetString());
        Assert.False(data.TryGetProperty("schema", out _));
        Assert.False(data.TryGetProperty("acceptsMissing", out _));
    }

    [Fact]
    public async Task ListConfigs_rejects_malformed_queries_and_unknown_entries()
    {
        var unknown = await QueryAsync(
            """{"platform":"host","provider":"Config","method":"listConfigs","input":{"entry":"missing"}}""");
        Assert.Equal(ToolFailureCodes.ToolError, unknown.Failure?.Code);
        Assert.Equal(InspectErrorCodes.TargetNotFound, unknown.Failure?.Info?.Code);
        Assert.Contains("missing", unknown.Failure?.Message);

        var badLimit = await QueryAsync(
            """{"platform":"host","provider":"Config","method":"listConfigs","input":{"limit":0}}""");
        Assert.Equal(ToolFailureCodes.InvalidArguments, badLimit.Failure?.Code);
        Assert.Equal(ToolFailureCodes.InvalidArguments, badLimit.Failure?.Info?.Code);
        Assert.StartsWith("invalid arguments: ", badLimit.Failure?.Message, StringComparison.Ordinal);
        Assert.Contains("limit", badLimit.Failure?.Message);
    }

    [Fact]
    public async Task ListConfigs_requires_a_composition_backed_host()
    {
        await using var context = new Context();
        var (extensions, session) = await MountAgentHarnessAsync(context, includeComposition: false);
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new ProbeAgent(session, owner.Token);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await extensions.Runner.Inspect.QueryAsync(
                CordisInspectPlatform.Host, "Config", "listConfigs", null, agent, CancellationToken.None));
        Assert.Contains("requires the Loader", failure.Message);
    }

    private static CompositionPanelState State()
    {
        CompositionRowState Row(string id, string name, bool enabled, string? packageId = null, string? version = null)
            => new(
                Id: id,
                Name: name,
                Enabled: enabled,
                ConfigYaml: null,
                Source: "test",
                FiberId: enabled ? $"fiber-{id}" : null,
                PackageId: packageId,
                PackageVersion: version,
                Package: packageId is null || version is null ? null : new CompositionPackageIdentity(packageId, version));
        return new CompositionPanelState(
            Source: "test",
            Yaml: Composition,
            Revision: 1,
            Generation: 1,
            RegistryGeneration: 1,
            Health: CompositionManagementHealth.Healthy,
            DisposalRequired: false,
            LastUpdate: null,
            Rows:
            [
                Row("on", "probe", enabled: true),
                Row("bare", "bare", enabled: true),
                Row("off", "probe", enabled: false),
                Row("packaged", "probe", enabled: true, packageId: "pkg-probe", version: "1.0.0"),
            ],
            Fibers: [],
            Services: [],
            Catalog: ["probe", "bare"]);
    }

    private async Task<ToolExecutionOutcome> QueryAsync(string arguments)
    {
        await using var context = new Context();
        var (_, session) = await MountAgentHarnessAsync(context);
        await using var owner = AgentOwnerLease.CreateAgent();
        var agent = new ProbeAgent(session, owner.Token);
        using var agentEntry = context.Require<IAgentRegistry>().Enter(agent, owner: null);
        var scope = new AgentPipelineScope(session: session, owner: owner.Token);
        var outcomes = await ExecuteBatchAsync(
            context.Require<IToolRegistry>(),
            [new ToolCall("inspect", "cordis_inspect", "{\"query\":" + arguments + "}", scope)]);
        return Assert.Single(outcomes);
    }

    private static async Task<(CordisExtensionsPlugin Extensions, ISession Session)> MountAgentHarnessAsync(
        Context context,
        bool includeComposition = true)
    {
        await MountAsync(context, new InMemorySessionPlugin());
        await MountAsync(context, new AgentRegistryPlugin());
        await MountAsync(context, new ToolRegistryPlugin());
        await MountAsync(context, new Longe.Core.SystemPrompt.StaticSystemPromptPlugin());
        if (includeComposition)
        {
            var catalog = new PluginCatalog();
            catalog.Register<ProbeConfig>("probe", _ => Plugin.From(_ => { }));
            catalog.Register("bare", () => Plugin.From(_ => { }));
            context.Provide(catalog);
            context.Provide<ICompositionManagement>(new StubCompositionManagement(State()));
            context.Provide<IPackageDirectoryLocator>(new StubPackageDirectoryLocator());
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
        IReadOnlyList<ToolCall> calls)
    {
        var scope = calls.FirstOrDefault()?.Scope;
        var owner = calls.FirstOrDefault()?.Owner;
        using var lease = registry.AcquireCatalog(scope, owner?.IsActive is true ? owner : null);
        return await registry.ExecuteBatchAsync(
            calls,
            lease.SealView(),
            maxParallelism: 1);
    }

    private static string RenderedText(ToolExecutionOutcome outcome)
    {
        Assert.Null(outcome.Failure);
        return outcome.Value.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    public sealed class ProbeConfig
    {
        [Range(0, 10)]
        public int Level { get; set; }
    }

    private sealed class StubCompositionManagement(CompositionPanelState state) : ICompositionManagement
    {
        public ValueTask<CompositionPanelState> GetStateAsync(CancellationToken cancellation = default)
            => ValueTask.FromResult(state);

        public ValueTask<CompositionPatchPreview> PreviewPatchAsync(
            string patchYaml, CancellationToken cancellation = default)
            => throw new NotSupportedException();

        public ValueTask<CompositionApplyResult> ApplyPatchAsync(
            string patchYaml, long baseRevision, CancellationToken cancellation = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<string>> ReconcileProfilePatchesAsync(
            string patchYaml,
            string binName,
            long baseRevision,
            IReadOnlySet<string>? requiredIds = null,
            CancellationToken cancellation = default)
            => throw new NotSupportedException();

        public ValueTask<CompositionFiberRestartResult> RestartFiberAsync(
            string fiberId,
            long generation,
            long expectedRevision,
            string? forbiddenRowId = null,
            CancellationToken cancellation = default)
            => throw new NotSupportedException();

        public ValueTask<CompositionEnvPreview> PreviewEnvironmentAsync(
            string yaml, CancellationToken cancellation = default)
            => throw new NotSupportedException();
    }

    private sealed class StubPackageDirectoryLocator : IPackageDirectoryLocator
    {
        public string? DirectoryOf(string packageId, string version)
            => packageId == "pkg-probe" && version == "1.0.0" ? "/pkgs/pkg-probe/1.0.0" : null;
    }

    private sealed class ProbeAgent(ISession session, AgentOwnerToken owner) : FakeAgentBase
    {
        public override SessionId Id => session.Id;
        public override AgentOwnerToken Owner => owner;
        public override AgentOptions Options { get; } = new() { Provider = "test", Model = "test" };
        public override ISession Session => session;
        public override AgentStatus Status => AgentStatus.Running;

        public override ValueTask WhenIdleAsync() => ValueTask.CompletedTask;
    }
}
