using Cordis;
using Longe.OfficeToPdf;

namespace Longe.OfficeToPdf.Tests;

/// <summary>#122 纪律：OfficeToPdf 不回退到 LONGE_HOME、~/.longe 或系统临时目录，只收宿主显式传入的绝对路径。</summary>
public sealed class ExplicitScratchRootTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative/scratch")]
    [InlineData("./scratch")]
    [InlineData("~/scratch")]
    [InlineData("$LONGE_HOME/scratch")]
    public void Provider_rejects_missing_blank_or_relative_scratch_directory(string? configured)
    {
        var failure = Assert.Throws<ArgumentException>(() => new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = configured }));
        Assert.Equal(nameof(OfficeToPdfOptions.ScratchBaseDirectory), failure.ParamName);
    }

    [Fact]
    public void Provider_rejects_leading_or_trailing_whitespace_around_absolute_path()
    {
        var padded = " " + Longe.TestSupport.TestEnvironmentIsolation.Home + " ";
        var failure = Assert.Throws<ArgumentException>(() => new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = padded }));
        Assert.Equal(nameof(OfficeToPdfOptions.ScratchBaseDirectory), failure.ParamName);
    }

    [Fact]
    public async Task Plugin_refuses_to_apply_without_explicit_scratch_directory_even_when_LONGE_HOME_is_set()
    {
        Assert.False(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LONGE_HOME")));
        await using var context = new Context();
        var handle = context.Plugin(new OfficeToPdfPlugin());
        var failure = await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);
        Assert.IsType<ArgumentException>(failure.InnerException);
    }
}
