using System.Text;

namespace Longe.Skill.Library.Local.Tests;

// R-13, A-33. Only synthetic in-memory SKILL.md data, never the user's installed skills.
public sealed class SkillReviewAnalysisTests
{
    private const string Header = "---\nname: weekly\ndescription: Shorten a weekly report\n---\n";
    private static SkillReviewFacts Measure(string text) =>
        new SkillReviewAnalysis().Measure("fixture", text, SkillDocument.Parse(text), Encoding.UTF8.GetByteCount(text));

    [Theory]
    [InlineData("", 0)]
    [InlineData("Plan", 1)]
    [InlineData("Plans", 2)]
    [InlineData("每周计划", 4)]
    [InlineData("Plan 周报📄", 5)]
    public void Reports_document_size_including_mixed_scripts_and_single_supplementary_runes(string text, int tokens) =>
        Assert.Equal(tokens, Measure(text).EstimatedTokens);

    [Fact]
    public void Only_extra_copies_of_substantive_lines_count_as_repeated_tokens()
    {
        const string line = "列出每项任务的期限";
        var once = Measure(Header + line);
        var thrice = Measure(Header + line + "\n- " + line + "\n  " + line + "\n");
        Assert.True(once.EstimatedTokens > line.Length);
        Assert.Equal(2 * line.Length, thrice.RepeatedTokens);
        Assert.Contains("重复指令", thrice.Signals);
        Assert.True(thrice.RepeatedTokens < thrice.EstimatedTokens);
    }

    [Fact]
    public void Separators_short_labels_fenced_samples_and_tables_do_not_suggest_repetition()
    {
        const string sample = "# 这是一个标题标题标题\n-----\n说明\n~~~text\nTODO: 这是占位的例子不是指令\n~~~\n|这是一个表格表头示例|\n";
        var facts = Measure(Header + sample + sample);
        Assert.Equal(0, facts.RepeatedTokens);
        Assert.Empty(facts.Signals);
    }

    [Fact]
    public void Signals_describe_evidence_without_copying_source_or_assuming_long_means_wasteful()
    {
        var missing = Measure("TODO: private material");
        Assert.Contains("缺少说明", missing.Signals);
        Assert.Contains("缺少名称", missing.Signals);
        Assert.Contains("有占位内容", missing.Signals);
        Assert.DoesNotContain(missing.Signals, s => s.Contains("private"));
        Assert.Contains("正文为空", Measure(Header).Signals);
        Assert.Empty(Measure(Header + new string('文', 4096)).Signals);
        Assert.Contains("正文超出读取上限", Measure(Header + new string('文', 48000)).Signals);
    }
}
