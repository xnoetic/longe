using System.Text.Json;
using System.Text.RegularExpressions;

namespace Longe.Agent;

// T-35. The dependency table as written in a selected material. Field names are a machine contract.
internal sealed record GraphNode(string Id,string Name);
internal sealed record GraphLink(string From,string To,string Effect,string State,string? Evidence=null);
internal sealed record GraphRemedy(string Factor,string Via,string Action);
internal sealed record DependencyTable(GraphNode Goal,GraphNode[] Factors,GraphLink[] Links,int Budget,
    GraphRemedy[]? Remedies=null,string[]? Protect=null);

// R-18. What the acceptance records: which kernel and which version was chosen for this one request.
internal sealed record MethodStamp(string Kernel,string Version);
// R-20. One step of the kernel: the rule it applies, whether it changed the next action and the
// classical words that may be shown beside it. Terms are shown only when Changed is true.
internal sealed record MethodStep(string Rule,string[] Terms,bool Changed,string Text,string[] Refs);
// T-37. A keep-path candidate: cut the direct hindrance, keep the help through the intermediary.
internal sealed record KeepPath(string Factor,string Via,string Action,string Cut,string[] Keep,string[] Withdraw);
// R-19, R-20, R-29..R-32. The journalled result. Names and link numbers only, never the evidence text.
internal sealed record MethodFact(string Kernel,string Version,string Route,string Material,MethodStep[] Steps,
    KeepPath[] Candidates,string[] Checks,string[] Handed,string Note,string? Code=null,string? Goal=null,
    HarnessFact? Harness=null);

// R-19. 依赖两面 (liuyao_graph) version 1. Deterministic and model free: the same table always gives
// the same result. It reads one material text, never a file path, and grants nothing.
internal static class DependencyKernel
{
    internal const string Id="liuyao_graph", Version="1", Label="依赖两面";
    internal const string InlineGraphId="00000000000000000000000000000001";
    internal const string Translation="依赖分析的转译，未起卦、未装爻，不计作六爻。";
    internal static readonly MethodStamp Stamp=new(Id,Version);

    private static readonly Regex Block=new(@"(?ms)^```liupei-graph[ \t]*\r?\n(.*?)^```[ \t]*\r?$",
        RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
    internal static bool HasBlock(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try { return Block.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }
    private static readonly Regex Key=new(@"^[A-Za-z0-9_-]{1,32}$",RegexOptions.CultureInvariant);
    private static readonly string[] Effects=["helps","hinders","unknown"], States=["effective","ineffective","unknown"];

    private enum Status { Proven, Out, Unknown }
    private sealed record Relation(int Index,string Effect,string State,bool Conflict)
    {
        internal string Ref=>"L"+Index;
        internal bool Is(string effect)=>!Conflict && State=="effective" && Effect==effect;
        internal Status Against(string effect)=>Is(effect) ? Status.Proven :
            !Conflict && (State=="ineffective" || (State=="effective" && Effect!="unknown")) ? Status.Out : Status.Unknown;
    }

    internal static MethodFact Run(string material,string text)
    {
        // Step 1. Entry.
        string rawBlock;
        try
        {
            var blocks=Block.Matches(text);
            if (blocks.Count==0) return Stop(material,"MISSING_SIGNAL","所选材料里没有依赖表。");
            if (blocks.Count>1) return Stop(material,"FORMAT","材料里有多份依赖表，请只留一份。");
            rawBlock=blocks[0].Groups[1].Value;
        }
        catch (RegexMatchTimeoutException)
        {
            return Stop(material,"FORMAT","依赖表格式不对，请对照字段说明修改。");
        }
        DependencyTable table;
        try { table=Parse(rawBlock); }
        catch (DeskError) { return Stop(material,"FORMAT","依赖表格式不对，请对照字段说明修改。"); }
        if (table.Budget==0) return Stop(material,"BUDGET","查证预算为 0，没有可用的查证次数。");

        var goal=table.Goal;
        var names=table.Factors.Append(goal).ToDictionary(n=>n.Id,n=>n.Name,StringComparer.Ordinal);
        // Contradictory relations for the same ordered pair are kept as unknown, never netted out.
        var relations=new Dictionary<(string,string),Relation>();
        for (int i=0;i<table.Links.Length;i++)
        {
            var l=table.Links[i];
            if (relations.TryGetValue((l.From,l.To),out var prior))
            {
                if (prior.Effect!=l.Effect || prior.State!=l.State) relations[(l.From,l.To)]=prior with { Conflict=true };
            }
            else relations[(l.From,l.To)]=new(i+1,l.Effect,l.State,false);
        }
        Relation? Rel(string from,string to)=>relations.GetValueOrDefault((from,to));
        // Shown to the user: the names and the row of the table, never an internal number.
        string Arrow(string from,string to)=>"「"+names[from]+"」→「"+names[to]+"」（表中第 "+Rel(from,to)!.Index+" 条）";

        // Step 2. Take the goal and sort the direct relations.
        var into=relations.Where(r=>r.Key.Item2==goal.Id).OrderBy(r=>r.Value.Index).ToArray();
        if (into.Length==0) return Stop(material,"MISSING_SIGNAL","依赖表里没有指向目标的关系。",goal.Name);
        var helpers=into.Where(r=>r.Value.Is("helps")).Select(r=>r.Key.Item1).ToArray();
        var hinders=into.Where(r=>r.Value.Is("hinders")).Select(r=>r.Key.Item1).ToArray();
        var idle=into.Where(r=>!r.Value.Conflict && r.Value.State=="ineffective").Select(r=>r.Key.Item1).ToArray();
        var unknown=into.Where(r=>r.Value.Against("helps")==Status.Unknown && r.Value.Against("hinders")==Status.Unknown)
            .Select(r=>r.Key.Item1).ToArray();

        // Step 3. Both faces: K hinders U directly, and K helps G which helps U. Two hops at most.
        var duals=new List<(string K,string G)>();
        var stopped=new List<string>();
        foreach (var k in table.Factors.Select(f=>f.Id))
        {
            var direct=Rel(k,goal.Id);
            if (direct==null) continue;
            foreach (var g in table.Factors.Select(f=>f.Id).Where(g=>g!=k))
            {
                var (toG,gToU)=(Rel(k,g),Rel(g,goal.Id));
                if (toG==null || gToU==null) continue;
                Status[] path=[direct.Against("hinders"),toG.Against("helps"),gToU.Against("helps")];
                if (path.All(s=>s==Status.Proven)) duals.Add((k,g));
                else if (!path.Contains(Status.Out))
                {
                    var first=new[]{(k,goal.Id),(k,g),(g,goal.Id)}.First(p=>Rel(p.Item1,p.Item2)!.Against(
                        p.Item2==goal.Id && p.Item1==k ? "hinders" : "helps")==Status.Unknown);
                    stopped.Add(Arrow(first.Item1,first.Item2));
                }
            }
        }
        stopped=stopped.Distinct().ToList();

        // Step 4. Second-order common cause: K weakens a helper and strengthens a hindrance.
        var twins=new List<(string K,string H,string J)>();
        foreach (var k in table.Factors.Select(f=>f.Id))
        {
            var h=helpers.FirstOrDefault(h=>h!=k && Rel(k,h)?.Is("hinders")==true);
            var j=hinders.FirstOrDefault(j=>j!=k && Rel(k,j)?.Is("helps")==true);
            if (h!=null && j!=null) twins.Add((k,h,j));
        }

        // Step 5. Keep the path only with a remedy the table itself allows.
        var candidates=new List<KeepPath>();
        var kept=new HashSet<(string K,string G)>();
        var noRemedy=new List<string>();
        foreach (var (k,g) in duals)
        {
            var remedy=table.Remedies?.FirstOrDefault(r=>r.Factor==k && r.Via==g);
            if (remedy==null) { noRemedy.Add(names[k]); continue; }
            kept.Add((k,g));
            candidates.Add(new(names[k],names[g],remedy.Action,Rel(k,goal.Id)!.Ref,[Rel(k,g)!.Ref,Rel(g,goal.Id)!.Ref],
                ["改后「"+names[g]+"」不再帮「"+goal.Name+"」，撤回此案。",
                 "改后「"+goal.Name+"」仍受「"+names[k]+"」直接妨碍，撤回此案。"]));
        }

        // Step 6. Recheck after the change: back edges first (in table order), then protected items, up to the budget.
        var backEdges=new Dictionary<(string From,string To),int>();
        foreach (var (k,g) in duals.Where(kept.Contains))
            foreach (var (from,to) in new[]{(goal.Id,k),(g,k),(goal.Id,g)})
                if (Rel(from,to) is { } edge) backEdges.TryAdd((from,to),edge.Index);
        var back=backEdges.OrderBy(e=>e.Value)
            .Select(e=>"复查 "+Arrow(e.Key.From,e.Key.To)+" 会不会撤销这次改动的前提。").ToList();
        var protect=candidates.Count==0 ? [] : (table.Protect ?? []).Select(p=>"复测保护项「"+p+"」。").ToList();
        var all=back.Concat(protect).ToArray();
        var checks=all.Take(table.Budget).ToArray();
        var handed=all.Skip(table.Budget).ToArray();

        // Step 7. Conclusion and the steps shown to the user.
        var entered=candidates.Count>0 || twins.Count>0;
        string Names(IEnumerable<string> ids)=>string.Join("、",ids.Select(id=>"「"+names[id]+"」"));
        var steps=new List<MethodStep>
        {
            new("R-19.2",["取用","用神"],entered,"目标是「"+goal.Name+"」。"+
                (helpers.Length>0 ? "帮它成："+Names(helpers)+"。" : "没有已证生效的帮助。")+
                (hinders.Length>0 ? "压着它："+Names(hinders)+"。" : "没有已证生效的压制。"),
                into.Select(r=>r.Value.Ref).ToArray())
        };
        if (idle.Length>0 || unknown.Length>0 || stopped.Count>0)
            steps.Add(new("R-19.2",["论势"],stopped.Count>0,
                (idle.Length>0 ? "未生效："+Names(idle)+"。" : "")+
                (unknown.Length>0 ? "未知或矛盾："+Names(unknown)+"，不计入。" : "")+
                (stopped.Count>0 ? "关系未知，停在这一支："+string.Join("、",stopped)+"。" : ""),[]));
        foreach (var (k,g) in duals)
            steps.Add(new("R-19.3",["忌神","元神"],kept.Contains((k,g)),"「"+names[k]+"」直接压着目标，又经「"+names[g]+"」帮目标成，两面都已证生效。",
                [Rel(k,goal.Id)!.Ref,Rel(k,g)!.Ref,Rel(g,goal.Id)!.Ref]));
        foreach (var (k,h,j) in twins)
            steps.Add(new("R-19.4",["仇神"],true,"「"+names[k]+"」既削弱帮手「"+names[h]+"」，又加强阻力「"+names[j]+"」，先查它，不生成改法。",
                [Rel(k,h)!.Ref,Rel(k,j)!.Ref]));
        foreach (var c in candidates)
            steps.Add(new("R-19.5",["成破救"],true,"保留通路：只断「"+c.Factor+"」对目标的直接妨碍，保留经「"+c.Via+"」的帮助。办法："+c.Action+"。",
                [c.Cut,..c.Keep]));
        if (noRemedy.Count>0)
            steps.Add(new("R-19.5",[],false,"表里没有分开处理"+string.Join("、",noRemedy.Select(n=>"「"+n+"」"))+"的办法，不生成改法。",[]));
        if (all.Length>0)
            steps.Add(new("R-19.6",back.Count>0 ? ["回头克"] : ["成破救"],true,
                "改后回查 "+checks.Length+" 项"+(handed.Length>0 ? "，预算用尽，余下 "+handed.Length+" 项交人" : "")+"。",[]));

        var (route,code,last)=entered ? ("entered",(string?)null,(string?)null) :
            stopped.Count>0 ? ("abstained","UNKNOWN","先核证 "+stopped[0]+"，再重新运行。") :
            noRemedy.Count>0 ? ("abstained","NO_REMEDY","请在依赖表里补上分开处理的办法，或按普通方法处理。") :
            ("ordinary","DECIDED","没有两面因素，现成判据已决定下一步，按普通方法处理压着它的因素。");
        if (last!=null) steps.Add(new("R-19.7",[],false,last,[]));
        // R-20. Without an entry nothing changed the next action, so no term is shown.
        var shown=entered ? steps : steps.Select(s=>s with { Changed=false }).ToList();
        return new(Id,Version,route,material,shown.ToArray(),candidates.ToArray(),checks,handed,Translation,code,goal.Name);
    }

    private static MethodFact Stop(string material,string code,string text,string? goal=null)=>
        new(Id,Version,"abstained",material,[new("R-19.1",[],false,text,[])],[],[],[],Translation,code,goal);

    // T-35. Strict: unknown fields, duplicate keys, bad numbers, dangling ends or oversize names reject
    // the whole table. A rejected table is never partly interpreted.
    internal static DependencyTable Parse(string json)
    {
        DependencyTable t;
        try
        {
            using var doc=JsonDocument.Parse(json,new JsonDocumentOptions { MaxDepth=6,AllowDuplicateProperties=false });
            t=doc.RootElement.Input<DependencyTable>();
        }
        catch (JsonException) { throw new DeskError("BAD_INPUT"); }
        static string Name(string? v,int max)=>v is {Length:>0} && v.Length<=max && !string.IsNullOrWhiteSpace(v) &&
            !v.Any(char.IsControl) ? v : throw new DeskError("BAD_INPUT");
        if (t.Goal==null || t.Factors==null || t.Links==null || t.Factors.Length>64 || t.Links.Length>256 ||
            (t.Remedies?.Length ?? 0)>16 || (t.Protect?.Length ?? 0)>16 || t.Budget is <0 or >64)
            throw new DeskError("BAD_INPUT");
        var nodes=t.Factors.Prepend(t.Goal).ToArray();
        foreach (var n in nodes)
        {
            if (n==null || n.Id==null || !Key.IsMatch(n.Id)) throw new DeskError("BAD_INPUT");
            Name(n.Name,80);
        }
        var ids=nodes.Select(n=>n.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count!=nodes.Length) throw new DeskError("BAD_INPUT");
        var factors=t.Factors.Select(f=>f.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var l in t.Links)
        {
            if (l==null || l.From==null || l.To==null || !ids.Contains(l.From) || !ids.Contains(l.To) || l.From==l.To ||
                !Effects.Contains(l.Effect) || !States.Contains(l.State) || (l.Evidence!=null && l.Evidence.Length>400))
                throw new DeskError("BAD_INPUT");
        }
        foreach (var r in t.Remedies ?? [])
        {
            if (r==null || r.Factor==null || r.Via==null || !factors.Contains(r.Factor) || !factors.Contains(r.Via) ||
                r.Factor==r.Via) throw new DeskError("BAD_INPUT");
            Name(r.Action,80);
        }
        foreach (var p in t.Protect ?? []) Name(p,80);
        return t;
    }
}
