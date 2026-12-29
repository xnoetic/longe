using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker;
using Longe.Worker.Auth;
using Longe.Worker.Byok;
using Longe.Worker.ControlPlane;
using Longe.Worker.Embed;
using Longe.Worker.Mcp;
using Longe.Worker.Policy;
using Longe.Worker.Routines;
using Longe.Worker.Secrets;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Longe.Worker.Tests;

// Real loopback HTTP + SSE + SQLite test harness for Longe.Worker acceptance tests (A-1..A-6, A-14).

public sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
{
    private long utcTicks = initialUtc.ToUniversalTime().Ticks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref utcTicks), TimeSpan.Zero);

    public void Advance(TimeSpan delta) => Interlocked.Add(ref utcTicks, delta.Ticks);
}

// Stands in for both the deployment-wide endpoint and the per-source routed client.
public sealed class ScriptedModelClient : ICoreModelClient, IRoutedModelClient
{
    private readonly ConcurrentQueue<CoreModelRequest> captured = new();
    private readonly ConcurrentQueue<ModelCallRoute> routes = new();
    private Func<CoreModelRequest, Func<string, CancellationToken, Task>, CancellationToken, Task<CoreModelResponse>> handler;

    public ScriptedModelClient(
        Func<CoreModelRequest, Func<string, CancellationToken, Task>, CancellationToken, Task<CoreModelResponse>>? handler = null)
    {
        this.handler = handler ?? DefaultEchoHandler;
    }

    public IReadOnlyList<CoreModelRequest> CapturedRequests => captured.ToArray();
    public IReadOnlyList<ModelCallRoute> CapturedRoutes => routes.ToArray();

    public void SetHandler(
        Func<CoreModelRequest, Func<string, CancellationToken, Task>, CancellationToken, Task<CoreModelResponse>> nextHandler) =>
        handler = nextHandler;

    public void ClearCaptured()
    {
        while (captured.TryDequeue(out _)) { }
    }

    public Task<CoreModelResponse> CompleteAsync(
        CoreModelRequest request,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct = default)
    {
        captured.Enqueue(request);
        return handler(request, onTextDelta, ct);
    }

    public Task<CoreModelResponse> CompleteRoutedAsync(
        CoreModelRequest request,
        ModelCallRoute route,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct = default)
    {
        routes.Enqueue(route);
        return CompleteAsync(request, onTextDelta, ct);
    }

    private static async Task<CoreModelResponse> DefaultEchoHandler(
        CoreModelRequest req,
        Func<string, CancellationToken, Task> onDelta,
        CancellationToken ct)
    {
        var reply = $"echo:{req.Messages[^1].Content}";
        await onDelta(reply, ct).ConfigureAwait(false);
        return new CoreModelResponse(reply, [], new CoreModelUsage(10, 5));
    }
}

public sealed class RecordingTokenExchangeClient(TimeProvider clock) : ITokenExchangeClient
{
    private readonly ConcurrentQueue<TokenExchangeRequest> calls = new();
    private readonly ConcurrentDictionary<string, bool> revokedTargets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> deniedRoutineAccounts = new(StringComparer.Ordinal);
    private int counter;

    public IReadOnlyList<TokenExchangeRequest> Calls => calls.ToArray();

    public void RevokeAccount(string tenantId, string accountId) =>
        revokedTargets[$"{tenantId}\0{accountId}"] = true;

    public void RevokeToolForAccount(string tenantId, string accountId, string toolName) =>
        revokedTargets[$"{tenantId}\0{accountId}\0{toolName}"] = true;

    public void DenyRoutinePurpose(string tenantId, string accountId) =>
        deniedRoutineAccounts[$"{tenantId}\0{accountId}"] = true;

    public void AllowRoutinePurpose(string tenantId, string accountId) =>
        deniedRoutineAccounts.TryRemove($"{tenantId}\0{accountId}", out _);

    public void RestoreAll()
    {
        revokedTargets.Clear();
        deniedRoutineAccounts.Clear();
    }

    /// <summary>Optional hook run inside every exchange (after recording, before issuing) to inject races (R-9).</summary>
    public Func<TokenExchangeRequest, CancellationToken, Task>? BeforeIssue { get; set; }

    public async Task<TokenExchangeResult> ExchangeAsync(TokenExchangeRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        calls.Enqueue(request);

        var hook = BeforeIssue;
        if (hook is not null)
            await hook(request, ct).ConfigureAwait(false);

        if (request.Purpose == TokenExchangePurpose.Routine &&
            deniedRoutineAccounts.ContainsKey($"{request.TenantId}\0{request.AccountId}"))
        {
            return TokenExchangeResult.Denied("ROUTINE_PURPOSE_DENIED", "企业侧拒绝例行用途委托换票");
        }

        if (revokedTargets.ContainsKey($"{request.TenantId}\0{request.AccountId}") ||
            revokedTargets.ContainsKey($"{request.TenantId}\0{request.AccountId}\0{request.TargetTool}"))
        {
            return TokenExchangeResult.Reauth("企业侧已收回该员工工具权限");
        }

        var seq = Interlocked.Increment(ref counter);
        var token = $"sut-{request.TenantId}-{request.AccountId}-g{request.AuthGeneration}-{request.TargetTool}-{seq}";
        return TokenExchangeResult.Ok(token, clock.GetUtcNow().AddSeconds(30));
    }
}

public sealed record RecordedToolInvocation(
    ToolExecutionRequest Request,
    string? DelegatedSingleUseToken);

public sealed class DelegateToolProvider(
    string providerId,
    IReadOnlyList<ToolDescriptor> descriptors,
    Func<ToolExecutionRequest, string?, CancellationToken, Task<RawToolInvocationOutput>> invoker) : IToolProvider
{
    private readonly ConcurrentQueue<RecordedToolInvocation> invocations = new();

    public string ProviderId { get; } = providerId;
    public IReadOnlyList<RecordedToolInvocation> Invocations => invocations.ToArray();

    public IReadOnlyList<ToolDescriptor> DescribeTools() => descriptors;

    public Task<RawToolInvocationOutput> InvokeRawAsync(ToolExecutionRequest request, CancellationToken ct = default)
    {
        var token = DelegatedToolTokenScope.Current;
        invocations.Enqueue(new RecordedToolInvocation(request, token));
        return invoker(request, token, ct);
    }
}

// Id is the numeric seq part of the SSE id; RawId is the full `epoch:seq` cursor (R-2 §2).
public sealed record SseEventFrame(long? Id, string EventType, string DataJson, string? RawId = null);

public sealed class WorkerTestHost : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly string dbPath;

    private WorkerTestHost(
        WebApplication app,
        string dbPath,
        Uri baseAddress,
        MutableTimeProvider clock,
        ScriptedModelClient modelClient,
        RecordingTokenExchangeClient tokenExchange)
    {
        this.app = app;
        this.dbPath = dbPath;
        Clock = clock;
        ModelClient = modelClient;
        TokenExchange = tokenExchange;
        Client = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(30) };
        Store = app.Services.GetRequiredService<IWorkerStore>();
        Tokens = app.Services.GetRequiredService<JwtTokenService>();
        ToolGateway = app.Services.GetRequiredService<IToolGatewayPort>();
        RoutineService = app.Services.GetRequiredService<WorkerRoutineService>();
        PersonalMcp = app.Services.GetRequiredService<PersonalMcpGateway>();
        ByokService = app.Services.GetRequiredService<WorkerByokService>();
        EmbedAuth = app.Services.GetRequiredService<WorkerEmbedAuthService>();
        SecretVault = app.Services.GetRequiredService<EnvelopeSecretVault>();
        ActiveCalls = app.Services.GetRequiredService<WorkerActiveCallRegistry>();
    }

    public IServiceProvider Services => app.Services;
    public HttpClient Client { get; }
    public IWorkerStore Store { get; }
    public JwtTokenService Tokens { get; }
    public IToolGatewayPort ToolGateway { get; }
    public WorkerRoutineService RoutineService { get; }
    public PersonalMcpGateway PersonalMcp { get; }
    public WorkerByokService ByokService { get; }
    public WorkerEmbedAuthService EmbedAuth { get; }
    public EnvelopeSecretVault SecretVault { get; }
    public WorkerActiveCallRegistry ActiveCalls { get; }
    public MutableTimeProvider Clock { get; }
    public ScriptedModelClient ModelClient { get; }
    public RecordingTokenExchangeClient TokenExchange { get; }
    public string SqliteDbPath => dbPath;

    public static async Task<WorkerTestHost> StartAsync(
        int maxBufferedEventsPerSession = 512,
        IEnumerable<IToolProvider>? toolProviders = null,
        IEmploymentStatusClient? employmentStatusClient = null,
        IDnsResolver? dnsResolver = null,
        ITcpSocketConnector? socketConnector = null,
        TimeSpan? embedSessionLifetime = null,
        Action<WorkerAuthOptions>? configureAuth = null,
        Action<WorkerOptions>? configure = null,
        bool scriptedModel = true,
        Action<WorkerOptions>? configureWorker = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"longe-worker-test-{Guid.NewGuid():N}.db");
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        var modelClient = new ScriptedModelClient();
        var tokenExchange = new RecordingTokenExchangeClient(clock);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing"
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddSingleton<TimeProvider>(clock);
        // scriptedModel = false keeps the production model client, for tests against real loopback providers.
        if (scriptedModel)
        {
            builder.Services.AddSingleton<ICoreModelClient>(modelClient);
            builder.Services.AddSingleton<IRoutedModelClient>(modelClient);
        }
        builder.Services.AddSingleton<ITokenExchangeClient>(tokenExchange);
        if (employmentStatusClient is not null)
            builder.Services.AddSingleton(employmentStatusClient);
        if (dnsResolver is not null)
            builder.Services.AddSingleton(dnsResolver);
        if (socketConnector is not null)
            builder.Services.AddSingleton(socketConnector);

        // Registrations made here win over the defaults (TryAddSingleton), e.g. an InterceptedStore.
#if LONGE_TEST_POSTGRES
        var factory = await PrivatePostgresFixture.CreateAsync();
        builder.Services.AddSingleton<IPostgresConnectionFactory>(factory);
#endif
        configureServices?.Invoke(builder.Services);
        builder.Services.AddLongeWorker(opt =>
        {
            opt.Storage.SqliteDbPath = dbPath;
#if LONGE_TEST_POSTGRES
            opt.Storage.Provider = WorkerDatabaseProvider.PostgreSql;
#endif
            opt.EventBus.MaxBufferedEventsPerSession = maxBufferedEventsPerSession;
            // The scripted model runs in this process, so the built-in aliases keep their labels.
            opt.Models.GlobalTrustLevel = EgressTrustLevel.InternalOnly;
            opt.Models.ByokTemplates["openai"] = new Uri("https://byok.example.com/v1");
            if (embedSessionLifetime.HasValue)
                opt.Auth.EmbedSessionLifetime = embedSessionLifetime.Value;
            // S-14, R-1: default registered embed host client, bound to tenant-a only, with its own secret.
            opt.Auth.RegisterEmbedClient("client-web", System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), ["tenant-a"]);
            configureAuth?.Invoke(opt.Auth);
            // S-12, R-11: tests drive routine slots themselves unless they opt in to the background scheduler.
            opt.Routines.Enabled = false;
            opt.EmploymentStatus.AllowLocalAccountFallback = true;
            configureWorker?.Invoke(opt);
            configure?.Invoke(opt);
            dbPath = opt.Storage.SqliteDbPath;
        });

        var app = builder.Build();
        await app.Services.GetRequiredService<IWorkerStore>().InitializeAsync().ConfigureAwait(false);
#if LONGE_TEST_POSTGRES
        Assert.IsType<PostgresWorkerStoreAdapter>(InterceptedStore.Unwrap(app.Services.GetRequiredService<IWorkerStore>()));
        Assert.False(File.Exists(dbPath));
#endif

        if (toolProviders is not null)
        {
            var gateway = app.Services.GetRequiredService<IToolGatewayPort>();
            foreach (var p in toolProviders)
                gateway.RegisterProvider(p);
        }

        app.MapLongeWorkerEndpoints();
        await app.StartAsync().ConfigureAwait(false);

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        var baseUri = new Uri(addresses!.Addresses.First());

        return new WorkerTestHost(app, dbPath, baseUri, clock, modelClient, tokenExchange);
    }

    public Task<AccountRecord> SeedAccountAsync(
        string tenantId,
        string accountId,
        long authGeneration = 1,
        WorkerAccountStatus status = WorkerAccountStatus.Active,
        bool autoSaveMemory = true) =>
        ((RelationalWorkerStore)InterceptedStore.Unwrap(Store)).SeedAccountAsync(tenantId, accountId, status, authGeneration, autoSaveMemory);

    public string IssueDataToken(
        string tenantId,
        string clientAppId,
        string accountId,
        long authGeneration = 1,
        TimeSpan? lifetime = null) =>
        Tokens.IssueDataPlaneToken(tenantId, clientAppId, accountId, authGeneration, lifetime ?? TimeSpan.FromMinutes(10));

    public string IssueAdminToken(
        WorkerAdminKind kind,
        string adminId,
        string? tenantId,
        TimeSpan? lifetime = null) =>
        Tokens.IssueAdminPlaneToken(kind, adminId, tenantId, lifetime ?? TimeSpan.FromMinutes(10));

    public async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        string? bearerToken,
        object? jsonBody = null,
        CancellationToken ct = default)
    {
        var req = new HttpRequestMessage(method, path);
        if (!string.IsNullOrWhiteSpace(bearerToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (jsonBody is not null)
            req.Content = JsonContent.Create(jsonBody, options: CoreDigest.Json);
        return await Client.SendAsync(req, ct).ConfigureAwait(false);
    }

    public async Task<string> CreateSessionAsync(
        string bearerToken,
        string? title = null,
        bool incognito = false,
        SensitivityLevel initialWatermark = SensitivityLevel.Public)
    {
        using var resp = await SendAsync(
            HttpMethod.Post,
            "/v1/sessions",
            bearerToken,
            new { title, incognito, initialWatermark }).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        using var doc = await ParseJsonAsync(resp).ConfigureAwait(false);
        return doc.RootElement.GetProperty("sessionId").GetString()!;
    }

    public Task<IReadOnlyList<SseEventFrame>> ReadSseUntilAsync(
        string bearerToken,
        string sessionId,
        long afterSeq,
        Func<SseEventFrame, bool> stopPredicate,
        TimeSpan? timeout = null) =>
        // R-2 §2: A bare number names no epoch and only yields a resync, which races with a turn that ends first.
        ReadSseUntilAsync(bearerToken, sessionId, WorkerEventCursor.Format(Services.GetRequiredService<WorkerEventBus>().Epoch, afterSeq), stopPredicate, timeout);

    public async Task<IReadOnlyList<SseEventFrame>> ReadSseUntilAsync(
        string bearerToken,
        string sessionId,
        string afterSeqCursor,
        Func<SseEventFrame, bool> stopPredicate,
        TimeSpan? timeout = null,
        string? lastEventId = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/v1/sessions/{sessionId}/events?afterSeq={Uri.EscapeDataString(afterSeqCursor)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (lastEventId is not null)
            req.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var frames = new List<SseEventFrame>();
        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        long? currentId = null;
        string? currentRawId = null;
        string? currentEvent = null;
        var dataLines = new List<string>();

        while (!cts.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            if (line is null)
                break;

            if (line.Length == 0)
            {
                if (currentEvent is not null)
                {
                    var frame = new SseEventFrame(currentId, currentEvent, string.Join("\n", dataLines), currentRawId);
                    frames.Add(frame);
                    if (stopPredicate(frame))
                        break;
                }
                currentId = null;
                currentRawId = null;
                currentEvent = null;
                dataLines.Clear();
                continue;
            }

            if (line.StartsWith("id:", StringComparison.Ordinal))
            {
                currentRawId = line[3..].Trim();
                var colon = currentRawId.LastIndexOf(':');
                if (long.TryParse(colon < 0 ? currentRawId : currentRawId[(colon + 1)..], out var parsed))
                    currentId = parsed;
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = line[6..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                dataLines.Add(line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..]);
            }
        }

        return frames;
    }

    /// <summary>R-3: The number on the latest user message as the model received it; null when it was given none.</summary>
    public static long? SourceSeqSeenByModel(CoreModelRequest req)
    {
        var last = req.Messages.Last(m => m.Role == "user").Content;
        const string marker = "[sourceSeq=";
        return last.StartsWith(marker, StringComparison.Ordinal) && last.IndexOf("]\n", StringComparison.Ordinal) is > 0 and var end
            ? long.Parse(last[marker.Length..end], System.Globalization.CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>`save_memory` arguments that cite the message the way a model must: from what it was sent.</summary>
    public static string SaveMemoryArgs(CoreModelRequest req, string content) =>
        JsonSerializer.Serialize(new { sourceSeq = SourceSeqSeenByModel(req) ?? -1, content }, CoreDigest.Json);

    public static async Task<JsonDocument> ParseJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return JsonDocument.Parse(text);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await app.StopAsync().ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);

        TryDelete(dbPath);
        TryDelete(dbPath + "-wal");
        TryDelete(dbPath + "-shm");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Ignore transient lock cleanup in temp dir.
        }
    }
}
