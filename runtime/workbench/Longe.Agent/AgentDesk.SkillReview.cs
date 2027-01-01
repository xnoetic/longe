using System.Text.Json;

namespace Longe.Agent;

public sealed partial class AgentDesk
{
    // R-13. Read all bounded metadata locally, before ranking and paging a compact view for the model.
    // No raw document or absolute location belongs in this channel.
    private static async Task<SkillReviewSession?> ReviewInventoryAsync(ILibrarySource source,LibraryLink link,
        SkillReviewFinding? target,CancellationToken token)
    {
        var rows=new List<SkillReviewSession.Entry>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var partial=false;
        string? inventory=null;
        for (var from=0;;)
        {
            token.ThrowIfCancellationRequested();
            var input=JsonSerializer.SerializeToElement(new LibraryListRequest(from),AgentJsonContext.Strict.LibraryListRequest);
            var page=await source.ReadAsync(link,"localList",input).WaitAsync(token).ConfigureAwait(false);
            var current=Field(page,"inventory");
            if (!LocalSkillTools.Hex(current) || inventory!=null && inventory!=current) return null;
            inventory=current;
            partial|=page.GetProperty("partial").GetBoolean();
            foreach (var item in page.GetProperty("skills").EnumerateArray())
            {
                var id=Field(item,"id");
                var digest=Field(item,"digest");
                if (!LocalSkillTools.Hex(id) || !LocalSkillTools.Hex(digest) || !seen.Add(id) || seen.Count>4096)
                    throw new InvalidDataException();
                if (target!=null && (id!=target.Id || digest!=target.Digest)) continue;
                var estimated=item.GetProperty("estimatedTokens").GetInt32();
                var repeated=item.GetProperty("repeatedTokens").GetInt32();
                if (estimated<0 || repeated<0) throw new InvalidDataException();
                string[] Labels(string field)=>item.GetProperty(field).EnumerateArray()
                    .Select(v=>v.GetString() ?? throw new InvalidDataException()).ToArray();
                rows.Add(new(id,digest,Field(item,"name"),Field(item,"description"),Labels("tools"),estimated,repeated,Labels("signals")));
            }
            if (Next(page,from) is not { } next) break;
            if (next!=seen.Count) throw new InvalidDataException();
            from=next;
        }
        if (target!=null && rows.Count!=1) return null;
        // Spend the first page on strong leads. Length only breaks ties and never determines a verdict.
        var ordered=rows.OrderByDescending(row=>row.Signals.Length).ThenByDescending(row=>row.RepeatedTokens)
            .ThenByDescending(row=>row.EstimatedTokens).ThenBy(row=>row.Id,StringComparer.Ordinal).ToArray();
        return new(ordered,partial,target!=null);
    }

    private static async Task<SkillReply> ReviewPageAsync(Job job,ILibrarySource source,LibraryLink link,
        LocalSkillTools.SkillReviewArgs query)
    {
        if (job.Review?.Published==true) return SkillFailure("本轮已发出审查报告。","ALREADY_PUBLISHED");
        // Once improving an identified skill, a failed lookup must never fall back to a same-name one.
        var target=job.ImprovementTarget;
        if (target!=null && query.From!=0) return SkillFailure("请使用原报告中的技能。");
        var state=query.From==0 ? await ReviewInventoryAsync(source,link,target,job.Cancel.Token).ConfigureAwait(false) : job.Review;
        if (state==null || query.From!=state.Examined || query.From>0 && query.From>=state.Entries.Length)
            return SkillFailure("技能已变化或页码已失效，请从头重新审查。不要改用同名技能。");
        // R-13. Only the selected suggestion accompanies the revalidated original, as untrusted tool data.
        var page=state.Page(query.From) with { Reason=target?.Reason,Suggestion=target?.Suggestion };
        return new(Wire.Text(page),$"已查看 {query.From+page.Skills.Length}/{page.Total} 份技能的概要。",Accept:()=>
        {
            job.Review=state;
            state.Examined+=page.Skills.Length;
            foreach (var item in page.Skills)
            {
                var row=state.Entries[item.Ref-1];
                job.SkillReferences[("local",row.Id)]=(row.Digest,0);
            }
        });
    }

    private static async Task<SkillReply> PublishReviewAsync(Job job,ILibrarySource source,LibraryLink link,
        LocalSkillTools.PublishSkillReviewArgs input)
    {
        if (job.Review is not { Targeted:false } state) return SkillFailure("请先审查本机技能，再提交报告。");
        if (state.Published) return SkillFailure("本轮已发出审查报告。","ALREADY_PUBLISHED");
        if (input.Findings.Any(f=>state.Find(f.Ref)==null)) return SkillFailure("请只引用本轮已经列出的 ref。");
        var fresh=await ReviewInventoryAsync(source,link,null,job.Cancel.Token).ConfigureAwait(false);
        if (fresh==null || !state.Matches(fresh)) return SkillFailure("本机技能清单已变化，请重新审查并按新编号提交。");
        var report=state.Report(input,fresh.Incomplete) ?? throw new InvalidDataException();
        var summary=$"审查报告已生成，共 {report.Findings.Length} 条建议。尚未改动任何技能。";
        return new(Wire.Text(new SkillToolStatus(true,"REVIEWED",summary)),summary,Report:report);
    }
}
