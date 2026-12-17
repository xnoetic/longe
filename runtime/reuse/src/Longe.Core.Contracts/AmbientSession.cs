namespace Longe.Core;

/// <summary>
/// 工具执行期的 ambient 会话。Agent 在 turn 驱动期间绑定当前会话；组合级工具
/// （fs/shell 等）用它把 per-session cwd 兑现到每次调用上（dsh：工具上下文来自会话，
/// 而不是进程级 cwd）。读取方必须把缺失当作"回退到组合 cwd"，而不是失败。
/// </summary>
public static class AmbientSession
{
    private static readonly AsyncLocal<ISession?> CurrentSession = new();

    /// <summary>Gets the session whose turn is driving the current execution flow.</summary>
    public static ISession? Current => CurrentSession.Value;

    /// <summary>
    /// 当前生效的工作目录：优先读取会话的工作目录服务；没有服务时兼容 immutable header。
    /// header 未 finalize 或没有 ambient 会话时返回 <see langword="null"/>，绝不抛出。
    /// </summary>
    public static string? CurrentCwd
    {
        get
        {
            try
            {
                if (Current is not { } session)
                {
                    return null;
                }

                return session.WorkingDirectory is { } workingDirectory
                    ? workingDirectory.Get(session)
                    : session.Header.Cwd;
            }
            catch (InvalidOperationException)
            {
                // header 仍保留给 publication transaction：按"未知"处理，让组合 cwd 兜底。
                return null;
            }
        }
    }

    /// <summary>Binds one session to the current flow until the returned scope is disposed.</summary>
    public static IDisposable Bind(ISession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var previous = CurrentSession.Value;
        CurrentSession.Value = session;
        return new Binding(session, previous);
    }

    private sealed class Binding(ISession bound, ISession? previous) : IDisposable
    {
        private readonly ISession _bound = bound;
        private readonly ISession? _previous = previous;
        private int _disposed;

        public void Dispose()
        {
            // exactly-once：二次 Dispose 不再触碰 ambient。
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // 与 AgentOperationInitiator.Restore 同一约定：非 LIFO 释放拒绝恢复——
            // 无条件写回既会清掉仍存活的后续 binding，也会把已失效会话写回 ambient。
            if (!ReferenceEquals(CurrentSession.Value, _bound))
            {
                throw new InvalidOperationException(
                    "AmbientSession bindings must be disposed in reverse bind order (LIFO).");
            }

            CurrentSession.Value = _previous;
        }
    }
}
