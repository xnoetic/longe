using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

public sealed class JournalTests : IDisposable
{
    private readonly string store=Path.Combine(Path.GetTempPath(),"longe-log-"+Guid.NewGuid().ToString("N"));
    private const string Owner="package@publisher";
    private Journal Open()=>new(store,Owner,TimeProvider.System);

    [Fact]
    public void T15_RejectDisplacedWriterOrFutureCursorEvenWhileWarm()
    {
        using var log=Open();
        var id=Wire.Id();
        var s=log.Create(id);
        var cursor=Path.Combine(store,id+".head");
        var original=File.ReadAllBytes(cursor);
        File.WriteAllText(cursor,TestWire.Text(new {version=1,owner=Owner,session=id,seq=9,hash=s.Head}));
        Assert.Throws<DeskError>(()=>log.Read(id));
        File.WriteAllBytes(cursor,original);
        var lease=Path.Combine(store,"writer.lock");
        File.Move(lease,lease+".old");
        using var next=Open();
        next.Own();
        Assert.ThrowsAny<Exception>(()=>log.Append(s,new Note("draft","late")));
        Assert.Empty(next.Read(id).Draft);
    }

    [Fact]
    public void T15_ReplayIsReadOnlyAndSingleWriterIsExclusive()
    {
        var id=Wire.Id();
        using var first=Open();
        Assert.Empty(first.List());
        Assert.False(Directory.Exists(store));
        var session=first.Create(id);
        first.Append(session,new Note("draft","第一条"));
        using var second=Open();
        Assert.Throws<DeskError>(()=>second.Own());
        Assert.Equal("第一条",second.Read(id).Draft);
        using var wrongOwner=new Journal(store,"different",TimeProvider.System);
        Assert.Throws<DeskError>(()=>wrongOwner.Read(id));
        Assert.DoesNotContain("第一条",wrongOwner.Export()!);
        var contents=Directory.GetFiles(store).Where(p=>!p.EndsWith("writer.lock",StringComparison.Ordinal))
            .ToDictionary(p=>p,File.ReadAllBytes);
        using var json=JsonDocument.Parse(second.Export()!);
        Assert.Equal(session.Head,json.RootElement.GetProperty("snapshot").GetProperty("digest").GetString());
        foreach (var (path,data) in contents) Assert.Equal(data,File.ReadAllBytes(path));
        first.Dispose();
        second.Own();
        var resumed=second.Read(id);
        second.Append(resumed,new Note("draft","第二条"));
        Assert.Equal(3,resumed.Seq);
        Assert.Throws<DeskError>(()=>first.Create(Wire.Id()));
    }

    [Fact]
    public void T15_TruncatedTailStopsWritesAndCorruptionIsKeyLocal()
    {
        var good=Wire.Id();
        var torn=Wire.Id();
        var bad=Wire.Id();
        using (var j=Open())
        {
            foreach (var id in new[]{good,torn,bad}) j.Append(j.Create(id),new Note("draft",id));
        }
        File.AppendAllText(Path.Combine(store,torn+".events"),"part");
        File.AppendAllText(Path.Combine(store,bad+".events"),"{}\n");
        using var opened=Open();
        var kept=opened.Read(torn);
        Assert.True(kept.Torn);
        Assert.Equal(2,kept.Seq);
        Assert.Throws<DeskError>(()=>opened.Append(kept,new Note("draft","reject")));
        Assert.ThrowsAny<Exception>(()=>opened.Read(bad));
        var valid=opened.Read(good);
        opened.Append(valid,new Note("draft","继续"));
        Assert.Contains("继续",opened.Export()!);
        Assert.Contains("未导出",opened.Export()!);
    }

    [Theory]
    [InlineData("before:accepted",false)]
    [InlineData("committed:accepted",true)]
    [InlineData("projected:accepted",true)]
    public void T07_OnlyDurableAdmissionsSurviveTwoRestarts(string cut,bool accepted)
    {
        var id=Wire.Id();
        var request=Wire.Id();
        using (var j=new Journal(store,Owner,TimeProvider.System) {Fault=p=>{if (p==cut) throw new IOException();}})
        {
            var session=j.Create(id);
            Assert.Throws<IOException>(()=>j.Append(session,new Note("accepted","任务",Wire.Id(),
                JobState.Accepted,request,Wire.Id())));
        }
        for (int i=0;i<2;i++)
        {
            using var next=Open();
            var s=next.Read(id);
            next.Recover(s);
            Assert.Equal(accepted ? 3 : 1,s.Seq);
            Assert.Equal(accepted,s.Requests.ContainsKey(request));
            if (accepted) Assert.Equal(JobState.Interrupted,s.Phase);
        }
    }

    public void Dispose() { if (Directory.Exists(store)) Directory.Delete(store,true); }
}
