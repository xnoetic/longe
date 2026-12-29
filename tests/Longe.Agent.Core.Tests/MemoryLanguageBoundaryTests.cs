using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Tests;

public sealed class MemoryLanguageBoundaryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 2, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("帮我整理一下", "每周五下午整理报销单并归档")]
    [InlineData("帮我改写一下", "配置文件改写前必须先备份")]
    [InlineData("看看有什么问题", "上线前必须核对问题清单")]
    [InlineData("下发", "设备策略下发前核对租户")]
    [InlineData("继续核对问题清单", "上线前必须核对问题清单")]
    [InlineData("把上面的报销单整理一下", "每周五下午整理报销单并归档")]
    [InlineData("按你说的改写配置文件", "配置文件改写前必须先备份")]
    public async Task BusinessPhrasesSurviveStopwordFiltering(string query, string content)
    {
        var partition = MemoryPartition.ForServer("t", "app", "user");
        var store = new MemoryCoreTests.InMemoryMemoryStore();
        await store.CreateMemoryAsync(MemoryCoreTests.MakeMemory("target", partition, MemoryCategory.Context, content, Now));
        await store.CreateMemoryAsync(MemoryCoreTests.MakeMemory("other", partition, MemoryCategory.Context, "天气预报", Now));
        var retriever = new LexicalMemoryRetriever(store);
        var result = await retriever.RetrieveAsync(new(partition, query, SensitivityLevel.Public, AsOfUtc: Now));
        Assert.Equal("target", Assert.Single(result.Hits).Record.MemoryId);
    }

    [Theory]
    [InlineData("继续")]
    [InlineData("好的")]
    [InlineData("谢谢，没问题！")]
    [InlineData("把上面的整理一下发我")]
    [InlineData("可以，按你说的来")]
    [InlineData("请帮我把刚才那段改写一下发给我")]
    [InlineData("先别管那个，就照你说的做吧")]
    [InlineData("别这样写，换一个")]
    [InlineData("ok, yes please continue")]
    public async Task EmptyFollowUpsDoNotRecallEvenWhenWordsAreInMemory(string query)
    {
        var owner = MemoryPartition.ForDesktopGlobal("test");
        var store = new MemoryCoreTests.InMemoryMemoryStore();
        await store.CreateMemoryAsync(MemoryCoreTests.MakeMemory("filler", owner, MemoryCategory.Preference,
            query + " 业务问题归档", Now));
        var result = await new LexicalMemoryRetriever(store).RetrieveAsync(new(owner, query, SensitivityLevel.Secret));
        Assert.Empty(result.Hits);
    }

    [Theory]
    [InlineData("老板说明天发版", "明天", "2026-12-26")]
    [InlineData("明年年底前上线", "明年年底", "2027-12-31")]
    [InlineData("明年底前上线", "明年底", "2027-12-31")]
    [InlineData("去年年底已冻结", "去年年底", "2025-12-31")]
    [InlineData("去年底已冻结", "去年底", "2025-12-31")]
    [InlineData("今年年末审计", "今年年末", "2026-12-31")]
    [InlineData("本周五发版", "本周五", "2026-12-25")]
    public void LongestRelativePhraseWins(string input, string phrase, string date)
    {
        var anchor = Assert.Single(MemoryTimeAnchorParser.Parse(input, Now, "Asia/Shanghai").Anchors);
        Assert.Equal(phrase, anchor.Phrase);
        Assert.Equal(date, anchor.ResolvedDate);
    }

    [Theory]
    [InlineData("说明天线增益")]
    [InlineData("每年年底盘点")]
    [InlineData("2027年年底盘点")]
    [InlineData("每个月月底对账")]
    [InlineData("每月月末对账")]
    [InlineData("说明天气变化")]
    [InlineData("双周五发版")]
    [InlineData("隔周五开会")]
    [InlineData("逢周五发布")]
    [InlineData("每星期四开会")]
    [InlineData("单周一上线")]
    [InlineData("逢礼拜三开会")]
    [InlineData("查明天气突变的原因")]
    [InlineData("以后天天先跑验证")]
    [InlineData("6月底")]
    public void RecurringAndUnrelatedPhrasesDoNotGainDates(string input) =>
        Assert.Empty(MemoryTimeAnchorParser.Parse(input, Now, "Asia/Shanghai").Anchors);
}
