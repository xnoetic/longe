namespace Cordis;

/// <summary>
/// 一个 <see cref="EffectScope"/> 的只读诊断快照（#196 scope 检查器）。detached 纯数据：
/// 不携带 disposer 回调、Context 或子 scope 的活引用，常驻消费者不会钉住任何可回收对象。
/// </summary>
/// <param name="ScopeId">进程内单调的 scope 身份。</param>
/// <param name="FiberId">该 scope 归属的 fiber；未归属插件激活链时为 <see langword="null"/>。</param>
/// <param name="State">快照时刻的注册/清理状态。</param>
/// <param name="CancellationRequested">该 scope 的 cancellation 是否已触发。</param>
/// <param name="Children">
/// 子 scope 快照，按真实回收顺序（注册逆序）排列——dispose 时 children 先于自身
/// disposers 全部回收。
/// </param>
/// <param name="Disposers">
/// 自身 disposer 的诊断标签，按真实回收顺序（注册逆序，LIFO）排列；
/// 在 children 全部回收之后才执行。
/// </param>
/// <param name="CleanupResidue">上次清理未能完成的自身 disposer 数（重试/保留残量）。</param>
/// <param name="ChildCleanupResidue">上次清理未能完成的子 scope 数。</param>
public sealed record EffectScopeSnapshot(
    long ScopeId,
    string? FiberId,
    EffectScopeState State,
    bool CancellationRequested,
    IReadOnlyList<EffectScopeSnapshot> Children,
    IReadOnlyList<string> Disposers,
    int CleanupResidue,
    int ChildCleanupResidue);
