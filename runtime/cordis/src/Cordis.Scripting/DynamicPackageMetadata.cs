namespace Cordis.Scripting;

/// <summary>动态包 authority 的完整只读版本投影；AgentId 只由产品调用方传入。</summary>
public sealed record DynamicPackageMetadata(string PluginId, string OwnerKey, string? AgentId,
    IReadOnlyList<int> Versions, int? CurrentVersion, int? NextVersion, string? RunId, bool Running);
