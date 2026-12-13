using Cordis.Loader;

namespace Cordis.Console;

/// <summary>组合树的一行（一个 composition row 与其 mounted fiber 的关联）。</summary>
public sealed record ConsoleRowState(
    string Id,
    string Name,
    bool Enabled,
    string? ConfigYaml,
    string Source,
    string? FiberId);

/// <summary>一个 fiber 的快照：激活桶、注入声明与 pending 时的缺失键。</summary>
public sealed record ConsoleFiberState(
    string FiberId,
    string PluginTypeName,
    string? RowId,
    long Generation,
    string Phase,
    string Bucket,
    string? Failure,
    IReadOnlyList<string> Inject,
    IReadOnlyList<string> Missing,
    string? ParentFiberId = null);

/// <summary>服务注册表快照的一项；<paramref name="Generation"/> 是该 key 当前权威值的 root 单调代次。</summary>
public sealed record ConsoleServiceState(string Key, string? OwnerFiberId, long Generation, bool Published);

/// <summary>最近一次 composition update 的持久终态。</summary>
public sealed record ConsoleLastUpdate(
    Guid UpdateId,
    string Outcome,
    long BaseRevision,
    long Revision,
    long Generation,
    string? Failure,
    bool DisposalRequired);

/// <summary>面板只读状态：同一 revision 的 rows/fibers/services + faulted health。</summary>
/// <param name="Yaml">当前挂载组合渲染后的规范化 YAML 文本（面板"composition yaml"视图的数据源）。</param>
public sealed record ConsolePanelState(
    string Source,
    string Yaml,
    long Revision,
    long Generation,
    long RegistryGeneration,
    string Health,
    bool DisposalRequired,
    ConsoleLastUpdate? LastUpdate,
    IReadOnlyList<ConsoleRowState> Rows,
    IReadOnlyList<ConsoleFiberState> Fibers,
    IReadOnlyList<ConsoleServiceState> Services,
    IReadOnlyList<string>? Catalog);

/// <summary>patch 预览的一行 diff。</summary>
public sealed record ConsolePatchRow(string Id, string Name, string Change, bool Enabled);

/// <summary>patch 预览结果：<see cref="BaseRevision"/> 是 Apply 的 CAS token。</summary>
/// <param name="RenderedYaml">候选渲染后的完整规范化 YAML（供逐行 diff）；invalid 时为 null。</param>
public sealed record ConsolePatchPreview(
    long BaseRevision,
    bool Valid,
    string? Error,
    IReadOnlyList<ConsolePatchRow> Rows,
    string? RenderedYaml = null);

/// <summary>env 预览里的一个变量条目：<c>${VAR}</c> / <c>${VAR:-fallback}</c>。</summary>
/// <param name="Resolved">替换实际会插入的值；未设置且无 fallback 时为 null（apply 会报错）。</param>
public sealed record ConsoleEnvVariable(string Name, string? Fallback, bool IsSet, string? Resolved);

/// <summary>环境变量替换预览：渲染后的 YAML 文本，或 apply 同一输入会遇到的失败。</summary>
public sealed record ConsoleEnvPreview(
    string? ResolvedYaml,
    string? Error,
    IReadOnlyList<ConsoleEnvVariable> Variables);

/// <summary>patch 应用的结构化终态。</summary>
public sealed record ConsoleApplyResult(
    Guid UpdateId,
    string Outcome,
    long BaseRevision,
    long Revision,
    long Generation,
    string? Failure,
    bool DisposalRequired)
{
    /// <summary>True only when the candidate committed.</summary>
    public bool Completed => Outcome == "completed";
}

/// <summary>
/// Cordis 控制台的 management authority。composition snapshot 与 Registry
/// snapshot 在 MountedComposition lifecycle gate 内一次读取；patch render +
/// revision CAS + replace 在同一事务域内完成，消除 stale-base lost update。
/// </summary>
public sealed class ConsoleManagement : IConsoleManagement
{
    private readonly Context _context;
    private readonly CompositionLoader _loader;
    private volatile MountedComposition? _mounted;

    /// <summary>创建管理面并立即开始累积 fiber 事实（必须先于组合挂载）。</summary>
    public ConsoleManagement(Context context, CompositionLoader loader, IReadOnlyList<string> catalogNames)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentNullException.ThrowIfNull(catalogNames);
        _context = context;
        _loader = loader;
        Catalog = catalogNames;
    }

    /// <summary>宿主 catalog 的可用插件名。</summary>
    public IReadOnlyList<string> Catalog { get; }

    /// <summary>挂载完成后接管组合；只允许调用一次。</summary>
    public void Attach(MountedComposition mounted)
    {
        ArgumentNullException.ThrowIfNull(mounted);
        if (Interlocked.CompareExchange(ref _mounted, mounted, null) is not null)
        {
            throw new InvalidOperationException("A composition is already attached to this management view.");
        }
    }

    /// <summary>读取一个 revision-consistent 面板状态快照。</summary>
    public async ValueTask<ConsolePanelState> GetStateAsync(CancellationToken cancellation = default)
    {
        var mounted = _mounted
            ?? throw new InvalidOperationException("The composition is still mounting.");
        return await mounted.ReadSnapshotAsync(BuildState, cancellation).ConfigureAwait(false);
    }

    /// <summary>预览一层 patch：渲染候选并与当前 exact revision 做 diff。</summary>
    public async ValueTask<ConsolePatchPreview> PreviewPatchAsync(
        string patchYaml,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(patchYaml);
        var mounted = _mounted
            ?? throw new InvalidOperationException("The composition is still mounting.");
        return await mounted.ReadSnapshotAsync(snapshot =>
        {
            RenderedComposition candidate;
            try
            {
                candidate = _loader.RenderFromRendered(snapshot.Composition.Yaml, patchYaml);
            }
            catch (Exception failure) when (failure is CompositionException or ArgumentException)
            {
                return new ConsolePatchPreview(snapshot.Revision, false, failure.Message, []);
            }

            return new ConsolePatchPreview(
                snapshot.Revision,
                true,
                null,
                Diff(snapshot.Composition, candidate),
                candidate.Yaml);
        }, cancellation).ConfigureAwait(false);
    }

    /// <summary>预览环境变量替换在任意 YAML 上的效果；不读取也不改变挂载状态。</summary>
    public ValueTask<ConsoleEnvPreview> PreviewEnvironmentAsync(
        string yaml,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        cancellation.ThrowIfCancellationRequested();
        var preview = _loader.PreviewEnvironment(yaml);
        return ValueTask.FromResult(new ConsoleEnvPreview(
            preview.ResolvedYaml,
            preview.Error,
            preview.Variables
                .Select(variable => new ConsoleEnvVariable(
                    variable.Name, variable.Fallback, variable.IsSet, variable.Resolved))
                .ToArray()));
    }

    /// <summary>应用一层 patch：revision CAS whole-tree transaction。</summary>
    public async ValueTask<ConsoleApplyResult> ApplyPatchAsync(
        string patchYaml,
        long baseRevision,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(patchYaml);
        var mounted = _mounted
            ?? throw new InvalidOperationException("The composition is still mounting.");
        var result = await mounted.ReplaceFromCurrentAsync(
            current => _loader.RenderFromRendered(current.Yaml, patchYaml),
            baseRevision,
            cancellation).ConfigureAwait(false);
        return new ConsoleApplyResult(
            UpdateId: result.UpdateId,
            Outcome: result.Outcome.ToString().ToLowerInvariant(),
            BaseRevision: result.BaseRevision,
            Revision: result.Revision,
            Generation: result.Generation,
            Failure: result.Failure?.Message,
            DisposalRequired: result.DisposalRequired);
    }

    /// <summary>重启一个 composition-owned row 的 fiber；校验锚定同一份 revision 快照，效果走 exact handle。</summary>
    public async ValueTask<ConsoleFiberRestartResult> RestartFiberAsync(
        string fiberId,
        long generation,
        long expectedRevision,
        string? forbiddenRowId = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(fiberId);
        var mounted = _mounted
            ?? throw new InvalidOperationException("The composition is still mounting.");
        return await mounted.ReadSnapshotAsync(snapshot =>
        {
            if (snapshot.Revision != expectedRevision) return new ConsoleFiberRestartResult("conflict");
            var owner = snapshot.Composition
                .FirstOrDefault(row => snapshot.FiberIdsByRowId.GetValueOrDefault(row.Id) == fiberId);
            if (owner is null) return new ConsoleFiberRestartResult("not-composition-owned");
            if (!string.IsNullOrEmpty(forbiddenRowId)
                && string.Equals(owner.Id, forbiddenRowId, StringComparison.Ordinal))
                return new ConsoleFiberRestartResult("protected-row");
            var fiber = _context.Registry.SnapshotRuntime().Fibers
                .FirstOrDefault(candidate => candidate.FiberId == fiberId);
            if (fiber is null) return new ConsoleFiberRestartResult("unknown-fiber");
            if (fiber.CurrentGeneration != generation) return new ConsoleFiberRestartResult("stale-generation");
            // HandlesById 按 row id 键控；fiberId 经上面的行归属检查映射到 owner row。
            if (!mounted.HandlesById.TryGetValue(owner.Id, out var handle))
                return new ConsoleFiberRestartResult("unknown-fiber");
            // 快照读的 lifecycle gate 内 await RestartAsync 会与重启本身成环；
            // RequestRestart 触发同一收敛，事实经 fiber-status 进 ledger。
            handle.RequestRestart();
            return new ConsoleFiberRestartResult("restarted");
        }, cancellation).ConfigureAwait(false);
    }

    private ConsolePanelState BuildState(MountedCompositionSnapshot snapshot)
    {
        var rows = snapshot.Composition.Select(row => new ConsoleRowState(
            row.Id,
            row.Name,
            row.Enabled,
            row.ConfigYaml,
            row.Source,
            snapshot.FiberIdsByRowId.GetValueOrDefault(row.Id)))
            .ToArray();
        var rowByFiber = rows
            .Where(row => row.FiberId is not null)
            .ToDictionary(row => row.FiberId!, row => row.Id, StringComparer.Ordinal);

        var registry = _context.Registry.SnapshotRuntime();
        var fibers = registry.Fibers
            .Select(fiber => new ConsoleFiberState(
                fiber.FiberId,
                fiber.PluginTypeName,
                rowByFiber.TryGetValue(fiber.FiberId, out var rowId) ? rowId : null,
                fiber.CurrentGeneration,
                fiber.Phase.ToString().ToLowerInvariant(),
                fiber.Bucket.ToString().ToLowerInvariant(),
                fiber.Failure?.Message,
                fiber.Inject.Select(Name).ToArray(),
                fiber.Missing.Select(Name).ToArray(),
                fiber.ParentFiberId))
            .ToArray();

        var services = registry.Services
            .Select(service => new ConsoleServiceState(
                Name(service.Key),
                service.OwnerFiberId,
                service.ServiceGeneration,
                service.Published))
            .ToArray();

        return new ConsolePanelState(
            Source: snapshot.Composition.Source,
            Yaml: snapshot.Composition.Yaml,
            Revision: snapshot.Revision,
            Generation: snapshot.Generation,
            RegistryGeneration: registry.Generation,
            Health: snapshot.Health.ToString().ToLowerInvariant(),
            DisposalRequired: snapshot.DisposalRequired,
            LastUpdate: snapshot.LastUpdate is null ? null : new ConsoleLastUpdate(
                UpdateId: snapshot.LastUpdate.UpdateId,
                Outcome: snapshot.LastUpdate.Outcome.ToString().ToLowerInvariant(),
                BaseRevision: snapshot.LastUpdate.BaseRevision,
                Revision: snapshot.LastUpdate.Revision,
                Generation: snapshot.LastUpdate.Generation,
                Failure: snapshot.LastUpdate.Failure?.Message,
                DisposalRequired: snapshot.LastUpdate.DisposalRequired),
            Rows: rows,
            Fibers: fibers,
            Services: services,
            Catalog: Catalog);
    }

    private static IReadOnlyList<ConsolePatchRow> Diff(
        IReadOnlyList<CompositionRowSnapshot> currentRows,
        RenderedComposition candidate)
    {
        var currentById = currentRows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var candidateIds = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<ConsolePatchRow>();
        foreach (var spec in candidate)
        {
            candidateIds.Add(spec.Id);
            if (!currentById.TryGetValue(spec.Id, out var current))
            {
                rows.Add(new ConsolePatchRow(spec.Id, spec.Name, "added", spec.Enabled));
                continue;
            }

            var changed = current.Name != spec.Name
                || current.Disabled != spec.Disabled
                || current.ConfigYaml != spec.ConfigYaml;
            rows.Add(new ConsolePatchRow(
                spec.Id,
                spec.Name,
                changed ? "changed" : "retained",
                spec.Enabled));
        }

        foreach (var row in currentRows)
        {
            if (!candidateIds.Contains(row.Id))
            {
                rows.Add(new ConsolePatchRow(row.Id, row.Name, "removed", row.Enabled));
            }
        }

        return rows;
    }

    /// <inheritdoc />
    public ValueTask<ConsolePatchPreview> PreviewAsync(string yaml, CancellationToken cancellation = default)
        => PreviewPatchAsync(yaml, cancellation);

    /// <inheritdoc />
    public ValueTask<ConsoleApplyResult> ApplyAsync(string yaml, long baseRevision, CancellationToken cancellation = default)
        => ApplyPatchAsync(yaml, baseRevision, cancellation);

    private static string Name(Type type) => type.FullName ?? type.Name;
}
