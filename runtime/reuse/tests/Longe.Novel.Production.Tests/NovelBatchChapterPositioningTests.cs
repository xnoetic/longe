using Longe.Novel.Production.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// #1126：章纲/起草用户提示里的章节定位段。真实试写里提示只有机器头 <c>chapter=N</c>，
/// 模型看不出本批第 N 章对应总纲里的哪个章纲，也不知道要从上一章接续，第 3 章几乎原样重演第 2 章。
/// </summary>
public sealed class NovelBatchChapterPositioningTests
{
    [Fact]
    public void ChapterPositioning_NamesTheChapterAndItsContinuationPoint()
    {
        var third = NovelBatchEngine.ChapterPositioning(3);

        Assert.Contains("本次写第 3 章", third, StringComparison.Ordinal);
        // 总纲里开书种子与每章章纲的真实块 id 必须逐字出现，否则模型对不上块。
        Assert.Contains("trial-ch1", third, StringComparison.Ordinal);
        Assert.Contains("ch2-plan", third, StringComparison.Ordinal);
        Assert.Contains("从第 2 章的章纲与正文结尾接续", third, StringComparison.Ordinal);
        Assert.Contains("不重复前序章节已经写过的事件、场景与对白", third, StringComparison.Ordinal);
        Assert.DoesNotContain("没有前序章节", third, StringComparison.Ordinal);
    }

    [Fact]
    public void ChapterPositioning_FirstChapterSaysThereIsNoPredecessor()
    {
        var first = NovelBatchEngine.ChapterPositioning(1);

        Assert.Contains("本次写第 1 章", first, StringComparison.Ordinal);
        Assert.Contains("没有前序章节可接续", first, StringComparison.Ordinal);
        Assert.DoesNotContain("从第 0 章", first, StringComparison.Ordinal);
        Assert.DoesNotContain("从上一章", first, StringComparison.Ordinal);
        Assert.DoesNotContain("不重复前序章节", first, StringComparison.Ordinal);
    }

    [Fact]
    public void ChapterPositioning_NamesOnlyThePreviousChapterPlanBlock()
    {
        var second = NovelBatchEngine.ChapterPositioning(2);
        Assert.Contains("上一章的章纲是 ch1-plan", second, StringComparison.Ordinal);
        // 第 2 章不该写成「ch1-plan…ch1-plan」，也不该声称第 1 章是本批写的。
        Assert.DoesNotContain("…", second, StringComparison.Ordinal);
        Assert.DoesNotContain("本批已定", second, StringComparison.Ordinal);

        var third = NovelBatchEngine.ChapterPositioning(3);
        Assert.Contains("上一章的章纲是 ch2-plan", third, StringComparison.Ordinal);
        Assert.DoesNotContain("ch1-plan…", third, StringComparison.Ordinal);
    }

    [Fact]
    public void ChapterPositioning_DistinguishesChapters()
    {
        Assert.NotEqual(NovelBatchEngine.ChapterPositioning(1), NovelBatchEngine.ChapterPositioning(2));
        Assert.NotEqual(NovelBatchEngine.ChapterPositioning(2), NovelBatchEngine.ChapterPositioning(3));
    }
}
