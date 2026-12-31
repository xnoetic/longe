// D-108, R-9, #273. Host-independent turn degeneration guards:
//   1. RepeatedCallGuard  (LOOP_REPEATED_CALL)
//   2. ReasoningLoopGuard (LOOP_REASONING)
//   3. RunawayArgsGuard   (LOOP_TOOL_INPUT)
//
// Algorithms, thresholds and unit-normalization logic adapted from yetone/alma (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/repeatedToolCall.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/reasoningLoop.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/runaway-tool-input.ts

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Longe.Agent.Core;

public sealed record RepeatedCallHit(string ToolName, int ConsecutiveCount, int Threshold);

public sealed record ReasoningLoopHit(int Span, int Period, int Repeats);

public sealed record RunawayArgsHit(
    string SlotKey,
    string? ToolName,
    string RawUnit,
    string ReadableUnit,
    string QuotedUnit,
    int Window);

/// <summary>
/// R-9, D-108 (#273). Stops a turn when the model consecutively invokes the same tool with identical
/// canonical arguments and receives the same outcome (succeeded, exitCode, volatile-stripped output hash)
/// for Threshold times in a row. One instance spans an entire task, including post-checkpoint continuation.
/// Threshold cannot be lowered below 20 and cannot be disabled.
/// </summary>
public sealed class RepeatedCallGuard
{
    public const int DefaultThreshold = AgentGuardSettings.DefaultRepeatedCallThreshold;

    private static readonly JsonWriterOptions CompactWriter = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly HashSet<string> seenCallKeys = new(StringComparer.Ordinal);
    private string? lastSignature;
    private int runCount;

    public int Threshold { get; }
    public int CurrentRunCount => runCount;

    public RepeatedCallGuard(int threshold = DefaultThreshold)
    {
        Threshold = Math.Clamp(threshold, DefaultThreshold, AgentGuardSettings.MaxRepeatedCallThreshold);
    }

    public RepeatedCallHit? Observe(
        string callKey,
        string toolName,
        string? argumentsJson,
        bool succeeded,
        int? exitCode,
        string? outputForHash)
    {
        if (string.IsNullOrEmpty(callKey) || !seenCallKeys.Add(callKey))
            return null;

        var signature = BuildKey(toolName, argumentsJson, succeeded, exitCode, outputForHash);
        if (string.Equals(signature, lastSignature, StringComparison.Ordinal))
        {
            runCount++;
        }
        else
        {
            lastSignature = signature;
            runCount = 1;
        }

        return runCount >= Threshold ? new RepeatedCallHit(toolName, runCount, Threshold) : null;
    }

    public static string BuildKey(
        string toolName,
        string? argumentsJson,
        bool succeeded,
        int? exitCode,
        string? outputForHash)
    {
        var canonicalArgs = CanonicalizeArguments(argumentsJson);
        var outputHash = ComputeOutputHash(outputForHash);
        var exitPart = exitCode.HasValue ? exitCode.Value.ToString(CultureInfo.InvariantCulture) : "-";
        return string.Concat(toolName, "\0", canonicalArgs, "\0", succeeded ? "ok" : "err", "\0", exitPart, "\0", outputHash);
    }

    public static string CanonicalizeArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return "{}";
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson, new JsonDocumentOptions { MaxDepth = 32 });
            return WriteCanonicalJson(doc.RootElement, stripVolatileKeys: false);
        }
        catch (JsonException)
        {
            return argumentsJson.Trim();
        }
    }

    /// <summary>
    /// Computes a SHA-256 digest of the tool outcome without retaining raw output text.
    /// For JSON objects, volatile timing/timestamp fields (*Ms, *At, duration, elapsed, timestamp) are stripped first.
    /// </summary>
    public static string ComputeOutputHash(string? output)
    {
        if (string.IsNullOrEmpty(output))
            return "empty";

        var trimmed = output.Trim();
        string normalized = output;
        if (trimmed.Length > 0 && (trimmed[0] == '{' || trimmed[0] == '['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 32 });
                normalized = WriteCanonicalJson(doc.RootElement, stripVolatileKeys: true);
            }
            catch (JsonException)
            {
                normalized = output;
            }
        }

        var bytes = Encoding.UTF8.GetBytes(normalized);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static bool IsVolatileKey(string name) =>
        name.EndsWith("Ms", StringComparison.Ordinal) ||
        name.EndsWith("At", StringComparison.Ordinal) ||
        string.Equals(name, "duration", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "elapsed", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "timestamp", StringComparison.OrdinalIgnoreCase);

    private static string WriteCanonicalJson(JsonElement element, bool stripVolatileKeys)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, CompactWriter))
        {
            WriteCanonicalElement(writer, element, stripVolatileKeys);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteCanonicalElement(Utf8JsonWriter writer, JsonElement element, bool stripVolatileKeys)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var props = new List<JsonProperty>();
                foreach (var prop in element.EnumerateObject())
                {
                    if (stripVolatileKeys && IsVolatileKey(prop.Name))
                        continue;
                    props.Add(prop);
                }
                props.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                foreach (var prop in props)
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalElement(writer, prop.Value, stripVolatileKeys);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonicalElement(writer, item, stripVolatileKeys);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}

/// <summary>
/// R-9, D-108 (#273). Detects verbatim repetition loops inside streaming model reasoning.
/// Only exact repetition (>= MinSpan chars and >= 4 copies inside the tail window) triggers;
/// paraphrased thinking that circles back in different words is never flagged.
/// Threshold cannot be lowered below 4000 and cannot be disabled.
/// </summary>
public sealed class ReasoningLoopGuard
{
    public const int DefaultWindow = 32 * 1024;
    public const int NeedleLength = 200;
    public const int DefaultMinSpan = AgentGuardSettings.DefaultReasoningLoopMinSpan;
    public const int MinRepeats = 4;
    public const int CheckEvery = 512;

    private readonly StringBuilder tail = new();
    private int uncheckedChars;

    public int MinSpan { get; }
    public int Window { get; }

    public ReasoningLoopGuard(int minSpan = DefaultMinSpan)
    {
        MinSpan = Math.Clamp(minSpan, DefaultMinSpan, AgentGuardSettings.MaxReasoningLoopMinSpan);
        Window = Math.Max(DefaultWindow, MinSpan * 2);
    }

    public ReasoningLoopHit? Append(string? delta)
    {
        if (string.IsNullOrEmpty(delta))
            return null;

        tail.Append(delta);
        if (tail.Length > Window * 2)
            tail.Remove(0, tail.Length - Window);

        uncheckedChars += delta.Length;
        if (tail.Length < MinSpan || uncheckedChars < CheckEvery)
            return null;

        uncheckedChars = 0;
        return Detect(tail.ToString(), MinSpan, Window);
    }

    public static ReasoningLoopHit? Detect(string text, int minSpan = DefaultMinSpan, int? window = null)
    {
        var effMinSpan = Math.Clamp(minSpan, DefaultMinSpan, AgentGuardSettings.MaxReasoningLoopMinSpan);
        var effWindow = Math.Max(DefaultWindow, window ?? Math.Max(DefaultWindow, effMinSpan * 2));

        if (string.IsNullOrEmpty(text) || text.Length < effMinSpan)
            return null;

        var s = text.AsSpan(Math.Max(0, text.Length - effWindow));
        var n = s.Length;
        if (!s[..^1].Contains(s[^NeedleLength..], StringComparison.Ordinal))
            return null;

        // The closest needle match can be inside one copy. Compute the KMP prefix
        // function backwards to find each suffix's shortest period in linear time.
        var prefix = System.Buffers.ArrayPool<int>.Shared.Rent(n);
        try
        {
            prefix[0] = 0;
            var longest = 0;
            for (var i = 1; i < n; i++)
            {
                var matched = prefix[i - 1];
                var current = s[n - 1 - i];
                while (matched > 0 && current != s[n - 1 - matched])
                    matched = prefix[matched - 1];
                if (current == s[n - 1 - matched])
                    matched++;
                prefix[i] = matched;
                var span = i + 1;
                var period = span - matched;
                if (span >= effMinSpan && span / period >= MinRepeats)
                    longest = span;
            }
            if (longest == 0)
                return null;
            var unit = longest - prefix[longest - 1];
            return new ReasoningLoopHit(longest, unit, longest / unit);
        }
        finally
        {
            System.Buffers.ArrayPool<int>.Shared.Return(prefix);
        }
    }
}

/// <summary>
/// R-9, D-108 (#273). Detects a tool call whose streaming arguments degenerate into one short unit
/// (length &lt;= 256) repeated uninterrupted across the entire trailing Window (default 16 KiB).
/// Legitimate repeated content below Window is never affected.
/// Window cannot be lowered below 16384 and cannot be disabled.
/// </summary>
public sealed class RunawayArgsGuard
{
    public const int DefaultWindow = AgentGuardSettings.DefaultRunawayArgsWindow;
    public const int MaxPeriod = 256;
    public const int CheckEvery = 1024;
    private const int MaxDisplayUnitChars = 40;

    private sealed class SlotState
    {
        public string? ToolName;
        public readonly StringBuilder Buffer = new();
        public int Unchecked;
    }

    private readonly Dictionary<string, SlotState> slots = new(StringComparer.Ordinal);

    public int Window { get; }

    public RunawayArgsGuard(int window = DefaultWindow)
    {
        Window = Math.Clamp(window, DefaultWindow, AgentGuardSettings.MaxRunawayArgsWindow);
    }

    public RunawayArgsHit? Append(string slotKey, string? toolName, string? delta)
    {
        if (string.IsNullOrEmpty(slotKey) || string.IsNullOrEmpty(delta))
            return null;

        if (!slots.TryGetValue(slotKey, out var state))
            slots[slotKey] = state = new SlotState();

        if (!string.IsNullOrEmpty(toolName))
            state.ToolName = toolName;

        state.Buffer.Append(delta);
        if (state.Buffer.Length > Window * 2)
            state.Buffer.Remove(0, state.Buffer.Length - Window);

        state.Unchecked += delta.Length;
        if (state.Buffer.Length < Window || state.Unchecked < CheckEvery)
            return null;

        state.Unchecked = 0;
        var raw = FindRepeatingUnit(state.Buffer.ToString(), Window);
        if (raw == null)
            return null;

        var readable = ReadableUnit(raw);
        var quoted = QuoteUnit(readable);
        return new RunawayArgsHit(slotKey, state.ToolName, raw, readable, quoted, Window);
    }

    public void CloseSlot(string slotKey)
    {
        if (!string.IsNullOrEmpty(slotKey))
            slots.Remove(slotKey);
    }

    public static string? FindRepeatingUnit(string text, int window = DefaultWindow)
    {
        var effWindow = Math.Clamp(window, DefaultWindow, AgentGuardSettings.MaxRunawayArgsWindow);
        if (string.IsNullOrEmpty(text) || text.Length < effWindow)
            return null;

        ReadOnlySpan<char> s = text.AsSpan(text.Length - effWindow, effWindow);
        for (var p = 1; p <= MaxPeriod; p++)
        {
            var match = true;
            for (var i = p; i < s.Length; i++)
            {
                if (s[i] != s[i - p])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return new string(s.Slice(s.Length - p, p));
        }
        return null;
    }

    /// <summary>
    /// Rotates a repeating unit so it starts cleanly after whitespace or punctuation (e.g. "e tim" -> "time ").
    /// </summary>
    public static string ReadableUnit(string unit)
    {
        if (string.IsNullOrEmpty(unit))
            return unit;

        if (TryRotate(unit, static c => char.IsWhiteSpace(c), out var afterSpace))
            return afterSpace;
        if (TryRotate(unit, static c => char.IsWhiteSpace(c) || IsBreakPunctuation(c), out var afterPunct))
            return afterPunct;
        return unit;
    }

    /// <summary>Returns a short, JSON-quoted/escaped representation of the repeating unit for UI/logs.</summary>
    public static string QuoteUnit(string unit)
    {
        if (unit.Length > MaxDisplayUnitChars)
        {
            var cut = MaxDisplayUnitChars;
            if (cut > 0 && char.IsHighSurrogate(unit[cut - 1]))
                cut--;
            unit = unit.Substring(0, cut) + "…";
        }
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(unit.Length + 8);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStringValue(unit);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static bool TryRotate(string unit, Func<char, bool> isBreak, out string rotated)
    {
        var len = unit.Length;
        for (var k = 0; k < len; k++)
        {
            var first = unit[k];
            var last = unit[(k + len - 1) % len];
            if (!isBreak(first) && isBreak(last))
            {
                rotated = k == 0 ? unit : string.Concat(unit.AsSpan(k), unit.AsSpan(0, k));
                return true;
            }
        }
        rotated = unit;
        return false;
    }

    private static bool IsBreakPunctuation(char c) =>
        c is '.' or ',' or ';' or ':' or '!' or '?' or '(' or ')' or '[' or ']' or '{' or '}' or '"' or '\'' or '`';
}
