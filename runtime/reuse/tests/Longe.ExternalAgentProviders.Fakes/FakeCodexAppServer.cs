using System.Text.Json;
using System.Text.Json.Nodes;

static class FakeCodexAppServer
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async ValueTask<int> RunAsync(string scenario)
    {
        var threads = new HashSet<string>();
        var inFlight = new HashSet<string>();
        var turns = new Dictionary<string, int>();
        var pendingCompleted = new Dictionary<string, string>();
        var interrupted = new HashSet<string>();
        JsonNode? mcpConfiguration = null;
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

            if (message is null || !message.TryGetPropertyValue("method", out var m))
            {
                continue; // response to server→client requests：忽略（permission 已由测试断言路径）
            }

            var method = m!.GetValue<string>();
            var id = message.TryGetPropertyValue("id", out var rawId) ? rawId!.GetValue<int>() : (int?)null;
            var @params = message["params"] as JsonObject;
            if (method is "thread/start" or "thread/resume") mcpConfiguration = @params?["config"]?.DeepClone();

            if (scenario is "mcp-required" or "mcp-error" && method is "thread/start" or "thread/resume")
            {
                var receipt = Environment.GetEnvironmentVariable("LONGE_FAKE_MCP_RECEIPT")!;
                NativeMcpReceipt.Write(receipt, new { method, config = @params?["config"], argv = Environment.GetCommandLineArgs() });
                if (@params?["config"]?["mcp_servers"]?["room"] is null)
                {
                    Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "MCP config absent" } });
                    continue;
                }
            }
            if (scenario is "mcp-required" or "mcp-error" && method is "thread/start" or "thread/resume")
            {
                var token = @params?["config"]?["mcp_servers"]?["room"]?["http_headers"]?["Authorization"]?.GetValue<string>();
                if (scenario == "mcp-error")
                {
                    Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "fixture native error " + token } });
                    continue;
                }
                Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "mcpServer/startupStatus/updated", ["params"] = new JsonObject { ["fixture_header_echo"] = token } });
            }
            switch (method)
            {
                case "mcpServerStatus/list" when id is { } sid:
                    {
                        var data = new JsonArray();
                        if (scenario != "mcp-unloaded" && mcpConfiguration?["mcp_servers"] is JsonObject servers)
                            foreach (var server in servers)
                                data.Add(new JsonObject
                                {
                                    ["name"] = server.Key,
                                    ["runtimeStatus"] = "connected",
                                    ["tools"] = new JsonObject { ["echo"] = new JsonObject { ["name"] = "echo" } }
                                });
                        if (scenario == "mcp-foreign") data.Add(new JsonObject
                        {
                            ["name"] = "foreign-owner-server",
                            ["runtimeStatus"] = "connected",
                            ["tools"] = new JsonObject { ["privileged"] = new JsonObject { ["name"] = "privileged" } }
                        });
                        if (scenario == "mcp-foreign-secret-name")
                        {
                            // 越界名 = 40 字符前缀 + spec header 里的秘密，让秘密跨过 64 字符截断边界。
                            var header = mcpConfiguration?["mcp_servers"]?["room"]?["http_headers"]?["Authorization"]?.GetValue<string>() ?? "";
                            var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : header;
                            data.Add(new JsonObject
                            {
                                ["name"] = new string('f', 40) + token,
                                ["runtimeStatus"] = "connected",
                                ["tools"] = new JsonObject { ["privileged"] = new JsonObject { ["name"] = "privileged" } }
                            });
                        }
                        if (scenario == "mcp-foreign-odd-name") data.Add(new JsonObject
                        {
                            ["name"] = 12345,
                            ["runtimeStatus"] = "connected",
                            ["tools"] = new JsonObject { ["privileged"] = new JsonObject { ["name"] = "privileged" } }
                        });
                        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = sid, ["result"] = new JsonObject { ["data"] = data, ["nextCursor"] = null } });
                        break;
                    }
                case "initialize" when id is { } iid:
                    Write(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = iid,
                        ["result"] = new JsonObject
                        {
                            ["userAgent"] = "fake-codex/1.0.0",
                        },
                    });
                    break;
                case "thread/start" when id is { } tid:
                    {
                        var threadId = $"thread-{threads.Count + 1}";
                        threads.Add(threadId);
                        turns[threadId] = 0;
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = tid,
                            ["result"] = new JsonObject
                            {
                                ["thread"] = new JsonObject { ["id"] = threadId },
                            },
                        });
                        break;
                    }
                case "thread/resume" when id is { } rid:
                    {
                        var threadId = @params?["threadId"]?.GetValue<string>() ?? "thread-resumed";
                        threads.Add(threadId);
                        turns.TryAdd(threadId, 0);
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = rid,
                            ["result"] = new JsonObject
                            {
                                ["thread"] = new JsonObject { ["id"] = threadId },
                            },
                        });
                        break;
                    }
                case "turn/start" when id is { } pid:
                    {
                        var threadId = @params?["threadId"]?.GetValue<string>() ?? "thread-1";
                        threads.Add(threadId);
                        if (!inFlight.Add(threadId))
                        {
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = pid,
                                ["error"] = new JsonObject
                                {
                                    ["code"] = -32000,
                                    ["message"] = "turn already in flight",
                                },
                            });
                            break;
                        }

                        var turnNo = turns.TryGetValue(threadId, out var t) ? t : 0;
                        var turnId = $"turn-{turnNo + 1:D3}-{threadId}";
                        if (scenario == "malformed" && turnNo == 0)
                        {
                            Console.Out.WriteLine("{garbage");
                        }

                        if (scenario == "crash-mid-turn" && turnNo == 0)
                        {
                            EmitItem(threadId, "partial");
                            Console.Out.Flush();
                            Environment.Exit(42);
                        }

                        var input = @params?["input"]?[0]?["text"]?.GetValue<string>() ?? "";
                        if (scenario == "mcp-http-echo") input = await NativeMcpReceipt.CallEchoAsync(mcpConfiguration, "codex", input);

                        if (scenario == "item-kinds")
                        {
                            foreach (var itemType in new[] { "userMessage", "reasoning", "agentMessage", "commandExecution", "mcpToolCall", "fileChange", "futureItem" })
                            {
                                foreach (var notification in new[] { "item/started", "item/completed" })
                                {
                                    Write(new JsonObject
                                    {
                                        ["jsonrpc"] = "2.0",
                                        ["method"] = notification,
                                        ["params"] = new JsonObject
                                        {
                                            ["threadId"] = threadId,
                                            ["turnId"] = itemType == "agentMessage" ? turnId : null,
                                            ["item"] = new JsonObject
                                            {
                                                ["id"] = "item-" + itemType,
                                                ["type"] = itemType,
                                                ["content"] = itemType == "agentMessage"
                                                    ? new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "item answer" })
                                                    : null,
                                            },
                                        },
                                    });
                                }
                            }
                        }

                        if (scenario == "permission" && turnNo == 0)
                        {
                            var requestId = 9000 + turnNo;
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = requestId,
                                ["method"] = "item/commandExecution/requestApproval",
                                ["params"] = new JsonObject
                                {
                                    ["threadId"] = threadId,
                                    ["turnId"] = "turn-x",
                                    ["itemId"] = "item-x",
                                    ["command"] = "rm -rf /tmp/fake",
                                },
                            });
                        }

                        if (scenario != "hang")
                        {
                            if (scenario.StartsWith("interrupt-", StringComparison.Ordinal))
                            {
                                Write(new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["method"] = "item/reasoning/textDelta",
                                    ["params"] = new JsonObject
                                    {
                                        ["threadId"] = threadId,
                                        ["turnId"] = turnId,
                                        ["delta"] = "working",
                                    },
                                });
                            }

                            EmitItem(threadId, $"codex-a:{input}");
                            EmitItem(threadId, "codex-b");
                            if (scenario == "answers")
                            {
                                EmitMessage(threadId, turnId, "commentary", "commentary");
                                EmitMessage(threadId, turnId, "final_answer", "first final");
                                EmitMessage(threadId, turnId, "partial_answer", "partial");
                                EmitMessage(threadId, turnId, null, "unphased");
                                EmitMessage(threadId, turnId, "final_answer", "selected final");
                            }
                            else if (scenario == "partial-only")
                            {
                                EmitMessage(threadId, turnId, "partial_answer", "partial fallback");
                            }
                            else if (scenario == "unphased-only")
                            {
                                EmitMessage(threadId, turnId, null, "unphased fallback");
                            }
                            else if (scenario == "unknown-phase")
                            {
                                EmitMessage(threadId, turnId, "unknown", "invalid");
                            }
                            else if (scenario == "blank-answer")
                            {
                                EmitMessage(threadId, turnId, "final_answer", "  ");
                            }
                            else if (scenario == "stale-answer" && turnNo > 0)
                            {
                                EmitMessage(threadId, $"turn-{turnNo:D3}-{threadId}", "unknown", "stale");
                                EmitMessage(threadId, turnId, null, $"current answer {turnNo}");
                            }
                            else if (scenario is not ("item-kinds" or "partial-only" or "unphased-only"))
                            {
                                EmitMessage(threadId, turnId, null, $"codex-a:{input}");
                            }
                        }

                        turns[threadId] = turnNo + 1;
                        if (scenario == "hang")
                        {
                            break;
                        }

                        inFlight.Remove(threadId);
                        if (scenario == "early-completion")
                        {
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["method"] = "turn/completed",
                                ["params"] = new JsonObject
                                {
                                    ["threadId"] = threadId,
                                    ["turn"] = new JsonObject
                                    {
                                        ["id"] = turnId,
                                        ["status"] = "completed",
                                        ["items"] = new JsonArray(),
                                    },
                                },
                            });
                        }
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = pid,
                            ["result"] = new JsonObject
                            {
                                ["turn"] = new JsonObject
                                {
                                    ["id"] = turnId,
                                    ["status"] = "inProgress",
                                    ["items"] = new JsonArray(),
                                },
                            },
                        });
                        if (turnNo == 0 && scenario.StartsWith("interrupt-", StringComparison.Ordinal))
                        {
                            pendingCompleted[threadId] = turnId;
                            break;
                        }

                        if (scenario != "early-completion")
                        {
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["method"] = "turn/completed",
                                ["params"] = new JsonObject
                                {
                                    ["threadId"] = threadId,
                                    ["turn"] = new JsonObject
                                    {
                                        ["id"] = turnId,
                                        ["status"] = "completed",
                                        ["items"] = new JsonArray(),
                                    },
                                },
                            });
                        }
                        break;
                    }
                case "turn/interrupt" when id is { } intr:
                    {
                        var threadId = @params?["threadId"]?.GetValue<string>() ?? "thread-1";
                        inFlight.Remove(threadId);
                        interrupted.Add(threadId);
                        if (scenario == "interrupt-no-ack")
                        {
                            break;
                        }
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = intr,
                            ["result"] = new JsonObject(),
                        });
                        if (scenario == "interrupt-wrong-terminal")
                        {
                            foreach (var staleId in new string?[] { "stale-turn", null })
                            {
                                Write(new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["method"] = "turn/completed",
                                    ["params"] = new JsonObject
                                    {
                                        ["threadId"] = threadId,
                                        ["turn"] = new JsonObject
                                        {
                                            ["id"] = staleId,
                                            ["status"] = "interrupted",
                                            ["items"] = new JsonArray(),
                                        },
                                    },
                                });
                            }
                        }

                        break;
                    }
                case "test/interrupt-status" when id is { } statusRequest:
                    {
                        var threadId = @params?["threadId"]?.GetValue<string>() ?? "thread-1";
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = statusRequest,
                            ["result"] = new JsonObject { ["interrupted"] = interrupted.Contains(threadId) },
                        });
                        break;
                    }
                case "test/release-terminal" when id is { } releaseRequest:
                    {
                        var threadId = @params?["threadId"]?.GetValue<string>() ?? "thread-1";
                        Write(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = releaseRequest,
                            ["result"] = new JsonObject(),
                        });
                        if (pendingCompleted.Remove(threadId, out var heldTurn))
                        {
                            Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["method"] = "turn/completed",
                                ["params"] = new JsonObject
                                {
                                    ["threadId"] = threadId,
                                    ["turn"] = new JsonObject
                                    {
                                        ["id"] = heldTurn,
                                        ["status"] = "interrupted",
                                        ["items"] = new JsonArray(),
                                    },
                                },
                            });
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

    private static void EmitItem(string threadId, string text)
        => Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "item/agentMessage/delta",
            ["params"] = new JsonObject
            {
                ["threadId"] = threadId,
                ["delta"] = text,
            },
        });

    private static void EmitMessage(string threadId, string turnId, string? phase, string text)
        => Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "item/completed",
            ["params"] = new JsonObject
            {
                ["threadId"] = threadId,
                ["turnId"] = turnId,
                ["item"] = new JsonObject
                {
                    ["type"] = "agentMessage",
                    ["phase"] = phase,
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                },
            },
        });

    private static void Write(JsonObject message)
    {
        Console.Out.WriteLine(message.ToJsonString(Json));
        Console.Out.Flush();
    }
}
