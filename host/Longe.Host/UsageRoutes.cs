using System.Text.Json;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

// D-43 / R-33. Trusted Host entry point for the Workbench "用量与额度" modal and sidebar monitor.
// Sits behind LocalServer's loopback, origin, and bearer checks; accepts only the trusted UI client
// with a live workbench lease carrying models@1, enforces a 64 KiB body cap, and maps UsageException
// cleanly without leaking credentials or provider raw responses.
internal static class UsageRoutes
{
    private const int MaxBodyBytes = 65536;

    internal static void Map(WebApplication app, ApplicationCenter center)
    {
        app.MapPost("/api/usage", async (HttpContext http, CancellationToken cancellation) =>
        {
            if (http.Request.Headers["X-Longe-Client"] != "ui")
                return LocalServer.Error("DENIED", 403);
            if (http.Request.ContentLength > MaxBodyBytes)
                return UsageError(413, "too_large", "请求不能超过 64 KiB。");

            using var body = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var read = await http.Request.Body.ReadAsync(buffer, cancellation).ConfigureAwait(false);
                if (read == 0) break;
                if (body.Length + read > MaxBodyBytes)
                    return UsageError(413, "too_large", "请求不能超过 64 KiB。");
                body.Write(buffer, 0, read);
            }

            ServiceRequest call;
            try
            {
                using var parsed = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
                var root = parsed.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return UsageError(400, "invalid", "请求格式不正确。");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in root.EnumerateObject())
                    if (prop.Name is not ("key" or "generation" or "token" or "operation" or "input") || !seen.Add(prop.Name))
                        return UsageError(400, "invalid", "请求包含不允许的字段。");
                if (!root.TryGetProperty("key", out var keyEl) || keyEl.ValueKind != JsonValueKind.String
                    || !root.TryGetProperty("generation", out var genEl) || genEl.ValueKind != JsonValueKind.Number || !genEl.TryGetInt64(out var generation)
                    || !root.TryGetProperty("token", out var tokenEl) || tokenEl.ValueKind != JsonValueKind.String
                    || !root.TryGetProperty("input", out var inputEl) || inputEl.ValueKind != JsonValueKind.Object)
                    return UsageError(400, "invalid", "缺少必要的请求字段。");
                if (root.TryGetProperty("operation", out var opEl) && (opEl.ValueKind != JsonValueKind.String || opEl.GetString() != "usage"))
                    return UsageError(400, "invalid", "不支持此操作。");
                call = new ServiceRequest(keyEl.GetString()!, generation, tokenEl.GetString()!, "usage", inputEl.Clone());
            }
            catch (JsonException)
            {
                return UsageError(400, "invalid", "请求 JSON 格式不正确。");
            }

            try
            {
                var result = await center.UsageAsync(call, cancellation).ConfigureAwait(false);
                return result is JsonElement el
                    ? Results.Json(el, HostJsonContext.Web.JsonElement)
                    : Results.Json(result, HostJsonContext.ResolveStrict(result.GetType()));
            }
            catch (UsageException error)
            {
                var (status, code, message) = error.Code switch
                {
                    "conflict" => (409, "conflict", "账号已被修改，请刷新后重试。"),
                    "not-found" => (404, "not_found", "账号不存在。"),
                    "rate-limited" => (429, "rate_limited", "刷新过于频繁，请稍后重试。"),
                    "no-keychain" => (503, "no_keychain", "当前环境缺少设备安全存储，无法保存手动账号凭据。"),
                    "storage" => (503, "storage", "本机保存的用量账号记录读不出来，原文件没有改动。"),
                    "bad-input" => (400, "invalid", "账号或请求字段不正确，请检查后重试。"),
                    _ => (503, "unavailable", "用量服务暂时不可用，请稍后重试。"),
                };
                return UsageError(status, code, message);
            }
            catch (HostError error)
            {
                return LocalServer.Error(error.Code, error.HttpStatus);
            }
            catch (Longe.Agent.DeskError error)
            {
                return LocalServer.Error(error.Code, error.Code == "DENIED" ? 403 : 409);
            }
        });
    }

    private static IResult UsageError(int status, string code, string message) =>
        Results.Json(new UsageErrorPayload(code, message, new UsageErrorDetailPayload(code, message)),
            HostJsonContext.Web.UsageErrorPayload, statusCode: status);
}
