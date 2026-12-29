using Longe.Agent.Core;

namespace Longe.Agent;

// S-11 / R-10 (#309). Persist only a versioned fingerprint and counts. No payload, prompt, image bytes,
// or credentials are needed to match the last successful request after reading the journal again.
internal sealed record ContextBoundary(string Source, string Prefix, int Messages, int LocalInput);
internal readonly record struct MeasuredContext(ContextReading Reading, ContextBoundary? Boundary)
{
    // R-10. Once a summary replaces old messages it has no reusable prefix. Compare like for like
    // for net savings only. Admission, dispatch and UI use Reading.Input, including calibration.
    internal int UncalibratedInput=>Boundary?.LocalInput ?? Reading.Input;
}

internal static class ContextMeasurement
{
    // Only a settled provider request establishes an anchor. Never use a failed attempt's partial usage,
    // an inherited branch entry, or an older success hidden behind a newer unreported one.
    private static (Note? Intent,int Reported,bool Compacted,bool Revoked) Latest(Conversation session)
    {
        Note? success=null;
        bool compacted=false,revoked=false;
        for (var i=session.Events.Count-1;i>=(session.Origin?.Through ?? 0);i--)
        {
            var n=session.Events[i].Item;
            if (n.Kind is "summary" or "turnCheckpoint") compacted=true;
            if (n.Kind is "revoke" or "route" or "erased") revoked=true;
            if (n.Kind=="settled" && success==null)
            {
                if (n.Code!="PROVIDER" || n.Usage is not {Input:>0} || n.Usage.BillingSource=="unreported") return default;
                success=n;
            }
            if (success!=null && n.Kind=="modelIntent" && n.Task==success.Task && n.Step==success.Step)
                return (n,success.Usage!.Input,compacted,revoked);
        }
        return default;
    }

    // Estimate() leaves image bytes off the wire. Bind the actual attachment identities too.
    private static string Digest(byte[] payload,Turn turn)=>Wire.Digest(new ContextPrefixPayload(
        1,Wire.Hash(payload),turn.Messages.SelectMany(l=>l.Files ?? []).Select(f=>f.Stamp.Digest).ToArray()));

    internal static MeasuredContext Read(IModel model,Conversation session,Turn turn,int currentMessage,
        bool compacted=false,string? selection=null)
    {
        // Practice uses exact bytes. W13 and local agents keep their independent billing and byte guards.
        var route=model is GroupTask group ? group.Current : model as RouteModel;
        if (route==null)
        {
            var input=model.Measure(turn);
            var parts=Weights(turn,0,turn.Messages.Length,currentMessage,model.Profile.External,input);
            return new(new(input,false,parts),null);
        }

        var (whole,payload)=route.Estimate(turn);
        var source=Wire.Digest(new ContextRoutePayload(selection ?? model.Selection,route.RouteFingerprint,route.KeyRevision));
        var boundary=new ContextBoundary(source,Digest(payload,turn),turn.Messages.Length,whole);
        var last=Latest(session);
        var previous=last.Intent?.MeterBoundary;
        var sameRoute=previous?.Source==source;
        var sameModel=last.Intent?.Model==route.Id;
        var unchanged=false;
        if (sameRoute && sameModel && !compacted && !last.Compacted && !last.Revoked &&
            previous is {Messages:>0,LocalInput:>0} && previous.Messages<=turn.Messages.Length && previous.LocalInput<=whole)
        {
            var prior=turn with {Messages=turn.Messages[..previous.Messages]};
            var (count,head)=route.Estimate(prior);
            unchanged=count==previous.LocalInput && Digest(head,prior)==previous.Prefix;
        }
        var split=unchanged ? previous!.Messages : 0;
        var local=unchanged ? previous!.LocalInput : 0;
        var match=new ContextMatch(sameRoute,sameModel,unchanged,compacted || last.Compacted,last.Revoked);
        var prefix=Weights(turn,0,split,currentMessage,true,local);
        // The last reply was never in its own request. It belongs to the newly added span.
        var suffix=Weights(turn,split,turn.Messages.Length,unchanged ? split : currentMessage,true,whole-local);
        return new(ContextMeter.Measure(whole,local,last.Reported,match,prefix,suffix),boundary);
    }

    // Estimate proportions once for each disjoint span. Framing and schemas belong to the fixed part.
    // No private text survives this function. Align text with the existing conservative route heuristic.
    private static ContextParts Weights(Turn turn,int start,int end,int currentMessage,bool external,int total)
    {
        if (total<=0) return default;
        int Text(ReadOnlySpan<char> value)
        {
            int bytes=Wire.Utf8.GetByteCount(value);
            if (!external) return bytes;
            var ascii=0;
            foreach (var c in value) if (c<128) ascii++;
            return (ascii+2)/3+(bytes-ascii+1)/2;
        }
        int fixedPart=0,history=0,tools=0,attachments=0,added=0;
        for (var i=start;i<end;i++)
        {
            var line=turn.Messages[i];
            var split=line.Content.Length-Math.Min(line.Content.Length,line.AttachmentTextLength);
            var weight=Text(line.Content.AsSpan(0,split))+16;
            if (line.Calls is {Length:>0}) weight+=Text(Wire.Text(line.Calls));
            if (line.PrivateReasoning!=null) weight+=Text(line.PrivateReasoning);
            attachments+=Text(line.Content.AsSpan(split));
            foreach (var file in line.Files ?? [])
                attachments+=external && file.Data!=null ? Attachments.Tokens(file.Data) : Text(Wire.Text(file.Stamp));
            if (line.Role=="system") fixedPart+=weight;
            else if (line.Role=="tool") tools+=weight;
            else if (i<currentMessage) history+=weight;
            else added+=weight;
        }
        var rest=total-(fixedPart+history+tools+attachments+added);
        if (start==0 && rest>0) fixedPart+=rest;
        return new ContextParts(fixedPart,history,tools,attachments,added).Scale(total);
    }
}

public sealed partial class AgentDesk
{
    // HistoryPrefixCount includes the current question. The system line at index zero shifts it by one.
    private static MeasuredContext Meter(Job job,Turn turn,bool compacted=false)=>
        ContextMeasurement.Read(job.Model,job.Session,turn,turn.CurrentInputStart ?? job.HistoryPrefixCount,compacted);
}
