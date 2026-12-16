namespace Longe.Fs;

/// <summary>
/// 一个 canonical target 的一次权威观察。<see cref="Version"/> 非空表示"该 target 此刻
/// 以此版本存在"；<see langword="null"/> 表示一次不带版本结论的探查（如 bounded read
/// 的 authority 捕获）或一次使用既有观察版本的 mutation 预告。
/// </summary>
/// <remarks>
/// 这是 provider 级观察缝（dsh <c>fs/observed</c> 事件由 tool 层 emit 的等价物：Longe
/// 把观察点上移到执行世界的 provider 上，任何经 provider 的读/写/编辑都被记录，不只
/// tool 路径）。观察值按 <see cref="FsTarget.TargetKey"/> 键控 canonical 身份。
/// </remarks>
public readonly record struct FsIdentityObservation(
    string TargetKey,
    string? Version,
    FsIdentityObservationKind Kind);

/// <summary>Filesystem observation and guarded-mutation transitions.</summary>
public enum FsIdentityObservationKind
{
    /// <summary>A text read observed this canonical target and version.</summary>
    Read,

    /// <summary>A root-bound binary read is about to capture stable path authority.</summary>
    BoundedRead,

    /// <summary>A stat observed this canonical target and version.</summary>
    Stat,

    /// <summary>A create is about to publish a previously absent target.</summary>
    Create,

    /// <summary>A replacement is about to use the supplied observed version.</summary>
    Replace,

    /// <summary>An edit is about to use the supplied observed version.</summary>
    Edit,

    /// <summary>A guarded deletion is about to remove the target.</summary>
    Delete,

    /// <summary>An atomic mutation published this new target version.</summary>
    Committed,
}

/// <summary>
/// Observation seam implemented by filesystem providers that can report canonical
/// identity transitions. Consumers subscribe once per composition; the provider
/// emits one observation per instrumented operation.
/// </summary>
public interface IFsIdentityObservationSource
{
    /// <summary>Subscribes one synchronous identity observer.</summary>
    IDisposable Observe(Action<FsIdentityObservation> observer);

    /// <summary>Reports one canonical filesystem relationship transition.</summary>
    void Report(FsIdentityObservation observation);
}
