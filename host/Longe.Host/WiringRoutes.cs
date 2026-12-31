using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Longe.Core;

namespace Longe.Host;

// R-30, R-31, R-36, R-39. The owner's decisions about wiring, and one socket per window that carries calls between
// application pages, and from a page to its own worker. A socket rather than a held response: a browser allows only a few of those per address,
// and every open window would take one.
internal static class WiringRoutes
{
    internal const string Follow = "/api/wiring/follow";
    private const int MaxMessage = 512 * 1024, MaxPages = 64, MaxBacklog = 4096;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    // Input and Output are JSON texts of their own. A value one application wrote badly fails that call alone.

    // A browser cannot add a header to a socket. It says who it is in its first message instead, and only this
    // address's own pages get that far: the origin is always sent and has to match.
    internal static bool Opening(HttpContext context, string origin) =>
        context.WebSockets.IsWebSocketRequest && context.Request.Path == Follow &&
        context.Request.Headers.Origin.ToString() == origin;

    internal static void Map(WebApplication app, LocalAccess access, ApplicationCenter center)
    {
        static void Trusted(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED",403);
        }

        app.MapGet("/api/wiring", () => Results.Json(center.WiringState(), HostJsonContext.Strict.WiringView));
        // M5 #135, R-90..R-93. Read-only ownership view of the three workbench modules.
        app.MapGet("/api/workbench/modules", () => Results.Json(center.WorkbenchModules(), HostJsonContext.Strict.WorkbenchModulesView));
        // R-30. Only the owner's own window. lg can read a wiring and never make one.
        app.MapPost("/api/wiring/confirm", (WiringChange input,HttpRequest request) =>
        {
            Trusted(request);
            return Results.Json(center.ConfirmWiring(input), HostJsonContext.Strict.WiringView);
        });
        app.MapPost("/api/wiring/revoke", (WiringChange input,HttpRequest request) =>
        {
            Trusted(request);
            return Results.Json(center.RevokeWiring(input), HostJsonContext.Strict.WiringView);
        });
        app.MapGet(Follow, async (HttpContext context) =>
        {
            if (!context.WebSockets.IsWebSocketRequest) throw new HostError("BAD_INPUT",400);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,app.Lifetime.ApplicationStopping);
            try { await ServeAsync(socket,access,center,stop); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or JsonException or IOException) { }
            finally { socket.Abort(); }
        });
    }

    private static async Task<WiringMessage?> ReceiveAsync(WebSocket socket, byte[] buffer, CancellationToken token)
    {
        var length = 0;
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(length),token);
            if (part.MessageType != WebSocketMessageType.Text) return null;
            length += part.Count;
            if (part.EndOfMessage) return JsonSerializer.Deserialize(buffer.AsSpan(0,length),HostJsonContext.Strict.WiringMessage);
            if (length == buffer.Length) return null;
        }
    }

    private static async Task ServeAsync(WebSocket socket, LocalAccess access, ApplicationCenter center, CancellationTokenSource stop)
    {
        var buffer = new byte[MaxMessage];
        string session;
        using (var patience = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
        {
            patience.CancelAfter(Patience);
            if (await ReceiveAsync(socket,buffer,patience.Token) is not { Op:"hello",Session:{ } offered } || !access.Admits(offered)) return;
            session = offered;
        }
        // Not declared single-reader: that kind cannot say how far behind the window is.
        var outgoing = Channel.CreateUnbounded<WiringFrame>();
        var pages = new Dictionary<string,WiringPage>(StringComparer.Ordinal);
        outgoing.Writer.TryWrite(new("hello"));
        var writing = WriteAsync();
        try
        {
            while (await ReceiveAsync(socket,buffer,stop.Token) is { } message && access.Admits(session))
            {
                if (message.Page is not { Length: > 0 and <= 64 } id || outgoing.Reader.Count > MaxBacklog) return;
                if (message.Op == "attend") Attend(id,message);
                else if (pages.TryGetValue(id,out var page)) Handle(id,page,message);
                // A page that was refused or has just left. Its call never reached anyone.
                else if (message.Op is "call" or "connections" or "worker") outgoing.Writer.TryWrite(new("result",id,message.Id,Error:"DENIED"));
            }
        }
        finally
        {
            foreach (var page in pages.Values) center.LeaveWiring(page);
            await stop.CancelAsync();
            await writing;
        }

        async Task WriteAsync()
        {
            try
            {
                await foreach (var frame in outgoing.Reader.ReadAllAsync(stop.Token))
                {
                    if (!access.Admits(session)) break;
                    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame,HostJsonContext.Compact.WiringFrame),WebSocketMessageType.Text,true,stop.Token);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException) { }
            // A window that cannot be told anything does not serve anyone.
            finally { await stop.CancelAsync(); }
        }

        void Attend(string id, WiringMessage message)
        {
            foreach (var closed in pages.Where(p => p.Value.IsClosed).Select(p => p.Key).ToArray()) pages.Remove(closed);
            if (pages.ContainsKey(id) || pages.Count >= MaxPages) return;
            try
            {
                pages.Add(id,center.AttendWiring(message.Key ?? "",message.Generation,message.Token ?? "",request =>
                    outgoing.Writer.TryWrite(new("call",id,request.Id,request.Interface,request.Operation,request.Input.GetRawText(),CallerIdentity:request.CallerIdentity))));
            }
            catch (HostError error) { outgoing.Writer.TryWrite(new("refused",id,Error:error.Code)); }
        }

        void Handle(string id, WiringPage page, WiringMessage message)
        {
            switch (message.Op)
            {
                case "ready":
                    center.ReadyWiring(page);
                    break;
                case "leave":
                    pages.Remove(id);
                    center.LeaveWiring(page);
                    break;
                case "answer":
                    center.AnswerWiring(page,message.Id,Parse(message.Output));
                    break;
                case "call":
                    _ = CallAsync(id,message,input =>
                        center.CallWiringAsync(page,message.Interface ?? "",message.Operation ?? "",input,message.Connection));
                    break;
                // R-39. Its own worker, and only that one: there is nothing to name.
                case "worker":
                    _ = CallAsync(id,message,input => center.CallWorkerAsync(page,message.Operation ?? "",input));
                    break;
                case "connections":
                    try
                    {
                        outgoing.Writer.TryWrite(new("result",id,message.Id,Output:JsonSerializer.Serialize(
                            center.WiringConnections(page,message.Interface ?? ""),HostJsonContext.Strict.WiringConnectionArray)));
                    }
                    catch (HostError error) { Refuse(id,message,error.Code); }
                    break;
            }
        }

        // R-36. Accepted here in order, then awaited apart from this window's other messages.
        async Task CallAsync(string id, WiringMessage message, Func<JsonElement,Task<JsonElement>> ask)
        {
            try
            {
                var output = await ask(Parse(message.Input) ?? throw new HostError("BAD_INPUT",400));
                outgoing.Writer.TryWrite(new("result",id,message.Id,Output:output.GetRawText()));
            }
            catch (HostError error) { Refuse(id,message,error.Code); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                Refuse(id,message,"UNAVAILABLE");
            }
        }

        // Only the code and the interface name. Who the other side is stays with the owner.
        void Refuse(string id, WiringMessage message, string code) =>
            outgoing.Writer.TryWrite(new("result",id,message.Id,message.Interface,Error:code));
    }

    private static JsonElement? Parse(string? text)
    {
        if (text == null) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }
}
