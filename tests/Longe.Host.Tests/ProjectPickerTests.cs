using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

public sealed class ProjectPickerTests
{
    [Theory]
    [InlineData(true,"/usr/bin/zenity","--directory")]
    [InlineData(false,"/usr/bin/osascript","-e")]
    public void T13_TheProjectCannotChooseTheProgramOrArguments(bool linux,string executable,string argument)
    {
        var command=ProjectPicker.Command(linux);
        Assert.Equal(executable,command.FileName);
        Assert.Contains(argument,command.ArgumentList);
        Assert.False(command.UseShellExecute);
        Assert.Empty(command.Arguments);
        Assert.DoesNotContain("PATH",command.Environment.Keys);
        Assert.DoesNotContain("LD_PRELOAD",command.Environment.Keys);
        Assert.DoesNotContain("DBUS_SESSION_BUS_ADDRESS",command.Environment.Keys);
        Assert.Equal("/",command.WorkingDirectory);
        if (!linux) Assert.Empty(command.Environment);
    }

    [Theory]
    [InlineData("/home/test/会议 资料\n","/home/test/会议 资料")]
    [InlineData("/Users/test/资料/\n","/Users/test/资料/")]
    public void T13_CancelDoesNotChooseTheLastPrintedFolder(string output,string expected)
    {
        Assert.Equal(expected,ProjectPicker.Result(0,output));
        Assert.Empty(ProjectPicker.Result(1,output));
    }

    [Theory]
    [InlineData("/project\n\n")]
    [InlineData("/one\n/two\n")]
    [InlineData("/project \n")]
    [InlineData("/project\r\n")]
    [InlineData("/cut")]
    [InlineData("file:///local\n")]
    [InlineData("//remote/folder\n")]
    [InlineData("relative\n")]
    public void T13_RejectAmbiguousOrPartialNames(string output)
    {
        Assert.Equal("BAD_PATH",Assert.Throws<HostError>(()=>ProjectPicker.Result(0,output)).Message);
    }
}
