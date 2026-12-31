// Upstream provenance & license notice (#277, #281):
// Chinese/English announcement rules and exemption heuristics adapted from yetone/alma
// at commit 5e3ffa4251efebffe32a1e52a1af7836df50fbcd (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/announced-next-step.ts
//
// MIT License — Copyright (c) 2025-2026 yetone. See THIRD-PARTY-NOTICES.md.
//
// Longe adaptation (#277 Tier A, R-3, T-94):
// Pure text-only classifier used to flag turns that completed normally without tool calls
// while announcing a next action. Tier A records ANNOUNCED_NOT_DONE truthfully and offers a
// user-clicked "继续" button; it NEVER triggers automatic follow-up requests.

using System.Text;
using System.Text.RegularExpressions;

namespace Longe.Agent.Core;

public sealed record AnnouncedNextStepResult(
    bool Detected,
    string? ActionSummary = null,
    string? MatchedRule = null);

/// <summary>
/// R-3, #277 Tier A. Pure classifier detecting turns where the model announced a next action
/// and stopped normally with no tool calls.
/// </summary>
public static partial class AnnouncedNextStep
{
    private const int MaxSummaryRunes = 60;

    private static readonly AnnouncedNextStepResult NoMatch = new(false);

    // Chinese announcement lead-ins (adapted from yetone/alma announced-next-step.ts + Longe #277 extensions).
    [GeneratedRegex(
        @"^(?:(?:我|让我)(?:这就|马上|立刻|立即|现在|先|来|去|开始|接着|继续)|让我|(?:这就|马上|立刻|立即)(?:去|来|开始|动手|处理)|(?:接下来|下面|随后)(?:我|让我)(?:这就|马上|立刻|立即|先|来|去|开始|接着|继续)?|正在|稍等)",
        RegexOptions.NonBacktracking)]
    private static partial Regex CnActRegex();

    // English announcement lead-ins + action verb (adapted from yetone/alma announced-next-step.ts).
    [GeneratedRegex(
        @"^(?:let me|let's|i'll|i will|i'm going to|i am going to|going to)(?: now| first| go| quickly| just)? (?:check|look|run|start|begin|investigate|fix|update|read|search|open|try|take|dig|inspect|review|test|write|create|add|implement|find|see|explore|examine|debug|verify|edit|modify|change|install|build|make|go|do|get|pull|fetch|analy[sz]e)\b",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex EnActRegex();

    // Conditional offer exemptions (Chinese & English).
    [GeneratedRegex(
        @"如果|要是|倘若|如若|如需|的话|要不要|是否需要|是否要|你希望|您希望|你想让我|想要我|只要你|只要您|\b(?:if you|if needed|if necessary|if that|if it helps|if you'd|if you're|if we should|whether you|would you|should i|want me to|like me to|let me know if|whenever you|when you're ready)\b",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex ConditionalRegex();

    // Sign-off / wrap-up exemptions (Chinese & English).
    private static readonly string[] SignOffPhrases =
    [
        "先到这", "先这样", "先停", "盯着", "关注", "留意", "等你", "等您", "让我知道",
        "以上就是", "以上是", "就到这里", "到此为止", "已经完成", "已完成", "全部完成",
        "告一段落", "先到这里", "不再继续", "请告诉我", "随时告诉我", "欢迎告诉我",
        "好了，先", "好了，就", "好了，已经", "好了，全部", "好了，以上", "好了，你可以", "好了，您可以",
        "let me know", "feel free to", "that's all", "all done", "i'll stop here",
        "i will stop here", "i'll leave it", "waiting for your", "over to you",
        "standing by", "keep an eye on",
    ];

    private static readonly string[] SentenceBoundaries = ["\n", "。", "！", "!", "？", "?", ". "];
    private static readonly char[] ClauseSeparators = ['，', ',', '；', ';'];

    [GeneratedRegex(@"^[\s*_`>#\-•·]+", RegexOptions.NonBacktracking)]
    private static partial Regex LeadingDecorRegex();

    [GeneratedRegex(
        @"^(?:(?:好的|好嘞|好|嗯|明白|收到|同时|现在|接下来|下面|随后)[，,\s]*)?(?:(?:我|让我)(?:这就|马上|立刻|立即|现在|先|来|去|开始|接着|继续)|让我|(?:这就|马上|立刻|立即)(?:去|来|开始|动手|处理)|正在|稍等)(?:去|来|一下|下|一)?\s*",
        RegexOptions.NonBacktracking)]
    private static partial Regex CnSummaryLeadInRegex();

    [GeneratedRegex(
        @"^(?:(?:ok|okay|alright|sure|got it|great|now)[,.\s]*)?(?:let me|let's|i'll|i will|i'm going to|i am going to|going to)(?: now| first| go| quickly| just)?\s+",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex EnSummaryLeadInRegex();

    public static AnnouncedNextStepResult Detect(string? text, bool hasCalls, string? finishReason)
    {
        if (hasCalls || !IsNormalFinishReason(finishReason) || string.IsNullOrWhiteSpace(text))
            return NoMatch;

        var trimmed = TrimTrailingDecor(text);
        if (trimmed.Length == 0)
            return NoMatch;

        // Question endings are always exempt.
        if (trimmed.EndsWith('?') || trimmed.EndsWith('？'))
            return NoMatch;

        var endsWithColon = trimmed.EndsWith(':') || trimmed.EndsWith('：');
        var sentenceRaw = ExtractLastSentence(trimmed);
        if (sentenceRaw.Length == 0)
            return NoMatch;

        var sentenceLower = sentenceRaw.ToLowerInvariant();
        if (IsExempt(sentenceLower))
            return NoMatch;

        if (endsWithColon)
        {
            var summary = BuildActionSummary(sentenceRaw);
            return new AnnouncedNextStepResult(true, summary, "trailing_colon");
        }

        // Check every clause of the last sentence (mirrors yetone/alma announced-next-step.ts).
        var pos = 0;
        while (pos <= sentenceRaw.Length)
        {
            var sep = sentenceRaw.IndexOfAny(ClauseSeparators, pos);
            var end = sep < 0 ? sentenceRaw.Length : sep;
            var clauseRaw = LeadingDecorRegex().Replace(sentenceRaw[pos..end], "").Trim();
            if (clauseRaw.Length > 0)
            {
                var clauseLower = clauseRaw.ToLowerInvariant();
                if (CnActRegex().IsMatch(clauseLower))
                {
                    var fromClause = LeadingDecorRegex().Replace(sentenceRaw[pos..], "").Trim();
                    return new AnnouncedNextStepResult(true, BuildActionSummary(fromClause), "cn_announce");
                }
                if (EnActRegex().IsMatch(clauseLower))
                {
                    var fromClause = LeadingDecorRegex().Replace(sentenceRaw[pos..], "").Trim();
                    return new AnnouncedNextStepResult(true, BuildActionSummary(fromClause), "en_announce");
                }
            }
            if (sep < 0)
                break;
            pos = sep + 1;
        }

        return NoMatch;
    }

    internal static bool IsNormalFinishReason(string? finishReason) =>
        string.Equals(finishReason, "stop", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(finishReason, "end_turn", StringComparison.OrdinalIgnoreCase);

    private static string TrimTrailingDecor(string text)
    {
        var end = text.Length;
        while (end > 0 && (char.IsWhiteSpace(text[end - 1]) || text[end - 1] is '*' or '_' or '`'))
            end--;
        return text[..end];
    }

    private static string ExtractLastSentence(string trimmed)
    {
        var end = trimmed.Length;
        while (end > 0 && (char.IsWhiteSpace(trimmed[end - 1]) ||
            trimmed[end - 1] is '。' or '．' or '.' or '!' or '！' or '…' or '~' or '～' or ':' or '：'))
        {
            end--;
        }
        if (end == 0)
            return "";

        var body = trimmed[..end];
        var cut = -1;
        foreach (var sep in SentenceBoundaries)
        {
            var idx = body.LastIndexOf(sep, StringComparison.Ordinal);
            if (idx >= 0)
            {
                var after = idx + sep.Length - 1;
                if (after > cut) cut = after;
            }
        }
        return LeadingDecorRegex().Replace(body[(cut + 1)..], "").Trim();
    }

    private static bool IsExempt(string sentenceLower)
    {
        if (ConditionalRegex().IsMatch(sentenceLower))
            return true;
        foreach (var signOff in SignOffPhrases)
        {
            if (sentenceLower.Contains(signOff, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string? BuildActionSummary(string raw)
    {
        var cleaned = CollapseInline(raw);
        if (cleaned.Length == 0)
            return null;

        var stripped = CnSummaryLeadInRegex().Replace(cleaned, "", 1);
        if (stripped.Length == cleaned.Length)
            stripped = EnSummaryLeadInRegex().Replace(cleaned, "", 1);

        stripped = stripped.Trim(' ', '\t', '，', ',', '；', ';', '：', ':', '。', '.', '!', '！', '*', '_', '`');
        if (stripped.Length == 0)
            return null;

        // Avoid returning a single trivial particle like "的" or "了" as an action summary.
        if (stripped.EnumerateRunes().Count() < 2)
            return null;

        return ClipRunes(stripped, MaxSummaryRunes);
    }

    private static string CollapseInline(string text)
    {
        var sb = new StringBuilder(text.Length);
        var lastWasSpace = false;
        foreach (var ch in text)
        {
            if (char.IsControl(ch))
            {
                if (ch is '\r' or '\n' or '\t' && !lastWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
                continue;
            }
            if (ch is '*' or '_' or '`')
                continue;
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static string ClipRunes(string text, int maxRunes)
    {
        var sb = new StringBuilder(Math.Min(text.Length, maxRunes * 2));
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (count == maxRunes)
            {
                sb.Append('…');
                break;
            }
            sb.Append(rune);
            count++;
        }
        return sb.ToString();
    }
}
