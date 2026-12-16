using Longe.Novel.Export;
using Longe.Novel.Export.Local;
using Longe.Novel.Production;

namespace Longe.Novel.Export.Tests;

/// <summary>
/// #1120（写作模式收尾）：Markdown/TXT 导出的章标题规则——
/// 序号已在标题里就不再重复加前缀、正文首标题与章标题同义时去重、正文标题层级必须深于章标题。
/// </summary>
public sealed class NovelExportChapterHeadingTests : IAsyncLifetime
{
    private ExportFixture _fixture = null!;
    private NovelExportService _service = null!;
    private string _bookId = string.Empty;
    private readonly Dictionary<string, (string Title, string Text)> _stored = new(StringComparer.Ordinal);

    private NovelCaller Caller => _fixture.Caller;

    public async Task InitializeAsync()
    {
        _fixture = await ExportFixture.CreateAsync();
        _service = _fixture.CreateService();
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private async Task SeedAsync(params (string Title, string Text)[] chapters)
    {
        _bookId = await _fixture.SeedBookAsync("旧表进门", chapters: chapters);
        for (var index = 0; index < chapters.Length; index++)
        {
            _stored[$"chapter-{index + 1:D4}"] = chapters[index];
        }
    }

    private sealed record ExportOutput(string Markdown, string Txt, ExportReceipt MarkdownReceipt);

    private async Task<ExportOutput> ExportAsync(string requestId)
    {
        var snapshot = await _service.CreateSnapshotAsync($"completion-{requestId}", Caller, _bookId, "main", []);

        async Task<(string Content, ExportReceipt Receipt)> ReadAsync(string id, ExportFormat format)
        {
            var receipt = await _service.ExportAsync(
                Caller,
                new ExportRequest(
                    id, _bookId, "main", snapshot.SnapshotId, format,
                    new ExportOptions(AllowWorkingDraft: true)));
            await using var artifact = await _service.OpenArtifactAsync(Caller, _bookId, "main", id);
            using var reader = new StreamReader(artifact!.Content);
            return (await reader.ReadToEndAsync(), receipt);
        }

        var markdown = await ReadAsync($"{requestId}-md", ExportFormat.Markdown);
        var txt = await ReadAsync($"{requestId}-txt", ExportFormat.Txt);
        return new ExportOutput(markdown.Content, txt.Content, markdown.Receipt);
    }

    // ---- Markdown 解析辅助（只认本导出器自己的产物形状：锚点 + 二级章标题 + 目录） ----

    /// <summary>按 <c>&lt;a id="chapter-N"&gt;</c> 切出每章的行（不含锚点行）。</summary>
    private static List<List<string>> ChapterBlocks(string markdown)
    {
        var blocks = new List<List<string>>();
        List<string>? current = null;
        foreach (var line in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith("<a id=\"chapter-", StringComparison.Ordinal) &&
                line.EndsWith("></a>", StringComparison.Ordinal))
            {
                current = [];
                blocks.Add(current);
                continue;
            }

            current?.Add(line);
        }

        return blocks;
    }

    private static int HeadingLevel(string line)
    {
        var level = 0;
        while (level < line.Length && line[level] == '#')
        {
            level++;
        }

        if (level is 0 or > 6 || level >= line.Length || line[level] != ' ')
        {
            return 0;
        }

        return level;
    }

    /// <summary>目录条目文本（按出现顺序）。</summary>
    private static List<string> TocTexts(string markdown)
    {
        var texts = new List<string>();
        foreach (var line in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var close = line.IndexOf("](#chapter-", StringComparison.Ordinal);
            var open = line.IndexOf(". [", StringComparison.Ordinal);
            if (open < 0 || close < 0 || close < open)
            {
                continue;
            }

            texts.Add(line[(open + 3)..close]);
        }

        return texts;
    }

    /// <summary>
    /// 契约断言：每章恰好一条二级标题行（章标题），正文里的 ATX 标题都深于它（≥3 级、≤6 级），
    /// 目录条目文本与该章标题行一致，锚点编号与章节顺序一致。
    /// </summary>
    private static void AssertHeadingContract(string markdown, params string[] expectedHeadings)
    {
        var blocks = ChapterBlocks(markdown);
        Assert.Equal(expectedHeadings.Length, blocks.Count);
        var toc = TocTexts(markdown);
        Assert.Equal(expectedHeadings.Length, toc.Count);

        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            var headingLines = block
                .Select((line, position) => (line, position, level: HeadingLevel(line)))
                .Where(entry => entry.line.StartsWith("## ", StringComparison.Ordinal) ||
                                entry.line.StartsWith("# ", StringComparison.Ordinal))
                .ToList();
            var chapterHeading = headingLines.Where(entry => entry.level == 2).ToList();
            Assert.Single(chapterHeading);
            var text = chapterHeading[0].line[3..];
            Assert.Equal(expectedHeadings[index], text);
            Assert.Equal(expectedHeadings[index], toc[index]);
            Assert.Contains($"](#chapter-{index + 1})", markdown, StringComparison.Ordinal);
            Assert.Contains($"<a id=\"chapter-{index + 1}\"></a>", markdown, StringComparison.Ordinal);

            // 章标题行之后的正文标题必须严格更深，且不超过 6 级（保持 Markdown 可渲染）。
            var inFence = false;
            var afterHeading = false;
            foreach (var line in block)
            {
                if (line.StartsWith("```", StringComparison.Ordinal) ||
                    line.StartsWith("~~~", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }

                if (inFence)
                {
                    continue;
                }

                var level = HeadingLevel(line);
                if (level == 0)
                {
                    continue;
                }

                if (level == 2)
                {
                    Assert.False(afterHeading, $"章内出现了第二条二级标题：{line}");
                    afterHeading = true;
                    continue;
                }

                Assert.True(afterHeading, "章节块结构异常：正文标题出现在章标题之前");
                Assert.True(level >= 3, $"正文标题必须深于章标题（##）：{line}");
                Assert.True(level <= 6, $"正文标题最深 ######：{line}");
            }
        }
    }

    // ---- 1. 章序号：标题自带本章序号 ⇒ 不再加前缀 ----

    [Fact]
    public async Task Export_MarkdownAndTxt_DoNotRepeatChapterNumberCarriedByTitle()
    {
        await SeedAsync(
            ("第一章 · 旧表进门", "下午两点，商场三楼的广播在放一首听不清歌词的歌。"),
            ("第二章 发条与停摆", "账册上的名字被人划掉。"),
            ("第三章 · 慢的那一格", "钟停在二十七分。"));

        var output = await ExportAsync("heading-same-number");

        AssertHeadingContract(
            output.Markdown,
            "第一章 · 旧表进门",
            "第二章 发条与停摆",
            "第三章 · 慢的那一格");
        Assert.DoesNotContain("第 1 章", output.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("第 3 章 第三章", output.Markdown, StringComparison.Ordinal);

        // TXT 的章行与 Markdown 章标题同文本（同样不加重复前缀）。
        Assert.Contains("第一章 · 旧表进门", output.Txt, StringComparison.Ordinal);
        Assert.DoesNotContain("第 1 章 第一章 · 旧表进门", output.Txt, StringComparison.Ordinal);
        Assert.DoesNotContain("第 3 章 第三章 · 慢的那一格", output.Txt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Export_KeepsPrefix_WhenTitleNumberDoesNotMatchPosition()
    {
        // 位置信息不能丢：序号不同或没有序号时仍写「第 N 章」。
        await SeedAsync(
            ("第三章 · 错位", "正文甲。"),
            ("序章", "正文乙。"));

        var output = await ExportAsync("heading-mismatch");

        AssertHeadingContract(output.Markdown, "第 1 章 第三章 · 错位", "第 2 章 序章");
        Assert.Contains("第 1 章 第三章 · 错位", output.Txt, StringComparison.Ordinal);
        Assert.Contains("第 2 章 序章", output.Txt, StringComparison.Ordinal);
    }

    // ---- 2a. 正文首标题与章标题同义 ⇒ 去掉这一行 ----

    [Fact]
    public async Task Export_DropsBodyHeadingThatRepeatsChapterTitle()
    {
        await SeedAsync(
            ("第一章", "旧表开箱。"),
            ("第二章", "发条与停摆。"),
            ("第三章 · 慢的那一格", "# 第三章 · 慢的那一格\n\n钟停在二十七分，秒针卡在格与格之间。"));

        var output = await ExportAsync("heading-duplicate");

        AssertHeadingContract(output.Markdown, "第一章", "第二章", "第三章 · 慢的那一格");
        Assert.Equal(
            1,
            output.Markdown.Split('\n').Count(line => line.Trim() == "## 第三章 · 慢的那一格"));
        Assert.DoesNotContain(
            output.Markdown.Split('\n'), line => line.Trim() == "# 第三章 · 慢的那一格");
        Assert.Contains("秒针卡在格与格之间", output.Markdown, StringComparison.Ordinal);

        // TXT 同样只留一条章行，正文不再重复标题。
        var txtLines = output.Txt.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        Assert.Equal(1, txtLines.Count(line => line.Trim() == "第三章 · 慢的那一格"));
        Assert.DoesNotContain(txtLines, line => line.Trim() == "# 第三章 · 慢的那一格");
        Assert.Contains("秒针卡在格与格之间", output.Txt, StringComparison.Ordinal);
    }

    // ---- 2b. 正文首标题带本章序号但文字不同（结构标题是占位）⇒ 用正文标题 ----

    [Fact]
    public async Task Export_AdoptsBodyHeading_WhenItCarriesThisChapterNumber()
    {
        await SeedAsync(("第一章（试写）", "# 第一章 · 旧表进门\n\n父亲把纸包放在玻璃上，纸和玻璃碰出一声闷响。"));

        var output = await ExportAsync("heading-adopt");

        AssertHeadingContract(output.Markdown, "第一章 · 旧表进门");
        Assert.DoesNotContain("（试写）", output.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(
            output.Markdown.Split('\n'), line => line.Trim() == "# 第一章 · 旧表进门");
        Assert.Contains("父亲把纸包放在玻璃上", output.Markdown, StringComparison.Ordinal);
        // TXT 的章行同步成正文标题。
        Assert.Contains("第一章 · 旧表进门", output.Txt, StringComparison.Ordinal);
        Assert.DoesNotContain(
            output.Txt.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'),
            line => line.Trim() == "# 第一章 · 旧表进门");
    }

    // ---- 2c. 其它情况保留，但正文标题整体降级到章标题之下 ----

    [Fact]
    public async Task Export_DemotesBodyHeadings_BelowChapterHeading()
    {
        await SeedAsync((
            "傍晚",
            "# 不是章标题\n\n开头一段。\n\n# 中段小标题\n\n中段。\n\n#### 细节\n\n细节正文。"));

        var output = await ExportAsync("heading-kept-demoted");

        // 正文首标题不是章标题（也带不同序号信息），保留但降级；相对层级不变（1 < 4 ⇒ 3 < 6）。
        AssertHeadingContract(output.Markdown, "第 1 章 傍晚");
        Assert.Contains("### 不是章标题", output.Markdown, StringComparison.Ordinal);
        Assert.Contains("### 中段小标题", output.Markdown, StringComparison.Ordinal);
        Assert.Contains("###### 细节", output.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("\n# 不是章标题", output.Markdown, StringComparison.Ordinal);

        // TXT 只做 a/b 的去重，不改其余正文：这里的首标题与章标题不同义，原样保留。
        Assert.Contains("# 不是章标题", output.Txt, StringComparison.Ordinal);
        Assert.Contains("#### 细节", output.Txt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Export_LeavesFencedCodeLinesUntouched()
    {
        await SeedAsync((
            "旧表",
            "```bash\n# 注释不是标题\n```\n\n正文一段。\n\n# 线程小标题\n\n更多正文。"));

        var output = await ExportAsync("heading-fence");

        AssertHeadingContract(output.Markdown, "第 1 章 旧表");
        Assert.Contains("```bash\n# 注释不是标题\n```", output.Markdown.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("### 线程小标题", output.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Export_DemotesMultipleChaptersIndependently()
    {
        // 一章最浅是 1 级、另一章最浅已是 4 级：各章按自己的最浅标题定位移。
        await SeedAsync(
            ("甲", "# 甲小标题\n\n甲正文。"),
            ("乙", "#### 乙小标题\n\n乙正文。"));

        var output = await ExportAsync("heading-per-chapter");

        AssertHeadingContract(output.Markdown, "第 1 章 甲", "第 2 章 乙");
        Assert.Contains("### 甲小标题", output.Markdown, StringComparison.Ordinal);
        Assert.Contains("#### 乙小标题", output.Markdown, StringComparison.Ordinal);
    }

    // ---- 3. 字符数口径不变（按存储正文计，含被导出时去掉的重复标题行） ----

    [Fact]
    public async Task Receipt_CharacterCount_StillCountsStoredBody()
    {
        await SeedAsync(("第三章 · 慢的那一格", "# 第三章 · 慢的那一格\n\n钟停在二十七分。"));

        var output = await ExportAsync("heading-count");

        var expected = _stored.Values.Sum(
            chapter => (long)chapter.Text.Count(character => !char.IsWhiteSpace(character)));
        Assert.Equal(expected, output.MarkdownReceipt.CharacterCount);
    }
}
