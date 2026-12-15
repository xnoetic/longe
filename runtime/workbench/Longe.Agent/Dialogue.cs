using System.Text;
using System.Text.Json;

namespace Longe.Agent;

// R-27, D-33. Two tools that touch no file and grant nothing. The to-do list is a public note
// of progress. A question collects information, and its answer never counts as an approval.
internal sealed record TodoItem(string Text,string Status);
internal sealed record AskOption(string Label,string? Detail=null);
internal sealed record AskItem(string Question,AskOption[]? Options=null,bool Multiple=false);
internal sealed record AskReply(int[] Choices,string? Text=null);
internal sealed record AnswerInput(string Session,string Task,string Decision,AskReply[]? Answers=null);

internal static class Dialogue
{
    internal const string Todo="update_todos", Ask="ask_user";
    internal static readonly string[] States=["pending","in_progress","completed","cancelled"];
    // Waiting costs nothing and the user can stop at any time, so a person may come back later.
    internal static readonly TimeSpan Patience=TimeSpan.FromHours(12);

    internal const string Guide="步骤较多时，用 "+Todo+" 提交完整的待办清单，开始或完成一项就更新。"
        +"缺少只有用户知道的信息时，用 "+Ask+" 提问，再继续执行。不要索取密码或密钥，"
        +"也不要用提问代替计划确认或写入批准，用户的回答不是批准。";

    private sealed record TodoArgs(JsonElement Items);
    private sealed record AskArgs(AskItem[] Questions);

    private static ModelError Invalid()=>new("INVALID_TOOL_ARGUMENTS",true);
    private static bool Short(string? text,int max)=>!string.IsNullOrWhiteSpace(text) && text.Length<=max && !text.Contains('\0');

    internal static TodoItem[] Todos(ToolCall call)
    {
        var raw=Contracts.Parse<TodoArgs>(call).Items;
        try
        {
            // Some models send the array as JSON text. The classic tool accepts both.
            if (raw.ValueKind==JsonValueKind.String)
            {
                using var inner=JsonDocument.Parse(raw.GetString()!,new JsonDocumentOptions { MaxDepth=4,AllowDuplicateProperties=false });
                raw=inner.RootElement.Clone();
            }
            var items=raw.Deserialize<TodoItem[]>(Wire.Json);
            if (items is not {Length:<=40} || items.Any(i=>i==null || !Short(i.Text,300) || !States.Contains(i.Status)))
                throw Invalid();
            return items;
        }
        catch (JsonException) { throw Invalid(); }
    }

    internal static AskItem[] Questions(ToolCall call)
    {
        var items=Contracts.Parse<AskArgs>(call).Questions;
        if (items is not {Length:>=1 and <=4} || items.Any(q=>q==null || !Short(q.Question,800) ||
            q.Options is {Length:not 0} options && (options.Length is <2 or >8 || options.Any(o=>o==null || !Short(o.Label,160) ||
                o.Detail is {Length:>400}) || options.Select(o=>o.Label).Distinct(StringComparer.Ordinal).Count()!=options.Length)))
            throw Invalid();
        return items;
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
            var parts=a.Choices.Order().Select(c=>options[c].Label).ToList();
            if (!string.IsNullOrWhiteSpace(a.Text)) parts.Add(Wire.Plain(a.Text,4000).Trim());
            if (parts.Count==0) throw new DeskError("BAD_INPUT");
            if (i>0) text.Append('\n');
            text.Append(q.Question).Append('\n').Append("→ ").AppendJoin("；",parts);
        }
        return text.ToString();
    }

    internal static object? Schema(string name)
    {
        object Text(string about)=>new {type="string",description=about};
        return name switch
        {
            Todo=>new
            {
                type="object",additionalProperties=false,required=new[]{"items"},
                properties=new
                {
                    items=new
                    {
                        type="array",description="完整清单，每次提交都会整体替换上一份",
                        items=new
                        {
                            type="object",additionalProperties=false,required=new[]{"text","status"},
                            properties=new
                            {
                                text=Text("这一项要做什么"),
                                status=new {type="string",@enum=States}
                            }
                        }
                    }
                }
            },
            Ask=>new
            {
                type="object",additionalProperties=false,required=new[]{"questions"},
                properties=new
                {
                    questions=new
                    {
                        type="array",description="一到四个问题",
                        items=new
                        {
                            type="object",additionalProperties=false,required=new[]{"question"},
                            properties=new
                            {
                                question=Text("一个具体的问题"),
                                options=new
                                {
                                    type="array",description="二到八个候选。用户总能另外填写，所以不要加「其他」",
                                    items=new
                                    {
                                        type="object",additionalProperties=false,required=new[]{"label"},
                                        properties=new {label=Text("候选"),detail=Text("选它意味着什么")}
                                    }
                                },
                                multiple=new {type="boolean",description="可否选多个"}
                            }
                        }
                    }
                }
            },
            _=>null
        };
    }
}
