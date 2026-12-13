using Longe.Presets.Definitions;

namespace Longe.Extensions;

/// <summary>One root-composition plugin entry and its preset-provided third state.</summary>
public sealed record PluginInventoryEntry
{
    /// <summary>Gets the stable root row id.</summary>
    public required string EntryId { get; init; }

    /// <summary>Gets the exact catalog plugin name.</summary>
    public required string ModuleName { get; init; }

    /// <summary>Gets whether the root row itself is enabled.</summary>
    public bool Enabled { get; init; }

    /// <summary>Gets the live root fiber phase, or null for disabled rows.</summary>
    public string? Phase { get; init; }

    /// <summary>
    /// Gets preset ids that enable the same module while this root row is disabled.
    /// </summary>
    public IReadOnlyList<string> ProvidedBy { get; init; } = [];

    /// <summary>Gets whether this disabled root row is enabled through at least one preset.</summary>
    public bool PresetProvided => !Enabled && ProvidedBy.Count > 0;
}

/// <summary>Point-in-time root and optional per-preset plugin inventory.</summary>
public sealed record PluginInventorySnapshot
{
    /// <summary>Gets root composition entries in source order.</summary>
    public IReadOnlyList<PluginInventoryEntry> Entries { get; init; } = [];

    /// <summary>
    /// Gets per-preset compositions, or null when no preset engine is mounted in this deployment.
    /// </summary>
    public IReadOnlyList<PresetComposition>? AgentPresets { get; init; }
}

/// <summary>
/// 受保护行 <c>plugin-inventory</c> 发布的只读插件清单服务：根组合状态与可选 preset roster 的
/// 时点快照。实现每次直读权威来源，不缓存第二份生命周期真相。
/// </summary>
public interface IPluginInventory
{
    /// <summary>读取当前清单快照；组合管理面尚未挂载时失败而不是返回空清单。</summary>
    /// <param name="cancellation">读取取消。</param>
    /// <returns>根组合行与可选 per-preset 组合的时点快照。</returns>
    ValueTask<PluginInventorySnapshot> SnapshotAsync(CancellationToken cancellation = default);
}
