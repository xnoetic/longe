using System.Runtime.CompilerServices;
using Cordis;

namespace Longe.Sandbox;

/// <summary>记录宿主执行过未隔离动态代码的事实；插件卸载或 Session 更换不能证明任意后台代码已停止。</summary>
public sealed class SandboxHostSafety
{
    private static readonly ConditionalWeakTable<Registry, SandboxHostSafety> Hosts = new();
    private readonly SemaphoreSlim _policyGate = new(1, 1);
    private int _unconfinedCodeExecuted;

    private SandboxHostSafety() { }

    /// <summary>取得同一宿主所有插件代际和 Session 共享的安全状态；无重置接口。</summary>
    public static SandboxHostSafety For(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Hosts.GetValue(context.Registry, static _ => new SandboxHostSafety());
    }

    /// <summary>在进入动态代码前记录；即使执行失败，也可能已经产生持久副作用。</summary>
    public async ValueTask MarkUnconfinedExecutionAsync(CancellationToken cancellation = default)
    {
        await _policyGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Interlocked.Exchange(ref _unconfinedCodeExecuted, 1);
        }
        finally
        {
            _policyGate.Release();
        }
    }

    /// <summary>将完整权限事实事务与动态代码开始串行化；调用方必须持有租约直到事实提交完成。</summary>
    public async ValueTask<IDisposable?> EnterPolicyChangeAsync(
        SandboxPolicy policy, CancellationToken cancellation = default)
    {
        await _policyGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            EnsurePolicyAvailable(policy);
            return new PolicyLease(_policyGate);
        }
        catch
        {
            _policyGate.Release();
            throw;
        }
    }

    private sealed class PolicyLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    /// <summary>动态宿主代码执行后只允许 full access；恢复受限模式需要重启宿主进程。</summary>
    public void EnsurePolicyAvailable(SandboxPolicy policy)
    {
        if (policy != SandboxPolicy.DangerFullAccess && Volatile.Read(ref _unconfinedCodeExecuted) != 0)
            throw new SandboxException(SandboxErrorCodes.Unavailable,
                "Dynamic host code may still be running. Restart the host process before using read-only or workspace-write permissions.");
    }
}
