using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Longe.Agent;
using Longe.Core;
using Suban;

namespace Longe.Host;

// D-143, Shiye S-33 / S-34 / R-25 / R-26.
// Global cache of the last-used and recently-used Agents for Shiye Notes one-click Suban typesetting,
// plus trusted Host orchestration calling the selected Agent and rendering canonical HTML via Suban.Core.

public sealed record SubanRecentAgentEntry(
    string AgentId,
    DateTimeOffset LastUsedAt,
    int Count = 1);

public sealed record SubanAgentCacheState(
    string LastAgentId = "longe",
    int LastCount = 0,
    SubanRecentAgentEntry[]? RecentAgents = null,
    bool AutoRunOnPick = true,
    long Revision = 0)
{
    public static readonly SubanAgentCacheState Default = new("longe", 0, [], true, 0);
}

public sealed record SubanAgentsStateResponse(
    SubanAgentDescriptor[] Agents,
    SubanAgentCacheState Cache,
    string EffectiveLastAgentId);

public sealed record SubanAgentPreferenceInput(
    string? SelectAgentId = null,
    bool ClearRecent = false,
    bool? AutoRunOnPick = null);

public sealed record NoteSubanTypesetInput(
    string BookId,
    string NoteId,
    string? AgentId = null,
    string? ProfileHint = null);

public sealed record PersistedNoteSubanPayload(
    string NoteDigest,
    string AgentId,
    string AgentLabel,
    string Profile,
    string ProfileLabel,
    string BodyClass,
    string SubanMarkdown,
    string HtmlHans,
    string HtmlHant,
    int SourceChars,
    int RenderedChars,
    bool ExactTextPreserved,
    string[] Features,
    string TypesetAt);

public sealed record NoteSubanTypesetResponse(
    bool Ok,
    bool Stale,
    string BookId,
    string NoteId,
    PersistedNoteSubanPayload Result,
    SubanAgentsStateResponse AgentsState);

/// <summary>D-143, Shiye R-26. Pure deterministic LRU global cache operations for Shiye Suban Agents.</summary>
public static class NoteSubanAgentCache
{
    public const int MaxRecent = 4;
    public const int MaxAgentIdLength = 160;

    public static bool IsValidAgentId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > MaxAgentIdLength) return false;
        foreach (var ch in id)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch)) return false;
        }
        return true;
    }

    public static SubanAgentCacheState Normalize(SubanAgentCacheState? raw)
    {
        if (raw == null) return SubanAgentCacheState.Default;
        var last = IsValidAgentId(raw.LastAgentId) ? raw.LastAgentId.Trim() : "longe";
        var seen = new HashSet<string>(StringComparer.Ordinal) { last };
        var recent = new List<SubanRecentAgentEntry>(MaxRecent);
        if (raw.RecentAgents != null)
        {
            foreach (var entry in raw.RecentAgents)
            {
                if (entry == null || !IsValidAgentId(entry.AgentId)) continue;
                var cleanId = entry.AgentId.Trim();
                if (!seen.Add(cleanId)) continue;
                recent.Add(new SubanRecentAgentEntry(cleanId, entry.LastUsedAt, Math.Max(0, entry.Count)));
                if (recent.Count >= MaxRecent) break;
            }
        }
        return new SubanAgentCacheState(
            LastAgentId: last,
            LastCount: Math.Max(0, raw.LastCount),
            RecentAgents: [.. recent],
            AutoRunOnPick: raw.AutoRunOnPick,
            Revision: Math.Max(0, raw.Revision));
    }

    /// <summary>Records selecting or executing <paramref name="agentId"/> as the global last-used Agent,
    /// pushing the previous last-used Agent to the front of <c>RecentAgents</c> (deduplicated, capped at 4).</summary>
    public static SubanAgentCacheState RecordUse(
        SubanAgentCacheState? current,
        string agentId,
        DateTimeOffset now,
        bool incrementCount)
    {
        if (!IsValidAgentId(agentId))
            throw new HostError("BAD_INPUT", 400);
        var state = Normalize(current);
        var target = agentId.Trim();
        var existingRecent = (state.RecentAgents ?? []).ToList();
        var priorEntry = existingRecent.FirstOrDefault(r => string.Equals(r.AgentId, target, StringComparison.Ordinal));
        var nextRecent = new List<SubanRecentAgentEntry>(MaxRecent);

        if (!string.Equals(state.LastAgentId, target, StringComparison.Ordinal))
        {
            nextRecent.Add(new SubanRecentAgentEntry(
                state.LastAgentId,
                now.AddSeconds(-1),
                Math.Max(0, state.LastCount)));
        }

        foreach (var item in existingRecent)
        {
            if (string.Equals(item.AgentId, target, StringComparison.Ordinal) ||
                string.Equals(item.AgentId, state.LastAgentId, StringComparison.Ordinal))
                continue;
            nextRecent.Add(item);
            if (nextRecent.Count >= MaxRecent) break;
        }

        int nextCount;
        if (string.Equals(state.LastAgentId, target, StringComparison.Ordinal))
            nextCount = incrementCount ? state.LastCount + 1 : state.LastCount;
        else
            nextCount = (priorEntry?.Count ?? 0) + (incrementCount ? 1 : 0);

        return state with
        {
            LastAgentId = target,
            LastCount = nextCount,
            RecentAgents = [.. nextRecent.Take(MaxRecent)]
        };
    }

    public static SubanAgentCacheState ClearRecent(SubanAgentCacheState? current)
    {
        var state = Normalize(current);
        return state with { RecentAgents = [] };
    }

    public static SubanAgentCacheState SetAutoRun(SubanAgentCacheState? current, bool autoRunOnPick)
    {
        var state = Normalize(current);
        return state with { AutoRunOnPick = autoRunOnPick };
    }

    /// <summary>Resolves which Agent should be shown as the active default given the current live catalog.</summary>
    public static string ResolveEffectiveLast(SubanAgentCacheState? current, IReadOnlyList<SubanAgentDescriptor> catalog)
    {
        var state = Normalize(current);
        if (catalog.Any(a => a.Ready && string.Equals(a.Id, state.LastAgentId, StringComparison.Ordinal)))
            return state.LastAgentId;
        if (state.RecentAgents != null)
        {
            foreach (var rec in state.RecentAgents)
            {
                if (catalog.Any(a => a.Ready && string.Equals(a.Id, rec.AgentId, StringComparison.Ordinal)))
                    return rec.AgentId;
            }
        }
        return catalog.FirstOrDefault(a => a.Ready)?.Id ?? state.LastAgentId;
    }
}

/// <summary>D-143, Shiye R-26. Additive profile-scoped global storage for Shiye Suban Agent cache
/// (<c>shiye-suban-agents-v1.json</c>), kept independent of <c>shell-preferences-v1.json</c> for rollback safety.</summary>
internal sealed class NoteSubanAgentSettings(string home)
{
    private const string FileName = "shiye-suban-agents-v1.json";
    private readonly Lock gate = new();

    internal SubanAgentCacheState Read()
    {
        lock (gate)
        {
            var info = new FileInfo(Path.Combine(home, FileName));
            if (!info.Exists && info.LinkTarget == null && !Directory.Exists(info.FullName))
                return SubanAgentCacheState.Default;
            try
            {
                var loaded = DevelopmentProfile.Load(home, FileName, 16 * 1024, HostJsonContext.Strict.SubanAgentCacheState);
                return NoteSubanAgentCache.Normalize(loaded);
            }
            catch (JsonException)
            {
                return SubanAgentCacheState.Default;
            }
        }
    }

    internal SubanAgentCacheState Update(Func<SubanAgentCacheState, SubanAgentCacheState> transform)
    {
        lock (gate)
        {
            var current = Read();
            var updated = NoteSubanAgentCache.Normalize(transform(current));
            var next = updated with { Revision = Math.Max(1, current.Revision + 1) };
            DevelopmentProfile.Store(home, FileName, next, HostJsonContext.Strict.SubanAgentCacheState);
            return next;
        }
    }
}

/// <summary>Seam for invoking the selected Agent for Suban typesetting (production uses <see cref="AgentDesk"/>).</summary>
internal interface INoteSubanExecutor
{
    SubanAgentDescriptor[] DescribeAgents();
    Task<SubanAgentExecutionResult> ExecuteAsync(
        string agentId,
        string title,
        string body,
        string? profileHint,
        CancellationToken cancellationToken);
}

internal sealed class DeskNoteSubanExecutor(Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk) : INoteSubanExecutor
{
    public SubanAgentDescriptor[] DescribeAgents()
    {
        if (borrowDesk == null) return FallbackAgents();
        var (desk, lease) = borrowDesk();
        using (lease)
        {
            return desk?.DescribeSubanAgents() ?? FallbackAgents();
        }
    }

    public async Task<SubanAgentExecutionResult> ExecuteAsync(
        string agentId,
        string title,
        string body,
        string? profileHint,
        CancellationToken cancellationToken)
    {
        if (borrowDesk == null)
            throw new HostError("SUBAN_AGENT_UNAVAILABLE", 409);
        var (desk, lease) = borrowDesk();
        using (lease)
        {
            if (desk == null)
                throw new HostError("SUBAN_AGENT_UNAVAILABLE", 409);
            return await desk.RunSubanTypesetAsync(agentId, title, body, profileHint, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static SubanAgentDescriptor[] FallbackAgents()
    {
        var list = new List<SubanAgentDescriptor>
        {
            new("longe", "Longe Agent", "LG", "4", "workbench", "Longe 工作台", "默认路由",
                "工作台尚未启动或未配置模型", false, "请先打开工作台并配置模型提供方"),
            new("liupei", "六辔 Agent", "辔", "5", "workbench", "Longe 工作台", "逐句核对",
                "工作台尚未启动或未配置模型", false, "请先打开工作台并配置模型提供方")
        };
        foreach (var kind in LocalAgents.All)
        {
            var found = LocalAgents.Find(kind.Program) != null;
            var (shortMark, tone) = kind.Id switch { "claude" => ("CC", "0"), "codex" => ("CX", "3"), _ => ("pi", "2") };
            list.Add(new SubanAgentDescriptor(
                kind.Id, kind.Label, shortMark, tone, "local", "本机已装 Agent",
                found ? "本机 CLI" : "未安装",
                found ? kind.Description : $"这台电脑上还没装 {kind.Label}",
                false, found ? "请先打开工作台，再用它排印" : $"本机未检测到 {kind.Program}"));
        }
        return [.. list];
    }
}

internal sealed partial class NoteSubanService(
    ApplicationCenter center,
    NoteSubanAgentSettings agentSettings,
    StorageHealth health,
    INoteSubanExecutor executor,
    TimeProvider? clock = null)
{
    private const int MaxNoteInputChars = 120_000;
    // Longer than an installed Agent's own 3 minutes and shorter than the shell's wait, so the exact cause arrives first.
    private static readonly TimeSpan AgentLimit = TimeSpan.FromSeconds(210);
    private readonly ConcurrentDictionary<(string Book, string Note), byte> running = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private static readonly ScriptTables Scripts = ScriptTables.LoadDefault();

    internal SubanAgentsStateResponse GetAgentsState()
    {
        var agents = executor.DescribeAgents();
        var cache = agentSettings.Read();
        var effective = NoteSubanAgentCache.ResolveEffectiveLast(cache, agents);
        return new SubanAgentsStateResponse(agents, cache, effective);
    }

    internal SubanAgentsStateResponse UpdatePreference(SubanAgentPreferenceInput input)
    {
        var agents = executor.DescribeAgents();
        if (input.SelectAgentId != null)
        {
            var target = input.SelectAgentId.Trim();
            if (!NoteSubanAgentCache.IsValidAgentId(target))
                throw new HostError("BAD_INPUT", 400);
            var matched = agents.FirstOrDefault(a => string.Equals(a.Id, target, StringComparison.Ordinal));
            if (matched == null)
                throw new HostError("BAD_INPUT", 400);
            if (!matched.Ready)
                throw new HostError("SUBAN_AGENT_UNAVAILABLE", 409, matched.UnavailableReason ?? $"{matched.Label} 当前不可用");
        }

        var now = time.GetUtcNow();
        var updated = health.Save(() => agentSettings.Update(state =>
        {
            var next = state;
            if (input.ClearRecent)
                next = NoteSubanAgentCache.ClearRecent(next);
            if (input.AutoRunOnPick.HasValue)
                next = NoteSubanAgentCache.SetAutoRun(next, input.AutoRunOnPick.Value);
            if (input.SelectAgentId != null)
                next = NoteSubanAgentCache.RecordUse(next, input.SelectAgentId.Trim(), now, incrementCount: false);
            return next;
        }));
        var effective = NoteSubanAgentCache.ResolveEffectiveLast(updated, agents);
        return new SubanAgentsStateResponse(agents, updated, effective);
    }

    /// <summary>R-25. One run per note: leaving the progress strip does not stop the Agent, so a second click
    /// must not start another one that later overwrites the first.</summary>
    internal async Task<NoteSubanTypesetResponse> TypesetNoteAsync(
        NoteSubanTypesetInput input,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(input.BookId) || string.IsNullOrWhiteSpace(input.NoteId))
            throw new HostError("BAD_INPUT", 400);
        var key = (input.BookId, input.NoteId);
        if (!running.TryAdd(key, 0))
            throw new HostError("SUBAN_BUSY", 409, "这篇笔记还在排印，排完会自动保存，请稍候");
        try { return await TypesetOnceAsync(input, cancellationToken).ConfigureAwait(false); }
        finally { running.TryRemove(key, out _); }
    }

    private async Task<NoteSubanTypesetResponse> TypesetOnceAsync(
        NoteSubanTypesetInput input,
        CancellationToken cancellationToken)
    {

        var agents = executor.DescribeAgents();
        var currentCache = agentSettings.Read();
        var requestedAgent = string.IsNullOrWhiteSpace(input.AgentId)
            ? NoteSubanAgentCache.ResolveEffectiveLast(currentCache, agents)
            : input.AgentId.Trim();

        if (!NoteSubanAgentCache.IsValidAgentId(requestedAgent))
            throw new HostError("BAD_INPUT", 400);
        var chosen = agents.FirstOrDefault(a => string.Equals(a.Id, requestedAgent, StringComparison.Ordinal));
        if (chosen == null)
            throw new HostError("BAD_INPUT", 400);
        if (!chosen.Ready)
            throw new HostError("SUBAN_AGENT_UNAVAILABLE", 409, chosen.UnavailableReason ?? $"{chosen.Label} 当前不可用");

        var note = await center.ReadBundledShiyeNoteAsync(input.BookId, input.NoteId, cancellationToken)
            .ConfigureAwait(false);
        if (note.IsHighlight)
            throw new HostError("BAD_INPUT", 400, "划线条目暂不支持直接素版排印");
        if (string.IsNullOrWhiteSpace(note.Body))
            throw new HostError("SUBAN_NOTE_EMPTY", 400, "笔记内容为空，先写下正文再排印");
        if (note.Body.Length > MaxNoteInputChars)
            throw new HostError("SUBAN_NOTE_TOO_LARGE", 413, "单篇笔记过长，请分段后再素版排印");

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(AgentLimit);
        SubanAgentExecutionResult execResult;
        try
        {
            execResult = await executor.ExecuteAsync(
                chosen.Id, note.Title, note.Body, input.ProfileHint, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HostError("SUBAN_TIMEOUT", 504, $"{chosen.Label} 太久没有排完，已停止。可以重试或换一位 Agent");
        }

        var (profile, markdown) = ParseAgentOutput(execResult.RawOutput, input.ProfileHint);
        var (renderedHans, renderedHant) = Render(note.Title, markdown, profile, execResult.AgentLabel);
        var (sourceChars, renderedChars, exactPreserved) = CompareText(note.Title, note.Body, markdown);

        var now = time.GetUtcNow();
        var payload = new PersistedNoteSubanPayload(
            NoteDigest: note.Digest,
            AgentId: chosen.Id,
            AgentLabel: execResult.AgentLabel,
            Profile: renderedHans.Profile.ToString(),
            ProfileLabel: ProfileLabelOf(renderedHans.Profile),
            BodyClass: renderedHans.BodyClass,
            SubanMarkdown: markdown,
            HtmlHans: renderedHans.Html,
            HtmlHant: renderedHant.Html,
            SourceChars: sourceChars,
            RenderedChars: renderedChars,
            ExactTextPreserved: exactPreserved,
            Features: renderedHans.Features.ToArray(),
            TypesetAt: now.ToString("O"));

        var serialized = JsonSerializer.Serialize(payload, HostJsonContext.Strict.PersistedNoteSubanPayload);
        var stale = await center.SaveBundledShiyeNoteSubanAsync(input.BookId, input.NoteId, serialized, cancellationToken)
            .ConfigureAwait(false);

        // Update global last/recent Agent cache after successful typeset.
        var updatedCache = health.Save(() => agentSettings.Update(
            state => NoteSubanAgentCache.RecordUse(state, chosen.Id, now, incrementCount: true)));
        var effectiveLast = NoteSubanAgentCache.ResolveEffectiveLast(updatedCache, agents);

        return new NoteSubanTypesetResponse(
            Ok: true,
            Stale: stale,
            BookId: input.BookId,
            NoteId: input.NoteId,
            Result: payload,
            AgentsState: new SubanAgentsStateResponse(agents, updatedCache, effectiveLast));
    }

    internal static (ReadingProfile Profile, string Markdown) ParseAgentOutput(string rawOutput, string? profileHint)
    {
        var text = (rawOutput ?? "").Replace("\r\n", "\n").Trim();
        // Strip outer markdown fence if the model wrapped the whole output in ```...```.
        var fenceMatch = OuterFence().Match(text);
        if (fenceMatch.Success)
            text = fenceMatch.Groups[1].Value.Trim();

        var parsedProfile = ParseProfileName(profileHint);
        var lines = text.Split('\n');
        var bodyStart = 0;

        if (lines.Length > 0)
        {
            var header = ProfileHeader().Match(lines[0].Trim());
            if (header.Success)
            {
                var declared = ParseProfileName(header.Groups[1].Value);
                if (declared != ReadingProfile.Auto) parsedProfile = declared;
                bodyStart = 1;
                while (bodyStart < lines.Length && string.IsNullOrWhiteSpace(lines[bodyStart])) bodyStart++;
                if (bodyStart < lines.Length && lines[bodyStart].Trim() == "---")
                {
                    bodyStart++;
                    while (bodyStart < lines.Length && string.IsNullOrWhiteSpace(lines[bodyStart])) bodyStart++;
                }
            }
        }

        var markdown = string.Join('\n', lines[bodyStart..]).Trim();
        if (markdown.Length == 0)
            markdown = text;
        return (parsedProfile, markdown);
    }

    /// <summary>R-25. Both scripts come from the one Markdown that is saved. A draft Suban cannot typeset is refused,
    /// so the earlier result stays and nobody is told an Agent made a page it did not make.</summary>
    private static (RenderedSubanFragment Hans, RenderedSubanFragment Hant) Render(
        string title, string markdown, ReadingProfile profile, string agentLabel)
    {
        RenderedSubanFragment One(ReadingProfile use, string lang) => SubanFragmentRenderer.RenderMarkdown(
            title: title, markdown: markdown, profile: use, lang: lang, scripts: Scripts,
            enableFootnotes: true, enableRuby: true);
        try
        {
            var hans = One(profile, Script.Hans);
            return (hans, One(hans.Profile, Script.Hant));
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            throw new HostError("SUBAN_RENDER_FAILED", 422,
                $"{agentLabel} 给出的排版稿素版排不出来，这次没有保存。原文和之前的素版都没动，可以重试或换一位 Agent");
        }
    }

    private static ReadingProfile ParseProfileName(string? name) => (name ?? "").Trim().ToLowerInvariant() switch
    {
        "classical" or "古籍" => ReadingProfile.Classical,
        "novel" or "小说" or "章回" => ReadingProfile.Novel,
        "modernprose" or "modern" or "现代" => ReadingProfile.ModernProse,
        "poetry" or "诗词" or "诗" => ReadingProfile.Poetry,
        "drama" or "戏曲" or "剧本" => ReadingProfile.Drama,
        "multilingual" or "对照" => ReadingProfile.Multilingual,
        _ => ReadingProfile.Auto
    };

    internal static string ProfileLabelOf(ReadingProfile profile) => profile switch
    {
        ReadingProfile.Classical => "古籍评注 · Classical",
        ReadingProfile.Novel => "章回小说 · Novel",
        ReadingProfile.Poetry => "诗词韵文 · Poetry",
        ReadingProfile.Drama => "戏曲脚本 · Drama",
        ReadingProfile.Multilingual => "双本对照 · Multilingual",
        _ => "现代精排 · ModernProse"
    };

    /// <summary>R-25. The note and the typeset draft must read the same once the marks an Agent may add are gone:
    /// heading and quote marks, rules, and the 诗 / 剧本 fences. Any other difference, in any single character, counts.</summary>
    internal static (int SourceChars, int RenderedChars, bool Exact) CompareText(string title, string source, string markdown)
    {
        var before = PlainText(source);
        var after = PlainText(markdown);
        if (!string.Equals(before, after, StringComparison.Ordinal) &&
            FirstTitle().Match(markdown.TrimStart()) is { Success: true } lead &&
            string.Equals(PlainText(lead.Groups[1].Value), PlainText(title), StringComparison.Ordinal))
        {
            // The draft opens by repeating the note title, which the note body does not hold.
            after = PlainText(markdown.TrimStart()[lead.Length..]);
        }
        return (before.EnumerateRunes().Count(), after.EnumerateRunes().Count(),
            string.Equals(before, after, StringComparison.Ordinal));
    }

    private static string PlainText(string text)
    {
        var kept = new System.Text.StringBuilder(text.Length);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line == "---" || Fence().IsMatch(line)) continue;
            foreach (var ch in LeadingMark().Replace(line, ""))
                if (!char.IsWhiteSpace(ch)) kept.Append(ch);
        }
        return kept.ToString();
    }

    [GeneratedRegex(@"^```[a-zA-Z0-9_-]*\n([\s\S]*?)\n```$")]
    private static partial Regex OuterFence();

    [GeneratedRegex(@"^PROFILE\s*[:：]\s*([A-Za-z\u4e00-\u9fff]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ProfileHeader();

    [GeneratedRegex(@"^(?:#{1,6}\s+|>\s*)")]
    private static partial Regex LeadingMark();

    [GeneratedRegex(@"^:::\s*(?:诗|剧本)?$")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^#[ \t]+([^\n]+)")]
    private static partial Regex FirstTitle();
}

internal static class NoteSubanRoutes
{
    private static void Trusted(HttpRequest request)
    {
        if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
    }

    internal static void Map(WebApplication app, NoteSubanService service)
    {
        app.MapGet("/api/shiye/suban/agents", (HttpRequest request) =>
        {
            Trusted(request);
            return Results.Json(service.GetAgentsState(), HostJsonContext.Strict.SubanAgentsStateResponse);
        });

        app.MapPost("/api/shiye/suban/agent-preference", (SubanAgentPreferenceInput input, HttpRequest request) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            return Results.Json(service.UpdatePreference(input), HostJsonContext.Strict.SubanAgentsStateResponse);
        });

        app.MapPost("/api/shiye/suban/typeset", async (NoteSubanTypesetInput input, HttpRequest request, CancellationToken token) =>
        {
            Trusted(request);
            if (input == null) throw new HostError("BAD_INPUT", 400);
            var res = await service.TypesetNoteAsync(input, token).ConfigureAwait(false);
            return Results.Json(res, HostJsonContext.Strict.NoteSubanTypesetResponse);
        });
    }
}
