using System.Security.Cryptography;

namespace Longe.Core;

// S-32 / R-17 / D-77. Ephemeral in-memory registry of open Longe shell windows (main + detached).
// Kept strictly separate from ViewRegistry so detached view counters stay 0 when all popups close,
// and never persisted to layout records.
public sealed record WindowPresenceCloseRequest(string? WindowId);
public sealed record WindowLeaveItem(string Kind, string Id, string Label, string Phase,
    string? Workspace = null, string? Detail = null, string? Task = null);
public sealed record WindowLeaveSummary(int WindowCount, bool IsLastWindow,
    WindowLeaveItem[] Running, WindowLeaveItem[] Pending, WindowLeaveItem[] Unresolved, bool HasMainWindow);

public sealed class WindowPresence
{
    private const int MaxTrackedWindows = 128;
    private readonly Lock sync = new();
    private readonly Dictionary<string, string> windows = new(StringComparer.Ordinal);

    public string Register(string kind = "main")
    {
        var normalized = kind is "main" or "detached" ? kind : "main";
        lock (sync)
        {
            if (windows.Count >= MaxTrackedWindows)
            {
                var oldest = windows.Keys.First();
                windows.Remove(oldest);
            }
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            windows.Add(id, normalized);
            return id;
        }
    }

    public int Close(string? windowId)
    {
        if (windowId is not { Length: 32 } || !windowId.All(char.IsAsciiHexDigitLower))
            return Count;
        lock (sync)
        {
            windows.Remove(windowId);
            return windows.Count;
        }
    }

    public int Count
    {
        get { lock (sync) return windows.Count; }
    }

    public (int Count, bool Last, bool HasMain) Snapshot(string? windowId)
    {
        lock (sync)
        {
            return (windows.Count, windows.Count == 0 || windows.Count == 1 &&
                windowId != null && windows.ContainsKey(windowId), windows.ContainsValue("main"));
        }
    }

}
