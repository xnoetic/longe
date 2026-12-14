using System.Text.Json;
using Longe.Agent;
using Xunit;

namespace Longe.Agent.Tests;

// D-28 / S-1, S-10, S-12, S-17. Exercise the public protocol, including a cold restore.
public sealed class ClassicTests
{
    [Fact]
    public async Task D28_ClassifyAndFindWithoutGrantingOrLeakingDraftHistory()
    {
        await using var t=new TestSession();
        var session=t.Id=Wire.Id();
        t.Call("create",new {session});
        var bind=new {session,root=t.Root,expected=t.Seq};
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("project",bind)).Code);
        t.Call("project",bind,true);
        Assert.Equal(Wire.Absolute(t.Root),t.Call("folder",new {session},true).GetProperty("root").GetString());
        Assert.Empty(t.Snapshot().GetProperty("sources").EnumerateArray());
        t.Save("do-not-find-this-old-edit");
        t.Save("周三 15:00 校对");
        var expected=t.Seq;
        t.Call("organize",new {session,expected,action="rename",text="稿件检查"});
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("organize",
            new {session,expected,action="archive"})).Code);
        void Set(string action,string? text=null)=>t.Call("organize",new {session,expected=t.Seq,action,text});
        Set("pin");
        Set("projectName","出版");
        Set("unread");
        Set("archive");
        Assert.Equal("WORKSPACE",Assert.Throws<DeskError>(()=>t.Call("create",
            new {session=Wire.Id(),projectSession=session})).Code);
        Assert.Equal("READ_ONLY",Assert.Throws<DeskError>(()=>Set("rename","归档时不改动")).Code);
        Assert.Equal("READ_ONLY",Assert.Throws<DeskError>(()=>t.Save("不覆盖")).Code);
        await t.Restart();
        Assert.False(t.Call("folder",new {session},true).TryGetProperty("root",out _));
        var list=t.Call("list",new {});
        Assert.DoesNotContain(t.Root,list.GetRawText());
        var row=Assert.Single(list.GetProperty("sessions").EnumerateArray(),x=>x.GetProperty("session").GetString()==session);
        Assert.Equal("稿件检查",row.GetProperty("title").GetString());
        Assert.Equal("出版",row.GetProperty("alias").GetString());
        Assert.True(row.GetProperty("pinned").GetBoolean());
        Assert.True(row.GetProperty("unread").GetBoolean());
        Assert.True(row.GetProperty("archived").GetBoolean());
        JsonElement Find(string query)=>t.Call("search",new {query}).GetProperty("matches");
        Assert.Empty(Find("old-edit").EnumerateArray());
        Assert.Single(Find("稿件").EnumerateArray());
        Assert.Single(Find("15:00").EnumerateArray());
        Set("restore");
        var peer=Wire.Id();
        t.Call("create",new {session=peer,projectSession=session});
        var created=t.Call("snapshot",new {session=peer});
        Assert.Equal(t.Snapshot().GetProperty("workspace").GetString(),created.GetProperty("workspace").GetString());
        Assert.Empty(created.GetProperty("sources").EnumerateArray());
        Set("read");
        Assert.Equal("周三 15:00 校对",t.Snapshot().GetProperty("draft").GetString());
        Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>Set("rename","x\ny")).Code);
        Assert.Equal("NO_TURN",Assert.Throws<DeskError>(()=>t.Call("fork",
            new {session,expected=t.Seq,child=Wire.Id()})).Code);
    }

    [Fact]
    public async Task D28_ProjectTreeRemembersRegisteredAncestorsWithoutGrantingFolders()
    {
        await using var t=new TestSession();
        string Register(string name)
        {
            var root=Directory.CreateDirectory(Path.Combine(t.Root,name)).FullName;
            var session=t.Id=Wire.Id();
            t.Call("create",new {session});
            t.Call("project",new {session,root,expected=t.Seq},true);
            Assert.Empty(t.Snapshot().GetProperty("sources").EnumerateArray());
            return t.Snapshot().GetProperty("workspace").GetString()!;
        }
        var leaf=Register("出版/未注册/复核/草稿");
        var sibling=Register("出版社");
        var ancestor=Register("出版");
        var parent=Register("出版/未注册/复核");
        void Check()
        {
            var list=t.Call("list",new {});
            Assert.DoesNotContain(t.Root,list.GetRawText());
            Assert.DoesNotContain("未注册",list.GetRawText());
            var edges=list.GetProperty("projectTree").EnumerateArray().ToArray();
            Assert.Equal(3,edges.Length);
            Assert.DoesNotContain(edges,e=>e.GetRawText().Contains(sibling));
            Assert.Equal(new[]{parent,ancestor},edges.Where(e=>e.GetProperty("child").GetString()==leaf)
                .Select(e=>e.GetProperty("parent").GetString()).ToArray());
        }
        Check();
        await t.Restart();
        Check();
        Assert.False(t.Call("folder",new {session=t.Id},true).TryGetProperty("root",out _));
        Assert.Empty(t.Snapshot().GetProperty("sources").EnumerateArray());
    }

    [Fact]
    public async Task D28_TraceRecordsPublicRequestAndRechecksSelectedMaterial()
    {
        await using var t=new TestSession();
        t.Grant(write:false);
        var s=t.Snapshot();
        var read=new {session=t.Id,revision=s.GetProperty("revision").GetString(),
            id=s.GetProperty("sources")[0].GetProperty("id").GetString()};
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("material",read)).Code);
        Assert.Contains("适当延迟",t.Call("material",read,true).GetProperty("text").GetString());
        t.Send();
        await t.Wait();
        var history=t.History();
        Assert.DoesNotContain("适当延迟开始。",history.GetRawText());
        Assert.DoesNotContain(t.Root,history.GetRawText());
        Assert.Equal(2,t.Notes("tool").Count());
        var first=t.Notes("modelIntent").First().GetProperty("options");
        Assert.Equal("answer",first.GetProperty("stage").GetString());
        Assert.Contains(Contracts.Policy,first.GetProperty("instruction").GetString());
        Assert.Equal(Contracts.Read,Assert.Single(first.GetProperty("tools").EnumerateArray()).GetString());
        Assert.True(first.GetProperty("estimatedInput").GetInt32()>0);
        var last=t.Notes("settled").Last().GetProperty("timing");
        Assert.InRange(last.GetProperty("firstTextMs").GetInt64(),0,last.GetProperty("elapsedMs").GetInt64());
        await t.Restart();
        Assert.Equal(history.GetRawText(),t.History().GetRawText());
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("material",read,true)).Code);
    }

    [Fact]
    public async Task D28_ForkAtClosedTurnWithoutImportingARequestOrDocumentAuthority()
    {
        await using var t=new TestSession();
        var session=t.Id;
        t.Editor("install");
        t.Editor("enable");
        t.Grant();
        t.Save("private-previous-draft");
        t.Call("organize",new {session,expected=t.Seq,action="feedback",text="private-feedback"});
        t.Call("organize",new {session,expected=t.Seq,action="unread"});
        var first=t.Send(write:true);
        t.Decide(await t.Wait("plan"),true);
        t.Decide(await t.Wait("document"),true);
        await t.Wait();
        var boundary=t.Seq;
        t.Save("private-next-draft");
        var child=Wire.Id();
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("fork",
            new {session,expected=t.Seq,child,through=boundary-1})).Code);
        t.Call("fork",new {session,expected=t.Seq,child,through=boundary});
        Assert.Equal("private-next-draft",t.Snapshot().GetProperty("draft").GetString());
        t.Id=child;
        await t.Restart();
        var snapshot=t.Snapshot();
        Assert.Equal(boundary,t.Seq);
        Assert.DoesNotContain("private-",snapshot.GetRawText());
        Assert.Empty(snapshot.GetProperty("draft").GetString()!);
        Assert.Empty(snapshot.GetProperty("available").EnumerateArray());
        Assert.Empty(snapshot.GetProperty("unresolved").EnumerateArray());
        Assert.Empty(snapshot.GetProperty("sources").EnumerateArray());
        Assert.False(snapshot.TryGetProperty("task",out _));
        Assert.False(snapshot.TryGetProperty("document",out _));
        Assert.Single(t.Notes("receipt"));
        Assert.Equal("missing",t.Call("lookup",new {session=child,request=first.Request}).GetProperty("state").GetString());
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("publication",new {session=child},true)).Code);
        var plan=t.History().EnumerateArray().Single(e=>e.GetProperty("item").GetProperty("kind").GetString()=="plan");
        t.Route("practice-alt",[plan.GetProperty("seq").GetInt64()]);
        t.Send("昨天采用的决议编号是什么？最早几点，提前一分钟呢？");
        await t.Wait();
        Assert.Contains(t.Decision,Assert.Single(t.Notes("answer")).GetProperty("text").GetString());
        t.Id=session;
        Assert.Equal("private-next-draft",t.Snapshot().GetProperty("draft").GetString());
        Assert.Single(t.Notes("accepted"));
        t.Call("revoke",new {session},true);
        var redacted=Wire.Id();
        t.Call("fork",new {session,expected=t.Seq,child=redacted,through=boundary});
        Assert.Empty(t.Call("handoff",new {session=redacted},true).GetProperty("history").EnumerateArray());
    }

    [Fact]
    public async Task D28_ArchiveCannotSwallowAPendingReviewOrStartABranch()
    {
        await using var t=new TestSession();
        var session=t.Id;
        t.Editor("install");
        t.Editor("enable");
        t.Grant();
        t.Send(write:true);
        var plan=await t.Wait("plan");
        void Set(string action)=>t.Call("organize",new {session,expected=t.Seq,action});
        Assert.Equal("BUSY",Assert.Throws<DeskError>(()=>Set("archive")).Code);
        Assert.Equal("plan",t.Snapshot().GetProperty("pending").GetString());
        t.Decide(plan,false);
        await t.Wait();
        Set("archive");
        var child=Wire.Id();
        void Fork()=>t.Call("fork",new {session,expected=t.Seq,child});
        Assert.Equal("READ_ONLY",Assert.Throws<DeskError>(Fork).Code);
        await t.Restart();
        Assert.Equal("READ_ONLY",Assert.Throws<DeskError>(Fork).Code);
        Set("restore");
        Fork();
        Assert.False(File.Exists(t.FilePath));
        Assert.Empty(t.Call("snapshot",new {session=child}).GetProperty("sources").EnumerateArray());
    }

    [Fact]
    public async Task D28_ReferenceIsBoundToProjectProfileAndRevocation()
    {
        await using var t=new TestSession();
        var source=t.Id;
        t.Send("独立内容");
        await t.Wait();
        t.Save("未提交内容");
        var session=Wire.Id();
        t.Call("create",new {session,tutorial=true});
        JsonElement Quote()=>t.Call("reference",new {session,source});
        var quoted=Quote().GetProperty("items").EnumerateArray().Select(e=>e.GetProperty("text").GetString()).ToArray();
        Assert.Contains("独立内容",quoted);
        Assert.DoesNotContain("未提交内容",quoted);
        t.Call("organize",new {session=source,expected=t.Seq,action="archive"});
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>Quote()).Code);
        t.Call("organize",new {session=source,expected=t.Seq,action="restore"});
        t.Call("revoke",new {session=source},true);
        Assert.Empty(Quote().GetProperty("items").EnumerateArray());
        t.Grant(write:false);
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>Quote()).Code);
        var other=Wire.Id();
        t.Call("create",new {session=other});
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("reference",
            new {session=other,source=session})).Code);
        Assert.Empty(t.Call("search",new {query="独立内容"}).GetProperty("matches").EnumerateArray());
    }
}
