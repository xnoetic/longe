using Longe.Agent;

namespace Longe.Agent.Tests;

// R-54, S-89 (#231). Dual-budget replay (25% token share + UTF-8 bytes) for LocalAgents.Prompt and ACP rebuilds.
public sealed class AcpReplayBudgetTests
{
    private static Turn MakeTurn(params Line[] messages) =>
        new(Wire.Id(), Wire.Id(), "1/1/" + Wire.Id(), Stage.Answer, "", messages, [], null, []);

    [Fact]
    public void R54_Token25PercentBudget_DropsOldestUserGroupsAndKeepsLatestVerbatim()
    {
        var opts = new AcpReplayBudgetOptions(ContextWindowTokens: 1000, HistoryTokenShare: 0.25, MaxUtf8Bytes: 128 * 1024);
        Assert.Equal(250, opts.TokenBudget);

        var old1 = new string('甲', 180);
        var old2 = new string('乙', 180);
        var latest = "最新问题：请确认边界条件";
        var result = AcpReplayBudget.Fit(
            AcpReplayBudget.LocalAgentHeader,
            [
                new("user", old1),
                new("assistant", "旧答复一"),
                new("user", old2),
                new("assistant", "旧答复二"),
                new("user", latest)
            ],
            opts);

        Assert.True(result.DroppedUserGroups >= 1);
        Assert.True(result.EstimatedTokens <= opts.TokenBudget);
        Assert.Contains(latest, result.Prompt);
        Assert.DoesNotContain(old1, result.Prompt);
    }

    [Fact]
    public void R54_Utf8ByteBudget_DeductsSystemPromptWithFloor_AndNeverTruncatesLatestQuestion()
    {
        var opts = new AcpReplayBudgetOptions(
            ContextWindowTokens: 200_000,
            HistoryTokenShare: 0.25,
            MaxUtf8Bytes: 2048,
            MinHistoryFloorBytes: 256);

        var bigOld = new string('历', 1000); // ~3000 UTF-8 bytes
        var latest = "最新提问-完整保留-MARKER-END";
        var result = AcpReplayBudget.Fit(
            AcpReplayBudget.LocalAgentHeader,
            [
                new("user", bigOld),
                new("assistant", "回复"),
                new("user", latest)
            ],
            opts,
            systemPromptReserveBytes: 1900);

        // Floor kicks in even when system prompt almost consumes MaxUtf8Bytes.
        Assert.Equal(256, result.HistoryByteBudget);
        Assert.True(result.DroppedUserGroups >= 1);
        Assert.EndsWith("用户这次说：\n" + latest + "\n", result.Prompt);
    }

    [Fact]
    public void R54_TrimsOldOversizedToolOutputBeforeDroppingUserGroups_AndKeepsToolPairsIntact()
    {
        var opts = new AcpReplayBudgetOptions(
            ContextWindowTokens: 20_000,
            HistoryTokenShare: 0.25,
            MaxUtf8Bytes: 6 * 1024,
            MinHistoryFloorBytes: 1024,
            MaxToolOutputBytes: 1024,
            ClippedToolOutputBytes: 512);

        var call = new ToolCall("call_1", "read_file", "{\"path\":\"a.txt\"}");
        var hugeToolOutput = new string('X', 8000);
        var result = AcpReplayBudget.Fit(
            "",
            [
                new("user", "请读文件"),
                new("assistant", "我来读", Calls: [call]),
                new("tool", hugeToolOutput, Correlation: "call_1"),
                new("assistant", "读完了"),
                new("user", "下一步怎么办")
            ],
            opts,
            includeHeaderInPrompt: false);

        Assert.True(result.TrimmedToolOutputs >= 1);
        Assert.Equal(0, result.DroppedUserGroups);
        Assert.Contains("已裁剪旧工具输出", result.Prompt);
        Assert.Contains("下一步怎么办", result.Prompt);
        // Verify tool call and its correlated result remain paired in kept messages.
        Assert.Contains(result.KeptMessages, m => m.Calls?.Any(c => c.Id == "call_1") == true);
        Assert.Contains(result.KeptMessages, m => m.Role == "tool" && m.Correlation == "call_1");
    }

    [Fact]
    public void R54_WhenStillOverBudget_DropsWholeToolPairGroupWithoutTearing()
    {
        var opts = new AcpReplayBudgetOptions(
            ContextWindowTokens: 400,
            HistoryTokenShare: 0.25,
            MaxUtf8Bytes: 1200,
            MinHistoryFloorBytes: 256,
            MaxToolOutputBytes: 512,
            ClippedToolOutputBytes: 256);

        var call = new ToolCall("c_pair", "run_command", "{\"cmd\":\"ls\"}");
        var result = AcpReplayBudget.Fit(
            "",
            [
                new("user", "第一轮问题 " + new string('A', 200)),
                new("assistant", "调用工具", Calls: [call]),
                new("tool", new string('T', 2000), Correlation: "c_pair"),
                new("assistant", "总结 " + new string('B', 200)),
                new("user", "第二轮最新问题")
            ],
            opts,
            includeHeaderInPrompt: false);

        var hasCall = result.KeptMessages.Any(m => m.Calls?.Any(c => c.Id == "c_pair") == true);
        var hasResult = result.KeptMessages.Any(m => m.Role == "tool" && m.Correlation == "c_pair");
        Assert.Equal(hasCall, hasResult);
        Assert.False(hasCall);
        Assert.Contains("第二轮最新问题", result.Prompt);
    }

    [Fact]
    public void R54_BuildFromAuthorized_ExcludesRevokeColdReviewAndErasedAttachments()
    {
        var conv = new Conversation(Wire.Id());
        var now = DateTimeOffset.UtcNow;
        void Add(Note note)
        {
            var entry = new Entry(conv.Seq + 1, now, note);
            conv.Apply(entry, Wire.Hash(BitConverter.GetBytes(entry.Seq)));
        }

        Add(new Note("created", "测试会话", Model: "local"));
        Add(new Note("accepted", "撤权前机密 SECRET-REVOKED-123", Task: Wire.Id(), Phase: JobState.Accepted, Request: Wire.Id()));
        Add(new Note("answer", "撤权前答复 SECRET-REVOKED-456"));
        Add(new Note("revoke", "撤权"));
        Add(new Note("accepted", "撤权后正常提问 NORMAL-OK", Task: Wire.Id(), Phase: JobState.Accepted, Request: Wire.Id()));
        Add(new Note("coldReview", "冷复核内容 SECRET-COLD-REVIEW"));
        Add(new Note("coldReviewTriage", "冷复核消项 SECRET-TRIAGE"));
        Add(new Note("deviation", "偏离归因 SECRET-DEVIATION"));
        var erasedStamp = new AttachmentStamp("att_erased_1", "secret.txt", Attachments.Text, 128, "sha256:erased");
        Add(new Note("accepted", "带有已擦除附件的消息", Task: Wire.Id(), Phase: JobState.Accepted, Request: Wire.Id(), Attachments: [erasedStamp]));

        var replay = AcpReplayBudget.BuildFromAuthorized(
            conv,
            from: 0,
            handoff: [],
            AcpReplayBudget.LocalAgentHeader,
            "最新提问",
            isErased: id => id == "att_erased_1");

        Assert.DoesNotContain("SECRET-REVOKED-123", replay.Prompt);
        Assert.DoesNotContain("SECRET-REVOKED-456", replay.Prompt);
        Assert.DoesNotContain("SECRET-COLD-REVIEW", replay.Prompt);
        Assert.DoesNotContain("SECRET-TRIAGE", replay.Prompt);
        Assert.DoesNotContain("SECRET-DEVIATION", replay.Prompt);
        Assert.Contains("NORMAL-OK", replay.Prompt);
        Assert.Contains("最新提问", replay.Prompt);

        // Direct attachment erasure byte stripping check.
        var secretBytes = "SECRET-ERASED-ATTACHMENT-BYTES"u8.ToArray();
        var direct = AcpReplayBudget.Fit(
            "",
            [new("user", "附件消息", Files: [new(erasedStamp, secretBytes)]), new("user", "最新提问")],
            isErased: id => id == "att_erased_1",
            includeHeaderInPrompt: false);
        Assert.Equal(1, direct.ExcludedErasedAttachments);
        Assert.DoesNotContain("SECRET-ERASED-ATTACHMENT-BYTES", direct.Prompt);
        Assert.Contains("已由用户删除", direct.Prompt);
    }

    [Fact]
    public void R54_LocalAgentsPrompt_UsesDualBudgetAndNeverChopsLatestQuestion()
    {
        var oversizedOld = new string('超', 70_000); // > 200 KB UTF-8
        var latest = "用户最后一句绝对不能截断-FINAL-SENTINEL";
        var turn = MakeTurn(
            new("system", "系统规则"),
            new("user", oversizedOld),
            new("assistant", "旧回答"),
            new("user", latest));

        var prompt = LocalAgent.Prompt(turn);
        Assert.DoesNotContain("系统规则", prompt);
        Assert.DoesNotContain(oversizedOld, prompt);
        Assert.EndsWith("用户这次说：\n" + latest + "\n", prompt);
        Assert.True(Wire.Utf8.GetByteCount(prompt) <= 160 * 1024);
    }
}
