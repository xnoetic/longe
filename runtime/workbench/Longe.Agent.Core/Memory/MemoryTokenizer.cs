using System.Text;
using System.Text.RegularExpressions;

namespace Longe.Agent.Core.Memory;

// M11, D-102 (3A), Memory R-5 §1, S-6, A-9 (#210).
// Zero-dependency bilingual Chinese/English + code-identifier tokenizer.
// Splits ASCII words, snake_case/camelCase/kebab-case identifiers, and emits both CJK unigrams
// and adjacent CJK bigrams so Chinese phrases & technical identifiers match accurately offline.

public static class MemoryTokenizer
{
    private static readonly HashSet<char> CjkStopChars =
    [
        '的', '了', '是', '在', '有', '和', '也', '就', '都', '不', '这', '那', '我', '你', '他', '她', '它',
        '吧', '吗', '呢', '啊', '哦', '嗯', '好', '行', '可', '按', '说', '来', '把', '给', '让', '先', '别',
        '一', '种', '面', '个', '管', '再', '还', '很', '太', '要', '会', '能',
        '到', '得', '着', '过', '去', '对', '没', '么', '什', '怎', '请', '谢'
    ];

    private static readonly HashSet<string> CjkStopBigrams = new(StringComparer.Ordinal)
    {
        "好的", "可以", "继续", "这样", "那样", "不用", "不要", "一下", "上面", "下面", "这个", "那个",
        "一种", "换一", "发我", "按你", "说的", "就行", "行吧", "好吧", "没问", "谢谢", "收到",
        "明白", "知道", "了解", "试试", "看看", "改吧", "来吧", "管这", "先不", "理一"
    };

    private static readonly HashSet<string> AsciiStopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "is", "are", "was", "were", "be", "to", "of", "in", "on", "at", "for", "with",
        "and", "or", "but", "not", "this", "that", "it", "its", "my", "your", "we", "you", "i",
        "ok", "okay", "yes", "no", "sure", "continue", "go", "ahead", "please", "thanks", "thx", "hi", "hello",
        "do", "does", "did", "can", "could", "will", "would", "should", "just", "now", "then", "here", "there"
    };

    // "没问题" alone acknowledges a reply, while "问题" can be a business
    // keyword. Match only complete acknowledgements or purely deictic follow-ups,
    // leaving document indexing and requests containing a subject untouched.
    private const string Acknowledgement =
        @"好[的吧]?|可以|行吧?|继续|谢谢[你您]?|没问题|收到|明白了?|知道了?|了解了?|嗯+";
    private const string DeicticTarget = @"(?:[这那][个样]|(?:上面|下面|前面|之前|刚才)(?:的|那段)?|你说的)";
    private const string Action = @"(?:整理|改写|改|写|做|看|用|管|来)";
    private static readonly Regex FollowUp = new(
        @"\A(?:[\s\p{P}]|" + Acknowledgement +
        @"|(?:请|麻烦|帮我|就|先|再|按|照|把|不用|不要|别)*(?:" +
        DeicticTarget + Action + "?|" + Action + DeicticTarget +
        @"|换一[种个])(?:一下)?(?:发给?我|就行|吧)?)+\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static IReadOnlyList<string> TokenizeQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || FollowUp.IsMatch(text)) return [];
        var tokens = Tokenize(text);
        return tokens.All(IsQueryStopToken) ? [] : tokens;
    }

    /// <summary>Returns true if a token is a high-frequency stopword / chitchat filler.</summary>
    public static bool IsQueryStopToken(string token)
    {
        if (string.IsNullOrEmpty(token)) return true;
        if (token.Length == 1 && IsCjkChar(token[0]))
            return CjkStopChars.Contains(token[0]);
        if (IsCjkBigram(token))
            return CjkStopBigrams.Contains(token) || (CjkStopChars.Contains(token[0]) && CjkStopChars.Contains(token[1]));
        return AsciiStopWords.Contains(token);
    }
    /// <summary>
    /// Tokenizes <paramref name="text"/> into normalized lowercase tokens (ASCII identifiers + sub-tokens,
    /// plus CJK unigrams and adjacent CJK bigrams). Preserves term multiplicity for BM25 TF scoring.
    /// </summary>
    public static IReadOnlyList<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var tokens = new List<string>(32);
        var i = 0;
        var len = text.Length;

        while (i < len)
        {
            var ch = text[i];

            if (IsCjkChar(ch))
            {
                var start = i;
                while (i < len && IsCjkChar(text[i]))
                    i++;
                EmitCjkRun(text.AsSpan(start, i - start), tokens);
                continue;
            }

            if (IsAsciiIdentStartOrPart(ch))
            {
                var start = i;
                while (i < len && IsAsciiIdentPart(text[i]))
                    i++;
                EmitAsciiIdentifier(text.AsSpan(start, i - start), tokens);
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                var start = i;
                while (i < len && char.IsLetterOrDigit(text[i]) && !IsCjkChar(text[i]))
                    i++;
                var word = text[start..i].ToLowerInvariant();
                if (word.Length > 0)
                    tokens.Add(word);
                continue;
            }

            i++;
        }

        return tokens;
    }

    /// <summary>
    /// Produces a precomputed space-delimited token string stored in `memories.tokens_text` (§8.1).
    /// </summary>
    public static string BuildTokensText(string? content)
    {
        var tokens = Tokenize(content);
        return tokens.Count == 0 ? string.Empty : string.Join(' ', tokens);
    }

    /// <summary>
    /// Parses a precomputed `tokens_text` string back into a token list, or tokenizes <paramref name="fallbackContent"/>
    /// when `tokens_text` is empty.
    /// </summary>
    public static IReadOnlyList<string> ParseOrTokenize(string? tokensText, string? fallbackContent)
    {
        if (!string.IsNullOrWhiteSpace(tokensText))
            return tokensText.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return Tokenize(fallbackContent);
    }

    public static bool IsCjkChar(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF') ||
        (ch >= '\u3400' && ch <= '\u4DBF') ||
        (ch >= '\uF900' && ch <= '\uFAFF');

    public static bool IsCjkBigram(string token) =>
        token.Length == 2 && IsCjkChar(token[0]) && IsCjkChar(token[1]);

    private static bool IsAsciiIdentStartOrPart(char ch) =>
        (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9');

    private static bool IsAsciiIdentPart(char ch) =>
        IsAsciiIdentStartOrPart(ch) || ch == '_' || ch == '-';

    private static void EmitCjkRun(ReadOnlySpan<char> run, List<string> tokens)
    {
        for (var i = 0; i < run.Length; i++)
        {
            tokens.Add(run.Slice(i, 1).ToString());
            if (i + 1 < run.Length)
                tokens.Add(run.Slice(i, 2).ToString());
        }
    }

    private static void EmitAsciiIdentifier(ReadOnlySpan<char> raw, List<string> tokens)
    {
        // Trim leading/trailing connectors like '-' or '_'
        var start = 0;
        var end = raw.Length;
        while (start < end && (raw[start] == '_' || raw[start] == '-')) start++;
        while (end > start && (raw[end - 1] == '_' || raw[end - 1] == '-')) end--;
        if (start >= end) return;

        var span = raw.Slice(start, end - start);
        var fullLower = span.ToString().ToLowerInvariant();
        tokens.Add(fullLower);

        // Emit segments split by '_' / '-', and camelCase/PascalCase sub-tokens within each segment.
        var emitted = new HashSet<string>(StringComparer.Ordinal) { fullLower };
        var segStart = 0;
        for (var i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '_' || span[i] == '-')
            {
                if (i > segStart)
                {
                    var seg = span.Slice(segStart, i - segStart);
                    var segLower = seg.ToString().ToLowerInvariant();
                    if (emitted.Add(segLower))
                        tokens.Add(segLower);

                    foreach (var sub in SplitCamelCase(seg))
                    {
                        if (emitted.Add(sub))
                            tokens.Add(sub);
                    }
                }
                segStart = i + 1;
            }
        }
    }

    private static List<string> SplitCamelCase(ReadOnlySpan<char> span)
    {
        var result = new List<string>(4);
        var sb = new StringBuilder(span.Length);

        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (sb.Length > 0)
            {
                var prev = span[i - 1];
                var nextIsLower = i + 1 < span.Length && char.IsAsciiLetterLower(span[i + 1]);
                var boundary =
                    (char.IsAsciiLetterLower(prev) && char.IsAsciiLetterUpper(c)) ||
                    (char.IsAsciiLetterUpper(prev) && char.IsAsciiLetterUpper(c) && nextIsLower) ||
                    (char.IsAsciiDigit(prev) && char.IsAsciiLetterUpper(c));

                if (boundary)
                    FlushSubToken(sb, result);
            }

            sb.Append(char.ToLowerInvariant(c));
        }

        FlushSubToken(sb, result);
        return result;
    }

    private static void FlushSubToken(StringBuilder sb, List<string> result)
    {
        if (sb.Length > 0)
        {
            result.Add(sb.ToString());
            sb.Clear();
        }
    }
}
