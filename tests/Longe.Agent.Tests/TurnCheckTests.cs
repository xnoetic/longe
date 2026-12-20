using System.Text.Json;
using Xunit;

namespace Longe.Agent.Tests;

// T-94..T-97, #151. Deterministic runtime turn check summaries from the journal.
public sealed class TurnCheckTests
{
    private static Conversation MakeLog(Action<Action<Note>> populate)
    {
        var s = new Conversation(Wire.Id());
        void Add(Note n) => s.Apply(new Entry(s.Seq + 1, DateTimeOffset.UnixEpoch.AddSeconds(s.Seq + 1), n), Wire.Id());
        Add(new("created"));
        populate(Add);
        return s;
    }

    [Fact]
    public void PureChatAndLiupeiTurnsAreExcluded()
    {
        var s = MakeLog(Add =>
        {
            var chatTask = Wire.Id();
            Add(new("accepted", "普通问答", chatTask, JobState.Accepted, Request: Wire.Id()));
            Add(new("running", Task: chatTask, Phase: JobState.Running));
            Add(new("answer", "直接回答", chatTask, JobState.Completed));

            var liupeiTask = Wire.Id();
            Add(new("accepted", "六辔任务", liupeiTask, JobState.Accepted, Request: Wire.Id(), Executor: "liupei"));
            Add(new("running", Task: liupeiTask, Phase: JobState.Running));
            Add(new("tool", "读取 doc.md", liupeiTask, Step: "1/1/a1/0/c1", Code: ProjectTools.ReadFile));
            Add(new("toolStarted", Task: liupeiTask, Step: "1/1/a1/0/c1"));
            Add(new("toolResult", "10 行", liupeiTask, Step: "1/1/a1/0/c1"));
            Add(new("answer", "六辔交付卡", liupeiTask, JobState.Completed));
        });

        Assert.Empty(TurnCheck.Project(s));
    }

    [Fact]
    public void OrphanedTurnNeverReportsAnUnfinishedCommandAsExitZero()
    {
        // The host stopped mid-command and nothing has reconciled the journal yet.
        var s = MakeLog(Add =>
        {
            var t = Wire.Id();
            Add(new("accepted", "改代码并运行测试", t, JobState.Accepted, Request: Wire.Id()));
            Add(new("running", Task: t, Phase: JobState.Running));
            Add(new("tool", "修改 src/a.cs", t, Step: "1/1/a1/0/c1", Code: ProjectTools.Edit));
            Add(new("toolStarted", Task: t, Step: "1/1/a1/0/c1"));
            Add(new("toolResult", "+4 −1", t, Step: "1/1/a1/0/c1"));
            Add(new("tool", "运行 dotnet test", t, Step: "2/1/a2/0/c2", Code: ProjectTools.Run));
            Add(new("toolStarted", Task: t, Step: "2/1/a2/0/c2"));
        });

        var card = Assert.Single(TurnCheck.Project(s, orphan: true));
        Assert.Equal("post_write_failed", card.StatusKind);
        Assert.Equal("danger", card.StatusTone);
        var command = Assert.Single(card.Commands);
        Assert.True(command.Interrupted);
        Assert.Null(command.ExitCode);
        Assert.Contains(card.FailedTools, f => f.Detail == "结果未知");
    }

    [Fact]
    public void OrphanedWriteWithUnknownOutcomeIsNotCalledReadOnly()
    {
        var s = MakeLog(Add =>
        {
            var t = Wire.Id();
            Add(new("accepted", "改代码", t, JobState.Accepted, Request: Wire.Id()));
            Add(new("running", Task: t, Phase: JobState.Running));
            Add(new("tool", "读取 src/a.cs", t, Step: "1/1/a1/0/c1", Code: ProjectTools.ReadFile));
            Add(new("toolStarted", Task: t, Step: "1/1/a1/0/c1"));
            Add(new("toolResult", "10 行", t, Step: "1/1/a1/0/c1"));
            Add(new("tool", "写入 src/a.cs", t, Step: "2/1/a2/0/c2", Code: ProjectTools.WriteFile));
            Add(new("toolStarted", Task: t, Step: "2/1/a2/0/c2"));
        });

        var card = Assert.Single(TurnCheck.Project(s, orphan: true));
        Assert.Equal("写入结果未知 1 项", card.ChangeLabel);
    }

    [Fact]
    public void Priority1_PostWriteCommandFailed_IsDanger()
    {
        var s = MakeLog(Add =>
        {
            var t = Wire.Id();
            Add(new("accepted", "改代码并运行测试", t, JobState.Accepted, Request: Wire.Id()));
            Add(new("running", Task: t, Phase: JobState.Running));
            Add(new("tool", "修改 src/a.cs", t, Step: "1/1/a1/0/c1", Code: ProjectTools.Edit));
            Add(new("toolStarted", Task: t, Step: "1/1/a1/0/c1"));
            Add(new("toolResult", "+4 −1", t, Step: "1/1/a1/0/c1"));
            Add(new("tool", "运行 dotnet test", t, Step: "2/1/a2/0/c2", Code: ProjectTools.Run));
            Add(new("toolStarted", Task: t, Step: "2/1/a2/0/c2"));
            Add(new("toolResult", "退出码 1 · 1.2 秒", t, Step: "2/1/a2/0/c2", Code: "TOOL_FAILED"));
            Add(new("answer", "模型声称已全部通过", t, JobState.Completed));
        });

        var card = Assert.Single(TurnCheck.Project(s));
        Assert.Equal("改 1 文件 +4 −1", card.ChangeLabel);
        Assert.Equal("post_write_failed", card.StatusKind);
        Assert.Equal("danger", card.StatusTone);
        Assert.Equal("改后命令失败 · 1 项", card.StatusLabel);
        Assert.Single(card.Files);
        Assert.Single(card.Commands);
        Assert.True(card.Commands[0].AfterLastWrite);
        Assert.Single(card.FailedTools);
    }

    [Fact]
    public void Priority2_TestThenEditWithoutRetest_ShowsUnverifiedWarningWithStepAndPath()
    {
        var s = MakeLog(Add =>
        {
            var t = Wire.Id();
            Add(new("accepted", "先跑测试再改文件", t, JobState.Accepted, Request: Wire.Id()));
            Add(new("running", Task: t, Phase: JobState.Running));
            Add(new("tool", "运行 dotnet test", t, Step: "1/1/a1/0/c1", Code: ProjectTools.Run));
            Add(new("toolStarted", Task: t, Step: "1/1/a1/0/c1"));
            Add(new("toolResult", "退出码 0 · 0.8 秒", t, Step: "1/1/a1/0/c1"));
            Add(new("tool", "写入 src/new.cs", t, Step: "3/1/a3/0/c2", Code: ProjectTools.WriteFile));
            Add(new("toolStarted", Task: t, Step: "3/1/a3/0/c2"));
            Add(new("toolResult", "新建 +12 −0", t, Step: "3/1/a3/0/c2"));
            Add(new("answer", "已完成。", t, JobState.Completed));
        });

        var card = Assert.Single(TurnCheck.Project(s));
        Assert.Equal("改 1 文件 +12 −0", card.ChangeLabel);
        Assert.Equal("unverified_after_write", card.StatusKind);
        Assert.Equal("warning", card.StatusTone);
        Assert.Equal("改后未运行命令", card.StatusLabel);
        Assert.Equal(3, card.LastWriteStep);
        Assert.Equal("src/new.cs", card.LastWritePath);
        Assert.True(card.Files[0].Created);
        Assert.False(card.Commands[0].AfterLastWrite);
        Assert.True(card.HasCommandWarning);
    }

    [Fact]
    public void Priority3_RedThenEditThenExitZero_IsNeutralNeverGreenAndKeepsHistoricalFailure()
    {
        var s = MakeLog(Add =>
        {
            var t = Wire.Id();
            Add(new("accepted", "先红后修再变零", t, JobState.Accepted, Request: Wire.Id()));
            Add(new("running", Task: t, Phase: JobState.Running));
            // Step 1: initial failing test before edit
            Add(new("tool", "运行 dotnet test", t, Step: "1/1/a1/0/c1", Code: ProjectTools.Run));
            Add(new("toolStarted", Task: t, Step: "1/1/a1/0/c1"));
            Add(new("toolResult", "退出码 1 · 1.5 秒", t, Step: "1/1/a1/0/c1", Code: "TOOL_FAILED"));
            // Step 2: fix file
            Add(new("tool", "修改 src/fix.cs", t, Step: "2/1/a2/0/c2", Code: ProjectTools.Edit));
            Add(new("toolStarted", Task: t, Step: "2/1/a2/0/c2"));
            Add(new("toolResult", "+2 −2", t, Step: "2/1/a2/0/c2"));
            // Step 3: post-write command exits 0
            Add(new("tool", "运行 dotnet test", t, Step: "3/1/a3/0/c3", Code: ProjectTools.Run));
            Add(new("toolStarted", Task: t, Step: "3/1/a3/0/c3"));
            Add(new("toolResult", "退出码 0 · 0.9 秒", t, Step: "3/1/a3/0/c3"));
            Add(new("answer", "修好了。", t, JobState.Completed));
        });

        var card = Assert.Single(TurnCheck.Project(s));
        Assert.Equal("post_write_zero", card.StatusKind);
        Assert.Equal("neutral", card.StatusTone);
        Assert.Equal("改后运行过 1 条命令，均退出 0", card.StatusLabel);
        Assert.DoesNotContain("通过", card.StatusLabel);
        // Historical pre-write failure stays recorded in anomalies without turning the top pill red.
        var historical = Assert.Single(card.FailedTools);
        Assert.Equal("运行 dotnet test", historical.Text);
        Assert.Equal(2, card.Commands.Length);
        Assert.False(card.Commands[0].AfterLastWrite);
        Assert.True(card.Commands[1].AfterLastWrite);
    }

    [Fact]
    public void Priority4And5And6_CommandOnlyAndReadOnlyBranches()
    {
        var s = MakeLog(Add =>
        {
            // Turn 1: Priority 4 (no writes, command failed)
            var t1 = Wire.Id();
            Add(new("accepted", "只跑失败命令", t1, JobState.Accepted, Request: Wire.Id()));
            Add(new("running", Task: t1, Phase: JobState.Running));
            Add(new("tool", "运行 make check", t1, Step: "1/1/a1/0/c1", Code: ProjectTools.Run));
            Add(new("toolStarted", Task: t1, Step: "1/1/a1/0/c1"));
            Add(new("toolResult", "超过 10 秒，已结束 · 10 秒", t1, Step: "1/1/a1/0/c1", Code: "TOOL_FAILED"));
            Add(new("answer", "超时了。", t1, JobState.Completed));

            // Turn 2: Priority 5 (no writes, commands exit 0)
            var t2 = Wire.Id();
            Add(new("accepted", "只跑成功命令", t2, JobState.Accepted, Request: Wire.Id()));
            Add(new("running", Task: t2, Phase: JobState.Running));
            Add(new("tool", "运行 git status", t2, Step: "1/1/a1/0/c1", Code: ProjectTools.Run));
            Add(new("toolStarted", Task: t2, Step: "1/1/a1/0/c1"));
            Add(new("toolResult", "退出码 0 · 0.1 秒", t2, Step: "1/1/a1/0/c1"));
            Add(new("answer", "干净。", t2, JobState.Completed));

            // Turn 3: Priority 6 (read-only tools only)
            var t3 = Wire.Id();
            Add(new("accepted", "只读排查", t3, JobState.Accepted, Request: Wire.Id()));
            Add(new("running", Task: t3, Phase: JobState.Running));
            Add(new("tool", "查找 *.cs", t3, Step: "1/1/a1/0/c1", Code: ProjectTools.Find));
            Add(new("toolStarted", Task: t3, Step: "1/1/a1/0/c1"));
            Add(new("toolResult", "找到 3 个", t3, Step: "1/1/a1/0/c1"));
            Add(new("tool", "读取 README.md", t3, Step: "1/1/a1/1/c2", Code: ProjectTools.ReadFile));
            Add(new("toolStarted", Task: t3, Step: "1/1/a1/1/c2"));
            Add(new("toolResult", "20 行", t3, Step: "1/1/a1/1/c2"));
            Add(new("answer", "看完了。", t3, JobState.Completed));
        });

        var cards = TurnCheck.Project(s);
        Assert.Equal(3, cards.Length);

        Assert.Equal("仅运行命令", cards[0].ChangeLabel);
        Assert.Equal("command_failed", cards[0].StatusKind);
        Assert.Equal("danger", cards[0].StatusTone);
        Assert.Equal("命令失败 · 1 项", cards[0].StatusLabel);
        Assert.True(cards[0].Commands[0].TimedOut);

        Assert.Equal("仅运行命令", cards[1].ChangeLabel);
        Assert.Equal("command_zero", cards[1].StatusKind);
        Assert.Equal("neutral", cards[1].StatusTone);
        Assert.Equal("运行过 1 条命令，均退出 0", cards[1].StatusLabel);
        Assert.DoesNotContain("通过", cards[1].StatusLabel);

        Assert.Equal("只读 2 次", cards[2].ChangeLabel);
        Assert.Equal("read_only", cards[2].StatusKind);
        Assert.Equal("none", cards[2].StatusTone);
        Assert.Equal("", cards[2].StatusLabel);
    }

    [Fact]
    public void DeniedActionsAndIncompleteTodosAreCountedWithoutDoubleCountingFailures()
    {
        var s = MakeLog(Add =>
        {
            var t = Wire.Id();
            Add(new("accepted", "带拒绝和未完待办", t, JobState.Accepted, Request: Wire.Id()));
            Add(new("running", Task: t, Phase: JobState.Running));
            Add(new("tool", "待办 1/3", t, Step: "1/1/a1/0/c0",
                Todos: [new("读代码", "completed"), new("写补丁", "in_progress"), new("补测试", "pending"), new("废案", "cancelled")]));
            Add(new("toolResult", "待办 1/3", t, Step: "1/1/a1/0/c0"));
            Add(new("tool", "运行 rm -rf tmp", t, Step: "2/1/a2/0/c1", Code: ProjectTools.Run));
            Add(new("actionDenied", "已拒绝：运行 rm -rf tmp", t));
            Add(new("toolResult", "用户已拒绝，未执行", t, Step: "2/1/a2/0/c1", Code: "TOOL_FAILED"));
            Add(new("stopped", "已停止", t, JobState.Stopped));
        });

        var card = Assert.Single(TurnCheck.Project(s));
        Assert.Empty(card.FailedTools);
        var denied = Assert.Single(card.DeniedActions);
        Assert.Equal("2/1/a2/0/c1", denied.StepKey);
        Assert.Equal(2, card.IncompleteTodoCount);
        Assert.Equal(["写补丁", "补测试"], card.IncompleteTodos);
        Assert.Empty(card.Commands);
    }
}
