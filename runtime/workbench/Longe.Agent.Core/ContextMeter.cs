namespace Longe.Agent.Core;

// S-11 / R-10. The values on the panel partition the input, not provider billing categories.
internal readonly record struct ContextParts(int Fixed, int History, int Tools, int Attachments, int Added)
{
    // Allocate cumulative shares so integer rounding neither drops tokens nor invents them.
    internal ContextParts Scale(int target)
    {
        var total=(long)Fixed+History+Tools+Attachments+Added;
        if (total==0) return new(target,0,0,0,0);
        long seen=0;
        int assigned=0;
        int Share(int weight)
        {
            seen+=weight;
            var next=(int)((decimal)seen*target/total);
            var share=next-assigned;
            assigned=next;
            return share;
        }
        return new(Share(Fixed),Share(History),Share(Tools),Share(Attachments),Share(Added));
    }

    public static ContextParts operator +(ContextParts a,ContextParts b)=>
        new(a.Fixed+b.Fixed,a.History+b.History,a.Tools+b.Tools,a.Attachments+b.Attachments,a.Added+b.Added);
}

// These five facts are the input domain of Formal.ContextMeter.
internal readonly record struct ContextMatch(bool SameRoute, bool SameModel, bool SamePrefix, bool Compacted, bool Revoked);
internal readonly record struct ContextReading(int Input, bool Anchored, ContextParts Parts);

/// <summary>R-10. The last successful input already paid for the system prompt, tool definitions
/// and all messages up to its boundary. Only estimate the appended suffix. No I/O or global state.</summary>
internal static class ContextMeter
{
    internal static ContextReading Measure(int whole, int previousEstimate, int reported, ContextMatch match,
        ContextParts prefix, ContextParts suffix)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(whole);
        if (reported<=0 || previousEstimate<0 || previousEstimate>whole ||
            !match.SameRoute || !match.SameModel || !match.SamePrefix || match.Compacted || match.Revoked)
            return new(whole,false,(prefix+suffix).Scale(whole));

        var added=whole-previousEstimate;
        // A provider can report the maximum representable count. Never wrap to a small input.
        var input=(int)Math.Min(int.MaxValue,(long)reported+added);
        return new(input,true,prefix.Scale(reported)+suffix.Scale(input-reported));
    }

    internal static bool Fits(int input,int maxInput,int reserve,int capacity)=>
        ContextBudgetCore.EvaluateProfile(capacity,reserve,maxInput,false,input).Fits;
}
