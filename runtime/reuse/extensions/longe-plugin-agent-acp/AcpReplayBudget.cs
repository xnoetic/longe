using System.Text;

namespace LongePlugins.AgentAcp;

/// <summary>
/// R-54 (#231). Authorized message projected from ContextView.Authorized for bounded ACP session replay.
/// Callers must exclude revoked turns, D-39 erased attachment bytes, and D-85/D-89 cold-review entries.
/// </summary>
internal sealed record AcpReplayMessage(
    string Role,
    string Content,
    bool HasToolCalls = false,
    string? ToolCallId = null,
    string[]? OpenCallIds = null,
    bool Revoked = false,
    bool ColdReview = false,
    bool AttachmentErased = false);

internal sealed record AcpReplayBudgetConfig(
    int ContextWindowTokens = 200_000,
    double HistoryTokenShare = 0.25,
    int MaxUtf8Bytes = 160 * 1024,
    int MinHistoryFloorBytes = 8 * 1024,
    int MaxToolOutputBytes = 4 * 1024,
    int ClippedToolOutputBytes = 1 * 1024)
{
    internal int TokenBudget => Math.Max(1, (int)Math.Floor(Math.Max(1, ContextWindowTokens) * Math.Clamp(HistoryTokenShare, 0.05, 0.9)));
}

internal sealed record AcpReplayOutcome(
    string Prompt,
    AcpReplayMessage[] KeptMessages,
    int TokenBudget,
    int EstimatedTokens,
    int HistoryByteBudget,
    int Utf8Bytes,
    int DroppedMessages,
    int DroppedUserGroups,
    int TrimmedToolOutputs,
    int ExcludedUnauthorized,
    bool LatestExceededBudget);

/// <summary>
/// R-54 (#231). Token (25% window default) + UTF-8 byte dual-budget replay truncator for ACP session rebuilds.
/// Keeps the latest user message verbatim, trims old oversized tool outputs first, and drops earliest whole
/// user-message boundaries so tool call/result pairs are never torn apart.
/// </summary>
internal static class AcpReplayBudget
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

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

    internal static AcpReplayOutcome Build(
        string systemPrompt,
        IReadOnlyList<AcpReplayMessage> authorizedHistory,
        string latestUserPrompt,
        AcpReplayBudgetConfig? config = null)
    {
        var cfg = config ?? new();
        var systemBytes = Utf8.GetByteCount(systemPrompt);
        var maxBytes = Math.Max(1, cfg.MaxUtf8Bytes);
        var floorBytes = Math.Clamp(cfg.MinHistoryFloorBytes, 0, maxBytes);
        var historyByteBudget = Math.Max(floorBytes, maxBytes - systemBytes);
        var tokenBudget = cfg.TokenBudget;

        var excluded = 0;
        var cleanHistory = new List<AcpReplayMessage>(authorizedHistory.Count);
        foreach (var msg in authorizedHistory)
        {
            if (msg.Revoked || msg.ColdReview)
            {
                excluded++;
                continue;
            }
            if (msg.AttachmentErased)
            {
                excluded++;
                cleanHistory.Add(msg with { Content = "（已删除的附件内容已略去）" });
                continue;
            }
            if (msg.Role is "user" or "assistant" or "tool")
                cleanHistory.Add(msg);
        }

        var latest = new AcpReplayMessage("user", latestUserPrompt);
        var groups = GroupByUserBoundary(cleanHistory);

        bool Fits(out string rendered, out int estTokens, out int totalBytes)
        {
            var merged = Flatten(groups, latest);
            rendered = Render(merged);
            estTokens = merged.Sum(m => 4 + EstimateTokens(m.Content));
            totalBytes = Utf8.GetByteCount(rendered);
            return estTokens <= tokenBudget && totalBytes <= historyByteBudget;
        }

        var trimmed = 0;
        var droppedGroups = 0;
        var droppedMessages = 0;

        var fits = Fits(out var prompt, out var tokens, out var bytes);
        if (!fits)
        {
            for (var g = 0; g < groups.Count && !fits; g++)
            {
                var grp = groups[g];
                for (var m = 0; m < grp.Count && !fits; m++)
                {
                    var item = grp[m];
                    if (item.Role != "tool") continue;
                    var rawBytes = Utf8.GetByteCount(item.Content);
                    if (rawBytes <= cfg.MaxToolOutputBytes) continue;
                    var clipped = ClipUtf8(item.Content, cfg.ClippedToolOutputBytes, rawBytes);
                    if (clipped == item.Content) continue;
                    grp[m] = item with { Content = clipped };
                    trimmed++;
                    fits = Fits(out prompt, out tokens, out bytes);
                }
            }
        }

        if (!fits)
        {
            while (groups.Count > 0 && !fits)
            {
                droppedMessages += groups[0].Count;
                groups.RemoveAt(0);
                droppedGroups++;
                fits = Fits(out prompt, out tokens, out bytes);
            }
        }

        var kept = Flatten(groups, latest).ToArray();
        return new AcpReplayOutcome(
            prompt,
            kept,
            tokenBudget,
            tokens,
            historyByteBudget,
            bytes,
            droppedMessages,
            droppedGroups,
            trimmed,
            excluded,
            LatestExceededBudget: !fits);
    }

    private static List<List<AcpReplayMessage>> GroupByUserBoundary(List<AcpReplayMessage> history)
    {
        List<List<AcpReplayMessage>> groups = [];
        List<AcpReplayMessage>? current = null;
        var openCalls = new HashSet<string>(StringComparer.Ordinal);

        foreach (var msg in history)
        {
            if (msg.Role == "user" && (current == null || openCalls.Count == 0))
            {
                current = [];
                groups.Add(current);
            }
            else if (current == null)
            {
                current = [];
                groups.Add(current);
            }

            current.Add(msg);
            if (msg.Role == "assistant" && msg.OpenCallIds is { Length: > 0 } ids)
            {
                foreach (var id in ids)
                    if (!string.IsNullOrEmpty(id)) openCalls.Add(id);
            }
            else if (msg.Role == "tool" && !string.IsNullOrEmpty(msg.ToolCallId))
            {
                openCalls.Remove(msg.ToolCallId);
            }
        }
        return groups;
    }

    private static List<AcpReplayMessage> Flatten(List<List<AcpReplayMessage>> groups, AcpReplayMessage latest)
    {
        var list = new List<AcpReplayMessage>(groups.Sum(g => g.Count) + 1);
        foreach (var g in groups) list.AddRange(g);
        list.Add(latest);
        return list;
    }

    private static string Render(List<AcpReplayMessage> messages)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            var isLatest = i == messages.Count - 1;
            var label = isLatest ? "用户这次说：" : m.Role switch
            {
                "user" => "用户之前说：",
                "assistant" => "之前的答复：",
                _ => "之前的工具输出："
            };
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(label).Append('\n').Append(m.Content).Append('\n');
        }
        return sb.ToString();
    }

    private static string ClipUtf8(string value, int targetBytes, int originalBytes)
    {
        var marker = $"\n…（已裁剪旧工具输出，原 {originalBytes} 字节）";
        var keep = Math.Max(0, targetBytes - Utf8.GetByteCount(marker));
        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var s = rune.ToString();
            var sz = Utf8.GetByteCount(s);
            if (used + sz > keep) break;
            sb.Append(s);
            used += sz;
        }
        sb.Append(marker);
        return sb.ToString();
    }
}
