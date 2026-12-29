using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// R-30, R-31, R-36 at the transport: who may confirm, who may open the socket, and what a page is told.
public sealed partial class CenterScenarios
{
    private sealed class Window(ClientWebSocket socket) : IDisposable
    {
        internal static async Task<Window> Open(string address, string? origin)
        {
            var socket = new ClientWebSocket();
            if (origin != null) socket.Options.SetRequestHeader("Origin",origin);
            await socket.ConnectAsync(new Uri(address.Replace("http://","ws://") + "/api/wiring/follow"),CancellationToken.None);
            return new Window(socket);
        }
        internal Task Send(object message) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message),
            WebSocketMessageType.Text,true,CancellationToken.None);
        // Null: the Host closed the connection without another word.
        internal async Task<JsonElement?> Next()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var buffer = new byte[256 * 1024];
            var length = 0;
            try
            {
                while (true)
                {
                    var part = await socket.ReceiveAsync(buffer.AsMemory(length),limit.Token);
                    if (part.MessageType == WebSocketMessageType.Close) return null;
                    length += part.Count;
                    if (part.EndOfMessage) return JsonDocument.Parse(buffer.AsMemory(0,length)).RootElement.Clone();
                }
            }
            catch (WebSocketException) { return null; }
        }
        public void Dispose() => socket.Abort();
    }

    [Fact]
    public async Task A64_OnlyTheOwnersWindowConfirmsAndOnlyItsOwnPagesReachTheSocket()
    {
        var host = await Open();
        var center = host.Center;
        var (tasks,notes) = (await Put(center,UserApp()),await Put(center,NotesApp()));
        var access = new LocalAccess(home,TimeProvider.System);
        await using var app = LocalServer.Create(access,0);
        WiringRoutes.Map(app,access,center);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var session = access.Exchange(access.Issue()!)!;
        var owner = Encoding.ASCII.GetString(DevelopmentProfile.Read(home,DevelopmentProfile.OwnerKey,64));
        using var client = new HttpClient { BaseAddress=new Uri(address) };
        async Task<(HttpStatusCode Status,JsonElement Body)> Send(string path, object? body, string bearer, string from)
        {
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post,path);
            if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body,DevelopmentProfile.Json),Encoding.UTF8,"application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",bearer);
            request.Headers.Add("Origin",address);
            request.Headers.Add("X-Longe-Client",from);
            using var response = await client.SendAsync(request);
            return (response.StatusCode,JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
        }

        // The application's own credential, and lg with the owner key. Neither can confirm or withdraw.
        var change = Between(center,tasks,notes);
        var (user,provider) = (await center.OpenAsync(tasks),await center.OpenAsync(notes));
        foreach (var path in new[] { "/api/wiring/confirm","/api/wiring/revoke" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized,(await Send(path,change,user.Token,"ui")).Status);
            Assert.Equal(HttpStatusCode.Forbidden,(await Send(path,change,owner,"lg")).Status);
        }
        Assert.All(center.WiringState().Rows,r => Assert.Null(r.Provider));
        // lg may read why.
        var read = await Send("/api/wiring",null,owner,"lg");
        Assert.Equal((HttpStatusCode.OK,"WIRING_MISSING"),(read.Status,read.Body.GetProperty("rows")[0].GetProperty("code").GetString()));

        // No origin, another origin, a wrong session, and a first message that is not a session.
        foreach (var origin in new[] { null,"http://evil.example",address.Replace("127.0.0.1","localhost") })
            await Assert.ThrowsAsync<WebSocketException>(() => Window.Open(address,origin));
        foreach (var first in new object[] { new { op="hello",session=new string('0',64) },new { op="hello" },new { op="attend",page="p",session },new { op="hello",session=user.Token } })
        {
            using var refused = await Window.Open(address,address);
            await refused.Send(first);
            Assert.Null(await refused.Next());
        }

        using var one = await Window.Open(address,address);
        using var two = await Window.Open(address,address);
        foreach (var window in new[] { one,two })
        {
            await window.Send(new { op="hello",session });
            Assert.Equal("hello",(await window.Next())!.Value.GetProperty("kind").GetString());
        }
        // A page needs its own generation's credential. Another application's does not do.
        await one.Send(new { op="attend",page="x",key=tasks,generation=user.Generation,token=provider.Token });
        Assert.Equal(("refused","DENIED"),Kind(await one.Next()));
        await one.Send(new { op="attend",page="t",key=tasks,generation=user.Generation,token=user.Token });
        await two.Send(new { op="attend",page="n",key=notes,generation=provider.Generation,token=provider.Token });
        await two.Send(new { op="ready",page="n" });
        object Call(int id, string input = "{\"query\":\"今天\"}") => new { op="call",page="t",id,@interface=Reading,operation="list",input };
        await one.Send(Call(1));
        var missing = (await one.Next())!.Value;
        Assert.Equal(("result","WIRING_MISSING"),Kind(missing));
        // R-36. The refusal names the interface and nothing about the other application.
        Assert.Equal(["error","id","interface","kind","page"],missing.EnumerateObject().Select(p => p.Name).Order());

        Assert.Equal(HttpStatusCode.OK,(await Send("/api/wiring/confirm",change,session,"ui")).Status);
        await one.Send(Call(2));
        var request = (await two.Next())!.Value;
        // R-36 (#333): Host injects verified callerIdentity on every wiring request frame; caller cannot forge it.
        Assert.Equal(["callerIdentity","id","input","interface","kind","operation","page"],request.EnumerateObject().Select(p => p.Name).Order());
        var userParty = center.WiringState().Rows.Single(r => r.User.Key == tasks).User;
        Assert.Equal($"{userParty.PackageId}@{userParty.Publisher}",request.GetProperty("callerIdentity").GetString());
        var id = request.GetProperty("id").GetInt64();
        // Someone else's page, then text that is not JSON for one call, then the real answer to the other.
        await one.Send(new { op="answer",page="t",id,output="{\"items\":[\"冒充\"]}" });
        await one.Send(Call(3,"{"));
        Assert.Equal(("result","BAD_INPUT"),Kind(await one.Next()));
        await two.Send(new { op="answer",page="n",id,output="{\"items\":[\"随记\"]}" });
        var result = (await one.Next())!.Value;
        Assert.Equal((2L,"{\"items\":[\"随记\"]}"),(result.GetProperty("id").GetInt64(),result.GetProperty("output").GetString()));

        // The provider's window goes away during a call. The next call finds nobody.
        await one.Send(Call(4));
        await two.Next();
        two.Dispose();
        Assert.Equal(("result","WIRING_ENDED"),Kind(await one.Next()));
        await one.Send(Call(5));
        Assert.Equal(("result","PROVIDER_STOPPED"),Kind(await one.Next()));
        Assert.Equal(HttpStatusCode.OK,(await Send("/api/wiring/revoke",change,session,"ui")).Status);
        await one.Send(Call(6));
        Assert.Equal(("result","WIRING_MISSING"),Kind(await one.Next()));
        await app.StopAsync();
        await Close(host);

        static (string?,string?) Kind(JsonElement? frame) => (frame!.Value.GetProperty("kind").GetString(),
            frame.Value.TryGetProperty("error",out var code) ? code.GetString() : null);
    }

    [Fact]
    public async Task A64_WiringRoutesHandlesConnectionsLeaveNonWebSocketAndMalformedFrames()
    {
        var host = await Open();
        var center = host.Center;
        var (agent,notes) = (await Put(center,Wired("agent",consumes:[Wants(many:true)])),await Put(center,NotesApp()));
        Confirm(center,agent,notes);
        var access = new LocalAccess(home,TimeProvider.System);
        await using var app = LocalServer.Create(access,0);
        WiringRoutes.Map(app,access,center);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var session = access.Exchange(access.Issue()!)!;
        using var client = new HttpClient { BaseAddress=new Uri(address) };

        // Plain HTTP GET to the WebSocket route returns 400 BAD_INPUT.
        using (var req = new HttpRequestMessage(HttpMethod.Get,WiringRoutes.Follow))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer",session);
            req.Headers.Add("X-Longe-Client","ui");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest,res.StatusCode);
        }

        var (user,provider) = (await center.OpenAsync(agent),await center.OpenAsync(notes));
        using var win = await Window.Open(address,address);
        await win.Send(new { op="hello",session });
        Assert.Equal("hello",(await win.Next())!.Value.GetProperty("kind").GetString());
        await win.Send(new { op="attend",page="a",key=agent,generation=user.Generation,token=user.Token });
        await win.Send(new { op="attend",page="n1",key=notes,generation=provider.Generation,token=provider.Token });
        await win.Send(new { op="ready",page="n1" });
        await win.Send(new { op="attend",page="n2",key=notes,generation=provider.Generation,token=provider.Token });
        await win.Send(new { op="ready",page="n2" });

        // connections over WebSocket returns opaque handle and usable status.
        await win.Send(new { op="connections",page="a",id=1,@interface=Reading });
        var connFrame = (await win.Next())!.Value;
        Assert.Equal("result",connFrame.GetProperty("kind").GetString());
        var list = JsonDocument.Parse(connFrame.GetProperty("output").GetString()!).RootElement;
        var handle = Assert.Single(list.EnumerateArray()).GetProperty("connection").GetString()!;

        // Closing the newest provider page falls back to the remaining open page.
        await win.Send(new { op="leave",page="n2" });
        await win.Send(new { op="call",page="a",id=2,@interface=Reading,operation="list",input="{}",connection=handle });
        var delivered = (await win.Next())!.Value;
        Assert.Equal(("call","n1"),(delivered.GetProperty("kind").GetString(),delivered.GetProperty("page").GetString()));
        await win.Send(new { op="answer",page="n1",id=delivered.GetProperty("id").GetInt64(),output="not-json" });
        var failed = (await win.Next())!.Value;
        Assert.Equal(("result","PROVIDER_FAILED"),(failed.GetProperty("kind").GetString(),failed.GetProperty("error").GetString()));

        // Calling from a page that has left returns DENIED.
        await win.Send(new { op="leave",page="a" });
        await win.Send(new { op="call",page="a",id=3,@interface=Reading,operation="list",input="{}" });
        var denied = (await win.Next())!.Value;
        Assert.Equal(("result","DENIED"),(denied.GetProperty("kind").GetString(),denied.GetProperty("error").GetString()));

        // Malformed JSON closes the socket cleanly.
        using var bad = await Window.Open(address,address);
        await bad.Send(new { op="hello",session });
        Assert.Equal("hello",(await bad.Next())!.Value.GetProperty("kind").GetString());
        await bad.Send(new { op="attend",page="" });
        Assert.Null(await bad.Next());

        await app.StopAsync();
        await Close(host);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long utcTicks = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero).UtcTicks;
        public DateTimeOffset Now
        {
            get => new(Interlocked.Read(ref utcTicks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref utcTicks, value.UtcTicks);
        }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task A109_CompressedTtlProactiveRenewalRotatesWiringWebSocketWithout401()
    {
        // R-68 / A-113: Compressed 4 s TTL fixture against real Host /api/wiring/follow WebSocket.
        var host = await Open();
        var center = host.Center;
        var tasks = await Put(center, UserApp());
        var clock = new ManualClock();
        var access = new LocalAccess(clock, sessionTtl: TimeSpan.FromSeconds(4));
        await using var app = LocalServer.Create(access, 0);
        WiringRoutes.Map(app, access, center);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        var first = access.ExchangeSession(access.Issue()!)!;
        Assert.Equal(4, first.ExpiresInSeconds);
        using var win1 = await Window.Open(address, address);
        await win1.Send(new { op = "hello", session = first.Session });
        Assert.Equal("hello", (await win1.Next())!.Value.GetProperty("kind").GetString());
        var opened = await center.OpenAsync(tasks);
        await win1.Send(new { op = "attend", page = "p1", key = tasks, generation = opened.Generation, token = opened.Token });
        // Synchronize until the server has received and admitted the attend frame under session1.
        await win1.Send(new { op = "connections", page = "p1", id = 0, @interface = Reading });
        var initial = (await win1.Next())!.Value;
        Assert.Equal(("result", "p1", 0L), (initial.GetProperty("kind").GetString(), initial.GetProperty("page").GetString(), initial.GetProperty("id").GetInt64()));

        // At 50% TTL (2 s), shell proactively exchanges a fresh ticket and rotates WS onto session2.
        clock.Now = clock.Now.AddSeconds(2);
        var renewed = access.ExchangeSession(access.Issue()!)!;
        Assert.Equal(4, renewed.ExpiresInSeconds);
        Assert.NotEqual(first.Session, renewed.Session);

        // Advance past session1 expiry (+3 s => t=5 s); session2 still has 3 s remaining.
        clock.Now = clock.Now.AddSeconds(3);
        Assert.False(access.Admits(first.Session));
        Assert.True(access.Admits(renewed.Session));

        // Old WS stops admitting frames after expiry (server may close before or after Send flushes).
        try
        {
            await win1.Send(new { op = "connections", page = "p1", id = 1, @interface = Reading });
            Assert.Null(await win1.Next());
        }
        catch (WebSocketException)
        {
        }

        // Rotated WS with renewed session re-announces cleanly and serves frames without 401.
        using var win2 = await Window.Open(address, address);
        await win2.Send(new { op = "hello", session = renewed.Session });
        Assert.Equal("hello", (await win2.Next())!.Value.GetProperty("kind").GetString());
        await win2.Send(new { op = "attend", page = "p1", key = tasks, generation = opened.Generation, token = opened.Token });
        await win2.Send(new { op = "connections", page = "p1", id = 2, @interface = Reading });
        var result = (await win2.Next())!.Value;
        Assert.Equal(("result", "p1", 2L), (result.GetProperty("kind").GetString(), result.GetProperty("page").GetString(), result.GetProperty("id").GetInt64()));

        await app.StopAsync();
        await Close(host);
    }
}
