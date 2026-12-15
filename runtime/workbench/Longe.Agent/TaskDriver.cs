using System.Text;

namespace Longe.Agent;

public sealed partial class AgentDesk
{
    private sealed record Decision(string Id,string Kind,string Text,Proposal? Proposal,DateTimeOffset Until,
        AskItem[]? Questions=null,ProjectAction? Action=null)
    {
        internal TaskCompletionSource<Outcome> Answer { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // How a decision continues the task. A document decision or a refusal ends it.
    private enum Course { End, Draft, Revise, Answered, Approved, Denied }
    private sealed record Outcome(Course Course,string Text="");

    private sealed class Job(Conversation s,string id,AccessGrant grant,IModel model,string question,bool write,string editor,
        SkillProfile? skill=null,MethodStamp? method=null,ProjectTools? project=null)
    {
        internal readonly Conversation Session=s;
        internal readonly string Id=id;
        internal readonly AccessGrant Grant=grant;
        internal readonly IModel Model=model;
        internal readonly string Question=question;
        internal readonly bool Write=write;
        internal readonly string Editor=editor;
        internal readonly SkillProfile? Skill=skill;
        internal readonly MethodStamp? Method=method;
        internal readonly ProjectTools? Project=project;
        // R-13. Offline skills only explain the manual steps, even with a preselected target.
        // R-18. 六辔 only answers read-only. Keep the original write flag for permission checks.
        internal Stage Stage=write && method==null && (skill==null || model.Profile.External) ? Stage.Plan : Stage.Answer;
        internal readonly List<Line> Messages=[];
        internal readonly CancellationTokenSource Cancel=new();
        internal Task Cleanup=Task.CompletedTask;
        internal readonly StringBuilder Visible=new();
        internal int Frame;
        internal string Step="";
        internal Decision? Pending;
        internal bool ReceivedEvidence;
        internal readonly HashSet<string> PendingTools=new(StringComparer.Ordinal);
        internal Turn NextTurn()=>new(Session.Id,Id,Step,Stage,Question,
            [new("system",Contracts.Instruction(Stage,Grant,Skill,Method,Model.Profile.Dialogue,Project)),..Messages],
            Grant.Materials.Select(m=>m.Source).ToArray(),Stage==Stage.Propose ? Grant.TargetId : null,
            Contracts.Tools(Stage,Grant,Method,Model.Profile.Dialogue,Project),Skill==null ? null : Contracts.Use(Skill),Method);
    }

    private const int MaxSteps=8,MaxRounds=40;
    // R-22. Work in a project takes many small steps.
    private const int ProjectSteps=100,ProjectRounds=200;

    private static void SetHistory(Job job,HistoryItem[] rows)
    {
        job.Messages.Clear();
        job.Messages.AddRange(ContextView.Lines(rows));
        job.Messages.Add(new("user",job.Question));
    }

    private static bool Fits(Job job,Turn turn)
    {
        var profile=job.Model.Profile;
        var bytes=job.Model.Measure(turn);
        return bytes>=0 && bytes<=profile.MaxInput && (long)bytes+profile.Reserve<=profile.Capacity;
    }

    private static HistoryItem[] History(Conversation s,Access view)=>
        ContextView.Authorized(s,view.From,view.Handoff);

    private object Compress(SessionVersion input)
    {
        var s=log.Read(input.Session);
        Fresh(s,input.Expected);
        Idle(s);
        var view=View(s);
        view.Grant.Check();
        var result=ContextView.Compact(s,History(s,view));
        Summarize(s,result);
        return new {s.Seq,result.Before,result.After,result.References};
    }

    private void Summarize(Conversation s,Condensed result)
    {
        // Pure local projection, separate from provider usage. References preserve the original order.
        log.Append(s,new Note("summary",result.Text,Code:"LOCAL_BYTES",References:result.References,
            Usage:new Usage(result.Before,result.After)));
    }

    // R-2, R-10. Only builds the context. The caller persists the summary after every
    // admission check has passed, so a refused submission leaves the journal unchanged.
    private Condensed? Prepare(Job job,Access view)
    {
        var s=job.Session;
        var rows=History(s,view);
        SetHistory(job,rows);
        if (Fits(job,job.NextTurn())) return null;
        Condensed result;
        try { result=ContextView.Compact(s,rows); }
        catch (DeskError) { throw new DeskError("CAPACITY"); }
        SetHistory(job,[new(s.Seq+1,"summary",result.Text),..rows[^2..]]);
        if (!Fits(job,job.NextTurn())) throw new DeskError("CAPACITY");
        return result;
    }

    private void Move(Job job,JobSignal signal,string kind,string text="",string? code=null,DocumentFact? document=null)
    {
        var s=job.Session;
        if (s.Task!=job.Id || s.Phase==null) throw new DeskError("STALE");
        var next=Decisions.Advance(s.Phase.Value,signal) ?? throw new DeskError("STALE");
        log.Append(s,new Note(kind,text,job.Id,next,Code:code,Document:document,Step:job.Step));
    }

    private async Task DriveAsync(Job job)
    {
        try
        {
            lock (sync)
            {
                Check(job,false);
                Move(job,JobSignal.Start,"running");
            }
            // R-9. Eight steps without the user, and a hard limit however often they answer.
            var (steps,rounds)=job.Project==null ? (MaxSteps,MaxRounds) : (ProjectSteps,ProjectRounds);
            int left=steps;
            for (var round=1;round<=rounds && left-->0;round++)
            {
                var (turn,reply)=await GenerateAsync(job,round).ConfigureAwait(false);
                if (reply.Calls.Any(c=>ProjectTools.Known(c.Name)))
                {
                    // Verify admitted only tools of this turn. A question or a proposal never has company.
                    if (await WorkAsync(job,turn,reply).ConfigureAwait(false)) left=steps;
                    continue;
                }
                if (reply.Calls.Length>0 && reply.Calls.All(c=>c.Name is Contracts.Read or Contracts.Graph or Dialogue.Todo))
                {
                    await ReadAsync(job,turn,reply).ConfigureAwait(false);
                    continue;
                }
                Decision decision;
                lock (sync)
                {
                    Check(job);
                    var unresolved=reply.NeedsInput || reply.Text.TrimStart().StartsWith("需要确认",StringComparison.Ordinal);
                    if (reply.Calls is [{Name:Dialogue.Ask} call])
                    {
                        var questions=Dialogue.Questions(call);
                        var until=Now+Dialogue.Patience;
                        decision=new(Wire.Digest(new {job.Id,job.Step,questions,job.Grant.Revision,until}),"question",
                            string.Join("\n",questions.Select(q=>q.Question)),null,until,questions);
                        log.Append(job.Session,new Note("question",decision.Text,job.Id,
                            Decisions.Advance(job.Session.Phase!.Value,JobSignal.Prompt) ?? throw new DeskError("STALE"),
                            Step:job.Step,Questions:questions));
                    }
                    else if (reply.Calls.Length==1)
                    {
                        var args=Contracts.Parse<Contracts.ProposalArgs>(reply.Calls[0]);
                        var proposal=Proposal.Review(binding,job.Session,job.Grant,args.TargetId,args.Text,Now);
                        documents.Available(proposal.Fact);
                        decision=new(proposal.Fact.Binding,"document","请核对一份文档的修改。",proposal,proposal.Until);
                        Move(job,JobSignal.Prompt,"review",decision.Text,document:proposal.Fact);
                    }
                    else if (job.Stage==Stage.Plan && !unresolved)
                    {
                        if (job.Grant.Materials.Length>0 && !job.ReceivedEvidence) throw new DeskError("NO_EVIDENCE");
                        var until=Now.AddMinutes(10);
                        decision=new(Wire.Digest(new {job.Id,job.Step,reply.Text,job.Grant.Revision,until}),"plan",
                            reply.Text,null,until);
                        Move(job,JobSignal.Prompt,"plan",reply.Text);
                    }
                    else
                    {
                        Move(job,JobSignal.Finish,"answer",reply.Text,unresolved ? "NEEDS_INPUT" : null);
                        return;
                    }
                    job.Pending=decision;
                }
                var remaining=decision.Until-Now;
                if (remaining<=TimeSpan.Zero) throw new DeskError("EXPIRED");
                var outcome=await decision.Answer.Task.WaitAsync(remaining,time,job.Cancel.Token).ConfigureAwait(false);
                if (outcome.Course==Course.End) return;
                left=steps;
                lock (sync)
                {
                    Check(job);
                    if (outcome.Course==Course.Answered)
                    {
                        job.Messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
                        job.Messages.Add(new("tool",outcome.Text,Correlation:reply.Calls[0].Id));
                        continue;
                    }
                    job.Messages.Add(new("assistant",decision.Text));
                    if (outcome.Course==Course.Revise)
                    {
                        job.Messages.Add(new("user","请按下面的意见修改计划，再给我确认。\n"+outcome.Text));
                        continue;
                    }
                    job.Messages.Add(new("user","我已确认计划。请给出一份完整文档的提案，等我另行批准。"));
                    job.Stage=Stage.Propose;
                }
            }
            throw new DeskError("STEP_LIMIT");
        }
        catch (Exception err) when (err is not OutOfMemoryException)
        {
            lock (sync)
            {
                var s=job.Session;
                try
                {
                    if (s.Task!=job.Id || s.ReadOnly || !s.Busy) return;
                    foreach (var step in job.PendingTools)
                    {
                        var started=s.Events.Any(e=>e.Item.Task==job.Id && e.Item.Step==step && e.Item.Kind=="toolStarted");
                        log.Append(s,new Note("toolInterrupted",Task:job.Id,Step:step,
                            Code:started ? "TOOL_OUTCOME_UNKNOWN" : "TOOL_NOT_STARTED"));
                    }
                    // GenerateAsync has already written the end record of the last attempt.
                    if (s.Phase==JobState.Stopping) return; // The last callback still owns the turn.
                    var code=err switch
                    {
                        ModelError e=>e.Code, DeskError e=>e.Code,
                        TimeoutException=>"EXPIRED", _=>"INTERRUPTED"
                    };
                    if (s.Phase==JobState.Accepted) Move(job,JobSignal.Interrupt,"interrupt",code:code);
                    else Move(job,JobSignal.Fail,"failed","执行中断。",code,s.RecoveredDocument());
                }
                catch (Exception e) when (e is not OutOfMemoryException) { s.Broken=true; }
            }
        }
        finally
        {
            Task cleanup;
            lock (sync)
            {
                job.Pending=null;
                cleanup=job.Cleanup;
            }
            try { await cleanup.ConfigureAwait(false); }
            catch (Exception e) when (e is not OutOfMemoryException) { /* preserve the first stop reason */ }
            lock (sync)
            {
                var s=job.Session;
                try
                {
                    // S-9. Keep the slot occupied until callbacks have drained. One durable
                    // terminal event and the release of the slot are visible together.
                    if (s.Task==job.Id && !s.ReadOnly && s.Phase==JobState.Stopping)
                        Move(job,JobSignal.Halted,"stopped","已终止。");
                }
                catch (Exception e) when (e is not OutOfMemoryException) { s.Broken=true; }
                finally { active.Remove(s.Id); }
            }
            job.Cancel.Dispose();
        }
    }

    private async Task<(Turn,Completion)> GenerateAsync(Job job,int round)
    {
        var token=job.Cancel.Token;
        for (int attempt=1;;attempt++)
        {
            token.ThrowIfCancellationRequested();
            var step=$"{round}/{attempt}/{Wire.Id()}";
            Task<Completion>? pending=null;
            Turn? turn=null;
            Completion? reply=null;
            Exception? failure=null;
            TimeSpan? delay=null;
            var observing=true;
            // R-3, R-12. An attempt is open from its durable intent until exactly one end record.
            bool opened=false,ended=false;
            long? started=null,firstText=null;
            long Elapsed()=>Math.Max(0,(long)time.GetElapsedTime(started!.Value).TotalMilliseconds);
            RequestTime? Measured()=>started==null ? null : new RequestTime(Elapsed(),firstText);
            void OnText(string text)
            {
                lock (sync)
                {
                    if (!observing || job.Step!=step || token.IsCancellationRequested || closed ||
                        job.Session.Phase!=JobState.Running) return;
                    if (job.Visible.Length+text.Length>128*1024) throw new ModelError("LIMIT");
                    if (text.Length>0) firstText??=Elapsed();
                    job.Visible.Append(text);
                    job.Frame++;
                }
            }
            try
            {
                await binding.AtBoundary(()=>
                {
                    lock (sync)
                    {
                        Check(job);
                        ValidateModel(job.Model,job.Grant,job.Write,job.Session.Id,job.Id);
                        if ((job.Model as GroupTask)?.TakeNotice() is { } handover)
                        {
                            // R-10. Another model takes over: none of the former one's private state goes along.
                            for (var i=0;i<job.Messages.Count;i++) job.Messages[i]=job.Messages[i] with {PrivateReasoning=null};
                            log.Append(job.Session,new Note("retry",handover,job.Id,Code:"SOURCE_SWITCH"));
                        }
                        job.Step=step;
                        job.Visible.Clear();
                        job.Frame=0;
                        turn=job.NextTurn();
                        if (!Fits(job,turn) && job.Project!=null) turn=Shorten(job,turn);
                        if (!Fits(job,turn)) throw new DeskError("CAPACITY");
                        job.Model.Preflight(turn);
                        // D-28. Capture the actual step, including the tools of this phase only.
                        var p=job.Model.Profile;
                        var options=new RequestInfo(turn.Stage,p.Label,p.Destination,p.External,
                            turn.Messages[0].Content,turn.Tools,p.Capacity,p.Reserve,p.MaxInput,
                            job.Model.Measure(turn),turn.Messages.Length,turn.Target);
                        log.Append(job.Session,new Note("modelIntent",Task:job.Id,Step:step,
                            Model:p.Id,Fingerprint:Wire.Digest(turn),Options:options));
                        opened=true;
                        Check(job);
                        log.Append(job.Session,new Note("dispatch",Task:job.Id,Step:step));
                        started=time.GetTimestamp();
                        pending=job.Model.BeginAsync(turn,OnText,token);
                    }
                },token).ConfigureAwait(false);
                reply=await (pending ?? throw new DeskError("DENIED")).ConfigureAwait(false);
                lock (sync)
                {
                    observing=false;
                    Check(job);
                    Contracts.Verify(reply,turn!);
                    log.Append(job.Session,new Note("settled",Task:job.Id,Step:step,
                        Usage:reply.Usage,Code:job.Model.Profile.External ? "PROVIDER" : "LOCAL_BYTES",
                        Timing:Measured()));
                    ended=true;
                    job.Visible.Clear();
                    return (turn!,reply);
                }
            }
            catch (ModelError err)
            {
                failure=err;
                lock (sync)
                {
                    observing=false;
                    Check(job,false);
                    var visible=err.Code=="NO_PROPOSAL" && reply!=null ? reply.Text : job.Visible.ToString();
                    // D-35. A group moves to its next source at once, only before any output is emitted, within the same attempt budget.
                    var moved=attempt<=5 && !token.IsCancellationRequested && job.Visible.Length==0 &&
                        job.Model is GroupTask g && turn!=null && g.Advance(err,turn);
                    delay=moved ? TimeSpan.Zero : Contracts.Backoff(err,attempt,
                        job.Model.AllowRetry && attempt<=job.Model.MaxRetries,Random.Shared.NextDouble());
                    log.Append(job.Session,new Note("attemptFailed",visible,job.Id,
                        Code:err.Code,Step:step,Usage:reply?.Usage ?? err.Usage,Timing:Measured()));
                    ended=true;
                    job.Visible.Clear();
                    if (delay==null) throw;
                    if (!moved) log.Append(job.Session,new Note("retry",$"等待 {delay.Value.TotalSeconds:0.##} 秒后再试。",job.Id,
                        Code:err.Code,Step:step));
                }
            }
            catch (Exception err) when (err is not OutOfMemoryException)
            {
                failure=err;
                throw;
            }
            finally
            {
                lock (sync)
                {
                    observing=false;
                    // Stop, revocation, a refusal before sending or a fault: still exactly one end
                    // record, and before the task's terminal record. Formal.Harness.react fixed.
                    if (opened && !ended) Abandon(job,step,pending!=null,reply,failure,Measured());
                }
            }
            await Task.Delay(delay!.Value,time,token).ConfigureAwait(false);
        }
    }

    // R-3, R-12. The single end record of an attempt that did not settle normally. A
    // refusal before sending is "not started"; a stop or revocation is "stopped"; a
    // definite failure keeps its code; a lost reply after sending stays "unknown".
    private void Abandon(Job job,string step,bool sent,Completion? reply,Exception? failure,RequestTime? timing)
    {
        var s=job.Session;
        try
        {
            if (s.Task!=job.Id || s.ReadOnly || !s.Busy) return;
            var close=Decisions.Abandon(sent,reply!=null || failure is ModelError,job.Cancel.IsCancellationRequested);
            var guarded=closed || View(s).Grant.Revision!=job.Grant.Revision;
            var text=Decisions.KeepsText(close,guarded) ? job.Visible.ToString() : "";
            var usage=reply?.Usage ?? (failure as ModelError)?.Usage;
            log.Append(s,close switch
            {
                AttemptClose.NotStarted=>new Note("modelInterrupted",Task:job.Id,Step:step,Code:"MODEL_NOT_STARTED"),
                AttemptClose.Unknown=>new Note("modelInterrupted",text,job.Id,Step:step,
                    Code:"MODEL_OUTCOME_UNKNOWN",Timing:timing),
                AttemptClose.Stopped=>new Note("attemptFailed",text,job.Id,Step:step,Code:"CANCELLED",
                    Usage:usage,Timing:timing),
                _=>new Note("attemptFailed",text,job.Id,Step:step,Usage:usage,Timing:timing,
                    Code:failure switch { DeskError e=>e.Code, ModelError e=>e.Code, _=>"INTERRUPTED" }),
            });
        }
        catch (Exception e) when (e is not OutOfMemoryException) { s.Broken=true; }
        finally { job.Visible.Clear(); }
    }

    private async Task ReadAsync(Job job,Turn turn,Completion reply)
    {
        var all=reply.Calls.Select((c,i)=>(Call:c,Key:turn.Step+"/"+i+"/"+c.Id)).ToArray();
        var notes=all.Where(c=>c.Call.Name==Dialogue.Todo).Select(c=>(c.Call,c.Key,Items:Dialogue.Todos(c.Call))).ToArray();
        // Project tools of the same step follow in WorkAsync, under the same assistant message.
        var calls=all.Where(c=>c.Call.Name!=Dialogue.Todo && !ProjectTools.Known(c.Call.Name)).Select(c=>(c.Call,Id:Contracts.Parse<Contracts.ReadArgs>(c.Call).MaterialId,
            c.Key,Graph:c.Call.Name==Contracts.Graph)).ToArray();
        lock (sync)
        {
            Check(job);
            foreach (var call in calls)
            {
                var source=turn.Sources.Single(m=>m.Id==call.Id);
                log.Append(job.Session,new Note("tool",(call.Graph ? "依赖两面 " : "读取 ")+source.Name,job.Id,
                    Step:call.Key,Sources:[source],Method:call.Graph ? job.Method : null));
                job.PendingTools.Add(call.Key);
            }
            foreach (var call in calls) log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:call.Key));
            job.Messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
            // R-27. A to-do update is complete as soon as the journal has it.
            foreach (var note in notes)
            {
                var text=Dialogue.Progress(note.Items);
                log.Append(job.Session,new Note("tool",text,job.Id,Step:note.Key,Todos:note.Items));
                log.Append(job.Session,new Note("toolResult",text,job.Id,Step:note.Key));
                job.Messages.Add(new("tool",text,Correlation:note.Call.Id));
            }
        }
        // Run independent reads concurrently. Never let completion order reassign a correlation.
        var token=job.Cancel.Token;
        var tasks=calls.Select(call=>Task.Run(()=>
        {
            token.ThrowIfCancellationRequested();
            var item=job.Grant.Read(call.Id);
            // R-19. The kernel runs on the authorized text only after the same read check.
            return (Read:new ReadResult(item.Source,item.Text),
                Fact:call.Graph ? DependencyKernel.Run(item.Source.Id,item.Text) : null);
        },token)).ToArray();
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        finally
        {
            lock (sync)
            {
                Check(job);
                for (int i=0;i<calls.Length;i++)
                {
                    if (!tasks[i].IsCompletedSuccessfully) continue;
                    var (data,fact)=tasks[i].Result;
                    var call=calls[i];
                    if (data.Source.Id!=call.Id || !job.PendingTools.Remove(call.Key))
                        throw new DeskError("CALL_MISMATCH");
                    if (fact==null)
                    {
                        log.Append(job.Session,new Note("toolResult","已读取 "+data.Source.Name,job.Id,
                            Sources:[data.Source],Step:call.Key));
                        job.Messages.Add(new("tool",Wire.Text(data),Correlation:call.Call.Id));
                        job.ReceivedEvidence=true;
                        continue;
                    }
                    // R-20. The journal keeps the kernel's conclusion, never the table's evidence text.
                    log.Append(job.Session,new Note("toolResult","依赖两面 "+data.Source.Name+" · "+Contracts.Route(fact),
                        job.Id,Sources:[data.Source],Step:call.Key,Finding:fact));
                    job.Messages.Add(new("tool",Wire.Text(fact),Correlation:call.Call.Id));
                }
            }
        }
    }
}
