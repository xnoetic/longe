using Longe.Agent.Core;

namespace Longe.Agent.Core.Tests;

// D-111 · R-9 · R-10 · #299 · #300 · #301.
public sealed class ContextBudgetCoreTests
{
    [Fact]
    public void EvaluateBudget_UnknownOrNegativeCapacityOrInputNeverFits()
    {
        foreach (var cap in new[] { -100, 0 })
        {
            var r = ContextBudgetCore.EvaluateBudget(cap, 16_384, 0);
            Assert.False(r.Fits);
            Assert.Equal(0, r.EffectiveMaxTokens);
            Assert.False(r.WasClamped);
            Assert.Equal(0, r.EffectiveMaxInput);
        }

        var negIn = ContextBudgetCore.EvaluateBudget(128_000, 64_000, -1);
        Assert.False(negIn.Fits);
        Assert.Equal(0, negIn.EffectiveMaxTokens);
        Assert.False(negIn.WasClamped);
    }

    [Fact]
    public void EvaluateBudget_DynamicClampingRemovesHalfWindowCutAndPreservesAnthropicThinkingFloor()
    {
        // 128k window, 64k declared output: old W/2 formula wasted 64k; D-111 unlocks 111,616 tokens.
        var mid = ContextBudgetCore.EvaluateBudget(128_000, 64_000, 90_000);
        Assert.Equal(64_000, mid.DeclaredCeiling);
        Assert.Equal(2_048, mid.OutputFloor);
        Assert.Equal(4_096, mid.SafetyMargin);
        Assert.Equal(16_384, mid.FixedHeadroom);
        Assert.Equal(111_616, mid.EffectiveMaxInput);
        Assert.True(mid.Fits);
        Assert.Equal(128_000 - 90_000 - 4_096, mid.EffectiveMaxTokens);
        Assert.True(mid.WasClamped);

        // At exact hard line, effectiveMaxTokens >= outputFloor (2048), so Anthropic thinking budget (eff - 1024) >= 1024.
        var atMax = ContextBudgetCore.EvaluateBudget(128_000, 64_000, 111_616);
        Assert.True(atMax.Fits);
        Assert.True(atMax.EffectiveMaxTokens >= atMax.OutputFloor);
        Assert.True(atMax.EffectiveMaxTokens - 1_024 >= 1_024);
        Assert.True(atMax.WasClamped);

        var over = ContextBudgetCore.EvaluateBudget(128_000, 64_000, 111_617);
        Assert.False(over.Fits);
        Assert.Equal(0, over.EffectiveMaxTokens);
        Assert.False(over.WasClamped);

        // 200k window, 64k declared output: 90% = 180,000 < 200,000 - 16,384 = 183,616.
        var claude = ContextBudgetCore.EvaluateBudget(200_000, 64_000, 100_000);
        Assert.Equal(180_000, claude.EffectiveMaxInput);
        Assert.True(claude.Fits);
        Assert.Equal(64_000, claude.EffectiveMaxTokens);
        Assert.False(claude.WasClamped);

        // Large 1M+ window does not overflow int arithmetic.
        var giant = ContextBudgetCore.EvaluateBudget(1_000_000_000, 256_000, 500_000_000);
        Assert.True(giant.Fits);
        Assert.Equal(65_536, giant.DeclaredCeiling);
        Assert.Equal(65_536, giant.EffectiveMaxTokens);
        Assert.False(giant.WasClamped);
    }

    [Fact]
    public void EvaluateProfile_SeparatesDynamicRoutesFromFixedLegacyModels()
    {
        var fixedFit = ContextBudgetCore.EvaluateProfile(10_000, 2_000, 8_000, dynamicOutputCeiling: false, 7_500);
        Assert.True(fixedFit.Fits);
        Assert.Equal(2_000, fixedFit.EffectiveMaxTokens);
        Assert.False(fixedFit.WasClamped);

        var fixedOver = ContextBudgetCore.EvaluateProfile(10_000, 2_000, 8_000, dynamicOutputCeiling: false, 8_001);
        Assert.False(fixedOver.Fits);

        var dyn = ContextBudgetCore.EvaluateProfile(128_000, 64_000, 111_616, dynamicOutputCeiling: true, 100_000);
        Assert.True(dyn.Fits);
        Assert.Equal(23_904, dyn.EffectiveMaxTokens);
        Assert.True(dyn.WasClamped);
    }

    [Fact]
    public void DecideOverflowRecovery_EnforcesEntriesAndAllGuards()
    {
        Assert.Equal(OverflowDecision.RecoverOnce, ContextBudgetCore.DecideOverflowRecovery(
            OverflowCode.CapacityNoOutput, wasClamped: false, settled: false, alreadyRecovered: false,
            allowRetry: true, underRetryBudget: true, allowsAutomatic: true, cancelled: false,
            revoked: false, coldRecovery: false, hasSafeBoundary: true, compactionSaved: true, postCompactionFits: true));

        Assert.Equal(OverflowDecision.RecoverOnce, ContextBudgetCore.DecideOverflowRecovery(
            OverflowCode.TruncatedMaxTokens, wasClamped: true, settled: true, alreadyRecovered: false,
            allowRetry: true, underRetryBudget: true, allowsAutomatic: true, cancelled: false,
            revoked: false, coldRecovery: false, hasSafeBoundary: true, compactionSaved: true, postCompactionFits: true));

        // Unclamped truncation ALWAYS stops.
        Assert.Equal(OverflowDecision.Stop, ContextBudgetCore.DecideOverflowRecovery(
            OverflowCode.TruncatedMaxTokens, wasClamped: false, settled: true, alreadyRecovered: false,
            allowRetry: true, underRetryBudget: true, allowsAutomatic: true, cancelled: false,
            revoked: false, coldRecovery: false, hasSafeBoundary: true, compactionSaved: true, postCompactionFits: true));

        // Unsettled truncation (mid-stream cut) ALWAYS stops.
        Assert.Equal(OverflowDecision.Stop, ContextBudgetCore.DecideOverflowRecovery(
            OverflowCode.TruncatedMaxTokens, wasClamped: true, settled: false, alreadyRecovered: false,
            allowRetry: true, underRetryBudget: true, allowsAutomatic: true, cancelled: false,
            revoked: false, coldRecovery: false, hasSafeBoundary: true, compactionSaved: true, postCompactionFits: true));

        // Second overflow in same step ALWAYS stops.
        Assert.Equal(OverflowDecision.Stop, ContextBudgetCore.DecideOverflowRecovery(
            OverflowCode.CapacityNoOutput, wasClamped: false, settled: false, alreadyRecovered: true,
            allowRetry: true, underRetryBudget: true, allowsAutomatic: true, cancelled: false,
            revoked: false, coldRecovery: false, hasSafeBoundary: true, compactionSaved: true, postCompactionFits: true));

        // No saving or still unfit ALWAYS stops.
        Assert.Equal(OverflowDecision.Stop, ContextBudgetCore.DecideOverflowRecovery(
            OverflowCode.CapacityNoOutput, false, false, false, true, true, true, false, false, false, true, false, true));
        Assert.Equal(OverflowDecision.Stop, ContextBudgetCore.DecideOverflowRecovery(
            OverflowCode.CapacityNoOutput, false, false, false, true, true, true, false, false, false, true, true, false));
    }

    [Fact]
    public void RetainBudgetAndTailSelection_RespectsCapFallbackAndSafeBoundaries()
    {
        Assert.Equal(0, ContextBudgetCore.ComputeRetainBudgetTokens(0));
        Assert.Equal(0, ContextBudgetCore.ComputeRetainBudgetTokens(-10));
        Assert.Equal(17_858, ContextBudgetCore.ComputeRetainBudgetTokens(111_616));
        Assert.Equal(28_800, ContextBudgetCore.ComputeRetainBudgetTokens(180_000));
        Assert.Equal(32_768, ContextBudgetCore.ComputeRetainBudgetTokens(943_718));

        // Unknown window falls back to 2 if safe, 0 if unbalanced.
        var rows = new RetainRow[]
        {
            new(100, false), new(100, true), new(100, true),
            new(100, false), new(100, true), new(100, false)
        };
        Assert.Equal(2, ContextBudgetCore.SelectRetainedTailCount(rows, 0));

        // Within budget 400, skips unbalanced index 3, selects index 2 (400 tokens -> 4 rows retained).
        Assert.Equal(4, ContextBudgetCore.SelectRetainedTailCount(rows, 400));

        // If index 4 (min boundary) is unsafe and nothing earlier fits budget, returns 0 (never splits unbalanced boundary).
        var unsafeRows = new RetainRow[]
        {
            new(100, false), new(500, true), new(500, true),
            new(500, false), new(500, false), new(500, false)
        };
        Assert.Equal(0, ContextBudgetCore.SelectRetainedTailCount(unsafeRows, 200));
    }
}
