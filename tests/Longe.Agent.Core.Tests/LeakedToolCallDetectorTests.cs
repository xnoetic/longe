// Upstream provenance & license notice (#276, #281):
// Test vectors covering DeepSeek V4 DSML, DeepSeek V3/R1 raw special tokens, Qwen <tool_call>,
// and split-reasoning <tool_call> leaks adapted from yetone/alma at commit
// 5e3ffa4251efebffe32a1e52a1af7836df50fbcd (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/dsml-tool-calls.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/hermes-split-tool-calls.ts

using System.Text;
using Longe.Agent.Core;

namespace Longe.Agent.Core.Tests;

// R-3, #276 Step 1. Vector & streaming tests for LeakedToolCallDetector / LeakedToolCallStreamFilter.
public sealed class LeakedToolCallDetectorTests
{
    private static readonly string[] Offered = ["read_file", "edit_file", "write_file", "run_command", "read_material"];

    private static (string Displayed, LeakedToolCallMatch? Leak) StreamByChunks(
        string[] chunks,
        IReadOnlyCollection<string>? offered = null,
        string? reasoning = null)
    {
        var filter = new LeakedToolCallStreamFilter(offered ?? Offered);
        if (reasoning != null)
            filter.UpdateReasoningContext(reasoning);
        var shown = new StringBuilder();
        foreach (var c in chunks)
            filter.Feed(c, s => shown.Append(s));
        filter.Complete(s => shown.Append(s));
        return (shown.ToString(), filter.DetectedLeak);
    }

    private static string[] SplitBySize(string text, int size)
    {
        var list = new List<string>();
        for (var i = 0; i < text.Length; i += size)
            list.Add(text.Substring(i, Math.Min(size, text.Length - i)));
        return [.. list];
    }

    [Theory]
    [InlineData(
        "alma/5e3ffa42: DSML calls + full-width bars + double quotes",
        "<｜DSML｜ calls>\n<｜DSML｜ invoke name=\"read_file\">\n<｜DSML｜ parameter name=\"path\" string=\"true\">README.md</｜DSML｜ parameter>\n</｜DSML｜ invoke>\n</｜DSML｜ calls>",
        LeakedToolCallFormat.DeepSeekDsml,
        "read_file")]
    [InlineData(
        "alma/5e3ffa42: DSML function_calls + double full-width bars",
        "<｜｜DSML｜｜ function_calls><｜｜DSML｜｜ invoke name=\"edit_file\"><｜｜DSML｜｜ parameter name=\"path\">a.cs</｜｜DSML｜｜ parameter></｜｜DSML｜｜ invoke></｜｜DSML｜｜ function_calls>",
        LeakedToolCallFormat.DeepSeekDsml,
        "edit_file")]
    [InlineData(
        "alma/5e3ffa42: DSML bare invoke + single quotes + ASCII bars with spaces",
        "< | DSML | invoke name='run_command' >< | DSML | parameter name='command'>dotnet test</ | DSML | parameter></ | DSML | invoke>",
        LeakedToolCallFormat.DeepSeekDsml,
        "run_command")]
    [InlineData(
        "alma/5e3ffa42: DSML full-width angle brackets",
        "＜｜DSML｜ invoke name=\"read_file\"＞＜｜DSML｜ parameter name=\"path\"＞a.txt＜/｜DSML｜ parameter＞＜/｜DSML｜ invoke＞",
        LeakedToolCallFormat.DeepSeekDsml,
        "read_file")]
    [InlineData(
        "longe/#276: DSML unclosed invoke at EOF with parameter tag",
        "<｜DSML｜ invoke name=\"read_file\">\n<｜DSML｜ parameter name=\"path\">README.md</｜DSML｜ parameter>",
        LeakedToolCallFormat.DeepSeekDsml,
        "read_file")]
    [InlineData(
        "alma/5e3ffa42: DeepSeek V3/R1 raw special tokens with full-width bars & block underscore",
        "<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>run_command\n```json\n{\"command\":\"ls\"}\n```<｜tool▁call▁end｜><｜tool▁calls▁end｜>",
        LeakedToolCallFormat.DeepSeekRawToken,
        "run_command")]
    [InlineData(
        "longe/#276: DeepSeek V3/R1 ASCII bars & underscores",
        "<|tool_calls_begin|><|tool_call_begin|>function<|tool_sep|>read_file\n{\"path\":\"README.md\"}<|tool_call_end|><|tool_calls_end|>",
        LeakedToolCallFormat.DeepSeekRawToken,
        "read_file")]
    [InlineData(
        "longe/#276: DeepSeek single call token without outer calls wrapper or function word",
        "＜｜tool▁call▁begin｜＞＜｜tool▁sep｜＞edit_file\n{\"path\":\"a.cs\"}＜｜tool▁call▁end｜＞",
        LeakedToolCallFormat.DeepSeekRawToken,
        "edit_file")]
    [InlineData(
        "alma/5e3ffa42: Qwen JSON tool_call",
        "<tool_call>{\"name\": \"read_file\", \"arguments\": {\"path\": \"README.md\"}}</tool_call>",
        LeakedToolCallFormat.QwenToolCall,
        "read_file")]
    [InlineData(
        "longe/#276: Qwen JSON fenced tool_call with full-width brackets",
        "＜tool_call＞\n```json\n{\"name\": \"write_file\", \"arguments\": {\"path\": \"x.txt\", \"content\": \"hi\"}}\n```\n＜/tool_call＞",
        LeakedToolCallFormat.QwenToolCall,
        "write_file")]
    [InlineData(
        "alma/5e3ffa42: Qwen3-Coder XML function= form",
        "<tool_call>\n<function=run_command>\n<parameter=command>\nls -la\n</parameter>\n</function>\n</tool_call>",
        LeakedToolCallFormat.QwenToolCall,
        "run_command")]
    [InlineData(
        "alma/5e3ffa42: Qwen3-Coder XML function name single-quoted",
        "<tool_call><function name='edit_file'><parameter name='path'>a.cs</parameter></function></tool_call>",
        LeakedToolCallFormat.QwenToolCall,
        "edit_file")]
    [InlineData(
        "alma/5e3ffa42: Qwen attribute-form tool_call",
        "<tool_call name=\"read_file\" arguments={\"path\":\"a.cs\"}></tool_call>",
        LeakedToolCallFormat.QwenToolCall,
        "read_file")]
    [InlineData(
        "longe/#276: Qwen self-closing attribute-form tool_call with single quotes",
        "<tool_call name='read_material' arguments={'materialId':'m1'} />",
        LeakedToolCallFormat.QwenToolCall,
        "read_material")]
    [InlineData(
        "longe/#276: Qwen JSON with malformed arguments still detected by tool name only",
        "<tool_call>{\"name\": \"read_file\", \"arguments\": {\"path\": \"unterminated</tool_call>",
        LeakedToolCallFormat.QwenToolCall,
        "read_file")]
    public void DetectsAllThreeLeakFormatsAndWithholdsMarkup(
        string sourceNote,
        string leakedBlock,
        LeakedToolCallFormat expectedFormat,
        string expectedTool)
    {
        _ = sourceNote;
        var prefix = "先查看一下文件。\n";
        var full = prefix + leakedBlock;

        var oneShot = LeakedToolCallDetector.Detect(full, Offered);
        Assert.NotNull(oneShot);
        Assert.Equal(expectedFormat, oneShot.Format);
        Assert.Contains(expectedTool, oneShot.ToolNames);

        // Stream 1 char at a time to stress cross-chunk opener & closer assembly.
        var (displayed, streamed) = StreamByChunks(SplitBySize(full, 1));
        Assert.NotNull(streamed);
        Assert.Equal(expectedFormat, streamed.Format);
        Assert.Contains(expectedTool, streamed.ToolNames);
        Assert.Equal(prefix, displayed);
        Assert.DoesNotContain("DSML", displayed);
        Assert.DoesNotContain("tool_call", displayed);
        Assert.DoesNotContain("tool▁call", displayed);
    }

    [Fact]
    public void CrossChunkOpenerSplitBoundariesAreHeldAndWithheld()
    {
        var cases = new[]
        {
            new[] { "前文", "<｜DS", "ML｜ ", "invoke name=\"read_file\">", "<｜DSML｜ parameter name=\"path\">a</｜DSML｜ parameter>", "</｜DS", "ML｜ invoke>" },
            new[] { "前文", "<｜tool", "▁calls▁", "begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>run_command\n{}", "<｜tool▁call▁end｜><｜tool▁calls▁end｜>" },
            new[] { "前文", "<tool_", "call>{\"name\":\"edit_file\",\"arguments\":{}}", "</tool_", "call>" },
        };

        foreach (var chunks in cases)
        {
            var (displayed, leak) = StreamByChunks(chunks);
            Assert.NotNull(leak);
            Assert.Equal("前文", displayed);
        }
    }

    [Theory]
    [InlineData(
        "Unknown tool in DSML block",
        "说明：<｜DSML｜ invoke name=\"Bash\"><｜DSML｜ parameter name=\"command\">ls</｜DSML｜ parameter></｜DSML｜ invoke> 结束。")]
    [InlineData(
        "Unknown tool in DeepSeek raw tokens",
        "<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>Bash\n{\"command\":\"ls\"}<｜tool▁call▁end｜><｜tool▁calls▁end｜>")]
    [InlineData(
        "Unknown tool in Qwen JSON tool_call",
        "<tool_call>{\"name\": \"nonexistent_tool\", \"arguments\": {\"x\": 1}}</tool_call>")]
    [InlineData(
        "Unknown tool in Qwen XML tool_call",
        "<tool_call><function=Bash><parameter=command>ls</parameter></function></tool_call>")]
    [InlineData(
        "Prose discussing DSML syntax with offered tool name as bare opening tag",
        "DeepSeek V4 的格式是以 <｜DSML｜ invoke name=\"read_file\"> 开头表示调用工具。")]
    [InlineData(
        "Prose discussing DeepSeek raw special token names",
        "DeepSeek V3/R1 泄漏的特殊标记包括 <｜tool▁calls▁begin｜> 与 <｜tool▁calls▁end｜>。")]
    [InlineData(
        "Prose discussing Qwen tool_call tag syntax",
        "Qwen 模型有时会输出 <tool_call> 和 </tool_call> 包装调用。")]
    [InlineData(
        "Prose with normal HTML and comparisons",
        "条件为 a < b && c > d，页面节点是 <div class=\"card\">ok</div>。")]
    [InlineData(
        "Prose with broken opener prefix",
        "注意这里有个 <｜DS 不是完整标记，后面接着正常句子。")]
    public void ZeroFalsePositivesForUnknownToolsAndSyntaxProse(string caseName, string prose)
    {
        _ = caseName;
        Assert.Null(LeakedToolCallDetector.Detect(prose, Offered));

        var (displayed, leak) = StreamByChunks(SplitBySize(prose, 3));
        Assert.Null(leak);
        Assert.Equal(prose, displayed);
    }

    [Fact]
    public void EmptyOfferedCatalogPassesEverythingThroughImmediately()
    {
        var raw = "<tool_call>{\"name\":\"read_file\",\"arguments\":{}}</tool_call>";
        var (displayed, leak) = StreamByChunks([raw], offered: Array.Empty<string>());
        Assert.Null(leak);
        Assert.Equal(raw, displayed);
    }

    [Fact]
    public void HermesSplitReasoningToolCallWithholdsClosingTailForOfferedToolAndReleasesUnknown()
    {
        // alma/5e3ffa42 hermes-split-tool-calls.ts: reasoning opens <tool_call>, content closes it.
        var offeredReasoning = "先想一下……<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.cs\"";
        var (displayedLeak, leak) = StreamByChunks(["}}", "</tool_call>"], Offered, offeredReasoning);
        Assert.NotNull(leak);
        Assert.Equal(LeakedToolCallFormat.QwenToolCall, leak.Format);
        Assert.Equal(["read_file"], leak.ToolNames);
        Assert.Equal("", displayedLeak);

        // Unknown tool split across reasoning/content: release ONLY content, never leak reasoning.
        var unknownReasoning = "思考中 <tool_call>{\"name\":\"unknown_tool\",\"arguments\":{";
        var (displayedBenign, benignLeak) = StreamByChunks(["}}</tool_call> 后续说明"], Offered, unknownReasoning);
        Assert.Null(benignLeak);
        Assert.Equal("}}</tool_call> 后续说明", displayedBenign);
        Assert.DoesNotContain("思考中", displayedBenign);
    }

    [Fact]
    public void SyntheticProbe_ClosingTagInsideJsonStringDoesNotPrematurelySplitBlock()
    {
        var tricky = "前文<tool_call>{\"name\":\"write_file\",\"arguments\":{\"content\":\"literal </tool_call> inside\"}}</tool_call>";
        var (displayed, leak) = StreamByChunks(SplitBySize(tricky, 5));
        Assert.NotNull(leak);
        Assert.Equal(["write_file"], leak.ToolNames);
        Assert.Equal("前文", displayed);
    }

    [Fact]
    public void SyntheticProbe_UnknownBlockFollowedByOfferedLeakReleasesOnlyBenignBlock()
    {
        var benign = "<tool_call>{\"name\":\"Bash\",\"arguments\":{}}</tool_call>";
        var bad = "<tool_call>{\"name\":\"read_file\",\"arguments\":{}}</tool_call>";
        var (displayed, leak) = StreamByChunks(SplitBySize("说明 " + benign + "\n" + bad, 4));
        Assert.NotNull(leak);
        Assert.Equal(["read_file"], leak.ToolNames);
        Assert.Equal("说明 " + benign + "\n", displayed);
    }

    [Fact]
    public void SyntheticProbe_Step1MatchTypeExposesNoArgumentsOrExecutionPayloadAndSummaryHasNoRawMarkup()
    {
        var props = typeof(LeakedToolCallMatch).GetProperties().Select(p => p.Name).ToArray();
        Assert.DoesNotContain(props, n => n.Contains("Arg", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(props, n => n.Contains("Input", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(props, n => n.Contains("Param", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(props, n => n.Contains("Payload", StringComparison.OrdinalIgnoreCase));

        var leak = LeakedToolCallDetector.Detect(
            "<｜DSML｜ invoke name=\"read_file\"><｜DSML｜ parameter name=\"path\">secret.txt</｜DSML｜ parameter></｜DSML｜ invoke>",
            Offered);
        Assert.NotNull(leak);
        var summary = LeakedToolCallDetector.FormatLogSummary(leak);
        Assert.Contains("read_file", summary);
        Assert.DoesNotContain("<｜DSML｜", summary);
        Assert.DoesNotContain("secret.txt", summary);
    }
}
