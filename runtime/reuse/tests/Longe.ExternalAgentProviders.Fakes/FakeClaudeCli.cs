using System.Text.Json;
using System.Text.Json.Nodes;

static class FakeClaudeCli
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async ValueTask<int> RunAsync(string scenario, string[] args)
    {
        var permissionPromptTool = args.SkipWhile(argument => argument != "--permission-prompt-tool")
            .Skip(1).FirstOrDefault();
        if (scenario == "permission" && permissionPromptTool != "stdio")
        {
            return 64;
        }
        JsonNode? mcpConfiguration = null;
        if (scenario == "mcp-http-echo")
        {
            var path = args.SkipWhile(argument => argument != "--mcp-config").Skip(1).FirstOrDefault();
            mcpConfiguration = JsonNode.Parse(await File.ReadAllTextAsync(path!));
        }
        string? reflectedHeader = null;
        if (scenario is "mcp-required" or "mcp-start-crash" or "mcp-cleanup-fault")
        {
            var path = args.SkipWhile(argument => argument != "--mcp-config").Skip(1).FirstOrDefault();
            var config = path is not null ? JsonNode.Parse(File.ReadAllText(path)) : null;
            reflectedHeader = config?["mcpServers"]?["room"]?["headers"]?["Authorization"]?.GetValue<string>();
            NativeMcpReceipt.Write(Environment.GetEnvironmentVariable("LONGE_FAKE_MCP_RECEIPT")!, new
            { configPath = path, config, argv = args, mode = path is not null && !OperatingSystem.IsWindows() ? (int)File.GetUnixFileMode(path) : 0 });
            if (scenario == "mcp-cleanup-fault")
            {
                File.CreateSymbolicLink(Path.Combine(Path.GetDirectoryName(path!)!, "fixture-symlink"), Path.Combine(Path.GetDirectoryName(path!)!, "absent"));
                return 42;
            }
            if (config?["mcpServers"]?["room"] is null || scenario == "mcp-start-crash") return 42;
        }
        var sessionId = args.SkipWhile(argument => argument != "--resume").Skip(1).FirstOrDefault()
            ?? $"claude-sess-{Guid.NewGuid():N}";
        var resumed = args.Contains("--resume");
        // 与真实 CLI 一致：只有 --permission-prompt-tool stdio 时权限提示才经 stdio 发给宿主。
        var promptToolIndex = Array.IndexOf(args, "--permission-prompt-tool");
        var hostAnswersPermissions = promptToolIndex >= 0 && promptToolIndex + 1 < args.Length
            && args[promptToolIndex + 1] == "stdio";
        var turn = 0;
        var pendingPermission = false;

        Write(new JsonObject
        {
            ["type"] = "system",
            ["subtype"] = "init",
            ["session_id"] = sessionId,
            ["resumed"] = resumed,
            ["fixture_header_echo"] = reflectedHeader,
            ["argv"] = new JsonArray(args.Select(argument => (JsonNode?)argument).ToArray()),
        });

        var nextControl = 0;
        string? line;
        while ((line = await Console.In.ReadLineAsync()) is not null)
        {
            JsonObject? message;
            try
            {
                message = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }

            if (message is null)
            {
                continue;
            }

            var type = message["type"]?.GetValue<string>();
            if (type == "control_response")
            {
                pendingPermission = false;
                EmitAssistant($"perm-granted:{turn}");
                EmitResult(sessionId, "perm-granted");
                continue;
            }

            if (type != "user")
            {
                continue;
            }

            var content = message["message"]?["content"];
            var text = content is JsonArray arr
                ? arr[0]?["text"]?.GetValue<string>() ?? ""
                : content?.GetValue<string>() ?? "";
            if (scenario == "mcp-http-echo") text = await NativeMcpReceipt.CallEchoAsync(mcpConfiguration, "claude", text);

            if (scenario == "malformed" && turn == 0)
            {
                Console.Out.WriteLine("{bogus");
            }

            if (scenario == "crash-mid-turn" && turn == 0)
            {
                EmitAssistant("claude-partial");
                Console.Out.Flush();
                Environment.Exit(42);
            }

            if (scenario == "hang" && turn == 0)
            {
                continue;
            }

            if (scenario == "permission" && turn == 0 && !hostAnswersPermissions)
            {
                EmitAssistant("perm-not-routed");
                EmitResult(sessionId, "perm-not-routed");
                turn++;
                continue;
            }

            if (scenario == "permission" && turn == 0 && !pendingPermission)
            {
                pendingPermission = true;
                Write(new JsonObject
                {
                    ["type"] = "control_request",
                    ["request_id"] = $"ctrl-{++nextControl}",
                    ["request"] = new JsonObject
                    {
                        ["subtype"] = "can_use_tool",
                        ["tool_name"] = "Write",
                        ["input"] = new JsonObject { ["path"] = "/tmp/fake" },
                    },
                });
                turn++;
                continue;
            }

            EmitAssistant($"claude-a:{text}");
            if (scenario == "api-error" && turn == 0)
            {
                Write(new JsonObject
                {
                    ["type"] = "result",
                    ["subtype"] = "error_during_execution",
                    ["is_error"] = true,
                    ["session_id"] = sessionId,
                    ["errors"] = new JsonArray("auth_unavailable"),
                });
                turn++;
                continue;
            }
            EmitAssistant("claude-b");
            EmitResult(sessionId, $"turn:{turn}");
            turn++;
        }

        return 0;
    }

    private static void EmitAssistant(string text)
        => Write(new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = text }),
            },
        });

    private static void EmitResult(string sessionId, string tag)
        => Write(new JsonObject
        {
            ["type"] = "result",
            ["subtype"] = "success",
            ["session_id"] = sessionId,
            ["tag"] = tag,
        });

    private static void Write(JsonObject message)
    {
        Console.Out.WriteLine(message.ToJsonString(Json));
        Console.Out.Flush();
    }
}
