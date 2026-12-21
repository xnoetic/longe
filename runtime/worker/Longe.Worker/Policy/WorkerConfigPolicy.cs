namespace Longe.Worker.Policy;

// D-88, D-90 Q2, R-4, R-5, S-7, S-8, A-7, A-8, A-9.
// Deterministic configuration revision, in-flight text freeze, monotonic boundary tightening,
// and pre-publish fixed-header budget policy matching `formal/Formal/WorkerConfig.lean` 1:1.

/// <summary>Worker R-4 §3. Equivalent to <c>Formal.WorkerConfig.SubmitDecision</c>.</summary>
public enum WorkerSubmitDecision
{
    Accept = 0,
    RejectStaleCatalog = 1,
    RejectDigestMismatch = 2
}

/// <summary>
/// Worker R-4 §2, D-90 Q2. Equivalent to <c>Formal.WorkerConfig.BoundaryPolicy</c>.
/// "What is allowed" policy evaluated before every outbound model, tool, or cross-client operation.
/// </summary>
public sealed record WorkerBoundaryPolicy(
    bool ToolAllowed,
    bool ProviderEnabled,
    int SourceEgressCap,
    bool CrossClientSessionRead,
    bool PersonalMcpEnabled);

/// <summary>Worker R-4 §1–§2. Equivalent to <c>Formal.WorkerConfig.InFlightTurn</c>.</summary>
public sealed record WorkerInFlightTurn(
    long AcceptedTextRev,
    WorkerBoundaryPolicy AcceptedBoundary);

/// <summary>Worker R-4 §1–§2. Equivalent to <c>Formal.WorkerConfig.LiveConfig</c>.</summary>
public sealed record WorkerLiveConfig(
    long CurrentTextRev,
    WorkerBoundaryPolicy CurrentBoundary);

/// <summary>
/// Worker R-4, R-5, D-88, D-90 Q2. Pure deterministic config &amp; publish decisions matching
/// <c>Formal.WorkerConfig</c> in Lean verbatim.
/// </summary>
public static class WorkerConfigPolicy
{
    public const int DefaultMaxFixedHeaderBytes = 64 * 1024;

    /// <summary>
    /// Worker R-4 §3. Equivalent to <c>Formal.WorkerConfig.checkSubmit</c>.
    /// Rejects stale catalog revision first, then digest mismatch, otherwise accepts.
    /// </summary>
    public static WorkerSubmitDecision CheckSubmit(
        long submittedCatalogRev,
        long currentCatalogRev,
        bool digestMatch)
    {
        if (submittedCatalogRev != currentCatalogRev)
            return WorkerSubmitDecision.RejectStaleCatalog;
        if (!digestMatch)
            return WorkerSubmitDecision.RejectDigestMismatch;
        return WorkerSubmitDecision.Accept;
    }

    /// <summary>
    /// Worker R-4 §1. Equivalent to <c>Formal.WorkerConfig.effectiveTextRev</c>.
    /// In-flight turn prompt/skill text revision stays strictly frozen at acceptance revision.
    /// </summary>
    public static long EffectiveTextRev(WorkerInFlightTurn turn, WorkerLiveConfig live)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(live);
        return turn.AcceptedTextRev;
    }

    /// <summary>
    /// Worker R-4 §1. Convenience overload for scalar revision pairs matching <c>effectiveTextRev</c>.
    /// </summary>
    public static long EffectiveTextRev(long acceptedTextRev, long currentTextRev)
    {
        _ = currentTextRev;
        return acceptedTextRev;
    }

    /// <summary>
    /// Worker R-4 §2. Equivalent to <c>Formal.WorkerConfig.effectiveBoundary</c>.
    /// Effective boundary is always the pointwise stricter (meet) of accepted and live boundaries:
    /// tightening takes effect immediately while widening never expands an in-flight turn.
    /// </summary>
    public static WorkerBoundaryPolicy EffectiveBoundary(
        WorkerBoundaryPolicy accepted,
        WorkerBoundaryPolicy current)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        ArgumentNullException.ThrowIfNull(current);

        return new WorkerBoundaryPolicy(
            ToolAllowed: accepted.ToolAllowed && current.ToolAllowed,
            ProviderEnabled: accepted.ProviderEnabled && current.ProviderEnabled,
            SourceEgressCap: Math.Min(accepted.SourceEgressCap, current.SourceEgressCap),
            CrossClientSessionRead: accepted.CrossClientSessionRead && current.CrossClientSessionRead,
            PersonalMcpEnabled: accepted.PersonalMcpEnabled && current.PersonalMcpEnabled);
    }

    /// <summary>
    /// Worker R-5. Equivalent to <c>Formal.WorkerConfig.checkFixedHeaderBudget</c>.
    /// Fixed header (`layer0 + layer1 + alwaysOnSkills`) must be `<= maxFixedBytes` (default 64 KiB)
    /// and `<= 60%` of `effectiveMaxInputBytes` (reserving >= 40% for dialogue/tool outputs), with window > 0.
    /// </summary>
    public static bool CheckFixedHeaderBudget(
        long layer0Bytes,
        long layer1Bytes,
        long alwaysOnSkillBytes,
        long effectiveMaxInputBytes,
        long maxFixedBytes = DefaultMaxFixedHeaderBytes)
    {
        if (layer0Bytes < 0 || layer1Bytes < 0 || alwaysOnSkillBytes < 0 || maxFixedBytes < 0)
            return false;

        var total = (Int128)layer0Bytes + layer1Bytes + alwaysOnSkillBytes;
        return total <= maxFixedBytes &&
               total * 10 <= (Int128)effectiveMaxInputBytes * 6 &&
               effectiveMaxInputBytes > 0;
    }

    /// <summary>
    /// Worker R-5. Equivalent to <c>Formal.WorkerConfig.checkProfilePublish</c>.
    /// Rejects if the alias list is empty or if ANY alias's minimum input window cannot fit the fixed header.
    /// </summary>
    public static bool CheckProfilePublish(
        long fixedBytes,
        long maxFixedBytes,
        IReadOnlyList<long> aliasMinWindows)
    {
        ArgumentNullException.ThrowIfNull(aliasMinWindows);
        if (fixedBytes < 0 || maxFixedBytes < 0 || aliasMinWindows.Count == 0)
            return false;

        var fixed128 = (Int128)fixedBytes;
        for (var i = 0; i < aliasMinWindows.Count; i++)
        {
            var window = aliasMinWindows[i];
            if (window <= 0 || fixed128 > maxFixedBytes || fixed128 * 10 > (Int128)window * 6)
                return false;
        }

        return true;
    }
}
