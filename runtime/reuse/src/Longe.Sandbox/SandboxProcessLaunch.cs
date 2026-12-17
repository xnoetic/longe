using System.Runtime.CompilerServices;
using Longe.Core;
using Longe.Subprocess;

namespace Longe.Sandbox;

/// <summary>由受控进程 world 提供的原生启动协议，PTY 必须执行完整 Argv 并持有租约至进程树退出。</summary>
public interface ISandboxProcessRuntime
{
    /// <summary>
    /// 原子取得一次启动的租约；策略正在切换时拒绝启动。对应 dsh
    /// <c>SandboxProvider.confine(argv, policy, signal)</c>：取消与准备失败
    /// 必须在租约发布前使调用失败——已取消的调用不得分配任何进程资源。
    /// </summary>
    /// <param name="policy">
    /// 本次启动的覆盖策略；<see langword="null"/> 时使用当前会话策略。显式策略用于
    /// per-call 沙箱升降级（dsh <c>run_code sandbox_permissions</c>）：只影响这一次
    /// 启动，不回写会话策略，但占用同一启动租约直至进程树退出。
    /// </param>
    ValueTask<SandboxProcessLaunch> PrepareLaunch(
        IReadOnlyList<string> argv,
        string cwd,
        SandboxPolicy? policy = null,
        CancellationToken cancellation = default);

    /// <summary>
    /// 执行一个已准备好的启动：<paramref name="launch"/> 的 Argv/Cwd 是权威命令
    /// （可能已包含原生沙箱包装器），<paramref name="spec"/> 只提供 stdio、环境、
    /// grace、cancellation、envelope 与 trust——provider 不得再次 confine。调用方
    /// 让渡 launch 所有权：spawn 失败或句柄终结时由 provider 释放租约。
    /// </summary>
    ISubprocessHandle SpawnPrepared(SandboxProcessLaunch launch, SubprocessSpawnSpec spec);
}

/// <summary>一个真实进程树的启动参数及策略切换占用；启动失败或整棵树退出后释放。</summary>
public sealed class SandboxProcessLaunch : IDisposable
{
    private IDisposable? _admission;

    /// <summary>Creates a prepared launch carrying the enforcing backend's evidence.</summary>
    /// <param name="mode">本次启动实际生效的策略模式；不经 <see cref="ISandboxProcessRuntime"/> 的裸启动为 <see cref="SandboxPolicy.DangerFullAccess"/>。</param>
    /// <param name="environmentOverrides">
    /// prepare 时刻随策略快照一起冻结的子进程环境覆写（收窄域 <c>scope.Environment</c>）：
    /// 与烧进 confinement profile 的文件边界同一次读取，spawn 时刻不再回读 ambient——
    /// prepare→spawn 之间 ambient 漂移不能让 env 覆写与文件边界分属两个会话。
    /// </param>
    public SandboxProcessLaunch(
        IReadOnlyList<string> argv,
        string cwd,
        IDisposable? admission,
        SandboxEnforcement enforcement = SandboxEnforcement.None,
        IReadOnlyList<string>? denialSignatures = null,
        IReadOnlyList<RunnerFailureRule>? runnerFailureRules = null,
        SandboxPolicy mode = SandboxPolicy.DangerFullAccess,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(argv);
        ArgumentException.ThrowIfNullOrEmpty(cwd);
        Argv = argv;
        Cwd = cwd;
        _admission = admission;
        Enforcement = enforcement;
        DenialSignatures = denialSignatures ?? [];
        RunnerFailureRules = runnerFailureRules ?? [];
        Mode = mode;
        EnvironmentOverrides = environmentOverrides;
    }

    /// <summary>必须原样执行的命令，可能包含原生沙箱包装器。</summary>
    public IReadOnlyList<string> Argv { get; }

    /// <summary>当前会话真实工作目录。</summary>
    public string Cwd { get; }

    /// <summary>
    /// 本次启动实际生效的策略模式（dsh <c>confine</c> 结算后的 <c>policy.mode</c>）：
    /// confinement 启动为所选模式，透传启动为 <see cref="SandboxPolicy.DangerFullAccess"/>。
    /// </summary>
    public SandboxPolicy Mode { get; }

    /// <summary>
    /// 所选 backend 对本次启动兑现的执行完备度（dsh <c>ConfinedArgv.enforcement</c>）。
    /// 未加圈的透传启动为 <see cref="SandboxEnforcement.None"/>。
    /// </summary>
    public SandboxEnforcement Enforcement { get; }

    /// <summary>
    /// 所选 backend 的拒绝方言：该 backend 拒绝一个文件效果时在 stderr 产生的
    /// 大小写不敏感子串（dsh <c>ConfinedArgv.denialSignatures</c>）。消费方推断
    /// 拒绝时必须精确匹配所选 backend 的方言，而不是跨 backend 的并集。
    /// </summary>
    public IReadOnlyList<string> DenialSignatures { get; }

    /// <summary>
    /// 结构化的 runner 失败证据规则（dsh <c>ConfinedArgv.runnerFailureRules</c>）：
    /// runner 失败意味着命令从未执行，而拒绝意味着 confinement 生效并拦下了它。
    /// </summary>
    public IReadOnlyList<RunnerFailureRule> RunnerFailureRules { get; }

    /// <summary>
    /// prepare 时刻冻结的子进程环境覆写（收窄域 <c>scope.Environment</c>），
    /// 与 confinement profile 的文件边界来自同一次快照；<see langword="null"/> 表示无覆写。
    /// </summary>
    public IReadOnlyDictionary<string, string>? EnvironmentOverrides { get; }

    /// <inheritdoc />
    public void Dispose() => Interlocked.Exchange(ref _admission, null)?.Dispose();
}

/// <summary>序列化真实进程启动和持久化策略切换，禁止把仍存活的旧权限进程描述为新权限。</summary>
public static class SessionSandboxProcesses
{
    private sealed class State
    {
        public int Active;
        public bool Changing;
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<ISession, State> States = new();
    private static readonly State Unbound = new();

    /// <summary>在读取策略前占用启动；调用者必须持有租约直至整棵进程树退出。无会话的启动解析的是
    /// 世界策略而非任何会话策略——它不占任何会话的 transition 门（世界策略根本不经过本门），
    /// 所以只看自己的 <c>Unbound.Changing</c>（恒 false），不被其他会话的变更窗口误拒。</summary>
    public static IDisposable Enter(ISession? session)
    {
        lock (Gate)
        {
            var state = session is null ? Unbound : States.GetOrCreateValue(session);
            if (state.Changing)
                throw new SandboxException(SandboxErrorCodes.Unavailable, "a permission switch is in progress; retry after it completes");
            state.Active++;
            return new Lease(() =>
            {
                lock (Gate) state.Active--;
            });
        }
    }

    /// <summary>在写入策略事实前冻结启动；本会话旧策略下仍活跃的进程拒绝变更。无会话的启动解析
    /// 的是世界策略而非本会话策略，不占本门——否则并发 publish/基线快照里的 git 会无关联地卡死
    /// 任意会话的策略切换。</summary>
    public static IDisposable? PreparePolicyChange(ISession session, SandboxPolicy current, SandboxPolicy next)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (current == next) return null;
        lock (Gate)
        {
            var state = States.GetOrCreateValue(session);
            if (state.Active != 0 || state.Changing)
                throw new SandboxException(SandboxErrorCodes.Unavailable,
                    "close existing terminals and wait for running process trees before changing permissions " +
                    $"(sessionActive={state.Active} unboundActive={Unbound.Active} changing={state.Changing})");
            state.Changing = true;
            return new Lease(() =>
            {
                lock (Gate)
                {
                    state.Changing = false;
                }
            });
        }
    }
}
