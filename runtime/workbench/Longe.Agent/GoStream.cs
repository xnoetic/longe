using System.Text;
using System.Text.Json;

namespace Longe.Agent;

// S-8, S-14. Strict Chat Completions ingress. A failed attempt never returns calls or
// concatenates its display buffer with a later attempt. No raw provider errors leave here.
internal static class GoStream
{
    private sealed class Part
    {
        internal string? Id,Name;
        internal StringBuilder Arguments { get; }=new();
    }
    private enum StreamPhase { Init, Streaming, Finished, Metered }

    private sealed class Parser(string model,Action<string> display)
    {
        private readonly SortedDictionary<int,Part> calls=[];
        private readonly StringBuilder text=new(),reasoning=new();
        private StreamPhase phase=StreamPhase.Init;
        private string? finish,id;
        private Usage? usage;
        private long? sequence;
        private bool refused;
        private int bytes,frames;
        internal void Add(string data,long? position)
        {
            if (phase==StreamPhase.Metered || ++frames>32768 || (bytes+=Wire.Utf8.GetByteCount(data))>4*1024*1024 ||
                sequence!=null && (sequence==long.MaxValue || position!=sequence+1) ||
                frames>1 && sequence==null && position!=null)
                throw new ModelError("BAD_STREAM");
            sequence=position;
            using var doc=JsonDocument.Parse(data,new JsonDocumentOptions {AllowDuplicateProperties=false,MaxDepth=24});
            var root=doc.RootElement;
            var streamId=root.GetProperty("id").GetString();
            if (string.IsNullOrEmpty(streamId) || streamId.Length>256 || id!=null && streamId!=id ||
                root.TryGetProperty("model",out var m) && m.GetString()!=model)
                throw new ModelError("UNEXPECTED_ROUTE");
            id=streamId;
            var choices=root.GetProperty("choices");
            if (choices.GetArrayLength()>1) throw new ModelError("BAD_STREAM");
            if (choices.GetArrayLength()==1)
            {
                var choice=choices[0];
                if (phase is not (StreamPhase.Init or StreamPhase.Streaming) || choice.GetProperty("index").GetInt32()!=0)
                    throw new ModelError("BAD_STREAM");
                phase=StreamPhase.Streaming;
                var delta=choice.GetProperty("delta");
                if (delta.TryGetProperty("role",out var role) && role.GetString()!="assistant")
                    throw new ModelError("BAD_STREAM");
                if (delta.TryGetProperty("content",out var content) && content.GetString() is { } chunk)
                {
                    if (text.Length+chunk.Length>128*1024) throw new ModelError("LIMIT");
                    text.Append(chunk);
                    display(chunk);
                }
                if (delta.TryGetProperty("reasoning_content",out var thinking) && thinking.GetString() is { } privateText)
                    reasoning.Append(privateText);
                if (delta.TryGetProperty("refusal",out var refusal) && !string.IsNullOrEmpty(refusal.GetString()))
                    refused=true;
                if (delta.TryGetProperty("tool_calls",out var fragments) && fragments.ValueKind!=JsonValueKind.Null)
                {
                    foreach (var call in fragments.EnumerateArray())
                    {
                        var index=call.GetProperty("index").GetInt32();
                        if (index is <0 or >=32) throw new ModelError("BAD_STREAM");
                        if (!calls.TryGetValue(index,out var part)) calls[index]=part=new Part();
                        // Later fragments may repeat or blank the header. Only a different value is a second call.
                        if (call.TryGetProperty("type",out var kind) && kind.GetString() is {Length:>0} declared &&
                            declared!="function") throw new ModelError("BAD_STREAM");
                        if (call.TryGetProperty("id",out var identifier) && identifier.GetString() is {Length:>0} callId)
                        {
                            if (part.Id!=null && part.Id!=callId) throw new ModelError("DUPLICATE_CALL");
                            part.Id=callId;
                        }
                        var function=call.GetProperty("function");
                        if (function.TryGetProperty("name",out var name) && name.GetString() is {Length:>0} tool)
                        {
                            if (part.Name!=null && part.Name!=tool) throw new ModelError("DUPLICATE_CALL");
                            part.Name=tool;
                        }
                        if (function.TryGetProperty("arguments",out var args)) part.Arguments.Append(args.GetString());
                        if (part.Arguments.Length>256*1024) throw new ModelError("LIMIT");
                    }
                }
                if (choice.TryGetProperty("finish_reason",out var reason) && reason.ValueKind==JsonValueKind.String &&
                    reason.GetString() is {Length:>0} finishText)
                {
                    finish=finishText;
                    phase=StreamPhase.Finished;
                }
            }
            if (root.TryGetProperty("usage",out var meter) && meter.ValueKind!=JsonValueKind.Null)
            {
                if (phase!=StreamPhase.Finished) throw new ModelError("BAD_STREAM");
                usage=ReadUsage(meter);
                phase=StreamPhase.Metered;
            }
        }

        internal Completion Complete()
        {
            if (phase is StreamPhase.Init or StreamPhase.Streaming || finish==null) throw new ModelError("TRUNCATED");
            if (phase!=StreamPhase.Metered || usage==null) throw new ModelError("UNKNOWN_USAGE");
            if (refused || finish=="content_filter") throw new ModelError("REFUSAL",true,usage:usage);
            if (finish is not ("stop" or "tool_calls") || (finish=="tool_calls")!=(calls.Count>0))
                throw new ModelError("TRUNCATED",true,usage:usage);
            if (calls.Where((item,k)=>k!=item.Key || string.IsNullOrEmpty(item.Value.Id) ||
                string.IsNullOrEmpty(item.Value.Name)).Any())
                throw new ModelError("INVALID_TOOL_ARGUMENTS",true,usage:usage);
            var list=calls.Values.Select(p=>new ToolCall(p.Id!,p.Name!,p.Arguments.ToString())).ToArray();
            if (list.Length==0 && string.IsNullOrWhiteSpace(text.ToString()))
                throw new ModelError("EMPTY_RESPONSE",true,usage:usage);
            return new(text.ToString(),list,usage,PrivateReasoning:list.Length==0 ? null : reasoning.ToString(),
                FinishReason:finish);
        }
    }

    private static Usage ReadUsage(JsonElement meter)
    {
        try
        {
            var charge=meter.GetProperty("cost").GetDecimal();
            var oc=meter.GetProperty("opencode");
            var plan=oc.GetProperty("billing_source").GetString();
            if (charge!=0 || plan is not ("go" or "go-plus" or "go-teams") ||
                oc.TryGetProperty("estimated",out var est) && est.GetBoolean()) throw new ModelError("BILLING");
            var listed=oc.GetProperty("list_cost").GetDecimal();
            var allowance=oc.GetProperty("allowance").GetDecimal();
            var tokens=oc.GetProperty("tokens");
            int Count(string name)
            {
                var n=tokens.GetProperty(name).GetInt32();
                return n>=0 ? n : throw new ModelError("UNKNOWN_USAGE");
            }
            int fresh=Count("input"), cached=Count("cache_read"), shortWrite=Count("cache_write_5m"),
                longWrite=Count("cache_write_1h"), output=Count("output"),thinking=Count("reasoning");
            int input=checked(fresh+cached+shortWrite+longWrite);
            if (thinking>output || input<1 || allowance<0 || listed<0) throw new ModelError("UNKNOWN_USAGE");
            return new(input,output,thinking,allowance,cached,shortWrite,longWrite,listed,plan);
        }
        catch (Exception ex) when (BadPayload(ex)) { throw new ModelError("UNKNOWN_USAGE"); }
    }

    private static bool BadPayload(Exception ex) => ex is JsonException or FormatException or ArgumentException
        or KeyNotFoundException or InvalidOperationException or OverflowException;

    internal static async Task<Completion> ReadAsync(Stream body,string model,Action<string> display,CancellationToken token)
    {
        var parser=new Parser(model,display);
        var bytes=new byte[8192];
        using var buffer=new MemoryStream();
        long? sequence=null;
        int total=0;
        bool HandleLine(string line,out Completion? completed)
        {
            completed=null;
            if (line.Length==0) { sequence=null; return false; }
            if (line.StartsWith(':') || line.StartsWith("event:",StringComparison.Ordinal)) return false;
            if (line.StartsWith("id:",StringComparison.Ordinal))
            {
                if (sequence!=null || !long.TryParse(line[3..],out var value) || value<0)
                    throw new ModelError("BAD_STREAM");
                sequence=value;
                return false;
            }
            if (!line.StartsWith("data:",StringComparison.Ordinal)) throw new ModelError("BAD_STREAM");
            var data=line[5..].TrimStart();
            if (data=="[DONE]")
            {
                completed=parser.Complete();
                return true;
            }
            parser.Add(data,sequence);
            sequence=null;
            return false;
        }
        try
        {
            while (true)
            {
                int n=await body.ReadAsync(bytes,token).ConfigureAwait(false);
                if (n==0)
                {
                    if (buffer.Length>0)
                    {
                        var tail=Wire.Utf8.GetString(buffer.GetBuffer(),0,(int)buffer.Length).TrimEnd('\r');
                        buffer.SetLength(0);
                        // Only a complete last line counts. Half a line means the connection was cut.
                        try { if (HandleLine(tail,out var done)) return done!; }
                        catch (ModelError e) when (e.Code=="BAD_STREAM") { }
                        catch (Exception e) when (BadPayload(e)) { }
                    }
                    throw new ModelError("TRUNCATED");
                }
                if ((total+=n)>5*1024*1024) throw new ModelError("LIMIT");
                for (int i=0;i<n;i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (bytes[i]!=(byte)'\n')
                    {
                        if (buffer.Length>=1024*1024) throw new ModelError("LIMIT");
                        buffer.WriteByte(bytes[i]);
                        continue;
                    }
                    var line=Wire.Utf8.GetString(buffer.GetBuffer(),0,(int)buffer.Length).TrimEnd('\r');
                    buffer.SetLength(0);
                    if (HandleLine(line,out var done)) return done!;
                }
            }
        }
        catch (Exception ex) when (BadPayload(ex)) { throw new ModelError("BAD_STREAM"); }
    }
}
