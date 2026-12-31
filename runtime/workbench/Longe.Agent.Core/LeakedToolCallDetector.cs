// Upstream provenance & license notice (#276, #281):
// Format detection patterns and streaming hold-back state machine adapted from yetone/alma
// at commit 5e3ffa4251efebffe32a1e52a1af7836df50fbcd (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/dsml-tool-calls.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/hermes-split-tool-calls.ts
//
// MIT License — Copyright (c) 2025-2026 yetone. See THIRD-PARTY-NOTICES.md.
//
// Longe adaptation (#276 Step 1, R-3):
// Strictly detection-only. This file holds back suspected leaked tool-call markup during
// OpenAI Chat Completions streaming and extracts ONLY tool names to verify membership in the
// current turn's offered tool catalog. It NEVER parses arguments into executable tool calls
// and exposes NO execution payload.

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Longe.Agent.Core;

public enum LeakedToolCallFormat
{
    DeepSeekDsml,
    DeepSeekRawToken,
    QwenToolCall,
}

public sealed record LeakedToolCallMatch(
    LeakedToolCallFormat Format,
    string[] ToolNames,
    int HeldCharCount = 0);

/// <summary>
/// R-3, #276 Step 1. Pure detector for DeepSeek DSML, DeepSeek V3/R1 raw special tokens,
/// and Qwen / Hermes &lt;tool_call&gt; blocks leaked into plain assistant text.
/// </summary>
public static partial class LeakedToolCallDetector
{
    internal const int OpenerMax = 64;
    internal const int MaxBlockHoldChars = 128 * 1024;
    internal const int MaxSplitReasoningHoldChars = 64 * 1024;

    private static readonly string[] DsmlKeywords = ["calls", "function_calls", "invoke"];
    private static readonly string[] DsTokenKeywords = ["tool_calls_begin", "tool_call_begin"];

    [GeneratedRegex(@"[<＜]\s*/\s*[|｜][|｜\s]*DSML[|｜\s]*[|｜]\s*(?:function_)?calls\s*[>＞]", RegexOptions.NonBacktracking)]
    private static partial Regex DsmlCallsCloseRegex();

    [GeneratedRegex(@"[<＜]\s*/\s*[|｜][|｜\s]*DSML[|｜\s]*[|｜]\s*invoke\s*[>＞]", RegexOptions.NonBacktracking)]
    private static partial Regex DsmlInvokeCloseRegex();

    [GeneratedRegex(
        @"[<＜]\s*[|｜][|｜\s]*DSML[|｜\s]*[|｜]\s*invoke\s+name\s*=\s*(?:""([^""]+)""|'([^']+)')[^>＞]*[>＞][\s\S]*?[<＜]\s*/\s*[|｜][|｜\s]*DSML[|｜\s]*[|｜]\s*invoke\s*[>＞]",
        RegexOptions.NonBacktracking)]
    private static partial Regex DsmlCompleteInvokeRegex();

    [GeneratedRegex(
        @"[<＜]\s*[|｜][|｜\s]*DSML[|｜\s]*[|｜]\s*invoke\s+name\s*=\s*(?:""([^""]+)""|'([^']+)')[^>＞]*[>＞]",
        RegexOptions.NonBacktracking)]
    private static partial Regex DsmlOpenInvokeRegex();

    [GeneratedRegex(@"[<＜]\s*[|｜]\s*tool[▁_]calls[▁_]end\s*[|｜]\s*[>＞]", RegexOptions.NonBacktracking)]
    private static partial Regex DsCallsEndRegex();

    [GeneratedRegex(@"[<＜]\s*[|｜]\s*tool[▁_]call[▁_]end\s*[|｜]\s*[>＞]", RegexOptions.NonBacktracking)]
    private static partial Regex DsCallEndRegex();

    [GeneratedRegex(
        @"[<＜]\s*[|｜]\s*tool[▁_]call[▁_]begin\s*[|｜]\s*[>＞]\s*(?:function\s*)?[<＜]\s*[|｜]\s*tool[▁_]sep\s*[|｜]\s*[>＞]\s*([^\s<＜`]+)[\s\S]*?[<＜]\s*[|｜]\s*tool[▁_]call[▁_]end\s*[|｜]\s*[>＞]",
        RegexOptions.NonBacktracking)]
    private static partial Regex DsTokenCompleteCallRegex();

    [GeneratedRegex(
        @"[<＜]\s*[|｜]\s*tool[▁_]call[▁_]begin\s*[|｜]\s*[>＞]\s*(?:function\s*)?[<＜]\s*[|｜]\s*tool[▁_]sep\s*[|｜]\s*[>＞]\s*([^\s<＜`]+)\s*(?:\{|```)",
        RegexOptions.NonBacktracking)]
    private static partial Regex DsTokenUnclosedCallRegex();

    [GeneratedRegex(@"^[<＜]\s*tool_call\s*[>＞]", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex ToolCallOpenRegex();

    [GeneratedRegex(@"[<＜]\s*/\s*tool_call\s*[>＞]", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex ToolCallCloseRegex();

    [GeneratedRegex(@"[<＜]\s*/\s*tool_call\s*[>＞]\s*$", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex ToolCallCloseEndRegex();

    [GeneratedRegex(@"^[<＜]\s*tool_call\s+name\s*=", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex ToolCallAttrOpenRegex();

    [GeneratedRegex(@"^[<＜]\s*tool_call\s+name\s*=\s*(?:""([^""]+)""|'([^']+)')", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex ToolCallAttrNameRegex();

    [GeneratedRegex(
        @"[<＜]\s*function(?:\s*=\s*([^>＞\s]+)|\s+name\s*=\s*(?:""([^""]+)""|'([^']+)'))\s*[>＞][\s\S]*?[<＜]\s*/\s*function\s*[>＞]",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex QwenFuncRegex();

    [GeneratedRegex(@"^[<＜]\s*parameter(?:\s*=|\s+name\s*=)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex QwenParamOpenRegex();

    [GeneratedRegex(@"[<＜]\s*/\s*parameter\s*[>＞]", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex QwenParamCloseRegex();

    [GeneratedRegex(@"^```(?:json|jsonc|json5)?[ \t]*\r?\n([\s\S]*?)\r?\n?```$", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex FenceRegex();

    [GeneratedRegex(@"""name""\s*:\s*""([^""\\]+)""", RegexOptions.NonBacktracking)]
    private static partial Regex JsonNameFallbackRegex();

    [GeneratedRegex(@"[<＜]\s*tool_call(?:\s*[>＞]|\s+name\s*=)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex AnyToolCallStartRegex();

    internal enum BlockKind
    {
        DsmlCalls,
        DsmlInvoke,
        DsCalls,
        DsCall,
        ToolCall,
    }

    internal readonly record struct OpenerResult(int Start, BlockKind? Kind, bool Full);

    public static LeakedToolCallMatch? Detect(string? text, IReadOnlyCollection<string> offeredToolNames)
    {
        if (string.IsNullOrEmpty(text) || offeredToolNames.Count == 0)
            return null;
        var filter = new LeakedToolCallStreamFilter(offeredToolNames);
        filter.Feed(text, static _ => { });
        filter.Complete(static _ => { });
        return filter.DetectedLeak;
    }

    public static string FormatLogSummary(LeakedToolCallMatch match)
    {
        var formatLabel = match.Format switch
        {
            LeakedToolCallFormat.DeepSeekDsml => "DeepSeek DSML",
            LeakedToolCallFormat.DeepSeekRawToken => "DeepSeek 特殊标记",
            LeakedToolCallFormat.QwenToolCall => "Qwen tool_call",
            _ => "正文工具标记",
        };
        var names = match.ToolNames.Length > 0 ? string.Join("、", match.ToolNames) : "未知工具";
        return match.HeldCharCount > 0
            ? $"正文泄漏工具调用（{names}，{formatLabel}，已扣留 {match.HeldCharCount} 字符），未执行。"
            : $"正文泄漏工具调用（{names}，{formatLabel}），未执行。";
    }

    /// <summary>
    /// Detects an unclosed &lt;tool_call&gt; tail left inside reasoning_content (hermes-split-tool-calls).
    /// Returns the unclosed reasoning suffix for leak inspection ONLY; it is never emitted to user display.
    /// </summary>
    public static string? FindUnclosedReasoningToolCallTail(string? reasoning)
    {
        if (string.IsNullOrEmpty(reasoning))
            return null;
        var pos = 0;
        while (pos < reasoning.Length)
        {
            var open = AnyToolCallStartRegex().Match(reasoning, pos);
            if (!open.Success)
                return null;
            var close = ToolCallCloseRegex().Match(reasoning, open.Index + open.Length);
            if (!close.Success)
            {
                var tailLen = reasoning.Length - open.Index;
                return tailLen <= MaxSplitReasoningHoldChars ? reasoning[open.Index..] : null;
            }
            pos = close.Index + close.Length;
        }
        return null;
    }

    internal static bool IsOpenBracket(char c) => c is '<' or '＜';
    internal static bool IsCloseBracket(char c) => c is '>' or '＞';
    internal static bool IsBar(char c) => c is '|' or '｜';
    internal static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r';

    internal static OpenerResult ScanOpener(string s)
    {
        var off = 0;
        while (off < s.Length)
        {
            var a = s.IndexOf('<', off);
            var b = s.IndexOf('＜', off);
            var at = a < 0 ? b : b < 0 ? a : Math.Min(a, b);
            if (at < 0)
                return new(-1, null, false);
            var slice = s.AsSpan(at);
            var (kind, full, partial) = MatchAnyOpener(slice);
            if (full)
                return new(at, kind, true);
            if (partial)
                return new(at, null, false);
            off = at + 1;
        }
        return new(-1, null, false);
    }

    private static (BlockKind? Kind, bool Full, bool Partial) MatchAnyOpener(ReadOnlySpan<char> s)
    {
        var dsml = MatchDsmlOpener(s);
        if (dsml.Full)
            return (dsml.Kind, true, false);
        var dsToken = MatchDsTokenOpener(s);
        if (dsToken.Full)
            return (dsToken.Kind, true, false);
        var toolCall = MatchToolCallOpener(s);
        if (toolCall.Full)
            return (BlockKind.ToolCall, true, false);
        return (null, false, dsml.Partial || dsToken.Partial || toolCall.Partial);
    }

    private static (BlockKind? Kind, bool Full, bool Partial) MatchDsmlOpener(ReadOnlySpan<char> s)
    {
        var i = 1;
        while (i < s.Length && IsSpace(s[i])) i++;
        var bars = 0;
        while (i < s.Length && (IsBar(s[i]) || IsSpace(s[i])))
        {
            if (IsBar(s[i])) bars++;
            i++;
        }
        if (i == s.Length)
            return (null, false, s.Length < OpenerMax);
        if (bars == 0)
            return (null, false, false);

        const string dsml = "DSML";
        for (var k = 0; k < dsml.Length; k++)
        {
            if (i == s.Length)
                return (null, false, s.Length < OpenerMax);
            if (s[i] != dsml[k])
                return (null, false, false);
            i++;
        }

        bars = 0;
        while (i < s.Length && (IsBar(s[i]) || IsSpace(s[i])))
        {
            if (IsBar(s[i])) bars++;
            i++;
        }
        if (i == s.Length)
            return (null, false, s.Length < OpenerMax);
        if (bars == 0)
            return (null, false, false);

        var rest = s[i..];
        foreach (var kw in DsmlKeywords)
        {
            if (rest.StartsWith(kw, StringComparison.Ordinal))
            {
                if (rest.Length == kw.Length)
                    return (null, false, s.Length < OpenerMax);
                var after = rest[kw.Length];
                if (IsSpace(after) || IsCloseBracket(after))
                    return (kw == "invoke" ? BlockKind.DsmlInvoke : BlockKind.DsmlCalls, true, false);
            }
        }
        foreach (var kw in DsmlKeywords)
        {
            if (kw.AsSpan().StartsWith(rest, StringComparison.Ordinal))
                return (null, false, s.Length < OpenerMax);
        }
        return (null, false, false);
    }

    private static (BlockKind? Kind, bool Full, bool Partial) MatchDsTokenOpener(ReadOnlySpan<char> s)
    {
        var i = 1;
        while (i < s.Length && IsSpace(s[i])) i++;
        if (i == s.Length)
            return (null, false, s.Length < OpenerMax);
        if (!IsBar(s[i]))
            return (null, false, false);
        i++;
        while (i < s.Length && IsSpace(s[i])) i++;
        if (i == s.Length)
            return (null, false, s.Length < OpenerMax);

        var norm = new StringBuilder(24);
        while (i < s.Length && !IsBar(s[i]) && !IsSpace(s[i]) && norm.Length < 24)
        {
            norm.Append(s[i] == '▁' ? '_' : s[i]);
            i++;
        }
        var token = norm.ToString();
        string? exact = null;
        foreach (var kw in DsTokenKeywords)
        {
            if (string.Equals(kw, token, StringComparison.Ordinal))
            {
                exact = kw;
                break;
            }
        }
        if (exact == null)
        {
            if (i == s.Length)
            {
                foreach (var kw in DsTokenKeywords)
                {
                    if (kw.StartsWith(token, StringComparison.Ordinal))
                        return (null, false, s.Length < OpenerMax);
                }
            }
            return (null, false, false);
        }

        while (i < s.Length && IsSpace(s[i])) i++;
        if (i == s.Length)
            return (null, false, s.Length < OpenerMax);
        if (!IsBar(s[i]))
            return (null, false, false);
        i++;
        while (i < s.Length && IsSpace(s[i])) i++;
        if (i == s.Length)
            return (null, false, s.Length < OpenerMax);
        if (!IsCloseBracket(s[i]))
            return (null, false, false);
        return (exact == "tool_calls_begin" ? BlockKind.DsCalls : BlockKind.DsCall, true, false);
    }

    private static (bool Full, bool Partial) MatchToolCallOpener(ReadOnlySpan<char> s)
    {
        var i = 1;
        while (i < s.Length && IsSpace(s[i])) i++;
        if (i == s.Length)
            return (false, s.Length < OpenerMax);
        const string target = "tool_call";
        for (var k = 0; k < target.Length; k++)
        {
            if (i == s.Length)
                return (false, s.Length < OpenerMax);
            if (char.ToLowerInvariant(s[i]) != target[k])
                return (false, false);
            i++;
        }
        var spaced = false;
        while (i < s.Length && IsSpace(s[i]))
        {
            i++;
            spaced = true;
        }
        if (i == s.Length)
            return (false, s.Length < OpenerMax);
        if (IsCloseBracket(s[i]))
            return (true, false);
        if (!spaced)
            return (false, false);

        const string nameAttr = "name";
        for (var k = 0; k < nameAttr.Length; k++)
        {
            if (i == s.Length)
                return (false, s.Length < OpenerMax);
            if (char.ToLowerInvariant(s[i]) != nameAttr[k])
                return (false, false);
            i++;
        }
        while (i < s.Length && IsSpace(s[i])) i++;
        if (i == s.Length)
            return (false, s.Length < OpenerMax);
        return (s[i] == '=', false);
    }

    internal static int FindBlockCloseEnd(BlockKind kind, string block) => kind switch
    {
        BlockKind.DsmlCalls => MatchEnd(DsmlCallsCloseRegex().Match(block)),
        BlockKind.DsmlInvoke => MatchEnd(DsmlInvokeCloseRegex().Match(block)),
        BlockKind.DsCalls => MatchEnd(DsCallsEndRegex().Match(block)),
        BlockKind.DsCall => MatchEnd(DsCallEndRegex().Match(block)),
        BlockKind.ToolCall => FindToolCallCloseEnd(block),
        _ => -1,
    };

    private static int MatchEnd(Match m) => m.Success ? m.Index + m.Length : -1;

    private static (int End, bool SelfClosed) FindAttrTagEnd(string block)
    {
        var depth = 0;
        var quote = '\0';
        var escaped = false;
        var prev = block.Length > 0 ? block[0] : '\0';
        for (var i = 1; i < block.Length; i++)
        {
            var ch = block[i];
            if (escaped)
            {
                escaped = false;
            }
            else if (quote != '\0')
            {
                if (ch == '\\') escaped = true;
                else if (ch == quote) quote = '\0';
            }
            else if (ch == '"' || (ch == '\'' && depth == 0))
            {
                quote = ch;
            }
            else if (ch is '{' or '[')
            {
                depth++;
            }
            else if (ch is '}' or ']')
            {
                if (depth > 0) depth--;
            }
            else if (depth == 0 && IsCloseBracket(ch))
            {
                return (i + 1, prev == '/');
            }
            if (!IsSpace(ch)) prev = ch;
        }
        return (-1, false);
    }

    private static int FindToolCallCloseEnd(string block)
    {
        if (ToolCallAttrOpenRegex().IsMatch(block))
        {
            var (tagEnd, selfClosed) = FindAttrTagEnd(block);
            if (tagEnd < 0) return -1;
            if (selfClosed) return tagEnd;
            var closeMatch = ToolCallCloseRegex().Match(block, tagEnd);
            return closeMatch.Success ? closeMatch.Index + closeMatch.Length : -1;
        }

        var openMatch = ToolCallOpenRegex().Match(block);
        var bodyStart = openMatch.Success ? openMatch.Length : 0;
        var i = bodyStart;
        while (i < block.Length && IsSpace(block[i])) i++;
        if (i >= block.Length) return -1;

        var first = block[i];
        if (first is '{' or '[')
        {
            var inStr = false;
            var escaped = false;
            for (; i < block.Length; i++)
            {
                var ch = block[i];
                if (inStr)
                {
                    if (escaped) escaped = false;
                    else if (ch == '\\') escaped = true;
                    else if (ch == '"') inStr = false;
                    continue;
                }
                if (ch == '"')
                {
                    inStr = true;
                }
                else if (IsOpenBracket(ch))
                {
                    var cm = ToolCallCloseRegex().Match(block, i);
                    if (cm.Success && cm.Index == i)
                        return cm.Index + cm.Length;
                }
            }
            return -1;
        }

        if (IsOpenBracket(first))
        {
            for (; i < block.Length; i++)
            {
                if (!IsOpenBracket(block[i])) continue;
                var tail = block[i..];
                if (QwenParamOpenRegex().IsMatch(tail))
                {
                    var pm = QwenParamCloseRegex().Match(tail);
                    if (!pm.Success) return -1;
                    i += pm.Index + pm.Length - 1;
                    continue;
                }
                var cm = ToolCallCloseRegex().Match(block, i);
                if (cm.Success && cm.Index == i)
                    return cm.Index + cm.Length;
            }
            return -1;
        }

        var close = ToolCallCloseRegex().Match(block, bodyStart);
        return close.Success ? close.Index + close.Length : -1;
    }

    internal static (LeakedToolCallFormat Format, string[] MatchedTools)? InspectBlock(
        BlockKind kind,
        string block,
        bool closed,
        HashSet<string> offered)
    {
        var (format, candidates) = kind switch
        {
            BlockKind.DsmlCalls or BlockKind.DsmlInvoke => (LeakedToolCallFormat.DeepSeekDsml, ExtractDsmlToolNames(block, closed)),
            BlockKind.DsCalls or BlockKind.DsCall => (LeakedToolCallFormat.DeepSeekRawToken, ExtractDsTokenToolNames(block, closed)),
            BlockKind.ToolCall => (LeakedToolCallFormat.QwenToolCall, ExtractToolCallNames(block, closed)),
            _ => (LeakedToolCallFormat.DeepSeekDsml, Array.Empty<string>()),
        };

        var matched = candidates.Where(offered.Contains).Distinct(StringComparer.Ordinal).ToArray();
        return matched.Length > 0 ? (format, matched) : null;
    }

    private static string[] ExtractDsmlToolNames(string block, bool closed)
    {
        var names = new List<string>();
        foreach (Match m in DsmlCompleteInvokeRegex().Matches(block))
        {
            var name = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
            if (name.Length > 0) names.Add(name);
        }
        if (names.Count > 0)
            return [.. names];

        // Unclosed DSML block at EOF: only accept if it already moved past the opening tag into a
        // second DSML tag (e.g. parameter), so a single-tag prose citation never false-positives.
        if (!closed && CountOccurrences(block, "DSML") >= 2)
        {
            foreach (Match m in DsmlOpenInvokeRegex().Matches(block))
            {
                var name = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
                if (name.Length > 0) names.Add(name);
            }
        }
        return [.. names];
    }

    private static string[] ExtractDsTokenToolNames(string block, bool closed)
    {
        var names = new List<string>();
        foreach (Match m in DsTokenCompleteCallRegex().Matches(block))
        {
            var name = m.Groups[1].Value.Trim();
            if (name.Length > 0) names.Add(name);
        }
        if (names.Count > 0)
            return [.. names];

        if (!closed)
        {
            foreach (Match m in DsTokenUnclosedCallRegex().Matches(block))
            {
                var name = m.Groups[1].Value.Trim();
                if (name.Length > 0) names.Add(name);
            }
        }
        return [.. names];
    }

    internal static string[] ExtractToolCallNames(string block, bool closed)
    {
        if (ToolCallAttrOpenRegex().IsMatch(block))
        {
            var (tagEnd, selfClosed) = FindAttrTagEnd(block);
            if (tagEnd < 0)
                return [];
            if (!selfClosed && !closed && !ToolCallCloseRegex().IsMatch(block, tagEnd))
                return [];
            var attrMatch = ToolCallAttrNameRegex().Match(block);
            if (!attrMatch.Success)
                return [];
            var attrName = (attrMatch.Groups[1].Success ? attrMatch.Groups[1].Value : attrMatch.Groups[2].Value).Trim();
            return attrName.Length > 0 ? [attrName] : [];
        }

        var hasClose = closed || ToolCallCloseEndRegex().IsMatch(block);
        var inner = ToolCallOpenRegex().Replace(block, "", 1);
        inner = ToolCallCloseEndRegex().Replace(inner, "", 1).Trim();
        if (inner.Length == 0)
            return [];

        var xmlNames = new List<string>();
        foreach (Match m in QwenFuncRegex().Matches(inner))
        {
            var name = (m.Groups[1].Success ? m.Groups[1].Value
                : m.Groups[2].Success ? m.Groups[2].Value
                : m.Groups[3].Value).Trim();
            if (name.Length > 0) xmlNames.Add(name);
        }
        if (xmlNames.Count > 0)
            return [.. xmlNames];

        if (!hasClose)
            return [];

        var body = inner;
        var fence = FenceRegex().Match(body);
        if (fence.Success)
            body = fence.Groups[1].Value.Trim();

        if (!body.StartsWith('{') && !body.StartsWith('['))
            return [];

        var jsonNames = ExtractNamesFromJsonObjectOrArray(body);
        if (jsonNames.Length > 0)
            return jsonNames;

        // If JSON arguments were truncated/malformed inside a closed <tool_call>{...}</tool_call>,
        // extract only the "name" string without parsing arguments.
        var fallback = new List<string>();
        foreach (Match m in JsonNameFallbackRegex().Matches(body))
        {
            var name = m.Groups[1].Value.Trim();
            if (name.Length > 0) fallback.Add(name);
        }
        return [.. fallback];
    }

    private static string[] ExtractNamesFromJsonObjectOrArray(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                {
                    var name = n.GetString()?.Trim();
                    return string.IsNullOrEmpty(name) ? [] : [name];
                }
                return [];
            }
            if (root.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var item in root.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("name", out var n) &&
                        n.ValueKind == JsonValueKind.String)
                    {
                        var name = n.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(name)) names.Add(name);
                    }
                }
                return [.. names];
            }
            return [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var idx = 0;
        while ((idx = text.IndexOf(value, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += value.Length;
        }
        return count;
    }
}

/// <summary>
/// Incremental streaming filter for OpenAI Chat Completions text chunks.
/// Holds back candidate leaked tool-call openers (even when split across SSE chunk boundaries),
/// releases benign text verbatim, and withholds confirmed leaks matching offeredToolNames.
/// </summary>
public sealed class LeakedToolCallStreamFilter
{
    private readonly HashSet<string> offered;
    private readonly List<string> detectedTools = [];
    private LeakedToolCallFormat? detectedFormat;
    private int heldLeakChars;

    private string pending = "";
    private LeakedToolCallDetector.BlockKind? activeKind;
    private readonly StringBuilder activeBlock = new();

    // Support for hermes-split-tool-calls: <tool_call> opened in reasoning_content and closed in content.
    private string? splitReasoningTail;
    private readonly StringBuilder splitContentHold = new();
    private bool holdingSplitTail;

    public LeakedToolCallStreamFilter(IReadOnlyCollection<string> offeredToolNames)
    {
        offered = new HashSet<string>(offeredToolNames ?? [], StringComparer.Ordinal);
    }

    public bool HasLeak => detectedFormat.HasValue;

    public LeakedToolCallMatch? DetectedLeak => detectedFormat is { } fmt
        ? new LeakedToolCallMatch(fmt, detectedTools.Distinct(StringComparer.Ordinal).ToArray(), heldLeakChars)
        : null;

    /// <summary>
    /// Supplies the accumulated reasoning_content so an unclosed &lt;tool_call&gt; tail at the end of
    /// reasoning can be stitched with incoming content strictly for leak detection.
    /// </summary>
    public void UpdateReasoningContext(string? fullReasoning)
    {
        if (offered.Count == 0 || holdingSplitTail)
            return;
        splitReasoningTail = LeakedToolCallDetector.FindUnclosedReasoningToolCallTail(fullReasoning);
    }

    public void Feed(string chunk, Action<string> emit)
    {
        if (string.IsNullOrEmpty(chunk))
            return;
        if (offered.Count == 0)
        {
            emit(chunk);
            return;
        }

        if (splitReasoningTail != null && !holdingSplitTail && activeKind == null && pending.Length == 0)
        {
            holdingSplitTail = true;
        }

        if (holdingSplitTail)
        {
            FeedSplitReasoningTail(chunk, final: false, emit);
            return;
        }

        FeedCore(chunk, final: false, emit);
    }

    public void Complete(Action<string> emit)
    {
        if (offered.Count == 0)
            return;
        if (holdingSplitTail)
        {
            FeedSplitReasoningTail("", final: true, emit);
        }
        FeedCore("", final: true, emit);
        if (pending.Length > 0)
        {
            emit(pending);
            pending = "";
        }
    }

    private void FeedSplitReasoningTail(string chunk, bool final, Action<string> emit)
    {
        if (chunk.Length > 0)
            splitContentHold.Append(chunk);

        var held = splitContentHold.ToString();
        var combined = splitReasoningTail! + held;
        var closeEnd = LeakedToolCallDetector.FindBlockCloseEnd(LeakedToolCallDetector.BlockKind.ToolCall, combined);

        if (closeEnd < 0 && !final && splitContentHold.Length <= LeakedToolCallDetector.MaxSplitReasoningHoldChars)
            return;

        holdingSplitTail = false;
        var tail = splitReasoningTail!;
        splitReasoningTail = null;
        splitContentHold.Clear();

        if (closeEnd >= tail.Length)
        {
            var block = combined[..closeEnd];
            var rest = combined[closeEnd..];
            var hit = LeakedToolCallDetector.InspectBlock(LeakedToolCallDetector.BlockKind.ToolCall, block, closed: true, offered);
            if (hit is { } matched)
            {
                RecordLeak(matched.Format, matched.MatchedTools, block.Length);
                if (rest.Length > 0)
                    FeedCore(rest, final, emit);
                return;
            }
        }

        // Not a leaked offered tool call: release only the content chunks (never emit reasoning).
        if (held.Length > 0)
            FeedCore(held, final, emit);
    }

    private void FeedCore(string input, bool final, Action<string> emit)
    {
        var current = input;
        while (true)
        {
            if (activeKind is { } kind)
            {
                if (current.Length > 0)
                {
                    activeBlock.Append(current);
                    current = "";
                }
                var blockText = activeBlock.ToString();
                var closeEnd = LeakedToolCallDetector.FindBlockCloseEnd(kind, blockText);
                if (closeEnd < 0 && !final && activeBlock.Length <= LeakedToolCallDetector.MaxBlockHoldChars)
                    return;

                var end = closeEnd >= 0 ? closeEnd : blockText.Length;
                var candidate = blockText[..end];
                var rest = blockText[end..];
                activeBlock.Clear();
                activeKind = null;

                var hit = LeakedToolCallDetector.InspectBlock(kind, candidate, closed: closeEnd >= 0, offered);
                if (hit is { } matched)
                {
                    RecordLeak(matched.Format, matched.MatchedTools, candidate.Length);
                }
                else
                {
                    // Not an offered tool call (unknown tool or syntax discussion): emit verbatim.
                    if (candidate.Length > 0)
                        emit(candidate);
                }

                if (rest.Length > 0)
                {
                    current = rest;
                    continue;
                }
                return;
            }

            var buf = pending.Length == 0 ? current : pending + current;
            pending = "";
            current = "";
            if (buf.Length == 0)
                return;

            var scan = LeakedToolCallDetector.ScanOpener(buf);
            if (scan.Start < 0)
            {
                emit(buf);
                return;
            }

            if (scan.Full && scan.Kind is { } foundKind)
            {
                if (scan.Start > 0)
                    emit(buf[..scan.Start]);
                activeKind = foundKind;
                current = buf[scan.Start..];
                continue;
            }

            if (final)
            {
                emit(buf);
                return;
            }

            if (scan.Start > 0)
                emit(buf[..scan.Start]);
            pending = buf[scan.Start..];
            return;
        }
    }

    private void RecordLeak(LeakedToolCallFormat format, string[] toolNames, int heldChars)
    {
        detectedFormat ??= format;
        heldLeakChars += heldChars;
        foreach (var name in toolNames)
        {
            if (!detectedTools.Contains(name, StringComparer.Ordinal))
                detectedTools.Add(name);
        }
    }
}
