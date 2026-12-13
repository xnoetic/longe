using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cordis;
using Cordis.Loader;
using Microsoft.Extensions.AI;
using Longe.Composition;
using Longe.Core;
using Longe.Core.Tools;
using Longe.Core.AgentLoop;

namespace Longe.Extensions;

/// <summary>
/// The <c>tool:cordis</c> product plugin — the merged port of upstream
/// <c>cordis-host-runner/src/index.ts</c> and <c>extensions/tool-cordis/src/index.ts</c>
/// (anchor <c>c291e7961a515f6d7af9304e7fd1d257929aef26</c>). It owns the
/// <see cref="DynamicCordisRunnerService"/>, registers the Host Inspect providers and
/// the six <c>cordis_*</c> model tools, and injects <c>@pluginId</c> reference context
/// on <c>agent/pre-step</c>. Upstream's <c>tool:cordis</c> prompt section is retired by
/// #353（D-D22）：动态运行时教学并入 creator preset 的 persona 与随附 skills。
/// </summary>
/// <remarks>
/// Upstream's <c>presentCall</c>/<c>presentationMeta</c> card-metadata channel has no
/// Longe analog (<c>ToolPresentationContent</c> carries only kind/label/image), so it
/// is a documented omission; the model-visible text is the upstream
/// <c>output.render</c> payload verbatim.
/// </remarks>
public sealed class CordisExtensionsPlugin : Plugin
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // 前界：非单词字符或行首（允许 `(@foo-3)`、`"[@x-1]"`），但不能是字母数字
    // 直接前缀（`email@x-1` 不是显式引用）。后界：\b 允许标点结尾
    // （`@foo-3,`、`(@bar-4)`、`@baz-2.`）——只要求空白/行尾会静默丢掉显式引用。
    private static readonly Regex PluginIdReference =
        new(@"(?:^|[^\w])@([a-z]{3,6}-\d+)\b", RegexOptions.Compiled);

    private static readonly JsonNode EmptyInput = JsonNode.Parse(
        """{"type":"object","properties":{},"additionalProperties":false}""")!;

    private static readonly JsonNode AnyOutput = JsonNode.Parse(
        """{"description":"JSON data owned by this inspect provider."}""")!;

    private static readonly JsonNode ServiceInput = ExactInput(
        "service",
        "Exact Service key. Omit it for the compact Service and method-signature directory.");

    private static readonly JsonNode EventInput = ExactInput(
        "event",
        "Exact Event name. Omit it for the compact Event and listener-signature directory.");

    private static readonly JsonNode ServiceOutput = JsonNode.Parse(
        """{"description":"Compact Service directory, or one exact Service contract with only its referenced type declarations."}""")!;

    private static readonly JsonNode EventOutput = JsonNode.Parse(
        """{"description":"Compact Event directory, or one exact Event contract with only its referenced type declarations."}""")!;

    private static readonly JsonNode ConfigInput = JsonNode.Parse(
        """{"type":"object","properties":{"entry":{"type":"string","description":"Exact Loader entry id from the directory; returns that entry's projected Config schema."},"name":{"type":"string","description":"Exact plugin package name; limits the directory to its entries."},"offset":{"type":"number","description":"Zero-based directory offset; defaults to 0."},"limit":{"type":"number","description":"Directory page size, from 1 to 100; defaults to 25."}},"additionalProperties":false}""")!;

    private static readonly JsonNode ConfigOutput = JsonNode.Parse(
        """{"description":"One directory page of live entries with patch ids, Config status, total, and nextOffset, or one entry's projected JSON Schema with shared definitions, omission acceptance, and projection limitations."}""")!;

    private const int DefaultConfigLimit = 25;

    private const int MaxConfigLimit = 100;

    private Context _context = null!;
    private DynamicCordisRunnerService? _runner;
    private IAgentRegistry _agents = null!;

    /// <summary>
    /// Hard dependencies: the model-tool registry and the agent registry that resolves
    /// the requesting Session to its live Agent.
    /// </summary>
    /// <remarks>
    /// Upstream also injects <c>dynamicCordisRunner</c> and <c>cordisInspect</c>; both are
    /// created by this merged plugin itself, so they are owned rather than injected.
    /// </remarks>
    public override IReadOnlyList<Type> Inject { get; } =
        [typeof(IToolRegistry), typeof(IAgentRegistry)];

    private readonly CordisExtensionsConfig _config;

    /// <summary>Create the plugin bound to its catalog Config row (K56)。</summary>
    /// <param name="config">组合配置；null（直接 new）时用上游默认。</param>
    public CordisExtensionsPlugin(CordisExtensionsConfig? config = null)
        => _config = config ?? new CordisExtensionsConfig();

    /// <summary>The dynamic Cordis runner owned by this plugin.</summary>
    public DynamicCordisRunnerService Runner
        => _runner ?? throw new InvalidOperationException("The dynamic Cordis runner is not mounted.");

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        _context = context;
        var tools = context.Require<IToolRegistry>();
        _agents = context.Require<IAgentRegistry>();

        TimeSpan ClientTimeout() => TimeSpan.FromMilliseconds(_config.ClientInspectTimeoutMs.Get());
        if (_config.InspectOnly)
        {
            // SDK 仅装配只读目录，不创建动态编译执行入口。
            var inspect = new CordisInspectRegistry(context, ClientTimeout);
            context.Effect(inspect.Dispose);
            RegisterInspect(context, tools, inspect);
            return;
        }

        var runner = _runner = new DynamicCordisRunnerService(context, ClientTimeout);
        context.Effect(runner.DisposeAsync);
        context.Provide(runner);
        context.Provide<IDynamicCordisRunner>(runner);
        context.Provide(runner.Packages);
        RegisterInspect(context, tools, runner.Inspect);
        context.RegisterTool(InspectSelfTool(runner));
        context.RegisterTool(DefineTool(runner));
        context.RegisterTool(RunTool(runner));
        context.RegisterTool(StopTool(runner));
        context.RegisterTool(UndefineTool(runner));

        context.OnAgentPreStep(null, InjectReferencesAsync);
    }

    private void RegisterInspect(Context context, IToolRegistry tools, CordisInspectRegistry inspect)
    {
        context.Provide(inspect);
        foreach (var provider in HostInspectProviders(tools, context))
            context.Effect(inspect.Register(provider).Dispose);
        context.RegisterTool(InspectTool(inspect), options: new ToolRegistrationOptions { IsConcurrencySafe = static _ => true });
    }

    private CordisTool InspectTool(CordisInspectRegistry inspect)
        => new(
            "cordis_inspect",
            "Call with {} for the running Longe version and visible read-only provider directory. "
            + "To query, pass {query: {platform, provider, method, input?}} using the returned method schema. "
            + "Host queries run locally. Client queries require a connected page. This cannot invoke business services.",
            async (parameters, arguments, cancellationToken) =>
            {
                if (!parameters.TryGetPropertyValue("query", out var query))
                {
                    var assembly = typeof(CordisExtensionsPlugin).Assembly;
                    var version = System.Reflection.CustomAttributeExtensions
                        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)
                        ?.InformationalVersion ?? assembly.GetName().Version?.ToString();
                    return new JsonObject
                    {
                        ["longeVersion"] = version,
                        ["providers"] = JsonSerializer.SerializeToNode(inspect.List()),
                    };
                }

                var args = query!.AsObject();
                var platform = args["platform"]!.GetValue<string>();
                var provider = args["provider"]!.GetValue<string>();
                var method = args["method"]!.GetValue<string>();
                var agent = RequireAgent(arguments);
                JsonNode? data;
                try
                {
                    data = await inspect.QueryAsync(
                            platform == "host" ? CordisInspectPlatform.Host : CordisInspectPlatform.Client,
                            provider,
                            method,
                            args.TryGetPropertyValue("input", out var input) ? input : null,
                            agent,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not IToolStructuredFailure)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw ClassifyInspectFailure(provider, method, ex);
                }

                return new JsonObject
                {
                    ["platform"] = platform,
                    ["provider"] = provider,
                    ["method"] = method,
                    ["data"] = data,
                };
            },
            static (_, value) => RenderJson(value));

    private CordisTool InspectSelfTool(DynamicCordisRunnerService runner)
        => new(
            "cordis_inspect_self",
            "Inspect dynamic Cordis objects owned by the current Session at increasing levels of detail. With no IDs, "
            + "list only Plugin summaries. With pluginId alone, return version pointers, the latest Run, and every Package "
            + "summary. Only pluginId plus packageId returns that immutable Package's Host/Client source and runtime "
            + "diagnostics. packageId cannot be supplied alone. Query an exact Package before handling @pluginId, repairing "
            + "an asynchronous failure, or defining an updated version. This Tool is read-only: it neither executes code "
            + "nor changes version pointers.",
            (args, arguments, _) =>
            {
                var agent = RequireAgent(arguments);
                var hasPackageId = args.TryGetPropertyValue("packageId", out var packageIdNode) && packageIdNode is not null;
                var hasPluginId = args.TryGetPropertyValue("pluginId", out var pluginIdNode) && pluginIdNode is not null;
                if (hasPackageId && !hasPluginId)
                {
                    throw new ToolArgsException("cordis_inspect_self packageId requires pluginId");
                }

                if (!hasPluginId)
                {
                    var plugins = new JsonArray();
                    foreach (var reference in runner.ListPlugins(agent))
                    {
                        plugins.Add(SelfSummary(reference));
                    }

                    return ValueTask.FromResult<JsonNode?>(new JsonObject
                    {
                        ["mode"] = "plugins",
                        ["plugins"] = plugins,
                    });
                }

                var pluginId = pluginIdNode!.GetValue<string>();
                try
                {
                    if (!hasPackageId)
                    {
                        var plugin = runner.InspectPlugin(agent, pluginId);
                        var result = new JsonObject { ["mode"] = "plugin" };
                        MoveInto(result, SelfSummary(plugin));
                        var packages = new JsonArray();
                        foreach (var package in plugin.Packages)
                        {
                            packages.Add(new JsonObject
                            {
                                ["packageId"] = package.PackageId,
                                ["name"] = package.Name,
                                ["purpose"] = package.Purpose,
                                ["hasHostHalf"] = package.HasHostHalf,
                                ["hasClientHalf"] = package.HasClientHalf,
                                ["isCurrent"] = package.PackageId == plugin.CurrentPackageId,
                                ["isNext"] = package.PackageId == plugin.NextPackageId,
                            });
                        }

                        result["packages"] = packages;
                        return ValueTask.FromResult<JsonNode?>(result);
                    }

                    return ValueTask.FromResult<JsonNode?>(
                        InspectSelfPackage(agent, pluginId, packageIdNode!.GetValue<string>()));
                }
                catch (Exception ex) when (ex is not IToolStructuredFailure)
                {
                    throw ClassifyDynamicCordisException(ex, DynamicCordisErrorCodes.OperationFailed);
                }
            },
            static (_, value) => RenderJson(value));

    private CordisTool DefineTool(DynamicCordisRunnerService runner)
        => new(
            "cordis_define",
            "Define an immutable Cordis Package. For a new Plugin, use kind:\"new\" and provide only a semantic prefix of "
            + "3–6 lowercase English letters; the Host returns the final pluginId and packageId. To modify an existing "
            + "Plugin, use kind:\"existing\" with its exact pluginId to append a Package without overwriting older versions. "
            + "Provide at least one of code.host and code.client. code.host is C# source declaring exactly one public "
            + "non-abstract class implementing IPlugin with a parameterless constructor; code.client is a plain JavaScript "
            + "function body that returns the Client-half Plugin object, with no TypeScript, JSX, or import transformation. "
            + "Query Inspect before depending on a Service, Event, Builtin, Slot, or token. Define validates "
            + "parameters and syntax and records source after danger-full-access approval; it does not execute apply "
            + "or change currentPackageId. On success, call cordis_run with the returned IDs.",
            async (args, arguments, cancellationToken) =>
            {
                var agent = RequireAgent(arguments);
                await ApproveHostCodeAsync(arguments, agent, "cordis_define", cancellationToken)
                    .ConfigureAwait(false);
                var selectorNode = args["plugin"]!.AsObject();
                var selector = selectorNode["kind"]!.GetValue<string>() == "new"
                    ? DynamicCordisPluginSelector.New(selectorNode["idPrefix"]!.GetValue<string>())
                    : DynamicCordisPluginSelector.Existing(selectorNode["pluginId"]!.GetValue<string>());
                var code = args["code"]!.AsObject();
                DynamicCordisDefineReceipt receipt;
                try
                {
                    receipt = await runner.DefineAsync(new DynamicCordisDefineRequest
                    {
                        SessionId = agent.Id,
                        Plugin = selector,
                        Name = args["name"]!.GetValue<string>(),
                        Purpose = args["purpose"]!.GetValue<string>(),
                        Code = new DynamicCordisCode
                        {
                            Host = code["host"]?.GetValue<string>(),
                            Client = code["client"]?.GetValue<string>(),
                        },
                    })
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not IToolStructuredFailure)
                {
                    throw ClassifyDynamicCordisException(ex, DynamicCordisErrorCodes.DefineFailed);
                }
                return new JsonObject
                {
                    ["pluginId"] = receipt.PluginId,
                    ["packageId"] = receipt.PackageId,
                    ["name"] = receipt.Name,
                    ["purpose"] = receipt.Purpose,
                    ["hasHostHalf"] = receipt.HasHostHalf,
                    ["hasClientHalf"] = receipt.HasClientHalf,
                };
            },
            static (_, value) =>
            {
                var result = value!.AsObject();
                return $"Defined {result["pluginId"]!.GetValue<string>()}/{result["packageId"]!.GetValue<string>()} "
                    + $"({result["name"]!.GetValue<string>()}); it is not running yet. "
                    + "Use cordis_run to activate this Package.";
            });

    private CordisTool RunTool(DynamicCordisRunnerService runner)
        => new(
            "cordis_run",
            "Activate one exact Package of a dynamic Plugin. Use mode:\"run\" for the first activation, restarting "
            + "currentPackageId, or rollback. When current exists, use mode:\"update\" to switch to a different Package, "
            + "even if the Plugin is currently stopped. An unauthorized Client Package creates an approval request and "
            + "returns awaiting-approval; an authorized Package returns starting and continues asynchronously in the "
            + "browser. Neither result waits for the final outcome inside the Tool. currentPackageId changes only after "
            + "complete success; on failure, the old current and target next remain. Asynchronous success, rejection, or "
            + "technical failure is reported through state and steering. After a technical failure, read diagnostics with "
            + "cordis_inspect_self, correct the same Plugin, and retry autonomously. Do not request approval again after "
            + "the user rejects it.",
            async (args, arguments, cancellationToken) =>
            {
                var agent = RequireAgent(arguments);
                await ApproveHostCodeAsync(arguments, agent, "cordis_run", cancellationToken)
                    .ConfigureAwait(false);
                var pluginId = args["pluginId"]!.GetValue<string>();
                var packageId = args["packageId"]!.GetValue<string>();
                var receipt = await runner.RunAsync(
                        agent,
                        pluginId,
                        packageId,
                        args["mode"]!.GetValue<string>() == "update"
                            ? CordisDynamicRunMode.Update
                            : CordisDynamicRunMode.Run,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!receipt.Ok)
                {
                    throw new DynamicCordisException(
                        MapCordisReceiptReason(receipt.Reason),
                        receipt.Message ?? "dynamic plugin run failed");
                }

                if (receipt.Status != CordisRunResponseStatus.Running)
                {
                    var pending = new JsonObject();
                    if (receipt.Status is { } status)
                    {
                        pending["status"] = JsonSerializer.SerializeToNode(status);
                    }

                    pending["pluginId"] = pluginId;
                    pending["packageId"] = packageId;
                    pending["pluginRunId"] = receipt.PluginRunId;
                    if (receipt.Mode is { } mode)
                    {
                        pending["mode"] = JsonSerializer.SerializeToNode(mode);
                    }

                    if (receipt.CurrentPackageId is not null)
                    {
                        pending["currentPackageId"] = receipt.CurrentPackageId;
                    }

                    pending["nextPackageId"] = receipt.NextPackageId;
                    return pending;
                }

                var fiber = runner.Snapshot(agent)
                    .FirstOrDefault(candidate => candidate.PluginId == pluginId) is
                { ActiveRun: { PluginRunId: var runId, Fiber: var handle } }
                        && runId == receipt.PluginRunId
                    ? handle
                    : null;
                var host = new JsonObject();
                if (fiber is null)
                {
                    host["status"] = "absent";
                    host["provides"] = new JsonArray();
                    host["waitingFor"] = new JsonArray();
                }
                else
                {
                    var missing = MissingServices(fiber);
                    host["status"] = missing.Count == 0 ? "running" : "waiting";
                    host["provides"] = JsonSerializer.SerializeToNode(ProvidedServices(fiber));
                    host["waitingFor"] = JsonSerializer.SerializeToNode(missing);
                }

                var client = new JsonObject
                {
                    ["status"] = receipt.ClientWaitingFor is null
                        ? "absent"
                        : receipt.ClientWaitingFor.Count == 0 ? "running" : "waiting",
                    ["waitingFor"] = JsonSerializer.SerializeToNode(
                        receipt.ClientWaitingFor ?? (IReadOnlyList<string>)[]),
                };
                var running = new JsonObject
                {
                    ["status"] = "running",
                    ["pluginId"] = pluginId,
                    ["packageId"] = packageId,
                    ["pluginRunId"] = receipt.PluginRunId,
                    ["currentPackageId"] = receipt.CurrentPackageId,
                };
                if (receipt.NextPackageId is not null)
                {
                    running["nextPackageId"] = receipt.NextPackageId;
                }

                running["host"] = host;
                running["client"] = client;
                return running;
            },
            static (_, value) =>
            {
                var result = value!.AsObject();
                var pluginId = result["pluginId"]!.GetValue<string>();
                var packageId = result["packageId"]!.GetValue<string>();
                var pluginRunId = result["pluginRunId"]!.GetValue<string>();
                return result["status"]!.GetValue<string>() switch
                {
                    "awaiting-approval" => $"{pluginId}/{packageId} is awaiting user approval ({pluginRunId}).",
                    "starting" => $"{pluginId}/{packageId} is starting asynchronously ({pluginRunId}).",
                    _ => $"{pluginId}/{packageId} is running ({pluginRunId}).",
                };
            });

    private CordisTool StopTool(DynamicCordisRunnerService runner)
        => new(
            "cordis_stop",
            "Stop the current Run of a dynamic Plugin and cancel unfinished approval or activation requests. Retain the "
            + "Plugin, every immutable Package, grants, currentPackageId, and nextPackageId so it can later run or update "
            + "directly. Stopping an already stopped Plugin succeeds idempotently. Use this Tool to disable effects "
            + "temporarily; use cordis_undefine for permanent removal.",
            async (args, arguments, _) =>
            {
                var pluginId = args["pluginId"]!.GetValue<string>();
                var receipt = await runner.StopAsync(RequireAgent(arguments), pluginId).ConfigureAwait(false);
                if (!receipt.Ok && receipt.Reason != "not-running")
                {
                    throw new DynamicCordisException(
                        MapCordisReceiptReason(receipt.Reason),
                        receipt.Message ?? "dynamic plugin stop failed");
                }

                return new JsonObject { ["pluginId"] = pluginId };
            },
            static (_, value) =>
                $"Dynamic Plugin {value!.AsObject()["pluginId"]!.GetValue<string>()} is stopped; "
                + "its definition and versions remain.");

    private CordisTool UndefineTool(DynamicCordisRunnerService runner)
        => new(
            "cordis_undefine",
            "Permanently remove a dynamic Plugin owned by the current Session. If it is running or awaiting approval, "
            + "first stop it and cancel the request, then delete every Package, grant, and version pointer. After this "
            + "returns, its pluginId, packageIds, @ reference, and Package business views are invalid; historical cards "
            + "retain only a \"Plugin removed\" record. Do not call this Tool when versions must remain available for restart "
            + "or rollback; use cordis_stop instead.",
            async (args, arguments, _) =>
            {
                var pluginId = args["pluginId"]!.GetValue<string>();
                var receipt = await runner.UndefineAsync(RequireAgent(arguments), pluginId).ConfigureAwait(false);
                if (!receipt.Ok)
                {
                    throw new DynamicCordisException(
                        MapCordisReceiptReason(receipt.Reason),
                        receipt.Message ?? "dynamic plugin run failed");
                }

                return new JsonObject
                {
                    ["pluginId"] = pluginId,
                    ["wasRunning"] = JsonValue.Create(receipt.WasRunning),
                };
            },
            static (_, value) =>
                $"Removed dynamic Plugin {value!.AsObject()["pluginId"]!.GetValue<string>()} and all of its Packages.");

    /// <summary>
    /// The <c>agent/pre-step</c> listener that resolves explicit <c>@pluginId</c>
    /// references in proposed user messages into injected context.
    /// </summary>
    private async ValueTask<AgentPreStepDecision> InjectReferencesAsync(
        AgentPreStepContext request,
        Func<ValueTask<AgentPreStepDecision>> next)
    {
        var decision = await next().ConfigureAwait(false);
        if (decision.Kind != AgentPreStepDecisionKind.Enter)
        {
            return decision;
        }

        var ids = ReferencedPluginIds(request.MaterializeAttributedMessages());
        if (ids.Count == 0)
        {
            return decision;
        }

        request.Cancellation.ThrowIfCancellationRequested();
        var agent = TryResolveAgent(request.Scope);
        var contexts = new List<AgentPreStepMessage>(ids.Count);
        foreach (var id in ids)
        {
            var reference = agent is null ? null : Runner.Reference(agent, id);
            var text = reference is null
                ? RenderUnavailableReference(id)
                : RenderReference(reference);
            contexts.Add(new AgentPreStepMessage(
                new ChatMessage(ChatRole.User, [new TextContent(text)]),
                InboxMessageSource.OfKind("tool-cordis")));
        }

        return AgentPreStepDecision.EnterAttributed(
            [.. decision.MaterializeAttributedMessages(), .. contexts]);
    }

    private JsonObject InspectSelfPackage(IAgent agent, string pluginId, string packageId)
    {
        var inspected = Runner.InspectPackage(agent, pluginId, packageId);
        var row = Runner.Snapshot(agent).FirstOrDefault(candidate => candidate.PluginId == pluginId);
        var package = row?.Packages.FirstOrDefault(candidate => candidate.PackageId == packageId);
        var active = row?.ActiveRun?.PackageId == packageId ? row.ActiveRun : null;
        var latest = inspected.LatestRun?.PackageId == packageId ? inspected.LatestRun : null;
        var hostWaiting = active?.Fiber is null
            ? (IReadOnlyList<string>)(latest?.Host.WaitingFor ?? [])
            : MissingServices(active.Fiber);
        var hostStatus = package?.HasHostHalf != true
            ? "absent"
            : latest?.Host.Status is { } latestHost
                ? WireName(latestHost)
                : active is null ? "stopped" : hostWaiting.Count == 0 ? "running" : "waiting";
        var clientStatus = package?.HasClientHalf != true
            ? "absent"
            : latest?.Client.Status is { } latestClient ? WireName(latestClient) : "stopped";

        var host = new JsonObject
        {
            ["status"] = hostStatus,
            ["provides"] = JsonSerializer.SerializeToNode(
                active?.Fiber is null ? (IReadOnlyList<string>)[] : ProvidedServices(active.Fiber)),
            ["waitingFor"] = JsonSerializer.SerializeToNode(hostWaiting),
            ["handlers"] = JsonSerializer.SerializeToNode(
                active?.Handlers ?? (IReadOnlyList<string>)[]),
        };
        if (latest?.Host.Error is { } hostError)
        {
            host["error"] = hostError;
        }

        var client = new JsonObject
        {
            ["status"] = clientStatus,
            ["waitingFor"] = JsonSerializer.SerializeToNode(
                latest?.Client.WaitingFor ?? (List<string>)[]),
        };
        if (latest?.Client.Error is { } clientError)
        {
            client["error"] = clientError;
        }

        if (active?.RenderFailure is { } renderFailure)
        {
            client["renderFailure"] = JsonSerializer.SerializeToNode(renderFailure);
        }

        var code = new JsonObject();
        if (inspected.Code.Host is { } hostSource)
        {
            code["host"] = hostSource;
        }

        if (inspected.Code.Client is { } clientSource)
        {
            code["client"] = clientSource;
        }

        return new JsonObject
        {
            ["mode"] = "package",
            ["plugin"] = SelfSummary(inspected),
            ["packageId"] = packageId,
            ["name"] = inspected.Name,
            ["purpose"] = inspected.Purpose,
            ["code"] = code,
            ["runtime"] = new JsonObject
            {
                ["state"] = SelfState(inspected),
                ["host"] = host,
                ["client"] = client,
            },
        };
    }

    private static JsonObject SelfSummary(DynamicCordisReference reference)
    {
        var latest = reference.LatestRun;
        var summary = new JsonObject
        {
            ["pluginId"] = reference.PluginId,
            ["name"] = reference.Name,
            ["packageCount"] = (reference as DynamicCordisPluginInspection)?.Packages?.Count ?? 1,
            ["state"] = SelfState(reference),
        };
        if (reference.CurrentPackageId is not null)
        {
            summary["currentPackageId"] = reference.CurrentPackageId;
        }

        if (reference.NextPackageId is not null)
        {
            summary["nextPackageId"] = reference.NextPackageId;
        }

        if (reference.ActiveRun is not null)
        {
            summary["activeRun"] = new JsonObject
            {
                ["pluginRunId"] = reference.ActiveRun.PluginRunId,
                ["packageId"] = reference.ActiveRun.PackageId,
            };
        }

        if (latest?.Status == CordisRunStatus.AwaitingApproval)
        {
            summary["pendingApproval"] = new JsonObject
            {
                ["pluginRunId"] = latest.PluginRunId,
                ["packageId"] = latest.PackageId,
                ["mode"] = JsonSerializer.SerializeToNode(latest.Mode),
            };
        }

        return summary;
    }

    private static string SelfState(DynamicCordisReference reference)
    {
        var status = reference.LatestRun?.Status;
        if (status == CordisRunStatus.AwaitingApproval)
        {
            return "awaiting-approval";
        }

        if (status is CordisRunStatus.ClientPending or CordisRunStatus.StartingHost)
        {
            return "client-pending";
        }

        if (status is CordisRunStatus.Failed or CordisRunStatus.Rejected or CordisRunStatus.Cancelled)
        {
            return "failed";
        }

        if (status == CordisRunStatus.Waiting)
        {
            return "waiting";
        }

        if (status == CordisRunStatus.Running)
        {
            return "running";
        }

        if (reference.ActiveRun is not null)
        {
            return "running";
        }

        return reference.CurrentPackageId is null ? "defined" : "stopped";
    }

    private static IReadOnlyList<string> ReferencedPluginIds(IReadOnlyList<AgentPreStepMessage> messages)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Source.Kind != InboxMessageSource.User)
            {
                continue;
            }

            var text = string.Join(
                '\n',
                message.Materialize().Contents.OfType<TextContent>().Select(block => block.Text));
            foreach (Match match in PluginIdReference.Matches(text))
            {
                if (seen.Add(match.Groups[1].Value))
                {
                    found.Add(match.Groups[1].Value);
                }
            }
        }

        return found;
    }

    private static string RenderReference(DynamicCordisReference reference)
    {
        var mode = reference.CurrentPackageId is null ? "run" : "update";
        return string.Join(
            '\n',
            "<cordis_dynamic_plugin_context>",
            JsonSerializer.Serialize(reference, reference.GetType(), Indented),
            "",
            $"The user explicitly referenced @{reference.PluginId}. Use Package {reference.PackageId} as the base for this modification.",
            $"Before modifying it, call cordis_inspect_self with pluginId=\"{reference.PluginId}\" and packageId=\"{reference.PackageId}\" to read the exact metadata and source.",
            $"Use cordis_define with plugin.kind=\"existing\" and the original pluginId=\"{reference.PluginId}\" to append an immutable Package.",
            $"Do not create a new Plugin for this request. After cordis_define succeeds, call cordis_run mode=\"{mode}\" with the returned packageId.",
            "</cordis_dynamic_plugin_context>");
    }

    private static string RenderUnavailableReference(string id)
        => string.Join(
            '\n',
            "<cordis_dynamic_plugin_context>",
            $"The user explicitly referenced @{id}, but this Plugin is unavailable in the current Session.",
            "It may have been removed, belong to another Session, or have been lost when the Longe process restarted.",
            "Do not claim that it was updated or silently create a replacement Plugin. Tell the user that the reference is currently unavailable.",
            "</cordis_dynamic_plugin_context>");

    /// <summary>The Host inspect provider directory — verbatim port of upstream <c>providers.ts</c>.</summary>
    private static IReadOnlyList<HostCordisInspectProviderRegistration> HostInspectProviders(
        IToolRegistry tools,
        Context context)
        =>
        [
            Registration(
                "Service",
                "Progressive Host Service discovery: compact capability/signature directory, then one exact coding contract.",
                "listService",
                input => ValueTask.FromResult<JsonNode?>(
                    CordisApiCatalog.QueryServiceApi(ReadExact(input, "service"))),
                ServiceInput,
                ServiceOutput),
            Registration(
                "Event",
                "Progressive Host Event discovery: compact listener directory, then one exact event contract.",
                "listEvents",
                input => ValueTask.FromResult<JsonNode?>(
                    CordisApiCatalog.QueryEventApi(ReadExact(input, "event"), CordisApiCatalog.HostEventApi)),
                EventInput,
                EventOutput),
            new HostCordisInspectProviderRegistration(
                new CordisInspectProviderManifest(
                    "Config",
                    "Progressive live plugin Config discovery: paged entry directory with Config status, then one entry's exact JSON Schema.",
                    [new CordisInspectMethodManifest(
                        "listConfigs",
                        "Return one directory page of live entries with patch ids, Config status, total, and nextOffset — or one entry's projected JSON Schema with shared definitions, omission acceptance, and projection limitations.",
                        ConfigInput,
                        ConfigOutput)]),
                async (method, input, query) =>
                {
                    if (method != "listConfigs")
                    {
                        throw InspectErrorCodes.Stamp(
                            new InvalidOperationException($"unknown Config inspect method \"{method}\""),
                            InspectErrorCodes.MethodNotFound);
                    }

                    var management = context.Get<ICompositionManagement>()
                        ?? throw InspectErrorCodes.Stamp(
                            new InvalidOperationException(
                                "Config inspection requires the Loader that mounted this profile; this Host was composed without one"),
                            ToolContextErrorCodes.Unavailable);
                    var snapshot = await management.GetStateAsync(query.Signal).ConfigureAwait(false);
                    return QueryLiveConfig(
                        snapshot.Rows,
                        context.Get<PluginCatalog>(),
                        context.Get<IPackageDirectoryLocator>(),
                        input);
                }),
            Registration(
                "Builtin",
                "C# symbols available to a dynamic Host half.",
                "listBuiltins",
                _ => ValueTask.FromResult<JsonNode?>(new JsonObject
                {
                    ["builtins"] = JsonSerializer.SerializeToNode(
                        CordisApiCatalog.HostBuiltins,
                        CordisCatalogJsonContext.Default.CordisHostBuiltinEntryArray),
                    ["referencedTypes"] = new JsonArray(),
                })),
            new HostCordisInspectProviderRegistration(
                new CordisInspectProviderManifest(
                    "Tool",
                    "Tools visible to the requesting Agent, including scoped and dynamic registrations.",
                    [new CordisInspectMethodManifest(
                        "listTools",
                        "Return every Tool schema currently callable by this Agent.",
                        EmptyInput,
                        AnyOutput)]),
                async (method, _, context) =>
                {
                    if (method != "listTools")
                    {
                        throw InspectErrorCodes.Stamp(
                            new InvalidOperationException($"unknown Tool inspect method \"{method}\""),
                            InspectErrorCodes.MethodNotFound);
                    }

                    AgentPipelineScope? scope = null;
                    try
                    {
                        await using var snapshot =
                            await context.Agent.AcquirePipelineAsync(context.Signal).ConfigureAwait(false);
                        scope = snapshot.Scope;
                    }
                    catch (NotSupportedException)
                    {
                        // Agents without a pipeline snapshot fall back to the global view.
                    }

                    var list = new JsonArray();
                    foreach (var declaration in tools.GetDeclarations(scope))
                    {
                        var entry = new JsonObject
                        {
                            ["name"] = declaration.Name,
                            ["description"] = declaration.Description,
                            ["parameters"] = JsonNode.Parse(declaration.Parameters.GetRawText()),
                        };
                        if (declaration.Output is { } output)
                        {
                            entry["output"] = JsonNode.Parse(output.GetRawText());
                        }

                        list.Add(entry);
                    }

                    return new JsonObject { ["tools"] = list };
                }),
        ];

    /// <summary>
    /// One directory row's live Config projection — port of upstream <c>liveConfig</c>.
    /// Longe compositions are flat, so <c>patchId</c> is always the row id and the
    /// upstream <c>tree</c>/<c>unsupported</c> statuses never occur here; they stay in
    /// the status vocabulary.
    /// </summary>
    private sealed record LiveConfigEntry(string Id, string PatchId, string Name, string Status);

    private sealed record ConfigQuery(string? Entry, string? Name, int Offset, int Limit);

    /// <summary>
    /// Answers the <c>Config.listConfigs</c> inspect query from the live composition
    /// state — port of upstream <c>queryLiveConfig</c> over
    /// <see cref="ICompositionManagement"/> rows instead of Loader entries.
    /// </summary>
    private static JsonNode QueryLiveConfig(
        IReadOnlyList<CompositionRowState> rows,
        PluginCatalog? catalog,
        IPackageDirectoryLocator? packages,
        JsonNode? input)
    {
        var query = ParseConfigQuery(input);
        var entries = rows.Select(row => LiveConfig(row, catalog)).ToArray();
        if (query.Entry is null)
        {
            var matching = query.Name is null
                ? entries
                : entries.Where(entry => entry.Name == query.Name).ToArray();
            var page = matching.Skip(query.Offset).Take(query.Limit).Select(Listing).ToArray();
            var end = query.Offset + page.Length;
            return ToJson(new JsonObject
            {
                ["entries"] = new JsonArray(page),
                ["total"] = matching.Length,
                ["nextOffset"] = end < matching.Length ? JsonValue.Create(end) : null,
            });
        }

        var index = Array.FindIndex(entries, entry => entry.Id == query.Entry);
        if (index < 0)
        {
            throw InspectErrorCodes.Stamp(
                new ArgumentException($"unknown entry id \"{query.Entry}\""),
                InspectErrorCodes.TargetNotFound);
        }

        var entry = entries[index];
        var listed = Listing(entry);
        var row = rows[index];
        if (row.PackageId is { } packageId
            && row.PackageVersion is { } version
            && packages?.DirectoryOf(packageId, version) is { } packageDir)
        {
            listed["packageDir"] = packageDir;
        }

        if (entry.Status != "schema")
        {
            return ToJson(listed);
        }

        var prefix = ConfigDefPrefix(rows, catalog, index);
        var projection = ConfigTypeProjector.Project(catalog!.ConfigTypeOf(row.Name)!, prefix);
        listed["acceptsMissing"] = projection.AcceptsMissing;
        listed["limitations"] = new JsonArray(
            projection.Limitations.Select(limitation => JsonValue.Create(limitation)).ToArray());
        var definitions = new JsonObject();
        foreach (var (key, value) in projection.Definitions)
        {
            definitions[key] = value;
        }

        definitions[ConfigTypeProjector.EnvExpressionDefName] = ConfigTypeProjector.EnvExpressionSchema();
        listed["schema"] = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$defs"] = definitions,
            ["$ref"] = $"#/$defs/{prefix}",
        };
        return ToJson(listed);
    }

    /// <summary>
    /// Upstream <c>toJson</c>: the projected document is JSON by construction, but CLR-backed
    /// scalars (typed ints) fail the inspect output's lossless-JSON gate — re-serializing
    /// normalizes every leaf to its wire form, the same values the CLI dump serializes.
    /// </summary>
    private static JsonNode ToJson(JsonObject value)
        => JsonNode.Parse(value.ToJsonString())!;

    private static LiveConfigEntry LiveConfig(CompositionRowState row, PluginCatalog? catalog)
    {
        var status = !row.Enabled
            ? "inactive"
            : catalog?.ConfigTypeOf(row.Name) is null ? "absent" : "schema";
        return new(row.Id, row.Id, row.Name, status);
    }

    private static JsonObject Listing(LiveConfigEntry entry)
        => new()
        {
            ["id"] = entry.Id,
            ["patchId"] = entry.PatchId,
            ["name"] = entry.Name,
            ["status"] = entry.Status,
        };

    /// <summary>
    /// The <c>$defs</c> name this row's config type would carry in the
    /// <c>--dump-config-schema</c> document — the same first-encounter dedup order over
    /// every row, so the entry schema is byte-identical to the dump's projection.
    /// </summary>
    private static string ConfigDefPrefix(
        IReadOnlyList<CompositionRowState> rows,
        PluginCatalog? catalog,
        int target)
    {
        var targetType = catalog?.ConfigTypeOf(rows[target].Name)
            ?? throw new InvalidOperationException(
                $"row {rows[target].Id} has no projected config type");
        var ordered = new List<Type>();
        foreach (var row in rows)
        {
            var configType = catalog.ConfigTypeOf(row.Name);
            if (configType is not null && !ordered.Contains(configType))
            {
                ordered.Add(configType);
            }
        }

        return $"config{ordered.IndexOf(targetType)}";
    }

    private static ConfigQuery ParseConfigQuery(JsonNode? input)
    {
        var fields = input as JsonObject ?? new JsonObject();
        string? Text(string key)
        {
            var value = fields[key];
            if (value is null)
            {
                return null;
            }

            if (value is not JsonValue scalar
                || !scalar.TryGetValue<string>(out var text)
                || text.Length == 0)
            {
                throw InspectErrorCodes.Stamp(
                    new ArgumentException($"{key} must be a non-empty string"),
                    ToolFailureCodes.InvalidArguments);
            }

            return text;
        }

        var offset = QueryInt(fields, "offset") ?? 0;
        if (offset < 0)
        {
            throw InspectErrorCodes.Stamp(
                new ArgumentException("offset must be a non-negative integer"),
                ToolFailureCodes.InvalidArguments);
        }

        var limit = QueryInt(fields, "limit") ?? DefaultConfigLimit;
        if (limit < 1 || limit > MaxConfigLimit)
        {
            throw InspectErrorCodes.Stamp(
                new ArgumentException($"limit must be an integer from 1 to {MaxConfigLimit}"),
                ToolFailureCodes.InvalidArguments);
        }

        return new ConfigQuery(Text("entry"), Text("name"), offset, limit);
    }

    private static int? QueryInt(JsonObject fields, string key)
    {
        var value = fields[key];
        if (value is null)
        {
            return null;
        }

        if (value is JsonValue scalar && scalar.TryGetValue<int>(out var parsed))
        {
            return parsed;
        }

        throw InspectErrorCodes.Stamp(
            new ArgumentException(
                key == "offset"
                    ? "offset must be a non-negative integer"
                    : $"limit must be an integer from 1 to {MaxConfigLimit}"),
            ToolFailureCodes.InvalidArguments);
    }

    private static HostCordisInspectProviderRegistration Registration(
        string id,
        string description,
        string method,
        Func<JsonNode?, ValueTask<JsonNode?>> query,
        JsonNode? inputSchema = null,
        JsonNode? outputSchema = null)
        => new(
            new CordisInspectProviderManifest(
                id,
                description,
                [new CordisInspectMethodManifest(method, description, inputSchema ?? EmptyInput, outputSchema ?? AnyOutput)]),
            (requested, input, _) => requested == method
                ? query(input)
                : throw InspectErrorCodes.Stamp(
                    new InvalidOperationException($"unknown {id} inspect method \"{requested}\""),
                    InspectErrorCodes.MethodNotFound));

    private static JsonNode ExactInput(string field, string description)
        => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                [field] = new JsonObject { ["type"] = "string", ["description"] = description },
            },
            ["additionalProperties"] = false,
        };

    private static string? ReadExact(JsonNode? input, string field)
        => input is JsonObject record
            && record.TryGetPropertyValue(field, out var value)
            && value is JsonValue scalar
            && scalar.TryGetValue<string>(out var text)
            ? text
            : null;

    /// <summary>Declared-but-missing Services of a Fiber, in Inject declaration order.</summary>
    private IReadOnlyList<string> MissingServices(PluginHandle fiber)
        => fiber.Plugin.Inject
            .Where(key => !_context.Registry.Has(key))
            .Select(key => key.FullName ?? key.Name)
            .ToArray();

    /// <summary>Live Services published inside a Fiber subtree, sorted by key name.</summary>
    private IReadOnlyList<string> ProvidedServices(PluginHandle fiber)
    {
        var snapshot = _context.Registry.SnapshotRuntime();
        var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var row in snapshot.Fibers)
        {
            parents[row.FiberId] = row.ParentFiberId;
        }

        return snapshot.Services
            .Where(service => service.OwnerFiberId is not null
                && service.Published
                && WithinFiber(service.OwnerFiberId, fiber.FiberId, parents))
            .Select(service => service.Key.FullName ?? service.Key.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool WithinFiber(
        string fiberId,
        string rootFiberId,
        IReadOnlyDictionary<string, string?> parents)
    {
        var current = fiberId;
        while (true)
        {
            if (current == rootFiberId)
            {
                return true;
            }

            if (!parents.TryGetValue(current, out var parent) || parent is null || parent == current)
            {
                return false;
            }

            current = parent;
        }
    }

    /// <summary>宿主进程内编译/激活模型代码前，逐次结算完全权限升级。</summary>
    private async ValueTask ApproveHostCodeAsync(
        AIFunctionArguments arguments,
        IAgent agent,
        string toolName,
        CancellationToken cancellationToken)
    {
        var policies = _context.Get<Longe.Sandbox.ISandboxPolicyState>()
            ?? throw new Longe.Sandbox.SandboxEscalationException(
                "ISandboxPolicyState is missing; permission check failed closed.");
        var scope = ScopeOf(arguments);
        var callId = arguments.Context is not null
            && arguments.Context.TryGetValue(ToolInvocationContextKeys.ToolCallId, out var value)
            && value is string stamped
                ? stamped
                : string.Empty;
        await Longe.Sandbox.SandboxEscalation.ApproveEscalationAsync(
            "danger-full-access",
            $"{toolName} brings model-authored C# into the host process",
            policies.EffectivePolicy(agent.Session),
            "dynamic Cordis host code action",
            _context.Get<IApprovalService>(),
            agent,
            scope,
            callId,
            toolName,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The upstream <c>requireAgent</c> port — verbatim message on failure.</summary>
    private IAgent RequireAgent(AIFunctionArguments arguments)
    {
        var scope = ScopeOf(arguments);
        var agent = TryResolveAgent(scope);
        if (agent is null || scope?.Owner is null)
        {
            throw new ToolContextUnavailableException("Cordis dynamic tools require an Agent-backed session");
        }

        return agent;
    }

    private static Exception ClassifyInspectFailure(string provider, string method, Exception error)
    {
        if (error.Data[InspectErrorCodes.DataKey] is string stamped)
        {
            return stamped switch
            {
                ToolContextErrorCodes.Unavailable => new ToolContextUnavailableException(error.Message, error),
                ToolFailureCodes.InvalidArguments => new ToolArgsException(error.Message, error),
                _ => new InspectException(stamped, error.Message, error),
            };
        }

        if (error is ObjectDisposedException)
        {
            return new InspectException(InspectErrorCodes.ClientUnavailable, error.Message, error);
        }

        return new InspectException(
            InspectErrorCodes.Failed,
            $"Host Cordis inspect {provider}.{method} failed: {error.Message}",
            error);
    }

    private static Exception ClassifyDynamicCordisException(Exception error, string fallbackCode)
    {
        if (error is ArgumentException argError)
        {
            if (argError.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
                || argError.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return new DynamicCordisException(DynamicCordisErrorCodes.PluginNotFound, argError.Message, argError);
            }

            return new ToolArgsException(argError.Message, argError);
        }

        var message = error.Message;
        if (message.Contains("package", StringComparison.OrdinalIgnoreCase)
            && message.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            return new DynamicCordisException(DynamicCordisErrorCodes.PackageNotFound, message, error);
        }

        if (message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return new DynamicCordisException(DynamicCordisErrorCodes.PluginNotFound, message, error);
        }

        return new DynamicCordisException(fallbackCode, message, error);
    }

    private static string MapCordisReceiptReason(string? reason)
        => reason switch
        {
            "plugin-missing" => DynamicCordisErrorCodes.PluginNotFound,
            "package-missing" => DynamicCordisErrorCodes.PackageNotFound,
            "invalid-mode" => DynamicCordisErrorCodes.InvalidMode,
            "transition-in-flight" => DynamicCordisErrorCodes.TransitionInFlight,
            _ => DynamicCordisErrorCodes.OperationFailed,
        };

    /// <summary>Resolve the live Agent behind a pipeline scope without throwing.</summary>
    private IAgent? TryResolveAgent(AgentPipelineScope? scope)
    {
        var session = scope?.Session;
        var agent = session is null ? null : _agents.Get(session.Id);
        if (agent is null || !ReferenceEquals(agent.Session, session))
        {
            return null;
        }

        if (scope?.Owner is { } owner && !ReferenceEquals(agent.Owner, owner))
        {
            return null;
        }

        return agent;
    }

    private static AgentPipelineScope? ScopeOf(AIFunctionArguments arguments)
        => arguments.Context is not null
            && arguments.Context.TryGetValue(ToolInvocationContextKeys.AgentPipelineScope, out var value)
            && value is AgentPipelineScope scope
            ? scope
            : null;

    private static void MoveInto(JsonObject target, JsonObject source)
    {
        foreach (var key in source.Select(pair => pair.Key).ToList())
        {
            var value = source[key];
            source.Remove(key);
            target[key] = value;
        }
    }

    private static string RenderJson(JsonNode? value)
        => value?.ToJsonString(Indented) ?? "null";

    private static string WireName<T>(T value)
        where T : struct, Enum
        => JsonSerializer.SerializeToNode(value)!.GetValue<string>();

    /// <summary>
    /// A model-facing Cordis tool: schema-validates arguments, runs the upstream
    /// <c>execute</c> port, and returns the <c>output.render</c> text block as the
    /// model-visible result.
    /// </summary>
    private sealed class CordisTool : AIFunction, Longe.Sandbox.IToolManagedSandboxEscalation
    {
        private readonly JsonElement _parameters;
        private readonly JsonNode _parametersNode;
        private readonly JsonElement? _output;
        private readonly Func<JsonObject, AIFunctionArguments, CancellationToken, ValueTask<JsonNode?>> _execute;
        private readonly Func<JsonObject, JsonNode?, string> _render;

        public CordisTool(
            string name,
            string description,
            Func<JsonObject, AIFunctionArguments, CancellationToken, ValueTask<JsonNode?>> execute,
            Func<JsonObject, JsonNode?, string> render)
        {
            Name = name;
            Description = description;
            if (!ToolSchemas.TryGetValue(name, out var schemas))
            {
                throw new InvalidOperationException($"no embedded tool schema for '{name}'");
            }
            _parameters = schemas.Parameters;
            _output = schemas.Output;
            _parametersNode = JsonNode.Parse(schemas.Parameters.GetRawText())
                ?? throw new InvalidOperationException($"tool '{name}' has an empty parameter schema");
            _execute = execute;
            _render = render;
        }

        public override string Name { get; }

        public override string Description { get; }

        public bool ManagesEscalation(string toolName) => toolName == "cordis_run";

        public override JsonElement JsonSchema => _parameters;

        public override JsonElement? ReturnJsonSchema => _output;

        protected override async ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            var args = ArgumentsObject(arguments);
            var violations = JsonSchemaSubset.ValidateValue(_parametersNode, args, "");
            if (violations.Count > 0)
            {
                throw new CordisToolArgsException(violations);
            }

            var value = await _execute(args, arguments, cancellationToken).ConfigureAwait(false);
            return ToolContentResult.Create(ToolContentBlock.FromText(_render(args, value)));
        }
    }

    /// <summary>
    /// Upstream <c>ToolArgsError</c>: <c>ArgumentException.ParamName</c> classifies the
    /// failure as INVALID_ARGS for the model-facing surface and
    /// <see cref="IRemoteMarkedFailure"/> carries the same durable code verbatim.
    /// </summary>
    private sealed class CordisToolArgsException : ArgumentException, IRemoteMarkedFailure, IToolStructuredFailure
    {
        public CordisToolArgsException(IReadOnlyList<string> violations)
            : base($"invalid arguments: {string.Join("; ", violations)}", "arguments")
        {
            Violations = violations;
        }

        public IReadOnlyList<string> Violations { get; }

        public string ErrorName => ToolArgsException.ErrorNameValue;

        public string ErrorCode => ToolFailureCodes.InvalidArguments;

        public string RemoteCode => ToolFailureCodes.InvalidArguments;

        public JsonObject? RemoteDetails => null;
    }

    private static readonly IReadOnlyDictionary<string, (JsonElement Parameters, JsonElement? Output)> ToolSchemas =
        LoadToolSchemas();

    private static IReadOnlyDictionary<string, (JsonElement Parameters, JsonElement? Output)> LoadToolSchemas()
    {
        using var stream = typeof(CordisExtensionsPlugin).Assembly
            .GetManifestResourceStream("Longe.Extensions.Resources.cordis-tool-schemas.json")
            ?? throw new InvalidOperationException(
                "Embedded resource 'Longe.Extensions.Resources.cordis-tool-schemas.json' is missing from Longe.Extensions.");
        var root = JsonNode.Parse(stream)!.AsObject();
        var map = new Dictionary<string, (JsonElement, JsonElement?)>(StringComparer.Ordinal);
        foreach (var pair in root)
        {
            var entry = pair.Value!.AsObject();
            var parameters = entry["parameters"]!.Deserialize<JsonElement>();
            var output = entry.TryGetPropertyValue("output", out var node) && node is not null
                ? node.Deserialize<JsonElement>()
                : (JsonElement?)null;
            map[pair.Key] = (parameters, output);
        }

        return map;
    }

    private static JsonObject ArgumentsObject(AIFunctionArguments arguments)
    {
        var record = new JsonObject();
        foreach (var pair in arguments)
        {
            record[pair.Key] = pair.Value switch
            {
                null => null,
                JsonElement element => element.ValueKind == JsonValueKind.Undefined
                    ? null
                    : JsonNode.Parse(element.GetRawText()),
                JsonNode node => node.DeepClone(),
                _ => JsonSerializer.SerializeToNode(pair.Value),
            };
        }

        return record;
    }
}
