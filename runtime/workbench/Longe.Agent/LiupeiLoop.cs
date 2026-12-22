using System.Text;

namespace Longe.Agent;

// R-34, R-36 §6, R-40..R-43 (D-46, D-47, D-58). The plain-language loading loop of 六辔 Agent,
// batch 1A, read-only. Triage, the covenant card, probes on the deed account, staging, cold reads in a
// zero-history round, confirmations by the user and the delivery card. Every round the program
// computes the one move it allows; the model only works inside that move.
public sealed partial class AgentDesk
{
    private enum LoadStep { Continue, Decided, Ended }

    // R-34 §1. The seven topics are refused before any model call or kernel, with no term lit, on every
    // path of 六辔 Agent: plain language, a sealed table, or a model without tools.
    private bool Refused(Job job)
    {
        if (job.Executor!="liupei" || LiupeiTriageText.Topic(job.Question) is not { } topic) return false;
        lock (sync)
        {
            Check(job);
            Move(job,JobSignal.Finish,"answer",LiupeiTriageText.Refusal(topic),"NON_ENTRY_DOMAIN",
                liupei:new LiupeiCaseRecord("triage",job.Case?.Version ?? 0,job.Case?.CovenantCode ?? "none",Triage:"nonEntry"));
        }
        return true;
    }

    private async Task LoadAsync(Job job)
    {
        var c=job.Case!;
        var (steps,rounds)=job.Project==null ? (MaxSteps,MaxRounds) : (ProjectSteps,ProjectRounds);
        int left=steps;
        for (var round=1;round<=rounds && left-->0;round++)
        {
            await RefreshAsync(job).ConfigureAwait(false);
            var (turn,reply)=await GenerateAsync(job,round).ConfigureAwait(false);
            if (reply.Calls.Length==0)
            {
                lock (sync)
                {
                    Check(job);
                    // R-43. Words alone are a delivery: the program writes the basis and the badge.
                    Deliver(job,reply.Text,"");
                }
                return;
            }
            if (reply.Calls.FirstOrDefault(x=>x.Name==Dialogue.Ask) is { } ask)
            {
                Decision decision;
                Dictionary<string,string> todos;
                lock (sync)
                {
                    Check(job);
                    // R-27, D-87. The to-do list may be updated in the same step, before the wait begins.
                    todos=RecordTodos(job,turn,reply);
                    decision=Question(job,Dialogue.Questions(ask));
                    c.QuestionPending=true;
                }
                Outcome answered;
                try { answered=await WaitAsync(job,decision).ConfigureAwait(false); }
                finally { lock (sync) c.QuestionPending=false; }
                lock (sync)
                {
                    Check(job);
                    job.Messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
                    foreach (var call in reply.Calls)
                        job.Messages.Add(new("tool",todos.GetValueOrDefault(call.Id) ?? answered.Text,Correlation:call.Id));
                }
                left=steps;
                continue;
            }
            var step=await StepAsync(job,round,turn,reply).ConfigureAwait(false);
            if (step==LoadStep.Ended) return;
            if (step==LoadStep.Decided) left=steps;
        }
        throw new DeskError("STEP_LIMIT");
    }

    // R-36 §6 察今, R-40. Compare every file read so far with the disk, then compute the readings and the
    // move. A new snapshot version is journalled once, with names, claims and digests only.
    private async Task RefreshAsync(Job job)
    {
        var c=job.Case!;
        string[] files;
        lock (sync)
        {
            Check(job);
            files=c.ReadFiles.ToArray();
        }
        var project=job.Project;
        var now=await Task.Run(()=>files.ToDictionary(f=>f,f=>project?.DigestNow(f),StringComparer.Ordinal),
            job.Cancel.Token).ConfigureAwait(false);
        lock (sync)
        {
            Check(job);
            c.CheckToday(path=>now.GetValueOrDefault(path));
            c.PlanMode=job.Session.Mode==AccessMode.Plan;
            var (next,reins,kernel)=c.Compute();
            job.Next=next;
            job.Reins=reins;
            if (c.Version==job.Journalled) return;
            job.Journalled=c.Version;
            log.Append(job.Session,new Note("liupei","快照 v"+c.Version+"，下一着："+next.Text,job.Id,Step:job.Step,
                Generation:binding.Generation,Liupei:c.Snapshot("snapshot",next,reins,kernel)));
        }
    }

    private void Deliver(Job job,string result,string next)
    {
        var c=job.Case!;
        var card=c.Card(string.IsNullOrWhiteSpace(result) ? "（没有写结果）" : result,next,false);
        Move(job,JobSignal.Finish,"answer",LiupeiCase.Render(card),liupei:c.Snapshot("delivery",job.Next,job.Reins,delivery:card));
    }

    private Decision Question(Job job,AskItem[] questions)
    {
        var until=Now+Dialogue.Patience;
        var decision=new Decision(Wire.Digest(new {job.Id,job.Step,questions,job.Grant.Revision,until}),"question",
            string.Join("\n",questions.Select(q=>q.Question)),null,until,questions:questions);
        log.Append(job.Session,new Note("question",decision.Text,job.Id,
            Decisions.Advance(job.Session.Phase!.Value,JobSignal.Prompt) ?? throw new DeskError("STALE"),
            Step:job.Step,Questions:questions,Generation:binding.Generation));
        job.Pending=decision;
        return decision;
    }

    private async Task<Outcome> WaitAsync(Job job,Decision decision)
    {
        var remaining=decision.Until-Now;
        if (remaining<=TimeSpan.Zero) throw new DeskError("EXPIRED");
        return await decision.Answer.Task.WaitAsync(remaining,time,job.Cancel.Token).ConfigureAwait(false);
    }

    // One reply of the drafting round. Staging comes first, so an expectation staged with a probe in the
    // same reply was written before that probe's result was seen (R-41 §2). Probes claim their check
    // before they run (R-42 §2). Cold reads run after the probes, each in its own zero-history round.
    private async Task<LoadStep> StepAsync(Job job,int round,Turn turn,Completion reply)
    {
        var c=job.Case!;
        var all=reply.Calls.Select((call,i)=>(Call:call,Key:turn.Step+"/"+i+"/"+call.Id)).ToArray();
        var stage=all.FirstOrDefault(x=>x.Call.Name==Contracts.Snapshot);
        var extra=all.Where(x=>x.Call.Name==Contracts.Snapshot && x.Key!=stage.Key).ToArray();
        var probes=all.Where(x=>ProjectTools.Readers.Contains(x.Call.Name) || x.Call.Name==Contracts.Read).ToArray();
        var claimed=new bool[probes.Length];
        LiupeiCase.StageResult? staged=null;
        lock (sync)
        {
            Check(job);
            job.Messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
            foreach (var (call,key) in all)
            {
                if (call.Name==Dialogue.Todo)
                {
                    // R-27. A to-do update is complete as soon as the journal has it.
                    var items=Dialogue.Todos(call);
                    var text=Dialogue.Progress(items);
                    log.Append(job.Session,new Note("tool",text,job.Id,Step:key,Todos:items,Generation:binding.Generation));
                    log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:key,Generation:binding.Generation));
                    log.Append(job.Session,new Note("toolResult",text,job.Id,Step:key,Generation:binding.Generation));
                    job.Messages.Add(new("tool",text,Correlation:call.Id));
                    continue;
                }
                log.Append(job.Session,new Note("tool",Describe(turn,call),job.Id,Step:key,Code:call.Name,
                    Generation:binding.Generation,Executor:job.Executor));
                job.PendingTools.Add(key);
            }
            if (stage.Call!=null)
            {
                log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:stage.Key,Generation:binding.Generation));
                staged=c.Stage(Contracts.Parse<LiupeiStageArgs>(stage.Call));
            }
            foreach (var (call,key) in extra)
            {
                log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:key,Generation:binding.Generation));
                Finish(job,call,key,new("失败：一次只交一份快照，这份没有受理。","没有受理",Failed:true),null);
            }
            for (int i=0;i<probes.Length;i++)
            {
                claimed[i]=c.ClaimProbe();
                if (claimed[i]) log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:probes[i].Key,Generation:binding.Generation));
            }
        }
        var token=job.Cancel.Token;
        var project=job.Project;
        var done=await Task.WhenAll(probes.Select((p,i)=>!claimed[i] || p.Call.Name==Contracts.Read ? Task.FromResult<ToolOutcome?>(null) :
            Task.Run<ToolOutcome?>(()=>(project ?? throw new DeskError("DENIED")).Read(p.Call,token),token))).ConfigureAwait(false);
        lock (sync)
        {
            Check(job);
            for (int i=0;i<probes.Length;i++)
            {
                var (call,key)=probes[i];
                if (!claimed[i])
                {
                    Finish(job,call,key,new("失败：留给探查的额度用完了，已进入收束，这次探查没有执行。","收束，未执行",Failed:true),null);
                    continue;
                }
                if (call.Name==Contracts.Read)
                {
                    ReadForCase(job,turn,call,key);
                    continue;
                }
                var outcome=done[i]!;
                Finish(job,call,key,outcome,outcome.Text);
                if (outcome is {Failed:false,Receipt:{ } r}) c.Record(Probe(call,r));
            }
        }
        var notes=new StringBuilder();
        foreach (var read in staged?.ColdReads ?? [])
        {
            var answer=await ColdReadAsync(job,round,read).ConfigureAwait(false);
            notes.Append(read.Ordinary ? "普通核对的冷读：" : "关系 "+read.Relation+" 的冷读：").Append(Said(answer))
                .Append(read.Ordinary && answer!=LiupeiColdAnswer.Holds ? "。这件事不按普通核对办，先交约定卡。" : "。").Append('\n');
        }
        if (stage.Call==null) return LoadStep.Continue;
        Decision decision;
        lock (sync)
        {
            Check(job);
            var (next,reins,kernel)=c.Compute();
            job.Next=next;
            job.Reins=reins;
            var record=c.Snapshot("snapshot",next,reins,kernel,staged!.Rejected);
            job.Journalled=c.Version;
            if (!job.PendingTools.Remove(stage.Key)) throw new DeskError("CALL_MISMATCH");
            log.Append(job.Session,new Note("toolResult","快照 v"+c.Version+(staged.Rejected.Length==0 ? "" : $"，{staged.Rejected.Length} 处没有受理"),
                job.Id,Step:stage.Key,Generation:binding.Generation,Liupei:record));
            job.Messages.Add(new("tool",notes+c.Reply(staged,next),Correlation:stage.Call.Id));
            // R-34 §1, D-79. The ready rule held in the zero-history round: the program answers with the verified
            // result and the place of the passage. No card, no reins, no further model round.
            if (c.Ordinary)
            {
                Move(job,JobSignal.Finish,"answer",c.OrdinaryAnswer!,"ORDINARY_DECIDED",
                    liupei:new LiupeiCaseRecord("triage",c.Version,c.CovenantCode,Triage:"ordinary"));
                return LoadStep.Ended;
            }
            if (staged.Delivery is { } delivery)
            {
                Deliver(job,delivery.Result,delivery.Next);
                return LoadStep.Ended;
            }
            if (staged.CardStaged) decision=Covenant(job);
            else if (staged.Confirms.Length>0)
            {
                decision=Question(job,staged.Confirms.Select(c.ConfirmItem).ToArray());
                c.QuestionPending=true;
            }
            else return LoadStep.Continue;
        }
        Outcome outcome2;
        try { outcome2=await WaitAsync(job,decision).ConfigureAwait(false); }
        finally
        {
            if (!staged.CardStaged)
                lock (sync) c.QuestionPending=false;
        }
        lock (sync)
        {
            Check(job);
            if (staged.CardStaged)
            {
                if (outcome2.Course==Course.Accepted)
                {
                    c.Accept();
                    job.Messages.Add(new("user","我接受了约定卡，名契已锁定。接受不批准任何写入。"));
                }
                else
                {
                    c.Return();
                    job.Messages.Add(new("user","我附意见退回了约定卡，请按意见重交：\n"+outcome2.Text));
                }
                return LoadStep.Decided;
            }
            var effects=new StringBuilder();
            for (int i=0;i<staged.Confirms.Length;i++)
            {
                var ask=staged.Confirms[i];
                var holds=Array.IndexOf(ask.Options,ask.Holds);
                var yes=outcome2.Replies?[i]?.Choices?.Contains(holds)==true;
                c.Confirmed(ask.Relation,yes);
                effects.Append(yes ? $"\n程序据此记下：{ask.Relation} 由用户确认成立（人定）。" : $"\n程序据此记下：{ask.Relation} 没有得到确认，仍不是事实。");
            }
            job.Messages.Add(new("user","我回答了确认问题：\n"+outcome2.Text+effects));
            return LoadStep.Decided;
        }
    }

    private static string Describe(Turn turn,ToolCall call)=>call.Name switch
    {
        Contracts.Snapshot=>"装盘快照",
        Contracts.Read=>"读取 "+(turn.Sources.FirstOrDefault(s=>s.Id==Contracts.Parse<Contracts.ReadArgs>(call).MaterialId)?.Name ?? "资料"),
        _=>ProjectTools.Describe(call)
    };

    private static LiupeiProbe Probe(ToolCall call,ProbeReceipt r)
    {
        var (path,pattern,include)=call.Name switch
        {
            ProjectTools.Find=>((string?)null,Contracts.Parse<ProjectTools.FindArgs>(call).Pattern,(string?)null),
            ProjectTools.Search=>Contracts.Parse<ProjectTools.SearchArgs>(call) is var a ? (a.Path,a.Pattern,a.Include) : default,
            _=>(Contracts.Parse<ProjectTools.ReadArgs>(call).Path,null,null)
        };
        return new(call.Id,call.Name,path,pattern,include,r.Lines,r.Digests,r.Count,r.Complete);
    }

    // R-5. A granted material read for the case: the same check as any read, and its lines go on the
    // deed account so they can be quoted. Materials are pinned by the grant, so 察今 does not track them.
    private void ReadForCase(Job job,Turn turn,ToolCall call,string key)
    {
        var id=Contracts.Parse<Contracts.ReadArgs>(call).MaterialId;
        Material item;
        try { item=job.Grant.Read(id); }
        catch (DeskError e)
        {
            Finish(job,call,key,new("失败：这份资料现在读不出来（"+e.Code+"）。","未读取",Failed:true),null);
            return;
        }
        var (inlineText,artifact,truncated)=artifacts.Materialize(job.Session,job.Grant,item,
            job.Snapshot.MaxInput,inlineToolOutputBytes,inlineToolOutputLines);
        var stamp=truncated ? item.Source with { Truncated=true } : item.Source;
        if (!job.PendingTools.Remove(key)) throw new DeskError("CALL_MISMATCH");
        log.Append(job.Session,new Note("toolResult","已读取 "+stamp.Name,job.Id,Sources:[stamp],Step:key,
            Generation:binding.Generation,Artifacts:artifact==null ? null : [artifact]));
        if (artifact!=null) job.Artifacts.Add(artifact);
        job.Messages.Add(new("tool",Wire.Text(new ReadResult(stamp,inlineText)),Correlation:call.Id));
        job.ReceivedEvidence=true;
        var lines=inlineText.Split('\n').Select((text,i)=>new LiupeiProbeLine(stamp.Name,i+1,text.TrimEnd('\r'))).ToArray();
        job.Case!.Record(new(call.Id,Contracts.Read,stamp.Name,null,null,lines,
            new Dictionary<string,string>(StringComparer.Ordinal),lines.Length,!truncated));
    }

    // R-41 §1. The card goes to the user's trusted view. Only acceptance locks the covenant.
    private Decision Covenant(Job job)
    {
        var card=job.Case!.CardView();
        var until=Now+Dialogue.Patience;
        var grantId=Wire.Digest(new {job.Id,job.Step,card,job.Grant.Revision,until});
        var provenance=ApprovalVerifier.CreateProvenance(binding,job.Session,job.Grant,job.Snapshot,grantId,
            "accept_covenant",job.Step,null,null,Contracts.Covenant,job.Snapshot.RuntimeVersion,
            job.Snapshot.ToolCatalogDigest,null,until);
        var decision=new Decision(grantId,"covenant","请核对约定卡："+card.Goal,null,until,provenance) { Card=card };
        Move(job,JobSignal.Prompt,"covenant",decision.Text,provenance:provenance,
            liupei:job.Case.Snapshot("covenant",job.Next,job.Reins));
        job.Pending=decision;
        return decision;
    }

    // R-41 §2, D-58, D-79. The same authorised model in a separate round that sees only the passage
    // and the claim: no history, no terms, no reasoning of the drafting round.
    private async Task<LiupeiColdAnswer> ColdReadAsync(Job job,int round,LiupeiCase.ColdReadJob read)
    {
        Completion reply;
        // The passage and the claim are data. A fresh mark around each keeps a file from closing them early.
        var mark=Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));
        var shown="<原文 "+mark+">\n"+read.Passage+"\n</原文 "+mark+">\n\n<说法 "+mark+">\n"+read.Claim+"\n</说法 "+mark+">";
        Func<Turn> isolated=()=>new Turn(job.Session.Id,job.Id,job.Step,Stage.Answer,read.Claim,
            [new("system",Contracts.ColdReadPolicy),new("user",shown)],[],null,[],null,null,job.Executor);
        (_,reply)=await GenerateAsync(job,round,isolated).ConfigureAwait(false);
        var answer=Cold(reply.Text);
        lock (sync)
        {
            Check(job);
            job.Case!.ColdReadAnswered(read,answer);
            log.Append(job.Session,new Note("coldRead",(read.Ordinary ? "普通核对的冷读：" : "关系 "+read.Relation+" 的冷读：")+Said(answer),
                job.Id,Step:job.Step,Generation:binding.Generation,Executor:job.Executor));
        }
        return answer;
    }

    // Only the three words count (04-agent). Quotes, emphasis and a full stop around the word are allowed;
    // any other answer, including a hedged or qualified one, is unclear.
    internal static LiupeiColdAnswer Cold(string text)=>
        text.Trim().Trim('「','」','『','』','"','“','”','\'','*','_','`','。','.','！','!',' ','\t','\r','\n') switch
        {
            "成立"=>LiupeiColdAnswer.Holds,
            "不成立"=>LiupeiColdAnswer.Fails,
            _=>LiupeiColdAnswer.Unclear
        };

    private static string Said(LiupeiColdAnswer answer)=>answer switch
    {
        LiupeiColdAnswer.Holds=>"成立",
        LiupeiColdAnswer.Fails=>"不成立",
        _=>"看不出"
    };
}
