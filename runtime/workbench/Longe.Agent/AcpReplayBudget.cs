using System.Text;

namespace Longe.Agent;

// R-54 (#231). Dual-budget replay truncation (token share + UTF-8 bytes) for local external
// executors (both short-lived CLI LocalAgents.Prompt and long-lived ACP session rebuilds).
// Strictly keeps the latest user message intact, trims older oversized tool outputs first,
// then drops earliest whole user-message groups without tearing tool call/result pairs.
internal sealed record AcpReplayBudgetOptions(
    int ContextWindowTokens = 200_000,
    double HistoryTokenShare = 0.25,
    int MaxUtf8Bytes = 160 * 1024,
    int MinHistoryFloorBytes = 8 * 1024,
    int MaxToolOutputBytes = 4 * 1024,
    int ClippedToolOutputBytes = 1 * 1024)
{
    internal int TokenBudget => Math.Max(1, (int)Math.Floor(Math.Max(1, ContextWindowTokens) * Math.Clamp(HistoryTokenShare, 0.05, 0.9)));
}

internal sealed record AcpReplayResult(
    string Prompt,
    Line[] KeptMessages,
    int TokenBudget,
    int EstimatedTokens,
    int HistoryByteBudget,
    int Utf8Bytes,
    int DroppedMessages,
    int DroppedUserGroups,
    int TrimmedToolOutputs,
    int ExcludedErasedAttachments,
    bool LatestExceededBudget);

internal static class AcpReplayBudget
{
    internal const string ErasedAttachmentPlaceholder = "（附件「{0}」的内容已由用户删除）";
    internal const string LocalAgentHeader = """
        你在用户的 Longe 工作台里做事，这次只看不写：可以读当前文件夹里的内容，不要改文件，也不要运行会改动东西的命令。
        需要改动时，把改法写清楚交给用户。用用户说话的语言，先说结论，用大白话。

        """;

    // Conservative, deterministic estimator: 1 token per non-ASCII rune (CJK-safe), ceil(asciiBytes / 4),
    // plus a small per-message framing allowance.
    internal static int EstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var ascii = 0;
        var nonAscii = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.IsAscii) ascii++;
            else nonAscii++;
        }
        return nonAscii + ((ascii + 3) / 4);
    }

    internal static int EstimateTokens(Line line)
    {
        var total = 4 + EstimateTokens(line.Content);
        if (line.Calls is { Length: > 0 } calls)
            foreach (var call in calls)
                total += 4 + EstimateTokens(call.Name) + EstimateTokens(call.Arguments);
        if (line.Files is { Length: > 0 } files)
            foreach (var file in files)
                if (!file.Stamp.Image && file.Data is { Length: > 0 } data)
                    total += 4 + EstimateTokens(file.Stamp.Name) + EstimateTokens(SafeUtf8(data));
        return total;
    }

    internal static int ComputeHistoryByteBudget(int systemPromptBytes, AcpReplayBudgetOptions options)
    {
        var maxBytes = Math.Max(1, options.MaxUtf8Bytes);
        var floorBytes = Math.Clamp(options.MinHistoryFloorBytes, 0, maxBytes);
        var remaining = maxBytes - Math.Max(0, systemPromptBytes);
        return Math.Max(floorBytes, remaining);
    }

    // R-54 (#231). Builds a bounded replay strictly from ContextView.Authorized, guaranteeing zero
    // leakage of revoked messages, D-39 erased attachment bytes, or D-85/D-89 cold-review records.
    internal static AcpReplayResult BuildFromAuthorized(
        Conversation session,
        long from,
        long[] handoff,
        string header,
        string latestQuestion,
        Func<string, bool>? isErased = null,
        AcpReplayBudgetOptions? options = null,
        LineFile[]? latestFiles = null)
    {
        var rows = ContextView.Authorized(session, from, handoff);
        var historyLines = ContextView.Lines(rows);
        var combined = new List<Line>(historyLines.Length + 1);
        combined.AddRange(historyLines);
        combined.Add(new("user", latestQuestion, Files: latestFiles));
        return Fit(header, combined, options ?? new(), isErased, includeHeaderInPrompt: true);
    }

    // Fits a sequence of conversation messages (excluding any separate system prompt message)
    // within both token (default 25% of context window) and UTF-8 byte budgets.
    internal static AcpReplayResult Fit(
        string header,
        IReadOnlyList<Line> messages,
        AcpReplayBudgetOptions? options = null,
        Func<string, bool>? isErased = null,
        bool includeHeaderInPrompt = true,
        int? systemPromptReserveBytes = null)
    {
        var cfg = options ?? new();
        var headerBytes = Wire.Utf8.GetByteCount(header);
        var reserveBytes = Math.Max(headerBytes, systemPromptReserveBytes ?? headerBytes);
        var tokenBudget = cfg.TokenBudget;
        var historyByteBudget = ComputeHistoryByteBudget(reserveBytes, cfg);

        var excludedErased = 0;
        var sanitized = new List<Line>(messages.Count);
        foreach (var line in messages)
        {
            if (line.Role is not ("user" or "assistant" or "tool")) continue;
            var (clean, erasedHere) = SanitizeErasedAttachments(line, isErased);
            excludedErased += erasedHere;
            sanitized.Add(clean);
        }

        // Preserve the latest user message verbatim (never trimmed, never dropped).
        var latestIndex = -1;
        for (var i = sanitized.Count - 1; i >= 0; i--)
        {
            if (sanitized[i].Role == "user")
            {
                latestIndex = i;
                break;
            }
        }
        if (latestIndex < 0 && sanitized.Count > 0) latestIndex = sanitized.Count - 1;

        var historySlice = latestIndex > 0 ? sanitized.Take(latestIndex).ToList() : [];
        var latestSlice = latestIndex >= 0 ? sanitized.Skip(latestIndex).ToList() : [];

        // Partition history into atomic user-message groups that never tear tool call/result pairs.
        var groups = GroupByUserBoundary(historySlice);

        bool FitsCurrent(out string rendered, out int tokens, out int promptBytes, out int historyBytes)
        {
            var merged = Flatten(groups, latestSlice);
            rendered = RenderPrompt(includeHeaderInPrompt ? header : "", merged, latestIndex >= 0 ? merged.Count - latestSlice.Count : -1);
            tokens = merged.Sum(EstimateTokens);
            promptBytes = Wire.Utf8.GetByteCount(rendered);
            historyBytes = includeHeaderInPrompt ? Math.Max(0, promptBytes - headerBytes) : promptBytes;
            return tokens <= tokenBudget && historyBytes <= historyByteBudget;
        }

        var trimmedTools = 0;
        var droppedGroups = 0;
        var droppedMessages = 0;

        var fits = FitsCurrent(out var prompt, out var estTokens, out var totalBytes, out _);
        if (!fits)
        {
            // Pass 1: Trim oversized tool outputs in older groups (oldest first), leaving latest message untouched.
            for (var g = 0; g < groups.Count && !fits; g++)
            {
                var grp = groups[g];
                for (var m = 0; m < grp.Count && !fits; m++)
                {
                    var item = grp[m];
                    if (item.Role != "tool") continue;
                    var rawBytes = Wire.Utf8.GetByteCount(item.Content);
                    if (rawBytes <= cfg.MaxToolOutputBytes) continue;
                    var clipped = ClipUtf8WithMarker(item.Content, cfg.ClippedToolOutputBytes, rawBytes);
                    if (clipped == item.Content) continue;
                    grp[m] = item with { Content = clipped };
                    trimmedTools++;
                    fits = FitsCurrent(out prompt, out estTokens, out totalBytes, out _);
                }
            }
        }

        if (!fits)
        {
            // Pass 2: Drop earliest whole user-message groups until budget fits or only latest remains.
            while (groups.Count > 0 && !fits)
            {
                droppedMessages += groups[0].Count;
                groups.RemoveAt(0);
                droppedGroups++;
                fits = FitsCurrent(out prompt, out estTokens, out totalBytes, out _);
            }
        }

        var kept = Flatten(groups, latestSlice).ToArray();
        return new AcpReplayResult(
            prompt,
            kept,
            tokenBudget,
            estTokens,
            historyByteBudget,
            totalBytes,
            droppedMessages,
            droppedGroups,
            trimmedTools,
            excludedErased,
            LatestExceededBudget: !fits);
    }

    private static (Line Clean, int ErasedCount) SanitizeErasedAttachments(Line line, Func<string, bool>? isErased)
    {
        if (line.Files is not { Length: > 0 } files) return (line, 0);
        var kept = new List<LineFile>(files.Length);
        var notes = new List<string>();
        var erased = 0;
        foreach (var file in files)
        {
            var flagged = isErased?.Invoke(file.Stamp.Id) == true;
            if (flagged || (!file.Stamp.Image && file.Data is { Length: 0 }))
            {
                erased++;
                notes.Add(string.Format(ErasedAttachmentPlaceholder, file.Stamp.Name));
                continue;
            }
            kept.Add(file);
        }
        if (erased == 0) return (line, 0);
        var content = notes.Count == 0
            ? line.Content
            : (line.Content.Length == 0 ? string.Join('\n', notes) : line.Content + "\n\n" + string.Join('\n', notes));
        return (line with { Content = content, Files = kept.Count == 0 ? null : kept.ToArray() }, erased);
    }

    private static List<List<Line>> GroupByUserBoundary(List<Line> history)
    {
        List<List<Line>> groups = [];
        List<Line>? current = null;
        var openCalls = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in history)
        {
            // Start a new atomic group only at a user message boundary when no tool call is still open.
            if (line.Role == "user" && (current == null || openCalls.Count == 0))
            {
                current = [];
                groups.Add(current);
            }
            else if (current == null)
            {
                current = [];
                groups.Add(current);
            }

            current.Add(line);
            if (line.Role == "assistant" && line.Calls is { Length: > 0 } calls)
            {
                foreach (var call in calls)
                    if (!string.IsNullOrEmpty(call.Id)) openCalls.Add(call.Id);
            }
            else if (line.Role == "tool" && !string.IsNullOrEmpty(line.Correlation))
            {
                openCalls.Remove(line.Correlation);
            }
        }
        return groups;
    }

    private static List<Line> Flatten(List<List<Line>> groups, List<Line> latest)
    {
        var list = new List<Line>(groups.Sum(g => g.Count) + latest.Count);
        foreach (var grp in groups) list.AddRange(grp);
        list.AddRange(latest);
        return list;
    }

    private static string RenderPrompt(string header, List<Line> lines, int latestStart)
    {
        var text = new StringBuilder(header);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var files = (line.Files ?? []).Where(f => !f.Stamp.Image && f.Data is { Length: > 0 }).ToArray();
            var hasCalls = line.Calls is { Length: > 0 };
            if (line.Content.Length == 0 && files.Length == 0 && !hasCalls) continue;

            var isLatest = latestStart >= 0 && i == latestStart && line.Role == "user";
            var label = isLatest ? "用户这次说：" : line.Role switch
            {
                "user" => "用户之前说：",
                "assistant" => "之前的答复：",
                _ => "之前的工具输出："
            };
            text.Append('\n').Append(label);
            if (line.Content.Length > 0) text.Append('\n').Append(line.Content).Append('\n');
            if (hasCalls)
                foreach (var call in line.Calls!)
                    text.Append("\n[工具调用 ").Append(call.Name).Append("]\n");
            foreach (var file in files)
                text.Append("\n附件「").Append(file.Stamp.Name).Append("」：\n").Append(SafeUtf8(file.Data!)).Append('\n');
        }
        return text.ToString();
    }

    private static string ClipUtf8WithMarker(string value, int targetBytes, int originalBytes)
    {
        var marker = $"\n…（已裁剪旧工具输出，原 {originalBytes} 字节）";
        var markerBytes = Wire.Utf8.GetByteCount(marker);
        var keepBytes = Math.Max(0, targetBytes - markerBytes);
        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var runeText = rune.ToString();
            var size = Wire.Utf8.GetByteCount(runeText);
            if (used + size > keepBytes) break;
            sb.Append(runeText);
            used += size;
        }
        sb.Append(marker);
        return sb.ToString();
    }

    private static string SafeUtf8(byte[] data)
    {
        try { return Wire.Utf8.GetString(data); }
        catch (DecoderFallbackException) { return Encoding.UTF8.GetString(data); }
    }
}
