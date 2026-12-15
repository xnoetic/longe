using System.Text.Json;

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
    // One UTF-8 byte per token plus explicit framing headroom is deliberately conservative.
    internal static int UpperBound(byte[] payload,Turn turn)=>checked(payload.Length+128+turn.Messages.Length*24+turn.Tools.Length*32);

    internal static object Tool(string name)
    {
        if (Dialogue.Schema(name) is { } parameters)
            return new {type="function",function=new
            {
                name,description=name==Dialogue.Todo ? "更新这次任务的待办清单" : "向用户提问并等待回答。回答不是批准",
                parameters
            }};
        if (ProjectTools.Schema(name) is { } project) return project;
        var fields=new Dictionary<string,object>();
        if (name is Contracts.Read or Contracts.Graph or Contracts.Harness) fields.Add("materialId",new {type="string"});
        else if (name==Contracts.Propose)
        {
            fields.Add("targetId",new {type="string"});
            fields.Add("text",new {type="string"});
        }
        else throw new DeskError("DENIED");
        var description=name switch
        {
            Contracts.Read=>"读取已选材料",
            Contracts.Graph=>"在已选材料上运行本机六辔依赖两面内核，只读返回结构化结论",
            Contracts.Harness=>"在已选材料上运行本机六辔核心编排底座，返回共同八步、立法闭集、对照选择、先验退路与循名验实结论",
            _=>"提交一份完整文档供用户审阅"
        };
        return new {type="function",function=new
        {
            name,description,
            parameters=new {type="object",properties=fields,required=fields.Keys.ToArray(),additionalProperties=false}
        }};
    }

    internal static byte[] Serialize(string model,Turn turn,int reserve)
    {
        var messages=turn.Messages.Select(line=>new
        {
            line.Role,line.Content,
            tool_calls=line.Calls?.Select(call=>new {call.Id,type="function",function=new {call.Name,call.Arguments}}),
            tool_call_id=line.Correlation,
            reasoning_content=line.Calls!=null ? line.PrivateReasoning : null
        });
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            model,messages,stream=true,stream_options=new {include_usage=true},max_tokens=reserve,reasoning_effort="low",
            tools=turn.Tools.Length==0 ? null : turn.Tools.Select(Tool),
            tool_choice=turn.Tools.Length==0 ? null : "auto"
        },Wire.Json);
    }
}
