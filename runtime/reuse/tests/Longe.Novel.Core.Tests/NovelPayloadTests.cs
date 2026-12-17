using Longe.Novel.Core;

namespace Longe.Novel.Core.Tests;

/// <summary>
/// 模型输出的载荷提取：只有“整段被一层代码围栏包住”才剥围栏，其余形状原样返回。
/// 这条规则同时服务计划关卡（指纹）、正文信封与传记提取——围栏是排版，不是内容。
/// </summary>
public sealed class NovelPayloadTests
{
    [Theory]
    [InlineData("{\"a\":1}")]
    [InlineData("  {\"a\":1}\n")]
    public void PlainText_IsOnlyTrimmed(string text)
        => Assert.Equal("{\"a\":1}", NovelPayload.Extract(text));

    [Theory]
    [InlineData("```json\n{\"a\":1}\n```")]
    [InlineData("```\n{\"a\":1}\n```")]
    [InlineData("```JSON\n{\"a\":1}\n```")]
    [InlineData("\n```json\r\n{\"a\":1}\r\n```\n")]
    public void OneOuterFence_IsStripped(string text)
        => Assert.Equal("{\"a\":1}", NovelPayload.Extract(text));

    [Fact]
    public void FenceInsideProse_IsNotRewritten()
    {
        const string text = "好的，这是章纲：\n```json\n{\"a\":1}\n```\n希望有帮助。";
        Assert.Equal(text.Trim(), NovelPayload.Extract(text));
    }

    [Fact]
    public void UnclosedFence_IsNotRewritten()
    {
        const string text = "```json\n{\"a\":1}";
        Assert.Equal(text, NovelPayload.Extract(text));
    }

    [Fact]
    public void NestedFence_IsNotRewritten()
    {
        const string text = "````\n```json\n{\"a\":1}\n```\n````";
        Assert.Equal(text, NovelPayload.Extract(text));
    }

    [Fact]
    public void EmptyPayloadInsideFence_BecomesEmpty()
        => Assert.Equal(string.Empty, NovelPayload.Extract("```json\n```"));

    [Fact]
    public void NullBecomesEmpty()
        => Assert.Equal(string.Empty, NovelPayload.Extract(null));
}
