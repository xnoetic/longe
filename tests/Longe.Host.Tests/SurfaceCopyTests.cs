using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Longe.Agent;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

// R-104. Synthetic state with a slider, a read-only calculation and two independently editable rows.
public sealed class SurfaceCopyTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(),"longe-surface-"+Guid.NewGuid().ToString("N"));
    private const string Data = """{"amount":80,"rate":3.4,"list":[{"name":"甲","done":true},{"name":"乙","done":false}]}""";
    private const string Ui = """
        {"version":"1.0","createSurface":{
          "surfaceId":"loan","catalogId":"https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json",
          "dataModel":
        """ + Data + """
          ,"components":[{"id":"root","component":"Column","children":["slider","result","list"]},
            {"id":"slider","component":"Slider","label":"贷款金额","min":5,"max":100,"step":5,"value":{"@path":"/amount"}},
            {"id":"result","component":"Stat","label":"年利息","value":{"@call":"calc","args":{"expr":"amount*rate/100"}}},
            {"id":"list","component":"Checklist","items":{"@path":"/list"},"textField":"name","doneField":"done"}]}}
        """;
    private static readonly string Edited = Data.Replace("80","85").Replace("false","true");
    private static readonly SurfaceRequest Keep = new("keep", Session:"source-session", AnswerSeq:19, State:Edited,
        Title:"月供", Confirmed:true, RequestId:"delivery-1");
    public SurfaceCopyTests() => DevelopmentProfile.InitializeHost(home);
    public void Dispose() => Directory.Delete(home,true);

    [Fact]
    public async Task A193_A194_CopiesOnlyTheCurrentValuesAndSerializesCompetingWindows()
    {
        await using var health = new StorageHealth(home,new CenterScenarios.FakeVolume());
        var store = new SurfaceStore(home, health);
        var ui = GeneratedUiValidator.CopyWithValues(Ui,Edited);
        var copy = store.Keep(Keep,ui);
        Assert.Equal(copy,store.Keep(Keep,ui));
        Assert.Single(store.List().Items);
        var again = new SurfaceStore(home, health);
        var saved = again.Read(copy.Id);
        Assert.Contains("\"amount\":85",saved.Ui);
        Assert.Contains("amount*rate/100",saved.Ui);
        Assert.DoesNotContain("false",saved.Ui);
        Assert.Contains("\"amount\":80", Ui);
        var path = Path.Combine(home,SurfaceStore.FileName);
        Assert.DoesNotContain("source-session",File.ReadAllText(path));
        var edit = new SurfaceRequest("save",Id:copy.Id,Revision:copy.Revision,Confirmed:true,State:Data);
        var updated = again.Update(edit);
        Assert.Equal(2L,updated.Revision);
        var before = File.ReadAllBytes(path);
        foreach (var action in new[]{"save","remove"})
            Assert.Equal("STALE",Assert.Throws<HostError>(() => again.Update(edit with { Action=action })).Code);
        Assert.Equal(before,File.ReadAllBytes(path));
        var remove = edit with { Action="remove", Revision=updated.Revision };
        again.Update(remove);
        Assert.Empty(again.List().Items);
    }

    [Fact]
    public void A195_OnlyActualInputBindingsCanChangeAndTheNewStateMustStillBeValid()
    {
        foreach (var value in new[]
        {
            Data.Replace("80","86"), Data.Replace("80","125"), Data.Replace("3.4","3.5"),
            Data.Replace("甲","乙"), Data.Replace("true","1"), Data.Replace("80","{}"),
            Data.Replace("\"rate\":3.4,",""), Data.Replace("{\"amount\"","{\"more\":2,\"amount\""),
            Data.Replace("{\"amount\"","{\"amount\":0,\"amount\""), Data.Replace("80","null"), "[]", "{"
        }) Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(() => GeneratedUiValidator.CopyWithValues(Ui,value)).Code);
        const string template = """
            {"version":"1.0","createSurface":{"surfaceId":"rows","catalogId":"https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json",
             "dataModel":{"name":"只读","rows":[{"name":"甲"},{"name":"乙"}]},"components":[
             {"id":"root","component":"Row","children":{"componentId":"field","path":"/rows"}},
             {"id":"field","component":"TextField","label":"姓名","value":{"@path":"name"}}]}}
            """;
        const string patch = """{"name":"只读","rows":[{"name":"甲"},{"name":"丙"}]}""";
        Assert.Contains("丙",GeneratedUiValidator.CopyWithValues(template,patch));
        Assert.Throws<DeskError>(() => GeneratedUiValidator.CopyWithValues(template,patch.Replace("只读","替换")));
    }

    [Fact]
    public async Task A195_RefusalAndStoragePauseLeaveTheProfileUntouched()
    {
        await using var health = new StorageHealth(home,new CenterScenarios.FakeVolume());
        var store = new SurfaceStore(home,health);
        Assert.Equal("CONFIRM_REQUIRED",Assert.Throws<HostError>(() => store.Keep(Keep with { Confirmed=false },Ui)).Code);
        Assert.Equal("BAD_INPUT",Assert.Throws<HostError>(() => store.RequireWrite(true,true,false)).Code);
        var path = Path.Combine(home,SurfaceStore.FileName);
        Assert.False(File.Exists(path));
        var item = store.Keep(Keep,Ui);
        var previous = File.ReadAllBytes(path);
        health.Report(new CenterScenarios.DiskFull(),"applications");
        Assert.Equal("STORAGE_PAUSED",Assert.Throws<HostError>(() => store.Update(new("remove",Id:item.Id,Revision:1,Confirmed:true))).Code);
        Assert.Equal("STORAGE_PAUSED",Assert.Throws<HostError>(() => store.RequireWrite(true,true,true)).Code);
        Assert.Equal(previous,File.ReadAllBytes(path));
        Assert.Single(store.List().Items);
    }

    // R-104. This is the production route and real owner-session middleware on a temporary profile.
    [Fact]
    public async Task A195_OnlyAnAuthenticatedDesktopWindowCanReachTheDeskCopyRoute()
    {
        var access = new LocalAccess(home, TimeProvider.System);
        await using var health = new StorageHealth(home,new CenterScenarios.FakeVolume());
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home,runtime);
        await center.StartAsync();
        await using var app = LocalServer.Create(access,0);
        SurfaceRoutes.Map(app,center,home,health,null);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("Origin", address);
            async Task<HttpStatusCode> Post(string body)
            {
                using var content = new StringContent(body, Encoding.UTF8,"application/json");
                using var response = await client.PostAsync("/api/surfaces",content);
                return response.StatusCode;
            }
            const string list = """{"action":"list"}""";
            Assert.Equal(HttpStatusCode.Unauthorized,await Post(list));
            client.DefaultRequestHeaders.Add("X-Longe-Client","lg");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                Encoding.ASCII.GetString(DevelopmentProfile.Read(home,DevelopmentProfile.OwnerKey,64)));
            Assert.Equal(HttpStatusCode.Forbidden,await Post(list));
            client.DefaultRequestHeaders.Remove("X-Longe-Client");
            client.DefaultRequestHeaders.Add("X-Longe-Client","ui");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",access.Exchange(access.Issue()!)!);
            Assert.Equal(HttpStatusCode.OK,await Post(list));
            Assert.Equal(HttpStatusCode.BadRequest,await Post("""{"action":"invalid"}"""));
            Assert.Equal(HttpStatusCode.Conflict,await Post("""{"action":"prepare","session":"fake","answerSeq":3,"state":"{}"}"""));
            Assert.False(File.Exists(Path.Combine(home,SurfaceStore.FileName)));
        }
        finally { await app.StopAsync(); }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"schema\":2,\"items\":[]}")]
    [InlineData("{\"schema\":1,\"items\":[null]}")]
    public async Task A194_DamagedCopiesAreNeverTreatedAsAnEmptyDesk(string damaged)
    {
        await using var health = new StorageHealth(home,new CenterScenarios.FakeVolume());
        var store = new SurfaceStore(home,health);
        var path = Path.Combine(home,SurfaceStore.FileName);
        File.WriteAllText(path,damaged);
        Assert.Equal("READ_ONLY",Assert.Throws<HostError>(() => store.List()).Code);
        Assert.Equal("READ_ONLY",Assert.Throws<HostError>(() => store.Keep(Keep,Ui)).Code);
        Assert.Equal(damaged,File.ReadAllText(path));
    }

    [Fact]
    public void D150_SummarizeExtractsSafePreviewLinesAndValidatesNewBoardNames()
    {
        var initialLines = GeneratedUiValidator.Summarize(Ui);
        Assert.Contains("贷款金额 80", initialLines);
        Assert.Contains("已完成 1/2 项", initialLines);
        Assert.DoesNotContain(initialLines, l => l.Contains("amount*rate", StringComparison.Ordinal));

        var editedUi = GeneratedUiValidator.CopyWithValues(Ui, Edited);
        var editedLines = GeneratedUiValidator.Summarize(editedUi);
        Assert.Contains("贷款金额 85", editedLines);
        Assert.Contains("已完成 2/2 项", editedLines);

        Assert.True(SurfaceRoutes.ValidBoardName("家装预算"));
        Assert.True(SurfaceRoutes.ValidBoardName("  白板 1  "));
        Assert.False(SurfaceRoutes.ValidBoardName(""));
        Assert.False(SurfaceRoutes.ValidBoardName("   "));
        Assert.False(SurfaceRoutes.ValidBoardName("含\n换行"));
        Assert.False(SurfaceRoutes.ValidBoardName(new string('板', 81)));
    }
}
