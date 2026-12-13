namespace Cordis.Scripting;

/// <summary>动态包生命周期相位。</summary>
public enum DynamicPackagePhase
{
    /// <summary>已定义版本，从未运行。</summary>
    Defined,

    /// <summary>已挂载但未 active 的稳定结果（如注入未满足）；不伪装为 Active。</summary>
    Pending,

    /// <summary>事务进行中：candidate 正在挂载/收敛。</summary>
    Loading,

    /// <summary>candidate 已提交，服务端插件 active。</summary>
    Active,

    /// <summary>当前 exact committed handle 已失败，或首个 candidate 失败且没有 last-good。</summary>
    Failed,

    /// <summary>双重失败或 cleanup integrity 无法证明；只能处置，禁止继续换新。</summary>
    Faulted,

    /// <summary>显式停止后的静止状态。</summary>
    Stopped,
}

/// <summary>一个不可变动态包版本：服务端 C# 与可选浏览器 JavaScript 分离，编译产物归活跃 candidate 独占。</summary>
/// <param name="Version">包内单调版本号。</param>
/// <param name="ServerSource">只供宿主编译执行的 C# 源码。</param>
/// <param name="ClientSource">可选的浏览器 JavaScript；缺席表示 host-only 包。</param>
public sealed record DynamicPackageVersion(int Version, string ServerSource, string? ClientSource);

/// <summary>不携带异常对象或插件引用的动态包失败摘要。</summary>
public sealed record DynamicPackageFailure(string ExceptionTypeName, string Message);

/// <summary>动态包状态快照。</summary>
public sealed record DynamicPackageState(
    string PluginId,
    DynamicPackagePhase Phase,
    DynamicPackageVersion? Current,
    DynamicPackageVersion? Next,
    string? RunId,
    long Generation,
    DynamicPackageFailure? LastFailure)
{
    /// <summary>当前 authority 的版本号。</summary>
    public int? CurrentVersion => Current?.Version;

    /// <summary>只有 exact current server handle 已 active 才为 true；Pending/Failed/Faulted 均不谎报运行。</summary>
    public bool Running => Phase == DynamicPackagePhase.Active;
}

/// <summary>客户端半区发布变化：与 server 侧 authoritative commit 同一 outcome。</summary>
public sealed record DynamicPackagePublication
{
    /// <summary>目标插件。</summary>
    public required string PluginId { get; init; }

    /// <summary>提交的版本（Retracted 时为最后一次提交的版本）。</summary>
    public required int Version { get; init; }

    /// <summary>提交的浏览器 JavaScript（Retracted 时为最后一次提交的 client source）。</summary>
    public required string ClientSource { get; init; }

    /// <summary>True = server 侧已 active 并发布 client half；False = 回收 client half。</summary>
    public required bool Published { get; init; }

    /// <summary>关联的 run id。</summary>
    public string? RunId { get; init; }
}

/// <summary>
/// Authoritative client-half publication transaction participant. The registry
/// prepares every participant, exposes the immutable committed package snapshot,
/// then commits in registration order. A participant that throws from commit is
/// still included in reverse-order rollback because it may have produced side effects.
/// </summary>
public interface IDynamicPackagePublicationParticipant
{
    /// <summary>Validates or reserves resources without externally publishing the change.</summary>
    /// <param name="publication">The proposed publication change.</param>
    ValueTask PrepareAsync(DynamicPackagePublication publication);

    /// <summary>Applies the change after the registry committed its immutable state snapshot.</summary>
    /// <param name="publication">The committed publication change.</param>
    ValueTask CommitAsync(DynamicPackagePublication publication);

    /// <summary>Compensates a prepared or committed change during transaction rollback.</summary>
    /// <param name="publication">The publication change being compensated.</param>
    ValueTask RollbackAsync(DynamicPackagePublication publication);
}
