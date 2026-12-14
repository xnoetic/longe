using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

public sealed partial class CenterScenarios
{
    // D-27. The designated home package is a launch choice, never a GET side effect.
    [Theory]
    [InlineData("disable")]
    [InlineData("uninstall")]
    public async Task D27_OnlyFreshCanPrepareAndOnlyLiveCanOpen(string action)
    {
        var services=new BuiltinServices(home);
        var bundle=Assert.Single(services.Included).Bundle;
        await using var runtime=new HostRuntime();
        await runtime.StartAsync();
        await using var center=new ApplicationCenter(home,runtime,services);
        await center.StartAsync();
        var plan=center.State().Home;
        Assert.Equal("prepare",plan.Action);
        Assert.Empty(center.State().Applications);
        var first=Choose(center,bundle);
        var stale=Choose(center,bundle);
        Assert.Equal(first.Key,plan.Key);
        Assert.Equal("applied",(await center.ApplyAsync(first)).Phase);
        Assert.Equal("open",center.State().Home.Action);
        await center.ApplyAsync(Request(center,first.Key,action));
        Assert.Equal("management",center.State().Home.Action);
        await Assert.ThrowsAsync<HostError>(()=>center.ApplyAsync(stale));
        Assert.Equal("management",center.State().Home.Action);
        Assert.Equal(2,Assert.Single(center.State().Applications).Installation.ReceiptCount);
    }

    [Fact]
    public async Task D27_DamagedIdentityDoesNotCountAsNew()
    {
        var services=new BuiltinServices(home);
        await using var runtime=new HostRuntime();
        await runtime.StartAsync();
        await using var center=new ApplicationCenter(home,runtime,services);
        var key=center.Inspect(Assert.Single(services.Included).Bundle).Key;
        Directory.CreateDirectory(Path.Combine(home,"applications",key));
        await center.StartAsync();
        Assert.Equal("PARTIAL",center.State().Diagnostic);
        Assert.Equal("management",center.State().Home.Action);
    }

    [Fact]
    public void D27_TutorialChoiceSurvivesRestartAndRejectsStaleTabs()
    {
        var ui=new ShellSettings(home);
        var initial=ui.Read();
        Assert.True(initial.ShowTutorial);
        var saved=ui.Save(initial with {ShowTutorial=false});
        Assert.False(new ShellSettings(home).Read().ShowTutorial);
        Assert.Equal("STALE",Assert.Throws<HostError>(()=>ui.Save(initial)).Code);
        Assert.Equal(saved,ui.Read());
        Assert.True(ui.Save(saved with {ShowTutorial=true}).ShowTutorial);
    }
}
