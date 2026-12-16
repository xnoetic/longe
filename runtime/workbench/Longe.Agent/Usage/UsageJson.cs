using System.Globalization;
using System.Text.Json;

namespace Longe.Agent;

// D-41 / R-33. Ported from longe-legacy 7d9f6a6 (src/Longe.Usage.Providers/UsageJson.cs).
internal static class UsageJson
{
    internal static UsageException Protocol() => new("protocol", "平台未返回可用额度，或响应格式已变化。");

    internal static JsonElement At(this JsonElement value, string key)
    {
        if (!value.Has()) return default;
        if (value.ValueKind != JsonValueKind.Object) throw Protocol();
        return value.TryGetProperty(key, out var child) ? child : default;
    }

    internal static bool Has(this JsonElement value) => value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    internal static string? Text(this JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static bool IsTrue(this JsonElement value) => value.ValueKind == JsonValueKind.True;

    internal static IEnumerable<JsonElement> Items(this JsonElement value)
    {
        if (!value.Has()) return [];
        if (value.ValueKind != JsonValueKind.Array) throw Protocol();
        return value.EnumerateArray();
    }

    internal static decimal? Number(this JsonElement value)
    {
        if (!value.Has()) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return number;
        throw Protocol();
    }

    internal static decimal? Nonnegative(this JsonElement value)
    {
        var number = value.Number();
        if (number < 0) throw Protocol();
        return number;
    }

    internal static DateTimeOffset? Date(this JsonElement value, bool milliseconds = false)
    {
        if (!value.Has()) return null;
        if (value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)) return date;
        var number = value.Number();
        if (number is null) return null;
        try { return milliseconds ? DateTimeOffset.FromUnixTimeMilliseconds(checked((long)number)) : DateTimeOffset.FromUnixTimeSeconds(checked((long)number)); }
        catch (ArgumentOutOfRangeException) { throw Protocol(); }
        catch (OverflowException) { throw Protocol(); }
    }

    internal static decimal? Remaining(decimal? percent) => percent is null ? null : Math.Clamp(100 - percent.Value, 0, 100);

    internal static int? Minutes(decimal? number) => number is > 0 and <= int.MaxValue ? (int)number.Value : null;

    internal static UsageWindow Window(string id, string label, decimal? used, decimal? limit, string? unit = null, DateTimeOffset? reset = null, int? minutes = null, decimal? percent = null)
    {
        // 超额保留原数值，只有展示用比例收敛到 0..100。
        if (used < 0 || limit < 0) throw Protocol();
        decimal? remaining = percent is not null ? Remaining(percent) : limit is > 0 && used is not null ? used >= limit ? 0 : (1 - used.Value / limit.Value) * 100 : null;
        return new(id, label, remaining, used, limit, unit, reset, minutes);
    }

    internal static UsageReading Reading(List<UsageWindow> windows, List<UsageBalance>? balances = null, string? plan = null, string? label = null)
    {
        balances ??= [];
        if (windows.Count == 0 && balances.Count == 0) throw Protocol();
        return new(windows.ToArray(), balances.ToArray(), plan, label);
    }

    internal static string Secret(IReadOnlyDictionary<string, string> credentials, string id)
        => credentials.TryGetValue(id, out var value) && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)
            ? value.Trim()
            : throw new UsageException("bad-input", "请填写有效的平台凭据。");

    internal static string? Optional(IReadOnlyDictionary<string, string> credentials, string id)
        => credentials.TryGetValue(id, out var value) && !string.IsNullOrWhiteSpace(value) ? Secret(credentials, id) : null;
}
