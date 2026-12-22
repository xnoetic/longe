using System.Collections.Concurrent;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;

namespace Longe.Worker.Sessions;

// D-88, R-7 §1, S-1, S-6, A-6.
// Logical model alias registry computing each alias's effective egress sensitivity strictly from
// the minimum across all backing concrete sources via WorkerTaintPolicy.ComputeAliasEffectiveLevel.
// PR 4 Control Plane builds tenant-scoped pool management directly on top of this contract.
// The aliases here all lead to the deployment-wide endpoint, so none claims more trust than the deployment vouches for.

public sealed record ResolvedModelAlias(
    string AliasId,
    string DisplayName,
    SensitivityLevel EffectiveMaxSensitivity,
    int EffectiveMaxInputBytes,
    IReadOnlyList<ModelAliasSource> Sources)
{
    /// <summary>R-4 §2: Trust of each usable source by its id, as resolved now; frozen when a turn is accepted.</summary>
    public required IReadOnlyDictionary<string, EgressTrustLevel> UsableSourceTrust { get; init; }
}

public interface IWorkerModelRegistry
{
    ResolvedModelAlias? Resolve(string aliasId);
    IReadOnlyList<ResolvedModelAlias> ListAliases();
    void RegisterAlias(LogicalModelAlias alias);
}

public sealed class WorkerModelRegistry(EgressTrustLevel globalTrustLevel = EgressTrustLevel.ExternalByok) : IWorkerModelRegistry
{
    public const string DefaultInternalAlias = "internal-default";
    public const string DefaultStandardCloudAlias = "standard-cloud";
    public const string DefaultExternalAlias = "external-cloud";

    private readonly ConcurrentDictionary<string, LogicalModelAlias> aliases = new(StringComparer.Ordinal)
    {
        [DefaultInternalAlias] = BuiltIn(DefaultInternalAlias, "企业内部模型", "最高密级允许", "internal-pool", "internal-model-v1", EgressTrustLevel.InternalOnly, 128 * 1024, globalTrustLevel),
        [DefaultStandardCloudAlias] = BuiltIn(DefaultStandardCloudAlias, "标准云模型", "Internal 及以下", "cloud-pool", "standard-cloud-v1", EgressTrustLevel.StandardCloud, 64 * 1024, globalTrustLevel),
        [DefaultExternalAlias] = BuiltIn(DefaultExternalAlias, "外部云/BYOK 模型", "仅 Public", "external-pool", "external-cloud-v1", EgressTrustLevel.ExternalByok, 64 * 1024, globalTrustLevel)
    };

    private static LogicalModelAlias BuiltIn(
        string aliasId, string name, string trustNote, string providerId, string modelId, EgressTrustLevel trust, int maxInputBytes, EgressTrustLevel cap)
    {
        // R-7 §1: The label may not promise more than the endpoint behind it.
        var effective = (EgressTrustLevel)Math.Min((int)trust, (int)cap);
        return new LogicalModelAlias(
            aliasId,
            effective == trust ? $"{name}（{trustNote}）" : name,
            [new ModelAliasSource(providerId, modelId, effective, EffectiveMaxInputBytes: maxInputBytes)]);
    }

    public void RegisterAlias(LogicalModelAlias alias)
    {
        ArgumentNullException.ThrowIfNull(alias);
        if (string.IsNullOrWhiteSpace(alias.AliasId))
            throw new ArgumentException("AliasId required.", nameof(alias));
        aliases[alias.AliasId] = alias;
    }

    public ResolvedModelAlias? Resolve(string aliasId)
    {
        if (string.IsNullOrWhiteSpace(aliasId))
            aliasId = DefaultInternalAlias;

        return aliases.TryGetValue(aliasId, out var alias) ? ToResolved(alias) : null;
    }

    public IReadOnlyList<ResolvedModelAlias> ListAliases() =>
        aliases.Values
            .OrderBy(a => a.AliasId, StringComparer.Ordinal)
            .Select(ToResolved)
            .ToArray();

    private static ResolvedModelAlias ToResolved(LogicalModelAlias alias)
    {
        // R-7 §1: Alias effective sensitivity is ALWAYS computed by taking the minimum across all backing sources.
        var sourceSensLevels = alias.Sources
            .Where(s => s.Enabled)
            .Select(s => SensitivityPolicy.MaxAllowedSensitivityFor(s.EgressTrust))
            .ToArray();

        var effectiveMax = WorkerTaintPolicy.ComputeAliasEffectiveLevel(sourceSensLevels) ?? SensitivityLevel.Public;
        var minWindow = alias.Sources.Where(s => s.Enabled).Select(s => s.EffectiveMaxInputBytes).DefaultIfEmpty(0).Min();

        return new ResolvedModelAlias(
            AliasId: alias.AliasId,
            DisplayName: alias.DisplayName,
            EffectiveMaxSensitivity: effectiveMax,
            EffectiveMaxInputBytes: minWindow,
            Sources: alias.Sources)
        {
            UsableSourceTrust = alias.Sources
                .Where(s => s.Enabled)
                .GroupBy(s => s.ModelId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Min(s => s.EgressTrust), StringComparer.Ordinal)
        };
    }
}
