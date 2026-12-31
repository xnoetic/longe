using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Agent.Core;

namespace Longe.Agent;

/// <summary>
/// D-30. Anthropic Messages, ported from longe-legacy 7d9f6a6 AnthropicMessagesWire.cs,
/// AnthropicThinkingTiers.cs and the DeepSeek Messages wire (DSH bb6cdc3
/// packages/llm/llm-deepseek/src/serialize.ts, translate.ts). Thinking blocks are replayed with
/// their signatures inside one task only; they are never written to the journal.
/// </summary>
internal static class AnthropicMessagesWire
{
    // Matches longe-legacy LlmEndpoints.MessagesApiRoot: avoid doubling /v1 when baseURL already ends with /v1.
    internal static string Root(Uri baseUrl)
    {
        var trimmed=baseUrl.AbsoluteUri.TrimEnd('/');
        var path=baseUrl.AbsolutePath.TrimEnd('/');
        return path.EndsWith("/v1",StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed+"/v1";
    }

    internal static string Path(Uri baseUrl)=>Root(baseUrl)+"/messages";

    internal sealed record Thought(string Type,string? Thinking=null,string? Signature=null,string? Data=null);

    // pi-ai DEFAULT_THINKING_BUDGETS, as in legacy AnthropicThinkingTiers.
    internal static int Budget(string effort)=>effort switch { "minimal"=>1024, "low"=>2048, "medium"=>8192, _=>16384 };

    internal static bool DeepSeekThinking(WireCall call)=>call.Route.Kind==ProviderKind.DeepSeek ||
        call.Compat.ThinkingFormat=="deepseek";

    internal static byte[] Serialize(WireCall call,Turn turn,IReadOnlySet<RefusedFieldKind>? droppedFields=null)=>
        SerializeWithInfo(call,turn,droppedFields).Bytes;

    internal static WirePayload SerializeWithInfo(WireCall call,Turn turn,IReadOnlySet<RefusedFieldKind>? droppedFields=null)
    {
        bool Dropped(RefusedFieldKind field)=>droppedFields!=null && droppedFields.Contains(field);
        var sent=new HashSet<RefusedFieldKind>();
        var emitCacheControl=call.IncludeCacheControl && call.Compat.SupportsCacheControl!=false && !Dropped(RefusedFieldKind.CacheControl);
        var system=string.Join("\n\n",turn.Messages.Where(l=>l.Role=="system").Select(l=>l.Content));
        var messages=new JsonArray();
        void Add(string role,JsonNode block)
        {
            if (messages.Count>0 && messages[^1]!["role"]!.GetValue<string>()==role)
                ((JsonArray)messages[^1]!["content"]!).Add(block);
            else messages.Add((JsonNode)new JsonObject {["role"]=role,["content"]=new JsonArray(block)});
        }
        var breakpoints=system.Length>0 && emitCacheControl ? 1 : 0;
        foreach (var line in turn.Messages)
        {
            switch (line.Role)
            {
                case "system": break;
                case "user":
                {
                    var added=false;
                    foreach (var block in Attachments.MessageBlocks(line))
                    {
                        Add("user",block);
                        added=true;
                    }
                    if (added && emitCacheControl && line.CacheBreakpoint && breakpoints<4 &&
                        messages[^1]!["content"] is JsonArray ua && ua.Count>0 && ua[^1] is JsonObject lastBlock)
                    {
                        lastBlock["cache_control"]=new JsonObject {["type"]="ephemeral"};
                        breakpoints++;
                    }
                    break;
                }
                case "tool":
                    Add("user",new JsonObject {["type"]="tool_result",["tool_use_id"]=line.Correlation,["content"]=line.Content});
                    break;
                case "assistant":
                    if (line.Calls is {Length:>0} && line.PrivateReasoning!=null)
                    {
                        var thoughts=JsonSerializer.Deserialize(line.PrivateReasoning,AgentJsonContext.Strict.ThoughtArray) ?? [];
                        if (thoughts.Length>0 && messages.Count>0 && messages[^1]!["role"]!.GetValue<string>()=="assistant")
                            Add("user",new JsonObject {["type"]="text",["text"]="（继续当前回合）"});
                        foreach (var t in thoughts)
                        {
                            if (t.Type=="redacted_thinking")
                                Add("assistant",new JsonObject {["type"]="redacted_thinking",["data"]=t.Data});
                            else
                            {
                                var block=new JsonObject {["type"]="thinking",["thinking"]=t.Thinking ?? ""};
                                if (t.Signature!=null) block["signature"]=t.Signature;
                                Add("assistant",block);
                            }
                        }
                    }
                    if (line.Content.Length>0) Add("assistant",new JsonObject {["type"]="text",["text"]=line.Content});
                    foreach (var c in line.Calls ?? [])
                        Add("assistant",new JsonObject
                        {
                            ["type"]="tool_use",["id"]=c.Id,["name"]=c.Name,
                            ["input"]=JsonNode.Parse(string.IsNullOrWhiteSpace(c.Arguments) ? "{}" : c.Arguments)
                        });
                    break;
                default: throw new ModelError("BAD_INPUT");
            }
        }
        if (messages.Count>0 && messages[0]!["role"]!.GetValue<string>()=="assistant")
            messages.Insert(0,new JsonObject {["role"]="user",["content"]=new JsonArray(new JsonObject {["type"]="text",["text"]="请基于以下已确认的历史摘录继续。"})});
        var body=new JsonObject {["model"]=call.WireModel,["stream"]=true,["max_tokens"]=call.MaxTokens,["messages"]=messages};
        if (system.Length>0)
        {
            if (emitCacheControl)
                body["system"]=new JsonArray(new JsonObject
                {
                    ["type"]="text",["text"]=system,["cache_control"]=new JsonObject {["type"]="ephemeral"}
                });
            else
                body["system"]=system;
        }
        if (turn.Tools.Length>0)
        {
            body["tools"]=new JsonArray(turn.Tools.Select(name=>
            {
                var fn=GoModel.Tool(name)["function"]!;
                return (JsonNode)new JsonObject
                {
                    ["name"]=name,["description"]=fn["description"]!.GetValue<string>(),["input_schema"]=fn["parameters"]!.DeepClone()
                };
            }).ToArray());
        }
        var sendThinking=call.Compat.ThinkingFormat!="none";
        if (call.Model.ReasoningEfforts.Count>0 && (sendThinking || DeepSeekThinking(call) && call.Compat.EffortWithoutThinking(call.Route.Kind)))
        {
            if (DeepSeekThinking(call))
            {
                var effort=call.Effort ?? call.Model.DefaultReasoningEffort ?? "high";
                var disabled=effort is "off" or "none";
                if (sendThinking && !Dropped(RefusedFieldKind.Thinking))
                {
                    body["thinking"]=new JsonObject {["type"]=disabled ? "disabled" : "enabled"};
                    sent.Add(RefusedFieldKind.Thinking);
                }
                if (!disabled && call.Compat.SupportsReasoningEffort!=false && !Dropped(RefusedFieldKind.OutputConfig))
                {
                    body["output_config"]=new JsonObject {["effort"]=effort};
                    sent.Add(RefusedFieldKind.OutputConfig);
                }
            }
            else if (ChatCompletionsWire.EffortName(call.Effort) is { } level)
            {
                var budget=Math.Min(Budget(level),call.MaxTokens-1024);
                if (budget>=1024 && !Dropped(RefusedFieldKind.Thinking))
                {
                    body["thinking"]=new JsonObject {["type"]="enabled",["budget_tokens"]=budget};
                    sent.Add(RefusedFieldKind.Thinking);
                }
            }
            else if (call.Effort is "off" or "none")
            {
                if (!Dropped(RefusedFieldKind.Thinking))
                {
                    body["thinking"]=new JsonObject {["type"]="disabled"};
                    sent.Add(RefusedFieldKind.Thinking);
                }
            }
        }
        if (!emitCacheControl)
            RefusedFieldFallback.StripCacheControl(body);
        else if (breakpoints>0 || RefusedFieldFallback.ContainsCacheControl(body))
            sent.Add(RefusedFieldKind.CacheControl);
        return new(Wire.Utf8.GetBytes(body.ToJsonString(Wire.Json)),sent);
    }

    private enum StreamPhase { Init, MessageStarted, MessageDelta, MessageStopped }
    private enum BlockKind { Text, Thinking, RedactedThinking, ToolUse, Other }
    private enum BlockPhase { Open, Closed }

    private sealed class Block
    {
        internal required string Type;
        internal required BlockKind Kind;
        internal BlockPhase State=BlockPhase.Open;
        internal string? Id,Name,Data,InitialInput;
        internal readonly StringBuilder Text=new(),Signature=new();
    }

    private static BlockKind ParseBlockKind(string type)=>type switch
    {
        "text"=>BlockKind.Text,
        "thinking"=>BlockKind.Thinking,
        "redacted_thinking"=>BlockKind.RedactedThinking,
        "tool_use"=>BlockKind.ToolUse,
        _=>BlockKind.Other
    };

    internal static async Task<Completion> ReadAsync(Stream body,Action<string> display,CancellationToken token,
        Action? generated=null,Func<string?,string,IReadOnlyList<RefusedFieldKind>?>? detectRefusedSseError=null,
        Action? onDataFrame=null,Action? onKeepalive=null,AgentGuardSettings? guardSettings=null,TimeProvider? clock=null)
    {
        var guards=(guardSettings ?? AgentGuardSettings.Default).Normalize();
        var reasoningGuard=new ReasoningLoopGuard(guards.ReasoningLoopMinSpan);
        var runawayGuard=new RunawayArgsGuard(guards.RunawayArgsWindow);
        var blocks=new SortedDictionary<int,Block>();
        int input=0,cacheRead=0,cacheWrite=0,output=0;
        var phase=StreamPhase.Init;
        var metered=false;
        string? stop=null;
        int frames=0,visible=0;
        Usage? SnapshotUsage()=>metered ? new Usage(checked(input+cacheRead+cacheWrite),output,CacheRead:cacheRead,Write5m:cacheWrite) : null;
        try
        {
            await foreach (var (kind,data) in Sse.ReadAsync(body,token,onKeepalive).ConfigureAwait(false))
            {
                if (kind is "keepalive" or "heartbeat") { onKeepalive?.Invoke(); continue; }
                if (++frames>131_072) throw new ModelError("BAD_STREAM");
                var root=Sse.Parse(data);
                if (frames==1 && !root.TryGetProperty("type",out _) &&
                    root.TryGetProperty("error",out var firstError) && firstError.ValueKind==JsonValueKind.Object &&
                    detectRefusedSseError?.Invoke(kind,data) is { Count:>0 } untypedFields)
                    throw new RefusedFieldSignal(untypedFields);
                var type=root.GetProperty("type").GetString();
                if (kind!=null && kind!=type) throw new ModelError("BAD_STREAM");
                if (type=="ping") { onKeepalive?.Invoke(); continue; }
                onDataFrame?.Invoke();
                switch (type)
                {
                    case "error":
                    {
                        if (frames==1 && detectRefusedSseError?.Invoke(kind,data) is { Count:>0 } refusedFields)
                            throw new RefusedFieldSignal(refusedFields);
                        var errObj=root.TryGetProperty("error",out var eo) && eo.ValueKind==JsonValueKind.Object ? eo : default;
                        var code=errObj.ValueKind==JsonValueKind.Object &&
                            errObj.TryGetProperty("type",out var errType) && errType.ValueKind==JsonValueKind.String ?
                            errType.GetString() : null;
                        var rawErr=errObj.ValueKind==JsonValueKind.Object ? errObj.GetRawText() : "";
                        if (ProviderErrorClass.MatchesQuota(rawErr))
                        {
                            var now=(clock ?? TimeProvider.System).GetUtcNow();
                            var resetAt=ProviderErrorClass.TryParseResetFromText(rawErr,now);
                            throw new ModelError("QUOTA",settled:blocks.Count==0,usage:SnapshotUsage(),resetAt:resetAt,
                                detail:ProviderHub.FormatQuotaDetail(resetAt,clock ?? TimeProvider.System));
                        }
                        throw new ModelError(code switch
                        {
                            "overloaded_error" or "api_error"=>"SERVER", "rate_limit_error"=>"RATE_LIMIT",
                            "authentication_error"=>"AUTH", "permission_error"=>"FORBIDDEN", _=>"MODEL_ERROR"
                        },true);
                    }
                    case "message_start":
                        if (phase!=StreamPhase.Init) throw new ModelError("BAD_STREAM");
                        phase=StreamPhase.MessageStarted;
                        if (root.GetProperty("message").TryGetProperty("usage",out var u)) Meter(u);
                        break;
                    case "content_block_start":
                    {
                        if (phase!=StreamPhase.MessageStarted) throw new ModelError("BAD_STREAM");
                        var index=root.GetProperty("index").GetInt32();
                        var cb=root.GetProperty("content_block");
                        if (index is <0 or >=64 || blocks.ContainsKey(index)) throw new ModelError("BAD_STREAM");
                        var blockType=cb.GetProperty("type").GetString()!;
                        var b=new Block {Type=blockType,Kind=ParseBlockKind(blockType)};
                        if (b.Kind==BlockKind.ToolUse)
                        {
                            b.Id=cb.GetProperty("id").GetString();
                            b.Name=cb.GetProperty("name").GetString();
                            if (cb.TryGetProperty("input",out var inp) && inp.ValueKind==JsonValueKind.Object && inp.EnumerateObject().Any())
                                b.InitialInput=inp.GetRawText();
                        }
                        else if (b.Kind==BlockKind.RedactedThinking) b.Data=cb.GetProperty("data").GetString();
                        else if (b.Kind==BlockKind.Text && cb.TryGetProperty("text",out var t0) && t0.ValueKind==JsonValueKind.String) Show(b,t0.GetString()!);
                        else if (b.Kind==BlockKind.Thinking)
                        {
                            if (cb.TryGetProperty("thinking",out var th0) && th0.ValueKind==JsonValueKind.String)
                            {
                                var thChunk=th0.GetString()!;
                                b.Text.Append(thChunk);
                                if (reasoningGuard.Append(thChunk) is { } loopHit0)
                                    throw new ModelError("LOOP_REASONING",settled:false,usage:SnapshotUsage(),
                                        detail:$"模型在思考中反复逐字复读同一段话（连续重复 {loopHit0.Span} 字符、约 {loopHit0.Repeats} 遍），已停下。可以重试，或换一个模型。");
                            }
                            if (cb.TryGetProperty("signature",out var s0) && s0.ValueKind==JsonValueKind.String) b.Signature.Append(s0.GetString());
                            if (b.Text.Length>256*1024 || b.Signature.Length>256*1024) throw new ModelError("LIMIT");
                        }
                        blocks[index]=b;
                        generated?.Invoke();
                        break;
                    }
                    case "content_block_delta":
                    {
                        if (phase!=StreamPhase.MessageStarted) throw new ModelError("BAD_STREAM");
                        var index=root.GetProperty("index").GetInt32();
                        if (!blocks.TryGetValue(index,out var b) || b.State!=BlockPhase.Open) throw new ModelError("BAD_STREAM");
                        // Block types this client does not use are skipped whole, whatever deltas they carry.
                        if (b.Kind==BlockKind.Other) break;
                        var delta=root.GetProperty("delta");
                        switch (delta.GetProperty("type").GetString())
                        {
                            case "text_delta":
                                if (b.Kind!=BlockKind.Text) throw new ModelError("BAD_STREAM");
                                if (delta.TryGetProperty("text",out var td) && td.ValueKind==JsonValueKind.String) Show(b,td.GetString()!);
                                break;
                            case "thinking_delta":
                                if (b.Kind!=BlockKind.Thinking) throw new ModelError("BAD_STREAM");
                                if (delta.TryGetProperty("thinking",out var thd) && thd.ValueKind==JsonValueKind.String)
                                {
                                    var thChunk=thd.GetString()!;
                                    b.Text.Append(thChunk);
                                    // R-9, D-108 (#273): stop verbatim reasoning loops inside the stream.
                                    if (reasoningGuard.Append(thChunk) is { } loopHit)
                                        throw new ModelError("LOOP_REASONING",settled:false,usage:SnapshotUsage(),
                                            detail:$"模型在思考中反复逐字复读同一段话（连续重复 {loopHit.Span} 字符、约 {loopHit.Repeats} 遍），已停下。可以重试，或换一个模型。");
                                }
                                break;
                            case "signature_delta":
                                if (b.Kind!=BlockKind.Thinking) throw new ModelError("BAD_STREAM");
                                if (delta.TryGetProperty("signature",out var sd) && sd.ValueKind==JsonValueKind.String) b.Signature.Append(sd.GetString());
                                break;
                            case "input_json_delta":
                                if (b.Kind!=BlockKind.ToolUse) throw new ModelError("BAD_STREAM");
                                if (delta.TryGetProperty("partial_json",out var pj) && pj.ValueKind==JsonValueKind.String)
                                {
                                    var argChunk=pj.GetString()!;
                                    b.Text.Append(argChunk);
                                    // R-9, D-108 (#273): stop runaway repeating tool arguments before hitting 256 KiB LIMIT.
                                    if (runawayGuard.Append(index.ToString(),b.Name,argChunk) is { } runaway)
                                        throw new ModelError("LOOP_TOOL_INPUT",settled:false,usage:SnapshotUsage(),
                                            detail:$"模型调用 {Contracts.PlainName(runaway.ToolName ?? b.Name ?? "工具")} 的参数尾部连续 {runaway.Window} 字符都在重复 {runaway.QuotedUnit}，已停下。可以换个说法、换模型，或直接点继续。");
                                }
                                break;
                        }
                        if (b.Text.Length>256*1024 || b.Signature.Length>256*1024) throw new ModelError("LIMIT");
                        break;
                    }
                    case "content_block_stop":
                    {
                        if (phase is not (StreamPhase.MessageStarted or StreamPhase.MessageDelta)) throw new ModelError("BAD_STREAM");
                        // It carries no content. Compatible services repeat it, send it late or leave out the index.
                        if (root.TryGetProperty("index",out var at) && at.ValueKind==JsonValueKind.Number &&
                            at.TryGetInt32(out var index) && blocks.TryGetValue(index,out var b))
                        {
                            b.State=BlockPhase.Closed;
                            runawayGuard.CloseSlot(index.ToString());
                        }
                        break;
                    }
                    case "message_delta":
                        if (phase is not (StreamPhase.MessageStarted or StreamPhase.MessageDelta)) throw new ModelError("BAD_STREAM");
                        phase=StreamPhase.MessageDelta;
                        if (root.GetProperty("delta").TryGetProperty("stop_reason",out var sr) && sr.ValueKind==JsonValueKind.String)
                            stop=sr.GetString();
                        if (root.TryGetProperty("usage",out var mu)) Meter(mu);
                        break;
                    case "message_stop":
                        if (phase is not (StreamPhase.MessageStarted or StreamPhase.MessageDelta)) throw new ModelError("BAD_STREAM");
                        phase=StreamPhase.MessageStopped;
                        break;
                }
                if (phase==StreamPhase.MessageStopped) break;
            }
        }
        catch (ModelError) { throw; }
        catch (RefusedFieldSignal) { throw; }
        catch (Exception ex) when (Sse.BadPayload(ex)) { throw new ModelError("BAD_STREAM"); }

        void Show(Block b,string chunk)
        {
            if ((visible+=chunk.Length)>128*1024) throw new ModelError("LIMIT");
            b.Text.Append(chunk);
            if (chunk.Length>0) { generated?.Invoke(); display(chunk); }
        }
        void Meter(JsonElement u)
        {
            int Read(string name,int old)=>u.TryGetProperty(name,out var v) && v.ValueKind==JsonValueKind.Number
                ? (v.TryGetInt32(out var iv) ? Math.Max(0,iv) : (int)Math.Clamp(Math.Round(v.GetDouble()),0,int.MaxValue))
                : old;
            input=Read("input_tokens",input);
            cacheRead=Read("cache_read_input_tokens",cacheRead);
            cacheWrite=Read("cache_creation_input_tokens",cacheWrite);
            output=Read("output_tokens",output);
            metered=true;
        }

        if (phase!=StreamPhase.MessageStopped || stop==null) throw new ModelError("TRUNCATED");
        var usage=metered ? new Usage(checked(input+cacheRead+cacheWrite),output,CacheRead:cacheRead,Write5m:cacheWrite) :
            new Usage(0,0,BillingSource:"unreported");
        if (stop=="refusal") throw new ModelError("REFUSAL",true,usage:usage);
        if (stop=="max_tokens") throw new ModelError("TRUNCATED",true,usage:usage);
        var text=string.Concat(blocks.Values.Where(b=>b.Type=="text").Select(b=>b.Text.ToString()));
        var calls=blocks.Values.Where(b=>b.Type=="tool_use").Select(b=>new ToolCall(b.Id ?? "",b.Name ?? "",
            b.Text.Length>0 ? b.Text.ToString() : b.InitialInput ?? "{}")).ToArray();
        if (calls.Any(c=>c.Id.Length==0 || c.Name.Length==0)) throw new ModelError("INVALID_TOOL_ARGUMENTS",true,usage:usage);
        if (stop=="tool_use" && calls.Length==0) throw new ModelError("TRUNCATED",true,usage:usage);
        if (calls.Length==0 && string.IsNullOrWhiteSpace(text)) throw new ModelError("EMPTY_RESPONSE",true,usage:usage);
        var thoughts=blocks.Values.Where(b=>b.Type is "thinking" or "redacted_thinking").Select(b=>new Thought(b.Type,
            b.Type=="thinking" ? b.Text.ToString() : null,b.Signature.Length==0 ? null : b.Signature.ToString(),b.Data)).ToArray();
        return new(text,calls,usage,PrivateReasoning:calls.Length==0 || thoughts.Length==0 ? null : Wire.Text(thoughts),
            FinishReason:stop);
    }
}
