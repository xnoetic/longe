using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// In-memory marker only. No keychain, environment variables, forwarding or user content.
internal sealed class FixtureSecret : IDeviceSecret
{
    private byte[]? marker;
    internal int Reads;
    public bool Available=>true;
    public byte[] Resolve()
    {
        Interlocked.Increment(ref Reads);
        return marker?.ToArray() ?? throw new DeskError("NO_CREDENTIAL");
    }
    public void Save(byte[] value)=>marker=value.ToArray();
    public void Clear()=>marker=null;
}

internal sealed record RequestSample(string Model,string? Session,bool UserAgent,bool ExpectedMarker,
    bool RoleTool,bool PrivateReturned,bool Excluded,int Limit,int Length);
internal sealed class LoopbackGo : IAsyncDisposable
{
    private readonly HttpListener server=new();
    // Close() can fail the pending accept before IsListening turns false. Decide by our own intent.
    private volatile bool closing;
    private readonly Task loop;
    internal Uri Endpoint { get; }
    internal readonly ConcurrentQueue<RequestSample> Received=new();
    internal string Expected="local-only-test";
    internal int InferenceStatus=200;
    internal string? Limited;
    internal int Rejections;
    internal bool Broken;
    internal Func<JsonElement,string>? Reply;
    internal int Probes;
    internal readonly ConcurrentQueue<(string Path,string? Session)> Metadata=[];
    internal LoopbackGo()
    {
        using var port=new TcpListener(IPAddress.Loopback,0);
        port.Start();
        Endpoint=new Uri($"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/");
        port.Stop();
        server.Prefixes.Add(Endpoint.ToString());
        server.Start();
        loop=Task.Run(ListenAsync);
    }
    internal static object CatalogRow(string id)=>new
    {
        id,recommended_api="chat-completions",
        capabilities=new {tools=new {supported=true},reasoning=new {effort=new[]{"low"}}},
        api=new Dictionary<string,object>
        {
            ["chat-completions"]=new {base_url=GoClient.Api+"openai/v1",capabilities=new {tools=new {choice=new[]{"auto"}}}}
        },
        cost=new
        {
            text=new {input=new {price=.15m,cache=new{read=.03m}},output=new {price=id==GoClient.First ? .6m : .5m}},
            multipliers=new[]{new {factor=id==GoClient.First ? 2 : 1}}
        },
        go=new {monthly_usage=new {go=id==GoClient.First ? 100 : 60}},limit=new {context=1000000,output=130000}
    };
    private object Windows()
    {
        object Meter(string name)=>new {status=Limited==name ? "rate-limited":"ok",percent=20,
            resetsAt=DateTimeOffset.UtcNow.AddHours(1)};
        return new {usage=new {rolling=Meter("rolling"),weekly=Meter("weekly"),monthly=Meter("monthly")}};
    }
    internal static string Event(string model,object delta,string? finish=null)
        =>"data: "+TestWire.Text(new {id="frame",model,choices=new[]{new {index=0,delta,finish_reason=finish}}})+"\r\n\r\n";
    internal static string Final(string model,string plan="go")=>"data: "+TestWire.Text(new {id="frame",model,
        choices=Array.Empty<object>(),usage=new {cost=0,opencode=new {billing_source=plan,list_cost=.00003m,
            allowance=.00003m,tokens=new {input=68,output=22,reasoning=10,cache_read=12,cache_write_5m=0,cache_write_1h=0}}}})+
        "\n\ndata: [DONE]\n\n";
    internal static string Say(string model)=>Event(model,new{role="assistant",content="材料🧭"})+
        Event(model,new{content="已核对"},"stop")+Final(model);

    private async Task ListenAsync()
    {
        try
        {
            while (server.IsListening)
            {
                var context=await server.GetContextAsync();
                var request=context.Request;
                using var reply=context.Response;
                var path=request.Url!.AbsolutePath;
                var header=request.UserAgent?.StartsWith("Longe/",StringComparison.Ordinal)==true;
                var session=request.Headers["x-opencode-session"];
                bool marked=request.Headers["Authorization"]=="Bearer "+Expected;
                var output="";
                reply.ContentType="application/json";
                if (!header || string.IsNullOrWhiteSpace(session))
                {
                    Interlocked.Increment(ref Rejections);
                    reply.StatusCode=400;
                }
                else if (!marked) reply.StatusCode=401;
                else if (path=="/v1/models")
                {
                    Metadata.Enqueue((path,session));
                    output=TestWire.Text(new{data=new[]{CatalogRow(GoClient.First),CatalogRow(GoClient.Second)}});
                }
                else if (path=="/v1/usage") { Metadata.Enqueue((path,session)); Interlocked.Increment(ref Probes); output=TestWire.Text(Windows()); }
                else if (path=="/openai/v1/chat/completions" && request.HttpMethod=="POST")
                {
                    using var body=await JsonDocument.ParseAsync(request.InputStream);
                    var root=body.RootElement;
                    var model=root.GetProperty("model").GetString()!;
                    var messages=root.GetProperty("messages").EnumerateArray().ToArray();
                    var hasTool=messages.Any(m=>m.GetProperty("role").GetString()=="tool");
                    Received.Enqueue(new(model,session,header,marked,hasTool,
                        messages.Any(m=>m.TryGetProperty("reasoning_content",out _)),
                        root.GetRawText().Contains("NOT_SELECTED",StringComparison.Ordinal),
                        root.GetProperty("max_tokens").GetInt32(),(int)request.ContentLength64));
                    reply.StatusCode=InferenceStatus;
                    reply.ContentType="text/event-stream";
                    if (InferenceStatus==302) reply.RedirectLocation=Endpoint+"never";
                    if (Reply!=null) output=Reply(root);
                    else if (root.TryGetProperty("tools",out _) && !hasTool)
                    {
                        var head=messages[0].GetProperty("content").GetString()!;
                        using var index=JsonDocument.Parse(head[head.IndexOf("[{",StringComparison.Ordinal)..]);
                        var material=index.RootElement[0].GetProperty("materialId").GetString();
                        var call=new {index=0,id="controlled",type="function",function=new
                            { name=Contracts.Read,arguments=TestWire.Text(new {materialId=material}) }};
                        output=Event(model,new {reasoning_content="PRIVATE_FIXTURE",tool_calls=new[]{call}},"tool_calls")+Final(model);
                    }
                    else output=Broken ? Event(model,new {content="半截"}) : Say(model);
                }
                else reply.StatusCode=404;
                var bytes=Wire.Utf8.GetBytes(output);
                reply.ContentLength64=bytes.Length;
                await reply.OutputStream.WriteAsync(bytes);
            }
        }
        catch (Exception ex) when ((closing || !server.IsListening) && ex is HttpListenerException or ObjectDisposedException) { }
    }
    public async ValueTask DisposeAsync()
    {
        closing=true;
        server.Close();
        await loop;
    }
}
