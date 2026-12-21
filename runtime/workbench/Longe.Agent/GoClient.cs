using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

internal sealed record GoAction(string Action,string? Secret=null,string? Plan=null,bool BalanceOff=false,
    string? Model=null,string? Session=null,string? Stage=null,decimal Cap=0,bool Confirmed=false,bool Rechecked=false,
    bool Resume=false,int Number=0);

// Only the owner surface can arm a bounded job. Checking the account is a separate action,
// makes no inference and sends no conversation. No credential is resolved on startup.
internal sealed class GoClient : IConnectionSettings,IAsyncDisposable
{
    internal const string First="deepseek-v4.1-flash", Second="glm-5.3-flash";
    internal const string Api="https://opencode.ai/inference/go/";
    private readonly DeskBinding app;
    private readonly TimeProvider clock;
    private readonly IDeviceSecret secret;
    private readonly GoLedger ledger;
    private readonly HttpClient http;
    private readonly string folder;
    private readonly object gate=new();
    private enum GoClientPhase { Unconfigured, Unverified, Checking, Verified, Failed, Stopped, Closed }
    private enum GoArmingState { Disarmed, Armed, BoundIdle, BoundInFlight }

    private static string PhaseName(GoClientPhase value)=>value switch
    {
        GoClientPhase.Unconfigured=>"unconfigured",
        GoClientPhase.Unverified=>"unverified",
        GoClientPhase.Checking=>"checking",
        GoClientPhase.Verified=>"verified",
        GoClientPhase.Failed=>"failed",
        GoClientPhase.Stopped=>"stopped",
        _=>"closed"
    };

    private string Marker=>Path.Combine(folder,"configured.json");
    private GoClientPhase phase=GoClientPhase.Unconfigured;
    private GoArmingState arming=GoArmingState.Disarmed;
    private string? issue,plan,checkedSession;
    private GoPrice[] catalogue=[];
    private GoWindows? windows;
    private GoPermit? armed;
    private string? task;
    private Task probe=Task.CompletedTask;
    private Task flight=Task.CompletedTask;
    private Task? disposeTask;
    private CancellationTokenSource stop=new();

    internal GoClient(DeskBinding binding,IDeviceSecret? vault=null,Uri? testEndpoint=null,TimeProvider? time=null)
    {
        if (testEndpoint!=null && (vault==null || !testEndpoint.IsLoopback ||
            testEndpoint.Scheme!=Uri.UriSchemeHttp || !string.IsNullOrEmpty(testEndpoint.UserInfo)))
            throw new ArgumentException("loopback only");
        app=binding;
        clock=time ?? TimeProvider.System;
        folder=Path.Combine(Wire.Absolute(app.Store),"connection");
        var partition=Wire.Digest(new {app.Identity,folder,Api});
        secret=vault ?? (OperatingSystem.IsLinux() ? new LinuxSecretService(partition) : new DeviceKeychain(partition));
        ledger=new GoLedger(folder,partition,clock);
        if (LocalPathProbe.InspectKind(Marker)!=null) phase=GoClientPhase.Unverified;
        http=new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect=false,UseCookies=false,UseProxy=false,MaxResponseHeadersLength=48,
            ConnectTimeout=TimeSpan.FromSeconds(12),PooledConnectionLifetime=TimeSpan.Zero,
            AutomaticDecompression=DecompressionMethods.None
        })
        {
            BaseAddress=testEndpoint ?? new Uri(Api),Timeout=Timeout.InfiniteTimeSpan,
            DefaultVersionPolicy=HttpVersionPolicy.RequestVersionExact
        };
    }

    internal IEnumerable<IModel> Models()=>[new GoModel(this,First),new GoModel(this,Second)];
    internal ModelProfile Profile(string model)
    {
        lock (gate)
        {
            var fit=armed?.Price.Model==model ? armed : null;
            return new(model,model,"OpenCode Go · opencode.ai",true,fit?.Price.Capacity ?? 0,
                fit?.Limit.Output ?? 0,true,fit?.Limit.Input ?? 0);
        }
    }

    private void ResetVerifiedState()
    {
        armed=null;
        task=null;
        arming=GoArmingState.Disarmed;
        windows=null;
        checkedSession=null;
        catalogue=[];
        plan=null;
    }

    // The approval belongs to the account that was checked. Drop it before the key changes: a later step of the
    // same change may fail, and the new key must never go out under the old approval.
    private void DropCheck()
    {
        ResetVerifiedState();
        issue=null;
        phase=LocalPathProbe.InspectKind(Marker)!=null ? GoClientPhase.Unverified : GoClientPhase.Unconfigured;
    }

    public object Describe()
    {
        lock (gate) return new {available=secret.Available,status=PhaseName(phase),issue,plan,destination=Api,windows,
            models=catalogue.Select(p=>p.Model).ToArray(),calibration=new {first=First,second=Second},
            armed=armed?.Price.Model,
            stage=armed?.Limit.Stage,until=armed?.Until,inFlight=arming==GoArmingState.BoundInFlight || !flight.IsCompleted,meter=ledger.Summary()};
    }

    public object Update(JsonElement input)
    {
        var request=input.Input<GoAction>();
        lock (gate)
        {
            if (phase==GoClientPhase.Closed || !secret.Available) throw new DeskError("NO_KEYCHAIN");
            if (request.Action=="stop")
            {
                ResetVerifiedState();
                issue=null;
                stop.Cancel();
                phase=GoClientPhase.Stopped;
                return Describe();
            }
            // A stopped request still winds down with the old key and charge.
            if (!probe.IsCompleted || !flight.IsCompleted || arming==GoArmingState.BoundInFlight) throw new DeskError("BUSY");
            if (stop.IsCancellationRequested) { stop.Dispose(); stop=new(); }
            if (request.Action=="arm")
            {
                if (phase!=GoClientPhase.Verified || windows==null || request.Plan!=plan || !request.BalanceOff ||
                    request.Session!=checkedSession ||
                    !request.Confirmed || request.Cap is <=0 or >1) throw new DeskError("CHECK_ACCOUNT");
                ledger.RequireSettled();
                var selected=catalogue.SingleOrDefault(m=>m.Model==request.Model) ?? throw new DeskError("UNSUPPORTED");
                var limit=GoLimit.For(request.Stage!);
                var now=clock.GetUtcNow();
                windows.Require(.000001m,now);
                var permit=new GoPermit(Wire.Id(),Wire.RequireId(request.Session),selected,plan!,windows,limit,
                    request.Cap,now.AddMinutes(10),request.Rechecked);
                armed=ledger.Arm(permit,ConversationId(permit.Session),request.Resume);
                task=null;
                issue=null;
                arming=GoArmingState.Armed;
                return Describe();
            }
            if (request.Action=="save")
            {
                var value=Wire.Utf8.GetBytes(Wire.Plain(request.Secret,4096));
                try
                {
                    DeviceKeychain.Check(value);
                    OwnerOnlyPath.EnsureDirectory(folder);
                    DropCheck();
                    secret.Save(value);
                    Wire.Write(Marker,"{}"u8.ToArray());
                    phase=GoClientPhase.Unverified;
                }
                finally { CryptographicOperations.ZeroMemory(value); }
            }
            else if (request.Action=="clear")
            {
                DropCheck();
                secret.Clear();
                if (LocalPathProbe.InspectKind(Marker)!=null)
                    OwnerOnlyPath.DeleteFileStrict(Marker,OwnerOnlyPath.CaptureFile(Marker,false));
                phase=GoClientPhase.Unconfigured;
            }
            else if (request.Action=="check")
            {
                if (request.Plan is not ("go" or "go-plus" or "go-teams") || !request.BalanceOff)
                    throw new DeskError("BALANCE");
                var selectedSession=Wire.RequireId(request.Session);
                if (phase==GoClientPhase.Unconfigured && LocalPathProbe.InspectKind(Marker)==null)
                    throw new DeskError("NO_CREDENTIAL");
                ResetVerifiedState();
                issue=null;
                phase=GoClientPhase.Checking;
                plan=request.Plan;
                var token=stop.Token;
                probe=Task.Run(()=>ProbeAsync(request.Plan,selectedSession,token));
            }
            else if (request.Action=="settle")
            {
                // R-9, D-26. One row for each explicit confirmation. Validate before discarding the check so
                // an invalid call never wipes live verified state; a confirmed close discards the check.
                if (!request.Confirmed) throw new DeskError("BAD_INPUT");
                ledger.CloseAtReserve(request.Number);
                DropCheck();
            }
            else throw new DeskError("BAD_INPUT");
            return Describe();
        }
    }

    // Use the same opaque partition for this conversation on every allowed route. No
    // application name, path, user identifier or provider credential is sent as the header.
    internal const string SessionHeader="x-opencode-session";
    internal static string ConversationId(DeskBinding app,string session)=>Wire.Digest(new {app.Identity,
        store=Wire.Hash(Wire.Utf8.GetBytes(app.Store)),Session=Wire.RequireId(session),provider="opencode-go"});
    private string ConversationId(string session)=>ConversationId(app,session);

    private HttpRequestMessage Request(HttpMethod method,string path,string session)
    {
        if (path is not ("v1/models" or "v1/usage" or "openai/v1/chat/completions")) throw new DeskError("DENIED");
        var message=new HttpRequestMessage(method,path);
        message.Headers.UserAgent.ParseAdd("Longe/"+(typeof(GoClient).Assembly.GetName().Version?.ToString() ?? "1.0"));
        message.Headers.ConnectionClose=true;
        message.Headers.Add(SessionHeader,session);
        var bytes=secret.Resolve();
        try
        {
            DeviceKeychain.Check(bytes);
            message.Headers.Authorization=new AuthenticationHeaderValue("Bearer",Wire.Utf8.GetString(bytes));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return message;
    }

    private static void CheckResponse(HttpResponseMessage response)
    {
        if (response.StatusCode==HttpStatusCode.OK) return;
        var code=(int)response.StatusCode switch
        {
            401=>"AUTH",403=>"FORBIDDEN",429=>"RATE_LIMIT",>=300 and <400=>"REDIRECT",
            >=500=>"SERVER",_=>"MODEL_ERROR"
        };
        var delay=response.Headers.RetryAfter;
        var after=delay?.Delta ?? delay?.Date-DateTimeOffset.UtcNow;
        // No definitive usage for a rejected HTTP request. Do not infer that the charge was zero.
        throw new ModelError(code,false,after);
    }

    private async Task<JsonElement> PublicDataAsync(string path,string session,CancellationToken token)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        Task<HttpResponseMessage>? pending=null;
        HttpRequestMessage? request=null;
        try
        {
            await app.AtBoundary(()=>
            {
                lock (gate)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (phase==GoClientPhase.Closed) throw new DeskError("DENIED");
                    request=Request(HttpMethod.Get,path,ConversationId(session));
                    pending=http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
                }
            },timeout.Token).ConfigureAwait(false);
            using var response=await pending!.ConfigureAwait(false);
            CheckResponse(response);
            await response.Content.LoadIntoBufferAsync(2*1024*1024,timeout.Token).ConfigureAwait(false);
            var bytes=await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=32 });
            return doc.RootElement.Clone();
        }
        finally { request?.Dispose(); }
    }

    internal static GoPrice? Price(JsonElement row,string plan)
    {
        var id=row.GetProperty("id").GetString();
        if (id is not (First or Second)) return null;
        var cap=row.GetProperty("capabilities");
        var api=row.GetProperty("api").GetProperty("chat-completions");
        if (row.GetProperty("recommended_api").GetString()!="chat-completions" ||
            api.GetProperty("base_url").GetString()!=Api+"openai/v1" ||
            !cap.GetProperty("tools").GetProperty("supported").GetBoolean() ||
            !cap.GetProperty("reasoning").GetProperty("effort").EnumerateArray().Any(x=>x.GetString()=="low") ||
            !api.GetProperty("capabilities").GetProperty("tools").GetProperty("choice").EnumerateArray()
                .Any(x=>x.GetString()=="auto")) return null;
        var cost=row.GetProperty("cost");
        var text=cost.GetProperty("text");
        var input=text.GetProperty("input");
        var price=input.GetProperty("price").GetDecimal();
        var output=text.GetProperty("output").GetProperty("price").GetDecimal();
        var factor=1m;
        if (cost.TryGetProperty("multipliers",out var modifiers))
            foreach (var m in modifiers.EnumerateArray()) factor*=Math.Max(1,m.GetProperty("factor").GetDecimal());
        var monthly=row.GetProperty("go").GetProperty("monthly_usage").GetProperty(plan).GetDecimal();
        var limit=row.GetProperty("limit");
        if (price!=.15m || output!=(id==First ? .6m : .5m) || factor>(id==First ? 2 : 1) ||
            input.GetProperty("cache").GetProperty("read").GetDecimal()>price || monthly<=0 ||
            input.TryGetProperty("tiers",out _) || cost.TryGetProperty("tiers",out _)) return null;
        return new(id,price,output,factor,monthly,limit.GetProperty("context").GetInt32(),limit.GetProperty("output").GetInt32());
    }

    internal static GoWindows CheckWindows(JsonElement data,DateTimeOffset now)
    {
        var expiry=now.AddMinutes(10);
        int Window(string key)
        {
            var w=data.GetProperty("usage").GetProperty(key);
            var reset=w.GetProperty("resetsAt").GetDateTimeOffset();
            if (reset<expiry) expiry=reset;
            var percent=w.GetProperty("percent").GetInt32();
            if (w.GetProperty("status").GetString()!="ok" || percent is <0 or >=100)
                throw new DeskError("USAGE_LIMIT");
            return percent;
        }
        var windows=new GoWindows(Window("rolling"),Window("weekly"),Window("monthly"),expiry);
        windows.Require(.000001m,now);
        return windows;
    }

    private async Task ProbeAsync(string tier,string session,CancellationToken token)
    {
        try
        {
            var models=await PublicDataAsync("v1/models",session,token).ConfigureAwait(false);
            var prices=models.GetProperty("data").EnumerateArray().Select(row=>Price(row,tier)).OfType<GoPrice>().ToArray();
            if (prices.Length==0 || prices.Select(p=>p.Model).Distinct().Count()!=prices.Length)
                throw new DeskError("UNSUPPORTED");
            var usage=await PublicDataAsync("v1/usage",session,token).ConfigureAwait(false);
            var checkedWindows=CheckWindows(usage,clock.GetUtcNow());
            lock (gate)
            {
                if (phase!=GoClientPhase.Checking || token.IsCancellationRequested) return;
                checkedSession=session;
                catalogue=prices;
                windows=checkedWindows;
                phase=GoClientPhase.Verified;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            lock (gate)
            {
                if (token.IsCancellationRequested || phase!=GoClientPhase.Checking) return;
                phase=GoClientPhase.Failed;
                issue=e switch { ModelError err=>err.Code, DeskError err=>err.Code, _=>"CHECK_ACCOUNT" };
            }
        }
    }

    internal void Require(string model,string session,string? job)
    {
        lock (gate)
        {
            ledger.RequireSettled();
            if (phase==GoClientPhase.Closed || armed?.Price.Model!=model || armed.Session!=session || task!=null && job!=task ||
                clock.GetUtcNow()>=armed.Until)
                throw new DeskError("CHECK_ACCOUNT");
        }
    }
    internal bool Retry(string model)
    {
        lock (gate) return armed?.Price.Model==model && armed.Limit.Stage=="normal";
    }

    private GoPermit Validate(string model,Turn turn)
    {
        Require(model,turn.Session,turn.Task);
        var permit=armed!;
        if (arming==GoArmingState.BoundInFlight) throw new DeskError("CHECK_ACCOUNT");
        if (permit.Limit.Stage.StartsWith("smoke",StringComparison.Ordinal) &&
            (turn.Sources.Length!=0 || turn.Tools.Length!=0 || turn.Stage!=Stage.Answer ||
             turn.Messages.Length!=2 || turn.Messages[0].Role!="system" || turn.Messages[1].Role!="user"))
            throw new DeskError("BUDGET");
        return permit;
    }

    // No keychain lookup, charge or I/O to the provider during admission.
    internal void Preflight(string model,Turn turn,int estimated)
    {
        lock (gate) ledger.Check(Validate(model,turn),ConversationId(turn.Session),estimated);
    }

    internal Task<Completion> SendAsync(string model,Turn turn,Action<string> display,CancellationToken token)
    {
        HttpRequestMessage request;
        GoPermit permit;
        Charge reservation;
        TaskCompletionSource tracker;
        CancellationToken stopToken;
        lock (gate)
        {
            permit=Validate(model,turn);
            var session=ConversationId(turn.Session);
            var payload=GoModel.Serialize(model,turn,permit.Limit.Output);
            token.ThrowIfCancellationRequested();
            request=Request(HttpMethod.Post,"openai/v1/chat/completions",session);
            request.Content=new ByteArrayContent(payload);
            request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            try { reservation=ledger.Reserve(permit,session,GoModel.UpperBound(payload,turn)); }
            catch { request.Dispose(); throw; }
            task=turn.Task;
            arming=GoArmingState.BoundInFlight;
            tracker=new(TaskCreationOptions.RunContinuationsAsynchronously);
            flight=tracker.Task;
            stopToken=stop.Token;
        }
        return CompleteAsync(request,permit,reservation,display,token,stopToken,tracker);
    }

    private async Task<Completion> CompleteAsync(HttpRequestMessage request,GoPermit permit,Charge hold,
        Action<string> display,CancellationToken token,CancellationToken stopToken,TaskCompletionSource tracker)
    {
        using var message=request;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token,stopToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(100));
        var start=clock.GetTimestamp();
        long? firstText=null;
        long Elapsed()=>(long)clock.GetElapsedTime(start).TotalMilliseconds;
        void Display(string text)
        {
            if (text.Length>0) firstText??=Elapsed();
            display(text);
        }
        try
        {
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token)
                .ConfigureAwait(false);
            CheckResponse(response);
            if (response.Content.Headers.ContentType?.MediaType!="text/event-stream") throw new ModelError("BAD_STREAM");
            await using var body=await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var reply=await GoStream.ReadAsync(body,permit.Price.Model,Display,timeout.Token).ConfigureAwait(false);
            ledger.Settle(permit,hold,reply.Usage,"settled",firstText,Elapsed());
            return reply;
        }
        catch (ModelError err)
        {
            if (err.Usage!=null) ledger.Settle(permit,hold,err.Usage,"failed",firstText,Elapsed(),err.Code);
            throw;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ModelError("TIMEOUT"); }
        catch (Exception ex) when (ex is IOException or HttpRequestException) { throw new ModelError("TRANSPORT"); }
        finally
        {
            lock (gate)
            {
                if (arming==GoArmingState.BoundInFlight)
                    arming=armed!=null ? GoArmingState.BoundIdle : GoArmingState.Disarmed;
            }
            tracker.TrySetResult();
        }
    }

    public ValueTask DisposeAsync()
    {
        Task? toAwait;
        Task activeProbe=Task.CompletedTask,activeFlight=Task.CompletedTask;
        TaskCompletionSource? gateTcs=null;
        lock (gate)
        {
            if (disposeTask!=null) return new(disposeTask);
            phase=GoClientPhase.Closed;
            ResetVerifiedState();
            stop.Cancel();
            activeProbe=probe;
            activeFlight=flight;
            gateTcs=new(TaskCreationOptions.RunContinuationsAsynchronously);
            toAwait=disposeTask=gateTcs.Task;
        }
        _=DrainDisposeAsync(activeProbe,activeFlight,gateTcs);
        return new(toAwait);
    }

    private async Task DrainDisposeAsync(Task activeProbe,Task activeFlight,TaskCompletionSource gateTcs)
    {
        try
        {
            try { await Task.WhenAll(activeProbe,activeFlight).ConfigureAwait(false); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            finally { http.Dispose(); stop.Dispose(); }
        }
        finally { gateTcs.TrySetResult(); }
    }
}
