using System.Runtime.CompilerServices;
using Longe.Core;

namespace Longe.PtcRuntime;

/// <summary>per-Agent 的工具呈现模式。</summary>
public enum ToolPresentation
{
    /// <summary>只以原生 tool schema 暴露。</summary>
    Native,

    /// <summary>只通过 <c>run_code</c> 的 PTC typed SDK 暴露。</summary>
    Ptc,
}

/// <summary>绑定在单个 <see cref="AgentPipelineScope"/> 上的工具呈现策略快照。</summary>
/// <param name="Presentation">选定的工具呈现模式。</param>
public sealed record PtcToolPresentationPolicy(ToolPresentation Presentation);

/// <summary>
/// 按 <see cref="AgentPipelineScope"/> 宿主引用键控的工具呈现策略注册表，供
/// <c>scoped-tool-guidance</c> 与 <c>ptc-runtime-tools</c> 在 Default ALC 共享。
/// </summary>
public static class PtcToolPresentationPolicies
{
    private sealed class Box(PtcToolPresentationPolicy policy)
    {
        public PtcToolPresentationPolicy Policy { get; } = policy;
    }

    /// <summary>
    /// 按宿主 <see cref="AgentPipelineScope"/> 实例弱引用键控，不持有插件 ALC 引用。
    /// </summary>
    private static readonly ConditionalWeakTable<AgentPipelineScope, Box> Policies = new();

    /// <summary>在指定 <see cref="AgentPipelineScope"/> 上注册呈现策略。</summary>
    /// <param name="scope">目标 Agent pipeline 作用域。</param>
    /// <param name="presentation">工具呈现模式。</param>
    /// <returns>用于撤销该策略注册的句柄。</returns>
    public static IDisposable Register(AgentPipelineScope scope, ToolPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!Enum.IsDefined(presentation))
        {
            throw new ArgumentOutOfRangeException(nameof(presentation), presentation, "Unknown tool presentation.");
        }

        var box = new Box(new PtcToolPresentationPolicy(presentation));
        Policies.Add(scope, box);
        return new Registration(scope, box);
    }

    /// <summary>沿 <paramref name="scope"/> 的父链向上解析首个已注册的工具呈现策略。</summary>
    /// <param name="scope">起始 Agent pipeline 作用域。</param>
    /// <returns>命中的策略；未注册时返回 <see langword="null"/>。</returns>
    public static PtcToolPresentationPolicy? Resolve(AgentPipelineScope? scope)
    {
        for (var current = scope; current is not null; current = current.Parent)
        {
            if (Policies.TryGetValue(current, out var box))
            {
                return box.Policy;
            }
        }

        return null;
    }

    private sealed class Registration(AgentPipelineScope scope, Box box) : IDisposable
    {
        private AgentPipelineScope? _scope = scope;

        public void Dispose()
        {
            var owned = Interlocked.Exchange(ref _scope, null);
            if (owned is not null
                && Policies.TryGetValue(owned, out var current)
                && ReferenceEquals(current, box))
            {
                Policies.Remove(owned);
            }
        }
    }
}
