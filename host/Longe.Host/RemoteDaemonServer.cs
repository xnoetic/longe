using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Longe.Core;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Routing;

namespace Longe.Host;

/// <summary>
/// R-105..R-108 (D-141, #425). Physically isolated Kestrel HTTP/TLS pipeline &amp; EndpointDataSource
/// for the personal remote daemon (default port 17311).
/// Strictly mounts ONLY the closed /remote/v1/* contract (and browser workbench shell in #429);
/// LocalServer's /api/* routes physically do not exist on this pipeline.
/// </summary>
internal sealed class RemoteDaemonServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly X509Certificate2? ownedCert;

    public int BoundPort { get; private set; }
    public string? CertSpkiSha256 { get; }

    private RemoteDaemonServer(WebApplication app, X509Certificate2? ownedCert, string? certSpkiSha256)
    {
        this.app = app;
        this.ownedCert = ownedCert;
        CertSpkiSha256 = certSpkiSha256;
    }

    internal static RemoteDaemonServer Create(
        RemoteDaemonService service,
        RemoteDaemonConfigRecord cfg,
        Action<WebApplication, RemoteDaemonService>? extraRouteMapper = null)
    {
        RemoteDaemonStore.ValidateConfig(cfg, requireActiveChecks: true);
        if (!RemoteDaemonPolicy.TryParseHostPort(cfg.ListenAddress, allowWildcard: true, out var listenHost, out var listenPort))
            throw new HostError("BAD_INPUT", 400, "Invalid listenAddress.");

        var listenIp = ParseListenIp(listenHost);
        if (cfg.BehindTlsProxy && !IPAddress.IsLoopback(listenIp))
            throw new HostError("REMOTE_PROXY_NON_LOOPBACK", 400, "Behind-TLS-proxy mode requires loopback bind.");

        X509Certificate2? cert = null;
        string? certSpkiHex = null;
        var isPublicCert = false;

        if (!cfg.BehindTlsProxy)
        {
            if (cfg.TlsCertPath is not null && cfg.TlsKeyPath is not null)
            {
                isPublicCert = true;
                cert = LoadExternalPemCertificate(cfg.TlsCertPath, cfg.TlsKeyPath);
            }
            else
            {
                var sanHosts = new List<string>();
                if (!string.IsNullOrWhiteSpace(cfg.AdvertiseAddress) &&
                    RemoteDaemonPolicy.TryParseHostPort(cfg.AdvertiseAddress, allowWildcard: false, out var ah, out _))
                    sanHosts.Add(ah);
                if (!IPAddress.Any.Equals(listenIp) && !IPAddress.IPv6Any.Equals(listenIp))
                    sanHosts.Add(listenIp.ToString());
                cert = service.Identity.CreateSelfSignedCertificate(sanHosts);
            }
            certSpkiHex = RemoteDaemonPolicy.Sha256Hex(cert.PublicKey.ExportSubjectPublicKeyInfo());
        }

        try
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = [],
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = "RemoteDaemon"
            });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();

            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
                options.Listen(listenIp, listenPort, listen =>
                {
                    if (!cfg.BehindTlsProxy && cert is not null)
                    {
                        listen.UseHttps(https =>
                        {
                            https.ServerCertificate = cert;
                            // Spec 2.2: minimum TLS 1.2; allow 1.3 where platform supports it; never force 1.3 on macOS.
                            https.SslProtocols = OperatingSystem.IsMacOS()
                                ? SslProtocols.Tls12
                                : SslProtocols.Tls12 | SslProtocols.Tls13;

                            // Restrict to ECDHE + AEAD suites on Linux where CipherSuitesPolicy is supported.
                            if (OperatingSystem.IsLinux())
                            {
                                https.OnAuthenticate = (_, sslOpts) =>
                                {
                                    if (!OperatingSystem.IsLinux()) return;
                                    sslOpts.CipherSuitesPolicy = new CipherSuitesPolicy(
                                    [
                                        TlsCipherSuite.TLS_AES_256_GCM_SHA384,
                                        TlsCipherSuite.TLS_AES_128_GCM_SHA256,
                                        TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256,
                                        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
                                        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
                                        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256,
                                        TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
                                        TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
                                        TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256
                                    ]);
                                };
                            }
                        });
                    }
                });
            });

            builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
            builder.Services.ConfigureHttpJsonOptions(options =>
            {
                options.SerializerOptions.PropertyNameCaseInsensitive = false;
                options.SerializerOptions.RespectRequiredConstructorParameters = true;
                options.SerializerOptions.AllowDuplicateProperties = false;
                options.SerializerOptions.NumberHandling = DevelopmentProfile.Json.NumberHandling;
                options.SerializerOptions.UnmappedMemberHandling = DevelopmentProfile.Json.UnmappedMemberHandling;
                options.SerializerOptions.TypeInfoResolverChain.Insert(0, HostJsonContext.Strict);
            });

            var app = builder.Build();
            app.UseWebSockets();

            app.Use(async (context, next) =>
            {
                var request = context.Request;
                var response = context.Response;

                // Zero Set-Cookie, zero HSTS in untrusted/pinned mode (Spec 2.2 & 3.4).
                response.Headers.CacheControl = "no-store";
                response.Headers["Referrer-Policy"] = "no-referrer";
                response.Headers["X-Content-Type-Options"] = "nosniff";
                response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
                response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
                response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
                response.Headers["X-Frame-Options"] = "DENY";
                var hostHeader = request.Host.Value ?? "";
                var safeWssHost = hostHeader.Length > 0 && hostHeader.Length <= 260 &&
                    hostHeader.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']')
                    ? " wss://" + hostHeader
                    : "";
                response.Headers["Content-Security-Policy"] =
                    "default-src 'none'; style-src 'self'; script-src 'self'; img-src 'self' data:; " +
                    "connect-src 'self'" + safeWssHost + "; frame-src 'none'; worker-src 'none'; " +
                    "frame-ancestors 'none'; object-src 'none'; form-action 'none'; base-uri 'none'";
                if (isPublicCert && !cfg.BrowserUntrustedEnabled)
                    response.Headers["Strict-Transport-Security"] = "max-age=31536000";

                // R-106: Any URL Query carrying pair= is immediately rejected with 400 PAIR_QUERY_FORBIDDEN.
                if (request.Query.Keys.Any(k => string.Equals(k, "pair", StringComparison.OrdinalIgnoreCase)))
                {
                    await LocalServer.Error("PAIR_QUERY_FORBIDDEN", 400).ExecuteAsync(context);
                    return;
                }

                try
                {
                    await next(context);
                }
                catch (HostError failure) when (!response.HasStarted)
                {
                    await LocalServer.Error(failure.Code, failure.HttpStatus, failure.Detail).ExecuteAsync(context);
                }
                catch (Longe.Agent.DeskError failure) when (!response.HasStarted)
                {
                    var status = failure.Code switch
                    {
                        "DENIED" or "READ_ONLY" => 403,
                        "NOT_FOUND" => 404,
                        "BAD_INPUT" => 400,
                        _ => 409
                    };
                    await LocalServer.Error(failure.Code, status, failure.Detail).ExecuteAsync(context);
                }
                catch (Exception ex) when (!response.HasStarted &&
                    ex is BadHttpRequestException or JsonException)
                {
                    await LocalServer.Error("BAD_INPUT", 400).ExecuteAsync(context);
                }
            });

            // M18 (#429, D-141): Minimal zero-install browser workbench shell for Path B (Public HTTPS) & Path C (Untrusted Self-Signed).
            // Strictly closed 4-file static allowlist; zero inline scripts/styles, zero Set-Cookie, zero /api/* exposure.
            var webRoot = Path.Combine(AppContext.BaseDirectory, "web");
            foreach (var (route, file, mime) in new[]
            {
                ("/", "remote-workbench.html", "text/html; charset=utf-8"),
                ("/remote-workbench.css", "remote-workbench.css", "text/css; charset=utf-8"),
                ("/remote-client.js", "remote-client.js", "text/javascript; charset=utf-8"),
                ("/mark.svg", "mark.svg", "image/svg+xml")
            })
            {
                var fullPath = Path.Combine(webRoot, file);
                if (File.Exists(fullPath))
                    app.MapGet(route, () => Results.File(fullPath, mime));
            }

            // Closed /remote/v1/* contract for PR 03 (#425).
            app.MapGet("/remote/v1/ping", (HttpContext ctx) =>
                Results.Json(service.Ping(ctx.Connection.RemoteIpAddress), HostJsonContext.Strict.RemotePingPayload));

            app.MapPost("/remote/v1/pair/hello", (RemotePairHelloInput input, HttpRequest req) =>
                Results.Json(service.PairHello(input, req), HostJsonContext.Strict.RemotePairHelloResponse));

            app.MapPost("/remote/v1/pair/finish", (RemotePairFinishInput input, HttpRequest req) =>
                Results.Json(service.PairFinish(input, req), HostJsonContext.Strict.RemotePairFinishResponse));

            app.MapPost("/remote/v1/auth/challenge", (RemoteAuthChallengeInput input, HttpRequest req) =>
                Results.Json(service.AuthChallenge(input, req), HostJsonContext.Strict.RemoteAuthChallengeResponse));

            app.MapPost("/remote/v1/auth/verify", (RemoteAuthVerifyInput input, HttpRequest req) =>
                Results.Json(service.AuthVerify(input, req), HostJsonContext.Strict.RemoteAuthVerifyResponse));

            app.MapPost("/remote/v1/auth/logout", (HttpRequest req) =>
            {
                service.Logout(req);
                return Results.Json(new OkPayload(true), HostJsonContext.Strict.OkPayload);
            });

            app.MapGet("/remote/v1/host", (HttpRequest req) =>
            {
                var session = service.AuthenticateRequest(req, RemoteDaemonCapability.ReadHost);
                return Results.Json(service.GetHostView(session), HostJsonContext.Strict.RemoteHostView);
            });

            // M18 (#426): Transport-independent remote workbench & three-cursor streaming endpoints.
            if (service.WorkbenchDispatcher is { } dispatcher && service.StreamHub is { } streamHub)
            {
                app.MapGet("/remote/v1/projects", (HttpRequest req) =>
                {
                    var session = service.AuthenticateRequest(req, RemoteDaemonCapability.ReadProjects);
                    return Results.Json(
                        new RemoteProjectsReply(dispatcher.ListProjects(session)),
                        HostJsonContext.Strict.RemoteProjectsReply);
                });

                app.MapPost("/remote/v1/workbench/query", (RemoteWorkbenchRequest input, HttpRequest req) =>
                {
                    var session = service.AuthenticateRequest(req, RemoteDaemonCapability.ReadWorkbench);
                    return Results.Json(dispatcher.Query(session, input), HostJsonContext.Strict.JsonElement);
                });

                app.MapPost("/remote/v1/workbench/command", (RemoteWorkbenchRequest input, HttpRequest req) =>
                {
                    var session = service.AuthenticateRequest(req, RemoteDaemonCapability.MutateSession);
                    return Results.Json(dispatcher.Command(session, input), HostJsonContext.Strict.JsonElement);
                });

                // M18 (#427): Dedicated remote pending inspection & atomic approval endpoints.
                app.MapGet("/remote/v1/workbench/pending", (string sessionId, HttpRequest req) =>
                {
                    var session = service.AuthenticateRequest(req, RemoteDaemonCapability.ReadWorkbench);
                    return Results.Json(dispatcher.GetPendingApproval(session, sessionId), HostJsonContext.Strict.RemotePendingReply);
                });

                app.MapPost("/remote/v1/workbench/approve", (Longe.Agent.RemoteApproveInput input, HttpRequest req) =>
                {
                    var cap = input.Approve ? RemoteDaemonCapability.ApproveDecision : RemoteDaemonCapability.RejectDecision;
                    var session = service.AuthenticateRequest(req, cap);
                    return Results.Json(dispatcher.Approve(session, input), HostJsonContext.Strict.RemoteApproveResultView);
                });

                // Support both HTTP/1.1 WebSocket upgrade (GET) and HTTP/2 RFC 8441 Extended CONNECT (CONNECT).
                app.MapMethods("/remote/v1/stream", ["GET", "CONNECT"], (HttpContext ctx) => streamHub.HandleWebSocketAsync(ctx));

                app.MapPost("/remote/v1/events", (RemoteEventsRequest input, HttpContext ctx) =>
                    streamHub.HandleEventsAsync(ctx, input));
            }

            extraRouteMapper?.Invoke(app, service);

            return new RemoteDaemonServer(app, cert, certSpkiHex);
        }
        catch
        {
            cert?.Dispose();
            throw;
        }
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await app.StartAsync(ct);
        var bound = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        BoundPort = new Uri(bound).Port;
    }

    internal string[] GetMappedRoutes()
    {
        var sources = app.Services.GetServices<EndpointDataSource>();
        var routes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var src in sources)
        {
            foreach (var ep in src.Endpoints.OfType<RouteEndpoint>())
            {
                var methods = ep.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
                var pattern = "/" + (ep.RoutePattern.RawText ?? "").TrimStart('/');
                foreach (var m in methods)
                    routes.Add($"{m.ToUpperInvariant()} {pattern}");
            }
        }
        return [.. routes];
    }

    private static IPAddress ParseListenIp(string host)
    {
        var unbracketed = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        if (string.Equals(unbracketed, "localhost", StringComparison.OrdinalIgnoreCase))
            return IPAddress.Loopback;
        if (IPAddress.TryParse(unbracketed, out var ip))
            return ip;
        throw new HostError("BAD_INPUT", 400, "listenAddress 必须是 IP 地址或 localhost。");
    }

    private static X509Certificate2 LoadExternalPemCertificate(string certPath, string keyPath)
    {
        if (!File.Exists(certPath) || !File.Exists(keyPath))
            throw new HostError("BAD_INPUT", 400, "外部 TLS 证书或私钥文件不存在。");
        using var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        var pfx = pem.Export(X509ContentType.Pfx);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pfx);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await app.StopAsync(); } catch { }
        try { await app.DisposeAsync(); } catch { }
        ownedCert?.Dispose();
    }
}
