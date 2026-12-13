using Longe.Core;

namespace Longe.Core.Session.Tests;

/// <summary>
/// K16（dsh #4827 <c>truncateWithoutSplittingSurrogatePair</c>）：UTF-16 code unit
/// 截断不拆分代理对——保头丢末尾孤立 high surrogate，保尾丢开头孤立 low surrogate。
/// </summary>
public sealed class SurrogateSafeClipTests
{
    [Fact]
    public void KeepHead_drops_a_lone_trailing_high_surrogate()
    {
        // "a😀"（3 code units）头截 2 → "a"。
        Assert.Equal("a", SurrogateSafeClip.KeepHead("a😀x", 2));
        Assert.Equal("a😀", SurrogateSafeClip.KeepHead("a😀x", 3));
        Assert.Equal("ab", SurrogateSafeClip.KeepHead("abc", 2));
    }

    [Fact]
    public void KeepTail_drops_a_lone_leading_low_surrogate()
    {
        // "x😀"（3 code units）尾截 2 → "😀"（切点落在 low surrogate 上会留下孤立项，故收缩）。
        Assert.Equal("😀", SurrogateSafeClip.KeepTail("ax😀", 2));
        Assert.Equal("x😀", SurrogateSafeClip.KeepTail("ax😀", 3));
        Assert.Equal("bc", SurrogateSafeClip.KeepTail("abc", 2));
    }

    [Fact]
    public void Both_variants_pass_through_short_input_and_reject_negative_limits()
    {
        Assert.Equal("ok", SurrogateSafeClip.KeepHead("ok", 10));
        Assert.Equal("ok", SurrogateSafeClip.KeepTail("ok", 10));
        Assert.Equal("", SurrogateSafeClip.KeepHead("ok", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SurrogateSafeClip.KeepHead("ok", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => SurrogateSafeClip.KeepTail("ok", -1));
    }
}
