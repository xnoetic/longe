namespace Longe.Agent.Core;

// D-108 (#273, #274). Runtime guard & stream watchdog configuration.
// Degeneration guard thresholds may only be raised (>= defaults) and can never be disabled.
public sealed record AgentGuardSettings(
    int RepeatedCallThreshold = AgentGuardSettings.DefaultRepeatedCallThreshold,
    int ReasoningLoopMinSpan = AgentGuardSettings.DefaultReasoningLoopMinSpan,
    int RunawayArgsWindow = AgentGuardSettings.DefaultRunawayArgsWindow,
    int StreamIdleTimeoutSeconds = AgentGuardSettings.DefaultStreamIdleTimeoutSeconds,
    int StreamAbsoluteTimeoutMinutes = AgentGuardSettings.DefaultStreamAbsoluteTimeoutMinutes)
{
    public const int DefaultRepeatedCallThreshold = 20;
    public const int MaxRepeatedCallThreshold = 200;

    public const int DefaultReasoningLoopMinSpan = 4000;
    public const int MaxReasoningLoopMinSpan = 32000;

    public const int DefaultRunawayArgsWindow = 16 * 1024;
    public const int MaxRunawayArgsWindow = 128 * 1024;

    public const int DefaultStreamIdleTimeoutSeconds = 60;
    public const int MinStreamIdleTimeoutSeconds = 15;
    public const int MaxStreamIdleTimeoutSeconds = 600;

    public const int DefaultStreamAbsoluteTimeoutMinutes = 60;
    public const int MinStreamAbsoluteTimeoutMinutes = 15;
    public const int MaxStreamAbsoluteTimeoutMinutes = 240;

    public const int ReasoningIdleMultiplier = 4;

    public static AgentGuardSettings Default { get; } = new();

    public AgentGuardSettings Normalize() => new(
        RepeatedCallThreshold: Math.Clamp(RepeatedCallThreshold, DefaultRepeatedCallThreshold, MaxRepeatedCallThreshold),
        ReasoningLoopMinSpan: Math.Clamp(ReasoningLoopMinSpan, DefaultReasoningLoopMinSpan, MaxReasoningLoopMinSpan),
        RunawayArgsWindow: Math.Clamp(RunawayArgsWindow, DefaultRunawayArgsWindow, MaxRunawayArgsWindow),
        StreamIdleTimeoutSeconds: Math.Clamp(StreamIdleTimeoutSeconds, MinStreamIdleTimeoutSeconds, MaxStreamIdleTimeoutSeconds),
        StreamAbsoluteTimeoutMinutes: Math.Clamp(StreamAbsoluteTimeoutMinutes, MinStreamAbsoluteTimeoutMinutes, MaxStreamAbsoluteTimeoutMinutes));

    public int EffectiveKeepaliveIdleSeconds
    {
        get
        {
            var baseSeconds = Normalize().StreamIdleTimeoutSeconds;
            return Math.Clamp(baseSeconds / 2, 10, Math.Max(10, baseSeconds - 5));
        }
    }

    public static bool IsValid(
        int repeatedCallThreshold,
        int reasoningLoopMinSpan,
        int runawayArgsWindow,
        int streamIdleTimeoutSeconds,
        int streamAbsoluteTimeoutMinutes) =>
        repeatedCallThreshold is >= DefaultRepeatedCallThreshold and <= MaxRepeatedCallThreshold &&
        reasoningLoopMinSpan is >= DefaultReasoningLoopMinSpan and <= MaxReasoningLoopMinSpan &&
        runawayArgsWindow is >= DefaultRunawayArgsWindow and <= MaxRunawayArgsWindow &&
        streamIdleTimeoutSeconds is >= MinStreamIdleTimeoutSeconds and <= MaxStreamIdleTimeoutSeconds &&
        streamAbsoluteTimeoutMinutes is >= MinStreamAbsoluteTimeoutMinutes and <= MaxStreamAbsoluteTimeoutMinutes;
}
