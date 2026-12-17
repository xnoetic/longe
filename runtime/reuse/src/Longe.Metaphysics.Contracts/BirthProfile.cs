namespace Longe.Metaphysics.Contracts;

/// <summary>输入日期所属历法；农历闰月另由 IsLeapMonth 表示。</summary>
public enum BirthCalendar
{
    /// <summary>公历。</summary>
    Gregorian,
    /// <summary>中国农历，采用版本描述符中冻结的历法。</summary>
    Lunar,
}

/// <summary>用户实际知道的时间精度，不允许通过补零提高精度。</summary>
public enum BirthPrecision
{
    /// <summary>仅知道日期，时柱不可计算。</summary>
    Day,
    /// <summary>精确到分钟。</summary>
    Minute,
    /// <summary>精确到秒。</summary>
    Second,
}

/// <summary>排盘使用的时钟；默认平太阳时必须提供经度。</summary>
public enum BirthClock
{
    /// <summary>UTC 加经度乘四分钟，不使用均时差。</summary>
    MeanSolar,
    /// <summary>显式选择输入时区的民用时。</summary>
    Civil,
}

/// <summary>
/// 私密输入，只在本地能力链和认证页面请求中使用；不得作为模型工具参数、事件或日志。
/// Hour 为 null 明确表示未知时辰。UtcOffsetMinutes 仅用于明确解决 DST 重叠，不能代替 IANA 时区。
/// </summary>
public sealed record BirthProfile(
    int Year,
    int Month,
    int Day,
    string TimeZone,
    BirthCalendar Calendar = BirthCalendar.Gregorian,
    bool IsLeapMonth = false,
    int? Hour = null,
    int Minute = 0,
    int Second = 0,
    BirthPrecision Precision = BirthPrecision.Day,
    decimal? Longitude = null,
    BirthClock Clock = BirthClock.MeanSolar,
    int? UtcOffsetMinutes = null)
{
    /// <summary>避免偶然插值输出出生资料；JSON 仍是受保护请求的明确传输边界。</summary>
    public override string ToString() => "BirthProfile { redacted }";
}

/// <summary>私密规范化结果；未知时辰时不伪造瞬间或太阳时。DateTime 均为无 offset 的当地时钟。</summary>
public sealed record NormalizedBirthProfile(
    BirthProfile Original,
    DateOnly GregorianDate,
    string CanonicalTimeZone,
    DateTime? LocalDateTime,
    DateTimeOffset? Instant,
    DateTime? EffectiveDateTime,
    int? UtcOffsetMinutes)
{
    /// <summary>禁止通过默认 record 格式泄露出生资料。</summary>
    public override string ToString() => "NormalizedBirthProfile { redacted }";
}
