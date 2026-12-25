using System.Text;
using Longe.Agent.Core;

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
internal sealed record Condensed(string Text,long[] References,int Before,int After,ActiveWorkSnapshot? ActiveWork=null);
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
    private static bool CanShare(Entry e) => e.Item.Kind is "accepted" or "answer" or "plan" or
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
        new Line(x.Kind is "accepted" or "answered" or "revisePlan" or "reviseProjectPlan" or "reviseProjectPlanAmend" ? "user" : "assistant",x.Text,
            Files:x.Files?.Select(f=>new LineFile(f)).ToArray())).ToArray();

    internal static Condensed Compact(Conversation session,HistoryItem[] rows,bool ignoreBusy=false,
        ActiveWorkSnapshot? previousSidecar=null,IReadOnlySet<string>? erasedIds=null)
    {
        if ((!ignoreBusy && session.Busy) || session.ReadOnly || rows.Length<5) throw new DeskError("NO_SAVING");
        var goal=rows[..^2];
        var boundary=goal[^1].Seq;
        var calls=session.Events.TakeWhile(e=>e.Seq<=boundary)
            .Where(e=>e.Item.Kind is "tool" or "toolResult" or "toolInterrupted")
            .Select(e=>(e.Item.Step,e.Item.Kind=="tool"));
        if (!Balanced(calls)) throw new DeskError("TOOL_OPEN");

        var redactedThrough=Math.Max(session.Origin?.RedactedThrough ?? 0,
            session.Events.LastOrDefault(e=>e.Item.Kind=="revoke")?.Seq ?? 0);
        var mergedErased=new HashSet<string>(StringComparer.Ordinal);
        if (erasedIds is {Count:>0}) mergedErased.UnionWith(erasedIds);
        foreach (var ev in session.Events)
            if (ev.Item.Kind=="erased" && ev.Item.Attachments is {Length:>0} removed)
                foreach (var a in removed) mergedErased.Add(a.Id);

        // #224 / D-85 / D-89: build authorized ActiveWorkEvent list; excluded audit/cold-review/triage kinds never enter.
        var awEvents=new List<ActiveWorkEvent>(goal.Length);
        foreach (var row in goal)
        {
            if (row.Seq<=redactedThrough || row.Seq>boundary) continue;
            var kind=row.Kind switch
            {
                "accepted"=>ActiveWorkEventKind.User,
                "answer"=>row.NeedsInput ? ActiveWorkEventKind.NeedsInput : ActiveWorkEventKind.Assistant,
                "plan" or "projectPlanReview" or "projectPlanAmendReview"=>ActiveWorkEventKind.Plan,
                "approvedPlan" or "projectPlanAccepted" or "projectPlanAmended"=>ActiveWorkEventKind.ApprovedPlan,
                "revisePlan" or "reviseProjectPlan" or "reviseProjectPlanAmend"=>ActiveWorkEventKind.RevisePlan,
                "answered"=>ActiveWorkEventKind.Answered,
                "declined"=>ActiveWorkEventKind.Declined,
                "published"=>ActiveWorkEventKind.Published,
                "summary"=>ActiveWorkEventKind.Summary,
                _=>ActiveWorkEventKind.Assistant
            };
            var attIds=row.Seq<=session.Seq && session.Events[(int)row.Seq-1].Item.Attachments is {Length:>0} att
                ? att.Select(f=>f.Id).ToArray() : null;
            awEvents.Add(new ActiveWorkEvent(row.Seq,kind,row.Text,attIds,row.NeedsInput));
        }
        var latestTodosEntry=session.Events.LastOrDefault(e=>e.Seq>redactedThrough && e.Seq<=boundary && e.Item.Todos is {Length:>0});
        var awTodos=latestTodosEntry?.Item.Todos?.Select(t=>new ActiveWorkTodoItem(t.Text,t.Status,latestTodosEntry.Seq)).ToArray();
        var rawGoalBytes=goal.Sum(x=>Wire.Utf8.GetByteCount(x.Text));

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
                    text+=row.Kind=="accepted" ? $"…（已截断，原文共 {runes.Length} 字，见 #{row.Seq}）" : "…";
                    result.Append($"\n#{row.Seq} {text}");
                }
                else result.Append($"\n#{row.Seq} {row.Text}");
            }
            // R-25. Only the name survives, also when the excerpt above was cut.
            if (row.Seq<=session.Seq && session.Events[(int)row.Seq-1].Item.Attachments is {Length:>0} files)
                result.Append($"（附件 {Attachments.Names(files)} 见 #{row.Seq}）");
            if (row.HasSources) result.Append($"（材料见 #{row.Seq}）");
        }
        var excerpt=result.ToString();

        var awOptions=new ActiveWorkOptions(
            RedactedThroughSeq:redactedThrough,
            ThroughSeq:boundary,
            ErasedAttachmentIds:mergedErased,
            MaxChars:Math.Clamp(rawGoalBytes/2,240,2400),
            CompactEmptySections:true,
            PreviousSidecar:previousSidecar,
            Todos:awTodos,
            RawInputBytes:rawGoalBytes);
        var aw=ActiveWorkCompactor.Compact(awEvents,awOptions);
        var body=string.IsNullOrEmpty(aw.HeaderText) ? excerpt : aw.HeaderText+"\n\n"+excerpt;

        int before=Wire.Utf8.GetByteCount(Wire.Text(Lines(goal)));
        int after=Wire.Utf8.GetByteCount(Wire.Text(new[]{new Line("assistant",body)}));
        // #224: Short-session net-saving guard — when the full header + repeated excerpt would exceed
        // the source bytes, fold to a compact headerbudget so short sessions do not falsely trigger NO_SAVING / CAPACITY.
        if ((after>=before || Wire.Utf8.GetByteCount(body)>=rawGoalBytes) && rawGoalBytes>0)
        {
            var tight=ActiveWorkCompactor.Compact(awEvents,awOptions with
            {
                MaxChars=Math.Max(64,Math.Min(rawGoalBytes-1,320)),
                MaxHardFacts=6,
                MaxItemsPerSection=3,
                MaxFactChars=80
            });
            var tightBody=string.IsNullOrEmpty(tight.HeaderText) ? excerpt : tight.HeaderText+"\n\n"+excerpt;
            var tightAfter=Wire.Utf8.GetByteCount(Wire.Text(new[]{new Line("assistant",tightBody)}));
            if (tightAfter<before && tightAfter<=96*1024 && Wire.Utf8.GetByteCount(tightBody)<rawGoalBytes)
            {
                aw=tight;
                body=tightBody;
                after=tightAfter;
            }
            else if (!string.IsNullOrEmpty(tight.HeaderText) &&
                     !goal.Any(r=>r.NeedsInput || r.Kind is "plan" or "approvedPlan" or "revisePlan" or "published" or "answered" or "declined" or "summary" || r.HasSources || (r.Seq<=session.Seq && session.Events[(int)r.Seq-1].Item.Attachments is {Length:>0})))
            {
                var headerOnlyAfter=Wire.Utf8.GetByteCount(Wire.Text(new[]{new Line("assistant",tight.HeaderText)}));
                if (headerOnlyAfter<before && headerOnlyAfter<=96*1024 && Wire.Utf8.GetByteCount(tight.HeaderText)<rawGoalBytes)
                {
                    aw=tight;
                    body=tight.HeaderText;
                    after=headerOnlyAfter;
                }
            }
            else if (Wire.Utf8.GetByteCount(excerpt)<rawGoalBytes)
            {
                var excerptAfter=Wire.Utf8.GetByteCount(Wire.Text(new[]{new Line("assistant",excerpt)}));
                if (excerptAfter<before && excerptAfter<=96*1024)
                {
                    body=excerpt;
                    after=excerptAfter;
                }
            }
        }
        // Saving per-message JSON overhead alone cannot justify adding a longer summary.
        if (after>=before || after>96*1024 || Wire.Utf8.GetByteCount(body)>=rawGoalBytes)
            throw new DeskError("NO_SAVING");
        return new(body,goal.Select(x=>x.Seq).ToArray(),before,after,aw.Snapshot);
    }
}
