using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// R-13, D-49 (#157). Deterministic runtime linkage for built-in skills:
// - longe-define-requirements: 2-column "怎么算做对" table extraction & draft/plan handoff
// - longe-verify-result: neutral factual zero-command note inside #151 Turn Check Card
public sealed class SkillLinkageTests
{
    private sealed class ScriptedModel(params Func<Turn,Completion>[] steps) : IModel
    {
        private int at;
        internal readonly List<Turn> Seen=[];
        public ModelProfile Profile { get; init; } = new("helper","项目模型","local",false,262144,2048,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            return Task.FromResult(steps[Math.Min(at++,steps.Length-1)](turn));
        }
    }

    private static Func<Turn,Completion> Say(string text)=>_=>new(text,[],new(10,5));
    private static Func<Turn,Completion> Call(params (string Name,object Args)[] calls)=>turn=>new("",
        calls.Select((c,i)=>new ToolCall($"sl-{turn.Messages.Length}-{i}",c.Name,JsonSerializer.Serialize(c.Args,TestWire.Json))).ToArray(),
        new(10,5));

    private static SkillChoice PickSkill(TestSession t,string id)
    {
        var list=t.Call("skills",new {});
        var catalog=list.GetProperty("catalog").GetString()!;
        var item=list.GetProperty("skills").EnumerateArray().Single(s=>s.GetProperty("id").GetString()==id);
        return new(id,item.GetProperty("digest").GetString()!,catalog);
    }

    private static void SendWithSkill(TestSession t,string text,SkillChoice? skill)
    {
        t.Save(text);
        var state=t.Snapshot();
        var req=new Submission(t.Id,Wire.Id(),state.GetProperty("seq").GetInt64(),
            state.GetProperty("draftVersion").GetInt64(),state.GetProperty("revision").GetString()!,
            state.GetProperty("model").GetString()!,text,false,skill);
        Assert.Equal("accepted",t.Call("submit",req).GetProperty("state").GetString());
    }

    [Fact]
    public void ExtractAcceptanceTableParsesCompliantTablesAndSilentlyRejectsNonCompliant()
    {
        var boldTable="""
            **做法**
            统一走审批流。

            **怎么算做对**

            | 情形 | 预期结果 |
            | --- | --- |
            | 正常提交 | 保存到草稿并提示成功 |
            | 含管道符 `a\|b` | 原样保留不拆列 |

            **要你定**
            1. 是否需要定时清理？
            """;
        var rows=SkillLinkage.ExtractAcceptanceTable(boldTable);
        Assert.NotNull(rows);
        Assert.Equal(2,rows!.Length);
        Assert.Equal("正常提交",rows[0].Scenario);
        Assert.Equal("保存到草稿并提示成功",rows[0].Expected);
        Assert.Equal("含管道符 `a|b`",rows[1].Scenario);

        // Heading syntax (## / ###) also supported.
        var headingTable="""
            ### 怎么算做对
            | 场景 | 判据 |
            | :--- | ---: |
            | 空输入 | 按钮禁用 |

            ### 其他表格（不应被抓进来）
            | A | B |
            | --- | --- |
            | X | Y |
            """;
        var headingRows=SkillLinkage.ExtractAcceptanceTable(headingTable);
        Assert.NotNull(headingRows);
        Assert.Single(headingRows!);
        Assert.Equal("空输入",headingRows![0].Scenario);

        // Caps at 20 rows and clips cells at 300 chars.
        var bigSb=new System.Text.StringBuilder("**怎么算做对**\n| 情形 | 预期结果 |\n| --- | --- |\n");
        var longText=new string('字',340);
        for (int i=1;i<=25;i++) bigSb.AppendLine($"| 情形{i} | {longText} |");
        var bigRows=SkillLinkage.ExtractAcceptanceTable(bigSb.ToString());
        Assert.NotNull(bigRows);
        Assert.Equal(20,bigRows!.Length);
        Assert.Equal(301,bigRows[0].Expected.Length); // 300 chars + '…'

        // Non-compliant formats silently return null.
        Assert.Null(SkillLinkage.ExtractAcceptanceTable("没有这个段落。\n| A | B |\n| --- | --- |\n| 1 | 2 |"));
        Assert.Null(SkillLinkage.ExtractAcceptanceTable("**怎么算做对**\n只是普通文字列表：\n- 一\n- 二"));
        Assert.Null(SkillLinkage.ExtractAcceptanceTable("**怎么算做对**\n| A | B | C |\n| --- | --- | --- |\n| 1 | 2 | 3 |"));
        Assert.Null(SkillLinkage.ExtractAcceptanceTable("**怎么算做对**\n| 情形 | 预期 |\n| --- | --- |\n"));
        Assert.Null(SkillLinkage.ExtractAcceptanceTable("**怎么算做对**\n| 情形 | 预期 |\n| 缺分隔行 | 不合法 |"));
        Assert.Null(SkillLinkage.ExtractAcceptanceTable("**怎么算做对**\n| 情形 | 预期 |\n| --- | --- |\n| 好 | 好 |\n| 坏 | 坏 | 多一列 |"));
    }

    [Fact]
    public async Task DefineRequirementsProjectsCriteriaAndOpenQuestionsWhileOrdinaryAndUnparseableHideSilently()
    {
        var compliantAnswer="""
            **怎么算做对**

            | 情形 | 预期结果 |
            | --- | --- |
            | 点关闭 | 不自动批准 |
            | 双击确认 | 只启动一次执行 |

            **要你定**
            1. 默认保留天数选 14 天还是 30 天？
            """;

        var model=new ScriptedModel(
            Say(compliantAnswer), // Turn 1: ordinary chat (NO skill) -> MUST NOT project skillCriteria
            Say(compliantAnswer), // Turn 2: longe-define-requirements -> projects 2 rows + hasOpenQuestions=true
            Say("**怎么算做对**\n这次没有给合规表格。")); // Turn 3: longe-define-requirements without table -> omitted silently

        await using var t=new TestSession([new PracticeModel(),model]);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Route("helper",[]);

        // Turn 1: ordinary turn without skill.
        SendWithSkill(t,"普通聊聊",null);
        var snap1=await t.Wait();
        Assert.Empty(snap1.GetProperty("skillCriteria").EnumerateArray());

        // Turn 2: longe-define-requirements with compliant 2-col table + **要你定**.
        var defSkill=PickSkill(t,SkillLinkage.DefineRequirementsId);
        SendWithSkill(t,"帮我定需求",defSkill);
        var snap2=await t.Wait();
        var links2=snap2.GetProperty("skillCriteria").EnumerateArray().ToArray();
        Assert.Single(links2);
        Assert.True(links2[0].GetProperty("hasOpenQuestions").GetBoolean());
        var extracted=links2[0].GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(2,extracted.Length);
        Assert.Equal("点关闭",extracted[0].GetProperty("scenario").GetString());
        Assert.Equal("不自动批准",extracted[0].GetProperty("expected").GetString());
        Assert.Equal("双击确认",extracted[1].GetProperty("scenario").GetString());

        // Turn 3: longe-define-requirements without compliant table -> still only Turn 2's entry, zero error.
        SendWithSkill(t,"再定一个不含表的",defSkill);
        var snap3=await t.Wait();
        Assert.Single(snap3.GetProperty("skillCriteria").EnumerateArray());
    }

    [Fact]
    public async Task VerifyResultZeroCommandsShowsNeutralFactualNoteInTurnCheckAndOrdinaryOrWithCommandsDoesNot()
    {
        var model=new ScriptedModel(
            // Turn 1 (longe-verify-result): 2 read-only tools, 0 commands
            Call((ProjectTools.Find,new {pattern="*.txt"}),(ProjectTools.ReadFile,new {path="src/app.txt"})),
            Say("验收结论如下。"),
            // Turn 2 (longe-verify-result): runs a command
            Call((ProjectTools.Run,new {command="echo ok",timeoutSeconds=20})),
            Say("已运行命令。"),
            // Turn 3 (ordinary, NO skill): 2 read-only tools, 0 commands
            Call((ProjectTools.Find,new {pattern="*.txt"}),(ProjectTools.ReadFile,new {path="src/app.txt"})),
            Say("普通只读查看完成。"),
            // Turn 4 (longe-verify-result): reads and edits a file, runs nothing
            Call((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Call((ProjectTools.Edit,new {path="src/app.txt",old="hello",@new="hello world"})),
            Say("补上了一条例子。"));

        await using var t=new TestSession([new PracticeModel(),model]);
        var folder=Path.Combine(t.Root,"work");
        Directory.CreateDirectory(Path.Combine(folder,"src"));
        File.WriteAllText(Path.Combine(folder,"src/app.txt"),"hello\n");
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Call("project",new {session=t.Id,expected=t.Seq,root=folder},true);
        t.Route("helper",[]);
        t.Call("access",new {session=t.Id,expected=t.Seq,mode="full"},true);

        var verifySkill=PickSkill(t,SkillLinkage.VerifyResultId);

        // Turn 1: verify skill with 0 commands -> pure factual note in TurnCheck.
        SendWithSkill(t,"验收一下规则",verifySkill);
        var snap1=await t.Wait();
        var check1=snap1.GetProperty("turnChecks").EnumerateArray().Single();
        Assert.Equal("本轮没有运行命令（仅执行了只读查找/阅读 2 次）",check1.GetProperty("skillFactNote").GetString());

        // Turn 2: verify skill with 1 command -> no zero-command fact note.
        SendWithSkill(t,"跑一遍实测",verifySkill);
        var snap2=await t.Wait();
        var check2=snap2.GetProperty("turnChecks").EnumerateArray().ElementAt(1);
        Assert.False(check2.TryGetProperty("skillFactNote",out var _unused1));

        // Turn 3: ordinary turn (no skill) with 0 commands -> no skillFactNote.
        SendWithSkill(t,"随便看看文件",null);
        var snap3=await t.Wait();
        var check3=snap3.GetProperty("turnChecks").EnumerateArray().ElementAt(2);
        Assert.False(check3.TryGetProperty("skillFactNote",out var _unused2));

        // Turn 4: verify skill that wrote a file: "only read-only" would be false, and 改后未运行命令 already says it.
        SendWithSkill(t,"给规则补个例子",verifySkill);
        var snap4=await t.Wait();
        var check4=snap4.GetProperty("turnChecks").EnumerateArray().ElementAt(3);
        Assert.Equal("unverified_after_write",check4.GetProperty("statusKind").GetString());
        Assert.False(check4.TryGetProperty("skillFactNote",out var _unused3));
    }

    [Fact]
    public void CriteriaTableFoundInTheTemplateShapesAndNotInsideCodeFences()
    {
        const string table="| 情形 | 应当 |\n| --- | --- |\n| 空输入 | 提示必填 |";
        // Quoted template with a lead-in after the label.
        var quoted=SkillLinkage.ExtractAcceptanceTable("> **怎么算做对**　两列的表：\n> | 情形 | 应当 |\n> | --- | --- |\n> | 空输入 | 提示必填 |\n> **要你定**　无");
        Assert.Equal("空输入",Assert.Single(quoted!).Scenario);
        // Colon inside the bold.
        Assert.Single(SkillLinkage.ExtractAcceptanceTable("**怎么算做对：**\n"+table)!);
        // A format example inside a fence is not the answer's table; the real one after it is.
        var fenced=SkillLinkage.ExtractAcceptanceTable("示例格式：\n```\n**怎么算做对**\n| 甲 | 乙 |\n| --- | --- |\n| 示例 | 示例 |\n```\n\n**怎么算做对**\n"+table);
        Assert.Equal("空输入",Assert.Single(fenced!).Scenario);
        Assert.Null(SkillLinkage.ExtractAcceptanceTable("```\n**怎么算做对**\n"+table+"\n```"));
        // More rows than the cap are cut and reported as cut.
        var many="**怎么算做对**\n| 情形 | 应当 |\n| --- | --- |\n"+string.Join("\n",Enumerable.Range(1,25).Select(i=>$"| 情形{i} | 应当{i} |"));
        var rows=SkillLinkage.ExtractAcceptanceTable(many,out var truncated);
        Assert.Equal(SkillLinkage.MaxRows,rows!.Length);
        Assert.True(truncated);
    }
}
