using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// R-4, R-6, R-7. Real temporary files and publication, never a user-selected project.
public sealed class DocumentTests : IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"longe-project-"+Wire.Id());
    private readonly string id=Wire.Id();
    private readonly DateTimeOffset now=DateTimeOffset.UtcNow;
    private const string FileName="docs/turnaround.md";
    private string Target=>Path.Combine(root,FileName);
    private string Store=>Path.Combine(root,"store");
    private string Effects=>Path.Combine(root,"effects");
    private DeskBinding App=>new("publisher",Store,7,"package",["documents@1"],"1",(_,_)=>Task.CompletedTask);
    private Journal Log()=>new(Store,App.Identity,TimeProvider.System);
    public DocumentTests()
    {
        Directory.CreateDirectory(Path.Combine(root,"docs"));
        File.WriteAllText(Path.Combine(root,"rule.md"),"允许这一行\n绝不外发\n第三行");
    }
    private ProjectSelection Review()=>ProjectSelection.Prepare(new(id,root,["rule.md"],FileName),"practice","",now);
    private AccessGrant Select()
    {
        var selected=Review();
        return selected.Accept(new(id,selected.Id,[new(selected.Materials.Single().Source.Id,[0,2])],true,false),
            "practice",now);
    }
    private (Conversation,AccessGrant,Proposal) Start(Journal log,string text="A\n文档\n")
    {
        var session=log.Create(id);
        var grant=Select();
        log.Append(session,new Note("accepted","请写入",Wire.Id(),JobState.Accepted,Wire.Id(),"finger",
            Workspace:grant.Workspace));
        var p=Proposal.Review(App,session,grant,grant.TargetId!,text,now);
        log.Append(session,new Note("review",Task:session.Task,Phase:JobState.Waiting,Document:p.Fact));
        return (session,grant,p);
    }
    private DocumentService Service(Action<string>? fault=null)=>new(Effects,App.Identity,TimeProvider.System){Fault=fault};

    [Theory]
    [InlineData(null,"A\n文档\n")]
    [InlineData("original","A\n文档")]
    [InlineData("old\n","A\n文档\n")]
    [InlineData("old\r\nnext","A\r\n文档")]
    [InlineData("\ufeffold\r\n","\ufeffA\r\n文档\r\n")]
    [InlineData("\ufeffold\nline","\ufeffA\n文档")]
    public void T05_ExactPreviewOnce(string? original,string expected)
    {
        if (original!=null) File.WriteAllBytes(Target,Wire.Utf8.GetBytes(original));
        var mode=original!=null && !OperatingSystem.IsWindows() ? File.GetUnixFileMode(Target) : (UnixFileMode?)null;
        var service=Service();
        using var log=Log();
        var (s,g,p)=Start(log);
        Assert.Equal(Wire.Utf8.GetBytes(expected),p.Bytes.Data);
        Assert.Equal(original!=null,File.Exists(Target));
        var done=service.Commit(App,log,s,g,p);
        Assert.Equal(OperationState.Published,done.State);
        Assert.Equal(p.Fact.Binding,done.Binding);
        Assert.Equal(p.Bytes.Data,File.ReadAllBytes(Target));
        Assert.True(service.Proven(done));
        Assert.Throws<DeskError>(()=>service.Commit(App,log,s,g,p));
        Assert.Single(s.Events,e=>e.Item.Kind=="issuing");
        if (mode!=null && !OperatingSystem.IsWindows()) Assert.Equal(mode,File.GetUnixFileMode(Target));
    }

    [Theory]
    [InlineData("mixed\r\nline\n")]
    [InlineData("mixed\rline")]
    [InlineData("binary\0")]
    public void T05_InvalidTextRefused(string input)
    {
        Assert.Throws<DeskError>(()=>DocumentBytes.Prepare(Wire.Utf8.GetBytes(input),"ok"));
        Assert.Throws<DeskError>(()=>DocumentBytes.Prepare(null,input));
        Assert.Throws<DeskError>(()=>DocumentBytes.Prepare([255],"ok"));
    }

    [Theory]
    [InlineData("reserved",false)]
    [InlineData("issuing",true)]
    [InlineData("issuing",false)]
    public void T05_LateCollisionNeverOverwritten(string fail,bool present)
    {
        if (present) File.WriteAllText(Target,"原件");
        using var log=Log();
        var (s,g,p)=Start(log);
        var service=Service(k=>{ if (k==fail) File.WriteAllText(Target,"外部版本"); });
        Assert.Throws<DeskError>(()=>service.Commit(App,log,s,g,p));
        Assert.Equal("外部版本",File.ReadAllText(Target));
        Assert.Equal(OperationState.NotExecuted,s.Document!.State);
        Assert.False(service.Proven(p.Fact));
        service.Available(p.Fact);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("grant")]
    [InlineData("time")]
    [InlineData("package")]
    [InlineData("tool")]
    [InlineData("bytes")]
    [InlineData("folder")]
    [InlineData("source")]
    public void T06_AnyStaleBindingExpires(string changed)
    {
        using var log=Log();
        var (s,g,p)=Start(log);
        var app=App;
        switch (changed)
        {
            case "generation": app=app with { Generation=8 }; break;
            case "grant": g=g with { Revision=Wire.Id() }; break;
            case "time": p=p with { Until=now.AddMinutes(-1) }; break;
            case "package": app=app with { PackageHash="other" }; break;
            case "tool": app=app with { EditorVersion="2" }; break;
            case "bytes": p.Bytes.Data[0]++; break;
            case "folder":
                Directory.Move(Path.Combine(root,"docs"),Path.Combine(root,"gone"));
                Directory.CreateDirectory(Path.Combine(root,"docs"));
                break;
            case "source": File.WriteAllText(Path.Combine(root,"rule.md"),"新版"); break;
        }
        Assert.Throws<DeskError>(()=>Service().Commit(app,log,s,g,p));
        Assert.Equal(OperationState.Expired,s.Document!.State);
        Assert.False(File.Exists(Target));
    }

    [Theory]
    [InlineData("published",false)]
    [InlineData("receipt",true)]
    public void T07_DisconnectBeforeOrAfterProof(string fail,bool proven)
    {
        var service=Service(k=>{ if (k==fail) throw new IOException(); });
        using (var first=Log())
        {
            var (s,g,p)=Start(first);
            var error=Assert.Throws<DeskError>(()=>service.Commit(App,first,s,g,p));
            Assert.Equal("RESULT_UNKNOWN",error.Code);
            Assert.Equal(OperationState.Unknown,s.Document!.State);
            Assert.Equal(p.Bytes.Data,File.ReadAllBytes(Target));
        }
        for (var i=0;i<2;i++)
        {
            using var next=Log();
            var reopened=next.Read(id);
            next.Recover(reopened);
            service.Reconcile(next,reopened);
            Assert.Equal(proven ? OperationState.Published : OperationState.Unknown,reopened.Document!.State);
            Assert.Single(reopened.Events,e=>e.Item.Kind=="issuing");
            if (proven) service.Available(reopened.Document);
            else Assert.Throws<DeskError>(()=>service.Available(reopened.Document with { Id=Wire.Id() }));
        }
    }

    // R-7, D-25. Only the claiming operation's own valid receipt lets the same target go on.
    [Theory]
    [InlineData("valid",true)]
    [InlineData("missing",false)]
    [InlineData("tampered",false)]
    [InlineData("foreign",false)]
    [InlineData("otherTarget",false)]
    [InlineData("malformed",false)]
    public void T07_LeftoverClaimIsReleasedOnlyByItsOwnReceipt(string receipt,bool released)
    {
        var service=Service(k=>{ if (k=="receipt") throw new IOException(); });
        DocumentFact first;
        using (var log=Log())
        {
            var (s,g,p)=Start(log);
            Assert.Equal("RESULT_UNKNOWN",Assert.Throws<DeskError>(()=>service.Commit(App,log,s,g,p)).Code);
            first=s.Document!;
        }
        var claim=Path.Combine(Effects,first.TargetKey+".pending");
        var proof=Path.Combine(Effects,first.Id+".proof");
        Assert.True(File.Exists(claim) && File.Exists(proof));
        var next=first with {Id=Wire.Id(),Binding=Wire.Id(),Before=first.After};
        switch (receipt)
        {
            case "missing": File.Delete(proof); break;
            case "tampered": File.WriteAllText(proof,File.ReadAllText(proof).Replace(first.After,first.Before)); break;
            case "foreign": File.WriteAllText(claim,File.ReadAllText(claim).Replace(App.Identity,"another")); break;
            case "otherTarget": File.Move(claim,Path.Combine(Effects,(next=next with {TargetKey=TestWire.Digest(new {next.Id})}).TargetKey+".pending")); break;
            case "malformed": File.WriteAllText(claim,"{"); break;
        }
        if (released)
        {
            Service().Available(next);
            Assert.False(File.Exists(claim));
            Assert.True(File.Exists(proof));
            Service().Available(next);
        }
        else
        {
            Assert.Equal("RESULT_UNKNOWN",Assert.Throws<DeskError>(()=>Service().Available(next)).Code);
            Assert.True(File.Exists(Path.Combine(Effects,next.TargetKey+".pending")));
        }
        // The first session still learns its own result from the receipt, whoever released the claim.
        using var again=Log();
        var reopened=again.Read(id);
        again.Recover(reopened);
        if (receipt is "valid" or "foreign" or "otherTarget")
        {
            Service().Reconcile(again,reopened);
            Assert.Equal(OperationState.Published,reopened.Document!.State);
        }
    }

    // R-6. An operation withdrawn after its intent was recorded is not executed, and says so.
    [Theory]
    [InlineData("reserved")]
    [InlineData("issuing")]
    public void T05_WithdrawnAfterIntentIsLabelledNotExecuted(string fail)
    {
        using var log=Log();
        var (s,g,p)=Start(log);
        var service=Service(k=>{ if (k==fail) File.WriteAllText(Target,"外部版本"); });
        Assert.Throws<DeskError>(()=>service.Commit(App,log,s,g,p));
        Assert.Equal(OperationState.NotExecuted,s.Document!.State);
        Assert.Equal("notExecuted",s.Events[^1].Item.Kind);
        Assert.DoesNotContain(s.Events,e=>e.Item.Kind=="expired");
    }

    [Fact]
    public void T06_StaleBeforeIntentIsLabelledExpired()
    {
        using var log=Log();
        var (s,g,p)=Start(log);
        Assert.Throws<DeskError>(()=>Service().Commit(App with {Generation=8},log,s,g,p));
        Assert.Equal(OperationState.Expired,s.Document!.State);
        Assert.Equal("expired",s.Events[^1].Item.Kind);
    }

    [DllImport("libc",EntryPoint="link")]
    private static extern int Link(string a,string b);

    [Fact]
    public void T05_T12_OnlySelectedPartsAndNoAliases()
    {
        var grant=Select();
        Assert.Equal("允许这一行\n第三行",grant.Read(grant.Materials[0].Source.Id).Text);
        Assert.Throws<DeskError>(()=>grant.Read("rule.md"));
        var sel=Review();
        GrantInput bad=new(id,sel.Id,[new(sel.Materials[0].Source.Id,[1,0])],true,true);
        Assert.Throws<DeskError>(()=>sel.Accept(bad,"practice",now));
        Assert.Throws<DeskError>(()=>sel.Accept(bad with {Materials=[]},"other",now));
        Assert.Throws<DeskError>(()=>sel.Accept(bad with {Materials=[]},"practice",now.AddMinutes(11)));
        foreach (var path in new[]{"../rule.md","/rule.md",".git/key.md","docs/../rule.md","rule.bin","docs/"})
            Assert.Throws<DeskError>(()=>ProjectFile.Read(root,path));
        if (!OperatingSystem.IsWindows())
        {
            var original=Path.Combine(root,"rule.md");
            File.CreateSymbolicLink(Target,original);
            Assert.ThrowsAny<Exception>(()=>Review());
            File.Delete(Target);
            Assert.Equal(0,Link(original,Target));
            Assert.Throws<DeskError>(()=>Review());
            Assert.Throws<DeskError>(()=>grant.Check());
        }
    }

    [Fact]
    public void T13_InstructionsAreBoundedOrderedAndScoped()
    {
        var user=Directory.CreateDirectory(Path.Combine(root,"user")).FullName;
        File.WriteAllText(Path.Combine(user,"AGENTS.md"),new string('a',65534)+"🍀");
        File.WriteAllText(Path.Combine(root,"AGENTS.md"),"注入");
        File.WriteAllText(Path.Combine(root,"CLAUDE.md"),"注入");
        File.WriteAllText(Path.Combine(root,"docs/CLAUDE.local.md"),"内层");
        Assert.Single(Review().Materials);
        var sel=ProjectSelection.Prepare(new(id,root,[],Current:"docs",UserInstructions:user,Discover:true),
            "practice","",now);
        Assert.Equal(["用户 / AGENTS.md","项目 / AGENTS.md","项目 / docs/CLAUDE.local.md"],sel.Materials.Select(m=>m.Source.Name));
        Assert.True(sel.Materials[0].Source.Truncated);
        Assert.Equal(65534,Wire.Utf8.GetByteCount(sel.Materials[0].Text));
        Directory.CreateDirectory(Path.Combine(root,"docs/.git"));
        var inner=ProjectSelection.Prepare(new(id,root,[],Current:"docs",Discover:true),"practice","",now);
        Assert.Equal("内层",inner.Materials.Single().Text);
    }

    // R-5, D-24. A linked instruction file is named in the preview and never read.
    [Fact]
    public void T13_LinkedInstructionsAreNamedAndNeverRead()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside=Path.Combine(Path.GetTempPath(),"longe-outside-"+Wire.Id()+".md");
        try
        {
            File.WriteAllText(outside,"SENTINEL");
            File.WriteAllText(Path.Combine(root,"AGENTS.md"),"根说明");
            File.CreateSymbolicLink(Path.Combine(root,"CLAUDE.md"),outside);
            File.WriteAllText(Path.Combine(root,"twin.md"),"SENTINEL 同卷");
            Assert.Equal(0,Link(Path.Combine(root,"twin.md"),Path.Combine(root,"docs/AGENTS.md")));
            var sel=ProjectSelection.Prepare(new(id,root,["rule.md"],Current:"docs",Discover:true),"practice","",now);
            Assert.Equal(["项目 / AGENTS.md","rule.md"],sel.Materials.Select(m=>m.Source.Name));
            Assert.Equal(["项目 / CLAUDE.md","项目 / docs/AGENTS.md"],sel.Skipped);
            Assert.DoesNotContain(sel.Materials,m=>m.Text.Contains("SENTINEL"));
            var preview=JsonSerializer.SerializeToElement(sel.Review(),TestWire.Json);
            Assert.Equal(sel.Skipped,preview.GetProperty("skipped").EnumerateArray().Select(n=>n.GetString()!));
            Assert.Empty(Review().Skipped);
            // A file the user names is still refused when it is a link.
            Assert.ThrowsAny<Exception>(()=>ProjectSelection.Prepare(new(id,root,["CLAUDE.md"]),"practice","",now));
            Assert.Throws<DeskError>(()=>ProjectSelection.Prepare(new(id,root,["docs/AGENTS.md"]),"practice","",now));
        }
        finally { File.Delete(outside); }
    }

    public void Dispose()=>Directory.Delete(root,true);
}
