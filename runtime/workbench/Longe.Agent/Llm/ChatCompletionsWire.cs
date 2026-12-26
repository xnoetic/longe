using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Agent.Core;

namespace Longe.Agent;

/// <summary>The resolved per-request facts every wire needs. No credential crosses this record.</summary>
internal sealed record WireCall(ProviderProfile Route,ModelDescriptor Model,string WireModel,LlmCompat Compat,
    string? Effort,int MaxTokens,bool IncludeCacheControl=true);

/// <summary>Serialized request payload paired with the closed-vocabulary optional fields actually emitted (#282).</summary>
internal sealed record WirePayload(byte[] Bytes,IReadOnlySet<RefusedFieldKind> SentFields);

/// <summary>
/// Internal R-8-safe signal raised when an SSE first error event (while <c>!emitted</c>) refuses
/// closed-vocabulary optional fields (#282, #227, R-9). Never carries raw upstream text or URLs.
/// </summary>
internal sealed class RefusedFieldSignal(IReadOnlyList<RefusedFieldKind> fields) : Exception
{
    internal IReadOnlyList<RefusedFieldKind> Fields { get; } = fields;
}

internal static class Sse
{
    // Shared limits with GoStream: 5 MiB per response, 1 MiB per line.
    internal static async IAsyncEnumerable<(string? Event,string Data)> ReadAsync(Stream body,
        [EnumeratorCancellation] CancellationToken token)
    {
        var bytes=new byte[8192];
        using var line=new MemoryStream();
        string? kind=null;
        var data=new StringBuilder();
        int total=0;
        while (true)
        {
            int n=await body.ReadAsync(bytes,token).ConfigureAwait(false);
            if (n==0)
            {
                if (line.Length>0)
                {
                    var tail=Wire.Utf8.GetString(line.GetBuffer(),0,(int)line.Length).TrimEnd('\r');
                    line.SetLength(0);
                    if (tail.StartsWith("event:",StringComparison.Ordinal)) kind=tail[6..].Trim();
                    else if (tail.StartsWith("data:",StringComparison.Ordinal))
                    {
                        if (data.Length>0) data.Append('\n');
                        data.Append(tail[5..].TrimStart());
                    }
                }
                if (data.Length>0) yield return (kind,data.ToString());
                yield break;
            }
            if ((total+=n)>16*1024*1024) throw new ModelError("LIMIT");
            for (int i=0;i<n;i++)
            {
                if (bytes[i]!=(byte)'\n')
                {
                    if (line.Length>=1024*1024) throw new ModelError("LIMIT");
                    line.WriteByte(bytes[i]);
                    continue;
                }
                var text=Wire.Utf8.GetString(line.GetBuffer(),0,(int)line.Length).TrimEnd('\r');
                line.SetLength(0);
                if (text.Length==0)
                {
                    if (data.Length>0) yield return (kind,data.ToString());
                    kind=null;
                    data.Clear();
                }
                else if (text.StartsWith(':')) continue;
                else if (text.StartsWith("event:",StringComparison.Ordinal)) kind=text[6..].Trim();
                else if (text.StartsWith("data:",StringComparison.Ordinal))
                {
                    if (data.Length>0) data.Append('\n');
                    data.Append(text[5..].TrimStart());
                }
            }
        }
    }

    internal static JsonElement Parse(string data)
    {
        using var doc=JsonDocument.Parse(data,new JsonDocumentOptions {AllowDuplicateProperties=false,MaxDepth=32});
        return doc.RootElement.Clone();
    }

    internal static bool BadPayload(Exception ex)=>ex is JsonException or FormatException or KeyNotFoundException or
        InvalidOperationException or OverflowException or ArgumentException;
}

/// <summary>
/// D-30. OpenAI Chat Completions, ported from longe-legacy 7d9f6a6 ChatCompletionsWire.cs and
/// ThinkingFormatDispatch.cs (MIT; behaviour of pi-ai 0.85.1). Only text and function tools.
/// </summary>
internal static class ChatCompletionsWire
{
    internal static string Path(Uri baseUrl)=>baseUrl.AbsoluteUri.TrimEnd('/')+"/chat/completions";

    internal static byte[] Serialize(WireCall call,Turn turn,IReadOnlySet<RefusedFieldKind>? droppedFields=null)=>
        SerializeWithInfo(call,turn,droppedFields).Bytes;

    internal static WirePayload SerializeWithInfo(WireCall call,Turn turn,IReadOnlySet<RefusedFieldKind>? droppedFields=null)
    {
        bool Dropped(RefusedFieldKind field)=>droppedFields!=null && droppedFields.Contains(field);
        var sent=new HashSet<RefusedFieldKind>();
        var emitCacheControl=call.IncludeCacheControl && call.Compat.SupportsCacheControl!=false && !Dropped(RefusedFieldKind.CacheControl);
        var replayReasoning=call.Compat.RequiresReasoningContentOnAssistantMessages==true ||
            call.Compat.ThinkingFormat is "deepseek" or "zai";
        var messages=new JsonArray();
        var breakpoints=0;
        foreach (var line in turn.Messages)
        {
            var role=line.Role=="system" && call.Compat.SupportsDeveloperRole==true ? "developer" : line.Role;
            var content=Attachments.ChatContent(line);
            var wantBreakpoint=emitCacheControl && breakpoints<4 && line.Files is not {Length:>0} &&
                (line.CacheBreakpoint || (breakpoints==0 && line.Role=="system" && line.Content.Length>0));
            if (wantBreakpoint)
            {
                content=new JsonArray(new JsonObject
                {
                    ["type"]="text",["text"]=line.Content,["cache_control"]=new JsonObject {["type"]="ephemeral"}
                });
                breakpoints++;
            }
            var message=new JsonObject {["role"]=role,["content"]=content};
            if (line.Calls is { Length:>0 } calls)
            {
                message["tool_calls"]=new JsonArray(calls.Select(c=>(JsonNode)new JsonObject
                {
                    ["id"]=c.Id,["type"]="function",
                    ["function"]=new JsonObject {["name"]=c.Name,["arguments"]=c.Arguments}
                }).ToArray());
                if (replayReasoning) message["reasoning_content"]=line.PrivateReasoning ?? "";
            }
            if (line.Correlation!=null) message["tool_call_id"]=line.Correlation;
            messages.Add(message);
        }
        var body=new JsonObject
        {
            ["model"]=call.WireModel,["messages"]=messages,["stream"]=true,
            [call.Compat.MaxTokensField ?? "max_tokens"]=call.MaxTokens
        };
        if (call.Compat.SupportsUsageInStreaming!=false && !Dropped(RefusedFieldKind.StreamOptions))
        {
            body["stream_options"]=new JsonObject {["include_usage"]=true};
            sent.Add(RefusedFieldKind.StreamOptions);
        }
        if (turn.Tools.Length>0)
        {
            body["tools"]=JsonSerializer.SerializeToNode(turn.Tools.Select(GoModel.Tool).ToArray(),Wire.Json);
            if (call.Compat.SupportsToolChoiceAuto!=false && !Dropped(RefusedFieldKind.ToolChoice))
            {
                body["tool_choice"]="auto";
                sent.Add(RefusedFieldKind.ToolChoice);
            }
        }
        ApplyThinking(body,call,droppedFields,sent);
        if (!emitCacheControl)
            RefusedFieldFallback.StripCacheControl(body);
        else if (breakpoints>0 || RefusedFieldFallback.ContainsCacheControl(body))
            sent.Add(RefusedFieldKind.CacheControl);
        return new(Wire.Utf8.GetBytes(body.ToJsonString(Wire.Json)),sent);
    }

    // pi-ai clampThinkingLevel: xhigh and max become high on the chat wire; off sends nothing to think.
    internal static string? EffortName(string? effort)=>effort switch
    {
        null or "off" or "none"=>null, "minimal"=>"minimal", "low"=>"low", "medium"=>"medium", _=>"high"
    };

    private static void ApplyThinking(JsonObject body,WireCall call,IReadOnlySet<RefusedFieldKind>? droppedFields,
        HashSet<RefusedFieldKind> sent)
    {
        if (call.Model.ReasoningEfforts.Count==0) return;
        bool Dropped(RefusedFieldKind field)=>droppedFields!=null && droppedFields.Contains(field);
        var effort=EffortName(call.Effort);
        var supportsEffort=call.Compat.SupportsReasoningEffort!=false;
        void Effort()
        {
            if (effort!=null && supportsEffort && !Dropped(RefusedFieldKind.ReasoningEffort))
            {
                body["reasoning_effort"]=effort;
                sent.Add(RefusedFieldKind.ReasoningEffort);
            }
        }
        switch (call.Compat.ThinkingFormat)
        {
            case "none":
                if (call.Compat.SupportsReasoningEffort==true) Effort();
                break;
            case "deepseek":
                if (!Dropped(RefusedFieldKind.Thinking))
                {
                    body["thinking"]=new JsonObject {["type"]=effort!=null ? "enabled" : "disabled"};
                    sent.Add(RefusedFieldKind.Thinking);
                }
                Effort();
                break;
            case "zai":
                if (!Dropped(RefusedFieldKind.Thinking))
                {
                    body["thinking"]=effort!=null ? new JsonObject {["type"]="enabled",["clear_thinking"]=false} :
                        new JsonObject {["type"]="disabled"};
                    sent.Add(RefusedFieldKind.Thinking);
                }
                Effort();
                break;
            case "qwen":
                if (!Dropped(RefusedFieldKind.EnableThinking))
                {
                    body["enable_thinking"]=effort!=null;
                    sent.Add(RefusedFieldKind.EnableThinking);
                }
                Effort();
                break;
            case "qwen-chat-template":
                if (!Dropped(RefusedFieldKind.ChatTemplateKwargs))
                {
                    body["chat_template_kwargs"]=new JsonObject {["enable_thinking"]=effort!=null,["preserve_thinking"]=true};
                    sent.Add(RefusedFieldKind.ChatTemplateKwargs);
                }
                break;
            case "openrouter":
                if (!Dropped(RefusedFieldKind.Reasoning))
                {
                    body["reasoning"]=new JsonObject {["effort"]=effort ?? "none"};
                    sent.Add(RefusedFieldKind.Reasoning);
                }
                break;
            case "together":
                if (!Dropped(RefusedFieldKind.Reasoning))
                {
                    body["reasoning"]=new JsonObject {["enabled"]=effort!=null};
                    sent.Add(RefusedFieldKind.Reasoning);
                }
                Effort();
                break;
            case "string-thinking":
                if (!Dropped(RefusedFieldKind.Thinking))
                {
                    body["thinking"]=effort ?? "none";
                    sent.Add(RefusedFieldKind.Thinking);
                }
                break;
            case "ant-ling":
                if (effort!=null && !Dropped(RefusedFieldKind.Reasoning))
                {
                    body["reasoning"]=new JsonObject {["effort"]=effort};
                    sent.Add(RefusedFieldKind.Reasoning);
                }
                break;
            default:
                Effort();
                break;
        }
    }

    // Some compatible services repeat finish_reason on every chunk or send fragments after it, so only the end
    // of the stream closes a reply.
    private enum StreamPhase { Streaming, Finished, Done }

    private static int FinishSeverity(string reason)=>reason switch
    {
        "content_filter"=>3,
        "length"=>2,
        "tool_calls"=>1,
        _=>0
    };

    private sealed class Part
    {
        internal string? Id,Name;
        internal readonly StringBuilder Arguments=new();
    }

    internal static async Task<Completion> ReadAsync(Stream body,Action<string> display,CancellationToken token,
        Action? generated=null,Func<string?,string,IReadOnlyList<RefusedFieldKind>?>? detectRefusedSseError=null)
    {
        var calls=new SortedDictionary<int,Part>();
        var text=new StringBuilder();
        var reasoning=new StringBuilder();
        var phase=StreamPhase.Streaming;
        string? finish=null;
        Usage? usage=null;
        var refused=false;
        int frames=0;
        try
        {
            await foreach (var (kind,data) in Sse.ReadAsync(body,token).ConfigureAwait(false))
            {
                if (data=="[DONE]") { phase=StreamPhase.Done; break; }
                if (++frames>131_072) throw new ModelError("BAD_STREAM");
                var root=Sse.Parse(data);
                var hasErrorProp=root.TryGetProperty("error",out var errEl) && errEl.ValueKind!=JsonValueKind.Null;
                var isErrorEvent=hasErrorProp ||
                    string.Equals(kind,"error",StringComparison.OrdinalIgnoreCase) ||
                    (root.TryGetProperty("type",out var typeEl) && typeEl.ValueKind==JsonValueKind.String &&
                     string.Equals(typeEl.GetString(),"error",StringComparison.OrdinalIgnoreCase));
                if (isErrorEvent)
                {
                    if (detectRefusedSseError?.Invoke(kind,data) is { Count:>0 } refusedFields)
                        throw new RefusedFieldSignal(refusedFields);
                    throw new ModelError("SERVER",true);
                }
                if (root.TryGetProperty("choices",out var choices) && choices.ValueKind==JsonValueKind.Array)
                {
                    foreach (var choice in choices.EnumerateArray())
                    {
                        if (choice.TryGetProperty("index",out var index) && index.GetInt32()!=0) throw new ModelError("BAD_STREAM");
                        if (choice.TryGetProperty("delta",out var delta) && delta.ValueKind==JsonValueKind.Object)
                        {
                            if (delta.TryGetProperty("content",out var content) && content.ValueKind==JsonValueKind.String)
                            {
                                var chunk=content.GetString()!;
                                if (text.Length+chunk.Length>128*1024) throw new ModelError("LIMIT");
                                text.Append(chunk);
                                if (chunk.Length>0) { generated?.Invoke();display(chunk); }
                            }
                            foreach (var name in new[]{"reasoning_content","reasoning","reasoning_text"})
                                if (delta.TryGetProperty(name,out var thinking) && thinking.ValueKind==JsonValueKind.String &&
                                    thinking.GetString() is {Length:>0} chunk)
                                {
                                    generated?.Invoke();
                                    reasoning.Append(chunk);
                                    break;
                                }
                            if (delta.TryGetProperty("refusal",out var refusal) && refusal.ValueKind==JsonValueKind.String &&
                                refusal.GetString()!.Length>0)
                            {
                                refused=true;
                            }
                            if (delta.TryGetProperty("tool_calls",out var fragments) && fragments.ValueKind==JsonValueKind.Array)
                            {
                                foreach (var fragment in fragments.EnumerateArray())
                                {
                                    generated?.Invoke();
                                    int at;
                                    if (fragment.TryGetProperty("index",out var i) && i.ValueKind==JsonValueKind.Number)
                                        at=i.GetInt32();
                                    else
                                    {
                                        // Without an index, a repeated id continues its own call, an id-only header followed by a name
                                        // attaches to that same open slot, and a bare fragment continues the latest call.
                                        var named=fragment.TryGetProperty("id",out var idCheck) && idCheck.ValueKind==JsonValueKind.String ? idCheck.GetString() : null;
                                        var hasId=!string.IsNullOrEmpty(named);
                                        var hasName=fragment.TryGetProperty("function",out var fnCheck) && fnCheck.ValueKind==JsonValueKind.Object &&
                                            fnCheck.TryGetProperty("name",out var nCheck) && nCheck.ValueKind==JsonValueKind.String && nCheck.GetString() is {Length:>0};
                                        if (hasId && calls.Any(c=>c.Value.Id==named))
                                            at=calls.First(c=>c.Value.Id==named).Key;
                                        else if (calls.Count==0)
                                            at=0;
                                        else if (hasId)
                                            at=calls.Keys.Last()+1;
                                        else if (hasName && calls[calls.Keys.Last()].Name==null)
                                            at=calls.Keys.Last();
                                        else if (hasName)
                                            at=calls.Keys.Last()+1;
                                        else
                                            at=calls.Keys.Last();
                                    }
                                    if (at is <0 or >=32) throw new ModelError("BAD_STREAM");
                                    if (!calls.TryGetValue(at,out var part)) calls[at]=part=new Part();
                                    if (fragment.TryGetProperty("id",out var id) && id.ValueKind==JsonValueKind.String && id.GetString() is {Length:>0} callId)
                                    {
                                        if (part.Id!=null && part.Id!=callId) throw new ModelError("DUPLICATE_CALL");
                                        part.Id=callId;
                                    }
                                    if (fragment.TryGetProperty("function",out var fn) && fn.ValueKind==JsonValueKind.Object)
                                    {
                                        if (fn.TryGetProperty("name",out var n) && n.ValueKind==JsonValueKind.String && n.GetString() is {Length:>0} tool)
                                        {
                                            if (part.Name!=null && part.Name!=tool) throw new ModelError("DUPLICATE_CALL");
                                            part.Name=tool;
                                        }
                                        if (fn.TryGetProperty("arguments",out var a) && a.ValueKind==JsonValueKind.String)
                                            part.Arguments.Append(a.GetString());
                                    }
                                    if (part.Arguments.Length>256*1024) throw new ModelError("LIMIT");
                                }
                            }
                        }
                        if (choice.TryGetProperty("finish_reason",out var reason) && reason.ValueKind==JsonValueKind.String &&
                            reason.GetString() is {Length:>0} finishText)
                        {
                            if (finish==null || FinishSeverity(finishText)>=FinishSeverity(finish))
                                finish=finishText;
                            phase=StreamPhase.Finished;
                        }
                        if (choice.TryGetProperty("usage",out var choiceMeter) && choiceMeter.ValueKind==JsonValueKind.Object)
                            usage=ReadUsage(choiceMeter);
                    }
                }
                if (root.TryGetProperty("usage",out var meter) && meter.ValueKind==JsonValueKind.Object) usage=ReadUsage(meter);
            }
        }
        catch (Exception ex) when (Sse.BadPayload(ex)) { throw new ModelError("BAD_STREAM"); }
        if (finish==null) throw new ModelError(phase==StreamPhase.Done ? "BAD_STREAM" : "TRUNCATED");
        // Providers that do not stream usage are marked, never counted as zero cost.
        usage??=new Usage(0,0,BillingSource:"unreported");
        if (refused || finish=="content_filter") throw new ModelError("REFUSAL",true,usage:usage);
        if (finish=="length") throw new ModelError("TRUNCATED",true,usage:usage);
        var list=calls.Values.Select(p=>new ToolCall(p.Id ?? "",p.Name ?? "",p.Arguments.Length==0 ? "{}" : p.Arguments.ToString())).ToArray();
        if (list.Any(c=>c.Id.Length==0 || c.Name.Length==0)) throw new ModelError("INVALID_TOOL_ARGUMENTS",true,usage:usage);
        if (list.Length==0 && string.IsNullOrWhiteSpace(text.ToString())) throw new ModelError("EMPTY_RESPONSE",true,usage:usage);
        return new(text.ToString(),list,usage,PrivateReasoning:list.Length==0 || reasoning.Length==0 ? null : reasoning.ToString());
    }

    private static Usage ReadUsage(JsonElement meter)
    {
        static int Count(JsonElement node,string name)=>node.ValueKind==JsonValueKind.Object && node.TryGetProperty(name,out var v) &&
            v.ValueKind==JsonValueKind.Number
                ? (v.TryGetInt32(out var iv) ? Math.Max(0,iv) : (int)Math.Clamp(Math.Round(v.GetDouble()),0,int.MaxValue))
                : 0;
        var input=Count(meter,"prompt_tokens");
        var output=Count(meter,"completion_tokens");
        var cached=meter.TryGetProperty("prompt_tokens_details",out var pd) ? Count(pd,"cached_tokens") :
            Count(meter,"prompt_cache_hit_tokens");
        var thinking=meter.TryGetProperty("completion_tokens_details",out var cd) ? Count(cd,"reasoning_tokens") : 0;
        return new Usage(input,output,Math.Min(thinking,output),CacheRead:Math.Min(cached,input));
    }
}
