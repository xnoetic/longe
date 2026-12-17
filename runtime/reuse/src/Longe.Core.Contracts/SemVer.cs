using System.Globalization;

namespace Longe.Core;

/// <summary>
/// 语义化版本 2.0（SemVer 2.0）的不可变值：主/次/修订三段数值，外加可选 prerelease 与 build 元数据。
/// 作为 plugin-package-v1 与未来 Wasm package-v1 的共享词汇（frozen digest / strict schema /
/// durable identity 家族里的 durable version identity）。
/// </summary>
/// <param name="Major">主版本号（非负）。</param>
/// <param name="Minor">次版本号（非负）。</param>
/// <param name="Patch">修订号（非负）。</param>
/// <param name="PreRelease">可选 prerelease 段（点分标识符，去掉前导 '-'），无则为 <c>null</c>。</param>
/// <param name="Build">可选 build 元数据（点分标识符，去掉前导 '+'），不参与比较，无则为 <c>null</c>。</param>
public readonly record struct SemVer(int Major, int Minor, int Patch, string? PreRelease, string? Build)
    : IComparable<SemVer>
{
    /// <summary>严格解析 SemVer 2.0：拒绝前导零（<c>1.02</c>）、<c>v</c> 前缀、缺段、空白与非法标识符。</summary>
    /// <param name="text">待解析文本。</param>
    /// <param name="version">解析成功时的版本值。</param>
    /// <returns>解析成功返回 <c>true</c>；失败返回 <c>false</c>（fail closed 由调用方负责抛错）。</returns>
    public static bool TryParse(string? text, out SemVer version)
    {
        version = default;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var core = text;
        string? build = null;
        var plus = core.IndexOf('+');
        if (plus >= 0)
        {
            build = core[(plus + 1)..];
            core = core[..plus];
            if (!IsValidDotSeparatedIdentifiers(build, numericMayHaveLeadingZero: true))
            {
                return false;
            }
        }

        string? pre = null;
        var dash = core.IndexOf('-');
        if (dash >= 0)
        {
            pre = core[(dash + 1)..];
            core = core[..dash];
            if (!IsValidDotSeparatedIdentifiers(pre, numericMayHaveLeadingZero: false))
            {
                return false;
            }
        }

        var parts = core.Split('.');
        if (parts.Length != 3
            || !TryParseNumeric(parts[0], out var major)
            || !TryParseNumeric(parts[1], out var minor)
            || !TryParseNumeric(parts[2], out var patch))
        {
            return false;
        }

        version = new SemVer(major, minor, patch, pre, build);
        return true;
    }

    /// <summary>严格解析 SemVer 2.0，失败即抛。</summary>
    /// <param name="text">待解析文本。</param>
    /// <returns>解析出的版本值。</returns>
    /// <exception cref="FormatException">文本不是合法 SemVer 2.0。</exception>
    public static SemVer Parse(string text)
        => TryParse(text, out var version)
            ? version
            : throw new FormatException($"'{text}' is not a valid SemVer 2.0 version.");

    /// <summary>
    /// SemVer 优先级比较：忽略 build 元数据；数值段逐段比较；有无 prerelease 时“无” &gt; “有”；
    /// prerelease 段逐段比较，数值标识符 &lt; 字母标识符，纯数值按数值比较，段数少的短前缀更小。
    /// </summary>
    /// <param name="other">被比较版本。</param>
    /// <returns>负/零/正，语义同 <see cref="IComparable{T}.CompareTo"/>。</returns>
    public int CompareTo(SemVer other)
    {
        var byMajor = Major.CompareTo(other.Major);
        if (byMajor != 0)
        {
            return byMajor;
        }

        var byMinor = Minor.CompareTo(other.Minor);
        if (byMinor != 0)
        {
            return byMinor;
        }

        var byPatch = Patch.CompareTo(other.Patch);
        if (byPatch != 0)
        {
            return byPatch;
        }

        return ComparePreRelease(PreRelease, other.PreRelease);
    }

    /// <summary>规范化字符串：<c>major.minor.patch[-pre][+build]</c>。</summary>
    /// <returns>规范化文本。</returns>
    public override string ToString()
    {
        var core = $"{Major}.{Minor}.{Patch}";
        if (PreRelease is not null)
        {
            core += "-" + PreRelease;
        }

        if (Build is not null)
        {
            core += "+" + Build;
        }

        return core;
    }

    private static int ComparePreRelease(string? left, string? right)
    {
        if (left is null && right is null)
        {
            return 0;
        }

        // 无 prerelease 的版本优先级更高。
        if (left is null)
        {
            return 1;
        }

        if (right is null)
        {
            return -1;
        }

        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var shared = Math.Min(leftParts.Length, rightParts.Length);
        for (var i = 0; i < shared; i++)
        {
            var cmp = CompareIdentifier(leftParts[i], rightParts[i]);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static int CompareIdentifier(string left, string right)
    {
        var leftNumeric = IsNumericIdentifier(left);
        var rightNumeric = IsNumericIdentifier(right);
        if (leftNumeric && rightNumeric)
        {
            // 纯数值标识符按数值比较（SemVer 保证无前导零，可安全无溢出比较长度+序）。
            if (left.Length != right.Length)
            {
                return left.Length.CompareTo(right.Length);
            }

            return string.CompareOrdinal(left, right);
        }

        // 数值标识符优先级低于字母数字标识符。
        if (leftNumeric)
        {
            return -1;
        }

        if (rightNumeric)
        {
            return 1;
        }

        return string.CompareOrdinal(left, right);
    }

    private static bool TryParseNumeric(string segment, out int value)
    {
        value = 0;
        if (segment.Length == 0)
        {
            return false;
        }

        // 拒绝前导零（'0' 本身合法；'01'、'1.02' 非法）。
        if (segment.Length > 1 && segment[0] == '0')
        {
            return false;
        }

        foreach (var ch in segment)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsValidDotSeparatedIdentifiers(string text, bool numericMayHaveLeadingZero)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var identifier in text.Split('.'))
        {
            if (identifier.Length == 0)
            {
                return false;
            }

            var allDigits = true;
            foreach (var ch in identifier)
            {
                var isAlphanumericOrHyphen = ch is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-';
                if (!isAlphanumericOrHyphen)
                {
                    return false;
                }

                if (ch is < '0' or > '9')
                {
                    allDigits = false;
                }
            }

            // prerelease 的纯数值标识符不得含前导零；build 元数据不限制。
            if (allDigits && !numericMayHaveLeadingZero && identifier.Length > 1 && identifier[0] == '0')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsNumericIdentifier(string identifier)
    {
        foreach (var ch in identifier)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return identifier.Length > 0;
    }
}

/// <summary>
/// SemVer 版本范围（plugin-package-v1 的 ABI 约束语法子集）。支持：
/// 精确 <c>1.2.3</c>、caret <c>^1.2.3</c>、tilde <c>~1.2.3</c>，以及空格分隔的比较链
/// <c>&gt;=0.1.0 &lt;0.2.0</c>（运算符 <c>&gt;= &gt; &lt;= &lt; =</c>）。范围比较忽略 prerelease/build。
/// </summary>
public sealed class SemVerRange
{
    private readonly IReadOnlyList<Comparator> _comparators;

    private SemVerRange(IReadOnlyList<Comparator> comparators, string text)
    {
        _comparators = comparators;
        Text = text;
    }

    /// <summary>范围的原始文本（规范化保留输入书写）。</summary>
    public string Text { get; }

    /// <summary>解析范围表达式。</summary>
    /// <param name="text">范围文本。</param>
    /// <param name="range">解析成功时的范围。</param>
    /// <returns>成功返回 <c>true</c>；语法非法返回 <c>false</c>（fail closed 由调用方抛错）。</returns>
    public static bool TryParse(string? text, out SemVerRange? range)
    {
        range = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var comparators = new List<Comparator>();

        // caret / tilde 是单 token 表达式，不能与比较链混用。
        if (trimmed[0] is '^' or '~')
        {
            if (trimmed.IndexOf(' ') >= 0)
            {
                return false;
            }

            if (!SemVer.TryParse(trimmed[1..], out var anchor))
            {
                return false;
            }

            comparators.AddRange(trimmed[0] == '^' ? CaretComparators(anchor) : TildeComparators(anchor));
            range = new SemVerRange(comparators, trimmed);
            return true;
        }

        var tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (!TryParseComparator(token, out var comparator))
            {
                return false;
            }

            comparators.Add(comparator);
        }

        if (comparators.Count == 0)
        {
            return false;
        }

        range = new SemVerRange(comparators, trimmed);
        return true;
    }

    /// <summary>解析范围表达式，失败即抛。</summary>
    /// <param name="text">范围文本。</param>
    /// <returns>解析出的范围。</returns>
    /// <exception cref="FormatException">文本不是合法范围表达式。</exception>
    public static SemVerRange Parse(string text)
        => TryParse(text, out var range) && range is not null
            ? range
            : throw new FormatException($"'{text}' is not a valid SemVer range.");

    /// <summary>判断给定版本是否落在范围内（所有 comparator 均满足，忽略 prerelease/build）。</summary>
    /// <param name="version">待判定版本。</param>
    /// <returns>命中范围返回 <c>true</c>。</returns>
    public bool Contains(SemVer version)
    {
        foreach (var comparator in _comparators)
        {
            if (!comparator.Matches(version))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Text;

    private static IReadOnlyList<Comparator> CaretComparators(SemVer anchor)
    {
        // caret：主版本 >0 锁 major；主=0 时锁 minor+patch（^0.2.3 ⇒ >=0.2.3 <0.3.0，^0.0.3 ⇒ 精确）。
        // int.MaxValue 分量的 +1 上界无法表示为 SemVer：按 caret 数学语义省略上界
        // comparator（开放上界 ≡ >=anchor），unchecked 加法溢出成负版本会让整个
        // 范围空转，连锚点自身都失配。
        if (anchor.Major > 0)
        {
            return anchor.Major == int.MaxValue
                ? [new Comparator(Operator.GreaterOrEqual, anchor)]
                :
                [
                    new Comparator(Operator.GreaterOrEqual, anchor),
                    new Comparator(Operator.Less, new SemVer(anchor.Major + 1, 0, 0, null, null)),
                ];
        }

        if (anchor.Minor > 0)
        {
            return anchor.Minor == int.MaxValue
                ? [new Comparator(Operator.GreaterOrEqual, anchor)]
                :
                [
                    new Comparator(Operator.GreaterOrEqual, anchor),
                    new Comparator(Operator.Less, new SemVer(0, anchor.Minor + 1, 0, null, null)),
                ];
        }

        return anchor.Patch == int.MaxValue
            ? [new Comparator(Operator.GreaterOrEqual, anchor)]
            :
            [
                new Comparator(Operator.GreaterOrEqual, anchor),
                new Comparator(Operator.Less, new SemVer(0, 0, anchor.Patch + 1, null, null)),
            ];
    }

    private static IReadOnlyList<Comparator> TildeComparators(SemVer anchor)
    {
        // tilde：锁 minor，允许 patch 抬升（~1.2.3 ⇒ >=1.2.3 <1.3.0）；
        // minor 为 int.MaxValue 时同样省略上界。
        return anchor.Minor == int.MaxValue
            ? [new Comparator(Operator.GreaterOrEqual, anchor)]
            :
            [
                new Comparator(Operator.GreaterOrEqual, anchor),
                new Comparator(Operator.Less, new SemVer(anchor.Major, anchor.Minor + 1, 0, null, null)),
            ];
    }

    private static bool TryParseComparator(string token, out Comparator comparator)
    {
        comparator = default!;
        var op = Operator.Equal;
        var rest = token;
        if (token.StartsWith(">=", StringComparison.Ordinal))
        {
            op = Operator.GreaterOrEqual;
            rest = token[2..];
        }
        else if (token.StartsWith("<=", StringComparison.Ordinal))
        {
            op = Operator.LessOrEqual;
            rest = token[2..];
        }
        else if (token.StartsWith(">", StringComparison.Ordinal))
        {
            op = Operator.Greater;
            rest = token[1..];
        }
        else if (token.StartsWith("<", StringComparison.Ordinal))
        {
            op = Operator.Less;
            rest = token[1..];
        }
        else if (token.StartsWith("=", StringComparison.Ordinal))
        {
            op = Operator.Equal;
            rest = token[1..];
        }

        if (!SemVer.TryParse(rest, out var version))
        {
            return false;
        }

        comparator = new Comparator(op, version);
        return true;
    }

    private enum Operator
    {
        Equal,
        Greater,
        GreaterOrEqual,
        Less,
        LessOrEqual,
    }

    private readonly struct Comparator(Operator @operator, SemVer version)
    {
        public bool Matches(SemVer candidate)
        {
            // 范围比较按文档语义忽略 prerelease/build：只比 major/minor/patch。
            // CompareTo 在 core 相等时会进入 ComparePreRelease——若用它，
            // "<2.0.0" 会容纳 2.0.0-alpha（ABI 上限 fail-open），">=1.0.0" 又会
            // 排除 1.0.0-alpha（同 tuple fail-closed），两个方向都与声明矛盾。
            var cmp = candidate.Major.CompareTo(version.Major);
            if (cmp == 0)
            {
                cmp = candidate.Minor.CompareTo(version.Minor);
            }

            if (cmp == 0)
            {
                cmp = candidate.Patch.CompareTo(version.Patch);
            }
            return @operator switch
            {
                Operator.Equal => cmp == 0,
                Operator.Greater => cmp > 0,
                Operator.GreaterOrEqual => cmp >= 0,
                Operator.Less => cmp < 0,
                Operator.LessOrEqual => cmp <= 0,
                _ => false,
            };
        }
    }
}
