using System.Globalization;
using Formal.Vectors;
using Longe.Agent;
using Longe.Agent.Core;
using Xunit;

namespace Formal.Replay.Tests;

// S-11 / R-10. Replay every version of the input boundary and the exact output reserve checks.
public sealed class ContextMeterFormalVectorTests
{
    private const string FileName="context-meter-vectors.json";
    public static IEnumerable<object[]> Cases()=>FormalVectors.All(FileName).Select(v=>new object[] {v.Op,v.Name});

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op,string name)
    {
        var v=FormalVectors.Load(FileName,op).Single(x=>x.Name==name);
        if (op=="clock")
        {
            var stamp=new RuntimeStamp(DateTimeOffset.UnixEpoch,"UTC","Linux · arm64 · bash",null);
            var projected=stamp.Project(v.GetBoolean("visible"),v.GetBoolean("compressed"),
                v.GetBoolean("latest"),v.GetBoolean("command"));
            Assert.Equal(v.GetString("expected"),projected==null ? "omit" :
                projected.Content.Contains("bash",StringComparison.Ordinal) ? "platform" : "time");
            return;
        }
        if (op=="dynamic")
        {
            var total=v.GetInt32("whole");
            var added=v.GetInt32("added");
            var reading=ContextMeter.Measure(total,total-added,v.GetInt32("reported"),
                new(true,true,true,v.GetBoolean("compacted"),false),new(0,total-added,0,0,0),new(0,0,0,0,added));
            var budget=ContextBudgetCore.EvaluateBudget(v.GetInt32("capacity"),v.GetInt32("ceiling"),reading.Input);
            var result=v.Get("expected");
            Assert.Equal(result[0].GetString(),reading.Input.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(result[1].GetString()=="true",budget.Fits);
            Assert.Equal(result[2].GetString(),budget.EffectiveMaxInput.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(result[3].GetString(),budget.EffectiveMaxTokens.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(result[4].GetString()=="true",budget.WasClamped);
            return;
        }
        Assert.Equal("measure",op);
        var match=new ContextMatch(v.GetBoolean("sameRoute"),v.GetBoolean("sameModel"),v.GetBoolean("samePrefix"),
            v.GetBoolean("compacted"),v.GetBoolean("revoked"));
        var whole=v.GetInt32("whole");
        var delta=v.GetInt32("added");
        var read=ContextMeter.Measure(whole,whole-delta,v.GetInt32("reported"),match,
            new(150,1000,0,50,0),new(0,0,0,0,delta));
        var expected=v.Get("expected");
        Assert.Equal(expected[0].GetString(),read.Input.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(expected[1].GetString()=="true",read.Anchored);
        Assert.Equal(expected[2].GetString()=="true",ContextMeter.Fits(read.Input,v.GetInt32("limit"),
            v.GetInt32("reserve"),v.GetInt32("capacity")));
        Assert.Equal(delta,read.Parts.Added);
        var p=read.Parts;
        Assert.Equal(read.Input,p.Fixed+p.History+p.Tools+p.Attachments+p.Added);
    }
}
