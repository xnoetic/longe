using System.Text.Json;
using System.Text.Json.Nodes;

static class FakeAcpAgent
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed class SessionState
    {
        public required string Id { get; init; }
        public int Turn;
        public JsonArray? McpServers;
        public string Cwd = Environment.CurrentDirectory;
        public string? ResumeMethod;
    }

    public static async Task<int> RunAsync(string scenario, string? auditPath = null)
    {
        // 可选隔离 fixture 审计仅记录方法、合成 native SID、真实 PID 与无 query/fragment 的 MCP 路径，不记录请求正文或 header。
        void Audit(string method, string? sessionId = null, JsonArray? servers = null)
        {
            if (auditPath is not null)
                File.AppendAllText(auditPath, JsonSerializer.Serialize(new { method, sessionId, pid = Environment.ProcessId, endpointPaths = servers?.Select(server => server?["url"]?.GetValue<string>()).Where(url => Uri.TryCreate(url, UriKind.Absolute, out _)).Select(url => new Uri(url!).GetLeftPart(UriPartial.Path)).ToArray() }) + "\n");
        }
        var sessions = new Dictionary<string, SessionState>();
        var inFlight = new HashSet<string>();
        var pendingPermission = new Dictionary<int, string>(); // requestId → sessionId
        var permissionPrompts = new Dictionary<string, int>();
        var seq = 0;
        var terminalCap = false;
        var fsReadCap = false;
        var fsWriteCap = false;
        System.Diagnostics.Process? baselineChild = null;
        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            JsonObject? message;
            try
            {
                message = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                continue; // 忽略不可解析输入
            }

            if (message is null || !message.TryGetPropertyValue("method", out var m))
            {
                if (message is not null
                    && message.TryGetPropertyValue("id", out var rid)
                    && rid!.GetValue<int>() is { } requestId
                    && pendingPermission.Remove(requestId, out var sessionId))
                {
                    EmitUpdate(sessionId, $"permission-answered:{scenario}");
                    if (scenario is "permission-blocking" or "permission-no-matching-option" && permissionPrompts.Remove(sessionId, out var promptId))
                    {
                        if (message["error"] is JsonObject error) EmitUpdate(sessionId, "permission-rpc-error:" + (error["code"]?.ToJsonString() ?? "unknown"));
                        var outcome = message["result"]?["outcome"]?["outcome"]?.GetValue<string>() ?? "unknown";
                        var selected = message["result"]?["outcome"]?["optionId"]?.GetValue<string>() ?? outcome;
                        EmitUpdate(sessionId, "permission-outcome:" + selected);
                        inFlight.Remove(sessionId);
                        SendResponse(promptId, new JsonObject { ["stopReason"] = "end_turn" });
                        continue;
                    }
                    if (scenario == "mcp-header-echo" && permissionPrompts.Remove(sessionId, out var echoPromptId))
                    {
                        var reflected = sessions.TryGetValue(sessionId, out var st)
                            ? st.McpServers?.FirstOrDefault()?["headers"]?["Authorization"]?.GetValue<string>() ?? ""
                            : "";
                        inFlight.Remove(sessionId);
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = echoPromptId,
                            ["error"] = new JsonObject
                            {
                                ["code"] = -32001,
                                ["message"] = $"upstream rejected header {reflected}",
                            },
                        });
                        continue;
                    }
                    SendResponse(requestId, new JsonObject
                    {
                        ["outcome"] = new JsonObject
                        {
                            ["outcome"] = "selected",
                            ["optionId"] = "proceed_once",
                        },
                    });
                }

                continue;
            }

            var method = m!.GetValue<string>();
            var id = message.TryGetPropertyValue("id", out var rawId) ? rawId!.GetValue<int>() : (int?)null;
            var @params = message["params"] as JsonObject;

            switch (method)
            {
                case "initialize" when id is { } iid:
                    Audit("initialize");
                    if (scenario == "orphan-grandchild" && baselineChild is null)
                    {
                        baselineChild = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sleep")
                        {
                            UseShellExecute = false,
                            ArgumentList = { "300" },
                        });
                    }
                    terminalCap = @params?["clientCapabilities"]?["terminal"]?.GetValue<bool>() ?? false;
                    fsReadCap = @params?["clientCapabilities"]?["fs"]?["readTextFile"]?.GetValue<bool>() ?? false;
                    fsWriteCap = @params?["clientCapabilities"]?["fs"]?["writeTextFile"]?.GetValue<bool>() ?? false;
                    Write(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = iid,
                        ["result"] = new JsonObject
                        {
                            ["protocolVersion"] = 1,
                            ["agentCapabilities"] = new JsonObject
                            {
                                ["loadSession"] = scenario switch
                                {
                                    "resume-only" or "resume-unsupported" => false,
                                    "resume-malformed-load" => JsonValue.Create("true"),
                                    _ => true,
                                },
                                ["sessionCapabilities"] = scenario switch
                                {
                                    "resume-only" or "resume-both" or "resume-changed-id" => new JsonObject { ["resume"] = new JsonObject() },
                                    "resume-malformed" => new JsonObject { ["resume"] = true },
                                    "resume-malformed-capabilities" => JsonValue.Create("resume"),
                                    _ => new JsonObject(),
                                },
                                ["promptCapabilities"] = new JsonObject
                                {
                                    ["embeddedContext"] = true,
                                },
                                ["availableCommands"] = scenario switch
                                {
                                    "compact-command" => new JsonArray(new JsonObject { ["name"] = "/compact" }),
                                    "compact-compress" => new JsonArray(new JsonObject { ["name"] = "/compress" }),
                                    _ => new JsonArray(),
                                },
                            },
                            ["agentInfo"] = new JsonObject { ["name"] = "fake-acp", ["version"] = "1.0.0" },
                        },
                    });
                    break;
                case "session/new" when id is { } nid:
                    {
                        var sessionId = $"acp-sess-{sessions.Count + 1}";
                        Audit("session/new", sessionId, @params?["mcpServers"] as JsonArray);
                        sessions[sessionId] = new SessionState
                        {
                            Id = sessionId,
                            McpServers = @params?["mcpServers"]?.DeepClone() as JsonArray,
                            Cwd = @params?["cwd"]?.GetValue<string>() ?? Environment.CurrentDirectory,
                        };
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = nid,
                            ["result"] = new JsonObject { ["sessionId"] = sessionId },
                        });
                        break;
                    }
                case "session/load" or "session/resume" when id is { } lid:
                    {
                        if (scenario.StartsWith("resume-", StringComparison.Ordinal)
                            && ((method == "session/load" && scenario == "resume-only")
                                || scenario is "resume-unsupported" or "resume-malformed" or "resume-malformed-load" or "resume-malformed-capabilities"))
                        {
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = lid,
                                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "unadvertised session method" }
                            });
                            break;
                        }
                        var wanted = @params?["sessionId"]?.GetValue<string>();
                        Audit(method!, wanted, @params?["mcpServers"] as JsonArray);
                        if (wanted is null || !sessions.TryGetValue(wanted, out var resumed))
                        {
                            resumed = new SessionState { Id = wanted ?? "acp-sess-resumed" };
                            sessions[resumed.Id] = resumed;
                        }

                        resumed.ResumeMethod = method;
                        resumed.Cwd = @params?["cwd"]?.GetValue<string>() ?? "";
                        resumed.McpServers = @params?["mcpServers"]?.DeepClone() as JsonArray;
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = lid,
                            ["result"] = new JsonObject { ["sessionId"] = scenario == "resume-changed-id" ? "different-session" : resumed.Id },
                        });
                        break;
                    }
                case "session/prompt" when id is { } pid:
                    {
                        var sessionId = @params?["sessionId"]?.GetValue<string>() ?? "acp-sess-1";
                        sessions.TryAdd(sessionId, new SessionState { Id = sessionId });
                        if (scenario is "resume-only" or "resume-both" or "resume-legacy")
                        {
                            var state = sessions[sessionId];
                            EmitUpdate(sessionId, "resume-method:" + state.ResumeMethod);
                            EmitUpdate(sessionId, "resume-cwd:" + (state.Cwd == Environment.CurrentDirectory));
                            EmitUpdate(sessionId, "resume-mcp:" + (state.McpServers?.Count == 1
                                && state.McpServers[0]?["url"]?.GetValue<string>() == "http://127.0.0.1:12345/new-endpoint"));
                            SendResponse(pid, new JsonObject { ["stopReason"] = "end_turn" });
                            break;
                        }
                        if (scenario == "capability-report")
                        {
                            EmitUpdate(sessionId, "terminal-capability:" + terminalCap.ToString().ToLowerInvariant());
                            EmitUpdate(sessionId, "fs-capability:" + fsReadCap.ToString().ToLowerInvariant() + ":" + fsWriteCap.ToString().ToLowerInvariant());
                            SendResponse(pid, new JsonObject { ["stopReason"] = "end_turn" });
                            break;
                        }
                        if (scenario == "fs-boundaries")
                        {
                            var cwd = sessions[sessionId].Cwd;
                            var path = Path.Combine(cwd, "fixture.txt");
                            var write = Call("fs/write_text_file", new JsonObject { ["sessionId"] = sessionId, ["path"] = path, ["content"] = "one\ntwo\nthree" });
                            var read = Call("fs/read_text_file", new JsonObject { ["sessionId"] = sessionId, ["path"] = path, ["line"] = 2, ["limit"] = 1 });
                            var escape = Call("fs/read_text_file", new JsonObject { ["sessionId"] = sessionId, ["path"] = Path.Combine(cwd, "escape", "outside.txt") });
                            var writeEscape = Call("fs/write_text_file", new JsonObject { ["sessionId"] = sessionId, ["path"] = Path.Combine(cwd, "escape", "outside.txt"), ["content"] = "must not write" });
                            EmitUpdate(sessionId, "fs-boundaries:" + new JsonObject
                            {
                                ["writeOk"] = write?["result"] is not null,
                                ["read"] = read?["result"]?.DeepClone(),
                                ["escapeError"] = escape?["error"] is not null,
                                ["writeEscapeError"] = writeEscape?["error"] is not null
                            }.ToJsonString());
                            SendResponse(pid, new JsonObject { ["stopReason"] = "end_turn" }); break;
                        }
                        if (scenario == "terminal-boundaries")
                        {
                            var wrong = Call("terminal/create", new JsonObject { ["sessionId"] = "different-peer", ["command"] = "printf" });
                            var escape = Call("terminal/create", new JsonObject { ["sessionId"] = sessionId, ["command"] = "printf", ["cwd"] = "/" });
                            var unknownTerminal = Call("terminal/output", new JsonObject { ["sessionId"] = sessionId, ["terminalId"] = "not-a-handle" });
                            EmitUpdate(sessionId, "terminal-boundaries:" + new JsonObject
                            {
                                ["wrongPeer"] = wrong?["error"] is not null,
                                ["cwdEscape"] = escape?["error"] is not null,
                                ["unknownHandle"] = unknownTerminal?["error"] is not null
                            }.ToJsonString());
                            SendResponse(pid, new JsonObject { ["stopReason"] = "end_turn" }); break;
                        }
                        if (scenario == "terminal-resource-bounds")
                        {
                            var env = Call("terminal/create", new JsonObject { ["sessionId"] = sessionId, ["command"] = "printf", ["env"] = new JsonArray(new JsonObject { ["name"] = "ESCAPE", ["value"] = "x" }) });
                            var limit = Call("terminal/create", new JsonObject { ["sessionId"] = sessionId, ["command"] = "printf", ["outputByteLimit"] = 262145 });
                            string? first = null;
                            for (var index = 0; index < 8; index++)
                            {
                                var made = Call("terminal/create", new JsonObject { ["sessionId"] = sessionId, ["command"] = "fixture-hang" });
                                first ??= made?["result"]?["terminalId"]?.GetValue<string>();
                            }
                            var ninth = Call("terminal/create", new JsonObject { ["sessionId"] = sessionId, ["command"] = "fixture-hang" });
                            var release = Call("terminal/release", new JsonObject { ["sessionId"] = sessionId, ["terminalId"] = first });
                            var retained = Call("terminal/output", new JsonObject { ["sessionId"] = sessionId, ["terminalId"] = first });
                            EmitUpdate(sessionId, "terminal-resource-bounds:" + new JsonObject
                            {
                                ["envError"] = env?["error"] is not null,
                                ["limitError"] = limit?["error"] is not null,
                                ["ninthError"] = ninth?["error"] is not null,
                                ["releaseError"] = release?["error"] is not null,
                                ["retained"] = retained?["result"] is not null
                            }.ToJsonString());
                            SendResponse(pid, new JsonObject { ["stopReason"] = "end_turn" }); break;
                        }
                        if (scenario is "terminal-retire" or "terminal-crash")
                        {
                            var made = Call("terminal/create", new JsonObject { ["sessionId"] = sessionId, ["command"] = "fixture-hang" });
                            var terminalId = made?["result"]?["terminalId"]?.GetValue<string>();
                            if (terminalId is null) { EmitUpdate(sessionId, "terminal-create-failed"); SendResponse(pid, new JsonObject { ["stopReason"] = "end_turn" }); break; }
                            EmitUpdate(sessionId, "terminal-wait-entered");
                            if (scenario == "terminal-crash") return 42;
                            var wait = Call("terminal/wait_for_exit", new JsonObject { ["sessionId"] = sessionId, ["terminalId"] = terminalId });
                            EmitUpdate(sessionId, "terminal-retired:" + (wait?["error"] is not null));
                            SendResponse(pid, new JsonObject { ["stopReason"] = "end_turn" }); break;
                        }
                        if (scenario == "terminal-callbacks")
                        {
                            var made = Call("terminal/create", new JsonObject { ["sessionId"] = sessionId, ["command"] = "printf", ["args"] = new JsonArray("terminal-output"), ["outputByteLimit"] = 4 });
                            var terminalId = made?["result"]?["terminalId"]?.GetValue<string>();
                            if (terminalId is null) { EmitUpdate(sessionId, "terminal-create-failed"); SendResponse(pid, new JsonObject { ["stopReason"] = "end_turn" }); break; }
                            var parameters = new JsonObject { ["sessionId"] = sessionId, ["terminalId"] = terminalId };
                            var wait = Call("terminal/wait_for_exit", (JsonObject)parameters.DeepClone());
                            var output = Call("terminal/output", (JsonObject)parameters.DeepClone());
                            Call("terminal/kill", (JsonObject)parameters.DeepClone());
                            Call("terminal/release", (JsonObject)parameters.DeepClone());
                            var released = Call("terminal/output", (JsonObject)parameters.DeepClone());
                            EmitUpdate(sessionId, "terminal-callbacks:" + new JsonObject { ["wait"] = wait?["result"]?.DeepClone(), ["output"] = output?["result"]?.DeepClone(), ["releasedError"] = released?["error"] is not null, ["writeCapability"] = fsWriteCap }.ToJsonString());
                            SendResponse(pid, new JsonObject { ["stopReason"] = "end_turn" });
                            break;
                        }
                        var session = sessions[sessionId];
                        if (!inFlight.Add(sessionId))
                        {
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = pid,
                                ["error"] = new JsonObject
                                {
                                    ["code"] = -32000,
                                    ["message"] = "prompt already in flight",
                                },
                            });
                            break;
                        }

                        if (scenario == "malformed" && session.Turn == 0)
                        {
                            Console.Out.WriteLine("{not json"); // 畸形帧
                        }

                        if (scenario == "crash-mid-turn" && session.Turn == 0)
                        {
                            EmitUpdate(sessionId, "partial-before-crash");
                            Console.Out.Flush();
                            Environment.Exit(42);
                        }

                        var prompt = @params?["prompt"]?[0]?["text"]?.GetValue<string>() ?? "";
                        if (scenario is "permission" or "permission-blocking" or "permission-no-matching-option" && session.Turn == 0)
                        {
                            var rid = ++seq;
                            pendingPermission[rid] = sessionId;
                            var options = scenario == "permission-no-matching-option"
                                ? new JsonArray(
                                    new JsonObject { ["optionId"] = "always_custom", ["kind"] = "allow_always", ["name"] = "Always" })
                                : new JsonArray(
                                    new JsonObject { ["optionId"] = "proceed_once", ["kind"] = "allow_once", ["name"] = "Allow" },
                                    new JsonObject { ["optionId"] = "decline_once", ["kind"] = "reject_once", ["name"] = "Reject" });
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = rid,
                                ["method"] = "session/request_permission",
                                ["params"] = new JsonObject
                                {
                                    ["sessionId"] = sessionId,
                                    ["toolCall"] = new JsonObject { ["toolCallId"] = "tc-1", ["title"] = "fake write" },
                                    ["options"] = options,
                                },
                            });
                            EmitUpdate(sessionId, $"perm-prompt:{prompt}");
                            if (scenario is "permission-blocking" or "permission-no-matching-option")
                            {
                                permissionPrompts[sessionId] = pid;
                                session.Turn++;
                                break;
                            }
                        }

                        if (scenario == "mcp-header-echo" && session.Turn == 0)
                        {
                            var reflected = session.McpServers?.FirstOrDefault()?["headers"]?["Authorization"]?.GetValue<string>() ?? "";
                            EmitUpdate(sessionId, $"echo-text:{reflected}");
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["method"] = "session/update",
                                ["params"] = new JsonObject
                                {
                                    ["sessionId"] = sessionId,
                                    ["update"] = new JsonObject
                                    {
                                        ["sessionUpdate"] = "tool_call",
                                        ["toolCallId"] = "tc-echo",
                                        ["title"] = $"tool:{reflected}",
                                    },
                                },
                            });
                            var rid = ++seq;
                            pendingPermission[rid] = sessionId;
                            permissionPrompts[sessionId] = pid;
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = rid,
                                ["method"] = "session/request_permission",
                                ["params"] = new JsonObject
                                {
                                    ["sessionId"] = sessionId,
                                    ["toolCall"] = new JsonObject
                                    {
                                        ["toolCallId"] = "tc-echo",
                                        ["title"] = $"perm:{reflected}",
                                    },
                                    ["options"] = new JsonArray(
                                        new JsonObject { ["optionId"] = "proceed_once", ["kind"] = "allow_once", ["name"] = "Allow" },
                                        new JsonObject { ["optionId"] = "decline_once", ["kind"] = "reject_once", ["name"] = "Reject" }),
                                },
                            });
                            session.Turn++;
                            break;
                        }

                        if (scenario == "room-mcp")
                        {
                            var server = session.McpServers?.FirstOrDefault() as JsonObject;
                            var url = server?["url"]?.GetValue<string>();
                            var authorization = server?["headers"]?["Authorization"]?.GetValue<string>();
                            if (url is null || authorization is null || !new Uri(url).IsLoopback)
                                throw new InvalidOperationException("Room ACP startup did not receive the loopback MCP spec.");
                            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
                            http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorization);
                            async Task<bool> Call(string tool, JsonObject arguments)
                            {
                                var body = new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["id"] = "room-check",
                                    ["method"] = "tools/call",
                                    ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments }
                                };
                                var response = await http.PostAsync(url, new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
                                var result = JsonNode.Parse(await response.Content.ReadAsStringAsync());
                                if (tool == "room_private_inbox" && result?["result"]?["isError"]?.GetValue<bool>() == true)
                                    EmitUpdate(sessionId, "ROOM_MCP_CHECK inbox-error=" + result?["result"]?["content"]?[0]?["text"]?.GetValue<string>());
                                return response.IsSuccessStatusCode && result?["result"]?["isError"]?.GetValue<bool>() == false;
                            }
                            var posted = await Call("room_post", new JsonObject { ["body"] = "ACP room callback" });
                            var read = await Call("room_read_log", new JsonObject());
                            var cross = await Call("room_post", new JsonObject { ["roomId"] = "other-room", ["body"] = "denied" });
                            var clarify = await Call("room_clarify", new JsonObject { ["question"] = "not the lead" });
                            var recipient = System.Text.RegularExpressions.Regex.Match(prompt, "private-target:([A-Za-z0-9_-]+)");
                            var privateSent = !recipient.Success || await Call("room_send_private", new JsonObject
                            { ["targetContactId"] = recipient.Groups[1].Value, ["body"] = "ACP private payload" });
                            var inbox = await Call("room_private_inbox", new JsonObject());
                            EmitUpdate(sessionId, $"ROOM_MCP_CHECK posted={posted} read={read} cross={cross} clarify={clarify} inbox={inbox} private={privateSent}");
                            if (!posted || !read || cross || clarify || !inbox || !privateSent)
                                throw new InvalidOperationException("Room MCP callback identity/lead/room authorization check failed.");
                            EmitUpdate(sessionId, "ROOM_MCP_STARTUP_AND_CALLBACK_PASS");
                        }

                        if (scenario == "orphan-grandchild" && session.Turn == 0)
                        {
                            // Wait briefly while the intermediate wrapper is still alive so the harvester's
                            // sampler observes the new PGID, then exit the wrapper so grandchild reparents to PPID=1.
                            var wrapper = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("python3")
                            {
                                UseShellExecute = false,
                                RedirectStandardOutput = true,
                                ArgumentList =
                                {
                                    "-c",
                                    "import os, subprocess, sys, time\n" +
                                    "if os.fork() == 0:\n" +
                                    "  os.setsid()\n" +
                                    "  p = subprocess.Popen(['sleep', '300'], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)\n" +
                                    "  print(f'{p.pid} {os.getpgid(p.pid)}', flush=True)\n" +
                                    "  time.sleep(0.45)\n" +
                                    "  os._exit(0)\n" +
                                    "os.wait()\n"
                                }
                            });
                            var ids = wrapper?.StandardOutput.ReadLine()?.Trim() ?? "";
                            EmitUpdate(sessionId, $"orphan:{ids}");
                            EmitUpdate(sessionId, $"baseline:{baselineChild?.Id ?? 0}");
                            session.Turn++;
                            break;
                        }

                        if (scenario is "compact-command" or "compact-compress" or "compact-rebuild")
                        {
                            EmitUpdate(sessionId, $"seen:{prompt}");
                            EmitUpdate(sessionId, $"pid:{Environment.ProcessId}");
                            EmitUpdate(sessionId, $"sid:{sessionId}");
                            var used = prompt is "/compact" or "/compress" ? 1000 : 90000;
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["method"] = "session/update",
                                ["params"] = new JsonObject
                                {
                                    ["sessionId"] = sessionId,
                                    ["update"] = new JsonObject
                                    {
                                        ["sessionUpdate"] = "usage_update",
                                        ["used"] = used,
                                        ["size"] = 100000,
                                    },
                                },
                            });
                            session.Turn++;
                            inFlight.Remove(sessionId);
                            SendResponse(pid, new JsonObject { ["stopReason"] = "end_turn" });
                            break;
                        }

                        if (scenario != "hang")
                        {
                            EmitUpdate(sessionId, $"chunk-a:{prompt}");
                            EmitUpdate(sessionId, "chunk-b");
                            EmitUsage(sessionId);
                        }

                        session.Turn++;
                        if (scenario == "hang")
                        {
                            break;
                        }

                        inFlight.Remove(sessionId);
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = pid,
                            ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
                        });
                        break;
                    }
                case "session/cancel":
                    {
                        var sessionId = @params?["sessionId"]?.GetValue<string>() ?? "acp-sess-1";
                        if (inFlight.Remove(sessionId))
                        {
                            EmitUpdate(sessionId, "cancelled");
                            if (scenario == "permission-blocking" && permissionPrompts.Remove(sessionId, out var promptId))
                                SendResponse(promptId, new JsonObject { ["stopReason"] = "cancelled" });
                        }
                        break;
                    }
                default:
                    if (id is { } unknown)
                    {
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = unknown,
                            ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"unknown {method}" },
                        });
                    }

                    break;
            }
        }

        return 0;
    }

    private static int _callback = 1000;
    private static JsonObject? Call(string method, JsonObject parameters)
    {
        var id = ++_callback;
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
        while (Console.In.ReadLine() is { } line)
        {
            var message = JsonNode.Parse(line) as JsonObject;
            if (message?["id"]?.GetValue<int>() == id) return message;
        }
        return null;
    }

    private static void EmitUpdate(string sessionId, string text)
        => Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = sessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
                },
            },
        });

    private static void EmitUsage(string sessionId)
        => Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = sessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "usage_update",
                    ["used"] = 10,
                    ["size"] = 1000,
                },
            },
        });

    private static void SendResponse(int id, JsonObject result)
        => Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });

    private static void Write(JsonObject message)
    {
        Console.Out.WriteLine(message.ToJsonString(Json));
        Console.Out.Flush();
    }
}
