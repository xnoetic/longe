// Upstream provenance & license notice (#277, #281):
// Chinese/English announcement and exemption vectors adapted from yetone/alma at commit
// 5e3ffa4251efebffe32a1e52a1af7836df50fbcd (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/announced-next-step.ts

using Longe.Agent.Core;

namespace Longe.Agent.Core.Tests;

// R-3, T-94, #277 Tier A. Vectorized tests for AnnouncedNextStep.Detect.
public sealed class AnnouncedNextStepTests
{
    [Theory]
    [InlineData("alma/5e3ffa42", "同时我先排查 19 的 .bashrc 有没有拖慢启动的东西：", "stop", "排查 19 的 .bashrc 有没有拖慢启动的东西")]
    [InlineData("alma/5e3ffa42", "好的，我来看一下。", "stop", "看一下")]
    [InlineData("alma/5e3ffa42", "OK, let me check the logs.", "stop", "check the logs")]
    [InlineData("alma/5e3ffa42", "好嘞，我这就去核对 V89 的切断点，同时读取画布节点", "stop", "核对 V89 的切断点，同时读取画布节点")]
    [InlineData("longe/#277", "好的，我来看一下日志：", "stop", "看一下日志")]
    [InlineData("longe/#277", "让我先读取一下配置文件。", "end_turn", "读取一下配置文件")]
    [InlineData("longe/#277", "马上开始修复这个单测。", "stop", "修复这个单测")]
    [InlineData("longe/#277", "正在检查项目构建配置。", "stop", "检查项目构建配置")]
    [InlineData("longe/#277", "接下来我来核对 TaskDriver.cs 的逻辑。", "stop", "核对 TaskDriver.cs 的逻辑")]
    [InlineData("longe/#277", "I'll inspect the failing test now.", "stop", "inspect the failing test now")]
    [InlineData("longe/#277", "I'm going to update the documentation.", "end_turn", "update the documentation")]
    [InlineData("longe/#277", "I will run the build command.", "stop", "run the build command")]
    [InlineData("longe/#277", "Sure, let's verify the diff:", "stop", "verify the diff")]
    [InlineData("longe/#277", "刚才已经看过说明。\n接下来我去修改 notice.md。", "stop", "修改 notice.md")]
    [InlineData("longe/#277", "**好的，我来看一下日志：**", "stop", "看一下日志")]
    [InlineData("longe/#277", "我先检查一下配置是否生效。", "stop", "检查一下配置是否生效")]
    [InlineData("longe/#277", "Let me check if the tests pass.", "stop", "check if the tests pass")]
    public void PositiveAnnouncementVectorsAreDetectedWithSummary(
        string vectorSource,
        string text,
        string finishReason,
        string expectedSummarySubstring)
    {
        _ = vectorSource;
        var result = AnnouncedNextStep.Detect(text, hasCalls: false, finishReason: finishReason);
        Assert.True(result.Detected, $"Expected detection for [{vectorSource}]: {text}");
        Assert.NotNull(result.ActionSummary);
        Assert.Contains(expectedSummarySubstring, result.ActionSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BareHoldAnnouncementDetectedWithNullSummaryForFallbackWording()
    {
        // longe/#277: bare "稍等。" has no specific action -> UI uses natural fallback wording.
        var result = AnnouncedNextStep.Detect("稍等。", hasCalls: false, finishReason: "stop");
        Assert.True(result.Detected);
        Assert.Null(result.ActionSummary);
    }

    [Theory]
    [InlineData("alma/5e3ffa42: question mark CN", "需要我来看一下日志吗？")]
    [InlineData("alma/5e3ffa42: question mark EN", "Should I check the logs?")]
    [InlineData("longe/#277: question after announcement", "我这就去改这个文件，可以吗？")]
    [InlineData("alma/5e3ffa42: conditional CN 如果", "如果需要，我来改。")]
    [InlineData("longe/#277: conditional CN 如果你希望", "如果你希望，我来更新文档。")]
    [InlineData("longe/#277: conditional CN 需要的话", "需要的话，我这就去跑一遍测试。")]
    [InlineData("longe/#277: conditional CN 要不要", "要不要我来帮你修改这段代码。")]
    [InlineData("alma/5e3ffa42: conditional EN if you want", "If you want, I'll update the docs.")]
    [InlineData("longe/#277: conditional EN let me know if", "Let me know if you'd like me to edit the file.")]
    [InlineData("alma/5e3ffa42: sign-off CN 先到这", "我先到这。")]
    [InlineData("alma/5e3ffa42: sign-off CN 继续盯着", "我继续盯着。")]
    [InlineData("longe/#277: sign-off CN 好了先到这", "好了，我先到这。")]
    [InlineData("longe/#277: sign-off CN 好了已完成", "好了，所有改动已经完成。")]
    [InlineData("longe/#277: sign-off CN 以上就是", "以上就是全部排查结论。")]
    [InlineData("longe/#277: sign-off CN 以上就是+colon", "以上就是全部说明：")]
    [InlineData("longe/#277: sign-off EN all done", "All done, let me know if anything else comes up.")]
    [InlineData("longe/#277: ordinary factual answer CN", "已经核对完毕，没有发现异常。")]
    [InlineData("longe/#277: ordinary factual answer EN", "The root cause was an off-by-one bug in parser.cs.")]
    [InlineData("longe/#277: empty text", "   \n  ")]
    public void ExemptAndBenignVectorsAreNotDetected(string vectorSource, string text)
    {
        _ = vectorSource;
        var result = AnnouncedNextStep.Detect(text, hasCalls: false, finishReason: "stop");
        Assert.False(result.Detected, $"Expected exemption for [{vectorSource}]: {text}");
    }

    [Fact]
    public void TurnWithToolCallsIsNeverDetected()
    {
        var result = AnnouncedNextStep.Detect("好的，我来看一下日志：", hasCalls: true, finishReason: "stop");
        Assert.False(result.Detected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("length")]
    [InlineData("max_tokens")]
    [InlineData("tool_calls")]
    [InlineData("content_filter")]
    [InlineData("refusal")]
    [InlineData("error")]
    public void NonNormalFinishReasonsAreNeverDetected(string? finishReason)
    {
        var result = AnnouncedNextStep.Detect("好的，我来看一下日志：", hasCalls: false, finishReason: finishReason);
        Assert.False(result.Detected);
    }
}
