using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.ExternalAgents;
using Longe.LocalStorage;

namespace LongePlugins.NativeMcp;

/// <summary>原生 CLI 的私有 MCP 启动数据；源码链接到两个 provider，不持有跨插件静态状态。</summary>
internal sealed class NativeMcpConfiguration(ExternalAgentSessionSpec spec) : IDisposable
{
    private readonly object _cleanupGate = new();
    private string? _directory;
    private LocalPathIdentity? _identity;
    public string? Path { get; private set; }

    public JsonObject? CodexConfig()
        => spec.McpServers is not { Count: > 0 } ? null : new JsonObject { ["mcp_servers"] = Servers(codex: true) };

    public async ValueTask CreateClaudeFileAsync(CancellationToken cancellation)
    {
        if (spec.McpServers is not { Count: > 0 }) return;
        var json = new JsonObject { ["mcpServers"] = Servers(codex: false) };
        _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "longe-native-mcp-" + Guid.NewGuid().ToString("N"));
        OwnerOnlyPath.EnsureDirectory(_directory);
        _identity = OwnerOnlyPath.CaptureDirectory(_directory);
        Path = System.IO.Path.Combine(_directory, "mcp.json");
        try
        {
            await AtomicFile.WriteAsync(Path, (stream, token) => stream.WriteAsync(Encoding.UTF8.GetBytes(json.ToJsonString()), token), cancellation: cancellation).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            try { Dispose(); } catch (Exception cleanup) { failure.Data["NativeMcpCleanupFailure"] = cleanup; }
            throw;
        }
    }

    private JsonObject Servers(bool codex)
    {
        var servers = new JsonObject();
        foreach (var server in spec.McpServers!)
        {
            if (string.IsNullOrWhiteSpace(server.Name) || servers.ContainsKey(server.Name)) throw new ArgumentException("invalid or duplicate MCP server name");
            if (!server.Url.IsAbsoluteUri || !server.Url.IsLoopback || server.Url.Scheme is not ("http" or "https")) throw new ArgumentException("scoped MCP requires a loopback HTTP endpoint");
            var entry = new JsonObject { ["url"] = server.Url.AbsoluteUri };
            if (codex) entry["required"] = true;
            else entry["type"] = "http";
            entry[codex ? "http_headers" : "headers"] = JsonSerializer.SerializeToNode(server.Headers ?? new Dictionary<string, string>());
            servers.Add(server.Name, entry);
        }
        return servers;
    }

    public JsonObject Redact(JsonObject message)
    {
        var copy = (JsonObject)message.DeepClone();
        Visit(copy);
        return copy;
        void Visit(JsonNode node)
        {
            if (node is JsonObject obj)
                foreach (var key in obj.Select(pair => pair.Key).ToArray()) RedactChild(obj[key], value => obj[key] = value);
            else if (node is JsonArray array)
                for (var i = 0; i < array.Count; i++) { var index = i; RedactChild(array[index], value => array[index] = value); }
        }
        void RedactChild(JsonNode? child, Action<JsonNode> replace)
        {
            if (child is JsonValue value && value.TryGetValue<string>(out var text))
            {
                text = RedactText(text);
                replace(JsonValue.Create(text)!);
            }
            else if (child is not null) Visit(child);
        }
    }

    public string RedactText(string text)
    {
        foreach (var header in spec.McpServers?.SelectMany(server => server.Headers?.Values ?? []) ?? [])
        {
            if (header.Length == 0) continue;
            text = text.Replace(header, "[redacted]", StringComparison.Ordinal);
            if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && header.Length > 7)
                text = text.Replace(header[7..], "[redacted]", StringComparison.Ordinal);
        }
        return text;
    }

    public void Dispose()
    {
        lock (_cleanupGate)
        {
            if (_directory is null || _identity is null) return;
            OwnerOnlyPath.DeletePrivateTree(_directory, _identity);
            _directory = null;
        }
    }
}
