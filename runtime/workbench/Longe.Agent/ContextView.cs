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
internal sealed record Condensed(string Text,long[] References,int Before,int After,ActiveWorkSnapshot? ActiveWork=null,int RetainedCount=2);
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
    private static bool CanShareKind(string kind) => kind is "accepted" or "steerDelivered" or "answer" or "plan" or
        "approvedPlan" or "revisePlan" or "projectPlanReview" or "projectPlanAccepted" or "reviseProjectPlan" or
        "projectPlanAmendReview" or "projectPlanAmended" or "reviseProjectPlanAmend" or
        "answered" or "declined" or "published" or "summary";
    private static bool CanShare(Entry e) => CanShareKind(e.Item.Kind);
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

    // D-136, R-10. Missing records never match each other (including on upgrades).
    internal static bool ResumeChat(bool current,string? saved,string? live) =>
        current && !string.IsNullOrEmpty(saved) && saved==live;

    // R-21. Turning off a fallback is fine. Adding an unconfirmed source is not.
    internal static bool CoveredSources(string[]? saved,string[]? live)=>
        saved is {Length:>0} && live is {Length:>0} && live.ToHashSet(StringComparer.Ordinal).IsSubsetOf(saved);

    // S-12, R-25. Rebuild just the authorized text. Keep the live suffix after the cold
    // boundary, so sending a new message never reopens an old attachment.
    internal static long[] ResumeReferences(Conversation session,Entry selected)
    {
        var allowed=(selected.Item.References ?? []).ToHashSet();
        return Candidates(session).Where(row=>row.Seq>selected.Seq || allowed.Contains(row.Seq))
            .Select(row=>row.Seq).ToArray();
    }

    internal static HistoryItem[] Authorized(Conversation s,long from,long[] handoff,
        IReadOnlySet<string>? erasedIds=null)
    {
        var shared=handoff.ToHashSet();
        var rows=Candidates(s).Where(x=>x.Seq>from || shared.Contains(x.Seq))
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
        var visible=rows.Where(x=>!closed.Contains(x.Seq)).OrderBy(x=>positions[x.Seq]).ToArray();
        if (erasedIds is not { Count: > 0 }) return visible;
        // R-10, D-39. Never promote an old header after deleting its supporting
        // attachment. Keep the original journal and its name-only references.
        var affected=new HashSet<long>();
        foreach (var e in s.Events)
            if (e.Item.Attachments?.Any(f=>erasedIds.Contains(f.Id))==true ||
                e.Item.Kind=="summary" && e.Item.References?.Any(affected.Contains)==true)
                affected.Add(e.Seq);
        return visible.Select(x=>x.Kind=="summary" && affected.Contains(x.Seq) &&
                ActiveWorkCompactor.StartsWithHeader(x.Text)
            ? x with { Text=ActiveWorkCompactor.StripExistingHeader(x.Text) } : x)
            .Where(x=>x.Kind!="summary" || !string.IsNullOrWhiteSpace(x.Text)).ToArray();
    }

    internal static Line[] Lines(HistoryItem[] rows)=>rows.Select(x=>
        new Line(x.Kind is "accepted" or "steerDelivered" or "answered" or "revisePlan" or "reviseProjectPlan" or "reviseProjectPlanAmend" ? "user" : "assistant",x.Text,
            Files:x.Files?.Select(f=>new LineFile(f)).ToArray())).ToArray();

    // D-111 (#301), R-10. Retains a budgeted recent tail (up to 16% of effectiveMaxInputTokens, capped at 32,768 tokens)
    // in whole pairs from newest backwards, falling back to fixed last 2 rows when window is unknown, and never splitting
    // across an unclosed tool call pair. Retained and summarized rows are strictly filtered against redactions, erased
    // attachments (D-39), and isolated cold-review/audit records (D-85/D-89).
    internal static Condensed Compact(Conversation session,HistoryItem[] rows,bool ignoreBusy=false,
        ActiveWorkSnapshot? previousSidecar=null,IReadOnlySet<string>? erasedIds=null,long authorizedAfter=0,
        int? effectiveMaxInputTokens=null,string? projectRoot=null)
    {
        var redactedThrough=Math.Max(session.Origin?.RedactedThrough ?? 0,
            session.Events.LastOrDefault(e=>e.Item.Kind=="revoke")?.Seq ?? 0);
        var visibleRows=rows.Where(r=>r.Seq>redactedThrough && CanShareKind(r.Kind)).ToArray();
        if ((!ignoreBusy && session.Busy) || session.ReadOnly || visibleRows.Length<5) throw new DeskError("NO_SAVING");

        bool BoundaryBalanced(long upToSeq)
        {
            var toolEvents=session.Events.TakeWhile(e=>e.Seq<=upToSeq)
                .Where(e=>e.Item.Kind is "tool" or "toolResult" or "toolInterrupted")
                .Select(e=>(e.Item.Step,e.Item.Kind=="tool"));
            return Balanced(toolEvents);
        }

        var retainBudget=effectiveMaxInputTokens is >0 and var maxIn
            ? ContextBudgetCore.ComputeRetainBudgetTokens(maxIn) : 0;
        var retainRows=new RetainRow[visibleRows.Length];
        var minSplitIdx=visibleRows.Length-2;
        long prefixMaxSeq=0;
        for (var i=0;i<visibleRows.Length;i++)
        {
            var safeSplit=false;
            if (i>=1 && i<=minSplitIdx)
            {
                var balanced=BoundaryBalanced(prefixMaxSeq);
                safeSplit=i==minSplitIdx ? balanced : (balanced && visibleRows[i].Kind=="accepted");
            }
            var fileOverhead=visibleRows[i].Files is {Length:>0} files ? files.Length*16 : 0;
            retainRows[i]=new RetainRow(ContextBudgetCore.EstimateRowTokens(visibleRows[i].Text,fileOverhead),safeSplit);
            if (visibleRows[i].Seq>prefixMaxSeq) prefixMaxSeq=visibleRows[i].Seq;
        }

        var retainedCount=ContextBudgetCore.SelectRetainedTailCount(retainRows,retainBudget);
        if (retainedCount<=0) throw new DeskError("TOOL_OPEN");

        var goal=visibleRows[..^retainedCount];
        // A selected prior summary can precede lower-numbered rows in view order.
        var boundary=goal.Max(r=>r.Seq);
        if (!BoundaryBalanced(boundary)) throw new DeskError("TOOL_OPEN");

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
            var trustedSummary=row.Kind=="summary" && row.Seq<=session.Seq &&
                session.Events[(int)row.Seq-1].Item is { Kind:"summary",Code:"LOCAL_BYTES" } local &&
                local.Text==row.Text;
            awEvents.Add(new ActiveWorkEvent(row.Seq,kind,row.Text,attIds,row.NeedsInput,
                TrustedLocalProjection:trustedSummary));
        }
        // Tool rows aren't selectable handoff rows. Only include the current
        // authorized task's list when this destination actually saw that task.
        var visibleTasks=goal.Where(r=>r.Kind=="accepted" && r.Seq>redactedThrough &&
                r.Seq>authorizedAfter && r.Seq<=session.Seq)
            .Select(r=>session.Events[(int)r.Seq-1].Item)
            .Where(n=>n.Task!=null && n.Attachments?.Any(a=>mergedErased.Contains(a.Id))!=true)
            .Select(n=>n.Task!).ToHashSet(StringComparer.Ordinal);
        var latestTodosEntry=session.Events.LastOrDefault(e=>e.Seq>redactedThrough && e.Seq>authorizedAfter &&
            e.Seq<=boundary && e.Item is { Kind:"tool",Todos:not null,Task:{} task } && visibleTasks.Contains(task));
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
            {
                // Carry the already selected excerpt once. Repeating a generated
                // header in every subsequent summary would multiply stale facts.
                var text=row.Kind=="summary" && ActiveWorkCompactor.StartsWithHeader(row.Text)
                    && row.Text.Contains("\n\n历史摘录",StringComparison.Ordinal)
                    ? row.Text[(row.Text.IndexOf("\n\n历史摘录",StringComparison.Ordinal)+2)..] : row.Text;
                result.Append($"\n#{row.Seq} {text}");
            }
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
        var excerpt=result.ToString();

        // #64. The newest covered turn that used tools decides what is still open. A turn of plain talk
        // settles nothing. Turns already folded into a selected summary are reached through its references.
        var coveredSeqs=new HashSet<long>();
        var pendingSeqs=new Stack<long>(goal.Select(r=>r.Seq));
        while (pendingSeqs.TryPop(out var coveredSeq))
        {
            if (coveredSeq<=redactedThrough || coveredSeq<=authorizedAfter || coveredSeq>session.Seq ||
                !coveredSeqs.Add(coveredSeq)) continue;
            if (session.Events[(int)coveredSeq-1].Item is {Kind:"summary",References:{} inner})
                foreach (var seq in inner) pendingSeqs.Push(seq);
        }
        var ledgerTasks=coveredSeqs.OrderDescending().Select(seq=>session.Events[(int)seq-1].Item)
            .Where(n=>n.Kind=="accepted" && n.Task!=null && n.Attachments?.Any(a=>mergedErased.Contains(a.Id))!=true)
            .Select(n=>n.Task!).ToArray();
        var contractLedger=ContractLedgerBuilder.BuildFromLatest(session,ledgerTasks,boundary,projectRoot);

        var awOptions=new ActiveWorkOptions(
            RedactedThroughSeq:redactedThrough,
            ThroughSeq:boundary,
            ErasedAttachmentIds:mergedErased,
            MaxChars:Math.Clamp(rawGoalBytes/2,240,2400),
            CompactEmptySections:true,
            PreviousSidecar:previousSidecar,
            Todos:awTodos,
            RawInputBytes:rawGoalBytes,
            ContractLedger:contractLedger);
        var aw=ActiveWorkCompactor.Compact(awEvents,awOptions);
        var body=string.IsNullOrEmpty(aw.HeaderText) ? excerpt : aw.HeaderText+"\n\n"+excerpt;

        int before=Wire.Utf8.GetByteCount(Wire.Text(Lines(goal)));
        int after=Wire.Utf8.GetByteCount(Wire.Text(new[]{new Line("assistant",body)}));
        // #224: Short-session net-saving guard — when the full header + repeated excerpt would exceed
        // the source bytes, fold to a compact header budget so short sessions do not falsely trigger NO_SAVING / CAPACITY.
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
                     !goal.Any(r=>r.NeedsInput || r.Kind is not ("accepted" or "answer") || r.HasSources ||
                         (r.Seq<=session.Seq && session.Events[(int)r.Seq-1].Item.Attachments is {Length:>0})))
            {
                var headerOnlyAfter=Wire.Utf8.GetByteCount(Wire.Text(new[]{new Line("assistant",tight.HeaderText)}));
                if (headerOnlyAfter<before && headerOnlyAfter<=96*1024 && Wire.Utf8.GetByteCount(tight.HeaderText)<rawGoalBytes)
                {
                    aw=tight;
                    body=tight.HeaderText;
                    after=headerOnlyAfter;
                }
            }
            if ((after>=before || Wire.Utf8.GetByteCount(body)>=rawGoalBytes) && Wire.Utf8.GetByteCount(excerpt)<rawGoalBytes)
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
        return new(body,goal.Select(x=>x.Seq).ToArray(),before,after,aw.Snapshot,retainedCount);
    }
}
