using System.Text.Json;
using Longe.Agent;
using Xunit;

namespace Longe.Agent.Tests;

public sealed class NavigationTests
{
    [Fact]
    public async Task D27_WorkCannotImplicitlyRunTheMeetingScript()
    {
        await using var t=new TestSession();
        var tutorial=t.Id;
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        var draft=t.Request("仅保存草稿");
        Assert.Empty(draft.Model);
        Assert.Equal("MODEL",Assert.Throws<DeskError>(()=>t.Call("submit",draft)).Code);
        Assert.Empty(t.Notes("accepted"));
        Assert.Equal("仅保存草稿",t.Snapshot().GetProperty("draft").GetString());
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Route("practice",[])).Code);
        Assert.Equal("WORKSPACE",Assert.Throws<DeskError>(()=>t.Call("practice",new {session=t.Id},true)).Code);
        Assert.Equal("CONFLICT",Assert.Throws<DeskError>(()=>t.Call("create",new {session=t.Id,tutorial=true})).Code);
        Assert.Equal("WORKSPACE",Assert.Throws<DeskError>(()=>t.Call("create",
            new {session=Wire.Id(),projectSession=tutorial})).Code);
        Assert.Empty(t.Call("handoff",new {session=t.Id},true).GetProperty("models").EnumerateArray());
    }

    [Fact]
    public async Task D27_ProjectShortcutCopiesNoMaterialsAndNoAuthorizations()
    {
        await using var t=new TestSession();
        var origin=t.Id=Wire.Id();
        t.Call("create",new {session=origin});
        t.Save("项目一的草稿");
        t.Grant(write:false);
        var other=t.Id=Wire.Id();
        t.Call("create",new {session=other,projectSession=origin});
        await t.Restart();
        var index=t.Call("list",new {});
        Assert.DoesNotContain(t.Root,index.GetRawText());
        JsonElement Find(string id)=>index.GetProperty("sessions").EnumerateArray()
            .Single(x=>x.GetProperty("session").GetString()==id);
        Assert.Equal("项目一的草稿",Find(origin).GetProperty("title").GetString());
        Assert.Equal(Find(origin).GetProperty("workspace").GetString(),Find(other).GetProperty("workspace").GetString());
        Assert.Equal(Path.GetFileName(t.Root),Find(other).GetProperty("project").GetString());
        var state=t.Snapshot();
        Assert.True(state.GetProperty("bound").GetBoolean());
        Assert.False(state.GetProperty("authorized").GetBoolean());
        Assert.False(state.GetProperty("canWrite").GetBoolean());
        Assert.Empty(state.GetProperty("sources").EnumerateArray());
        Assert.Empty(state.GetProperty("draft").GetString()!);
        Assert.Empty(state.GetProperty("model").GetString()!);
    }

    // S-1, R-12, D-33. An unsent conversation is marked, never searched, and keeps its draft.
    [Fact]
    public async Task D33_UnsentConversationIsNotHistoryUntilItsFirstMessage()
    {
        await using var t=new TestSession();
        var blank=Wire.Id();
        t.Call("create",new {session=blank});
        t.Call("draft",new {session=blank,version=0,text="还没有发出的安排"});
        JsonElement Row(string id)=>t.Call("list",new {}).GetProperty("sessions").EnumerateArray()
            .Single(x=>x.GetProperty("session").GetString()==id);
        JsonElement[] Find()=>t.Call("search",new {query="还没有发出"}).GetProperty("matches").EnumerateArray().ToArray();
        Assert.True(Row(blank).GetProperty("blank").GetBoolean());
        Assert.True(Row(blank).GetProperty("hasDraft").GetBoolean());
        Assert.Empty(Find());

        // Archived by an older version: still reachable from the archive, with the text in it.
        long Seq()=>t.Call("snapshot",new {session=blank}).GetProperty("seq").GetInt64();
        t.Call("organize",new {session=blank,expected=Seq(),action="archive"});
        Assert.False(Row(blank).GetProperty("blank").GetBoolean());
        Assert.Single(Find());
        t.Call("organize",new {session=blank,expected=Seq(),action="restore"});
        Assert.True(Row(blank).GetProperty("blank").GetBoolean());

        Assert.True(Row(t.Id).GetProperty("blank").GetBoolean());
        t.Send("先问一句");
        Assert.False(Row(t.Id).GetProperty("blank").GetBoolean());
        await t.Wait();
        Assert.False(Row(t.Id).GetProperty("blank").GetBoolean());
        var child=Wire.Id();
        t.Call("fork",new {session=t.Id,expected=t.Seq,child});
        Assert.False(Row(child).GetProperty("blank").GetBoolean());
    }

    [Fact]
    public async Task D33_ListNamesTheDecisionARunningTaskIsWaitingFor()
    {
        await using var t=new TestSession();
        t.Editor("install");
        t.Editor("enable");
        t.Grant();
        t.Send(write:true);
        await t.Wait("plan");
        var row=t.Call("list",new {}).GetProperty("sessions").EnumerateArray().Single();
        Assert.True(row.GetProperty("busy").GetBoolean());
        Assert.Equal("plan",row.GetProperty("pending").GetString());
    }
}
