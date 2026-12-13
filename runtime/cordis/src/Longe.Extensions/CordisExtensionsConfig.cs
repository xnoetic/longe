using System.ComponentModel.DataAnnotations;
using Cordis;

namespace Longe.Extensions;

/// <summary>
/// <c>cordis-extensions</c> 行的组合配置（K56/dsh #5409：上游
/// cordis-host-runner <c>Config</c> 的 <c>clientInspectTimeoutMs</c>，
/// 默认 10000ms）。
/// </summary>
public sealed record CordisExtensionsConfig
{
    /// <summary>只挂只读检查工具，不装配动态包管理、源码查看与执行能力。</summary>
    public bool InspectOnly { get; init; }

    /// <summary>Client inspect 应答时限默认值（ms）。</summary>
    public const int DefaultClientInspectTimeoutMs = 10_000;

    /// <summary>Client 应答有界时限（ms）；超时 settle 为 provider-error。</summary>
    [Range(1, int.MaxValue)]
    public VolatileRef<int> ClientInspectTimeoutMs { get; init; }
        = VolatileRef<int>.Create(DefaultClientInspectTimeoutMs);
}
