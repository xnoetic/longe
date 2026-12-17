using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// M3 #42. R-13 skills are chosen by the user and grant nothing; R-14 the acceptance event pins
// the skill's id, version, digest and catalogue revision before any work starts.
public sealed class SkillTests
{
    private static readonly string Repo=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../.."));

    private sealed class Recording : IModel
    {
        private readonly PracticeModel exercise=new();
        public ModelProfile Profile=>exercise.Profile;
        internal readonly List<Turn> Turns=[];
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            lock (Turns) Turns.Add(turn);
            return exercise.BeginAsync(turn,onText,token);
        }
    }

    private static JsonElement Choice(TestSession t,string id)
    {
        var list=t.Call("skills",new {session=t.Id});
        var skill=list.GetProperty("skills").EnumerateArray().Single(s=>s.GetProperty("id").GetString()==id);
        return JsonSerializer.SerializeToElement(new {id,digest=skill.GetProperty("digest").GetString(),
            catalog=list.GetProperty("catalog").GetString()});
    }

    private static Submission With(Submission s,JsonElement choice)=>s with
    {
        Skill=new(choice.GetProperty("id").GetString()!,choice.GetProperty("digest").GetString()!,
            choice.GetProperty("catalog").GetString()!)
    };

    private static JsonElement Submit(TestSession t,Submission s)=>t.Call("submit",s);

    [Fact]
    public void BundledCatalogIsTheThreeReviewedSkills()
    {
        var skills=SkillCatalog.Bundled;
        Assert.Equal(["longe-define-requirements","longe-find-holes","longe-verify-result"],
            skills.Select(s=>s.Id).Order(StringComparer.Ordinal));
        Assert.Equal(["定需求","挑漏洞","做验收"],skills.OrderBy(s=>s.Id,StringComparer.Ordinal).Select(s=>s.Label));
        foreach (var skill in skills)
        {
            var bytes=File.ReadAllBytes(Path.Combine(Repo,".agents/skills",skill.Id,"SKILL.md"));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)),skill.Digest);
            Assert.Equal("0.2.0",skill.Version);
            Assert.NotEmpty(skill.Outline);
            Assert.NotEmpty(skill.Outputs);
        }
    }

    [Theory]
    [InlineData("---\nname: longe-define-requirements\ndescription: d\nmetadata:\n  version: \"0.1.0\"\nallowed-tools: shell\n---\n# 定需求\n")]
    [InlineData("---\nname: other\ndescription: d\nmetadata:\n  version: \"0.1.0\"\n---\n# 定需求\n")]
    [InlineData("---\nname: longe-define-requirements\ndescription: d\n---\n# 定需求\n")]
    [InlineData("---\nname: longe-define-requirements\ndescription: d\nmetadata:\n  version: \"0.1.0\"\n---\n没有标题\n")]
    [InlineData("name: longe-define-requirements\n")]
    public void ParserRejectsAnythingOutsideTheReviewedSubset(string text)
    {
        Assert.Throws<InvalidDataException>(()=>SkillCatalog.Parse("longe-define-requirements",Encoding.UTF8.GetBytes(text)));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("0..1")]
    [InlineData("\"0.1.0")]
    [InlineData("0.1.0\"")]
    [InlineData("\"\"0.1.0\"\"")]
    public void S21_RejectsMalformedVersions(string version)
    {
        var text="---\nname: longe-define-requirements\ndescription: d\nmetadata:\n  version: "+version+"\n---\n# 定需求\n";
        Assert.Throws<InvalidDataException>(()=>SkillCatalog.Parse("longe-define-requirements",Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void ParserRejectsUnsafeIds()
    {
        foreach (var id in new[] {"","..","a/b","-x","Upper","x y"}) Assert.False(SkillCatalog.ValidId(id));
        Assert.True(SkillCatalog.ValidId("longe-verify-result"));
    }

    [Fact]
    public async Task S20_PlainChatRecordsNoSkillAndSendsNoMethod()
    {
        var model=new Recording();
        await using var t=new TestSession([model]);
        foreach (var text in new[] {"用假数据排两版会议卡，只看哪版更容易读。","为什么关窗后还在跑？"})
        {
            t.Send(text);
            await t.Wait();
        }
        var accepted=t.Notes("accepted").ToArray();
        Assert.Equal(2,accepted.Length);
        Assert.All(accepted,a=>Assert.False(a.TryGetProperty("skill",out _)));
        Assert.Empty(t.Notes("issuing"));
        Assert.False(File.Exists(t.FilePath));
        Assert.All(model.Turns,turn=>
        {
            Assert.Null(turn.Skill);
            Assert.DoesNotContain("<skill>",turn.Messages[0].Content);
        });
        Assert.DoesNotContain(t.Notes("answer"),a=>a.GetProperty("text").GetString()!.StartsWith("离线练习",StringComparison.Ordinal));
    }

    [Fact]
    public async Task S21_ChosenSkillIsPinnedBeforeWorkAndOfflineModeIsLabelled()
    {
        var model=new Recording();
        await using var t=new TestSession([model]);
        var choice=Choice(t,"longe-verify-result");
        Submit(t,With(t.Request("按已定规则给验收：上一场 10:00 结束，最少留空 10 分钟。"),choice));
        var state=await t.Wait();
        var history=state.GetProperty("history").EnumerateArray().ToArray();
        var accepted=history.Single(e=>e.GetProperty("item").GetProperty("kind").GetString()=="accepted");
        var running=history.First(e=>e.GetProperty("item").GetProperty("kind").GetString()=="running");
        Assert.True(accepted.GetProperty("seq").GetInt64()<running.GetProperty("seq").GetInt64());
        var stamp=accepted.GetProperty("item").GetProperty("skill");
        Assert.Equal("longe-verify-result",stamp.GetProperty("id").GetString());
        Assert.Equal("做验收",stamp.GetProperty("label").GetString());
        Assert.Equal("0.2.0",stamp.GetProperty("version").GetString());
        Assert.Equal(choice.GetProperty("digest").GetString(),stamp.GetProperty("digest").GetString());
        Assert.Equal(choice.GetProperty("catalog").GetString(),stamp.GetProperty("catalog").GetString());

        var answer=Assert.Single(t.Notes("answer")).GetProperty("text").GetString()!;
        Assert.StartsWith("离线练习，没有调用模型",answer);
        Assert.Contains("06-acceptance.md",answer);
        Assert.Contains("只用输入的内容",answer);
        Assert.Empty(t.Notes("plan"));
        Assert.Empty(t.Notes("review"));
        var turn=Assert.Single(model.Turns);
        Assert.Equal("做验收",turn.Skill!.Label);
        Assert.Contains("不授予任何读取、外发或写入权限",turn.Messages[0].Content);
        // D-48. The method may use the tools of this turn, and says where to write when it has none.
        Assert.Contains("本次提供的工具",turn.Messages[0].Content);
        Assert.Contains("没有写入工具时",turn.Messages[0].Content);
        // D-49. The mode decides, and what the user should see has to be in the last answer.
        Assert.Contains("和没选技能时一样",turn.Messages[0].Content);
        Assert.Contains("完整写进最后的回答",turn.Messages[0].Content);
        Assert.Contains("# 做验收",turn.Messages[0].Content);
    }

    [Fact]
    public async Task S21_SkillWithMaterialsReadsOnlyGrantedSourcesAndNeverWrites()
    {
        await using var t=new TestSession();
        t.Editor("install");
        t.Editor("enable");
        t.Grant();
        var choice=Choice(t,"longe-find-holes");
        Submit(t,With(t.Request("两窗都能点批准，没收到回复就可以再提交。",write:true),choice));
        await t.Wait();
        var answer=Assert.Single(t.Notes("answer")).GetProperty("text").GetString()!;
        Assert.Contains(TestSession.Rules.Split('/')[1],answer);
        Assert.Contains("03-rules.md",answer);
        // R-13. A previously selected write target cannot turn a manual exercise into a plan.
        var requests=t.Notes("modelIntent").Select(note=>note.GetProperty("options")).ToArray();
        Assert.NotEmpty(requests);
        Assert.All(requests,options=>
        {
            Assert.Equal("answer",options.GetProperty("stage").GetString());
            Assert.Equal(Contracts.Read,Assert.Single(options.GetProperty("tools").EnumerateArray()).GetString());
        });
        Assert.Empty(t.Notes("plan"));
        Assert.Empty(t.Notes("review"));
        Assert.Empty(t.Notes("issuing"));
        Assert.False(File.Exists(t.FilePath));
    }

    [Fact]
    public async Task S21_SameRequestWithAnotherSkillIsAConflict()
    {
        await using var t=new TestSession();
        var plain=t.Send("按已定规则给验收。");
        await t.Wait();
        var before=t.Seq;
        var err=Assert.Throws<DeskError>(()=>Submit(t,With(plain,Choice(t,"longe-verify-result"))));
        Assert.Equal("CONFLICT",err.Code);
        Assert.Equal(before,t.Seq);
        Assert.Single(t.Notes("accepted"));
    }

    [Fact]
    public async Task S21_StaleCatalogueOrUnknownDigestIsRejectedAndKeepsTheDraft()
    {
        await using var t=new TestSession();
        var choice=Choice(t,"longe-define-requirements");
        var request=t.Request("关掉窗口，任务就结束了。");
        foreach (var bad in new SkillChoice[] {
            new("longe-define-requirements",choice.GetProperty("digest").GetString()!,new string('0',64)),
            new("longe-define-requirements",new string('a',64),choice.GetProperty("catalog").GetString()!),
            new("longe-unknown",choice.GetProperty("digest").GetString()!,choice.GetProperty("catalog").GetString()!)})
        {
            Assert.Equal("STALE",Assert.Throws<DeskError>(()=>Submit(t,request with {Request=Wire.Id(),Skill=bad})).Code);
        }
        Assert.Empty(t.Notes("accepted"));
        Assert.Equal("关掉窗口，任务就结束了。",t.Snapshot().GetProperty("draft").GetString());
    }

    [Fact]
    public async Task S21_RevisionFromAnEarlierGenerationCannotSubmitAfterReassembly()
    {
        await using var t=new TestSession();
        var choice=Choice(t,"longe-verify-result");
        await t.Desk.DisposeAsync();
        // Same store and identity, new generation: what a disable and re-enable produces.
        t.Desk=new AgentDesk(t.App with {Generation=2},[new PracticeModel(),new PracticeModel(true)]);
        var fresh=t.Call("skills",new {session=t.Id}).GetProperty("catalog").GetString();
        Assert.NotEqual(choice.GetProperty("catalog").GetString(),fresh);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>Submit(t,With(t.Request("按已定规则给验收。"),choice))).Code);
        Assert.Empty(t.Notes("accepted"));
    }

    [Fact]
    public async Task S22_OldTaskKeepsItsOriginalStampAfterTheCatalogueChanges()
    {
        await using var t=new TestSession();
        var old=Choice(t,"longe-verify-result");
        Submit(t,With(t.Request("按已定规则给验收。"),old));
        await t.Wait();
        await t.Desk.DisposeAsync();
        var updated=SkillCatalog.Bundled.Select(s=>s.Id=="longe-verify-result" ?
            s with {Version="0.2.1",Digest=new string('b',64)} : s).ToArray();
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),new PracticeModel(true)],catalog:updated);
        var stamp=Assert.Single(t.Notes("accepted")).GetProperty("skill");
        Assert.Equal("0.2.0",stamp.GetProperty("version").GetString());
        Assert.Equal(old.GetProperty("digest").GetString(),stamp.GetProperty("digest").GetString());
        var listed=t.Call("skills",new {session=t.Id}).GetProperty("skills").EnumerateArray()
            .Select(s=>s.GetProperty("digest").GetString()).ToArray();
        Assert.DoesNotContain(stamp.GetProperty("digest").GetString(),listed);
        Assert.Single(t.Notes("accepted"));
        Assert.Single(t.Notes("answer"));
    }

    [Fact]
    public async Task SkillListCreatesNoSession()
    {
        // D-27. Listing the catalogue from a blank composer writes nothing.
        await using var t=new TestSession();
        var before=Directory.GetFiles(t.Store,"*",SearchOption.AllDirectories).Length;
        Assert.Equal(3,t.Call("skills",new {}).GetProperty("skills").GetArrayLength());
        Assert.Equal(before,Directory.GetFiles(t.Store,"*",SearchOption.AllDirectories).Length);
    }
}
