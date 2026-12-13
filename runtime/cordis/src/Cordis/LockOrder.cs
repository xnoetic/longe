namespace Cordis;

/// <summary>
/// Cordis 核心三族锁的全局锁序等级（#1076）。
/// </summary>
/// <remarks>
/// <para>
/// 规约（唯一允许的嵌套方向，数值严格递增）：
/// <c>EffectScope._gate</c>（祖先链 root→leaf）→ <c>Registry._gate</c> →
/// <c>PluginHandle._stateGate</c> → 叶子锁（<c>EventService._gate</c>、
/// <c>CleanupCauseSet._gate</c>、<c>ServiceRegistration._gate</c>、<c>ContextStartup._gate</c> 等，
/// 叶子锁内不得再取上述三族锁）。
/// </para>
/// <para>
/// 同族内：scope 锁只允许沿祖先链由祖先到后代获取（<see cref="EffectScope.TryRunWhileHierarchyActive(Action)"/>
/// 与 unloading 标记遍历）；<c>Registry._gate</c> 全 root 唯一；不同 handle 的 <c>_stateGate</c> 不得嵌套。
/// 已持有的同一把锁的重入（Monitor 可重入）不受限制。
/// </para>
/// <para>
/// 因此 <c>Registry._gate</c> 与 <c>_stateGate</c> 内禁止获取任何 scope 锁：
/// scope 生命周期状态经 <see cref="EffectScope.State"/> 的无锁 volatile 读取，
/// 锁内读到的是一次快照，所有据此做出的决定都在 scope 锁链内（发布路径）或
/// 后续 reconcile 中复核。反向（scope 链锁内 publish 进入 Registry）是唯一允许的跨族方向。
/// </para>
/// </remarks>
internal enum LockRank
{
    /// <summary><c>EffectScope._gate</c>：同族按祖先链 root→leaf 获取。</summary>
    Scope = 1,

    /// <summary><c>Registry._gate</c>：root 级唯一的服务仓库与激活图锁。</summary>
    Registry = 2,

    /// <summary><c>PluginHandle._stateGate</c>：单个 handle 的 desired-state 锁。</summary>
    PluginState = 3,
}

/// <summary>
/// DEBUG 构建的持锁检测（#1076）：以线程本地持锁栈断言 <see cref="LockRank"/> 规约。
/// Release 构建中 <see cref="Enter"/> 退化为返回空结构体，不做任何记录。
/// </summary>
/// <remarks>
/// 记录点放在 <c>lock</c> 语句体的第一行：检测的是「持有 A 时又取得 B」这一嵌套事实，
/// 单线程测试即可在不实际死锁的情况下发现倒置边。违例抛出
/// <see cref="InvalidOperationException"/>，使测试立即失败而不是偶发挂死。
/// </remarks>
internal static class LockOrder
{
#if DEBUG
    [ThreadStatic]
    private static List<(LockRank Rank, object Gate)>? s_held;
#endif

    /// <summary>记录当前线程刚取得 <paramref name="gate"/>；释放时 dispose 返回值。</summary>
    /// <exception cref="InvalidOperationException">DEBUG 构建中嵌套方向违反全局锁序。</exception>
    public static Held Enter(LockRank rank, object gate)
    {
#if DEBUG
        var held = s_held ??= [];
        var reentrant = false;
        foreach (var entry in held)
        {
            if (ReferenceEquals(entry.Gate, gate))
            {
                reentrant = true;
                break;
            }
        }

        if (!reentrant)
        {
            foreach (var entry in held)
            {
                // scope 同族只允许祖先→后代；其他族同级嵌套与任何逆序都是违例。
                var allowed = entry.Rank < rank
                    || (entry.Rank == rank && rank == LockRank.Scope && IsScopeAncestor(entry.Gate, gate));
                if (!allowed)
                {
                    throw new InvalidOperationException(
                        $"Cordis lock-order violation: acquired {rank} while holding {entry.Rank} "
                        + "(required order: EffectScope ancestor chain -> Registry -> PluginState).");
                }
            }
        }

        held.Add((rank, gate));
        return new Held(gate);
#else
        return default;
#endif
    }

    /// <summary>断言当前线程未在 scope 锁链内执行不受信任的插件代码。</summary>
    public static void AssertPluginCodeAllowed()
    {
#if DEBUG
        if (IsHolding(LockRank.Scope))
        {
            throw new InvalidOperationException(
                "Cordis plugin code must run outside the EffectScope hierarchy lock.");
        }
#endif
    }

#if DEBUG
    private static bool IsScopeAncestor(object ancestor, object descendant)
    {
        // 单测中的任意 object 锁没有 scope 拓扑，保留原有等级检查。
        if (ancestor is not EffectScope parent || descendant is not EffectScope child)
        {
            return true;
        }

        // #1223 复审 #35：血缘取创建期不可变的祖先身份，不读会被并发 DisposeCoreAsync
        // 清空的 RuntimeParent（详见 EffectScope.IsLexicalSelfOrAncestorOf）。
        return parent.IsLexicalSelfOrAncestorOf(child);
    }
#endif

    /// <summary>当前线程是否持有给定等级的任意锁（仅 DEBUG 有意义；Release 恒为 false）。</summary>
    public static bool IsHolding(LockRank rank)
    {
#if DEBUG
        if (s_held is not { } held)
        {
            return false;
        }

        foreach (var entry in held)
        {
            if (entry.Rank == rank)
            {
                return true;
            }
        }
#endif
        return false;
    }

    /// <summary>一次持锁记录；dispose 时从线程本地栈移除（LIFO，容忍乱序）。</summary>
    internal readonly struct Held : IDisposable
    {
#if DEBUG
        private readonly object? _gate;

        public Held(object gate) => _gate = gate;
#endif

        /// <summary>移除对应的持锁记录。</summary>
        public void Dispose()
        {
#if DEBUG
            if (_gate is null || s_held is not { } held)
            {
                return;
            }

            for (var index = held.Count - 1; index >= 0; index--)
            {
                if (ReferenceEquals(held[index].Gate, _gate))
                {
                    held.RemoveAt(index);
                    return;
                }
            }
#endif
        }
    }
}
