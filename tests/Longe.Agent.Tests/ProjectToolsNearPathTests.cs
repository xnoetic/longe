using System.Diagnostics;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// S-107, R-22 (#420). A refused path says where the file really is, and never what lies outside.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability","CA1416",Justification="Longe runs on macOS and Linux.")]
public sealed class ProjectToolsNearPathTests : IDisposable
{
    private readonly string top=Path.Combine(Path.GetTempPath(),"longe-near-"+Guid.NewGuid().ToString("N"));
    private string Project=>Path.Combine(top,"work");
    private string Reserved=>Path.Combine(Project,".longe-data");

    public ProjectToolsNearPathTests()
    {
        Put("work/runtime/workbench/Longe.Agent/TaskDriver.cs","class TaskDriver {}\n");
        Put("work/docs/guide.md","一\n二\n");
        Directory.CreateDirectory(Path.Combine(Project,"src"));
    }

    public void Dispose() { try { Directory.Delete(top,true); } catch (IOException) { } }

    private void Put(string name,string text)
    {
        var path=Path.Combine(top,name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,text);
    }

    // These cases are about which paths are found, so a busy computer must not use up the 50 ms first.
    private ProjectTools Tools(AccessMode mode=AccessMode.Ask,int scan=10_000,int seconds=60)=>
        new(Project,"workspace",mode,[Reserved],[]) { NearScan=scan,NearTime=TimeSpan.FromSeconds(seconds) };

    private static ToolCall Call(string name,object args)=>new("c1",name,JsonSerializer.Serialize(args,TestWire.Json));

    private static string Read(ProjectTools tools,string path,int offset=1)=>
        tools.Read(Call(ProjectTools.ReadFile,new {path,offset}),CancellationToken.None).Text;

    [Fact]
    public void S107_AWrongFolderNamesTheRealPath()
    {
        var text=Read(Tools(),"src/TaskDriver.cs");
        Assert.Equal("失败：文件不存在：src/TaskDriver.cs。项目内近似路径：runtime/workbench/Longe.Agent/TaskDriver.cs（或改用 find_files 查找）。",text);
    }

    [Fact]
    public void S107_AWrongCaseOrExtensionNamesTheRealPath()
    {
        var tools=Tools();
        Assert.Contains("runtime/workbench/Longe.Agent/TaskDriver.cs",Read(tools,"runtime/workbench/longe.agent/taskdriver.cs.bak"));
        Assert.Contains("docs/guide.md",Read(tools,"docs/guide.txt"));
        Assert.Contains("docs/guide.md",Read(tools,"docs/guid.md"));
    }

    [Fact]
    public void S107_NoCandidateSuggestsFindFiles()
    {
        Assert.Equal("失败：文件不存在：nothing/here.cs。请先用 find_files 按文件名模式定位。",Read(Tools(),"nothing/here.cs"));
    }

    [Fact]
    public void S107_AFolderIsNotAFile()
    {
        Assert.Equal("失败：这是目录，不是文件：docs。请用 find_files 查看该目录下的文件，或指定具体文件路径。",Read(Tools(),"docs"));
    }

    [Fact]
    public void S107_AnOffsetPastTheEndGivesTheRange()
    {
        Assert.Equal("失败：文件只有 3 行，起始行 9 超出范围：docs/guide.md。请把起始行设在 1 至 3 之间。",Read(Tools(),"docs/guide.md",9));
    }

    [Fact]
    public void S107_SearchInAMissingFolderNamesTheRealFolder()
    {
        var text=Tools().Read(Call(ProjectTools.Search,new {pattern="x",path="Doc"}),CancellationToken.None).Text;
        Assert.StartsWith("失败：路径不存在：Doc。",text);
        Assert.Contains("项目内近似路径：docs",text);
    }

    [Fact]
    public void S107_EditingUnreadOrMissingSaysWhatToDo()
    {
        var tools=Tools(AccessMode.AcceptEdits);
        var unread=Assert.Throws<ToolRefusal>(()=>tools.Prepare(Call(ProjectTools.Edit,new {path="docs/guide.md",old="一",@new="壹"})));
        Assert.Equal("请先读取这份文件再修改：先用 read_file 读取 docs/guide.md。",unread.Message);
        var missing=Assert.Throws<ToolRefusal>(()=>tools.Prepare(Call(ProjectTools.Edit,new {path="src/TaskDriver.cs",old="a",@new="b"})));
        Assert.Contains("项目内近似路径：runtime/workbench/Longe.Agent/TaskDriver.cs",missing.Message);
        Read(tools,"docs/guide.md");
        File.WriteAllText(Path.Combine(Project,"docs/guide.md"),"变\n");
        var changed=Assert.Throws<ToolRefusal>(()=>tools.Prepare(Call(ProjectTools.Edit,new {path="docs/guide.md",old="变",@new="好"})));
        Assert.Equal("文件在读取之后被改动过：请用 read_file 重新读取 docs/guide.md 再修改。",changed.Message);
    }

    [Fact]
    public void S107_NothingOutsideOrPrivateIsEverSuggested()
    {
        var before=Read(Tools(),"secret.txt");
        // A file of the same name outside the project, behind a link, in Longe's own folder and in .ssh.
        Put("secret.txt","外面\n");
        Put("outside/secret.txt","外面\n");
        File.CreateSymbolicLink(Path.Combine(Project,"linked"),Path.Combine(top,"outside"));
        File.CreateSymbolicLink(Path.Combine(Project,"docs","secret.txt.lnk"),Path.Combine(top,"secret.txt"));
        Put("work/.longe-data/secret.txt","会话\n");
        Put("work/.ssh/secret.txt","钥匙\n");
        Put("work/home/.aws/secret.txt","钥匙\n");
        var after=Read(Tools(),"secret.txt");
        Assert.Equal("失败：文件不存在：secret.txt。请先用 find_files 按文件名模式定位。",before);
        Assert.Equal(before,after);
        Assert.Equal("失败：这个路径在项目目录之外，当前访问模式不允许。",Read(Tools(),"../outside.txt"));
        Assert.Equal(Read(Tools(),"../nothing.txt"),Read(Tools(),"../secret.txt"));
    }

    [Fact]
    public void S107_ALargeProjectStopsWithinTheBudget()
    {
        for (int i=0;i<300;i++) Put($"work/many/f{i:D3}.txt","");
        Put("work/zz/deep/target.cs","");
        var clock=Stopwatch.StartNew();
        var text=Read(Tools(scan:100),"src/target.cs");
        Assert.True(clock.Elapsed<TimeSpan.FromSeconds(5));
        Assert.Equal("失败：文件不存在：src/target.cs。请先用 find_files 按文件名模式定位。",text);
        Assert.Contains("zz/deep/target.cs",Read(Tools(),"src/target.cs"));
    }

    [Fact]
    public void S107_NoTimeLeftSuggestsFindFiles()
    {
        Assert.Equal("失败：文件不存在：src/TaskDriver.cs。请先用 find_files 按文件名模式定位。",Read(Tools(seconds:0),"src/TaskDriver.cs"));
    }

    // R-22. The budget also holds inside one folder: a huge one is not read into memory first.
    [Fact]
    public void S107_OneHugeFolderIsNotReadWhole()
    {
        var many=Path.Combine(Project,"src");
        for (int i=0;i<20_000;i++) File.Create(Path.Combine(many,$"f{i}.txt")).Dispose();
        var tools=Tools(scan:100);
        Read(tools,"src/target.cs");
        var before=GC.GetAllocatedBytesForCurrentThread();
        Read(tools,"src/target.cs");
        Assert.True(GC.GetAllocatedBytesForCurrentThread()-before<1_000_000);
    }
}
