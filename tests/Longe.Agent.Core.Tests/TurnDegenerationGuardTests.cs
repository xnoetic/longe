// D-108, R-9, #273. Host-independent unit tests and synthetic fault probes for turn degeneration guards:
// RepeatedCallGuard, ReasoningLoopGuard, and RunawayArgsGuard.
//
// Test vectors adapted from yetone/alma (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/repeatedToolCall.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/reasoningLoop.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/runaway-tool-input.ts

using System.Text;
using Longe.Agent.Core;

namespace Longe.Agent.Core.Tests;

public sealed class TurnDegenerationGuardTests
{
    [Fact]
    public void RepeatedCallGuard_HitsAtDefault20_WithCanonicalArgsAndVolatileFieldsStripped()
    {
        var guard = new RepeatedCallGuard();
        Assert.Equal(20, guard.Threshold);

        RepeatedCallHit? hit = null;
        for (var i = 1; i <= 20; i++)
        {
            // Alternate JSON key ordering and changing volatile timing fields (*Ms, *At, duration, timestamp).
            var args = i % 2 == 0
                ? "{\"command\":\"rm -f tmp.lock\",\"timeoutSeconds\":30}"
                : "{\"timeoutSeconds\":30, \"command\": \"rm -f tmp.lock\"}";
            var output = $"{{\"stdout\":\"ok\",\"durationMs\":{i * 17},\"finishedAt\":\"2026-12-26T10:00:{i:00}Z\",\"timestamp\":{1700000000 + i}}}";
            hit = guard.Observe($"step-{i}", "run_command", args, succeeded: true, exitCode: 0, outputForHash: output);
            if (i < 20)
                Assert.Null(hit);
        }

        Assert.NotNull(hit);
        Assert.Equal("run_command", hit!.ToolName);
        Assert.Equal(20, hit.ConsecutiveCount);
        Assert.Equal(20, hit.Threshold);
    }

    [Fact]
    public void RepeatedCallGuard_ResetsWhenOutputChanges_PollingExempt()
    {
        var guard = new RepeatedCallGuard();
        for (var i = 1; i <= 19; i++)
            Assert.Null(guard.Observe($"c-{i}", "run_command", "{\"command\":\"status\"}", true, 0, "pending"));

        // Polling sees a different output on step 20 -> resets streak instead of firing.
        Assert.Null(guard.Observe("c-20", "run_command", "{\"command\":\"status\"}", true, 0, "running 50%"));
        Assert.Equal(1, guard.CurrentRunCount);

        for (var i = 21; i <= 38; i++)
            Assert.Null(guard.Observe($"c-{i}", "run_command", "{\"command\":\"status\"}", true, 0, "running 50%"));

        // 20th consecutive identical "running 50%" finally triggers.
        var hit = guard.Observe("c-39", "run_command", "{\"command\":\"status\"}", true, 0, "running 50%");
        Assert.NotNull(hit);
        Assert.Equal(20, hit!.ConsecutiveCount);
    }

    [Fact]
    public void RepeatedCallGuard_DoesNotCountDistinctFailures()
    {
        var guard = new RepeatedCallGuard();
        for (var i = 1; i <= 30; i++)
        {
            var hit = guard.Observe($"f-{i}", "run_command", "{\"command\":\"dotnet test\"}", succeeded: false, exitCode: 1, outputForHash: $"error line {i}");
            Assert.Null(hit);
            Assert.Equal(1, guard.CurrentRunCount);
        }
    }

    [Fact]
    public void RepeatedCallGuard_HitsWhenSameFailureRepeats20Times()
    {
        var guard = new RepeatedCallGuard();
        RepeatedCallHit? hit = null;
        for (var i = 1; i <= 20; i++)
            hit = guard.Observe($"sf-{i}", "run_command", "{\"command\":\"bad\"}", succeeded: false, exitCode: 127, outputForHash: "command not found");

        Assert.NotNull(hit);
        Assert.Equal(20, hit!.ConsecutiveCount);
    }

    [Fact]
    public void RepeatedCallGuard_DeduplicatesCallKeyAndHashesWithoutRetainingBody()
    {
        var guard = new RepeatedCallGuard();
        const string secretBody = "SENSITIVE_BODY_MUST_NOT_STAY_IN_KEY";
        var key = RepeatedCallGuard.BuildKey("read_file", "{\"path\":\"a.txt\"}", true, null, secretBody);
        Assert.DoesNotContain(secretBody, key, StringComparison.Ordinal);

        Assert.Null(guard.Observe("dup", "read_file", "{\"path\":\"a.txt\"}", true, null, "same"));
        Assert.Null(guard.Observe("dup", "read_file", "{\"path\":\"a.txt\"}", true, null, "same"));
        Assert.Equal(1, guard.CurrentRunCount);
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(19)]
    public void DegenerationGuards_CannotBeLoweredBelowDefaultsOrDisabled(int lowered)
    {
        var repeated = new RepeatedCallGuard(lowered);
        Assert.Equal(AgentGuardSettings.DefaultRepeatedCallThreshold, repeated.Threshold);

        var reasoning = new ReasoningLoopGuard(lowered);
        Assert.Equal(AgentGuardSettings.DefaultReasoningLoopMinSpan, reasoning.MinSpan);

        var runaway = new RunawayArgsGuard(lowered);
        Assert.Equal(AgentGuardSettings.DefaultRunawayArgsWindow, runaway.Window);

        var norm = new AgentGuardSettings(lowered, lowered, lowered, 60, 60).Normalize();
        Assert.Equal(20, norm.RepeatedCallThreshold);
        Assert.Equal(4000, norm.ReasoningLoopMinSpan);
        Assert.Equal(16384, norm.RunawayArgsWindow);
        Assert.False(AgentGuardSettings.IsValid(lowered, 4000, 16384, 60, 60));
        Assert.False(AgentGuardSettings.IsValid(20, lowered, 16384, 60, 60));
        Assert.False(AgentGuardSettings.IsValid(20, 4000, lowered, 60, 60));
    }

    [Fact]
    public void DegenerationGuards_SupportRaisingThresholds()
    {
        var repeated = new RepeatedCallGuard(25);
        Assert.Equal(25, repeated.Threshold);
        for (var i = 1; i <= 24; i++)
            Assert.Null(repeated.Observe($"k-{i}", "read_file", "{\"path\":\"x\"}", true, null, "same"));
        Assert.NotNull(repeated.Observe("k-25", "read_file", "{\"path\":\"x\"}", true, null, "same"));

        var passage = string.Concat(Enumerable.Range(1, 12).Select(n =>
            $"Paragraph {n:00}: inspecting branch transition #{n} and checking state invariants carefully.\n")); // ~1056 chars with unique tail
        var fiveCopies = string.Concat(Enumerable.Repeat(passage, 5)); // ~5280 chars
        Assert.NotNull(ReasoningLoopGuard.Detect(fiveCopies, minSpan: 4000));
        Assert.Null(ReasoningLoopGuard.Detect(fiveCopies, minSpan: 6000));

        var sixteenK = string.Concat(Enumerable.Repeat("time ", 4000)); // 20000 chars
        Assert.NotNull(RunawayArgsGuard.FindRepeatingUnit(sixteenK, window: 16384));
        Assert.Null(RunawayArgsGuard.FindRepeatingUnit(sixteenK, window: 24576));
    }

    [Fact]
    public void ReasoningLoopGuard_DetectsVerbatimLoopStreamingAndStatic()
    {
        // Passage of ~436 chars repeated 12 times (~5232 chars >= 4000 + 512 check interval and >= 4 copies).
        var passage = "Wait, let me verify the exact edge case in the parser before modifying anything else. "
            + "If the offset exceeds the buffer boundary we should return an error immediately and keep the previous state intact. "
            + "Let me re-read lines 10 through 40 to confirm whether the caller holds the lock when invoking this routine. "
            + "Actually, let me double check that same invariant once more from the beginning of the function body so I do not miss a branch.\n";
        var full = "Normal prefix thinking about the problem.\n" + string.Concat(Enumerable.Repeat(passage, 12));

        var staticHit = ReasoningLoopGuard.Detect(full);
        Assert.NotNull(staticHit);
        Assert.True(staticHit!.Span >= 4000);
        Assert.True(staticHit.Repeats >= 4);

        var streamGuard = new ReasoningLoopGuard();
        ReasoningLoopHit? streamHit = null;
        for (var offset = 0; offset < full.Length && streamHit == null; offset += 64)
        {
            var chunk = full.Substring(offset, Math.Min(64, full.Length - offset));
            streamHit = streamGuard.Append(chunk);
        }
        Assert.NotNull(streamHit);

        // Short-period (< NeedleLength=200) verbatim loop must detect the true exact period.
        var shortUnit = "Checking the exact lock ordering invariant across every branch before writing code.\n"; // 84 chars < 200
        var shortLoop = string.Concat(Enumerable.Repeat(shortUnit, 60)); // 5040 chars
        var shortHit = ReasoningLoopGuard.Detect(shortLoop);
        Assert.NotNull(shortHit);
        Assert.Equal(shortUnit.Length, shortHit!.Period);
        Assert.Equal(shortLoop.Length, shortHit.Span);
    }

    [Fact]
    public void ReasoningLoopGuard_RepeatedSuffixWithinEachCopyDoesNotHideTheFullPeriod()
    {
        // D-108 (#273). A shorter match inside the final copy is not the full period.
        var unit = "A" + new string('b', 999);
        var text = string.Concat(Enumerable.Repeat(unit, 4));
        var hit = new ReasoningLoopGuard().Append(text);
        Assert.NotNull(hit);
        Assert.Equal(unit.Length, hit.Period);
        Assert.Equal(4, hit.Repeats);
        Assert.Null(ReasoningLoopGuard.Detect(text.Replace("bA", "bC", StringComparison.Ordinal)));
    }

    [Fact]
    public void ReasoningLoopGuard_DoesNotFlagParaphrasedThinkingOrFewerThan4Copies()
    {
        // Paraphrased thinking: circles back on the same idea in different words each iteration.
        var sb = new StringBuilder();
        for (var i = 0; i < 80; i++)
            sb.Append($"Step {i}: reconsidering approach #{i} with fresh wording and distinct detail token_{i * 37:x}.\n");
        Assert.Null(ReasoningLoopGuard.Detect(sb.ToString()));

        // Verbatim passage repeated only 3 times (even though total > 4000 chars -> requires >= 4 copies).
        var longPassage = new string('x', 1500) + "unique-end-marker\n";
        var threeCopies = longPassage + longPassage + longPassage;
        Assert.True(threeCopies.Length > 4000);
        Assert.Null(ReasoningLoopGuard.Detect(threeCopies));
    }

    [Fact]
    public void RunawayArgsGuard_Detects16KiBPeriodicTailAndFormatsReadableUnit()
    {
        var guard = new RunawayArgsGuard();
        var prefix = "{\"command\":\"python3 -c '";
        var unit = "time ";
        var payload = prefix + string.Concat(Enumerable.Repeat(unit, 4000)); // > 16 KiB

        RunawayArgsHit? hit = null;
        for (var offset = 0; offset < payload.Length && hit == null; offset += 128)
        {
            var chunk = payload.Substring(offset, Math.Min(128, payload.Length - offset));
            hit = guard.Append("0", "run_command", chunk);
        }

        Assert.NotNull(hit);
        Assert.Equal("run_command", hit!.ToolName);
        Assert.Equal("time ", hit.ReadableUnit);
        Assert.Equal("\"time \"", hit.QuotedUnit);
        Assert.Equal(16384, hit.Window);

        // Long unit > 40 chars is truncated with ellipsis and JSON-escaped.
        var longUnit = new string('a', 45) + "\n\t\"";
        var quoted = RunawayArgsGuard.QuoteUnit(longUnit);
        Assert.StartsWith("\"", quoted);
        Assert.EndsWith("\"", quoted);
        Assert.Contains("…", quoted);
    }

    [Fact]
    public void RunawayArgsGuard_DoesNotFlagLegitimateRepeatedTableUnder16KiB()
    {
        // 12 KiB of legitimate repeated markdown table rows (< 16 KiB window).
        var row = "| item | status | notes |\n";
        var table = string.Concat(Enumerable.Repeat(row, 450)); // ~11,250 chars < 16384
        Assert.True(table.Length > 10_000 && table.Length < 16384);
        Assert.Null(RunawayArgsGuard.FindRepeatingUnit(table));

        var guard = new RunawayArgsGuard();
        Assert.Null(guard.Append("0", "write_file", "{\"path\":\"table.md\",\"content\":\"" + table + "\"}"));
    }

    // #273 Synthetic Fault Probes: short-circuiting any of the three guards MUST turn the probe red.
    [Fact]
    public void SyntheticFaultProbes_ShortCircuitingAnyDegenerationGuardFailsProbe()
    {
        static bool RunRepeatedProbe(bool guardActive)
        {
            var guard = new RepeatedCallGuard();
            for (var i = 1; i <= 25; i++)
            {
                var hit = guardActive ? guard.Observe($"k{i}", "run_command", "{\"command\":\"rm x\"}", true, 0, "ok") : null;
                if (hit != null) return true;
            }
            return false;
        }

        static bool RunReasoningProbe(bool guardActive)
        {
            var unit = "Let me check this invariant again carefully before answering the user request in full detail.\n";
            var text = string.Concat(Enumerable.Repeat(unit, 60));
            return guardActive && ReasoningLoopGuard.Detect(text) != null;
        }

        static bool RunRunawayArgsProbe(bool guardActive)
        {
            var text = string.Concat(Enumerable.Repeat("time ", 4000));
            return guardActive && RunawayArgsGuard.FindRepeatingUnit(text) != null;
        }

        Assert.True(RunRepeatedProbe(guardActive: true));
        Assert.False(RunRepeatedProbe(guardActive: false));

        Assert.True(RunReasoningProbe(guardActive: true));
        Assert.False(RunReasoningProbe(guardActive: false));

        Assert.True(RunRunawayArgsProbe(guardActive: true));
        Assert.False(RunRunawayArgsProbe(guardActive: false));
    }
}
