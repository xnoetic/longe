using System.Security.Cryptography;
using System.Text.Json;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

public sealed partial class CenterScenarios
{
    // W03/W11, S-16. Real package verifier, installed leases, bundled service bindings
    // and persistent sessions. Browser entry tests cover the independent script trial.
    [Fact]
    public async Task T16_UpgradeAndReinstallKeepWorkButNeverCarryAuthorityAcrossLeases()
    {
        await using var runtime=new HostRuntime();
        await runtime.StartAsync();
        var services=new BuiltinServices(home);
        await using var center=new ApplicationCenter(home,runtime,services);
        await center.StartAsync();
        string[] scopes=["sessions@1","agent@1","materials@1","documents@1","models@1"];
        var active=Choose(center,Make("desk",scopes:scopes,api:2,data:2));
        await center.ApplyAsync(active);
        var page=await center.OpenAsync(active.Key);
        var original=page;
        var other=Choose(center,Assert.Single(services.Included,b=>b.Home).Bundle);
        await center.ApplyAsync(other);
        var independent=await center.OpenAsync(other.Key);
        var session=Guid.NewGuid().ToString("N");
        async Task<JsonElement> Call(OpenedApplication p,string operation,object value,bool owner=false)
        {
            var request=Message(p,operation) with {Input=JsonSerializer.SerializeToElement(value)};
            return (JsonElement)(owner ? await center.DecideAsync(request) : await center.InvokeAsync(request));
        }
        foreach (var p in new[]{page,independent}) await Call(p,"create",new {session});
        var data=await Call(page,"snapshot",new {session});
        var text="本机草稿 · "+new string('a',25000);
        await Call(page,"draft",new {session,text,version=data.GetProperty("draftVersion").GetInt64()});
        var state=await Call(page,"editor",new {action="inspect"},true);
        foreach (var action in new[]{"install","enable"})
            state=await Call(page,"editor",new {action,revision=state.GetProperty("revision").GetString()},true);
        Assert.Equal("enabled",state.GetProperty("state").GetString());
        var update=Choose(center,Make("desk","1.1.0",scopes,api:2,data:2));
        var failed=await center.ApplyAsync(update with {Trial=update.Trial! with {Ready=false}});
        Assert.Equal("failed",failed.Phase);
        Assert.Equal(page.Token,(await center.OpenAsync(active.Key)).Token);
        Assert.Equal("enabled",(await Call(page,"snapshot",new {session})).GetProperty("editor").GetString());
        await center.ApplyAsync(Choose(center,Make("desk","1.2.0",scopes,api:2,data:2)));
        page=await center.OpenAsync(active.Key);
        Assert.NotEqual(original.Token,page.Token);
        await Assert.ThrowsAsync<HostError>(()=>Call(original,"snapshot",new {session}));
        var upgraded=await Call(page,"snapshot",new {session});
        Assert.Equal(text,upgraded.GetProperty("draft").GetString());
        Assert.Equal("disabled",upgraded.GetProperty("editor").GetString());
        Assert.Empty(upgraded.GetProperty("sources").EnumerateArray());
        Assert.False(upgraded.GetProperty("canWrite").GetBoolean());
        var before=await center.ExportSessionsAsync(active.Key);
        await center.ApplyAsync(Request(center,active.Key,"uninstall"));
        Assert.Equal(before,await center.ExportSessionsAsync(active.Key));
        using var export=JsonDocument.Parse(before!);
        var snapshot=export.RootElement.GetProperty("snapshot");
        Assert.Equal(text,snapshot.GetProperty("draft").GetString());
        Assert.Equal("verified",snapshot.GetProperty("status").GetString());
        Assert.Equal(64,snapshot.GetProperty("digest").GetString()!.Length);
        await Assert.ThrowsAsync<HostError>(()=>Call(page,"snapshot",new {session}));
        Assert.Equal("INCOMPATIBLE",Assert.Throws<HostError>(()=>center.Inspect(
            Make("desk","1.3.0",scopes,api:2,data:3))).Code);
        var reinstall=Choose(center,Make("desk","1.3.0",scopes,api:2,data:2));
        Assert.Equal("reinstall",reinstall.Change.Action);
        await center.ApplyAsync(reinstall);
        var restored=await center.OpenAsync(active.Key);
        var later=await Call(restored,"snapshot",new {session});
        Assert.Equal(text,later.GetProperty("draft").GetString());
        Assert.Equal("disabled",later.GetProperty("editor").GetString());
        Assert.Equal("",(await Call(independent,"snapshot",new {session})).GetProperty("draft").GetString());
        Assert.DoesNotContain("本机草稿",await center.ExportSessionsAsync(other.Key));
    }

    [Fact]
    public async Task T16_SameNameWithDifferentPublisherCannotOpenOrExportAnOldSession()
    {
        using var newPublisher=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using var runtime=new HostRuntime();
        await runtime.StartAsync();
        await using var center=new ApplicationCenter(home,runtime,new BuiltinServices(home));
        await center.StartAsync();
        var bundle=Make("same",scopes:["sessions@1"],api:2,data:2);
        var first=Choose(center,bundle);
        await center.ApplyAsync(first);
        var original=await center.OpenAsync(first.Key);
        var session=Guid.NewGuid().ToString("N");
        var body=JsonSerializer.SerializeToElement(new {session});
        await center.InvokeAsync(Message(original,"create") with {Input=body});
        await center.ApplyAsync(Request(center,first.Key,"uninstall"));
        var next=Make("same",scopes:["sessions@1"],api:2,data:2,other:newPublisher);
        Assert.Equal("BAD_SIGNATURE",Assert.Throws<HostError>(()=>center.Inspect(next)).Code);
        // This fixture owns the fresh, private development profile. Simulate a separately trusted publisher.
        File.WriteAllBytes(Path.Combine(home,VerifiedPackage.TrustFile),newPublisher.ExportSubjectPublicKeyInfo());
        var second=Choose(center,next);
        Assert.NotEqual(first.Key,second.Key);
        await center.ApplyAsync(second);
        var replacement=await center.OpenAsync(second.Key);
        Assert.Empty(((JsonElement)await center.InvokeAsync(Message(replacement))).GetProperty("sessions").EnumerateArray());
        Assert.Null(await center.ExportSessionsAsync(second.Key));
        Assert.Contains(session,await center.ExportSessionsAsync(first.Key));
        await Assert.ThrowsAsync<HostError>(()=>center.InvokeAsync(Message(original)));
    }
}
