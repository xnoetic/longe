using System.Text.Json;
using System.Text.Json.Nodes;

namespace Longe.Agent;

internal sealed class GoModel(GoClient client,string id) : IModel
{
    public ModelProfile Profile=>client.Profile(id);
    public void Check(string session,string? task)=>client.Require(id,session,task);
    public bool AllowRetry=>client.Retry(id);
    public void Preflight(Turn turn)=>client.Preflight(id,turn,Measure(turn));
    public int Measure(Turn turn)=>UpperBound(Serialize(id,turn,Profile.Reserve),turn);
    public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)=>
        client.SendAsync(id,turn,onText,token);

    // Count the actual on-wire document including escaping, tool schemas and the role template.
    // One UTF-8 byte per token plus explicit framing headroom is deliberately conservative (used by W13 GoModel).
    internal static int UpperBound(byte[] payload,Turn turn)=>checked(payload.Length+128+turn.Messages.Length*24+turn.Tools.Length*32);

    // D-87. Realistic conservative token estimator for external provider routes: ASCII averages ~3.5-4 bytes/tok
    // (counted at /3) and 3-byte CJK UTF-8 averages ~1-1.5 tok/char (counted at non-ASCII bytes /2), eliminating
    // the ~5x Chinese over-estimation while staying safely above real tokenizer counts.
    internal static int EstimateTokens(byte[] payload,Turn turn)
    {
        int ascii=0,nonAscii=0;
        foreach (var b in payload)
            if (b<0x80) ascii++;
            else nonAscii++;
        return checked((ascii+2)/3+(nonAscii+1)/2+128+turn.Messages.Length*16+turn.Tools.Length*24);
    }

    internal static JsonObject Tool(string name)
    {
        if (Dialogue.Schema(name) is { } parameters)
            return new JsonObject
            {
                ["type"]="function",
                ["function"]=new JsonObject
                {
                    ["name"]=name,
                    ["description"]=name==Dialogue.Todo
                        ? "更新这次任务的待办清单"
                        : "向用户发起结构化选择题访谈并等待回答（建议每项写明结果与反例 counterexample，并标出推荐项）。回答不是批准",
                    ["parameters"]=parameters
                }
            };
        if (name is GeneratedUiTools.Guide or GeneratedUiTools.Draw) return GeneratedUiTools.Schema(name);
        if (name==ProjectPlan.Tool) return ProjectPlan.Schema();
        if (name==ProjectPlan.AmendTool) return ProjectPlan.AmendSchema();
        if (name==ResourceGrantPolicy.ToolName) return ResourceGrantTools.Schema();
        if (name==ResourceGrantPolicy.SearchToolName) return ResourceGrantTools.SearchSchema();
        if (name==ResourceGrantPolicy.ReadItemToolName) return ResourceGrantTools.ReadItemSchema();
        if (name==ResourceWritePolicy.ToolName) return ResourceWriteTools.Schema();
        if (name==ManuscriptTypesetTool.ToolName) return ManuscriptTypesetTool.Schema();
        if (BundledAppTools.Schema(name) is { } bundledTool) return bundledTool;
        if (Longe.Agent.Memory.DesktopMemoryTools.Schema(name) is { } memTool) return memTool;
        if (CalendarTools.Schema(name) is { } calTool) return calTool;
        if (LeadTools.Known(name)) return LeadTools.Schema(name);
        if (WebTools.Known(name)) return WebTools.Schema(name);
        if (ProjectTools.Schema(name) is { } project) return project;
        if (LiupeiGateText.Schema(name) is { } gate) return gate;
        var fields=new JsonObject();
        if (name is Contracts.Read or Contracts.Graph or Contracts.Harness) fields["materialId"]=new JsonObject { ["type"]="string" };
        else if (name==Contracts.Propose)
        {
            fields["targetId"]=new JsonObject { ["type"]="string" };
            fields["text"]=new JsonObject { ["type"]="string" };
        }
        else throw new DeskError("DENIED");
        var description=name switch
        {
            Contracts.Read=>"读取已选材料",
            Contracts.Graph=>"在已选材料上运行本机六辔依赖两面内核，只读返回结构化结论",
            Contracts.Harness=>"在已选材料上运行本机六辔核心编排底座，返回共同八步、立法闭集、对照选择、先验退路与循名验实结论",
            _=>"提交一份完整文档供用户审阅"
        };
        return new JsonObject
        {
            ["type"]="function",
            ["function"]=new JsonObject
            {
                ["name"]=name,
                ["description"]=description,
                ["parameters"]=new JsonObject
                {
                    ["type"]="object",
                    ["properties"]=fields,
                    ["required"]=new JsonArray(fields.Select(kv=>(JsonNode)JsonValue.Create(kv.Key)!).ToArray()),
                    ["additionalProperties"]=false
                }
            }
        };
    }

    internal static byte[] Serialize(string model,Turn turn,int reserve)
    {
        var messages=new JsonArray();
        foreach (var line in turn.Messages)
        {
            var msg=new JsonObject { ["role"]=line.Role, ["content"]=line.Content };
            if (line.Calls!=null)
            {
                msg["tool_calls"]=new JsonArray(line.Calls.Select(call=>(JsonNode)new JsonObject
                {
                    ["id"]=call.Id,
                    ["type"]="function",
                    ["function"]=new JsonObject { ["name"]=call.Name, ["arguments"]=call.Arguments }
                }).ToArray());
            }
            if (line.Correlation!=null) msg["tool_call_id"]=line.Correlation;
            if (line.Calls!=null && line.PrivateReasoning!=null) msg["reasoning_content"]=line.PrivateReasoning;
            messages.Add((JsonNode)msg);
        }
        var body=new JsonObject
        {
            ["model"]=model,
            ["messages"]=messages,
            ["stream"]=true,
            ["stream_options"]=new JsonObject { ["include_usage"]=true },
            ["max_tokens"]=reserve,
            ["reasoning_effort"]="low"
        };
        if (turn.Tools.Length>0)
        {
            body["tools"]=new JsonArray(turn.Tools.Select(name=>(JsonNode)Tool(name)).ToArray());
            body["tool_choice"]="auto";
        }
        return JsonSerializer.SerializeToUtf8Bytes(body,AgentJsonContext.Strict.JsonObject);
    }
}
