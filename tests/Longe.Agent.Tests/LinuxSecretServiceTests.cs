using System.Security.Cryptography;
using Longe.Agent;

namespace Longe.Agent.Tests;

// T14 / R-8. No process, login, real credential or secret collection is used by these tests.
public sealed class LinuxSecretServiceTests
{
    private const string Runtime="/run/user/678";
    private static readonly string Partition=TestWire.Digest(new {test="one"});
    private static readonly byte[] Sample="sample-value-only"u8.ToArray();

    [Fact]
    public void S13_CheckPresenceWithoutUnlockingOrRetainingSearchOutput()
    {
        var data=Wire.Utf8.GetBytes("sample test-only metadata");
        var service=new LinuxSecretService(Partition,Runtime,(start,input)=>
        {
            Assert.Equal("search",start.ArgumentList[0]);
            Assert.DoesNotContain("--unlock",start.ArgumentList);
            Assert.Empty(input);
            return Task.FromResult((0,data,true));
        });
        Assert.True(service.IsPresent());
        Assert.All(data,n=>Assert.Equal(0,n));
        Assert.False(new LinuxSecretService(Partition,Runtime,(_,_)=>Task.FromResult((0,Array.Empty<byte>(),true))).IsPresent());
    }

    [Fact]
    public void T14_TheLocalBusAndPartitionAreFixedAndOnlyThePipeSeesTheValue()
    {
        var operations=new List<string>();
        var service=new LinuxSecretService(Partition,Runtime,(start,input)=>
        {
            Assert.Equal("/usr/bin/secret-tool",start.FileName);
            Assert.False(start.UseShellExecute);
            Assert.True(start.RedirectStandardInput && start.RedirectStandardOutput && start.RedirectStandardError);
            Assert.Equal("/",start.WorkingDirectory);
            Assert.Equal(3,start.Environment.Count);
            Assert.Equal(Runtime,start.Environment["XDG_RUNTIME_DIR"]);
            Assert.Equal("unix:path="+Runtime+"/bus",start.Environment["DBUS_SESSION_BUS_ADDRESS"]);
            Assert.Equal("C.UTF-8",start.Environment["LANG"]);
            var verb=start.ArgumentList[0];
            operations.Add(verb);
            string[] attr=["service","ai.longe.workbench.opencode.go","account",Partition];
            if (verb=="store")
            {
                Assert.Equal("--label=Longe · OpenCode Go",start.ArgumentList[1]);
                Assert.Equal(attr,start.ArgumentList.Skip(2));
                Assert.Equal(Sample,input);
            }
            else
            {
                Assert.Equal(attr,start.ArgumentList.Skip(1));
                Assert.Empty(input);
            }
            return Task.FromResult((0,verb=="lookup"?Sample.ToArray():Array.Empty<byte>(),true));
        });
        Assert.True(service.Available);
        Assert.Empty(operations);
        var bytes=Sample.ToArray();
        service.Save(bytes);
        Assert.All(bytes,n=>Assert.Equal(0,n));
        var answer=service.Resolve();
        Assert.Equal(Sample,answer);
        CryptographicOperations.ZeroMemory(answer);
        service.Clear();
        Assert.Equal(new[]{"store","lookup","clear"},operations);
    }

    [Fact]
    public void T14_UnavailableDoesNotStartAHelperOrUseASubstitute()
    {
        var service=new LinuxSecretService(Partition,null,(_,_)=>throw new Exception("unexpected start"));
        Assert.False(service.Available);
        var bytes=Sample.ToArray();
        Assert.Equal("NO_KEYCHAIN",Assert.Throws<DeskError>(()=>service.Save(bytes)).Code);
        Assert.All(bytes,n=>Assert.Equal(0,n));
        Assert.Throws<DeskError>(()=>service.Resolve());
        Assert.Throws<DeskError>(()=>service.Clear());
        Assert.Throws<DeskError>(()=>new LinuxSecretService("project",Runtime,(_,_)=>throw new Exception()));
    }

    [Theory]
    [InlineData(1,"sample",true,"KEYCHAIN")]
    [InlineData(1,"",false,"KEYCHAIN")]
    [InlineData(2,"",true,"KEYCHAIN")]
    [InlineData(1,"",true,"NO_CREDENTIAL")]
    [InlineData(0,"",true,"NO_CREDENTIAL")]
    [InlineData(0,"bad\n",true,"BAD_CREDENTIAL")]
    public void T14_FaultsNeverForwardPartialOrIllFormedReplies(int exit,string reply,bool silent,string error)
    {
        // secret-tool lookup exits 1 without a diagnostic when the item is missing.
        var data=Wire.Utf8.GetBytes(reply);
        var service=new LinuxSecretService(Partition,Runtime,(_,_)=>Task.FromResult((exit,data,silent)));
        Assert.Equal(error,Assert.Throws<DeskError>(()=>service.Resolve()).Code);
        Assert.All(data,n=>Assert.Equal(0,n));
    }

    [Fact]
    public void T14_WriteAndClearFailClosedOnTimeout()
    {
        var service=new LinuxSecretService(Partition,Runtime,(_,_)=>throw new OperationCanceledException("sample"));
        var value=Sample.ToArray();
        Assert.Equal("KEYCHAIN",Assert.Throws<DeskError>(()=>service.Save(value)).Message);
        Assert.All(value,n=>Assert.Equal(0,n));
        Assert.Equal("KEYCHAIN",Assert.Throws<DeskError>(()=>service.Clear()).Code);
    }

    [Fact]
    public async Task T14_BoundedPipeRequiresEof()
    {
        var bytes=Enumerable.Repeat((byte)'!',4096).ToArray();
        Assert.Equal(bytes,await LinuxSecretService.ReceiveAsync(new MemoryStream(bytes),default));
        Assert.Equal("KEYCHAIN",(await Assert.ThrowsAsync<DeskError>(()=>
            LinuxSecretService.ReceiveAsync(new MemoryStream(new byte[4097]),default))).Code);
        using var cancel=new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>
            LinuxSecretService.ReceiveAsync(new MemoryStream(Sample),cancel.Token));
    }
}
