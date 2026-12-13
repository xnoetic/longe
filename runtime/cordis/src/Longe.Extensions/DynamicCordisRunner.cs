using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis;
using Cordis.Scripting;
using Longe.Core;

namespace Longe.Extensions;

/// <summary>
/// Dynamic Cordis Plugin service: immutable package definitions, one active run
/// per Plugin, human-approved Client activation, and Host/Client invocation.
/// Port of upstream <c>cordis-host-runner/src/index.ts</c> + <c>lifecycle.ts</c>;
/// the JS sandbox realm (<c>sandbox.ts</c>/<c>guard.ts</c>) has no C# analog —
/// dynamic Host halves are compiled assemblies mounted on the real
/// <see cref="Context"/>, so <c>harness.handle</c> becomes
/// <see cref="DynamicCordisHostExtensions.CordisHandle"/> and
/// <c>defineTool</c>/<c>registerTool</c> collapse into the ordinary
/// <see cref="Cordis.Context"/> service lookups (<c>IToolRegistry</c>).
/// </summary>
public sealed class DynamicCordisRunnerService : IDynamicCordisRunner, IAsyncDisposable
{
    private readonly Context _ctx;
    private readonly DynamicCordisRegistry _registry = new();
    private readonly CordisInspectRegistry _inspect;
    private readonly DynamicPackageRegistry _packages;
    private readonly object _startingGate = new();
    private readonly Dictionary<string, Task<DynamicCordisHostHalfResult>> _starting = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PendingMount> _pendingMounts = new(StringComparer.Ordinal);
    private readonly object _groupGate = new();
    private PluginHandle? _group;
    private CordisDynamicGroupPlugin? _groupPlugin;

    /// <summary>Create the service under the Host composition.</summary>
    /// <param name="context">Owning plugin context; all emits and service lookups flow through it.</param>
    /// <param name="clientInspectTimeout">Client inspect 应答时限快照读取（K56：
    /// <c>clientInspectTimeoutMs</c>）；null 用上游默认 10s。</param>
    public DynamicCordisRunnerService(Context context, Func<TimeSpan>? clientInspectTimeout = null)
    {
        _ctx = context;
        _inspect = new CordisInspectRegistry(
            context, clientInspectTimeout ?? (() => TimeSpan.FromMilliseconds(
                CordisExtensionsConfig.DefaultClientInspectTimeoutMs)));
        _packages = new DynamicPackageRegistry(
            MountAsync,
            subscribeStatus: listener => context.On(FiberLifecycleEvents.Status, listener),
            lifecycleAlarm: (failure, source, correlation) =>
                context.Events.EmitContained(LifecycleEvents.Error, failure, source, correlation));
    }

    /// <summary>The Host/Client inspect provider registry and cross-page query router.</summary>
    public CordisInspectRegistry Inspect => _inspect;

    /// <summary>The compiled-package registry that owns Host-half assemblies and mounts.</summary>
    public DynamicPackageRegistry Packages => _packages;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // K56：runner 退役时 pending Client 查询以 cancelled 结束，不再悬挂。
        _inspect.Dispose();
        await _packages.DisposeAsync().ConfigureAwait(false);
        if (_group is not null)
        {
            await _group.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Define a new Plugin's first Package or append a Package to an existing Plugin.
    /// </summary>
    /// <param name="request">Session ownership, Plugin selection, metadata, and source code.</param>
    /// <returns>Host-minted Plugin and Package identities with declared-half metadata.</returns>
    public async ValueTask<DynamicCordisDefineReceipt> DefineAsync(DynamicCordisDefineRequest request)
    {
        var name = request.Name.Trim();
        var purpose = request.Purpose.Trim();
        if (name.Length == 0)
        {
            throw new ArgumentException("cordis_define needs a non-empty `name`");
        }

        if (purpose.Length == 0)
        {
            throw new ArgumentException("cordis_define needs a non-empty `purpose`");
        }

        if (request.Code.Host is null && request.Code.Client is null)
        {
            throw new ArgumentException("cordis_define needs `code.host`, `code.client`, or both");
        }

        // precheckCode(code.host): the compile inside DPR.Define is the C# precheck;
        // the Client half has no C#-side JS parser, so client precheck is omitted.
        var packageId = _registry.MintPackageId();
        var compiled = request.Code.Host is not null;
        if (compiled)
        {
            _packages.Define(packageId, request.Code.Host!, request.SessionId.Value, request.SessionId.Value);
        }

        DynamicCordisPlugin plugin;
        try
        {
            if (request.Plugin.Kind == "new")
            {
                var prefix = request.Plugin.IdPrefix?.Trim() ?? "";
                if (!System.Text.RegularExpressions.Regex.IsMatch(prefix, "^[a-z]{3,6}$"))
                {
                    throw new ArgumentException("cordis_define `plugin.idPrefix` must contain 3–6 lowercase English letters");
                }

                var pluginId = _registry.MintPluginId(prefix);
                plugin = new DynamicCordisPlugin
                {
                    PluginId = pluginId,
                    SessionId = request.SessionId,
                };
                _registry.Add(plugin);
            }
            else
            {
                var target = request.Plugin.PluginId;
                var found = target is null ? null : _registry.Get(target);
                if (found is null || found.SessionId != request.SessionId)
                {
                    throw new ArgumentException(MissingPluginMessage(target ?? "undefined"));
                }

                plugin = found;
            }
        }
        catch
        {
            if (compiled)
            {
                try
                {
                    await _packages.UndefineAsync(packageId, request.SessionId.Value).ConfigureAwait(false);
                }
                catch
                {
                    // 回滚失败只能附加在原始领域错误上：plugin 解析错误优先。
                }
            }

            throw;
        }

        var definition = new DynamicCordisDefinition
        {
            PackageId = packageId,
            Name = name,
            Purpose = purpose,
            HostCode = request.Code.Host,
            ClientCode = request.Code.Client,
        };
        lock (plugin.Packages)
        {
            plugin.Packages[packageId] = definition;
        }
        return new DynamicCordisDefineReceipt(
            plugin.PluginId,
            packageId,
            name,
            purpose,
            definition.HostCode is not null,
            definition.ClientCode is not null);
    }

    /// <summary>
    /// Remove a Plugin, its active run, and all immutable Packages.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity to remove.</param>
    /// <returns>Whether removal succeeded and whether it stopped an active run.</returns>
    public async ValueTask<DynamicCordisUndefineReceipt> UndefineAsync(IAgent agent, string pluginId)
    {
        var plugin = Owned(agent, pluginId);
        if (plugin is null)
        {
            return new DynamicCordisUndefineReceipt
            {
                Ok = false,
                Reason = "plugin-missing",
                Message = MissingPluginMessage(pluginId),
            };
        }

        var wasRunning = plugin.Run is not null;
        CancelPending(pluginId, $"dynamic plugin \"{pluginId}\" was removed before approval");
        if (plugin.Run is not null)
        {
            await RetractAsync(plugin).ConfigureAwait(false);
        }

        KeyValuePair<string, DynamicCordisDefinition>[] defined;
        lock (plugin.Packages)
        {
            defined = plugin.Packages.ToArray();
        }

        foreach (var (packageId, definition) in defined)
        {
            if (definition.HostCode is not null)
            {
                await _packages.UndefineAsync(packageId, agent.Id.Value).ConfigureAwait(false);
            }
        }

        _registry.Delete(pluginId);
        return new DynamicCordisUndefineReceipt { Ok = true, WasRunning = wasRunning };
    }

    /// <summary>
    /// Remove a Plugin from the user panel and queue the resulting state change for the model's next step.
    /// </summary>
    /// <param name="agent">Agent whose Session owns the Plugin and receives the context.</param>
    /// <param name="pluginId">Stable Plugin identity to remove.</param>
    /// <returns>Whether removal succeeded and whether it stopped an active run.</returns>
    public async ValueTask<DynamicCordisUndefineReceipt> UndefineFromPanelAsync(IAgent agent, string pluginId)
    {
        var result = await UndefineAsync(agent, pluginId).ConfigureAwait(false);
        if (result.Ok)
        {
            InjectUserContext(
                agent,
                $"The user removed Cordis Plugin {pluginId} and all of its Packages. The Plugin no longer exists.");
        }

        return result;
    }

    /// <summary>
    /// Start or update one Package for a model tool call. An unauthorized Client
    /// Package waits for approval; Plugin-wide authorization covers later versions.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity to activate.</param>
    /// <param name="packageId">Immutable Package version to activate.</param>
    /// <param name="mode">Whether to run the current version or switch versions.</param>
    /// <param name="cancellationToken">Tool-call cancellation signal while the activation request is being created.</param>
    /// <returns>The successful activation identity or an actionable refusal.</returns>
    public async ValueTask<DynamicCordisRunResponse> RunAsync(
        IAgent agent,
        string pluginId,
        string packageId,
        CordisDynamicRunMode mode,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolvePlan(agent, pluginId, packageId, mode, allowActiveAttach: false, out var plan, out var error))
        {
            return error!;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = "cancelled",
                Message = $"the run request for dynamic plugin \"{pluginId}\" was cancelled before activation",
            };
        }

        if (_registry.PendingRequestFor(pluginId) is not null)
        {
            return new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = "transition-in-flight",
                Message = $"dynamic plugin \"{pluginId}\" already has a pending run request",
            };
        }

        var plugin = plan!.Plugin;
        var definition = plan.Definition;
        var attempt = CreateAttempt(plan);
        plugin.NextPackageId = packageId;
        if (definition.ClientCode is null)
        {
            // LatestRun 由 ActivateAsync 在确认本 attempt 真正执行后才发布——
            // 被 _starting 去重的 attempt 不得占据 LatestRun。
            var started = await ActivateAsync(plan, null, false, attempt, publishLatest: true).ConfigureAwait(false);
            if (started.Ok)
            {
                return RunResponse(plugin, started);
            }

            FailAttempt(
                plugin,
                attempt,
                CordisRunPhase.HostLoad,
                new CordisErrorDetails(started.Message ?? "", started.Stack));
            return new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = "host-half-failed",
                Message = started.Message,
                Stack = started.Stack,
            };
        }

        // client 路径必须立即发布：armed request 以 attempt.PluginRunId 绑定 LatestRun，
        // RunHostHalfAsync 用其核对「最新 run」身份。
        plugin.LatestRun = attempt;
        var requestId = _registry.MintApprovalRequestId();
        var requiresApproval = !plugin.ClientVersionUpdatesApproved
            && !plugin.ApprovedClientPackages.Contains(packageId);
        attempt.ApprovalRequestId = requestId;
        attempt.RequiresApproval = requiresApproval;
        attempt.Status = requiresApproval ? CordisRunStatus.AwaitingApproval : CordisRunStatus.StartingHost;
        _registry.ArmRequest(requestId, new DynamicCordisPendingRequest
        {
            AgentId = agent.Id,
            PluginId = pluginId,
            PackageId = packageId,
            PluginRunId = attempt.PluginRunId,
            Mode = mode,
            RequiresApproval = requiresApproval,
        });
        _ctx.Events.EmitContained("cordis/request-run", new JsonObject
        {
            ["requestId"] = requestId,
            ["agentId"] = agent.Id.Value,
            ["pluginId"] = pluginId,
            ["packageId"] = packageId,
            ["mode"] = ModeText(mode),
            ["name"] = definition.Name,
            ["purpose"] = definition.Purpose,
            ["requiresApproval"] = requiresApproval,
        });
        return new DynamicCordisRunResponse
        {
            Ok = true,
            Status = requiresApproval ? CordisRunResponseStatus.AwaitingApproval : CordisRunResponseStatus.Starting,
            PluginId = pluginId,
            PackageId = packageId,
            PluginRunId = attempt.PluginRunId,
            Mode = mode,
            WaitingFor = Array.Empty<string>(),
            CurrentPackageId = plugin.CurrentPackageId,
            NextPackageId = packageId,
        };
    }

    /// <summary>
    /// Start Host code for an approved request or a direct panel gesture.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity to activate.</param>
    /// <param name="packageId">Immutable Package version to activate.</param>
    /// <param name="mode">Whether to run the current version or switch versions.</param>
    /// <param name="requestId">Model-driven request identity, or <see langword="null"/> for a direct user gesture.</param>
    /// <param name="approveFutureVersions">Whether this approval covers later Packages of the same Plugin.</param>
    /// <returns>The exact Host activation or a failure message.</returns>
    public async ValueTask<DynamicCordisHostHalfResult> RunHostHalfAsync(
        IAgent agent,
        string pluginId,
        string packageId,
        CordisDynamicRunMode mode,
        string? requestId,
        bool approveFutureVersions)
    {
        if (!TryResolvePlan(agent, pluginId, packageId, mode, requestId is null, out var plan, out var error))
        {
            return new DynamicCordisHostHalfResult { Ok = false, Message = error!.Message };
        }

        var plugin = plan!.Plugin;
        DynamicCordisRunAttempt attempt;
        var publishFreshAttempt = false;
        if (requestId is not null)
        {
            var pending = _registry.PeekRequest(requestId);
            if (pending is null || pending.PluginId != pluginId || pending.PackageId != packageId || pending.Mode != mode)
            {
                return new DynamicCordisHostHalfResult
                {
                    Ok = false,
                    Message = $"run request \"{requestId}\" does not authorize {pluginId}/{packageId}",
                };
            }

            var latest = plugin.LatestRun;
            var expectedStatus = pending.RequiresApproval ? CordisRunStatus.AwaitingApproval : CordisRunStatus.StartingHost;
            if (latest is null || latest.PluginRunId != pending.PluginRunId
                || (latest.Status != expectedStatus && (!pending.RequiresApproval && latest.Status != CordisRunStatus.ClientPending)))
            {
                return new DynamicCordisHostHalfResult
                {
                    Ok = false,
                    Message = $"run request \"{requestId}\" no longer identifies the latest run of {pluginId}",
                };
            }

            attempt = latest;
            if (pending.RequiresApproval)
            {
                plugin.ApprovedClientPackages.Add(packageId);
                if (approveFutureVersions)
                {
                    plugin.ClientVersionUpdatesApproved = true;
                }
            }
        }
        else
        {
            var pendingId = _registry.PendingRequestFor(pluginId);
            if (pendingId is not null)
            {
                return new DynamicCordisHostHalfResult
                {
                    Ok = false,
                    Message = $"dynamic plugin \"{pluginId}\" has pending run request {pendingId}",
                };
            }

            var attached = plugin.Run is { } active
                && active.PackageId == packageId
                && plugin.LatestRun is { } latestRun
                && latestRun.PluginRunId == active.PluginRunId
                    ? latestRun
                    : null;
            attempt = attached ?? CreateAttempt(plan);
            // 全新 attempt 交由 ActivateAsync 确认执行后发布；被去重的 attempt 不碰 LatestRun。
            publishFreshAttempt = attached is null;
            if (attached is null)
            {
                plugin.NextPackageId = packageId;
            }

            if (plan.Definition.ClientCode is not null)
            {
                plugin.ApprovedClientPackages.Add(packageId);
            }
        }

        var attaching = attempt.PluginRunId == plugin.Run?.PluginRunId;
        if (!attaching)
        {
            attempt.Status = CordisRunStatus.StartingHost;
            if (attempt.Host.Status != CordisHalfStatus.Absent)
            {
                attempt.Host = new CordisHalfState { Status = CordisHalfStatus.Pending, WaitingFor = [] };
            }
        }

        var started = await ActivateAsync(plan, requestId, attaching, attempt, publishFreshAttempt).ConfigureAwait(false);
        if (!started.Ok
            && attempt.Status is not (CordisRunStatus.Cancelled or CordisRunStatus.Rejected
                or CordisRunStatus.Stopped or CordisRunStatus.Failed))
        {
            FailAttempt(
                plugin,
                attempt,
                CordisRunPhase.HostLoad,
                new CordisErrorDetails(started.Message ?? "", started.Stack));
        }

        return started;
    }

    /// <summary>
    /// Fetch Client code for the exact active run.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity to read.</param>
    /// <param name="pluginRunId">Exact active run authorized to receive source.</param>
    /// <returns>Client source and its Plugin, Package, and run identities.</returns>
    public DynamicCordisClientSource GetClientCode(IAgent agent, string pluginId, string pluginRunId)
    {
        var plugin = Owned(agent, pluginId);
        if (plugin is null)
        {
            throw new InvalidOperationException(MissingPluginMessage(pluginId));
        }

        var run = plugin.Run;
        if (run is null || run.PluginRunId != pluginRunId)
        {
            throw new InvalidOperationException(
                $"dynamic plugin \"{pluginId}\" is not running activation \"{pluginRunId}\"");
        }

        DynamicCordisDefinition? definition;
        lock (plugin.Packages)
        {
            plugin.Packages.TryGetValue(run.PackageId, out definition);
        }

        if (definition?.ClientCode is null)
        {
            throw new InvalidOperationException($"package \"{run.PackageId}\" has no Client half");
        }

        return new DynamicCordisClientSource(definition.ClientCode, definition.Name, pluginId, run.PackageId, pluginRunId);
    }

    /// <summary>
    /// Resolve one model-driven Client activation request.
    /// </summary>
    /// <param name="requestId">Request identity to settle once.</param>
    /// <param name="resolution">Browser refusal or exact Client activation result.</param>
    /// <returns>Whether the still-pending request accepted this resolution.</returns>
    public async ValueTask<DynamicCordisResolveAck> ResolveRequestRunAsync(
        string requestId,
        DynamicCordisRunResolution resolution)
    {
        var pending = _registry.PeekRequest(requestId);
        if (pending is null)
        {
            return new DynamicCordisResolveAck(false);
        }

        var plugin = _registry.Get(pending.PluginId);
        if (resolution.Ok && plugin?.Run?.PluginRunId != resolution.PluginRunId)
        {
            return new DynamicCordisResolveAck(false);
        }

        if (!resolution.Ok && resolution.PluginRunId is not null
            && plugin?.Run?.PluginRunId != resolution.PluginRunId)
        {
            return new DynamicCordisResolveAck(false);
        }

        // claim 才结算：并发 resolve/取消已取走该 request 时不再 settle，败者必须拿到 false。
        if (_registry.ClaimRequest(requestId) is null)
        {
            return new DynamicCordisResolveAck(false);
        }

        var settled = await SettleActivationAsync(plugin, resolution, requestId).ConfigureAwait(false);
        AnnounceResolved(requestId, resolution, pending.RequiresApproval ? null : RequestRunOutcome.Completed);
        SteerRunOutcome(pending, settled);
        return new DynamicCordisResolveAck(true);
    }

    /// <summary>
    /// Settle a direct panel run after this page loaded or failed its Client half.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity being settled.</param>
    /// <param name="resolution">Exact Client activation result from the acting page.</param>
    /// <returns>The committed activation or its failure.</returns>
    public async ValueTask<DynamicCordisRunResponse> SettleUserRunAsync(
        IAgent agent,
        string pluginId,
        DynamicCordisRunResolution resolution)
    {
        var plugin = Owned(agent, pluginId);
        if (plugin is null)
        {
            return new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = "plugin-missing",
                Message = MissingPluginMessage(pluginId),
            };
        }

        var settled = await SettleActivationAsync(plugin, resolution).ConfigureAwait(false);
        InjectUserRunOutcome(agent, pluginId, settled);
        return settled;
    }

    /// <summary>
    /// Stop the active run while retaining every Package version.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity to stop.</param>
    /// <returns>Success or the reason no run was stopped.</returns>
    public async ValueTask<DynamicCordisStopResponse> StopAsync(IAgent agent, string pluginId)
    {
        var plugin = Owned(agent, pluginId);
        if (plugin is null)
        {
            return new DynamicCordisStopResponse
            {
                Ok = false,
                Reason = "plugin-missing",
                Message = MissingPluginMessage(pluginId),
            };
        }

        var pending = _registry.PendingRequestFor(pluginId);
        if (plugin.Run is null && pending is null)
        {
            return new DynamicCordisStopResponse
            {
                Ok = false,
                Reason = "not-running",
                Message = $"dynamic plugin \"{pluginId}\" is not running",
            };
        }

        if (pending is not null)
        {
            CancelPending(pluginId, $"dynamic plugin \"{pluginId}\" was stopped before approval");
        }

        if (plugin.Run is not null)
        {
            await RetractAsync(plugin).ConfigureAwait(false);
        }

        if (plugin.LatestRun is { } latest)
        {
            latest.Status = CordisRunStatus.Stopped;
            if (latest.Host.Status != CordisHalfStatus.Absent)
            {
                latest.Host = new CordisHalfState { Status = CordisHalfStatus.Stopped, WaitingFor = [] };
            }

            if (latest.Client.Status != CordisHalfStatus.Absent)
            {
                latest.Client = new CordisHalfState { Status = CordisHalfStatus.Stopped, WaitingFor = [] };
            }
        }

        return new DynamicCordisStopResponse { Ok = true };
    }

    /// <summary>
    /// Stop a Plugin from the user panel and queue the resulting state change for the model's next step.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin and receives the context.</param>
    /// <param name="pluginId">Stable Plugin identity to stop.</param>
    /// <returns>Success or the reason no run was stopped.</returns>
    public async ValueTask<DynamicCordisStopResponse> StopFromPanelAsync(IAgent agent, string pluginId)
    {
        var result = await StopAsync(agent, pluginId).ConfigureAwait(false);
        if (!result.Ok)
        {
            return result;
        }

        var plugin = Owned(agent, pluginId);
        InjectUserContext(
            agent,
            $"The user stopped Cordis Plugin {pluginId}. Its Packages remain defined; currentPackageId is "
                + $"{plugin?.CurrentPackageId ?? "none"}.");
        return result;
    }

    /// <summary>
    /// Replace the Host mirror of the Client inspect provider directory.
    /// </summary>
    /// <param name="providers">Complete Client provider manifest.</param>
    public void SyncInspectManifest(IReadOnlyList<CordisInspectProviderManifest> providers)
        => _inspect.SyncClientManifest(providers);

    /// <summary>
    /// Claim one pending Client inspect query with its live result.
    /// </summary>
    /// <param name="agent">Session that owns the query.</param>
    /// <param name="requestId">Exact pending query identity.</param>
    /// <param name="resolution">Provider result or structured refusal.</param>
    /// <returns>Whether this answer won the query.</returns>
    public CordisInspectResolveAck ResolveInspectQuery(
        IAgent agent,
        string requestId,
        CordisInspectQueryResolution resolution)
        => _inspect.ResolveClientQuery(agent, requestId, resolution);

    /// <summary>
    /// Frame-wide inventory, grouped as one row per stable Plugin.
    /// </summary>
    /// <returns>Source-free metadata for every process-local Plugin.</returns>
    public IReadOnlyList<DynamicCordisInventoryRow> Inventory()
        => _registry.All().Select(plugin =>
        {
            var run = plugin.Run;
            DynamicCordisPackageSummary[] packages;
            lock (plugin.Packages)
            {
                packages = plugin.Packages.Values.Select(PackageSummary).ToArray();
            }

            return new DynamicCordisInventoryRow
            {
                PluginId = plugin.PluginId,
                AgentId = plugin.SessionId.Value,
                Packages = packages,
                CurrentPackageId = plugin.CurrentPackageId,
                NextPackageId = plugin.NextPackageId,
                ActiveRun = run is null
                    ? null
                    : new DynamicCordisActiveRun(run.PluginRunId, run.PackageId),
                LatestRun = plugin.LatestRun is null ? null : CloneAttempt(plugin.LatestRun),
            };
        }).ToArray();

    /// <summary>
    /// Read one Session's Host-rich state for inspection and result rendering.
    /// </summary>
    /// <param name="agent">Agent whose Session selects visible Plugins.</param>
    /// <returns>Plugin versions, active runs, Host fibers, and render failures.</returns>
    public IReadOnlyList<DynamicCordisSnapshotRow> Snapshot(IAgent agent)
        => _registry.OfSession(agent.Id).Select(plugin =>
        {
            // Run/Packages 先快照再读：retract/undefine 可在另一线程并行推进。
            var run = plugin.Run;
            DynamicCordisPackageSummary[] packages;
            lock (plugin.Packages)
            {
                packages = plugin.Packages.Values.Select(PackageSummary).ToArray();
            }

            return new DynamicCordisSnapshotRow
            {
                PluginId = plugin.PluginId,
                CurrentPackageId = plugin.CurrentPackageId,
                NextPackageId = plugin.NextPackageId,
                Packages = packages,
                ActiveRun = run is null
                    ? null
                    : new DynamicCordisSnapshotRun
                    {
                        PluginRunId = run.PluginRunId,
                        PackageId = run.PackageId,
                        Fiber = run.Fiber,
                        Handlers = run.Handlers.Keys.ToArray(),
                        RenderFailure = run.RenderFailure,
                    },
                LatestRun = plugin.LatestRun is null ? null : CloneAttempt(plugin.LatestRun),
            };
        }).ToArray();

    /// <summary>
    /// Read source-free context for an explicit <c>@pluginId</c> user gesture.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity referenced by the user.</param>
    /// <returns>The preferred modification base, or <see langword="null"/> when unavailable.</returns>
    public DynamicCordisReference? Reference(IAgent agent, string pluginId)
    {
        var plugin = Owned(agent, pluginId);
        if (plugin is null)
        {
            return null;
        }

        string? packageId;
        DynamicCordisDefinition? definition;
        lock (plugin.Packages)
        {
            packageId = plugin.NextPackageId
                ?? plugin.CurrentPackageId
                ?? (plugin.Packages.Count == 0 ? null : plugin.Packages.Keys.Last());
            if (packageId is null || !plugin.Packages.TryGetValue(packageId, out definition))
            {
                return null;
            }
        }

        return Reference(plugin, pluginId, packageId, definition);
    }

    /// <summary>
    /// List source-free Plugin summaries owned by one Session.
    /// </summary>
    /// <param name="agent">Agent whose Session selects visible Plugins.</param>
    /// <returns>One summary per Plugin in creation order.</returns>
    public IReadOnlyList<DynamicCordisPluginInspection> ListPlugins(IAgent agent)
        => _registry.OfSession(agent.Id).Select(plugin => InspectPlugin(agent, plugin.PluginId)).ToArray();

    /// <summary>
    /// Inspect one Plugin without returning Package source.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity.</param>
    /// <returns>Version pointers, latest run, and all Package summaries.</returns>
    public DynamicCordisPluginInspection InspectPlugin(IAgent agent, string pluginId)
    {
        var plugin = Owned(agent, pluginId);
        if (plugin is null)
        {
            throw new InvalidOperationException(MissingPluginMessage(pluginId));
        }

        var reference = Reference(agent, pluginId);
        if (reference is null)
        {
            throw new InvalidOperationException($"dynamic plugin \"{pluginId}\" has no package");
        }

        DynamicCordisPackageSummary[] packages;
        lock (plugin.Packages)
        {
            packages = plugin.Packages.Values.Select(PackageSummary).ToArray();
        }

        return new DynamicCordisPluginInspection
        {
            PluginId = reference.PluginId,
            PackageId = reference.PackageId,
            Name = reference.Name,
            Purpose = reference.Purpose,
            CurrentPackageId = reference.CurrentPackageId,
            NextPackageId = reference.NextPackageId,
            ActiveRun = reference.ActiveRun,
            LatestRun = reference.LatestRun,
            Packages = packages,
        };
    }

    /// <summary>
    /// Read one exact immutable Package and its Host and Client source.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity that owns the Package.</param>
    /// <param name="packageId">Exact immutable Package identity to inspect.</param>
    /// <returns>Package metadata, source, and the Plugin's lifecycle pointers.</returns>
    public DynamicCordisPackageInspection InspectPackage(IAgent agent, string pluginId, string packageId)
    {
        var plugin = Owned(agent, pluginId);
        if (plugin is null)
        {
            throw new InvalidOperationException(MissingPluginMessage(pluginId));
        }

        DynamicCordisDefinition? definition;
        lock (plugin.Packages)
        {
            if (!plugin.Packages.TryGetValue(packageId, out definition))
            {
                throw new InvalidOperationException(
                    $"dynamic package \"{packageId}\" does not exist on plugin \"{pluginId}\"");
            }
        }

        var run = plugin.Run;
        return new DynamicCordisPackageInspection
        {
            PluginId = pluginId,
            PackageId = packageId,
            Name = definition.Name,
            Purpose = definition.Purpose,
            Code = new DynamicCordisCode { Host = definition.HostCode, Client = definition.ClientCode },
            CurrentPackageId = plugin.CurrentPackageId,
            NextPackageId = plugin.NextPackageId,
            ActiveRun = run is null
                ? null
                : new DynamicCordisActiveRun(run.PluginRunId, run.PackageId),
            LatestRun = plugin.LatestRun is null ? null : CloneAttempt(plugin.LatestRun),
        };
    }

    /// <summary>
    /// Record a post-load render failure for the exact active run.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity that rendered.</param>
    /// <param name="pluginRunId">Exact active run that produced the failure.</param>
    /// <param name="failure">Slot, message, and entry-retirement result.</param>
    public ValueTask ReportRenderFailureAsync(
        IAgent agent,
        string pluginId,
        string pluginRunId,
        DynamicCordisRenderFailure failure)
    {
        var plugin = Owned(agent, pluginId);
        if (plugin?.Run is { } run && run.PluginRunId == pluginRunId)
        {
            DynamicCordisDefinition? definition;
            lock (plugin.Packages)
            {
                plugin.Packages.TryGetValue(run.PackageId, out definition);
            }

            var shouldSteer = run.RenderFailure is null;
            run.RenderFailure = failure;
            var attempt = plugin.LatestRun;
            if (attempt?.PluginRunId == pluginRunId)
            {
                attempt.Error = Diagnostic(
                    plugin,
                    attempt,
                    CordisRunPhase.ClientRender,
                    new CordisErrorDetails(failure.Message, failure.Stack));
                attempt.Client = new CordisHalfState
                {
                    Status = CordisHalfStatus.Failed,
                    WaitingFor = attempt.Client.WaitingFor,
                    Error = failure.Message,
                };
                attempt.Status = CordisRunStatus.Failed;
            }

            if (definition is not null && shouldSteer)
            {
                SteerRenderFailure(agent, plugin, definition, pluginRunId, failure);
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Report a Client guard rejection that happened after the Package completed activation.
    /// </summary>
    /// <param name="agent">Agent whose Session must own the Plugin.</param>
    /// <param name="pluginId">Stable Plugin identity whose Client code was rejected.</param>
    /// <param name="pluginRunId">Exact active run that produced the rejection.</param>
    /// <param name="failure">Original guard message and stack.</param>
    public ValueTask ReportClientGuardFailureAsync(
        IAgent agent,
        string pluginId,
        string pluginRunId,
        CordisErrorDetails failure)
    {
        var plugin = Owned(agent, pluginId);
        if (plugin?.Run is { } run && run.PluginRunId == pluginRunId)
        {
            SteerGuardFailure(plugin, run, "Client", failure);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Invoke an active Host method while rejecting stale Client runs.
    /// </summary>
    /// <param name="pluginId">Stable Plugin identity that owns the method.</param>
    /// <param name="pluginRunId">Exact active run authorizing the call.</param>
    /// <param name="method">Registered Host handler name.</param>
    /// <param name="args">JSON argument delivered to the handler.</param>
    /// <returns>The JSON result or a typed invocation failure.</returns>
    public async ValueTask<DynamicCordisInvokeResult> InvokeAsync(
        string pluginId,
        string pluginRunId,
        string method,
        JsonNode? args)
    {
        var plugin = _registry.Get(pluginId);
        var run = plugin?.Run;
        if (plugin is null || run is null || !ReferenceEquals(plugin.Run, run))
        {
            return new DynamicCordisInvokeResult
            {
                Ok = false,
                Code = "plugin-not-running",
                Message = $"dynamic plugin \"{pluginId}\" is not running",
            };
        }
        if (run.PluginRunId != pluginRunId)
        {
            return new DynamicCordisInvokeResult
            {
                Ok = false,
                Code = "stale-run",
                Message = $"activation \"{pluginRunId}\" is no longer active",
            };
        }

        if (!run.Handlers.TryGetValue(method, out var handler))
        {
            return new DynamicCordisInvokeResult
            {
                Ok = false,
                Code = "method-not-found",
                Message = $"dynamic plugin \"{pluginId}\" registered no Host method \"{method}\"",
            };
        }

        try
        {
            return new DynamicCordisInvokeResult { Ok = true, Value = await handler(args).ConfigureAwait(false) };
        }
        catch (Exception error)
        {
            var failure = CordisErrorDetails.Of(error);
            SteerHostHandlerFailure(plugin, run, method, failure);
            return new DynamicCordisInvokeResult
            {
                Ok = false,
                Code = "handler-error",
                Message = failure.Message,
                Stack = failure.Stack,
            };
        }
    }

    private bool TryResolvePlan(
        IAgent agent,
        string pluginId,
        string packageId,
        CordisDynamicRunMode mode,
        bool allowActiveAttach,
        out ActivationPlan? plan,
        out DynamicCordisRunResponse? error)
    {
        plan = null;
        error = null;
        var plugin = Owned(agent, pluginId);
        if (plugin is null)
        {
            error = new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = "plugin-missing",
                Message = MissingPluginMessage(pluginId),
            };
            return false;
        }

        DynamicCordisDefinition? definition;
        lock (plugin.Packages)
        {
            if (!plugin.Packages.TryGetValue(packageId, out definition))
            {
                error = new DynamicCordisRunResponse
                {
                    Ok = false,
                    Reason = "package-missing",
                    Message = $"plugin \"{pluginId}\" has no package \"{packageId}\"",
                };
                return false;
            }
        }

        var current = plugin.CurrentPackageId;
        if (mode == CordisDynamicRunMode.Update && (current is null || current == packageId))
        {
            error = new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = "invalid-mode",
                Message = current is null
                    ? $"plugin \"{pluginId}\" has no successful version yet; start \"{packageId}\" with mode \"run\""
                    : $"package \"{packageId}\" is already current; use mode \"run\"",
            };
            return false;
        }

        if (mode == CordisDynamicRunMode.Run && current is not null && current != packageId)
        {
            error = new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = "invalid-mode",
                Message = $"package \"{packageId}\" differs from current \"{current}\"; use mode \"update\"",
            };
            return false;
        }

        if (!allowActiveAttach && StartingContains(pluginId))
        {
            error = new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = "transition-in-flight",
                Message = $"plugin \"{pluginId}\" is already starting",
            };
            return false;
        }

        plan = new ActivationPlan(plugin, definition, mode);
        return true;
    }

    private bool StartingContains(string pluginId)
    {
        lock (_startingGate)
        {
            return _starting.ContainsKey(pluginId);
        }
    }

    private Task<DynamicCordisHostHalfResult> ActivateAsync(
        ActivationPlan plan,
        string? requestId,
        bool allowActiveAttach,
        DynamicCordisRunAttempt attempt,
        bool publishLatest = false)
    {
        lock (_startingGate)
        {
            if (_starting.TryGetValue(plan.Plugin.PluginId, out var inFlight))
            {
                return inFlight;
            }

            // 只有真正进入挂载的 attempt 才发布为 LatestRun：被去重的并发 attempt
            // 永不执行，若占据 LatestRun 会停在 StartingHost 腐化状态观察层，并让
            // StartFreshAsync 的挂载失效栅栏误杀在途挂载。
            if (publishLatest)
            {
                plan.Plugin.LatestRun = attempt;
            }

            var starting = StartFreshAsync(plan, requestId, allowActiveAttach, attempt).AsTask();
            _starting[plan.Plugin.PluginId] = starting;
            _ = starting.ContinueWith(
                static (task, state) =>
                {
                    var (self, pluginId) = ((DynamicCordisRunnerService, string))state!;
                    lock (self._startingGate)
                    {
                        if (self._starting.TryGetValue(pluginId, out var current) && ReferenceEquals(current, task))
                        {
                            self._starting.Remove(pluginId);
                        }
                    }
                },
                (this, plan.Plugin.PluginId),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return starting;
        }
    }

    private async ValueTask<DynamicCordisHostHalfResult> StartFreshAsync(
        ActivationPlan plan,
        string? requestId,
        bool allowActiveAttach,
        DynamicCordisRunAttempt attempt)
    {
        var plugin = plan.Plugin;
        var definition = plan.Definition;
        var mode = plan.Mode;
        if (allowActiveAttach
            && plugin.Run is { } activeRun
            && activeRun.PackageId == definition.PackageId
            && activeRun.PluginRunId == attempt.PluginRunId)
        {
            return new DynamicCordisHostHalfResult
            {
                Ok = true,
                PluginId = plugin.PluginId,
                PackageId = definition.PackageId,
                PluginRunId = activeRun.PluginRunId,
                WaitingFor = MissingFor(activeRun),
                StartedHere = false,
            };
        }

        if (plugin.Run is not null)
        {
            await RetractAsync(plugin).ConfigureAwait(false);
        }

        if (mode == CordisDynamicRunMode.Update || plugin.CurrentPackageId is null)
        {
            plugin.NextPackageId = definition.PackageId;
        }

        var run = new DynamicCordisRun
        {
            PluginRunId = attempt.PluginRunId,
            PackageId = definition.PackageId,
            StartedForRequest = requestId,
        };
        if (definition.HostCode is not null)
        {
            var failure = await StartHostAsync(plugin, definition.HostCode, run).ConfigureAwait(false);
            if (failure is not null)
            {
                return new DynamicCordisHostHalfResult { Ok = false, Message = failure.Message, Stack = failure.Stack };
            }
        }

        // 挂载挂起期间 stop/reject/undefine 可能已推进 attempt 终态或替换 LatestRun：
        // 此时必须回收刚挂载的 fiber，不得提交 plugin.Run、也不得覆盖终态 attempt.Status。
        if (!ReferenceEquals(plugin.LatestRun, attempt)
            || attempt.Status is CordisRunStatus.Cancelled or CordisRunStatus.Rejected
                or CordisRunStatus.Stopped or CordisRunStatus.Failed)
        {
            foreach (var dispose in run.HandlerDisposers)
            {
                dispose.Dispose();
            }

            run.HandlerDisposers.Clear();
            if (run.Fiber is not null)
            {
                await _packages.StopAsync(run.PackageId).ConfigureAwait(false);
            }

            return new DynamicCordisHostHalfResult
            {
                Ok = false,
                PluginId = plugin.PluginId,
                PackageId = definition.PackageId,
                PluginRunId = attempt.PluginRunId,
                WaitingFor = [],
                StartedHere = true,
                Message = $"activation was invalidated while mounting (status={attempt.Status})",
            };
        }

        plugin.Run = run;
        _ctx.Events.EmitContained("cordis/dynamic-package", new JsonObject
        {
            ["pluginId"] = plugin.PluginId,
            ["packageId"] = definition.PackageId,
            ["pluginRunId"] = run.PluginRunId,
            ["name"] = definition.Name,
        });
        var waitingFor = MissingFor(run);
        attempt.Host = new CordisHalfState
        {
            Status = run.Fiber is null
                ? CordisHalfStatus.Absent
                : waitingFor.Count == 0 ? CordisHalfStatus.Running : CordisHalfStatus.Waiting,
            WaitingFor = [.. waitingFor],
        };
        if (definition.ClientCode is null)
        {
            CommitActivation(plugin, run);
        }
        else
        {
            attempt.Status = CordisRunStatus.ClientPending;
            attempt.Client = new CordisHalfState { Status = CordisHalfStatus.Pending, WaitingFor = [] };
        }

        return new DynamicCordisHostHalfResult
        {
            Ok = true,
            PluginId = plugin.PluginId,
            PackageId = definition.PackageId,
            PluginRunId = run.PluginRunId,
            WaitingFor = waitingFor,
            StartedHere = true,
        };
    }

    private async ValueTask<CordisErrorDetails?> StartHostAsync(
        DynamicCordisPlugin plugin,
        string hostCode,
        DynamicCordisRun run)
    {
        _pendingMounts[run.PackageId] = new PendingMount(run);
        try
        {
            await _packages.RunVersionAsync(run.PackageId, 1).ConfigureAwait(false);
            run.Fiber = _pendingMounts.TryGetValue(run.PackageId, out var mounted) ? mounted.Handle : null;
            return null;
        }
        catch (Exception error)
        {
            foreach (var dispose in run.HandlerDisposers.ToArray())
            {
                dispose.Dispose();
            }

            run.HandlerDisposers.Clear();
            run.Handlers.Clear();
            return CordisErrorDetails.Of(error);
        }
        finally
        {
            _pendingMounts.TryRemove(run.PackageId, out _);
        }
    }

    private async ValueTask<PluginHandle> MountAsync(string packageId, CompiledScript compiled)
    {
        var groupContext = await RequireGroupContextAsync().ConfigureAwait(false);
        var inner = compiled.CreatePlugin();
        var plugin = _pendingMounts.TryGetValue(packageId, out var mount)
            ? new DynamicCordisRunPlugin(inner, mount.Run)
            : inner;
        var handle = groupContext.Plugin(plugin, PluginMountPolicy.Optional);
        try
        {
            await handle.AwaitSettledAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await handle.DisposeAsync().ConfigureAwait(false);
            // The commonest startup collision is running a NEW version of a package
            // while the old run still holds the name — teach the replace recipe.
            if (error.Message.Contains("already registered", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{error.Message} — to REPLACE something an earlier dynamic package registered, first cordis_stop that package's id "
                    + "(find it with cordis_runtime_inspect what:\"temporary\"), then run the new version.",
                    error);
            }

            throw;
        }

        if (mount is not null)
        {
            mount.Handle = handle;
        }

        return handle;
    }

    private async ValueTask<DynamicCordisRunResponse> SettleActivationAsync(
        DynamicCordisPlugin? plugin,
        DynamicCordisRunResolution resolution,
        string? requestId = null)
    {
        if (plugin is null)
        {
            return new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = "plugin-missing",
                Message = "the dynamic plugin was removed during activation",
            };
        }

        var attempt = plugin.LatestRun;
        if (!resolution.Ok)
        {
            if (resolution.Reason == "rejected")
            {
                if (attempt is not null)
                {
                    attempt.Status = CordisRunStatus.Rejected;
                    attempt.Error = Diagnostic(
                        plugin,
                        attempt,
                        CordisRunPhase.Approval,
                        resolution.Message ?? "the run request was declined");
                    attempt.Client = new CordisHalfState { Status = CordisHalfStatus.Stopped, WaitingFor = [] };
                }

                return new DynamicCordisRunResponse
                {
                    Ok = false,
                    Reason = "rejected",
                    Message = resolution.Message ?? "the run request was declined",
                };
            }

            var run = plugin.Run;
            var ownsRun = run is not null
                && resolution.PluginRunId == run.PluginRunId
                && (requestId is null || run.StartedForRequest == requestId)
                && resolution.StartedHere != false;
            if (ownsRun)
            {
                await RetractAsync(plugin).ConfigureAwait(false);
            }

            if (attempt is not null
                && (resolution.PluginRunId is null || attempt.PluginRunId == resolution.PluginRunId))
            {
                FailAttempt(
                    plugin,
                    attempt,
                    resolution.Reason == "host-half-failed" ? CordisRunPhase.HostApply : CordisRunPhase.ClientApply,
                    new CordisErrorDetails(resolution.Message ?? resolution.Reason ?? "", resolution.Stack));
            }

            return new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = resolution.Reason,
                Message = resolution.Message ?? resolution.Reason,
                Stack = resolution.Stack,
            };
        }

        var active = plugin.Run;
        if (active is null || active.PluginRunId != resolution.PluginRunId)
        {
            return new DynamicCordisRunResponse
            {
                Ok = false,
                Reason = "client-half-failed",
                Message = $"activation \"{resolution.PluginRunId}\" is no longer active",
            };
        }

        if (attempt is not null && attempt.PluginRunId == active.PluginRunId)
        {
            attempt.Client = new CordisHalfState
            {
                Status = resolution.WaitingFor is null || resolution.WaitingFor.Count == 0
                    ? CordisHalfStatus.Running
                    : CordisHalfStatus.Waiting,
                WaitingFor = [.. resolution.WaitingFor ?? []],
            };
        }

        CommitActivation(plugin, active);
        return RunResponse(plugin, new DynamicCordisHostHalfResult
        {
            Ok = true,
            PluginId = plugin.PluginId,
            PackageId = active.PackageId,
            PluginRunId = active.PluginRunId,
            WaitingFor = MissingFor(active),
            StartedHere = false,
        }, resolution.WaitingFor);
    }

    private static void CommitActivation(DynamicCordisPlugin plugin, DynamicCordisRun run)
    {
        plugin.CurrentPackageId = run.PackageId;
        plugin.NextPackageId = null;
        run.StartedForRequest = null;
        var attempt = plugin.LatestRun;
        if (attempt?.PluginRunId == run.PluginRunId)
        {
            attempt.Status = attempt.Host.Status == CordisHalfStatus.Waiting || attempt.Client.Status == CordisHalfStatus.Waiting
                ? CordisRunStatus.Waiting
                : CordisRunStatus.Running;
            attempt.ApprovalRequestId = null;
            attempt.RequiresApproval = null;
            attempt.Error = null;
        }
    }

    private static DynamicCordisRunResponse RunResponse(
        DynamicCordisPlugin plugin,
        DynamicCordisHostHalfResult started,
        IReadOnlyList<string>? clientWaitingFor = null)
        => new()
        {
            Ok = true,
            Status = CordisRunResponseStatus.Running,
            PluginId = plugin.PluginId,
            PackageId = started.PackageId,
            PluginRunId = started.PluginRunId,
            WaitingFor = started.WaitingFor,
            ClientWaitingFor = clientWaitingFor,
            CurrentPackageId = started.PackageId,
            Mode = plugin.LatestRun is { } latest && latest.PluginRunId == started.PluginRunId
                ? latest.Mode
                : CordisDynamicRunMode.Run,
        };

    private void AnnounceResolved(
        string requestId,
        DynamicCordisRunResolution resolution,
        RequestRunOutcome? outcomeOverride = null)
    {
        var outcome = outcomeOverride
            ?? (resolution.Ok
                ? RequestRunOutcome.Approved
                : resolution.Reason == "rejected" ? RequestRunOutcome.Rejected : RequestRunOutcome.Failed);
        _ctx.Events.EmitContained("cordis/request-run-resolved", new JsonObject
        {
            ["requestId"] = requestId,
            ["outcome"] = OutcomeText(outcome),
        });
    }

    private void SteerRunOutcome(DynamicCordisPendingRequest pending, DynamicCordisRunResponse settled)
    {
        var agents = _ctx.Get<IAgentRegistry>();
        var agent = agents?.Get(pending.AgentId);
        if (agent is null)
        {
            return;
        }

        var plugin = _registry.Get(pending.PluginId);
        var identity = $"{pending.PluginId}/{pending.PackageId} ({pending.PluginRunId})";
        string text;
        if (settled.Ok)
        {
            text = $"Cordis {ModeText(pending.Mode)} {identity} completed successfully. "
                + $"currentPackageId is {settled.CurrentPackageId ?? pending.PackageId}. Continue using the running Plugin.";
        }
        else if (settled.Reason == "rejected")
        {
            text = $"The user rejected Cordis {ModeText(pending.Mode)} {identity}. "
                + "Do not request the same activation again unless the user asks.";
        }
        else
        {
            var returnedStatus = pending.RequiresApproval ? "awaiting-approval" : "starting";
            text = $"Cordis {ModeText(pending.Mode)} {identity} failed after cordis_run returned {returnedStatus}: "
                + $"{settled.Reason}\n{FormatErrorDetails(settled.Message, settled.Stack)}\n"
                + $"currentPackageId: {plugin?.CurrentPackageId ?? "none"}\n"
                + $"nextPackageId: {plugin?.NextPackageId ?? pending.PackageId}\n"
                + "Inspect the failed Package, correct it on the same Plugin when needed, and retry the activation autonomously.";
        }

        Observe(agent.SteerAsync(InboxMessage.FromText(text, InboxMessageSource.OfKind("cordis-host-runner"))));
    }

    private void SteerRenderFailure(
        IAgent agent,
        DynamicCordisPlugin plugin,
        DynamicCordisDefinition definition,
        string pluginRunId,
        DynamicCordisRenderFailure failure)
    {
        Observe(agent.SteerAsync(InboxMessage.FromText(
            $"Cordis Client UI {plugin.PluginId}/{definition.PackageId} ({pluginRunId}) failed while rendering "
                + $"Slot \"{failure.Slot}\" after activation.\n"
                + $"{FormatErrorDetails(failure.Message, failure.Stack)}\n"
                + $"entryAbdicated: {(failure.Abdicated ? "true" : "false")}\n"
                + "Inspect the failed Package, fix the Client code by defining a new Package on the same Plugin, and "
                + "activate that Package autonomously with cordis_run mode:\"update\"",
            InboxMessageSource.OfKind("cordis-host-runner"))));
    }

    private void SteerHostHandlerFailure(
        DynamicCordisPlugin plugin,
        DynamicCordisRun run,
        string method,
        CordisErrorDetails failure)
    {
        var reportKey = $"Host\0handler\0{method}\0{failure.Message}";
        if (!ClaimRuntimeFailure(plugin, run, reportKey))
        {
            return;
        }

        var agents = _ctx.Get<IAgentRegistry>();
        var agent = agents?.Get(plugin.SessionId);
        if (agent is null)
        {
            return;
        }

        Observe(agent.SteerAsync(InboxMessage.FromText(
            $"Cordis Host handler {plugin.PluginId}/{run.PackageId} ({run.PluginRunId}) failed when the Client called "
                + $"host.call({JsonSerializer.Serialize(method)}).\n"
                + $"{FormatErrorDetails(failure.Message, failure.Stack)}\n"
                + "The Plugin remains running. Inspect this Package, correct the Host code on the same Plugin, and activate "
                + "the new Package autonomously with cordis_run mode:\"update\". If the handler needs a Service, either declare "
                + "that Service in the returned Plugin inject list or read it with ctx.get(name) and handle undefined.",
            InboxMessageSource.OfKind("cordis-host-runner"))));
    }

    private void SteerGuardFailure(
        DynamicCordisPlugin plugin,
        DynamicCordisRun run,
        string platform,
        CordisErrorDetails failure)
    {
        var reportKey = $"{platform}\0guard\0{failure.Message}";
        if (!ClaimRuntimeFailure(plugin, run, reportKey))
        {
            return;
        }

        var agents = _ctx.Get<IAgentRegistry>();
        var agent = agents?.Get(plugin.SessionId);
        if (agent is null)
        {
            return;
        }

        Observe(agent.SteerAsync(InboxMessage.FromText(
            $"Cordis {platform} guard rejected runtime code in {plugin.PluginId}/{run.PackageId} "
                + $"({run.PluginRunId}) after activation.\n{FormatErrorDetails(failure.Message, failure.Stack)}\n"
                + "The Plugin remains running. Inspect this Package, define a corrected Package on the same Plugin, and "
                + "activate it autonomously with cordis_run mode:\"update\"",
            InboxMessageSource.OfKind("cordis-host-runner"))));
    }

    private static bool ClaimRuntimeFailure(DynamicCordisPlugin plugin, DynamicCordisRun run, string key)
    {
        var attempt = plugin.LatestRun;
        if (plugin.Run != run || attempt?.PluginRunId != run.PluginRunId
            || (attempt.Status != CordisRunStatus.Running && attempt.Status != CordisRunStatus.Waiting))
        {
            return false;
        }

        return run.ReportedRuntimeErrors.TryAdd(key, 0);
    }

    private void InjectUserRunOutcome(IAgent agent, string pluginId, DynamicCordisRunResponse settled)
    {
        var plugin = Owned(agent, pluginId);
        string text;
        if (settled.Ok)
        {
            text = $"The user manually ran Cordis Plugin {pluginId}, Package {settled.PackageId}, "
                + $"as {settled.PluginRunId}. The activation succeeded; currentPackageId is {settled.CurrentPackageId}.";
        }
        else
        {
            var attempt = plugin?.LatestRun;
            text = $"The user manually ran Cordis Plugin {pluginId}"
                + $"{(attempt is null ? "" : $", Package {attempt.PackageId}, as {attempt.PluginRunId}")}, but it failed: "
                + $"{settled.Reason}\n{FormatErrorDetails(settled.Message, settled.Stack)}\n"
                + $"currentPackageId: {plugin?.CurrentPackageId ?? "none"}\n"
                + $"nextPackageId: {plugin?.NextPackageId ?? "none"}";
        }

        InjectUserContext(agent, text);
    }

    private void InjectUserContext(IAgent agent, string text)
    {
        var agents = _ctx.Get<IAgentRegistry>();
        if (!ReferenceEquals(agents?.Get(agent.Id), agent))
        {
            return;
        }

        Observe(agent.InjectAsync(InboxMessage.FromText(text, InboxMessageSource.OfKind("cordis-host-runner"))));
    }

    /// <summary>
    /// 统一的 fire-and-forget 观察通道：Steer/Inject 在 agent teardown 竞态下
    /// 可能 fault（dispose/persistence），失败记入 lifecycle 错误面而非无声丢失。
    /// </summary>
    private void Observe(ValueTask delivery)
    {
        if (delivery.IsCompleted)
        {
            try
            {
                delivery.GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                _ctx.Events.EmitContained(LifecycleEvents.Error, error, "cordis-host-runner");
            }

            return;
        }

        _ = ObserveCoreAsync(delivery);
    }

    private async Task ObserveCoreAsync(ValueTask delivery)
    {
        try
        {
            await delivery.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _ctx.Events.EmitContained(LifecycleEvents.Error, error, "cordis-host-runner");
        }
    }

    private void CancelPending(string pluginId, string message)
    {
        var requestId = _registry.PendingRequestFor(pluginId);
        if (requestId is null)
        {
            return;
        }

        var pending = _registry.ClaimRequest(requestId);
        if (pending is null)
        {
            return;
        }

        var plugin = _registry.Get(pluginId);
        if (plugin?.LatestRun is { } latest && latest.PluginRunId == pending.PluginRunId)
        {
            latest.Status = CordisRunStatus.Cancelled;
            latest.Error = Diagnostic(plugin, latest, CordisRunPhase.Approval, message);
            latest.ApprovalRequestId = null;
            latest.RequiresApproval = null;
        }

        AnnounceResolved(
            requestId,
            new DynamicCordisRunResolution { Ok = false, Reason = "rejected" },
            RequestRunOutcome.Cancelled);
    }

    private DynamicCordisRunAttempt CreateAttempt(ActivationPlan plan)
        => new()
        {
            PluginRunId = _registry.MintPluginRunId(),
            PackageId = plan.Definition.PackageId,
            Mode = plan.Mode,
            Status = CordisRunStatus.StartingHost,
            Host = new CordisHalfState
            {
                Status = plan.Definition.HostCode is null ? CordisHalfStatus.Absent : CordisHalfStatus.Pending,
                WaitingFor = [],
            },
            Client = new CordisHalfState
            {
                Status = plan.Definition.ClientCode is null ? CordisHalfStatus.Absent : CordisHalfStatus.Pending,
                WaitingFor = [],
            },
        };

    private static void FailAttempt(
        DynamicCordisPlugin plugin,
        DynamicCordisRunAttempt attempt,
        CordisRunPhase phase,
        CordisErrorDetails failure)
    {
        attempt.Status = CordisRunStatus.Failed;
        attempt.Error = Diagnostic(plugin, attempt, phase, failure);
        if (phase is CordisRunPhase.HostLoad or CordisRunPhase.HostApply)
        {
            attempt.Host = new CordisHalfState { Status = CordisHalfStatus.Failed, WaitingFor = [], Error = failure.Message };
        }
        else
        {
            attempt.Client = new CordisHalfState { Status = CordisHalfStatus.Failed, WaitingFor = [], Error = failure.Message };
        }
    }

    private static CordisRunDiagnostic Diagnostic(
        DynamicCordisPlugin plugin,
        DynamicCordisRunAttempt attempt,
        CordisRunPhase phase,
        CordisErrorDetails failure)
        => new()
        {
            Phase = phase,
            Message = failure.Message,
            Stack = failure.Stack,
            PluginId = plugin.PluginId,
            PackageId = attempt.PackageId,
            PluginRunId = attempt.PluginRunId,
        };

    private static CordisRunDiagnostic Diagnostic(
        DynamicCordisPlugin plugin,
        DynamicCordisRunAttempt attempt,
        CordisRunPhase phase,
        string message)
        => Diagnostic(plugin, attempt, phase, new CordisErrorDetails(message, null));

    private async ValueTask RetractAsync(DynamicCordisPlugin plugin)
    {
        var run = plugin.Run;
        if (run is null)
        {
            return;
        }

        plugin.Run = null;
        foreach (var dispose in run.HandlerDisposers.ToArray())
        {
            dispose.Dispose();
        }

        run.HandlerDisposers.Clear();
        if (run.Fiber is not null)
        {
            await _packages.StopAsync(run.PackageId).ConfigureAwait(false);
        }

        _ctx.Events.EmitContained("cordis/dynamic-retract", new JsonObject
        {
            ["pluginId"] = plugin.PluginId,
            ["packageId"] = run.PackageId,
            ["pluginRunId"] = run.PluginRunId,
        });
    }

    private DynamicCordisPlugin? Owned(IAgent agent, string pluginId)
    {
        var plugin = _registry.Get(pluginId);
        return plugin is not null && plugin.SessionId == agent.Id ? plugin : null;
    }

    private async ValueTask<Context> RequireGroupContextAsync()
    {
        PluginHandle group;
        lock (_groupGate)
        {
            if (_group is null)
            {
                _groupPlugin = new CordisDynamicGroupPlugin();
                _group = _ctx.Plugin(_groupPlugin, PluginMountPolicy.Optional);
            }

            group = _group;
        }

        await group.AwaitSettledAsync().ConfigureAwait(false);
        return _groupPlugin!.GroupContext!;
    }

    private IReadOnlyList<string> MissingFor(DynamicCordisRun run)
    {
        if (run.Fiber is null)
        {
            return [];
        }

        return run.Fiber.Plugin.Inject
            .Where(type => !_ctx.Registry.Has(type))
            .Select(TypeName)
            .ToArray();

        static string TypeName(Type type) => type.FullName ?? type.Name;
    }

    private static DynamicCordisPackageSummary PackageSummary(DynamicCordisDefinition definition)
        => new(
            definition.PackageId,
            definition.Name,
            definition.Purpose,
            definition.HostCode is not null,
            definition.ClientCode is not null);

    private static DynamicCordisReference Reference(
        DynamicCordisPlugin plugin,
        string pluginId,
        string packageId,
        DynamicCordisDefinition definition)
    {
        var run = plugin.Run;
        return new DynamicCordisReference
        {
            PluginId = pluginId,
            PackageId = packageId,
            Name = definition.Name,
            Purpose = definition.Purpose,
            CurrentPackageId = plugin.CurrentPackageId,
            NextPackageId = plugin.NextPackageId,
            ActiveRun = run is null
                ? null
                : new DynamicCordisActiveRun(run.PluginRunId, run.PackageId),
            LatestRun = plugin.LatestRun is null ? null : CloneAttempt(plugin.LatestRun),
        };
    }

    private static string MissingPluginMessage(string id)
        => $"no dynamic plugin \"{id}\" in this process — it may have been removed or lost on DSH restart";

    private static string FormatErrorDetails(string? message, string? stack)
        => $"message: {message}" + (stack is null ? "" : $"\nstack:\n{stack}");

    private static string ModeText(CordisDynamicRunMode mode)
        => mode == CordisDynamicRunMode.Run ? "run" : "update";

    private static string OutcomeText(RequestRunOutcome outcome)
        => outcome switch
        {
            RequestRunOutcome.Approved => "approved",
            RequestRunOutcome.Completed => "completed",
            RequestRunOutcome.Rejected => "rejected",
            RequestRunOutcome.Cancelled => "cancelled",
            _ => "failed",
        };

    private static DynamicCordisRunAttempt CloneAttempt(DynamicCordisRunAttempt attempt)
        => new()
        {
            PluginRunId = attempt.PluginRunId,
            PackageId = attempt.PackageId,
            Mode = attempt.Mode,
            Status = attempt.Status,
            ApprovalRequestId = attempt.ApprovalRequestId,
            RequiresApproval = attempt.RequiresApproval,
            Host = new CordisHalfState
            {
                Status = attempt.Host.Status,
                WaitingFor = [.. attempt.Host.WaitingFor],
                Error = attempt.Host.Error,
            },
            Client = new CordisHalfState
            {
                Status = attempt.Client.Status,
                WaitingFor = [.. attempt.Client.WaitingFor],
                Error = attempt.Client.Error,
            },
            Error = attempt.Error is null
                ? null
                : new CordisRunDiagnostic
                {
                    Phase = attempt.Error.Phase,
                    Message = attempt.Error.Message,
                    Stack = attempt.Error.Stack,
                    PluginId = attempt.Error.PluginId,
                    PackageId = attempt.Error.PackageId,
                    PluginRunId = attempt.Error.PluginRunId,
                },
        };

    private sealed record ActivationPlan(
        DynamicCordisPlugin Plugin,
        DynamicCordisDefinition Definition,
        CordisDynamicRunMode Mode);

    private sealed class PendingMount(DynamicCordisRun run)
    {
        public DynamicCordisRun Run { get; } = run;

        public PluginHandle? Handle { get; set; }
    }
}

/// <summary>
/// The <c>cordis-dynamic</c> group plugin every Host half hangs under; its apply
/// captures the group <see cref="Context"/> so the runner can mount children.
/// </summary>
internal sealed class CordisDynamicGroupPlugin : Plugin
{
    /// <summary>The group's own context, published once the plugin applies.</summary>
    public Context? GroupContext { get; private set; }

    /// <inheritdoc />
    protected override void Apply(Context context) => GroupContext = context;
}

/// <summary>
/// Wrapper binding the plugin fiber's scope to its <see cref="DynamicCordisRun"/>
/// before inner apply so <c>ctx.CordisHandle</c> resolves during registration.
/// </summary>
internal sealed class DynamicCordisRunPlugin(IPlugin inner, DynamicCordisRun run) : IPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<Type> Inject => inner.Inject;

    /// <inheritdoc />
    public async ValueTask ApplyAsync(Context context)
    {
        DynamicCordisRunBindings.Bind(context.Scope, run);
        await inner.ApplyAsync(context).ConfigureAwait(false);
    }
}

/// <summary>Scope → run association backing <c>ctx.CordisHandle</c> lookup.</summary>
internal static class DynamicCordisRunBindings
{
    private static readonly ConditionalWeakTable<EffectScope, DynamicCordisRun> Runs = new();

    /// <summary>Bind one fiber scope to its run (rebind on re-activation).</summary>
    public static void Bind(EffectScope scope, DynamicCordisRun run)
    {
        Runs.Remove(scope);
        Runs.Add(scope, run);
    }

    /// <summary>Resolve the run a scope was mounted for.</summary>
    public static DynamicCordisRun? Find(EffectScope scope)
        => Runs.TryGetValue(scope, out var run) ? run : null;
}

/// <summary>
/// The Host-half registration surface: <c>ctx.CordisHandle(method, handler)</c>
/// inside a dynamic package's plugin code is the <c>harness.handle</c> equivalent.
/// </summary>
public static class DynamicCordisHostExtensions
{
    /// <summary>
    /// Register one Host method callable from the package's Client half through
    /// <c>host.call</c>/<c>dynamicCordisRunner/invoke</c>.
    /// </summary>
    /// <param name="context">The plugin's apply context (or a scope under it).</param>
    /// <param name="method">Non-empty handler name the Client calls.</param>
    /// <param name="handler">JSON-in/JSON-out handler.</param>
    /// <returns>A disposer that removes the registration if still current.</returns>
    /// <exception cref="ArgumentException">Empty method name or missing handler.</exception>
    /// <exception cref="InvalidOperationException">Called outside a dynamic package Host half.</exception>
    public static IDisposable CordisHandle(
        this Context context,
        string method,
        Func<JsonNode?, ValueTask<JsonNode?>> handler)
    {
        if (string.IsNullOrEmpty(method))
        {
            throw new ArgumentException("harness.handle(method, fn) needs a non-empty string method name");
        }

        if (handler is null)
        {
            throw new ArgumentException($"harness.handle(\"{method}\") needs a handler function as its second argument");
        }

        var run = FindRun(context.Scope) ?? throw new InvalidOperationException(
            "ctx.CordisHandle is only available inside a dynamic Cordis package Host half");
        DynamicCordisHandler wrapped = async args =>
            RequireLosslessJson(await handler(args).ConfigureAwait(false), $"harness.handle(\"{method}\") result");
        run.Handlers[method] = wrapped;
        var disposer = new ConditionalDispose(() =>
        {
            if (run.Handlers.TryGetValue(method, out var current) && ReferenceEquals(current, wrapped))
            {
                run.Handlers.TryRemove(method, out _);
            }
        });
        run.HandlerDisposers.Add(disposer);
        return disposer;
    }

    private static DynamicCordisRun? FindRun(EffectScope scope)
    {
        for (var current = scope; current is not null;)
        {
            if (DynamicCordisRunBindings.Find(current) is { } run)
            {
                return run;
            }

            try
            {
                current = current.Parent;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        return null;
    }

    private static JsonNode? RequireLosslessJson(JsonNode? value, string path)
    {
        switch (value)
        {
            case null:
                return null;
            case JsonObject record:
                foreach (var pair in record)
                {
                    RequireLosslessJson(pair.Value, $"{path}.{pair.Key}");
                }

                return record;
            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                {
                    RequireLosslessJson(array[index], $"{path}[{index}]");
                }

                return array;
            case JsonValue scalar:
                var kind = JsonSchemaSubset.KindOf(scalar);
                if (kind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)
                {
                    return scalar;
                }

                if (kind == JsonValueKind.Number
                    && JsonSchemaSubset.IsLosslessJsonNumber(scalar, allowNegativeZero: false))
                {
                    return scalar;
                }

                break;
        }

        throw new InvalidOperationException(
            $"{path} must be lossless JSON data (objects, arrays, strings, numbers, booleans, null) — "
                + "not a class instance, function, Map/Set, Date, or undefined. Return a plain object built from the "
                + "values you need, or `return null` when the caller needs no value back.");
    }

    private sealed class ConditionalDispose(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
