using System.Text.Json.Nodes;

namespace LongePlugins.AgentAcp;

internal enum AcpCompactActionKind
{
    None,
    SendCommand,
    RebuildSession
}

internal sealed record AcpCompactDecision(
    AcpCompactActionKind Kind,
    string? Command,
    long UsedTokens,
    long WindowTokens);

internal sealed record AcpMaintenanceTrace(
    string Action,
    string? Command,
    long UsedTokens,
    long WindowTokens,
    int ReplayedMessages,
    int DroppedMessages,
    int TrimmedToolOutputs,
    int ExcludedUnauthorized,
    bool ForgedUserBubble,
    string ReceiptKind);

/// <summary>
/// R-54 (#231). Tracks usage_update.used vs window size and triggers proactive compaction before the next
/// turn once used &gt;= window * 0.9. Prefers /compact or /compress when advertised; otherwise falls back to
/// controlled new-session rebuild with dual-budget replay from authorized history only. Never forges a
/// user message bubble in the Journal; emits honest adapter maintenance traces for capability receipts (#63).
/// </summary>
internal sealed class AcpCompactGuard
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AcpMaintenanceTrace> _traces = [];
    private long _used;
    private long _window;

    internal AcpCompactGuard(long defaultWindowTokens = 0)
    {
        _window = Math.Max(0, defaultWindowTokens);
    }

    internal long UsedTokens { get { lock (_gate) return _used; } }
    internal long WindowTokens { get { lock (_gate) return _window; } }
    internal AcpMaintenanceTrace[] Traces { get { lock (_gate) return [.. _traces]; } }

    internal void ObserveInitialize(JsonNode? initResult)
    {
        if (initResult is not JsonObject obj) return;
        if (obj["agentCapabilities"] is JsonObject caps)
            CollectCommands(caps["availableCommands"] ?? caps["commands"]);
        CollectCommands(obj["availableCommands"] ?? obj["commands"]);
    }

    internal void ObserveUpdate(string? kind, JsonObject? update)
    {
        if (update is null) return;
        lock (_gate)
        {
            if (string.Equals(kind, "usage_update", StringComparison.Ordinal))
            {
                if (TryGetLong(update["used"], out var used) && used >= 0) _used = used;
                if (TryGetLong(update["size"], out var size) && size > 0) _window = size;
            }
            else if (string.Equals(kind, "available_commands_update", StringComparison.Ordinal))
            {
                CollectCommandsLocked(update["availableCommands"] ?? update["commands"]);
            }
        }
    }

    internal void RecordUsage(long used, long window)
    {
        lock (_gate)
        {
            _used = Math.Max(0, used);
            if (window > 0) _window = window;
        }
    }

    internal void AdvertiseCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        lock (_gate) _commands.Add(command.Trim());
    }

    internal bool NeedsCompaction()
    {
        lock (_gate)
            return _window > 0 && _used * 10 >= _window * 9;
    }

    internal AcpCompactDecision Decide(bool preferRebuild = false)
    {
        lock (_gate)
        {
            if (_window <= 0 || _used * 10 < _window * 9)
                return new(AcpCompactActionKind.None, null, _used, _window);

            if (!preferRebuild)
            {
                if (_commands.Contains("/compact") || _commands.Contains("compact"))
                    return new(AcpCompactActionKind.SendCommand, "/compact", _used, _window);
                if (_commands.Contains("/compress") || _commands.Contains("compress"))
                    return new(AcpCompactActionKind.SendCommand, "/compress", _used, _window);
            }
            return new(AcpCompactActionKind.RebuildSession, null, _used, _window);
        }
    }

    internal AcpMaintenanceTrace RecordCommandExecuted(string command, long used, long window)
    {
        var trace = new AcpMaintenanceTrace(
            Action: "executor_compact",
            Command: command,
            UsedTokens: used,
            WindowTokens: window,
            ReplayedMessages: 0,
            DroppedMessages: 0,
            TrimmedToolOutputs: 0,
            ExcludedUnauthorized: 0,
            ForgedUserBubble: false,
            ReceiptKind: "capability_trace");
        lock (_gate)
        {
            _traces.Add(trace);
            // Wait for the next usage_update to confirm actual post-compact usage; clear trigger so we don't loop.
            _used = 0;
        }
        return trace;
    }

    internal AcpMaintenanceTrace RecordSessionRebuilt(AcpReplayOutcome replay, long used, long window)
    {
        var trace = new AcpMaintenanceTrace(
            Action: "session_rebuild_replay",
            Command: null,
            UsedTokens: used,
            WindowTokens: window,
            ReplayedMessages: replay.KeptMessages.Length,
            DroppedMessages: replay.DroppedMessages,
            TrimmedToolOutputs: replay.TrimmedToolOutputs,
            ExcludedUnauthorized: replay.ExcludedUnauthorized,
            ForgedUserBubble: false,
            ReceiptKind: "capability_trace");
        lock (_gate)
        {
            _traces.Add(trace);
            _used = replay.EstimatedTokens;
        }
        return trace;
    }

    internal static JsonObject ToStatusPayload(AcpMaintenanceTrace trace) => new()
    {
        ["sessionUpdate"] = "acp_maintenance",
        ["action"] = trace.Action,
        ["command"] = trace.Command,
        ["used"] = trace.UsedTokens,
        ["window"] = trace.WindowTokens,
        ["replayedMessages"] = trace.ReplayedMessages,
        ["droppedMessages"] = trace.DroppedMessages,
        ["trimmedToolOutputs"] = trace.TrimmedToolOutputs,
        ["excludedUnauthorized"] = trace.ExcludedUnauthorized,
        ["forgedUserBubble"] = false,
        ["receiptKind"] = trace.ReceiptKind,
    };

    private void CollectCommands(JsonNode? node)
    {
        lock (_gate) CollectCommandsLocked(node);
    }

    private void CollectCommandsLocked(JsonNode? node)
    {
        if (node is not JsonArray arr) return;
        foreach (var entry in arr)
        {
            var name = entry switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                JsonObject o when o["name"] is JsonValue nv && nv.TryGetValue<string>(out var ns) => ns,
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(name)) _commands.Add(name.Trim());
        }
    }

    private static bool TryGetLong(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue val) return false;
        if (val.TryGetValue<long>(out value)) return true;
        if (val.TryGetValue<int>(out var i)) { value = i; return true; }
        if (val.TryGetValue<double>(out var d) && !double.IsNaN(d) && !double.IsInfinity(d) && d >= 0)
        {
            value = (long)Math.Round(d);
            return true;
        }
        return false;
    }
}
