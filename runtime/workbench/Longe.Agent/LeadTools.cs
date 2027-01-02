using System.Text.Json.Nodes;

namespace Longe.Agent;

// Collaboration CR-30..CR-34 · #232.
// Model-facing schemas, validation, and structured results for Lead Coordinator's
// physically stripped 5-tool catalog: decompose, dispatch, read_child_status, follow_up, summarize.
internal sealed record LeadDecomposeSubtask(
    string Id,
    string Title,
    string[]? DependsOn = null);

internal sealed record LeadDecomposeArgs(
    string Goal,
    LeadDecomposeSubtask[] Subtasks);

internal sealed record LeadDispatchToolArgs(
    string Goal,
    string[] AcceptanceCriteria,
    string[] ForbiddenPaths,
    int BudgetCapRequests,
    long BudgetCapTokens,
    string[] SeamInvariants,
    string Destination,
    AccessMode RequestedAccessMode,
    bool IsWrite,
    string? ChildSessionId = null,
    string? WorktreePath = null,
    string[]? LeasePaths = null,
    string[]? DependsOnChildIds = null,
    string? Prompt = null);

internal sealed record LeadReadChildStatusArgs(string? ChildSessionId = null);

internal sealed record LeadFollowUpToolArgs(
    string ChildSessionId,
    string Instruction,
    bool? InvalidateOutput = null);

internal sealed record LeadSummarizeToolArgs(string? Note = null);

internal sealed record LeadToolDecomposeResult(bool Ok, string Code, string Goal, LeadDecomposeSubtask[] Subtasks);
internal sealed record LeadToolDispatchResult(bool Ok, string Code, LeadChildRef? Child = null, AccessMode? EffectiveMode = null, bool ChildStarted = false);
internal sealed record LeadToolStatusResult(bool Ok, string Code, LeadChildRef? Child = null, LeadChildRef[]? Children = null);
internal sealed record LeadToolFollowUpResult(bool Ok, string Code, LeadChildRef? Child = null, string[]? InvalidatedChildIds = null, bool ChildStarted = false);
internal sealed record LeadToolSummarizeResult(bool Ok, LeadGroupedSummary Grouped);

internal static class LeadTools
{
    internal const string Decompose = "decompose";
    internal const string Dispatch = "dispatch";
    internal const string ReadChildStatus = "read_child_status";
    internal const string FollowUp = "follow_up";
    internal const string Summarize = "summarize";

    internal static bool Known(string name) => LeadToolCatalog.IsAllowedName(name);

    internal static bool HasCycle(LeadDecomposeSubtask[] subtasks)
    {
        var byId = new Dictionary<string, LeadDecomposeSubtask>(StringComparer.Ordinal);
        foreach (var st in subtasks)
        {
            if (string.IsNullOrWhiteSpace(st.Id) || !byId.TryAdd(st.Id, st)) return true;
        }
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 0=unvisited, 1=visiting, 2=done
        bool Dfs(string id)
        {
            if (state.TryGetValue(id, out var s)) return s == 1;
            state[id] = 1;
            if (byId.TryGetValue(id, out var node) && node.DependsOn is { Length: > 0 } deps)
            {
                foreach (var dep in deps)
                {
                    if (!byId.ContainsKey(dep) || Dfs(dep)) return true;
                }
            }
            state[id] = 2;
            return false;
        }
        foreach (var id in byId.Keys)
        {
            if (Dfs(id)) return true;
        }
        return false;
    }

    internal static bool TryValidate(ToolCall call, out string? error)
    {
        error = null;
        switch (call.Name)
        {
            case Decompose:
                if (!Contracts.TryParse<LeadDecomposeArgs>(call, out var dec, out var decErr))
                {
                    error = $"decompose 参数无效：{decErr}";
                    return false;
                }
                if (string.IsNullOrWhiteSpace(dec!.Goal) || dec.Subtasks is not { Length: > 0 })
                {
                    error = "decompose 须提供非空 goal 与至少一条 subtasks。";
                    return false;
                }
                if (dec.Subtasks.Any(s => string.IsNullOrWhiteSpace(s.Id) || string.IsNullOrWhiteSpace(s.Title)))
                {
                    error = "decompose 每条子任务须包含非空 id 与 title。";
                    return false;
                }
                if (HasCycle(dec.Subtasks))
                {
                    error = "decompose 子任务依赖存在缺失节点、重复 id 或循环依赖（DEPENDENCY_CYCLE）。";
                    return false;
                }
                return true;

            case Dispatch:
                if (!Contracts.TryParse<LeadDispatchToolArgs>(call, out var disp, out var dispErr))
                {
                    error = $"dispatch 参数无效：{dispErr}";
                    return false;
                }
                if (string.IsNullOrWhiteSpace(disp!.Goal) ||
                    disp.AcceptanceCriteria is not { Length: > 0 } ||
                    disp.ForbiddenPaths == null ||
                    disp.BudgetCapRequests <= 0 || disp.BudgetCapTokens <= 0 ||
                    disp.SeamInvariants is not { Length: > 0 } ||
                    string.IsNullOrWhiteSpace(disp.Destination))
                {
                    error = "dispatch 缺少完整可见简报（goal、acceptanceCriteria、forbiddenPaths、budgetCapRequests/Tokens、seamInvariants、destination）。";
                    return false;
                }
                if (disp.ChildSessionId != null && !Wire.ValidId(disp.ChildSessionId))
                {
                    error = "dispatch 的 childSessionId 非法。";
                    return false;
                }
                return true;

            case ReadChildStatus:
                if (!Contracts.TryParse<LeadReadChildStatusArgs>(call, out var st, out var stErr))
                {
                    error = $"read_child_status 参数无效：{stErr}";
                    return false;
                }
                if (st!.ChildSessionId != null && !Wire.ValidId(st.ChildSessionId))
                {
                    error = "read_child_status 的 childSessionId 非法。";
                    return false;
                }
                return true;

            case FollowUp:
                if (!Contracts.TryParse<LeadFollowUpToolArgs>(call, out var fu, out var fuErr))
                {
                    error = $"follow_up 参数无效：{fuErr}";
                    return false;
                }
                if (!Wire.ValidId(fu!.ChildSessionId) || string.IsNullOrWhiteSpace(fu.Instruction))
                {
                    error = "follow_up 须提供合法的 childSessionId 与非空 instruction。";
                    return false;
                }
                return true;

            case Summarize:
                if (!Contracts.TryParse<LeadSummarizeToolArgs>(call, out _, out var sumErr))
                {
                    error = $"summarize 参数无效：{sumErr}";
                    return false;
                }
                return true;

            default:
                error = $"未知 Lead 工具：{call.Name}";
                return false;
        }
    }

    internal static JsonObject Schema(string name)
    {
        static JsonObject Str(string desc) => new() { ["type"] = "string", ["description"] = desc };
        static JsonObject StrArr(string desc) => new()
        {
            ["type"] = "array",
            ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = desc
        };
        static JsonObject Fn(string fnName, string desc, JsonObject props, params string[] required) => new()
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = fnName,
                ["description"] = desc,
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = props,
                    ["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
                    ["additionalProperties"] = false
                }
            }
        };

        return name switch
        {
            Decompose => Fn(Decompose,
                "把总目标拆解为带显式上游依赖（dependsOn）的无环子任务清单并写入日志，不执行文件写入或命令。",
                new JsonObject
                {
                    ["goal"] = Str("总目标"),
                    ["subtasks"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["id"] = Str("子任务编号"),
                                ["title"] = Str("子任务标题"),
                                ["dependsOn"] = StrArr("显式依赖的上游子任务编号")
                            },
                            ["required"] = new JsonArray("id", "title"),
                            ["additionalProperties"] = false
                        }
                    }
                }, "goal", "subtasks"),

            Dispatch => Fn(Dispatch,
                "按宿主预授上限与允许目的地派发一个带完整可见简报的子线程（支持 dependsOnChildIds 显式上游依赖；未完工上游禁止投机派发）。",
                new JsonObject
                {
                    ["childSessionId"] = Str("可选的新会话编号，已存在的会话会被拒绝；留空由宿主生成"),
                    ["goal"] = Str("子任务目标"),
                    ["acceptanceCriteria"] = StrArr("客观验收标准"),
                    ["forbiddenPaths"] = StrArr("禁碰路径"),
                    ["budgetCapRequests"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                    ["budgetCapTokens"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                    ["seamInvariants"] = StrArr("接缝不变量"),
                    ["destination"] = Str("已预授目的地，如 longe 或 agent:codex"),
                    ["requestedAccessMode"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("plan", "ask", "acceptEdits", "full")
                    },
                    ["isWrite"] = new JsonObject { ["type"] = "boolean" },
                    ["worktreePath"] = Str("并行写时的独立托管 worktree 路径"),
                    ["leasePaths"] = StrArr("同目录并行写时的互不相交租约路径"),
                    ["dependsOnChildIds"] = StrArr("显式依赖的上游子会话编号（必须已通过证据核验完工）"),
                    ["prompt"] = Str("随简报一起发给子线程的补充说明")
                }, "goal", "acceptanceCriteria", "forbiddenPaths", "budgetCapRequests", "budgetCapTokens",
                "seamInvariants", "destination", "requestedAccessMode", "isWrite"),

            ReadChildStatus => Fn(ReadChildStatus,
                "只读查询单个或全部子线程的实时状态、指针与截断后（<=600字）回执摘要，不拉取完整对话原文。",
                new JsonObject
                {
                    ["childSessionId"] = Str("可选子会话编号；省略则返回全部子线程状态")
                }),

            FollowUp => Fn(FollowUp,
                "对已派发子线程发起追问/返工，并自动将依赖它的已完工下游标记为 StaleUpstream（独立分支保持 Done）。",
                new JsonObject
                {
                    ["childSessionId"] = Str("目标子会话编号"),
                    ["instruction"] = Str("追问或返工指令"),
                    ["invalidateOutput"] = new JsonObject { ["type"] = "boolean", ["description"] = "默认 true，作废旧产物并失效依赖下游；false 用于只问不改，子线程仍有改动时下游照样失效" }
                }, "childSessionId", "instruction"),

            Summarize => Fn(Summarize,
                "读取宿主权威维护的五分组进度汇总卡（需要你介入 / 进行中 / 已完成 / 未核验含 StaleUpstream / 级联中止）。",
                new JsonObject
                {
                    ["note"] = Str("可选汇总备注")
                }),

            _ => throw new DeskError("DENIED")
        };
    }
}
