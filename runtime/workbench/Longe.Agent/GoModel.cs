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

    internal static object Tool(string name)
    {
        if (Dialogue.Schema(name) is { } parameters)
            return new {type="function",function=new
            {
                name,description=name==Dialogue.Todo
                    ? "更新这次任务的待办清单"
                    : "向用户发起结构化选择题访谈并等待回答（建议每项写明结果与反例 counterexample，并标出推荐项）。回答不是批准",
                parameters
            }};
        if (name==ProjectPlan.Tool) return ProjectPlan.Schema();
        if (name==ProjectPlan.AmendTool) return ProjectPlan.AmendSchema();
        if (Longe.Agent.Memory.DesktopMemoryTools.Schema(name) is { } memTool) return memTool;
        if (ProjectTools.Schema(name) is { } project) return project;
        if (name==Contracts.Snapshot) return new {type="function",function=new
        {
            name,
            description="把约定卡草案、因素、关系、竞争的解释、对照、原文摘录、冷读与确认请求、普通核对或交付交给宿主。都只是假设，由程序决定能不能升为事实，并算出下一着",
            parameters=SnapshotSchema()
        }};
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

    // R-34 §3, R-41 (04-agent.md). The machine contract of stage_liupei_snapshot.
    private static object SnapshotSchema()
    {
        static object Str(string about)=>new {type="string",description=about};
        static object Arr(object items,string about)=>new {type="array",items,description=about};
        static object Obj(object properties,string[] required)=>new {type="object",additionalProperties=false,required,properties};
        var expect=Obj(new
        {
            tool=new {type="string",@enum=new[]{ProjectTools.ReadFile,ProjectTools.Search,ProjectTools.Find}},
            path=Str("read_file 读哪个文件，或 search_text 在哪里搜"),
            pattern=Str("search_text 的正则，或 find_files 的通配"),
            include=Str("search_text 只搜哪些文件"),
            op=new {type="string",@enum=new[]{"contains","absent","atLeast","none"},
                description="read_file 用 contains 或 absent；search_text 与 find_files 用 atLeast 或 none"},
            value=Str("contains、absent 的一段原文，或 atLeast 的个数")
        },["tool","op"]);
        var key=Str("编号，字母开头，只含字母、数字、- 和 _");
        return Obj(new
        {
            covenant=Obj(new
            {
                goal=Str("做成什么，一句话"),target=Str("动哪一份：项目里的一个路径"),
                scope=Arr(Str("一条"),"只读或可改的范围"),acceptance=Arr(Str("一条"),"怎么算成"),
                protect=Arr(Str("一条"),"不碰什么"),
                budget=new {type="integer",minimum=0,maximum=LiupeiCase.MaxBudget,description="最多查几次"},
                readings=Arr(Str("关系编号"),"关键读法：随卡请用户一并确认的关系")
            },["goal","budget"]),
            factors=Arr(Obj(new {id=key,name=Str("因素名称")},["id","name"]),"局里的因素"),
            relations=Arr(Obj(new
            {
                id=key,from=Str("因素编号"),to=Str("因素编号，或目标 goal"),
                effect=new {type="string",@enum=new[]{"helps","hinders"}},
                claim=Str("一句话主张"),check=Str("去哪里查"),expect,
                quotes=Arr(Str("摘录编号"),"依据的原文摘录")
            },["id","from","to","effect","claim"]),"关系，都是假设"),
            explanations=Arr(Obj(new {id=key,name=Str("这种解释")},["id","name"]),"竞争的解释"),
            contrasts=Arr(Obj(new
            {
                id=key,name=Str("对照名称"),expect,
                predictions=new {type="object",additionalProperties=new {type="string",@enum=new[]{"hit","miss","unknown"}},
                    description="以解释编号为键，写这种解释预言的结果"}
            },["id","name","expect","predictions"]),"能区分解释的只读对照"),
            quotes=Arr(Obj(new
            {
                id=key,probe=Str("读到这段原文的那次工具调用的编号"),text=Str("逐字摘录"),
                origin=Str("若这段是转述，写它所转述的原文摘录编号")
            },["id","probe","text"]),"原文摘录"),
            remedies=Arr(Obj(new {factor=Str("因素编号"),via=Str("借道的因素编号"),action=Str("一句做法")},
                ["factor","via","action"]),"保留通路的办法"),
            coldRead=Arr(Obj(new {relation=Str("关系编号"),quotes=Arr(Str("摘录编号"),"给冷读看的原文")},["relation"]),
                "请宿主另开零历史的回合冷读，每条关系只冷读一次"),
            confirm=Arr(Obj(new
            {
                relation=Str("关系或解释的编号"),question=Str("问用户的话"),
                options=Arr(Str("候选"),"二到八个候选"),holds=Str("表示成立的那个候选，原样照抄")
            },["relation","question","options","holds"]),"请用户确认"),
            ordinary=Obj(new {quote=Str("摘录编号"),result=Str("这条记录唯一决定的结果")},["quote","result"]),
            delivery=Obj(new {result=Str("结果"),next=Str("下一步")},["result","next"])
        },[]);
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
