using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Cordis.Console;

/// <summary>同一构建输出内嵌到 Cordis；两个宿主没有各自的前端源码。</summary>
public static class ConsoleClientAssets
{
    /// <summary>平台模块的真实浏览器工厂，不是动态 C# 源码。</summary>
    public const string ModuleId = "@longe/client-cordis-console";
    /// <summary>共享内嵌面板资源名称。</summary>
    public const string ModuleResource = "consoleclient/console.js";

    /// <summary>
    /// #194 拆分出的五个面板模块：(roster id, 内嵌资源名)。每个都声明 inject 边到
    /// <see cref="ModuleId"/>（壳先提供 <c>cordis.console.panels</c>/<c>cordis.console.store</c>），
    /// 顺序即注册顺序。
    /// </summary>
    public static readonly IReadOnlyList<(string Id, string Resource)> PanelModules =
    [
        ("@longe/client-cordis-composition", "consoleclient/panels/composition.js"),
        ("@longe/client-cordis-fibers", "consoleclient/panels/fibers.js"),
        ("@longe/client-cordis-services", "consoleclient/panels/services.js"),
        ("@longe/client-cordis-hmr", "consoleclient/panels/hmr.js"),
        ("@longe/client-cordis-events", "consoleclient/panels/events.js"),
        ("@longe/client-cordis-scopes", "consoleclient/panels/scopes.js"),
        ("@longe/client-cordis-scenarios", "consoleclient/panels/scenarios.js"),
        ("@longe/client-cordis-health", "consoleclient/panels/health.js"),
        ("@longe/client-cordis-log", "consoleclient/panels/log.js"),
    ];

    /// <summary>进程级单例（#152 盘点）：内嵌 manifest 是程序集的不可变内容派生缓存，
    /// 不按 root Context 键控——没有跨 composition 的可变语义。</summary>
    private static readonly Lazy<HashSet<string>> RecordedPaths = new(() =>
    {
        using var stream = typeof(ConsoleClientAssets).Assembly.GetManifestResourceStream("consoleclient/.manifest.json")
            ?? throw new InvalidOperationException("The shared console asset manifest is missing.");
        using var manifest = JsonDocument.Parse(stream);
        return manifest.RootElement.GetProperty("files").EnumerateArray()
            .Select(item => item.GetString() ?? throw new InvalidOperationException("Invalid console asset manifest."))
            .ToHashSet(StringComparer.Ordinal);
    });

    /// <summary>读取共享壳；固定 manifest 仍启动上游 AppWebEntry。</summary>
    public static string Index() => Encoding.UTF8.GetString(Read("index.html")
        ?? throw new InvalidOperationException("Shared console build is missing."));

    /// <summary>只读取内嵌精确路径；不碰磁盘，也不接受目录穿越。</summary>
    public static byte[]? Read(string path)
    {
        if (path.Contains('\\') || path.Split('/').Any(segment => segment is ".." or "." or "")) return null;
        if (!RecordedPaths.Value.Contains(path)) return null;
        using var stream = typeof(ConsoleClientAssets).Assembly.GetManifestResourceStream("consoleclient/" + path);
        if (stream is null) return null;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>精确资源名、内容 ETag 与条件读取；从来不降级到旧客户端。</summary>
    public static async Task ServeAsync(HttpContext http, string path)
    {
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method)) { http.Response.StatusCode = 405; return; }
        var bytes = Read(path);
        if (bytes is null) { http.Response.StatusCode = 404; return; }
        http.Response.ContentType = Path.GetExtension(path) switch
        {
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".html" => "text/html; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".woff2" => "font/woff2",
            ".woff" => "font/woff",
            ".ttf" => "font/ttf",
            _ => "application/json; charset=utf-8"
        };
        var etag = '"' + Convert.ToHexStringLower(SHA256.HashData(bytes)) + '"';
        http.Response.Headers.ETag = etag;
        http.Response.Headers.CacheControl = path == "index.html" ? "no-store" : "no-cache";
        if (http.Request.Headers.IfNoneMatch.Any(value => value == etag)) { http.Response.StatusCode = 304; return; }
        http.Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(http.Request.Method)) await http.Response.Body.WriteAsync(bytes, http.RequestAborted).ConfigureAwait(false);
    }
}
