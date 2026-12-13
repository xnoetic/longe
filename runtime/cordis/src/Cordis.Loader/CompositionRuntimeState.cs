using System.Collections;
using System.Collections.ObjectModel;

namespace Cordis.Loader;

/// <summary>脱离 catalog、工厂与配置实例的不可变 YAML 行。</summary>
public sealed record CompositionRowSnapshot(
    string Id, string Name, bool Disabled, string? ConfigYaml, string Source,
    string? PackageId,
    string? PackageVersion,
    PluginPackageIdentity? Package = null)
{
    /// <summary>该行是否允许挂载。</summary>
    public bool Enabled => !Disabled;
}

/// <summary>仅保留 source、YAML 与复制行值；持有此快照不会阻止旧插件程序集卸载。</summary>
public sealed class CompositionSourceSnapshot : IReadOnlyList<CompositionRowSnapshot>
{
    private readonly ReadOnlyCollection<CompositionRowSnapshot> _rows;

    internal CompositionSourceSnapshot(RenderedComposition composition)
    {
        Source = composition.Source;
        Yaml = composition.Yaml;
        // Package/PackageId/PackageVersion 只是名与版本字符串,随快照脱离不会把插件程序集钉在旧 ALC 上。
        _rows = Array.AsReadOnly(composition.Rows.Select(row => new CompositionRowSnapshot(
            row.Spec.Id, row.Spec.Name, row.Spec.Disabled, row.Spec.ConfigYaml, row.Spec.Source,
            row.Spec.PackageId, row.Spec.PackageVersion, row.Spec.Package)).ToArray());
    }

    /// <summary>权威根文档来源。</summary>
    public string Source { get; }

    /// <summary>权威行的确定性 YAML 表示。</summary>
    public string Yaml { get; }

    /// <inheritdoc />
    public int Count => _rows.Count;

    /// <inheritdoc />
    public CompositionRowSnapshot this[int index] => _rows[index];

    /// <inheritdoc />
    public IEnumerator<CompositionRowSnapshot> GetEnumerator() => _rows.GetEnumerator();

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// One atomic detached read of the mounted composition-owned state. The
/// composition, row-to-fiber identities, revision, health and last terminal
/// update all come from the same immutable publication generation.
/// </summary>
public sealed record MountedCompositionSnapshot
{
    /// <summary>权威 source/YAML/行的深度脱离快照，不暴露 runtime candidate。</summary>
    public required CompositionSourceSnapshot Composition { get; init; }

    /// <summary>Detached mounted fiber identities keyed by stable row id.</summary>
    public required IReadOnlyDictionary<string, string> FiberIdsByRowId { get; init; }

    /// <summary>当前管理端点及其实际服务依赖闭包覆盖的组合行。</summary>
    public IReadOnlySet<string> ProtectedRowIds { get; init; } = new HashSet<string>();

    /// <summary>Optimistic-CAS revision of the authoritative YAML tree.</summary>
    public required long Revision { get; init; }

    /// <summary>
    /// Monotonic runtime generation. Unlike <see cref="Revision"/>, rollback
    /// increments this value because restored rows receive new handles/fibers.
    /// </summary>
    public required long Generation { get; init; }

    /// <summary>Persistent health.</summary>
    public required CompositionHealth Health { get; init; }

    /// <summary>Whether only disposal/rebuild is allowed.</summary>
    public required bool DisposalRequired { get; init; }

    /// <summary>Most recent detached terminal transaction outcome.</summary>
    public CompositionUpdateSnapshot? LastUpdate { get; init; }
}

/// <summary>The settled outcome of final composition-owned cleanup.</summary>
public enum CompositionFinalCleanupOutcome
{
    /// <summary>Every remaining handle and the composition context drained successfully.</summary>
    Completed,

    /// <summary>At least one final cleanup operation failed.</summary>
    Failed,
}

/// <summary>A queryable detached final cleanup fact retained after disposal settles.</summary>
public sealed record CompositionFinalCleanupResult
{
    /// <summary>Stable identity of this mounted composition.</summary>
    public required Guid CompositionId { get; init; }

    /// <summary>Composition source associated with the final drain.</summary>
    public required string Source { get; init; }

    /// <summary>The final cleanup outcome.</summary>
    public required CompositionFinalCleanupOutcome Outcome { get; init; }

    /// <summary>Detached failure detail; null on success.</summary>
    public CompositionFailureSnapshot? Failure { get; init; }
}

/// <summary>A stale optimistic-CAS base revision; no runtime mutation occurred.</summary>
public sealed class CompositionRevisionConflictException : Exception
{
    /// <summary>Creates a conflict with the requested and actual revisions.</summary>
    public CompositionRevisionConflictException(long expectedRevision, long actualRevision)
        : base($"Composition revision conflict: expected {expectedRevision}, actual {actualRevision}.")
    {
        ExpectedRevision = expectedRevision;
        ActualRevision = actualRevision;
    }

    /// <summary>The stale revision supplied by the caller.</summary>
    public long ExpectedRevision { get; }

    /// <summary>The authoritative revision at execution time.</summary>
    public long ActualRevision { get; }
}
