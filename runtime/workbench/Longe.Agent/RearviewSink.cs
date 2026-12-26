namespace Longe.Agent;

/// <summary>R-52 (#225). Honest three-state receipt mark forwarded to Host's RearviewLedger.</summary>
public enum RearviewMark
{
    Ok,
    Unknown,
    Failed
}

/// <summary>
/// R-51..R-55 (#225). Optional sink injected by Longe.Host into AgentDesk (mirrors IStorageGate).
/// Accepts only closed-vocabulary waypoint names and local correlation IDs; never prompts, text,
/// paths, tool arguments, stdout/stderr, stack traces, or user identity.
/// </summary>
public interface IRearviewSink
{
    string? Begin(string waypoint, string? sessionId = null, string? operationId = null);
    void Mark(string? trailId, string waypoint, RearviewMark mark);
    void Finish(string? trailId);
}

internal sealed class NullRearviewSink : IRearviewSink
{
    internal static readonly NullRearviewSink Instance = new();
    public string? Begin(string waypoint, string? sessionId = null, string? operationId = null) => null;
    public void Mark(string? trailId, string waypoint, RearviewMark mark) { }
    public void Finish(string? trailId) { }
}
