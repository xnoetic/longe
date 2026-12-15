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
}
