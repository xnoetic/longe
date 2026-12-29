using System.Text;

namespace Longe.Agent.Core;

// D-111 · R-9 · R-10 · #299 · #300 · #301.
// Pure, host-independent context budget, dynamic per-request max_tokens, bounded single-step
// overflow compaction recovery, and budgeted recent-tail retention.
// Mirrors Formal.ContextBudget 1-to-1.

public sealed record ContextBudgetEvaluation(
    int DeclaredCeiling,
    int OutputFloor,
    int SafetyMargin,
    int FixedHeadroom,
    int EffectiveMaxInput,
    bool Fits,
    int EffectiveMaxTokens,
    bool WasClamped);

public enum OverflowCode
{
    CapacityNoOutput,
    TruncatedMaxTokens,
    Other
}

public enum OverflowDecision
{
    RecoverOnce,
    Stop
}

public readonly record struct RetainRow(int Tokens, bool SafeSplitBefore);

public static class ContextBudgetCore
{
    public const int MaxDeclaredOutputCap = 65_536;
    public const int OutputFloorCap = 2_048;
    public const int SafetyMarginCap = 4_096;
    public const int FixedHeadroomCap = 16_384;
    public const int MaxRetainBudgetTokens = 32_768;
    public const string OverflowCompactRetryCode = "OVERFLOW_COMPACT_RETRY";

    // Formal.ContextBudget.declaredCeiling
    public static int DeclaredCeiling(int capacity, int declaredMaxOutput)
    {
        if (capacity <= 0) return 0;
        var decl = Math.Max(0, declaredMaxOutput);
        return Math.Max(1, Math.Min(decl, Math.Min(MaxDeclaredOutputCap, capacity)));
    }

    // Formal.ContextBudget.outputFloor
    public static int OutputFloor(int capacity, int declaredMaxOutput)
    {
        if (capacity <= 0) return 0;
        var o = DeclaredCeiling(capacity, declaredMaxOutput);
        return Math.Min(o, Math.Min(OutputFloorCap, Math.Max(1, capacity / 4)));
    }

    // Formal.ContextBudget.safetyMargin
    public static int SafetyMargin(int capacity) =>
        capacity <= 0 ? 0 : Math.Min(SafetyMarginCap, capacity / 20);

    // Formal.ContextBudget.fixedHeadroom
    public static int FixedHeadroom(int capacity, int declaredMaxOutput)
    {
        if (capacity <= 0) return 0;
        var floorPlusMargin = (long)OutputFloor(capacity, declaredMaxOutput) + SafetyMargin(capacity);
        var quarter = (long)(capacity / 4);
        return (int)Math.Min(FixedHeadroomCap, Math.Max(floorPlusMargin, quarter));
    }

    // Formal.ContextBudget.effectiveMaxInput
    public static int EffectiveMaxInput(int capacity, int declaredMaxOutput)
    {
        if (capacity <= 0) return 0;
        var ninetyPercent = (long)capacity * 9L / 10L;
        var minusHeadroom = Math.Max(0L, (long)capacity - FixedHeadroom(capacity, declaredMaxOutput));
        return (int)Math.Min(ninetyPercent, minusHeadroom);
    }

    // D-111 (#299), R-10. Formal.ContextBudget.evaluateBudget
    public static ContextBudgetEvaluation EvaluateBudget(int capacity, int declaredMaxOutput, int estimatedInput)
    {
        if (capacity <= 0)
            return new(0, 0, 0, 0, 0, false, 0, false);

        var o = DeclaredCeiling(capacity, declaredMaxOutput);
        var floor = OutputFloor(capacity, declaredMaxOutput);
        var margin = SafetyMargin(capacity);
        var headroom = FixedHeadroom(capacity, declaredMaxOutput);
        var maxIn = EffectiveMaxInput(capacity, declaredMaxOutput);

        var fits = estimatedInput >= 0 &&
            estimatedInput <= maxIn &&
            (long)estimatedInput + margin + floor <= capacity;
        var eff = fits
            ? (int)Math.Min(o, (long)capacity - estimatedInput - margin)
            : 0;
        var clamped = fits && eff < o;

        return new(o, floor, margin, headroom, maxIn, fits, eff, clamped);
    }

    // Unified helper across TaskDriver, ProviderHub, and ModelGroups:
    // dynamic provider routes use EvaluateBudget; legacy fixed-reserve models (W13 GoModel,
    // PracticeModel, test doubles) keep exact fixed-reserve behavior.
    public static ContextBudgetEvaluation EvaluateProfile(
        int capacity, int reserve, int maxInput, bool dynamicOutputCeiling, int estimatedInput)
    {
        if (dynamicOutputCeiling)
            return EvaluateBudget(capacity, reserve, estimatedInput);

        if (capacity <= 0)
            return new(0, 0, 0, 0, 0, false, 0, false);

        var clampedReserve = Math.Max(0, reserve);
        var effMaxIn = Math.Min(Math.Max(0, maxInput), Math.Max(0, capacity - clampedReserve));
        var fits = estimatedInput >= 0 &&
            estimatedInput <= maxInput &&
            (long)estimatedInput + reserve <= capacity;
        return new(
            DeclaredCeiling: clampedReserve,
            OutputFloor: clampedReserve,
            SafetyMargin: 0,
            FixedHeadroom: clampedReserve,
            EffectiveMaxInput: effMaxIn,
            Fits: fits,
            EffectiveMaxTokens: fits ? clampedReserve : 0,
            WasClamped: false);
    }

    public static int EffectiveMaxInputOfProfile(int capacity, int reserve, int maxInput, bool dynamicOutputCeiling)
    {
        if (dynamicOutputCeiling)
            return EffectiveMaxInput(capacity, reserve);
        return capacity > 0 ? Math.Min(maxInput, Math.Max(0, capacity - reserve)) : maxInput;
    }

    // D-111 (#300), R-9. Formal.ContextBudget.overflowEntryAllowed
    public static bool OverflowEntryAllowed(OverflowCode code, bool wasClamped, bool settled) => code switch
    {
        OverflowCode.CapacityNoOutput => true,
        OverflowCode.TruncatedMaxTokens => wasClamped && settled,
        _ => false
    };

    // D-111 (#300), R-9. Formal.ContextBudget.decideOverflowRecovery
    public static OverflowDecision DecideOverflowRecovery(
        OverflowCode code,
        bool wasClamped,
        bool settled,
        bool alreadyRecovered,
        bool allowRetry,
        bool underRetryBudget,
        bool allowsAutomatic,
        bool cancelled,
        bool revoked,
        bool coldRecovery,
        bool hasSafeBoundary,
        bool compactionSaved,
        bool postCompactionFits)
    {
        if (OverflowEntryAllowed(code, wasClamped, settled) &&
            !alreadyRecovered &&
            allowRetry &&
            underRetryBudget &&
            allowsAutomatic &&
            !cancelled &&
            !revoked &&
            !coldRecovery &&
            hasSafeBoundary &&
            compactionSaved &&
            postCompactionFits)
        {
            return OverflowDecision.RecoverOnce;
        }
        return OverflowDecision.Stop;
    }

    // D-111 (#301), R-10. Formal.ContextBudget.computeRetainBudgetTokens
    public static int ComputeRetainBudgetTokens(int effectiveMaxInput) =>
        effectiveMaxInput <= 0 ? 0 : (int)Math.Min((long)effectiveMaxInput * 16L / 100L, MaxRetainBudgetTokens);

    // D-111 (#301), R-10. Formal.ContextBudget.selectRetainedTailCount
    public static int SelectRetainedTailCount(IReadOnlyList<RetainRow> rows, int budgetTokens)
    {
        if (rows == null || rows.Count < 3) return 0;
        var n = rows.Count;
        var minSplitIdx = n - 2;
        if (budgetTokens <= 0)
            return rows[minSplitIdx].SafeSplitBefore ? 2 : 0;

        // Precompute suffix sums so scanning splitIdx from 1 .. n - 2 is O(n) and matches Lean 1-to-1.
        var suffixTokens = new long[n + 1];
        for (var i = n - 1; i >= 0; i--)
            suffixTokens[i] = suffixTokens[i + 1] + Math.Max(0, rows[i].Tokens);

        for (var splitIdx = 1; splitIdx <= minSplitIdx; splitIdx++)
        {
            if (rows[splitIdx].SafeSplitBefore && suffixTokens[splitIdx] <= budgetTokens)
                return n - splitIdx;
        }

        return rows[minSplitIdx].SafeSplitBefore ? 2 : 0;
    }

    // Deterministic UTF-8 token estimator matching GoModel.EstimateTokens (ASCII /3 + non-ASCII /2 + framing).
    public static int EstimateTextTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var bytes = Encoding.UTF8.GetBytes(text);
        int ascii = 0, nonAscii = 0;
        foreach (var b in bytes)
        {
            if (b < 0x80) ascii++;
            else nonAscii++;
        }
        return checked((ascii + 2) / 3 + (nonAscii + 1) / 2);
    }

    public static int EstimateRowTokens(string? text, int extraOverheadTokens = 0) =>
        checked(EstimateTextTokens(text) + 16 + Math.Max(0, extraOverheadTokens));
}
