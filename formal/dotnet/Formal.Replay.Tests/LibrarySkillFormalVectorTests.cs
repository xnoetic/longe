using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

public sealed class LibrarySkillFormalVectorTests
{
    private const string FileName="library-skill-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op,string name)
    {
        var v=FormalVectors.Load(FileName,op).Single(x=>x.Name==name);
        var connected=v.GetBoolean("sameWire");
        bool Revision() => v.GetBoolean("sameRevision");
        var actual=op switch
        {
            "acceptSelection"=>LibrarySkillRules.Admit(connected,Revision(),v.GetBoolean("currentDigest"),
                v.GetBoolean("issued"),v.GetBoolean("unused")),
            "publish"=>LibrarySkillRules.Publish(connected,Revision(),v.GetBoolean("latest")),
            "deliverReference"=>LibrarySkillRules.DeliverReference(connected,v.GetBoolean("sameDigest"),v.GetBoolean("permitted")),
            _=>throw new InvalidDataException(op)
        };
        Assert.Equal(v.GetBoolean("expected"),actual);
    }
}
