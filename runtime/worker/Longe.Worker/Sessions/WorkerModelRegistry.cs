using System.Collections.Concurrent;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;

namespace Longe.Worker.Sessions;

// D-88, R-7 §1, S-1, S-6, A-6.
// Logical model alias registry computing each alias's effective egress sensitivity strictly from
// the minimum across all backing concrete sources via WorkerTaintPolicy.ComputeAliasEffectiveLevel.
// PR 4 Control Plane builds tenant-scoped pool management directly on top of this contract.

public sealed record ResolvedModelAlias(
    string AliasId,
    string DisplayName,
    SensitivityLevel EffectiveMaxSensitivity,
    int EffectiveMaxInputBytes,
    IReadOnlyList<ModelAliasSource> Sources);

public interface IWorkerModelRegistry
{
    ResolvedModelAlias? Resolve(string aliasId);
    IReadOnlyList<ResolvedModelAlias> ListAliases();
    void RegisterAlias(LogicalModelAlias alias);
}

public sealed class WorkerModelRegistry : IWorkerModelRegistry
{
    public const string DefaultInternalAlias = "internal-default";
    public const string DefaultStandardCloudAlias = "standard-cloud";
    public const string DefaultExternalAlias = "external-cloud";

    private readonly ConcurrentDictionary<string, LogicalModelAlias> aliases = new(StringComparer.Ordinal);

    public WorkerModelRegistry()
    {
        RegisterAlias(new LogicalModelAlias(
            AliasId: DefaultInternalAlias,
            DisplayName: "企业内部模型（最高密级允许）",
            Sources:
            [
                new ModelAliasSource("internal-pool", "internal-model-v1", EgressTrustLevel.InternalOnly, EffectiveMaxInputBytes: 128 * 1024)
            ]));

        RegisterAlias(new LogicalModelAlias(
            AliasId: DefaultStandardCloudAlias,
            DisplayName: "标准云模型（Internal 及以下）",
            Sources:
            [
                new ModelAliasSource("cloud-pool", "standard-cloud-v1", EgressTrustLevel.StandardCloud, EffectiveMaxInputBytes: 64 * 1024)
            ]));

        RegisterAlias(new LogicalModelAlias(
            AliasId: DefaultExternalAlias,
            DisplayName: "外部云/BYOK 模型（仅 Public）",
            Sources:
            [
                new ModelAliasSource("external-pool", "external-cloud-v1", EgressTrustLevel.ExternalByok, EffectiveMaxInputBytes: 64 * 1024)
            ]));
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
            Sources: alias.Sources);
    }
}
