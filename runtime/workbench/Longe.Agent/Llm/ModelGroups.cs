using System.Text.Json;
using System.Text.Json.Nodes;

namespace Longe.Agent;

// D-35, T-41. Automatic routing: several configured models behind one choice. The strategies, the
// primary/secondary/fallback tiers and the scoring weights follow Cindy's model groups
// (makecindy/cindy 8dee20a, Apache-2.0, apps/desktop/src/main/model-groups/pick.ts). Quota, price,
// account and device inputs are left out: this workbench has none of that data.

/// <summary>One source of a group. <c>Effort</c> null follows the group.</summary>
internal sealed record GroupSource(string Provider,string Model,bool Off=false,int Weight=1,string Tier="primary",string? Effort=null)
{
    internal string Id=>Provider+"/"+Model;
}

/// <summary>During these local hours the group hands over to another group. Same start and end is refused.</summary>
internal sealed record GroupHours(int From,int To,int[] Days,string Group)
{
    // A window crossing midnight belongs to the day it starts on.
    internal bool Covers(DateTime local)
    {
        var minute=local.Hour*60+local.Minute;
        var day=(int)local.DayOfWeek;
        if (From<To) return minute>=From && minute<To && On(day);
        return minute>=From && On(day) || minute<To && On((day+6)%7);
    }
    private bool On(int day)=>Days.Length==0 || Days.Contains(day);
}

internal sealed record ModelGroup(string Id,string Name,string? Note,string Strategy,IReadOnlyList<GroupSource> Sources,
    IReadOnlyList<GroupHours> Hours,string? Effort=null,bool AutoSwitch=true)
{
    internal const string Prefix="group:";
    internal const int MaxGroups=32, MaxSources=32, MaxHours=8;
    internal static readonly string[] Strategies=["auto","order","rotate","drain","weighted"];
    internal static readonly string[] Tiers=["primary","secondary","fallback"];
    internal static readonly string[] Efforts=["off","minimal","low","medium","high","xhigh","max"];
    internal string ModelId=>Prefix+Id;

    internal static bool ValidId(string? id)=>id is {Length:>0 and <=32} && id.All(char.IsAsciiLetterOrDigit);

    internal static ModelGroup Parse(JsonNode? node)
    {
        static ProviderSettingsException Bad(string what)=>new("智能路由设置有误："+what);
        if (node is not JsonObject o) throw Bad("格式");
        foreach (var (key,_) in o)
            if (key is not ("id" or "name" or "note" or "strategy" or "sources" or "hours" or "effort" or "autoSwitch")) throw Bad(key);
        try
        {
            var id=o["id"]?.GetValue<string>();
            if (!ValidId(id)) throw Bad("标识");
            var name=o["name"]?.GetValue<string>().Trim();
            if (name is not {Length:>0 and <=60} || name.Any(char.IsControl)) throw Bad("名称须为 1 至 60 个字");
            var note=o["note"]?.GetValue<string>().Trim();
            if (note is {Length:>400} || note!=null && note.Any(char.IsControl)) throw Bad("备注格式有误");
            var strategy=o["strategy"]?.GetValue<string>() ?? "auto";
            if (!Strategies.Contains(strategy)) throw Bad("选法");
            var effort=EffortOf(o["effort"]);
            JsonArray ArrayOf(JsonNode? n,string label)=>n==null ? [] : n as JsonArray ?? throw Bad(label);
            var sources=ArrayOf(o["sources"],"来源").Select(n=>
            {
                if (n is not JsonObject s) throw Bad("来源");
                foreach (var (key,_) in s)
                    if (key is not ("provider" or "model" or "off" or "weight" or "tier" or "effort")) throw Bad(key);
                var source=new GroupSource(s["provider"]?.GetValue<string>() ?? "",s["model"]?.GetValue<string>() ?? "",
                    s["off"]?.GetValue<bool>() ?? false,s["weight"]?.GetValue<int>() ?? 1,
                    s["tier"]?.GetValue<string>() ?? "primary",EffortOf(s["effort"]));
                if (!ProviderSettings.ValidRoute(source.Provider) || source.Model.Length is 0 or >256) throw Bad("来源");
                if (source.Weight is <1 or >1000) throw Bad("权重须为 1 至 1000");
                if (!Tiers.Contains(source.Tier)) throw Bad("优先级");
                return source;
            }).ToArray();
            if (sources.Length>MaxSources) throw Bad("一条路由最多 "+MaxSources+" 个来源");
            if (sources.Select(s=>s.Id).Distinct().Count()!=sources.Length) throw Bad("同一个来源只能添加一次");
            var hours=ArrayOf(o["hours"],"时段").Select(n=>
            {
                if (n is not JsonObject h) throw Bad("时段");
                foreach (var (key,_) in h)
                    if (key is not ("from" or "to" or "days" or "group")) throw Bad(key);
                var days=ArrayOf(h["days"],"时段").Select(d=>d!.GetValue<int>()).Distinct().Order().ToArray();
                var rule=new GroupHours(h["from"]!.GetValue<int>(),h["to"]!.GetValue<int>(),days,h["group"]?.GetValue<string>() ?? "");
                if (rule.From is <0 or >=1440 || rule.To is <0 or >=1440 || rule.From==rule.To ||
                    days.Any(d=>d is <0 or >6) || !ValidId(rule.Group) || rule.Group==id) throw Bad("时段");
                return rule;
            }).ToArray();
            if (hours.Length>MaxHours) throw Bad("最多 "+MaxHours+" 条例外");
            return new(id!,name,string.IsNullOrEmpty(note) ? null : note,strategy,sources,hours,effort,
                o["autoSwitch"]?.GetValue<bool>() ?? true);
        }
        catch (Exception e) when (e is InvalidOperationException and not ProviderSettingsException or FormatException or NullReferenceException or OverflowException)
        { throw Bad("格式"); }

        string? EffortOf(JsonNode? n)
        {
            var value=n?.GetValue<string>();
            return value==null || Efforts.Contains(value) ? value : throw Bad("推理强度");
        }
    }

    internal JsonObject ToJson()=>new()
    {
        ["id"]=Id,["name"]=Name,["note"]=Note,["strategy"]=Strategy,["effort"]=Effort,["autoSwitch"]=AutoSwitch,
        ["sources"]=new JsonArray(Sources.Select(s=>(JsonNode)new JsonObject
        {
            ["provider"]=s.Provider,["model"]=s.Model,["off"]=s.Off,["weight"]=s.Weight,["tier"]=s.Tier,["effort"]=s.Effort
        }).ToArray()),
        ["hours"]=new JsonArray(Hours.Select(h=>(JsonNode)new JsonObject
        {
            ["from"]=h.From,["to"]=h.To,["days"]=new JsonArray(h.Days.Select(d=>(JsonNode)d).ToArray()),["group"]=h.Group
        }).ToArray())
    };

    /// <summary>The wanted level when offered, else the nearest one; the lower of two equally near.</summary>
    internal static string? Nearest(string? wanted,IReadOnlyList<string> offered)
    {
        if (wanted==null || offered.Count==0) return null;
        if (offered.Contains(wanted)) return wanted;
        if (wanted is "off" or "none") return null;
        var at=Array.IndexOf(Efforts,wanted);
        return at<0 ? null : offered.Select(e=>(Effort:e,At:Array.IndexOf(Efforts,e))).Where(x=>x.At>=0)
            .OrderBy(x=>Math.Abs(x.At-at)).ThenBy(x=>x.At).Select(x=>x.Effort).FirstOrDefault();
    }
}

/// <summary>What is known about one source when a choice is made. <c>Block</c> null means it can be used.</summary>
internal sealed record SourceFacts(string? Block=null,DateTimeOffset? Until=null,int Running=0,int Failures=0,
    bool Fits=true,bool EffortFit=true);
internal sealed record SourceTrace(int Index,string State,string Why,DateTimeOffset? Until=null);
internal sealed record GroupPick(int? Index,IReadOnlyList<SourceTrace> Trace);
/// <summary>Per-group memory of this process: the last source and how often each was chosen.</summary>
internal sealed class GroupMemory
{
    internal string? Last;
    internal readonly Dictionary<string,int> Counts=new(StringComparer.Ordinal);
}

internal static class GroupPicker
{
    private const double Base=.78, RunningPenalty=.30, FailurePenalty=.20, SoftRotate=.06, KeepGap=.25, EffortBonus=.07;

    /// <param name="current">The source this conversation used last; keeps the provider's prompt cache warm.</param>
    internal static GroupPick Pick(ModelGroup group,IReadOnlyList<SourceFacts> facts,GroupMemory memory,string? current)
    {
        var sources=group.Sources;
        var usable=Enumerable.Range(0,sources.Count).Where(i=>!sources[i].Off && facts[i].Block==null).ToList();
        // A source too small for this conversation is used only when nothing else is left.
        var tight=new HashSet<int>();
        if (usable.Any(i=>facts[i].Fits))
        {
            tight=usable.Where(i=>!facts[i].Fits).ToHashSet();
            usable.RemoveAll(tight.Contains);
        }
        int? chosen=null;
        var why="order";
        var tier="primary";
        if (usable.Count>0)
        {
            int Find(string? id)=>id==null ? -1 : usable.FindIndex(i=>sources[i].Id==id) is var at && at>=0 ? usable[at] : -1;
            var kept=Find(current);
            switch (group.Strategy)
            {
                case "order": chosen=usable[0]; break;
                case "rotate":
                {
                    why="rotate";
                    if (kept>=0) { chosen=kept; break; }
                    var last=Enumerable.Range(0,sources.Count).FirstOrDefault(i=>sources[i].Id==memory.Last,-1);
                    chosen=usable.Where(i=>i>last).Cast<int?>().FirstOrDefault() ?? usable[0];
                    break;
                }
                case "drain":
                {
                    var last=Find(memory.Last);
                    chosen=last>=0 ? last : usable[0];
                    why=last>=0 || memory.Last==null ? "drain" : "drainNext";
                    break;
                }
                case "weighted":
                    why="weighted";
                    chosen=kept>=0 ? kept : usable.MinBy(i=>(memory.Counts.GetValueOrDefault(sources[i].Id)+1.0)/sources[i].Weight);
                    break;
                default:
                {
                    tier=ModelGroup.Tiers.First(t=>usable.Any(i=>sources[i].Tier==t));
                    var pool=usable.Where(i=>sources[i].Tier==tier).ToArray();
                    double Score(int i)=>Base-RunningPenalty*facts[i].Running-Math.Min(2,facts[i].Failures)*FailurePenalty+
                        (facts[i].EffortFit ? EffortBonus : 0);
                    var peak=pool.MaxBy(Score);
                    var best=peak;
                    why=pool.Any(i=>i!=best && facts[i].Running>0) && facts[best].Running==0 ? "lessBusy" : "balance";
                    // Near-equal sources take turns between conversations instead of always the first.
                    if (sources[best].Id==memory.Last)
                    {
                        var next=pool.Where(i=>i!=best && Score(peak)-Score(i)<SoftRotate).ToArray();
                        if (next.Length>0) best=next.Cast<int?>().FirstOrDefault(i=>i>best) ?? next[0];
                    }
                    if (kept>=0 && pool.Contains(kept) && Score(peak)-Score(kept)<=KeepGap) { best=kept; why="kept"; }
                    chosen=best;
                    if (tier=="secondary") why="secondaryFallback";
                    else if (tier=="fallback") why="tierFallback";
                    break;
                }
            }
            if (usable.Count==1 && tier=="primary") why="only";
        }
        var trace=sources.Select((s,i)=>
            s.Off ? new SourceTrace(i,"skipped","off") :
            facts[i].Block is { } block ? new SourceTrace(i,"skipped",block,facts[i].Until) :
            i==chosen ? new SourceTrace(i,"picked",why) :
            tight.Contains(i) ? new SourceTrace(i,"skipped","capacity") :
            new SourceTrace(i,"standby",group.Strategy!="auto" || s.Tier==tier ? "standby" :
                s.Tier=="secondary" ? "secondaryReserve" : "tierReserve")).ToArray();
        return new(chosen,trace);
    }
}

/// <summary>A group as the conversation's chosen model. It is never sent to: a task binds a source first.</summary>
internal sealed class GroupModel(ProviderHub hub,ModelGroup group,IReadOnlyList<RouteModel> sources,
    IReadOnlyList<RouteModel>? active=null,bool forNew=false) : IModel
{
    internal ModelGroup Group=>group;
    internal bool ForNew=>forNew;
    internal IReadOnlyList<RouteModel> Sources=>sources;
    internal IReadOnlyList<RouteModel> Active=>active ?? sources;
    internal IReadOnlyList<string> Efforts=>ModelGroup.Efforts.Where(e=>sources.Any(s=>s.SupportsEffort(e))).ToArray();
    internal string Destination=>string.Join("、",sources.Select(s=>s.Profile.Destination).Distinct());
    private static int MaxImageDimensionOf(IReadOnlyList<RouteModel> active,IReadOnlyList<RouteModel> all,
        ProviderHub hub,bool forNew)
    {
        var ready=active.Where(s=>s.Profile.Images && hub.BlockOf(s)==null && (!forNew || !hub.IsDisabled(s))).ToArray();
        if (ready.Length>0) return ready.Max(s=>s.Profile.MaxImageDimension);
        var activeVision=active.Where(s=>s.Profile.Images).ToArray();
        if (activeVision.Length>0) return activeVision.Max(s=>s.Profile.MaxImageDimension);
        var allVision=all.Where(s=>s.Profile.Images).ToArray();
        return allVision.Length>0 ? allVision.Max(s=>s.Profile.MaxImageDimension) : Attachments.DefaultMaxImageDimension;
    }

    public ModelProfile Profile=>new(group.ModelId,group.Name,Destination,true,
        sources.Count==0 ? 0 : sources.Max(s=>s.Profile.Capacity),
        sources.Count==0 ? 0 : sources.Max(s=>s.Profile.Reserve),true,
        sources.Count==0 ? 0 : sources.Max(s=>s.Profile.MaxInput),
        // A route offers the two dialogue tools and images when every source it can reach does.
        sources.Count>0 && sources.All(s=>s.Profile.Dialogue),
        sources.Count>0 && sources.All(s=>s.Profile.Images),
        MaxImageDimension:MaxImageDimensionOf(Active,sources,hub,forNew),
        DynamicOutputCeiling:sources.Count>0 && sources.All(s=>s.Profile.DynamicOutputCeiling));
    public void Check(string session,string? task)
    {
        if (ForNew && !hub.IsOffered(this) || !Active.Any(s=>hub.BlockOf(s)==null)) throw new DeskError("NO_SOURCE");
    }
    public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)=>throw new DeskError("MODEL");
}

/// <summary>
/// One task on one group. The sources are those confirmed when the task was accepted. Only a request the
/// provider refused before generating anything moves on to the next source, and each source is tried once.
/// </summary>
internal sealed class GroupTask : IModel
{
    private enum GroupTaskPhase { Uncommitted, Committed }

    private readonly ProviderHub hub;
    private readonly ModelGroup group;
    private readonly string selection;
    private readonly string? effort;
    private readonly int requiredImageDimension;
    private readonly IReadOnlyList<RouteModel> sources;
    private readonly object gate=new();
    private readonly HashSet<string> tried=new(StringComparer.Ordinal);
    private readonly List<string> notices=[];
    private GroupTaskPhase phase=GroupTaskPhase.Uncommitted;
    private RouteModel current;
    private Action? onCommit;
    // D-108 (#273, #274, #275): UNREACHABLE (0 bytes sent), QUOTA (refused before output), and STREAM_IDLE (only when settled/!emitted)
    // may fail over in-group. LOOP_REPEATED_CALL, LOOP_REASONING, and LOOP_TOOL_INPUT never trigger source switches.
    private static readonly string[] SettledMovable=["RATE_LIMIT","SERVER","TIMEOUT","STREAM_IDLE","TRANSPORT","UNREACHABLE","QUOTA"];
    private static readonly string[] RefusalMovable=["AUTH","FORBIDDEN","MODEL"];

    internal GroupTask(ProviderHub hub,string selection,ModelGroup group,IReadOnlyList<RouteModel> sources,
        RouteModel first,string? effort=null,Action? onCommit=null,int requiredImageDimension=0)
    {
        (this.hub,this.selection,this.group,this.sources,current,this.effort,this.onCommit,this.requiredImageDimension)=
            (hub,selection,group,sources,first,effort,onCommit,requiredImageDimension);
        tried.Add(first.Id);
    }

    internal void Commit()
    {
        Action? action;
        lock (gate)
        {
            if (phase!=GroupTaskPhase.Uncommitted) return;
            action=onCommit;
            onCommit=null;
            phase=GroupTaskPhase.Committed;
        }
        action?.Invoke();
    }

    internal RouteModel Current { get { lock (gate) return current; } }
    public string Selection=>selection;
    public ModelProfile Profile=>Current.Profile with {Label=Current.Profile.Label+" · 经「"+group.Name+"」"};
    public bool AllowRetry=>Current.AllowRetry;
    public int MaxRetries=>Current.MaxRetries;
    public void Preflight(Turn turn)=>Current.Preflight(turn);
    public int Measure(Turn turn)=>Current.Measure(turn);

    public void Check(string session,string? task)
    {
        try { Current.Check(session,task); }
        catch (DeskError e) when (e.Code is not ("DENIED" or "REVOKED"))
        {
            if (!Move(e.Code,null)) throw;
            Current.Check(session,task);
        }
    }

    internal bool Advance(ModelError error,Turn turn)=>
        (RefusalMovable.Contains(error.Code) || error.Settled && SettledMovable.Contains(error.Code)) &&
        Move(error.Code,turn);

    private bool Move(string code,Turn? turn)
    {
        if (!group.AutoSwitch) return false;
        lock (gate)
        {
            var left=sources.Where(s=>!tried.Contains(s.Id) && hub.BlockOf(s)==null &&
                (turn==null ? ImageFits(s,requiredImageDimension) : Fits(s,turn))).ToArray();
            // D-66: a disabled source gets no new routing, not even as a fallback. Finding none is not final:
            // a source may only be resting, or too small for this one request, and `tried` already ends the loop.
            if (hub.Choose(group,left,null,0,effort,requiredImageDimension) is not { } next) return false;
            var before=current;
            tried.Add(next.Id);
            current=next;
            onCommit=null;
            phase=GroupTaskPhase.Committed;
            notices.Add($"{before.Profile.Label} 暂时用不了，改用 {next.Profile.Label}。");
            return true;
        }
    }

    private static bool ImageFits(RouteModel model,int requiredImageDimension)=>
        requiredImageDimension<=0 || (model.Profile.Images &&
            (model.Profile.MaxImageDimension<=0 || requiredImageDimension<=model.Profile.MaxImageDimension));

    private static bool Fits(RouteModel model,Turn turn)
    {
        if (turn.Messages.Any(m=>m.Files is {Length:>0}))
        {
            if (!model.Profile.Images) return false;
            // D-114 (#304): Every attached image in the turn must fit the candidate source's single-side limit.
            var limit=model.Profile.MaxImageDimension;
            if (limit>0 && turn.Messages.SelectMany(m=>m.Files ?? [])
                .Any(f=>f.Data is {Length:>0} data && Attachments.MaxDimension(data)>limit))
                return false;
        }
        // R-10. Measure against scrubbed history so another provider's private reasoning format never leaks across protocols.
        var clean=turn.Messages.Any(m=>m.PrivateReasoning!=null) ?
            turn with {Messages=turn.Messages.Select(m=>m with {PrivateReasoning=null}).ToArray()} : turn;
        var estimated=model.Measure(clean);
        return Longe.Agent.Core.ContextBudgetCore.EvaluateProfile(model.Profile.Capacity,model.Profile.Reserve,
            model.Profile.MaxInput,model.Profile.DynamicOutputCeiling,estimated).Fits;
    }

    /// <summary>The unrecorded hand-over, once. The caller drops the former model's private state (R-10).</summary>
    internal string? TakeNotice()
    {
        lock (gate)
        {
            if (notices.Count==0) return null;
            var text=string.Join(" ",notices);
            notices.Clear();
            return text;
        }
    }

    public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)=>
        Current.BeginAsync(turn,onText,token);
}
