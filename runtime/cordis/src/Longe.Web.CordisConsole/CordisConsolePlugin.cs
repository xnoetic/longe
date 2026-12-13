using Cordis;
using Cordis.Console;
using Cordis.Loader;
using Cordis.Scripting;
using Microsoft.AspNetCore.Http;
using Longe.Composition;
using Longe.Web.ClientModules;
using Longe.WebServer;

namespace Longe.Web.CordisConsole;

/// <summary>同一个 ConsoleApi 和内嵌平台客户端的 Longe 薄适配；不创建组合或动态注册表。</summary>
public sealed class CordisConsolePlugin : Plugin, ICompositionManagementEndpoint
{
    /// <inheritdoc />
    public override IReadOnlyList<Type> Inject => [typeof(IWebServer), typeof(IClientModuleRegistry), typeof(ICompositionManagement), typeof(DynamicPackageRegistry)];

    /// <inheritdoc />
    public IReadOnlyList<Type> ManagementServices => [typeof(IBrowserRequestAuth)];

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var server = context.Require<IWebServer>();
        var log = context.Get<IConsoleLog>();
        if (log is null) { log = new ConsoleLog(); context.Provide(log); }
        // 与独立宿主同一份 ledger 装配：facts 聚合一次，/api/cordis/events 的连接
        // 刷新后从有界历史续读（#194 snapshot-then-stream）。
        // 已有 ledger 就**复用**（例如 debug-host 行在本行之前引导入；#1234 的 live
        // 变更记录必须落在同一份事实流里，否则面板看不到调试面做过的变更）；只有
        // 自己创建时才由本作用域负责释放。
        var ledger = context.Get<ConsoleLedger>();
        if (ledger is null)
        {
            ledger = new ConsoleLedger();
            context.Effect(ledger.Dispose);
            context.Provide(ledger);
        }
        var incidentActivation = ConsoleLedgerMount.Mount(context, ledger, log, context.Require<DynamicPackageRegistry>());
        context.Effect(incidentActivation.DisposeAsync);
        var api = new ConsoleApi(new Management(context.Require<ICompositionManagement>()), context.Require<DynamicPackageRegistry>(),
            log, context, "cordis-console", "cordis-console", ledger, incidentActivation);
        // #1030：调用证据薄桥——只投影本宿主 live 会话的持久尾窗，经既有
        // ISessionQuery 权威读取，不枚举 corpus、不另建账本。
        context.Provide<IConsoleInvocationEvidenceSource>(new ConsoleInvocationEvidenceBridge(context));
        context.RegisterClientModule(new ClientModuleContribution
        { Id = ConsoleClientAssets.ModuleId, Bundle = new ClientBundleSource.Embedded(typeof(ConsoleClientAssets).Assembly, ConsoleClientAssets.ModuleResource), Routes = ["/cordis"], Immediate = true });
        // #194 面板模块：inject 边闭合在 /cordis 组内指向壳，保证壳先提供契约服务。
        foreach (var (id, resource) in ConsoleClientAssets.PanelModules)
        {
            context.RegisterClientModule(new ClientModuleContribution
            { Id = id, Bundle = new ClientBundleSource.Embedded(typeof(ConsoleClientAssets).Assembly, resource), Routes = ["/cordis"], Immediate = true, Inject = [ConsoleClientAssets.ModuleId] });
        }
        context.Effect(server.Register(WebRouteKind.Prefix, ConsoleHttp.Prefix, async http =>
        {
            var auth = context.Get<IBrowserRequestAuth>();
            if (auth is null) { http.Response.StatusCode = 401; return; }
            if (!auth.IsTrusted(http)) { http.Response.StatusCode = 403; return; }
            if (!auth.IsAuthenticated(http)) { http.Response.StatusCode = 401; return; }
            await ConsoleHttp.HandleAsync(http, api, context.Scope.Cancellation).ConfigureAwait(false);
        }).Dispose);
        // /cordis 页面由现有 WebFrontend 的 route-specific roster 投影供页。
        // 固定 manifest 只供独立 Cordis 宿主；这里不创建第二个浏览器装配 authority。
        context.Effect(server.Register(WebRouteKind.Prefix, "/cordis-assets", http =>
            ConsoleClientAssets.ServeAsync(http, (http.Request.Path.Value ?? "")["/cordis-assets".Length..].TrimStart('/'))).Dispose);
    }

    private sealed class Management(ICompositionManagement authority) : IConsoleManagement
    {
        public async ValueTask<ConsolePanelState> GetStateAsync(CancellationToken cancellation = default)
        {
            var state = await authority.GetStateAsync(cancellation).ConfigureAwait(false);
            return new(state.Source, state.Yaml, state.Revision, state.Generation, state.RegistryGeneration,
                state.Health.ToString().ToLowerInvariant(), state.DisposalRequired,
                state.LastUpdate is { } last ? new ConsoleLastUpdate(last.UpdateId, last.Outcome.ToString().ToLowerInvariant(),
                    last.BaseRevision, last.Revision, last.Generation, last.Failure, last.DisposalRequired) : null,
                state.Rows.Select(row => new ConsoleRowState(row.Id, row.Name, row.Enabled, row.ConfigYaml, row.Source, row.FiberId)).ToArray(),
                state.Fibers.Select(fiber => new ConsoleFiberState(fiber.FiberId, fiber.PluginTypeName, fiber.RowId, fiber.Generation, fiber.Phase, fiber.Bucket ?? fiber.Phase, fiber.Failure, fiber.Inject, fiber.Missing, fiber.ParentFiberId)).ToArray(),
                state.Services.Select(service => new ConsoleServiceState(service.Key, service.OwnerFiberId, service.Generation, service.Published)).ToArray(), state.Catalog);
        }
        public async ValueTask<ConsolePatchPreview> PreviewAsync(string yaml, CancellationToken cancellation = default)
        {
            var preview = await authority.PreviewPatchAsync(yaml, cancellation).ConfigureAwait(false);
            return new(preview.BaseRevision, preview.Valid, preview.Error,
                preview.Rows.Select(row => new ConsolePatchRow(row.Id, row.Name, row.Change.ToString().ToLowerInvariant(), row.Enabled)).ToArray(),
                preview.RenderedYaml);
        }
        public async ValueTask<ConsoleEnvPreview> PreviewEnvironmentAsync(string yaml, CancellationToken cancellation = default)
        {
            var preview = await authority.PreviewEnvironmentAsync(yaml, cancellation).ConfigureAwait(false);
            return new(preview.ResolvedYaml, preview.Error,
                preview.Variables.Select(variable => new ConsoleEnvVariable(
                    variable.Name, variable.Fallback, variable.IsSet, variable.Resolved)).ToArray());
        }
        public async ValueTask<ConsoleApplyResult> ApplyAsync(string yaml, long baseRevision, CancellationToken cancellation = default)
        {
            var result = await authority.ApplyPatchAsync(yaml, baseRevision, cancellation).ConfigureAwait(false);
            return new(
                result.UpdateId,
                result.Outcome.ToString().ToLowerInvariant(),
                result.BaseRevision,
                result.Revision,
                result.Generation,
                result.Failure,
                result.DisposalRequired);
        }

        public async ValueTask<ConsoleFiberRestartResult> RestartFiberAsync(
            string fiberId, long generation, long expectedRevision, string? forbiddenRowId = null, CancellationToken cancellation = default)
            => new((await authority.RestartFiberAsync(fiberId, generation, expectedRevision, forbiddenRowId, cancellation)
                .ConfigureAwait(false)).Outcome);
    }
}
