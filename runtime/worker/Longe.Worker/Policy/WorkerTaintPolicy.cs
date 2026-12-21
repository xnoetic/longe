using Longe.Agent.Core.Ports;

namespace Longe.Worker.Policy;

// D-88, D-90 Q3/Q4, R-3, R-7, R-12, S-6, A-6.
// Deterministic sensitivity watermark and egress gate matching `formal/Formal/WorkerTaint.lean` 1:1.

public static class WorkerTaintPolicy
{
    public static SensitivityLevel MaxLevel(SensitivityLevel a, SensitivityLevel b) =>
        (int)b <= (int)a ? a : b;

    public static SensitivityLevel MinLevel(SensitivityLevel a, SensitivityLevel b) =>
        (int)a <= (int)b ? a : b;

    /// <summary>
    /// Worker R-7 §2. Equivalent to <c>Formal.WorkerTaint.classifyToolOutput</c>.
    /// Missing or unrecognized runtime sensitivity tags fail closed to <see cref="SensitivityLevel.Secret"/>.
    /// </summary>
    public static SensitivityLevel ClassifyToolOutput(
        SensitivityLevel declaredDefault,
        SensitivityLevel? runtimeTag,
        bool tagValid)
    {
        if (!Enum.IsDefined(declaredDefault))
            return SensitivityLevel.Secret;

        if (tagValid && runtimeTag.HasValue && Enum.IsDefined(runtimeTag.Value))
            return MaxLevel(declaredDefault, runtimeTag.Value);

        return SensitivityLevel.Secret;
    }

    /// <summary>
    /// Worker R-7 §2. Convenience parser for raw string runtime sensitivity tags delegating to
    /// <see cref="ClassifyToolOutput"/>.
    /// </summary>
    public static SensitivityLevel ClassifyRawToolOutputTag(
        SensitivityLevel declaredDefault,
        string? rawRuntimeTag)
    {
        if (string.IsNullOrWhiteSpace(rawRuntimeTag))
            return ClassifyToolOutput(declaredDefault, null, tagValid: false);

        SensitivityLevel? parsed = rawRuntimeTag.Trim().ToLowerInvariant() switch
        {
            "public" or "l0public" or "l0_public" => SensitivityLevel.Public,
            "internal" or "l1internal" or "l1_internal" => SensitivityLevel.Internal,
            "confidential" or "l2confidential" or "l2_confidential" => SensitivityLevel.Confidential,
            "secret" or "restricted" or "l3secret" or "l3_secret" => SensitivityLevel.Secret,
            _ => null
        };

        return ClassifyToolOutput(declaredDefault, parsed, tagValid: parsed.HasValue);
    }

    /// <summary>Worker R-7 §3. Equivalent to <c>Formal.WorkerTaint.sessionIngest</c>.</summary>
    public static SensitivityLevel SessionIngest(SensitivityLevel current, SensitivityLevel incoming) =>
        MaxLevel(current, incoming);

    /// <summary>Worker R-7 §3. Equivalent to <c>Formal.WorkerTaint.ingestAll</c>.</summary>
    public static SensitivityLevel IngestAll(SensitivityLevel initial, IEnumerable<SensitivityLevel> items)
    {
        var acc = initial;
        foreach (var item in items)
            acc = SessionIngest(acc, item);
        return acc;
    }

    /// <summary>Worker R-7 §3. Equivalent to <c>Formal.WorkerTaint.turnStartLevel</c>.</summary>
    public static SensitivityLevel TurnStartLevel(
        SensitivityLevel sessionLevel,
        SensitivityLevel maxInjectedMemoryLevel,
        SensitivityLevel maxAttachmentLevel) =>
        MaxLevel(sessionLevel, MaxLevel(maxInjectedMemoryLevel, maxAttachmentLevel));

    /// <summary>Worker R-7 §3. Equivalent to <c>Formal.WorkerTaint.forkLevel</c>.</summary>
    public static SensitivityLevel ForkLevel(SensitivityLevel parentLevel) => parentLevel;

    /// <summary>Worker R-7 §3. Equivalent to <c>Formal.WorkerTaint.compactSummaryLevel</c>.</summary>
    public static SensitivityLevel CompactSummaryLevel(SensitivityLevel sessionLevel) => sessionLevel;

    /// <summary>Worker R-7 §3, R-3 §2. Equivalent to <c>Formal.WorkerTaint.savedMemoryLevel</c>.</summary>
    public static SensitivityLevel SavedMemoryLevel(SensitivityLevel sessionLevel) => sessionLevel;

    /// <summary>Worker R-7 §4. Equivalent to <c>Formal.WorkerTaint.memoryInjectable</c>.</summary>
    public static bool IsMemoryInjectable(
        SensitivityLevel memLevel,
        SensitivityLevel targetModelMaxLevel) =>
        (int)memLevel <= (int)targetModelMaxLevel;

    /// <summary>Worker R-7 §1. Equivalent to <c>Formal.WorkerTaint.aliasEffectiveLevel</c>.</summary>
    public static SensitivityLevel? ComputeAliasEffectiveLevel(IReadOnlyList<SensitivityLevel> sourceLevels)
    {
        ArgumentNullException.ThrowIfNull(sourceLevels);
        if (sourceLevels.Count == 0)
            return null;

        var acc = sourceLevels[0];
        for (var i = 1; i < sourceLevels.Count; i++)
            acc = MinLevel(acc, sourceLevels[i]);
        return acc;
    }

    /// <summary>Worker R-7 §4, R-12. Equivalent to <c>Formal.WorkerTaint.canEgress</c>.</summary>
    public static bool CanEgress(
        SensitivityLevel turnLevel,
        SensitivityLevel actualSourceMaxLevel,
        bool isExternalPersonalMcp)
    {
        var effectiveMax = isExternalPersonalMcp ? SensitivityLevel.Public : actualSourceMaxLevel;
        return (int)turnLevel <= (int)effectiveMax;
    }

    /// <summary>Worker R-3 §4, R-7, D-90 Q3. Equivalent to <c>Formal.WorkerTaint.canColdReview</c>.</summary>
    public static bool CanColdReview(
        SensitivityLevel sessionLevel,
        SensitivityLevel reviewModelMaxLevel) =>
        CanEgress(sessionLevel, reviewModelMaxLevel, isExternalPersonalMcp: false);
}
