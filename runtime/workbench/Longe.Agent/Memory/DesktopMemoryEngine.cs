using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Memory;

// M11 (#215), D-102, D-107, Memory R-1..R-8.
// Composition of the shared Longe.Agent.Core memory kernel over desktop Longe.Agent's
// owner-protected SQLite store, local Journal archive source, and IStorageGate.

internal sealed class DesktopSessionArchiveSource(
    Func<string?, IReadOnlyList<PastSessionRecord>> sessionProvider) : ISessionArchiveSource
{
    public Task<IReadOnlyList<PastSessionRecord>> ListCandidateSessionsAsync(
        MemoryPartition actorPartition,
        bool includeCrossClient,
        bool includeCrossProject,
        string? excludeSessionId = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(sessionProvider(excludeSessionId));
    }
}

/// <summary>
/// Phase 2 conflict-resolution cluster merger backed by the user's selected desktop dialogue IModel,
/// strictly gated by <see cref="DesktopEgressTrustMapper.MaxAllowedSensitivity"/> (R-7 §2, A-11, D-107 #5).
/// </summary>
internal sealed class DesktopMemoryClusterMerger(IModel model, string sessionId) : IConsolidationClusterMerger
{
    public async Task<string?> MergeClusterAsync(
        IReadOnlyList<MemoryRecord> cluster,
        SensitivityLevel clusterMaxSensitivity,
        CancellationToken ct = default)
    {
        if (cluster.Count < 2) return null;
        var modelMax = DesktopEgressTrustMapper.MaxAllowedSensitivity(model);
        if (clusterMaxSensitivity > modelMax) return null;

        var sb = new StringBuilder();
        sb.AppendLine("请将以下同一分区、同一类别的相关个人记忆合并为一条简明、准确、保留所有关键事实与日期锚点的记忆正文。");
        sb.AppendLine("若条目间存在时间上的更新或冲突，以更新时间较晚的条目为准；只输出合并后的单条纯文本，不要输出标题、前缀、引号或额外解释：");
        foreach (var m in cluster.OrderBy(x => x.UpdatedAtUtc))
            sb.AppendLine($"- [{m.UpdatedAtUtc:yyyy-MM-dd}] {m.Content}");

        var turn = new Turn(
            Session: sessionId,
            Task: $"mem_consolidate_{Wire.Id()}",
            Step: "1/1/consolidate",
            Stage: Stage.Answer,
            Question: "保守合并相似记忆",
            Messages: [
                new Line("system", "你是个人记忆保守整理助手。仅基于给出的记忆条目去重并消解冲突，绝不编造新事实，只输出合并后的单条纯文本正文。"),
                new Line("user", sb.ToString())
            ],
            Sources: [],
            Target: null,
            Tools: [],
            Executor: "longe") { CacheRetryWatermark = clusterMaxSensitivity };

        var size = model.Measure(turn);
        if (size < 0 || size > model.Profile.MaxInput ||
            model.Profile.Capacity > 0 && (long)size + model.Profile.Reserve > model.Profile.Capacity)
            throw new DeskError("CAPACITY");
        model.Preflight(turn);
        ct.ThrowIfCancellationRequested();
        var reply = await model.BeginAsync(turn, _ => { }, ct).WaitAsync(ct).ConfigureAwait(false);
        var merged = reply.Text?.Trim();
        if (reply.Calls.Length != 0 || string.IsNullOrWhiteSpace(merged) || MemoryProvenanceGate.ExceedsContentLimit(merged))
            throw new DeskError("MODEL_ERROR");
        return merged;
    }
}

internal static class DesktopMemoryTools
{
    internal const string SaveMemory = "save_memory";
    internal const string ProposeMemory = "propose_memory";
    internal const string SearchPastSessions = PastSessionSearchToolContract.ToolName;

    internal static bool Known(string name) =>
        name is SaveMemory or ProposeMemory or SearchPastSessions;

    internal sealed record SaveMemoryArgs(
        string Content,
        long SourceSeq,
        string? Category = null,
        string? Scope = null);

    internal sealed record ProposeMemoryArgs(
        string Content,
        string? Category = null,
        string? Scope = null,
        long[]? SourceSeqs = null,
        string? Reason = null);

    internal sealed record SearchPastSessionsArgs(
        string Query,
        int? Limit = null);

    internal static JsonObject? Schema(string name) => name switch
    {
        SaveMemory => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = SaveMemory,
                ["description"] = "直存一条用户亲口键入的个人记忆（用户消息开头带有 [sourceSeq=N] 标记；程序会按空白归一化逐字核对 sourceSeq 对应的用户原话，工具输出或改写内容会被 422 拒收）。",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["content"] = new JsonObject { ["type"] = "string", ["description"] = "必须逐字出自 sourceSeq 用户原话的片段（不含 [sourceSeq=N] 前缀）" },
                        ["sourceSeq"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["description"] = "当前会话用户消息前缀 [sourceSeq=N] 中的正整数序号 N" },
                        ["category"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("preference", "context", "lesson", "status"), ["description"] = "记忆类别，默认 preference" },
                        ["scope"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("global", "project"), ["description"] = "global（全局个人）或 project（当前绑定项目）" }
                    },
                    ["required"] = new JsonArray("content", "sourceSeq"),
                    ["additionalProperties"] = false
                }
            }
        },
        ProposeMemory => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = ProposeMemory,
                ["description"] = "提交一条「建议记住」待确认记忆（适合多轮归纳结论、项目排障经验或避坑清单；写入待确认队列，不会自动注入，需经用户显式点击记住后生效）。",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["content"] = new JsonObject { ["type"] = "string", ["description"] = "拟建议用户记住的简明正文" },
                        ["category"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("preference", "context", "lesson", "status"), ["description"] = "记忆类别，默认 lesson" },
                        ["scope"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("global", "project"), ["description"] = "global 或 project（当前绑定项目）" },
                        ["sourceSeqs"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 }, ["description"] = "来源消息序号列表" },
                        ["reason"] = new JsonObject { ["type"] = "string", ["description"] = "为什么建议记住这条内容" }
                    },
                    ["required"] = new JsonArray("content", "reason"),
                    ["additionalProperties"] = false
                }
            }
        },
        SearchPastSessions => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = SearchPastSessions,
                ["description"] = PastSessionSearchToolContract.Description,
                // R-6 §2 / A-10: Strict schema exposing ONLY (query, limit?) — NEVER cross-project or cross-client flags!
                ["parameters"] = JsonNode.Parse(PastSessionSearchToolContract.ParametersJsonSchema)!.AsObject()
            }
        },
        _ => null
    };

    internal static bool TryValidate(ToolCall call, out string? error)
    {
        error = null;
        if (call.Name == SaveMemory)
        {
            if (!Contracts.TryParse<SaveMemoryArgs>(call, out var args, out var err))
            {
                error = "save_memory 参数无效：" + err;
                return false;
            }
            if (string.IsNullOrWhiteSpace(args!.Content) || args.SourceSeq < 1)
            {
                error = "save_memory 需要非空 content 与正整数 sourceSeq。";
                return false;
            }
            if (args.Category is not (null or "" or "preference" or "context" or "lesson" or "status"))
            {
                error = "save_memory 的 category 只能是 preference、context、lesson 或 status。";
                return false;
            }
            if (args.Scope is not (null or "" or "global" or "project"))
            {
                error = "save_memory 的 scope 只能是 global 或 project。";
                return false;
            }
            return true;
        }

        if (call.Name == ProposeMemory)
        {
            if (!Contracts.TryParse<ProposeMemoryArgs>(call, out var args, out var err))
            {
                error = "propose_memory 参数无效：" + err;
                return false;
            }
            if (string.IsNullOrWhiteSpace(args!.Content) || string.IsNullOrWhiteSpace(args.Reason))
            {
                error = "propose_memory 需要非空 content 与 reason。";
                return false;
            }
            if (args.Category is not (null or "" or "preference" or "context" or "lesson" or "status"))
            {
                error = "propose_memory 的 category 只能是 preference、context、lesson 或 status。";
                return false;
            }
            if (args.Scope is not (null or "" or "global" or "project"))
            {
                error = "propose_memory 的 scope 只能是 global 或 project。";
                return false;
            }
            return true;
        }

        if (call.Name == SearchPastSessions)
        {
            if (!Contracts.TryParse<SearchPastSessionsArgs>(call, out var args, out var err))
            {
                error = "search_past_sessions 参数无效（仅允许 query 和 limit）：" + err;
                return false;
            }
            if (string.IsNullOrWhiteSpace(args!.Query))
            {
                error = "search_past_sessions 需要非空 query。";
                return false;
            }
            if (args.Limit.HasValue && (args.Limit.Value < 1 || args.Limit.Value > MemoryPolicyDecisions.PastSessionMaxLimit))
            {
                error = $"search_past_sessions 的 limit 须在 1 到 {MemoryPolicyDecisions.PastSessionMaxLimit} 之间。";
                return false;
            }
            return true;
        }

        error = "不支持的记忆工具：" + call.Name;
        return false;
    }

    internal static MemoryCategory ParseCategory(string? raw, MemoryCategory fallback) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "preference" => MemoryCategory.Preference,
            "context" => MemoryCategory.Context,
            "lesson" => MemoryCategory.Lesson,
            "status" => MemoryCategory.Status,
            _ => fallback
        };
}

internal sealed class DesktopMemoryEngine : IDisposable
{
    internal const string LocalProfileId = "desktop-owner";

    internal DesktopSqliteMemoryStore Store { get; }
    internal MemoryProvenanceGate ProvenanceGate { get; }
    internal LexicalMemoryRetriever Retriever { get; }
    internal MemoryPromptProjector Projector { get; }
    internal SessionArchiveSearchService ArchiveSearch { get; }
    internal MemoryConsolidator Consolidator { get; }

    private readonly TimeProvider clock;

    internal DesktopMemoryEngine(
        string storeRoot,
        IStorageGate storageGate,
        Func<string?, IReadOnlyList<PastSessionRecord>> sessionFeed,
        TimeProvider clock)
    {
        this.clock = clock;
        Store = new DesktopSqliteMemoryStore(storeRoot, storageGate);
        ProvenanceGate = new MemoryProvenanceGate(Store, clock);
        Retriever = new LexicalMemoryRetriever(Store, embeddingProvider: null, timeProvider: clock);
        Projector = new MemoryPromptProjector(Store, Retriever, clock);
        ArchiveSearch = new SessionArchiveSearchService(new DesktopSessionArchiveSource(sessionFeed));
        Consolidator = new MemoryConsolidator(Store, clusterMerger: null, timeProvider: clock);
    }

    internal MemoryConsolidator CreateConsolidator(IConsolidationClusterMerger? merger, IConsolidationBoundary boundary) =>
        new(Store, merger, clock) { Boundary = boundary };

    internal static string LocalTimeZoneId()
    {
        var id = TimeZoneInfo.Local.Id;
        return string.IsNullOrWhiteSpace(id) ? MemoryTimeAnchorParser.DefaultTimeZoneId : id;
    }

    public void Dispose() => Store.Dispose();
}
