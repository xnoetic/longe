using System.Text;

namespace Longe.Agent;

// S-11, S-12. The original journal is never rewritten. Build one disposable, destination-
// bound view. No provider thinking, raw tool arguments, open tool halves, or drafts.
internal sealed record HistoryItem(long Seq,string Kind,string Text)
{
    // Local projection only. A handoff sends precisely the text shown in the chooser.
    internal bool HasSources { get; init; }
    internal bool NeedsInput { get; init; }
    internal AttachmentStamp[]? Files { get; init; }
}
internal sealed record Condensed(string Text,long[] References,int Before,int After);
internal static class ContextView
{
    // R-10. Check the journal prefix by invocation identity, even with parallel reads.
    // A count alone would silently accept an orphan close and a duplicate registration.
    internal static bool Balanced(IEnumerable<(string? Step,bool Registration)> events)
    {
        var calls=new Dictionary<string,bool>(StringComparer.Ordinal);
        foreach (var (step,registration) in events)
        {
            if (string.IsNullOrEmpty(step)) return false;
            if (registration)
            {
                if (!calls.TryAdd(step,false)) return false;
            }
            else
            {
                if (!calls.TryGetValue(step,out var settled) || settled) return false;
                calls[step]=true;
            }
        }
        return calls.Values.All(settled=>settled);
    }

    internal static long RecoverFrom(long latest,long barrier,bool external,bool bound) =>
        external || bound ? latest : barrier;

    // D-85, D-89. Cold review results, triage records, deviation attributions and norms checkups
    // are intentionally EXCLUDED here so they NEVER auto-inject into main session context.
    // D-109 (#278): only `steerDelivered` enters context; `steerAccepted` and `steerNotDelivered` never do.
    private static bool CanShare(Entry e) => e.Item.Kind is "accepted" or "steerDelivered" or "answer" or "plan" or
        "approvedPlan" or "revisePlan" or "projectPlanReview" or "projectPlanAccepted" or "reviseProjectPlan" or
        "projectPlanAmendReview" or "projectPlanAmended" or "reviseProjectPlanAmend" or
        "answered" or "declined" or "published" or "summary";
    internal static HistoryItem[] Candidates(Conversation s)
    {
        var start=Math.Max(s.Origin?.RedactedThrough ?? 0,
            s.Events.LastOrDefault(e=>e.Item.Kind=="revoke")?.Seq ?? 0);
        return s.Events.Where(e=>e.Seq>start && CanShare(e) && (e.Item.Attachments!=null || !string.IsNullOrWhiteSpace(e.Item.Text)))
            .Select(e=>new HistoryItem(e.Seq,e.Item.Kind,Shared(e.Item))
            {
                HasSources=e.Item.Sources is {Length:>0}, NeedsInput=e.Item.Code=="NEEDS_INPUT"
            }).ToArray();
    }

    // R-25. A handoff names an attachment and never carries it.
    private static string Shared(Note note)=>note.Attachments is not {Length:>0} files ? note.Text :
        (note.Text+"\n（附件未转交："+Attachments.Names(files)+"）").TrimStart();

    internal static HistoryItem[] Select(Conversation s,long[] refs)
    {
        if (refs==null || refs.Length>128 || !refs.SequenceEqual(refs.Distinct().Order()))
            throw new DeskError("BAD_INPUT");
        var selected=Candidates(s).Where(x=>refs.Contains(x.Seq)).ToArray();
        if (selected.Length!=refs.Length) throw new DeskError("STALE");
        return selected;
    }

    // The grant object and the set of selected historical rows are ephemeral. A cold start
    // can display the old history but requires explicit handoff before sending it again.
    internal static HistoryItem[] Authorized(Conversation s,long from,long[] handoff)
    {
        var rows=Candidates(s).Where(x=>x.Seq>from || handoff.Contains(x.Seq))
            // The same model still holds the attachments of messages the user sent to it directly.
            .Select(x=>x.Seq>from && s.Events[checked((int)x.Seq-1)].Item is {Attachments:{} files} own ?
                x with {Text=own.Text,Files=files} : x).ToArray();
        var closed=new HashSet<long>();
        var positions=new Dictionary<long,long>();
        foreach (var row in rows)
        {
            var source=s.Events[checked((int)row.Seq-1)].Item.References;
            positions[row.Seq]=row.Kind=="summary" && source is {Length:>0} ?
                source.Min(x=>positions.GetValueOrDefault(x,x)) : row.Seq;
        }
        foreach (var row in rows.Where(x=>x.Kind=="summary").Reverse())
        {
            // A covered summary still contributes its transitive references.
            var source=s.Events[checked((int)row.Seq-1)].Item.References ?? [];
            foreach (var seq in source.Where(no=>no<row.Seq)) closed.Add(seq);
        }
        return rows.Where(x=>!closed.Contains(x.Seq)).OrderBy(x=>positions[x.Seq]).ToArray();
    }

    internal static Line[] Lines(HistoryItem[] rows)=>rows.Select(x=>
        new Line(x.Kind is "accepted" or "steerDelivered" or "answered" or "revisePlan" or "reviseProjectPlan" or "reviseProjectPlanAmend" ? "user" : "assistant",x.Text,
            Files:x.Files?.Select(f=>new LineFile(f)).ToArray())).ToArray();

    internal static Condensed Compact(Conversation session,HistoryItem[] rows,bool ignoreBusy=false)
    {
        if ((!ignoreBusy && session.Busy) || session.ReadOnly || rows.Length<5) throw new DeskError("NO_SAVING");
        var goal=rows[..^2];
        var boundary=goal[^1].Seq;
        var calls=session.Events.TakeWhile(e=>e.Seq<=boundary)
            .Where(e=>e.Item.Kind is "tool" or "toolResult" or "toolInterrupted")
            .Select(e=>(e.Item.Step,e.Item.Kind=="tool"));
        if (!Balanced(calls)) throw new DeskError("TOOL_OPEN");
        var result=new StringBuilder("历史摘录（原文按序号可查）");
        foreach (var row in goal)
        {
            // R-10. A previously selected excerpt can contain a whole sequence of decisions.
            // Never truncate it again or expand its references into unselected original text.
            if (row.NeedsInput || row.Kind is "summary" or "plan" or "published" or "approvedPlan" or
                "revisePlan" or "projectPlanReview" or "projectPlanAccepted" or "reviseProjectPlan" or
                "projectPlanAmendReview" or "projectPlanAmended" or "reviseProjectPlanAmend" or
                "answered" or "declined")
                result.Append($"\n#{row.Seq} {row.Text}");
            else
            {
                var runes=row.Text.EnumerateRunes().ToArray();
                if (runes.Length>144)
                {
                    var text=string.Concat(runes.Take(144));
                    text+=row.Kind is "accepted" or "steerDelivered" ? $"…（已截断，原文共 {runes.Length} 字，见 #{row.Seq}）" : "…";
                    result.Append($"\n#{row.Seq} {text}");
                }
                else result.Append($"\n#{row.Seq} {row.Text}");
            }
            // R-25. Only the name survives, also when the excerpt above was cut.
            if (row.Seq<=session.Seq && session.Events[(int)row.Seq-1].Item.Attachments is {Length:>0} files)
                result.Append($"（附件 {Attachments.Names(files)} 见 #{row.Seq}）");
            if (row.HasSources) result.Append($"（材料见 #{row.Seq}）");
        }
        var body=result.ToString();
        int before=Wire.Utf8.GetByteCount(Wire.Text(Lines(goal)));
        int after=Wire.Utf8.GetByteCount(Wire.Text(new[]{new Line("assistant",body)}));
        // Saving per-message JSON overhead alone cannot justify adding a longer summary.
        if (after>=before || after>96*1024 || Wire.Utf8.GetByteCount(body)>=goal.Sum(x=>Wire.Utf8.GetByteCount(x.Text)))
            throw new DeskError("NO_SAVING");
        return new(body,goal.Select(x=>x.Seq).ToArray(),before,after);
    }
}
