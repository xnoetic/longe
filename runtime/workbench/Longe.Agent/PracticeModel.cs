using System.Text.RegularExpressions;

namespace Longe.Agent;

// S-2. This adapter is explicitly labelled as a local exercise. It reads results of the very
// same scoped tool as online adapters. No fixture filenames, seed table, or expected answers.
internal sealed class PracticeModel(bool alternate=false) : IModel
{
    public ModelProfile Profile { get; }=new(alternate ? "practice-alt" : "practice",
        alternate ? "交接复核（离线练习）" : "会议室（离线练习）","本机",false,262144,16384,true,240*1024);
    private static readonly Regex Active=new(@"(?m)^#\s*生效决议\s+(D-[a-f0-9]{16})\s*$",RegexOptions.CultureInvariant);
    private static readonly Regex Gap=new(@"最少留空\s*(\d{1,3})\s*分钟",RegexOptions.CultureInvariant);
    private static readonly Regex Time=new(@"(?<!\d)([01]\d|2[0-3]):([0-5]\d)(?!\d)",RegexOptions.CultureInvariant);
    private static readonly Regex End=new(@"上一场(?:会议)?\s*([01]\d|2[0-3]):([0-5]\d)\s*结束",RegexOptions.CultureInvariant);
    private static readonly Regex Prior=new(@"依据 (D-[a-f0-9]{16})，最少留空 (\d{1,3}) 分钟。上一场 (\d\d:\d\d) 结束，最早 (\d\d:\d\d) 开始。",RegexOptions.CultureInvariant);
    private static int Minute(Match match)=>int.Parse(match.Groups[1].Value)*60+int.Parse(match.Groups[2].Value);
    private static string Clock(int value)=>$"{(value/60)%24:00}:{value%60:00}";

    // S-2 / D-109. Use the last explicit meeting correction from this task's user text.
    // Tool output and quoted files cannot supply a correction.
    internal static string CorrectMeetingTime(string question,IEnumerable<string> steers)
    {
        var correction=steers.SelectMany(text=>End.Matches(text).Cast<Match>()).LastOrDefault();
        if (correction==null) return question;
        return End.IsMatch(question) ? End.Replace(question,correction.Value,1) : question+"\n"+correction.Value;
    }

    public async Task<Completion> BeginAsync(Turn t,Action<string> onText,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result=Run(t);
        var words=result.Text.EnumerateRunes().ToArray();
        for (int i=0;i<words.Length;i+=12)
        {
            await Task.Delay(12,token).ConfigureAwait(false);
            onText(string.Concat(words.Skip(i).Take(12)));
        }
        return result with { Usage=new(((IModel)this).Measure(t),Wire.Utf8.GetByteCount(Wire.Text(result))) };
    }

    private static Completion Run(Turn t)
    {
        static Completion Say(string text,bool needsInput=false)=>new(text,[],new(0,0),needsInput);
        var outputs=t.Messages.Where(l=>l.Role=="tool").Select(l=>l.Content).ToArray();
        if (t.Executor=="liupei") return Harness(t,outputs);
        if (t.Method!=null) return Kernel(t,outputs);
        if (t.ExternalResources?.FirstOrDefault(r=>r.ToolId==ResourceGrantPolicy.ToolName) is { } readRes &&
            (outputs.Length>0 || t.Tools.Contains(ResourceGrantPolicy.ToolName)) &&
            !t.Question.Contains("longe://note/",StringComparison.Ordinal) &&
            !t.Question.Contains("longe://dengxia/",StringComparison.Ordinal))
            return SummarizeExternalResource(readRes,outputs);
        if (outputs.Length==0 && t.Messages.LastOrDefault(m=>m.Role=="user" && m.Content.Contains("<referenced_objects>",StringComparison.Ordinal)) is { } refsMsg)
        {
            var block=refsMsg.Content;
            if (block.Contains("PROVIDER_STOPPED",StringComparison.Ordinal))
                return Say("拾页未打开，暂无法读取所引用的笔记。请先点击「打开」拾页页面后再试；本次未做任何猜测或脑补。");
            if (block.Contains("(MISSING)",StringComparison.Ordinal) && !block.Contains("summary=",StringComparison.Ordinal) && !block.Contains(" · ",StringComparison.Ordinal))
                return Say("所引用的对象当前不可用（`(MISSING)`）：可能已撤回授权、未获授权、已卸载重装或不存在。");
            return Say("已依据当轮 `<referenced_objects>` 精简卡片回复（不固化正文进日志）：\n"+block);
        }
        if (t.Sources.Length>0 && outputs.Length==0)
            return new("",t.Sources.Select((s,n)=>new ToolCall("read-"+n,Contracts.Read,
                Wire.Text(new Contracts.ReadArgs(s.Id)))).ToArray(),new(0,0));
        if (t.Skill is { } skill) return Manual(skill,outputs);
        if (outputs.Length==0)
        {
            var past=t.Messages.Where(l=>l.Role=="assistant").Select(l=>Prior.Match(l.Content))
                .LastOrDefault(m=>m.Success);
            if (past!=null && t.Stage==Stage.Answer)
                return Say("按交接的计划，"+past.Value+"提前一分钟会"+
                    (past.Groups[2].Value=="0" ? "与上一场重叠。" : "少留一分钟，未满足最短间隔。"));
            return Say("这是本机会议室练习。练习项目文件已随教程准备就绪，可以直接提问，或从输入框旁换到「交接复核」。",true);
        }

        var docs=outputs.Select(body=>System.Text.Json.JsonSerializer.Deserialize(body,AgentJsonContext.Strict.ReadResult)!)
            .Where(d=>!d.Source.Instruction).ToArray();
        var rules=docs.FirstOrDefault(d=>d.Text.Contains("适当延迟",StringComparison.Ordinal));
        var decisions=docs.Where(d=>Active.IsMatch(d.Text)).ToArray();
        if (rules==null || decisions.Length!=1 || Active.Matches(decisions[0].Text).Count!=1 ||
            Gap.Matches(decisions[0].Text).Count!=1)
            return Say("需要确认。请选择一份含有原规则的材料和唯一的生效决议，资料缺失或冲突时请先裁定。",true);
        var decision=decisions[0];
        var gap=int.Parse(Gap.Match(decision.Text).Groups[1].Value);
        var id=Active.Match(decision.Text).Groups[1].Value;
        var match=End.Match(t.Question);
        if (!match.Success || Minute(match)+gap>=1440)
            return Say("需要确认。请注明上一场的结束时间，并使用同一天的时点。",true);
        var end=Minute(match);
        var start=end+gap;
        var limits=Time.Matches(t.Question).Select(Minute).Distinct().Order().ToArray();
        var source=$"依据 {id}，最少留空 {gap} 分钟。上一场 {Clock(end)} 结束，最早 {Clock(start)} 开始。";
        var rows=string.Join('\n',limits.Select(min=>$"- {Clock(min)}　"+(min>=start ? "可以" :
            min<end ? "不可以，上一场尚未结束" : "不可以，留空时间不足")));
        var refs=$"来源　{rules.Source.Name}、{decision.Source.Name}";
        var content="「适当延迟」没有说明最短间隔。"+source+"\n\n"+rows+"\n\n"+refs;
        if (t.Stage!=Stage.Propose)
            return Say(content+(t.Stage==Stage.Plan ? "\n\n拟写入一份说明，列出决议、计算规则和各时点的判断。" : ""));
        return new("",[new("candidate",Contracts.Propose,
            Wire.Text(new Contracts.ProposalArgs(t.Target!,"# 会议室间隔说明\n\n"+content+"\n")))],new(0,0));
    }

    // R-18, R-19, D-40. Offline 六辔 runs the kernel on every provided table source and restates
    // its result word for word. Without a table, guide the user instead of blocking submission.
    private static Completion Kernel(Turn t,string[] outputs)
    {
        var tables=t.Sources.Where(s=>!s.Instruction).ToArray();
        if (outputs.Length==0)
            return tables.Length==0 ? new("当前处于六辔 Agent（离线模式），还没有收到依赖表。你可以点击输入框左下角的「+」添加含 ```liupei-graph``` 的文本文件，或直接把依赖表粘贴到消息里发送；配置在线模型后也可以先对话，由我协助整理依赖表。",[],new(0,0),true) :
                new("",tables.Select((s,n)=>new ToolCall("graph-"+n,Contracts.Graph,
                    Wire.Text(new Contracts.ReadArgs(s.Id)))).ToArray(),new(0,0));
        var facts=outputs.Select(body=>System.Text.Json.JsonSerializer.Deserialize(body,AgentJsonContext.Strict.MethodFact)!).ToArray();
        var text=new System.Text.StringBuilder("离线练习，结果由本机规则内核给出，没有调用模型。\n");
        foreach (var f in facts)
        {
            var name=t.Sources.FirstOrDefault(s=>s.Id==f.Material)?.Name ?? "所选材料";
            text.Append("\n**").Append(name).Append("**　").Append(Contracts.Route(f)).Append('\n');
            foreach (var step in f.Steps) text.Append("- ").Append(step.Text).Append('\n');
            foreach (var c in f.Candidates)
                text.Append("\n撤回条件\n").AppendJoin("",c.Withdraw.Select(w=>"- "+w+"\n"));
            if (f.Checks.Length>0)
                text.Append("\n改后回查\n").AppendJoin("",f.Checks.Select((c,n)=>(n+1)+". "+c+"\n"));
            if (f.Handed.Length>0)
                text.Append("\n交给你核对\n").AppendJoin("",f.Handed.Select(c=>"- "+c+"\n"));
        }
        text.Append("\n").Append(DependencyKernel.Translation).Append("没有写入任何文件。");
        return new(text.ToString(),[],new(0,0),facts.All(f=>f.Route=="abstained"));
    }

    // R-28..R-32, D-38. Offline 六辔 Agent runs the deterministic core harness on every selected
    // non-instruction material, restates the plain-Chinese result, and enters Plan/Propose ONLY when
    // the harness itself passed DraftGate (explicit write + verified rollback + clean Name/Deed/Result).
    private static Completion Harness(Turn t,string[] outputs)
    {
        var tables=t.Sources.Where(s=>!s.Instruction).ToArray();
        if (outputs.Length==0)
            return tables.Length==0 ? new("当前处于六辔 Agent（离线模式），还没有收到编排表或依赖表。你可以点击输入框左下角的「+」添加含 ```liupei-harness``` 或 ```liupei-graph``` 的文本文件，或直接把表格粘贴到消息里发送；配置在线模型后也可以先对话，由我协助整理。",[],new(0,0),true) :
                new("",tables.Select((s,n)=>new ToolCall("harness-"+n,Contracts.Harness,
                    Wire.Text(new Contracts.ReadArgs(s.Id)))).ToArray(),new(0,0));
        var facts=outputs.Select(body=>System.Text.Json.JsonSerializer.Deserialize(body,AgentJsonContext.Strict.MethodFact)!).ToArray();
        var body=new System.Text.StringBuilder();
        foreach (var f in facts)
        {
            var name=t.Sources.FirstOrDefault(s=>s.Id==f.Material)?.Name ?? "所选材料";
            body.Append("**").Append(name).Append("**　").Append(Contracts.Route(f)).Append('\n');
            foreach (var step in f.Steps) body.Append("- ").Append(step.Text).Append('\n');
            foreach (var c in f.Candidates)
                body.Append("\n撤回条件\n").AppendJoin("",c.Withdraw.Select(w=>"- "+w+"\n"));
            if (f.Checks.Length>0)
                body.Append("\n改后回查\n").AppendJoin("",f.Checks.Select((c,n)=>(n+1)+". "+c+"\n"));
            if (f.Handed.Length>0)
                body.Append("\n交给你核对\n").AppendJoin("",f.Handed.Select(c=>"- "+c+"\n"));
            if (f.Harness is { } h)
            {
                body.Append("\n退路核验：").Append(h.Rollback.Reason).Append('\n');
                body.Append("循名验实：").Append(LiupeiHarness.VerdictLabel(h.Verification.Verdict))
                    .Append("。").Append(h.Verification.Reason).Append('\n');
            }
        }
        var canDraft=facts.Length>0 && facts.All(f=>f.Harness?.DraftGate=="allowDraft");
        if (t.Stage==Stage.Propose && canDraft && !string.IsNullOrEmpty(t.Target))
        {
            var doc="# 六辔 Agent 核验候选\n\n"+body.ToString()+"\n"+DependencyKernel.Translation+"\n";
            return new("",[new("candidate",Contracts.Propose,
                Wire.Text(new Contracts.ProposalArgs(t.Target!,doc)))],new(0,0));
        }
        var header="离线练习（六辔 Agent），结果由本机核心编排底座给出，没有调用模型。\n\n";
        var footer=t.Stage==Stage.Plan && canDraft
            ? "\n先验退路已核验通过，拟将上述结论整理写入已授权目标文件，请审阅计划后再逐次批准。"
            : "\n"+DependencyKernel.Translation+"没有写入任何文件。";
        var needsInput=facts.All(f=>f.Route is "abstained" or "research_only" or "unwired");
        return new(header+body+footer,[],new(0,0),needsInput);
    }

    // R-13. Offline mode never imitates reasoning: it states the mode, lists the method's own
    // section headings and the candidate files, and stops before any plan or proposal.
    private static Completion Manual(SkillUse skill,string[] outputs)
    {
        var read=outputs.Select(body=>System.Text.Json.JsonSerializer.Deserialize(body,AgentJsonContext.Strict.ReadResult)!)
            .Where(d=>!d.Source.Instruction).Select(d=>d.Source.Name).ToArray();
        var steps=string.Join('\n',skill.Outline.Select((h,n)=>$"{n+1}. {h}"));
        var text="离线练习，没有调用模型，以下不是推理结果。\n\n你选择了「"+skill.Label+"」"+skill.Version+
            "（摘要 "+skill.Digest[..8]+"）。请按方法手工起草：\n\n"+steps+
            "\n\n候选产物　"+string.Join("、",skill.Outputs)+
            "\n依据　"+(read.Length==0 ? "只用输入的内容" : string.Join("、",read))+
            "\n\n这次练习没有写入任何文件。配置在线模型后，可以用同一技能重新发送，那时按会话的访问权限读写。";
        return new(text,[],new(0,0),true);
    }

    // M6 #136. Offline deterministic summary over a single authorized external resource container.
    private static Completion SummarizeExternalResource(ExternalToolCapability res,string[] outputs)
    {
        if (outputs.Length==0)
            return new("",[new("res-0",ResourceGrantPolicy.ToolName,
                Wire.Text(new ResourceToolArgument(res.ResourceId,ResourceGrantPolicy.ReadAction)))],new(0,0));
        var raw=outputs[^1];
        try
        {
            using var doc=System.Text.Json.JsonDocument.Parse(raw);
            var root=doc.RootElement;
            if (!root.TryGetProperty("ok",out var okProp) || okProp.ValueKind!=System.Text.Json.JsonValueKind.True)
            {
                var errMsg=root.TryGetProperty("error",out var e) && e.ValueKind==System.Text.Json.JsonValueKind.String
                    ? e.GetString() ?? "读取被拒绝。" : "读取被拒绝。";
                return new(errMsg,[],new(0,0),true);
            }
            var src=root.GetProperty("source");
            var provider=src.GetProperty("provider").GetString() ?? res.AppName;
            var bookId=src.GetProperty("bookId").GetString() ?? res.ResourceId;
            var bookName=src.GetProperty("bookName").GetString() ?? res.ResourceLabel;
            var digest=src.GetProperty("digest").GetString() ?? "";
            var items=root.GetProperty("items").EnumerateArray().ToArray();
            var sb=new System.Text.StringBuilder();
            sb.Append($"已按单本只读授权总结「{bookName}」（编号 `{bookId}`，共 {items.Length} 篇）。\n\n");
            if (items.Length==0)
                sb.Append("这本笔记目前没有已保存条目。\n");
            else
            {
                foreach (var item in items)
                {
                    var title=item.TryGetProperty("title",out var tv) ? tv.GetString() ?? "无标题" : "无标题";
                    var id=item.TryGetProperty("id",out var iv) ? iv.GetString() ?? "" : "";
                    var body=item.TryGetProperty("body",out var bv) ? (bv.GetString() ?? "").Replace('\n',' ').Trim() : "";
                    var brief=Longe.Core.SurrogateSafeClip.KeepHead(body,140);
                    sb.Append($"- **{title}**（`{id}`）：{(brief.Length==0 ? "（空正文）" : brief)}\n");
                }
            }
            var shortDigest=digest.Length>12 ? digest[..12] : digest;
            sb.Append($"\n来源：{provider} · {bookName}（`{bookId}`，摘要 `{shortDigest}`，接口 `{res.InterfaceId}`，仅只读未改写原件）");
            return new(sb.ToString(),[],new(0,0));
        }
        catch
        {
            return new("外部只读资源返回无法解析，未生成摘要。",[],new(0,0),true);
        }
    }
}
internal sealed record ReadResult(SourceStamp Source,string Text);
