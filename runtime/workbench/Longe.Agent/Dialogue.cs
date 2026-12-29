using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Longe.Agent;

// R-27, D-33, D-87, #158. Two tools that touch no file and grant nothing. The to-do list is a public note
// of progress. A question runs a structured multiple-choice interview (including counterexamples per option
// and 2–3 option comparisons under layout="compare"), and its answer never counts as an approval.
internal sealed record TodoItem(string Text,string Status);
internal sealed record AskOption(
    string Label,
    string? Detail=null,
    string? Counterexample=null,
    string? TradeOff=null,
    string? RejectWhen=null,
    string? ScopeHint=null,
    bool Recommended=false,
    string? RecommendReason=null);
internal sealed record AskItem(
    string Question,
    AskOption[]? Options=null,
    bool Multiple=false,
    string? Layout=null,
    string? ShortLabel=null);
internal sealed record AskReply(int[] Choices,string? Text=null,bool RejectAll=false);
internal sealed record AnswerInput(string Session,string Task,string Decision,AskReply[]? Answers=null);

internal static class Dialogue
{
    internal const string Todo="update_todos", Ask="ask_user";
    internal static readonly string[] States=["pending","in_progress","completed","cancelled"];
    // Waiting costs nothing and the user can stop at any time, so a person may come back later.
    internal static readonly TimeSpan Patience=TimeSpan.FromHours(12);

    internal const string Guide="步骤较多时，用 "+Todo+" 提交完整的待办清单，开始或完成一项就更新。"
        +"遇到意图模糊、影响行为/界面/取舍且无法仅凭仓库现状确定的需求时，不要在正文里输出残缺猜想或让用户自己填空，"
        +"而是先用只读工具查清现状，再主动揣测用户的意图，拟出 2 到 4 个具体候选，调用 "+Ask+" 发起结构化选择题访谈（1 到 4 题，可在同一步先调用 "+Todo+" 再调用 "+Ask+"）。"
        +"每个选项都应写明：label（简短方案名）、detail（选它之后的明确结果）以及 counterexample（反例：选这个选项可能造成的不良后果或踩坑场景），"
        +"并在每题中标出至多 1 个你最推荐的默认项（recommended=true 与简短 recommendReason）。不要加「其他」选项，界面自带补充填写。"
        +"需要横向对比 2 到 3 个架构或实现方向时，可在 "+Ask+" 中设 layout=\"compare\"，逐项写明核心做法、反例、主要代价与淘汰条件。"
        +"不要索取密码或密钥，也不要用提问代替计划确认或写入批准，用户的回答不是批准。";

    internal sealed record TodoArgs(JsonElement Items);
    internal sealed record AskArgs(AskItem[] Questions);

    private static ModelError Invalid()=>new("INVALID_TOOL_ARGUMENTS",true);
    private static bool Short(string? text,int max)=>!string.IsNullOrWhiteSpace(text) && text.Length<=max && !text.Contains('\0');
    private static string? CleanOptional(string? text)=>string.IsNullOrEmpty(text) ? null : text;

    internal static TodoItem[] Todos(ToolCall call)=>TryTodos(call,out var items,out _) ? items! : throw Invalid();

    internal static bool TryTodos(ToolCall call,out TodoItem[]? items,out string? error)
    {
        items=null;
        error=null;
        if (!Contracts.TryParse<TodoArgs>(call,out var parsed,out var parseErr))
        {
            error="update_todos 参数格式无效："+parseErr;
            return false;
        }
        var raw=parsed!.Items;
        try
        {
            // Some models send the array as JSON text. The classic tool accepts both.
            if (raw.ValueKind==JsonValueKind.String)
            {
                using var inner=JsonDocument.Parse(raw.GetString()!,new JsonDocumentOptions { MaxDepth=4,AllowDuplicateProperties=false });
                raw=inner.RootElement.Clone();
            }
            var list=raw.Deserialize(AgentJsonContext.Strict.TodoItemArray);
            if (list is not {Length:<=40})
            {
                error="update_todos 的 items 须为数组且不超过 40 项。";
                return false;
            }
            foreach (var i in list)
            {
                if (i==null || !Short(i.Text,300) || !States.Contains(i.Status))
                {
                    error="update_todos 每项须含非空 text（≤ 300 字）与合法 status（pending/in_progress/completed/cancelled）。";
                    return false;
                }
            }
            items=list;
            return true;
        }
        catch (JsonException)
        {
            error="update_todos 的 items 无法解析为待办数组。";
            return false;
        }
    }

    internal static AskItem[] Questions(ToolCall call)=>TryQuestions(call,out var items,out _) ? items! : throw Invalid();

    internal static bool TryQuestions(ToolCall call,out AskItem[]? result,out string? error)
    {
        result=null;
        error=null;
        if (!Contracts.TryParse<AskArgs>(call,out var parsed,out var parseErr))
        {
            error="ask_user 参数格式无效："+parseErr;
            return false;
        }
        var items=parsed!.Questions;
        if (items is not {Length:>=1 and <=4})
        {
            error="ask_user 的 questions 须包含 1 到 4 个问题。";
            return false;
        }
        var hasCompare=items.Any(q=>string.Equals(q?.Layout,"compare",StringComparison.Ordinal));
        if (hasCompare && items.Length!=1)
        {
            error="layout=\"compare\" 时一次只能提交 1 个对比问题。";
            return false;
        }
        var normalized=new AskItem[items.Length];
        for (int qi=0;qi<items.Length;qi++)
        {
            var q=items[qi];
            if (q==null || !Short(q.Question,800))
            {
                error=$"第 {qi+1} 题缺少非空 question（≤ 800 字）。";
                return false;
            }
            if (q.Layout is not (null or "" or "default" or "compare"))
            {
                error=$"第 {qi+1} 题 layout 只能为 \"default\" 或 \"compare\"。";
                return false;
            }
            var shortLabel=CleanOptional(q.ShortLabel)?.Trim();
            if (shortLabel!=null && (shortLabel.Length==0 || shortLabel.Length>16 || shortLabel.Contains('\0')))
            {
                error=$"第 {qi+1} 题 shortLabel 须为 1 到 16 字的非空文本。";
                return false;
            }
            var layout=string.IsNullOrEmpty(q.Layout) ? null : q.Layout;
            if (string.Equals(layout,"compare",StringComparison.Ordinal))
            {
                if (q.Multiple)
                {
                    error="compare 模式不支持多选（multiple 必须为 false）。";
                    return false;
                }
                var opts=q.Options;
                if (opts is not {Length:2 or 3})
                {
                    error="compare 模式必须提供 2 到 3 个候选方案。";
                    return false;
                }
                if (opts.Select(o=>o?.Label).Distinct(StringComparer.Ordinal).Count()!=opts.Length)
                {
                    error="compare 模式候选方案的 label 不能重复。";
                    return false;
                }
                var recommendedCount=0;
                var cleanOpts=new AskOption[opts.Length];
                for (int oi=0;oi<opts.Length;oi++)
                {
                    var o=opts[oi];
                    if (o==null || !Short(o.Label,60) || !Short(o.Detail,300) ||
                        !Short(o.TradeOff,240) || !Short(o.RejectWhen,240))
                    {
                        error=$"compare 模式第 {oi+1} 个方案必须填写 label（≤ 60 字）、detail（≤ 300 字）、tradeOff（≤ 240 字）和 rejectWhen（≤ 240 字）。";
                        return false;
                    }
                    var counterexample=CleanOptional(o.Counterexample);
                    if (counterexample!=null && !Short(counterexample,240))
                    {
                        error=$"compare 模式第 {oi+1} 个方案的 counterexample 须为非空且 ≤ 240 字。";
                        return false;
                    }
                    var scopeHint=CleanOptional(o.ScopeHint);
                    if (scopeHint!=null && !Short(scopeHint,160))
                    {
                        error=$"compare 模式第 {oi+1} 个方案的 scopeHint 须为非空且 ≤ 160 字。";
                        return false;
                    }
                    var reason=CleanOptional(o.RecommendReason);
                    if (o.Recommended)
                    {
                        recommendedCount++;
                        if (!Short(reason,160))
                        {
                            error=$"compare 模式推荐方案「{o.Label}」必须填写 recommendReason（≤ 160 字）。";
                            return false;
                        }
                    }
                    else if (reason!=null)
                    {
                        error=$"未标为 recommended 的方案「{o.Label}」不应填写 recommendReason。";
                        return false;
                    }
                    cleanOpts[oi]=o with
                    {
                        Counterexample=counterexample?.Trim(),
                        ScopeHint=scopeHint?.Trim(),
                        RecommendReason=reason?.Trim()
                    };
                }
                if (recommendedCount>1)
                {
                    error="compare 模式全组至多只能标记 1 个推荐方案。";
                    return false;
                }
                normalized[qi]=q with {Layout=layout,ShortLabel=shortLabel,Options=cleanOpts};
            }
            else if (q.Options is {Length:not 0} options)
            {
                if (options.Length is <2 or >8)
                {
                    error=$"第 {qi+1} 题 options 须提供 2 到 8 个候选（或省略用于开放填写）。";
                    return false;
                }
                if (options.Select(o=>o?.Label).Distinct(StringComparer.Ordinal).Count()!=options.Length)
                {
                    error=$"第 {qi+1} 题的选项 label 不能重复。";
                    return false;
                }
                var recommendedCount=0;
                var cleanOpts=new AskOption[options.Length];
                for (int oi=0;oi<options.Length;oi++)
                {
                    var o=options[oi];
                    if (o==null || !Short(o.Label,160))
                    {
                        error=$"第 {qi+1} 题第 {oi+1} 个选项缺少非空 label（≤ 160 字）。";
                        return false;
                    }
                    var detail=CleanOptional(o.Detail);
                    if (detail!=null && (detail.Length>400 || detail.Contains('\0')))
                    {
                        error=$"第 {qi+1} 题选项「{o.Label}」的 detail 不能超过 400 字。";
                        return false;
                    }
                    var counterexample=CleanOptional(o.Counterexample);
                    if (counterexample!=null && (!Short(counterexample,240)))
                    {
                        error=$"第 {qi+1} 题选项「{o.Label}」的 counterexample 须为非空且 ≤ 240 字。";
                        return false;
                    }
                    var tradeOff=CleanOptional(o.TradeOff);
                    if (tradeOff!=null && !Short(tradeOff,240))
                    {
                        error=$"第 {qi+1} 题选项「{o.Label}」的 tradeOff 须为非空且 ≤ 240 字。";
                        return false;
                    }
                    var rejectWhen=CleanOptional(o.RejectWhen);
                    if (rejectWhen!=null && !Short(rejectWhen,240))
                    {
                        error=$"第 {qi+1} 题选项「{o.Label}」的 rejectWhen 须为非空且 ≤ 240 字。";
                        return false;
                    }
                    var scopeHint=CleanOptional(o.ScopeHint);
                    if (scopeHint!=null && !Short(scopeHint,160))
                    {
                        error=$"第 {qi+1} 题选项「{o.Label}」的 scopeHint 须为非空且 ≤ 160 字。";
                        return false;
                    }
                    var reason=CleanOptional(o.RecommendReason);
                    if (o.Recommended)
                    {
                        recommendedCount++;
                        if (reason!=null && !Short(reason,160))
                        {
                            error=$"第 {qi+1} 题推荐选项「{o.Label}」的 recommendReason 不能超过 160 字。";
                            return false;
                        }
                    }
                    else if (reason!=null)
                    {
                        error=$"第 {qi+1} 题未推荐选项「{o.Label}」不应填写 recommendReason。";
                        return false;
                    }
                    cleanOpts[oi]=o with
                    {
                        Detail=string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
                        Counterexample=counterexample?.Trim(),
                        TradeOff=tradeOff?.Trim(),
                        RejectWhen=rejectWhen?.Trim(),
                        ScopeHint=scopeHint?.Trim(),
                        RecommendReason=reason?.Trim()
                    };
                }
                if (recommendedCount>1)
                {
                    error=$"第 {qi+1} 题至多只能标记 1 个推荐选项。";
                    return false;
                }
                normalized[qi]=q with {Layout=layout,ShortLabel=shortLabel,Options=cleanOpts};
            }
            else
            {
                normalized[qi]=q with {Layout=layout,ShortLabel=shortLabel,Options=null};
            }
        }
        result=normalized;
        return true;
    }

    internal static string Progress(TodoItem[] items)=>
        $"待办 {items.Count(i=>i.Status=="completed")}/{items.Count(i=>i.Status!="cancelled")}";

    // Null means the user skipped the questions. Every other answer names something.
    internal static string Summary(AskItem[] questions,AskReply[]? answers)
    {
        if (answers==null) return "未回答："+string.Join("；",questions.Select(q=>q.Question));
        if (answers.Length!=questions.Length) throw new DeskError("BAD_INPUT");
        var text=new StringBuilder();
        for (int i=0;i<questions.Length;i++)
        {
            var (q,a)=(questions[i],answers[i]);
            var options=q.Options ?? [];
            if (a?.Choices==null || a.Choices.Distinct().Count()!=a.Choices.Length || a.Choices.Any(c=>c<0 || c>=options.Length) ||
                !q.Multiple && a.Choices.Length>1) throw new DeskError("BAD_INPUT");
            if (a.RejectAll)
            {
                if (!string.Equals(q.Layout,"compare",StringComparison.Ordinal) || a.Choices.Length>0 || string.IsNullOrWhiteSpace(a.Text))
                    throw new DeskError("BAD_INPUT");
                if (i>0) text.Append('\n');
                text.Append(q.Question).Append('\n').Append("→ 都不选，要求重出：").Append(Wire.Plain(a.Text,4000).Trim());
                continue;
            }
            var parts=a.Choices.Order().Select(c=>options[c].Label).ToList();
            if (!string.IsNullOrWhiteSpace(a.Text)) parts.Add(Wire.Plain(a.Text,4000).Trim());
            if (parts.Count==0) throw new DeskError("BAD_INPUT");
            if (i>0) text.Append('\n');
            text.Append(q.Question).Append('\n').Append("→ ").AppendJoin("；",parts);
        }
        return text.ToString();
    }

    internal static JsonObject? Schema(string name)
    {
        static JsonObject Text(string about)=>new() { ["type"]="string", ["description"]=about };
        static JsonArray StrArr(params string[] values)=>new(values.Select(v=>(JsonNode)JsonValue.Create(v)!).ToArray());
        return name switch
        {
            Todo=>new JsonObject
            {
                ["type"]="object",
                ["additionalProperties"]=false,
                ["required"]=StrArr("items"),
                ["properties"]=new JsonObject
                {
                    ["items"]=new JsonObject
                    {
                        ["type"]="array",
                        ["description"]="完整清单，每次提交都会整体替换上一份",
                        ["items"]=new JsonObject
                        {
                            ["type"]="object",
                            ["additionalProperties"]=false,
                            ["required"]=StrArr("text","status"),
                            ["properties"]=new JsonObject
                            {
                                ["text"]=Text("这一项要做什么"),
                                ["status"]=new JsonObject { ["type"]="string", ["enum"]=StrArr(States) }
                            }
                        }
                    }
                }
            },
            Ask=>new JsonObject
            {
                ["type"]="object",
                ["additionalProperties"]=false,
                ["required"]=StrArr("questions"),
                ["properties"]=new JsonObject
                {
                    ["questions"]=new JsonObject
                    {
                        ["type"]="array",
                        ["description"]="一到四个问题；layout=\"compare\" 时至多一组单选对比问题",
                        ["items"]=new JsonObject
                        {
                            ["type"]="object",
                            ["additionalProperties"]=false,
                            ["required"]=StrArr("question"),
                            ["properties"]=new JsonObject
                            {
                                ["question"]=Text("一个具体的问题"),
                                ["shortLabel"]=Text("可选，2 到 6 字短标题，用于多题步进导航（≤ 16 字）"),
                                ["layout"]=new JsonObject { ["type"]="string", ["enum"]=StrArr("default","compare"), ["description"]="展示模式：default 为选择题访谈，compare 为 2 到 3 个候选方案的横向结构化对比" },
                                ["options"]=new JsonObject
                                {
                                    ["type"]="array",
                                    ["description"]="二到八个候选（compare 模式下必须为 2 到 3 个）。用户总能另外填写，不要加「其他」",
                                    ["items"]=new JsonObject
                                    {
                                        ["type"]="object",
                                        ["additionalProperties"]=false,
                                        ["required"]=StrArr("label"),
                                        ["properties"]=new JsonObject
                                        {
                                            ["label"]=Text("候选或方案名称（compare 模式 ≤ 60 字）"),
                                            ["detail"]=Text("选它意味着什么 / 核心做法（≤ 300 字，compare 模式必填）"),
                                            ["counterexample"]=Text("反例：选这个选项可能造成的不良后果或翻车场景（每项均建议填写，≤ 240 字）"),
                                            ["tradeOff"]=Text("主要代价或放弃了什么（compare 模式必填，≤ 240 字）"),
                                            ["rejectWhen"]=Text("什么条件下应淘汰此方案（compare 模式必填，≤ 240 字）"),
                                            ["scopeHint"]=Text("预计影响面（可选，≤ 160 字）"),
                                            ["recommended"]=new JsonObject { ["type"]="boolean", ["description"]="是否为推荐默认选项（每题至多 1 项，default 与 compare 模式均可用）" },
                                            ["recommendReason"]=Text("推荐理由（recommended=true 时填写，compare 模式必填，≤ 160 字）")
                                        }
                                    }
                                },
                                ["multiple"]=new JsonObject { ["type"]="boolean", ["description"]="可否选多个（compare 模式必须为 false）" }
                            }
                        }
                    }
                }
            },
            _=>null
        };
    }
}
