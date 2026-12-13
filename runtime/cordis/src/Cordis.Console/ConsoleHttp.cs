using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Scripting;
using Microsoft.AspNetCore.Http;

namespace Cordis.Console;

/// <summary>共享 ConsoleApi 的 HTTP 编码，不负责宿主的认证/信任策略。</summary>
public static class ConsoleHttp
{
    /// <summary>两个宿主唯一的控制 API 前缀。</summary>
    public const string Prefix = "/api/cordis";

    /// <summary>只派发明确实现的操作；订阅绑定请求取消。</summary>
    public static async Task HandleAsync(HttpContext http, ConsoleApi api, CancellationToken owner = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, owner);
        var operation = (http.Request.Path.Value ?? string.Empty)[Prefix.Length..].TrimStart('/');
        if (operation == "events" && HttpMethods.IsGet(http.Request.Method))
        {
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-store";
            // 续读游标：显式 ?from= 优先，其次 SSE 标准的 Last-Event-ID 头。
            var fromHeader = http.Request.Headers["Last-Event-ID"].FirstOrDefault();
            var fromQuery = http.Request.Query["from"].FirstOrDefault();
            var fromText = fromQuery is { Length: > 0 } ? fromQuery : fromHeader;
            var fromSeq = long.TryParse(fromText, out var parsed) && parsed >= 0 ? parsed : 0L;
            var epoch = http.Request.Query["epoch"].FirstOrDefault();
            try
            {
                await foreach (var item in api.EventsAsync(fromSeq, epoch, lifetime.Token).ConfigureAwait(false))
                {
                    // ledger 事实带单调 seq 作为 SSE id：断线重连时浏览器原生 Last-Event-ID。
                    var id = item.Seq > 0 ? $"id: {item.Seq}\n" : string.Empty;
                    await http.Response.WriteAsync($"{id}event: {item.Event}\ndata: {item.Data?.ToJsonString() ?? "null"}\n\n", lifetime.Token).ConfigureAwait(false);
                    await http.Response.Body.FlushAsync(lifetime.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            return;
        }
        if (!ConsoleApi.Operations.Contains(operation)) { http.Response.StatusCode = 404; return; }
        var read = operation == "state";
        if (read ? !HttpMethods.IsGet(http.Request.Method) : !HttpMethods.IsPost(http.Request.Method))
        { http.Response.StatusCode = 405; http.Response.Headers.Allow = read ? "GET" : "POST"; return; }
        try
        {
            var body = read ? new JsonObject() : await JsonNode.ParseAsync(http.Request.Body, cancellationToken: lifetime.Token).ConfigureAwait(false) as JsonObject
                ?? throw new ArgumentException("The request body must be an object.");
            var result = await api.InvokeAsync(operation, body, lifetime.Token).ConfigureAwait(false);
            http.Response.ContentType = "application/json; charset=utf-8";
            http.Response.Headers.CacheControl = "no-store";
            await http.Response.WriteAsync(result?.ToJsonString() ?? "null", lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is ScriptCompilationException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        {
            http.Response.StatusCode = error is UnauthorizedAccessException ? 403 : 400;
            await http.Response.WriteAsJsonAsync(new { error = error.Message }, lifetime.Token).ConfigureAwait(false);
        }
    }
}
