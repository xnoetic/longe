using System.Text;

namespace Longe.Agent;

// D-85, R-8, R-10, R-21, R-22 (#159). Zero-history read-only Independent Cold Review.
// Triggered from the Host trusted confirmation sheet only; never uses GroupModel failover,
// never mutates main session model or outbound authorization, never exposes main chat history,
// PrivateReasoning, or author prose to the reviewer, and strictly enforces project-local read-only
// tools (find_files / search_text / read_file) even if the main conversation is in full access mode.
internal sealed record ColdReviewPreviewInput(string Session,string Task);
internal sealed record ColdReviewStartInput(
    string Session,
    string Task,
    string Model,
    string Perspective="find_holes",
    bool ConfirmCrossDestination=false,
    bool ConfirmDegraded=false);

internal sealed record ColdReviewCandidate(
    string Id,
    string Label,
    string Destination,
    bool External,
    bool DifferentVendor,
    bool RequiresOutboundConsent,
    bool ReadsProject=false);

internal sealed record ColdReviewView(
    string ReviewId,
    string Task,
    string Perspective,
    string ModelId,
    string ModelLabel,
    string Destination,
    bool Degraded,
    string Status,
    string Text,
    string? Code,
    Usage? Usage,
    long Seq);

public sealed partial class AgentDesk
{
    private sealed class ColdReviewRun(string reviewId,string task,string perspective,string modelId,
        string modelLabel,string destination,bool degraded)
    {
        internal string ReviewId { get; } = reviewId;
        internal string Task { get; } = task;
        internal string Perspective { get; } = perspective;
        internal string ModelId { get; } = modelId;
        internal string ModelLabel { get; } = modelLabel;
        internal string Destination { get; } = destination;
        internal bool Degraded { get; } = degraded;
        internal CancellationTokenSource Cancel { get; } = new();
    }

    private readonly Dictionary<string,ColdReviewRun> activeColdReviews=new(StringComparer.Ordinal);
    private const int ColdReviewMaxSteps=12;
    private const int ColdReviewMaxFileBytes=256*1024;

    private sealed record TurnPackage(
        string Goal,
        string? PlanText,
        (string Path,string[] StepKeys)[] ModifiedFiles,
        (string Command,string Brief,bool Failed)[] Commands,
        string? AuthorDestination,
        string? AuthorModel);

    private static TurnPackage ExtractTurnPackage(Conversation s,string taskId)
    {
        var accepted=s.Events.FirstOrDefault(e=>e.Item.Kind=="accepted" && e.Item.Task==taskId)
            ?? throw new DeskError("NO_TURN");
        if (string.Equals(accepted.Item.Executor,"liupei",StringComparison.Ordinal))
            throw new DeskError("DENIED");
        if (!s.Events.Any(e=>e.Item.Task==taskId && Conversation.Ended(e)))
            throw new DeskError("BUSY");

        var tools=new Dictionary<string,(string Code,string Text)>(StringComparer.Ordinal);
        var modifiedOrder=new List<string>();
        var modifiedSteps=new Dictionary<string,List<string>>(StringComparer.Ordinal);
        var commands=new List<(string Command,string Brief,bool Failed)>();
        string? planText=null;
        string? authorDestination=null;
        string? authorModel=null;

        foreach (var entry in s.Events)
        {
            var e=entry.Item;
            if (e.Task!=taskId) continue;
            if (e.Kind=="modelIntent")
            {
                authorDestination=e.Options?.Destination ?? authorDestination;
                authorModel=e.Model ?? authorModel;
            }
            else if (e.Kind=="plan" && !string.IsNullOrWhiteSpace(e.Text))
            {
                planText=e.Text;
            }
            else if (e.Kind=="tool" && !string.IsNullOrEmpty(e.Step) && !string.IsNullOrEmpty(e.Code))
            {
                tools[e.Step]=(e.Code,e.Text);
            }
            else if (e.Kind=="toolResult" && !string.IsNullOrEmpty(e.Step) && tools.TryGetValue(e.Step,out var meta))
            {
                var failed=e.Code=="TOOL_FAILED";
                if (meta.Code is ProjectTools.WriteFile or ProjectTools.Edit && !failed)
                {
                    var prefix=meta.Code==ProjectTools.WriteFile ? "写入 " : "修改 ";
                    var rel=meta.Text.StartsWith(prefix,StringComparison.Ordinal) ? meta.Text[prefix.Length..].Trim() : meta.Text.Trim();
                    if (!modifiedSteps.TryGetValue(rel,out var steps))
                    {
                        steps=[];
                        modifiedSteps[rel]=steps;
                        modifiedOrder.Add(rel);
                    }
                    steps.Add(e.Step);
                }
                else if (meta.Code==ProjectTools.Run &&
                    (e.Text.StartsWith("退出码 ",StringComparison.Ordinal) || e.Text.StartsWith("超过 ",StringComparison.Ordinal)))
                {
                    var cmd=meta.Text.StartsWith("运行 ",StringComparison.Ordinal) ? meta.Text[3..].Trim() : meta.Text.Trim();
                    commands.Add((cmd,e.Text,failed));
                }
            }
        }

        var modified=modifiedOrder.Select(p=>(p,modifiedSteps[p].ToArray())).ToArray();
        if (modified.Length==0 && string.IsNullOrWhiteSpace(planText))
            throw new DeskError("NO_TURN");
        return new TurnPackage(accepted.Item.Text,planText,modified,[..commands],authorDestination,authorModel);
    }

    private (bool Degraded,string? Blocked,string? BlockReason,string[] MissingFiles,string PackageText)
        BuildColdReviewPackage(Conversation s,TurnPackage pkg)
    {
        var sb=new StringBuilder();
        sb.AppendLine("## 原始目标与约束");
        sb.AppendLine(string.IsNullOrWhiteSpace(pkg.Goal) ? "（无文字目标）" : pkg.Goal);
        sb.AppendLine();
        sb.AppendLine("## 本轮命令执行记录");
        if (pkg.Commands.Length==0)
        {
            sb.AppendLine("（本轮未运行命令）");
        }
        else
        {
            foreach (var (cmd,brief,failed) in pkg.Commands)
                sb.Append("- `").Append(cmd).Append("` → ").Append(brief).AppendLine(failed ? " [失败]" : "");
        }
        sb.AppendLine();

        if (pkg.ModifiedFiles.Length==0)
        {
            sb.AppendLine("## 待复核计划草案");
            sb.AppendLine(pkg.PlanText);
            return (false,null,null,[],sb.ToString().TrimEnd());
        }

        var hasAllDiffs=pkg.ModifiedFiles.All(f=>f.StepKeys.All(k=>outputs.ContainsKey((s.Id,k))));
        if (hasAllDiffs)
        {
            sb.AppendLine("## 本轮改动文件差异（内存 diff）");
            foreach (var (path,stepKeys) in pkg.ModifiedFiles)
            {
                sb.AppendLine($"### {path}");
                foreach (var stepKey in stepKeys)
                {
                    sb.AppendLine("```diff");
                    sb.AppendLine(outputs[(s.Id,stepKey)].TrimEnd());
                    sb.AppendLine("```");
                }
            }
            return (false,null,null,[],sb.ToString().TrimEnd());
        }

        // Degraded mode: in-memory diff was evicted or cleared by restart -> fall back to current files on disk.
        if (s.Workspace.Length==0 || !projectRoots.TryGetValue(s.Workspace,out var known) || known.Tutorial || movedRoots.Contains(s.Workspace))
        {
            return (true,"FOLDER","项目目录已移动、不可用或已撤权，无法读取改动文件。请重新选择项目文件夹。",[], "");
        }
        string validRoot;
        try
        {
            validRoot=ProjectFile.RootPath(known.Root);
            if (validRoot!=known.Root || Wire.Digest(new {root=validRoot,Longe.LocalStorage.LocalPathProbe.Inspect(validRoot).Identity})!=s.Workspace)
                return (true,"FOLDER","项目目录已移动或不再可用，请重新选择项目文件夹。",[], "");
        }
        catch (Exception e) when (e is DeskError or IOException or UnauthorizedAccessException)
        {
            return (true,"FOLDER","项目目录已移动或不再可用，请重新选择项目文件夹。",[], "");
        }

        var missing=new List<string>();
        sb.AppendLine("## 改动文件的当前工作区内容（注意：本轮原始 diff 已不在内存，以下为受影响文件的当前文件内容，非该轮原始 diff，可能包含后续轮次或手动修改）");
        foreach (var (rel,_) in pkg.ModifiedFiles)
        {
            try
            {
                var full=ProjectTools.Real(Path.Combine(validRoot,rel));
                if (!(full==validRoot || full.StartsWith(validRoot.EndsWith('/') ? validRoot : validRoot+"/",StringComparison.Ordinal)) ||
                    !File.Exists(full))
                {
                    missing.Add(rel);
                    continue;
                }
                var raw=File.ReadAllBytes(full);
                if (raw.Length>ColdReviewMaxFileBytes) raw=raw[..ColdReviewMaxFileBytes];
                var text=Wire.Utf8.GetString(raw);
                sb.AppendLine($"### {rel}（当前工作区文件）");
                sb.AppendLine("```");
                sb.AppendLine(text.TrimEnd());
                sb.AppendLine("```");
            }
            catch
            {
                missing.Add(rel);
            }
        }
        if (missing.Count>0)
        {
            return (true,"MISSING_FILES","以下受影响文件已不存在或不可读取："+string.Join("、",missing),[..missing],"");
        }
        return (true,null,null,[],sb.ToString().TrimEnd());
    }

    // D-85, R-21. Concrete single models ONLY (strictly excludes GroupModel smart routing).
    // Cross-vendor / different-destination models are sorted first to maximize perspective diversity.
    private ColdReviewCandidate[] ColdReviewModels(Conversation s,TurnPackage pkg)
    {
        var grant=View(s).Grant;
        var currentModel=Resolve(s);
        var authorDest=pkg.AuthorDestination ?? currentModel?.Profile.Destination ?? "";
        var authorModel=pkg.AuthorModel ?? s.Model;
        // The consent sheet must say when the reviewer can read further project files (D-85).
        var projectReadable=projectTools && s.Workspace.Length>0 && projectRoots.TryGetValue(s.Workspace,out var root) &&
            !root.Tutorial && !movedRoots.Contains(s.Workspace);

        var singles=AllModels()
            .Where(m=>m is not GroupModel && (s.Tutorial || m is not PracticeModel))
            .Where(m=>providers==null || providers.IsOffered(m))
            .Where(m=>
            {
                try { m.Check(s.Id,null); return true; }
                catch { return false; }
            })
            .Select(m=>
            {
                var p=m.Profile;
                var diffVendor=!string.IsNullOrEmpty(authorDest)
                    ? !string.Equals(p.Destination,authorDest,StringComparison.OrdinalIgnoreCase)
                    : !string.Equals(p.Id,authorModel,StringComparison.Ordinal);
                var requiresConsent=p.External &&
                    (!grant.External || !string.Equals(p.Destination,currentModel?.Profile.Destination,StringComparison.OrdinalIgnoreCase));
                return new ColdReviewCandidate(p.Id,p.Label,p.Destination,p.External,diffVendor,requiresConsent,
                    projectReadable && p.Dialogue && p.SupportsTools);
            })
            .OrderByDescending(c=>c.DifferentVendor)
            .ThenByDescending(c=>!string.Equals(c.Id,authorModel,StringComparison.Ordinal))
            .ThenBy(c=>c.Label,StringComparer.Ordinal)
            .ToArray();
        return singles;
    }

    private object PreviewColdReview(ColdReviewPreviewInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        if (s.Busy || active.ContainsKey(s.Id) || activeColdReviews.ContainsKey(s.Id)) throw new DeskError("BUSY");
        var pkg=ExtractTurnPackage(s,Wire.RequireId(input.Task));
        var (degraded,blocked,blockReason,missingFiles,_)=BuildColdReviewPackage(s,pkg);
        var candidates=ColdReviewModels(s,pkg);
        return new
        {
            session=s.Id,
            task=input.Task,
            goal=pkg.Goal.Length>240 ? pkg.Goal[..240]+"…" : pkg.Goal,
            files=pkg.ModifiedFiles.Select(f=>f.Path).ToArray(),
            hasPlan=!string.IsNullOrWhiteSpace(pkg.PlanText),
            commands=pkg.Commands.Select(c=>new {c.Command,c.Brief,c.Failed}).ToArray(),
            degraded,
            degradedWarning=degraded ? "本轮改动原文已不在内存，冷复核将改为发送受影响文件的当前工作区内容（可能包含后续轮次或手动修改）" : null,
            blocked,
            blockReason,
            missingFiles,
            models=candidates
        };
    }

    private object StartColdReview(ColdReviewStartInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        if (s.Busy || active.ContainsKey(s.Id) || activeColdReviews.ContainsKey(s.Id)) throw new DeskError("BUSY");
        binding.Space.RequireRequest();
        if (input.Perspective is not ("find_holes" or "verify")) throw new DeskError("BAD_INPUT");

        var pkg=ExtractTurnPackage(s,Wire.RequireId(input.Task));
        var (degraded,blocked,_,_,packageText)=BuildColdReviewPackage(s,pkg);
        if (blocked!=null) throw new DeskError(blocked=="FOLDER" ? "FOLDER" : "CHANGED");
        if (degraded && !input.ConfirmDegraded) throw new DeskError("CHANGED");

        // R-21: never allow GroupModel smart routing in cold review.
        var model=Resolve(input.Model) ?? throw new DeskError("MODEL");
        if (model is GroupModel) throw new DeskError("DENIED");
        if (!s.Tutorial && model is PracticeModel) throw new DeskError("DENIED");
        if (providers!=null && !providers.IsOffered(model)) throw new DeskError("NO_ROUTE");
        model.Check(s.Id,null);

        var grant=View(s).Grant;
        var currentDest=Resolve(s)?.Profile.Destination;
        var requiresConsent=model.Profile.External &&
            (!grant.External || !string.Equals(model.Profile.Destination,currentDest,StringComparison.OrdinalIgnoreCase));
        if (requiresConsent && !input.ConfirmCrossDestination) throw new DeskError("NO_ROUTE");

        ProjectTools? readOnlyTools=null;
        if (projectTools && model.Profile.Dialogue && model.Profile.SupportsTools &&
            s.Workspace.Length>0 && projectRoots.TryGetValue(s.Workspace,out var known) && !known.Tutorial && !movedRoots.Contains(s.Workspace))
        {
            readOnlyTools=new ProjectTools(known.Root,s.Workspace,AccessMode.Plan,
                [binding.Store,log.DirectoryPath,..binding.EffectStore==null ? Array.Empty<string>() : [binding.EffectStore],
                    ..binding.Providers==null ? Array.Empty<string>() : [binding.Providers.Folder]],
                grant.Materials.Select(m=>ProjectTools.Real(m.File.Path)).ToArray(),binding.Space)
            {
                ColdReview=true
            };
            readOnlyTools.Check();
        }

        var reviewId=Wire.Id();
        var run=new ColdReviewRun(reviewId,input.Task,input.Perspective,model.Profile.Id,
            model.Profile.Label,model.Profile.Destination,degraded);
        activeColdReviews[s.Id]=run;

        var worker=Task.Run(()=>RunColdReviewAsync(s,run,model,readOnlyTools,packageText));
        workers.Add(worker);
        _=worker.ContinueWith(t=>{ lock (sync) { workers.Remove(t); } },CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);

        return new {reviewId,task=input.Task,model=model.Profile.Id,label=model.Profile.Label,degraded};
    }

    private object StopColdReview(StopInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (activeColdReviews.TryGetValue(s.Id,out var run))
        {
            run.Cancel.Cancel();
            return new {stopped=true,run.ReviewId};
        }
        return new {stopped=false};
    }

    private void CancelColdReview(string sessionId)
    {
        if (activeColdReviews.TryGetValue(sessionId,out var run))
            run.Cancel.Cancel();
    }

    private void CancelAllColdReviews()
    {
        foreach (var run in activeColdReviews.Values.ToArray())
            run.Cancel.Cancel();
    }

    private async Task RunColdReviewAsync(Conversation s,ColdReviewRun run,IModel model,
        ProjectTools? readOnlyTools,string packageText)
    {
        var token=run.Cancel.Token;
        var perspectiveText=run.Perspective=="verify"
            ? "以「做验收」视角对照目标、命令事实与改动差异逐条核对：第一句说明是否可算做完，明确指出未覆盖或未验证的项。"
            : "以「挑漏洞」视角审视目标、命令事实与改动差异：挑出真正会出事的缺陷（最多五处），每处写明出事经过与具体修改建议，不评文风不找错别字。";
        var systemPrompt="你正在执行一次【零历史独立冷复核】。\n"
            +"约束：仅依据下方客观目标、命令执行记录与改动差异/当前文件独立判断，不要猜测未提供的历史上下文。\n"
            +"权限：当前为只读冷复核身份，严禁修改文件或运行命令；如需查证上下文，只允许在项目内使用只读查找与读取工具。\n"
            +perspectiveText;

        var messages=new List<Line>{new("user",packageText)};
        var allowedTools=readOnlyTools==null ? Array.Empty<string>() : readOnlyTools.Offered;
        Usage? totalUsage=null;

        try
        {
            for (var step=1;step<=ColdReviewMaxSteps;step++)
            {
                token.ThrowIfCancellationRequested();
                lock (sync)
                {
                    if (closed || !activeColdReviews.TryGetValue(s.Id,out var live) || live!=run)
                        throw new OperationCanceledException();
                    model.Check(s.Id,run.ReviewId);
                }

                var stepKey=$"cold/{run.ReviewId}/{step}";
                var turn=new Turn(s.Id,run.ReviewId,stepKey,Stage.Answer,packageText,
                    [new("system",systemPrompt),..messages],
                    [],null,allowedTools);

                lock (sync)
                {
                    if (closed || !activeColdReviews.TryGetValue(s.Id,out var live) || live!=run)
                        throw new OperationCanceledException();
                    var p=model.Profile;
                    var info=new RequestInfo(Stage.Answer,p.Label,p.Destination,p.External,
                        systemPrompt,allowedTools,p.Capacity,p.Reserve,p.MaxInput,
                        model.Measure(turn),turn.Messages.Length);
                    log.Append(s,new Note("coldReviewIntent",
                        $"{(run.Perspective=="verify" ? "做验收" : "挑漏洞")}{(run.Degraded ? " · 当前文件内容" : "")}",
                        run.Task,Code:run.ReviewId,Step:stepKey,Model:p.Id,Options:info,Generation:binding.Generation));
                }

                // Fail with the provider's own capacity code before sending an over-long package.
                model.Preflight(turn);
                var reply=await model.BeginAsync(turn,_=>{},token).ConfigureAwait(false);
                if (reply.Usage is { } u)
                {
                    totalUsage=totalUsage==null ? u : new Usage(
                        totalUsage.Input+u.Input,totalUsage.Output+u.Output,
                        totalUsage.Reasoning+u.Reasoning,null,totalUsage.CacheRead+u.CacheRead);
                }

                if (reply.Calls.Length==0)
                {
                    lock (sync)
                    {
                        if (!closed && activeColdReviews.TryGetValue(s.Id,out var live) && live==run)
                        {
                            log.Append(s,new Note("coldReviewResult",reply.Text,run.Task,
                                Code:run.ReviewId,Step:$"cold/{run.ReviewId}/done",Model:run.ModelId,
                                Usage:totalUsage,Generation:binding.Generation));
                        }
                    }
                    return;
                }

                // Protocol-level hard gate (R-22 ColdReview): ONLY project-local find_files / search_text / read_file allowed!
                foreach (var call in reply.Calls)
                {
                    if (readOnlyTools==null || ProjectTools.Evaluate(AccessMode.Plan,call.Name,coldReview:true)!=ToolPolicy.AllowInProject)
                        throw new DeskError("DENIED");
                    ProjectTools.Verify(call);
                }
                readOnlyTools!.Check();
                var outcomes=await Task.WhenAll(reply.Calls.Select(c=>Task.Run(()=>readOnlyTools.Read(c,token),token))).ConfigureAwait(false);
                messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
                for (int i=0;i<reply.Calls.Length;i++)
                    messages.Add(new("tool",outcomes[i].Text,Correlation:reply.Calls[i].Id));
            }
            throw new DeskError("STEP_LIMIT");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var code=ex switch
            {
                OperationCanceledException=>"CANCELLED",
                DeskError de=>de.Code,
                ModelError me=>me.Code,
                _=>"FAILED"
            };
            lock (sync)
            {
                if (!closed)
                {
                    try
                    {
                        log.Append(s,new Note("coldReviewFailed",code,run.Task,
                            Code:run.ReviewId,Step:$"cold/{run.ReviewId}/failed",Model:run.ModelId,
                            Usage:totalUsage,Generation:binding.Generation));
                    }
                    catch { }
                }
            }
        }
        finally
        {
            lock (sync)
            {
                if (activeColdReviews.TryGetValue(s.Id,out var live) && live==run)
                    activeColdReviews.Remove(s.Id);
                run.Cancel.Dispose();
            }
        }
    }

    private ColdReviewView[] ProjectColdReviews(Conversation s)
    {
        var byId=new Dictionary<string,ColdReviewView>(StringComparer.Ordinal);
        var order=new List<string>();
        foreach (var entry in s.Events)
        {
            var e=entry.Item;
            if (e.Kind is not ("coldReviewIntent" or "coldReviewResult" or "coldReviewFailed") ||
                string.IsNullOrEmpty(e.Code) || string.IsNullOrEmpty(e.Task))
                continue;
            var id=e.Code;
            if (e.Kind=="coldReviewIntent" && !byId.ContainsKey(id))
            {
                var degraded=e.Text.Contains("当前文件内容",StringComparison.Ordinal);
                var perspective=e.Text.StartsWith("做验收",StringComparison.Ordinal) ? "verify" : "find_holes";
                order.Add(id);
                byId[id]=new ColdReviewView(id,e.Task,perspective,e.Model ?? "",
                    e.Options?.Label ?? e.Model ?? "",e.Options?.Destination ?? "",
                    degraded,"running","",null,null,entry.Seq);
            }
            else if (e.Kind=="coldReviewResult" && byId.TryGetValue(id,out var cur))
            {
                byId[id]=cur with {Status="completed",Text=e.Text,Usage=e.Usage,Seq=entry.Seq};
            }
            else if (e.Kind=="coldReviewFailed" && byId.TryGetValue(id,out var curFail))
            {
                byId[id]=curFail with {Status=e.Text=="CANCELLED" ? "stopped" : "failed",Code=e.Text,Usage=e.Usage,Seq=entry.Seq};
            }
            else if (e.Kind=="coldReviewFailed" && !byId.ContainsKey(id))
            {
                // A run that failed before its first request still leaves a visible card.
                order.Add(id);
                byId[id]=new ColdReviewView(id,e.Task,"find_holes",e.Model ?? "",e.Model ?? "","",false,
                    e.Text=="CANCELLED" ? "stopped" : "failed","",e.Text,e.Usage,entry.Seq);
            }
        }
        // Mark any historical "running" cold review whose in-memory run is gone as interrupted.
        var liveId=activeColdReviews.GetValueOrDefault(s.Id)?.ReviewId;
        return order.Select(id=>
        {
            var v=byId[id];
            return v.Status=="running" && id!=liveId ? v with {Status="interrupted",Code="INTERRUPTED"} : v;
        }).ToArray();
    }
}
