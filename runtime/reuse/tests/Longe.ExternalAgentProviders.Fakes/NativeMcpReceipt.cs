using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Text.RegularExpressions;

static class NativeMcpReceipt
{
    // 测试进程只读取本次合成native MCP配置；不读取用户凭据，不把token/config写到receipt或stdout。
    public static async ValueTask<string> CallEchoAsync(JsonNode? configuration, string provider, string prompt)
    {
        var server = configuration![provider == "codex" ? "mcp_servers" : "mcpServers"]!.AsObject().First().Value!;
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        foreach (var header in server[provider == "codex" ? "http_headers" : "headers"]!.AsObject())
            http.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value!.GetValue<string>());
        var nonce = Regex.Match(prompt, "LONGE_MCP_[0-9a-f]{32}").Value;
        if (nonce.Length == 0) throw new InvalidOperationException("fixture nonce absent");
        using var request = new StringContent(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = "native-fake",
            method = "tools/call",
            @params = new { name = "echo", arguments = new { nonce } }
        }), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(server["url"]!.GetValue<string>(), request);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (body.RootElement.GetProperty("result").GetProperty("isError").GetBoolean())
            throw new InvalidOperationException("real MCP echo was denied");
        return body.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    public static void Write(string path, object receipt)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
        JsonSerializer.Serialize(file, receipt);
    }
}
