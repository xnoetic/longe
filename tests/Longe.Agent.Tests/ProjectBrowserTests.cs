using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// R-24, D-33. The owner's file list, search and preview. Every case uses a real folder.
public sealed class ProjectBrowserTests
{
    private static readonly byte[] Png=Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private sealed class Project : IAsyncDisposable
    {
        internal readonly TestSession Desk=new();
        internal readonly string Id=Wire.Id();
        internal readonly string Root,Outside;
        internal Project(bool link=true)
        {
            Root=Path.Combine(Desk.Root,"project");
            Outside=Path.Combine(Desk.Root,"outside");
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Outside);
            Put("../outside/secret-plan.md","OUTSIDE_TEXT");
            Desk.Call("create",new {session=Id});
            if (link) Choose(Root);
        }
        internal void Put(string path,string text)=>Put(path,Encoding.UTF8.GetBytes(text));
        internal void Put(string path,byte[] bytes)
        {
            var full=Path.GetFullPath(Path.Combine(Root,path));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full,bytes);
        }
        internal long Seq=>Desk.Call("snapshot",new {session=Id}).GetProperty("seq").GetInt64();
        internal void Choose(string root)=>Desk.Call("project",new {session=Id,root,expected=Seq},true);
        internal JsonElement Files(string? node=null,bool ignored=false)=>Desk.Call("files",new {session=Id,node,ignored});
        internal JsonElement Find(string query)=>Desk.Call("find",new {session=Id,query,tag=3});
        internal string[] Found(string query)=>Find(query).GetProperty("matches").EnumerateArray()
            .Select(m=>m.GetProperty("path").GetString()!).ToArray();
        // Open every level from the top, the way the page does.
        internal JsonElement Row(string path)
        {
            string? node=null;
            JsonElement row=default;
            foreach (var part in path.Split('/'))
            {
                row=Files(node,true).GetProperty("entries").EnumerateArray().Single(e=>e.GetProperty("name").GetString()==part);
                node=row.TryGetProperty("id",out var id) ? id.GetString() : null;
            }
            return row;
        }
        internal string Node(string path)=>Row(path).GetProperty("id").GetString()!;
        internal JsonElement Preview(string path)=>Desk.Call("preview",new {session=Id,node=Node(path)},true);
        internal string? Refused(string path)
        {
            var result=Preview(path);
            Assert.Equal("unavailable",result.GetProperty("kind").GetString());
            Assert.False(result.TryGetProperty("text",out _) || result.TryGetProperty("data",out _));
            return result.GetProperty("reason").GetString();
        }
        public ValueTask DisposeAsync()=>Desk.DisposeAsync();
    }
    private static string[] Names(JsonElement level)=>level.GetProperty("entries").EnumerateArray()
        .Select(e=>e.GetProperty("name").GetString()!).ToArray();
    private static string Code(Action run)=>Assert.Throws<DeskError>(run).Code;

    [Fact]
    public async Task S50_OneLevelAtATimeWithFoldedContentAndRefresh()
    {
        await using var p=new Project();
        p.Put("src/app/main.cs","class A {}");
        p.Put("src/app/debug.log","x");
        p.Put("node_modules/lib/index.js","x");
        p.Put(".git/config","x");
        p.Put(".env","KEY=1");
        p.Put(".gitignore","*.log\n/private/\n!keep.log\n");
        p.Put("private/note.md","x");
        p.Put("src/private/note.md","x");
        p.Put("src/.gitignore","# only here\ngenerated/**\n!generated/**/\n!generated/a/keep.txt\n");
        p.Put("src/generated/a/keep.txt","x");
        p.Put("src/generated/a/drop.txt","x");
        p.Put("README.md","# hi");
        var top=p.Files();
        Assert.Equal(["src",".env",".gitignore","README.md"],Names(top));
        Assert.Equal(2,top.GetProperty("hidden").GetInt32());
        Assert.DoesNotContain("main.cs",top.GetRawText());
        Assert.Equal(["node_modules","private","src",".env",".gitignore","README.md"],Names(p.Files(null,true)));
        Assert.True(p.Row("node_modules").GetProperty("ignored").GetBoolean());
        Assert.True(p.Row("node_modules/lib/index.js").GetProperty("ignored").GetBoolean());
        // The root rule is anchored, so the folder of the same name below src stays.
        var src=p.Node("src");
        Assert.Equal(["app","generated","private",".gitignore"],Names(p.Files(src)));
        Assert.Equal(["main.cs"],Names(p.Files(p.Node("src/app"))));
        Assert.Equal(["keep.txt"],Names(p.Files(p.Node("src/generated/a"))));
        p.Put("src/new.txt","x");
        p.Files();
        Assert.Contains("new.txt",Names(p.Files(src)));
    }

    [Fact]
    public async Task S50_IgnorePatternsFollowGit()
    {
        static bool Hides(string rules,string path,bool folder=false)=>
            IgnoreRules.None.Enter("",rules).Hides(path,Path.GetFileName(path),folder);
        Assert.True(Hides("*.tmp","a/b/c.tmp"));
        Assert.False(Hides("/*.tmp","a/c.tmp"));
        Assert.True(Hides("docs/*.txt","docs/a.txt"));
        Assert.False(Hides("docs/*.txt","docs/x/a.txt"));
        Assert.True(Hides("docs/**/a.txt","docs/a.txt"));
        Assert.True(Hides("docs/**/a.txt","docs/x/y/a.txt"));
        Assert.True(Hides("**/cache-?","x/cache-1"));
        Assert.True(Hides("file[0-9].md","file4.md"));
        Assert.False(Hides("file[!0-9].md","file4.md"));
        Assert.False(Hides("logs/","logs"));
        Assert.True(Hides("logs/","logs",true));
        Assert.False(Hides("*.md\n!keep.md","keep.md"));
        Assert.True(Hides("\\#odd","#odd"));
        Assert.True(Hides("a.b","a.b"));
        Assert.False(Hides("a.b","axb"));
        Assert.True(Hides("end \r\n","end"));
        Assert.False(Hides("broken[","broken["));
        // A hostile pattern must not stall the list.
        var clock=Stopwatch.StartNew();
        Assert.False(Hides(string.Concat(Enumerable.Repeat("*a",40)),new string('a',200)+"b"));
        Assert.True(clock.Elapsed<TimeSpan.FromSeconds(2));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task S50_OnlyIssuedNumbersOfThisProjectAreAccepted()
    {
        await using var p=new Project();
        p.Put("docs/a.md","A");
        var node=p.Node("docs/a.md");
        foreach (var bad in new[]{"docs/a.md","../outside/secret-plan.md",p.Outside,"",new string('g',32)})
        {
            Assert.Equal("BAD_INPUT",Code(()=>p.Files(bad)));
            Assert.Equal("BAD_INPUT",Code(()=>p.Desk.Call("preview",new {session=p.Id,node=bad},true)));
        }
        Assert.Equal("STALE",Code(()=>p.Files(Wire.Id())));
        Assert.Equal("BAD_INPUT",Code(()=>p.Desk.Call("files",new {session=p.Id,path="docs"})));

        // Another project cannot use the number, and the sandboxed page cannot ask for contents at all.
        var other=Wire.Id();
        var elsewhere=Path.Combine(p.Desk.Root,"elsewhere");
        Directory.CreateDirectory(elsewhere);
        p.Desk.Call("create",new {session=other});
        p.Desk.Call("project",new {session=other,root=elsewhere,expected=p.Desk.Call("snapshot",new {session=other}).GetProperty("seq").GetInt64()},true);
        Assert.Equal("STALE",Code(()=>p.Desk.Call("files",new {session=other,node})));
        Assert.Equal("STALE",Code(()=>p.Desk.Call("preview",new {session=other,node},true)));
        Assert.Equal("DENIED",Code(()=>p.Desk.Call("preview",new {session=p.Id,node})));
        Assert.Equal("DENIED",Code(()=>p.Desk.Call("files",new {session=p.Id},true)));

        await p.Desk.Restart();
        p.Choose(p.Root);
        Assert.Equal("STALE",Code(()=>p.Files(node)));
    }

    [Fact]
    public async Task S50_LinksAreNamedButNeverFollowed()
    {
        await using var p=new Project();
        p.Put("docs/a.md","A");
        Directory.CreateSymbolicLink(Path.Combine(p.Root,"away"),p.Outside);
        File.CreateSymbolicLink(Path.Combine(p.Root,"peek.md"),Path.Combine(p.Outside,"secret-plan.md"));
        File.CreateSymbolicLink(Path.Combine(p.Root,"inside.md"),Path.Combine(p.Root,"docs/a.md"));
        foreach (var name in new[]{"away","peek.md","inside.md"})
        {
            var row=p.Row(name);
            Assert.Equal("link",row.GetProperty("kind").GetString());
            Assert.False(row.TryGetProperty("id",out _));
        }
        Assert.DoesNotContain("secret-plan",p.Files().GetRawText());
        Assert.DoesNotContain(p.Outside,p.Files().GetRawText());
        Assert.Empty(p.Found("secret"));
        Assert.Empty(p.Found("peek"));
        Assert.Empty(p.Found("../outside/"));
        // A folder or file replaced by a link after it was listed.
        var docs=p.Node("docs");
        var file=p.Node("docs/a.md");
        File.Copy(Path.Combine(p.Outside,"secret-plan.md"),Path.Combine(p.Outside,"a.md"));
        Directory.Move(Path.Combine(p.Root,"docs"),Path.Combine(p.Root,"moved"));
        Directory.CreateSymbolicLink(Path.Combine(p.Root,"docs"),p.Outside);
        var level=p.Files(docs);
        Assert.Equal("link",level.GetProperty("failure").GetString());
        Assert.False(level.TryGetProperty("entries",out _));
        var view=p.Desk.Call("preview",new {session=p.Id,node=file},true);
        Assert.Equal("link",view.GetProperty("reason").GetString());
        Assert.DoesNotContain("OUTSIDE_TEXT",view.GetRawText());
        var moved=p.Node("moved/a.md");
        File.Delete(Path.Combine(p.Root,"moved/a.md"));
        File.CreateSymbolicLink(Path.Combine(p.Root,"moved/a.md"),Path.Combine(p.Outside,"a.md"));
        Assert.Equal("link",p.Desk.Call("preview",new {session=p.Id,node=moved},true).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task S50_ProtectedFoldersAndUnusableNamesStayClosed()
    {
        await using var p=new Project();
        p.Put(".ssh/id","KEY");
        p.Put("odd‮gpj.exe","x");
        p.Put("a:b.md","x");
        Assert.Equal("private",p.Row(".ssh").GetProperty("why").GetString());
        Assert.Equal("name",p.Row("odd‮gpj.exe").GetProperty("why").GetString());
        Assert.Equal("name",p.Row("a:b.md").GetProperty("why").GetString());
        Assert.All(p.Files().GetProperty("entries").EnumerateArray(),e=>Assert.False(e.TryGetProperty("id",out _)));
        Assert.Empty(p.Found(".ssh"));
    }

    [Fact]
    public async Task S50_LargeFoldersAreCutShortAndSaySo()
    {
        await using var p=new Project();
        Directory.CreateDirectory(Path.Combine(p.Root,"many"));
        for (int i=0;i<2500;i++) File.WriteAllBytes(Path.Combine(p.Root,"many",$"f{i:0000}.txt"),[]);
        var level=p.Files(p.Node("many"));
        Assert.Equal(2000,level.GetProperty("entries").GetArrayLength());
        Assert.True(level.GetProperty("truncated").GetBoolean());
        // Search sees what the list had to leave out.
        Assert.Equal("many/f2499.txt",p.Found("f2499")[0]);
        Assert.False(p.Files().GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task S51_SearchOrderIsFixedAndSkipsFoldedContent()
    {
        await using var p=new Project();
        p.Put("z/plan","x");
        p.Put("a/plan-b.md","x");
        p.Put("a/old-plan.md","x");
        p.Put("plans/x.md","x");
        p.Put("p/l/a/n.md","x");
        p.Put("node_modules/plan","x");
        p.Put(".hidden/plan","x");
        p.Put("规则/会议室 说明.md","x");
        Assert.Equal(["z/plan","plans","a/plan-b.md","a/old-plan.md","plans/x.md"],p.Found("PLAN"));
        // Letters in order count only when nothing else matches.
        Assert.Equal(["p/l/a/n.md"],p.Found("L/an"));
        Assert.DoesNotContain(p.Found("plan"),m=>m.Contains("node_modules") || m.StartsWith('.'));
        Assert.Contains(".hidden/plan",p.Found(".hidden"));
        Assert.Equal("规则/会议室 说明.md",p.Found("会议室")[0]);
        Assert.Equal(["a/old-plan.md","a/plan-b.md"],p.Found("a/"));
        Assert.Equal(["a","p","plans","z","规则"],p.Found(""));
        Assert.Empty(p.Found("没有这份文件"));
        var match=p.Find("n.md").GetProperty("matches")[0];
        Assert.Equal([p.Node("p"),p.Node("p/l"),p.Node("p/l/a")],
            match.GetProperty("parents").EnumerateArray().Select(x=>x.GetString()));
        Assert.Equal(3,p.Find("n.md").GetProperty("tag").GetInt32());
        Assert.Equal("BAD_INPUT",Code(()=>p.Find(new string('x',161))));
    }

    [Fact]
    public async Task S51_PreviewShowsTextAndPicturesAndExplainsTheRest()
    {
        await using var p=new Project();
        p.Put("main.cs","class A {}\r\n");
        p.Put("pixel.png",Png);
        p.Put("renamed.txt",Png);
        p.Put("fake.png","only text");
        p.Put("logo.svg","<svg xmlns='http://www.w3.org/2000/svg'/>");
        p.Put("app.bin",[1,2,0,3]);
        p.Put("latin.txt",[0x63,0xe9,0x0a]);
        p.Put("empty.txt","");
        p.Put("big.txt",new string('a',2*1024*1024+1));
        p.Put("huge.png",[..Png,..new byte[8*1024*1024]]);
        p.Put("huge.bin",new byte[8*1024*1024+1]);
        p.Put("one.md","x");
        Process.Start("/bin/ln",[Path.Combine(p.Root,"one.md"),Path.Combine(p.Root,"two.md")]).WaitForExit();
        var text=p.Preview("main.cs");
        Assert.Equal("class A {}\r\n",text.GetProperty("text").GetString());
        Assert.Equal("main.cs",text.GetProperty("path").GetString());
        Assert.DoesNotContain(p.Root,text.GetRawText());
        Assert.Equal("image/png",p.Preview("pixel.png").GetProperty("mime").GetString());
        Assert.Equal("image/png",p.Preview("renamed.txt").GetProperty("mime").GetString());
        Assert.Equal("text",p.Preview("fake.png").GetProperty("kind").GetString());
        Assert.Equal("image/svg+xml",p.Preview("logo.svg").GetProperty("mime").GetString());
        Assert.Equal("",p.Preview("empty.txt").GetProperty("text").GetString());
        Assert.Equal("binary",p.Refused("app.bin"));
        Assert.Equal("binary",p.Refused("latin.txt"));
        Assert.Equal("large",p.Refused("big.txt"));
        Assert.Equal(2*1024*1024,p.Preview("big.txt").GetProperty("limit").GetInt64());
        Assert.Equal("large",p.Refused("huge.png"));
        Assert.Equal("binary",p.Refused("huge.bin"));
        Assert.Equal("alias",p.Refused("one.md"));
        var gone=p.Node("main.cs");
        File.Delete(Path.Combine(p.Root,"main.cs"));
        Assert.Equal("missing",p.Desk.Call("preview",new {session=p.Id,node=gone},true).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task S51_LookingNeverReachesTheRecordOrTheGrant()
    {
        await using var p=new Project();
        p.Put("docs/private.md","ONLY_FOR_THE_OWNER");
        var before=p.Desk.Call("snapshot",new {session=p.Id}).GetRawText();
        p.Files();
        p.Found("private");
        Assert.Contains("ONLY_FOR_THE_OWNER",p.Preview("docs/private.md").GetRawText());
        Assert.Equal(before,p.Desk.Call("snapshot",new {session=p.Id}).GetRawText());
        await p.Desk.Desk.DisposeAsync();
        foreach (var file in Directory.EnumerateFiles(p.Desk.Store,"*",SearchOption.AllDirectories))
            Assert.DoesNotContain("ONLY_FOR_THE_OWNER",File.ReadAllText(file,Encoding.Latin1));
        await p.Desk.Restart();
    }

    [Fact]
    public async Task S53_EachMissingFolderHasItsOwnReason()
    {
        await using var p=new Project(link:false);
        p.Put("docs/a.md","A");
        string? Reason()
        {
            var files=p.Files();
            Assert.False(files.TryGetProperty("entries",out _));
            Assert.Equal(files.GetProperty("reason").GetString(),p.Find("a").GetProperty("reason").GetString());
            return files.GetProperty("reason").GetString();
        }
        Assert.Equal("unbound",Reason());
        p.Choose(p.Root);
        Assert.Equal(["docs"],Names(p.Files()));
        var node=p.Node("docs/a.md");

        Directory.Move(p.Root,p.Root+"-away");
        Assert.Equal("moved",Reason());
        Directory.CreateDirectory(p.Root);
        Assert.Equal("moved",Reason());
        Assert.Equal("moved",p.Desk.Call("preview",new {session=p.Id,node},true).GetProperty("reason").GetString());
        // Asking for the current folder forgets it, but the reason stays right.
        Assert.False(p.Desk.Call("folder",new {session=p.Id},true).TryGetProperty("root",out _));
        Assert.Equal("moved",Reason());
        Directory.Delete(p.Root);
        Directory.Move(p.Root+"-away",p.Root);
        p.Choose(p.Root);
        Assert.Equal(["docs"],Names(p.Files()));

        p.Desk.Call("revoke",new {session=p.Id},true);
        Assert.Equal("closed",Reason());
        // D-87. Explicit revocation persists across restart.
        await p.Desk.Restart();
        Assert.Equal("closed",Reason());
        var seq=p.Seq;
        Assert.Equal("WORKSPACE",Code(()=>p.Choose(p.Outside)));
        Assert.Equal("closed",Reason());
        p.Choose(p.Root);
        Assert.Equal(["docs"],Names(p.Files()));
        Assert.Equal(seq,p.Seq);
        // D-87. Once chosen again, the folder binding persists across restarts without re-prompting.
        await p.Desk.Restart();
        Assert.Equal(["docs"],Names(p.Files()));

        p.Desk.Call("organize",new {session=p.Id,expected=seq,action="archive"});
        Assert.Equal("readOnly",Reason());
    }
}
