using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core.Team;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Longe.Host.Team;

// M13 Team R-1, R-3, R-4, R-5, R-7, R-8, R-11, R-12.
// Dedicated one-way team host listener (zero reverse-RPC, zero callback ports, zero draft intake).
// Designed to run standalone on 127.0.0.1:<port> for zero-container two-instance verification
// and LAN/SSH/#244 relay fronting.

internal sealed class TeamHostServer : IAsyncDisposable
{
    private static readonly HashSet<string> ForbiddenBodyFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "callbackUrl", "reversePort", "memberEndpoint", "reverseRpc",
        "draft", "privateChat", "memberThreads", "pinnedMemory", "personalMemory",
        "authorMemberId", "submittedAtUtc", "recordedAtUtc", "hostVerified"
    };

    private static IResult Reply<T>(T value, int? statusCode = null) =>
        Results.Json(value, TeamJsonContext.Contract<T>(), statusCode: statusCode);

    private readonly WebApplication app;
    private readonly TeamHostStore store;

    internal TeamHostStore Store => store;
    internal Uri BaseUri { get; private set; } = new("http://127.0.0.1:0");

    internal TeamHostServer(TeamHostStore store, int port = 0, ITeamUriScanner? uriScanner = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = "TeamHost"
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 512 * 1024;
            options.Listen(IPAddress.Loopback, port);
        });
        app = builder.Build();

        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Longe-Protocol-Direction"] = "member_to_host_only";
            context.Response.Headers["X-Longe-Reverse-Rpc"] = "disabled";

            // R-5. Reject any reverse-RPC or member-thread probe routes immediately.
            var path = context.Request.Path.Value ?? "";
            if (IsReverseProbePath(path))
            {
                await WriteError(context, new TeamProtocolException("REVERSE_CALL_FORBIDDEN", 403, "团队主机严禁任何反向 RPC 或读取成员本机线程。"));
                return;
            }

            try
            {
                if (context.Request.Headers["X-Longe-Actor"] is { Count: > 1 } ||
                    context.Request.Headers["X-Longe-Actor"].ToString().Contains(','))
                    throw new TeamProtocolException("BAD_INPUT", 400, "团队角色声明重复。");
                await next(context);
            }
            catch (TeamProtocolException ex) when (!context.Response.HasStarted)
            {
                await WriteError(context, ex);
            }
            catch (JsonException) when (!context.Response.HasStarted)
            {
                await WriteError(context, new TeamProtocolException("BAD_INPUT", 400, "请求 JSON 格式非法或包含禁止字段。"));
            }
        });

        app.MapGet("/team/health", () => Reply(new TeamHostHealth(true, store.TeamHostId, store.TeamName,
            "member_to_host_only", false, TeamHostPolicy.CapabilityBoundaryNotice, false)));

        // R-7. Invite redemption (unauthenticated, rate-limited, lockout-protected, atomic single-use).
        app.MapPost("/team/api/invites/redeem", async (HttpContext ctx) =>
        {
            using var doc = await ReadStrictJsonAsync(ctx.Request);
            RejectForbiddenKeys(doc.RootElement);
            var req = doc.RootElement.Deserialize(TeamJsonContext.Wire.TeamInviteRedeemRequest)
                ?? throw new TeamProtocolException("BAD_INPUT", 400, "缺少兑换请求体。");
            var clientKey = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var resp = store.RedeemInvite(clientKey, req);
            return Reply(resp);
        });

        app.MapGet("/team/api/feed", (HttpRequest req) =>
        {
            var reader=store.Authenticate(ExtractBearer(req), TeamHostOp.ReadFeed, req.Headers["X-Longe-Actor"]);
            return Reply(store.GetFeed(reader));
        });

        app.MapGet("/team/api/objects/{kind}/{id}", (string kind, string id, HttpRequest req) =>
        {
            var reader=store.Authenticate(ExtractBearer(req), TeamHostOp.ReadObject, req.Headers["X-Longe-Actor"]);
            return Reply(store.GetHostObject(reader,kind,id));
        });

        // R-1, R-3, R-4, R-8. Explicit human-confirmed submission only.
        app.MapPost("/team/api/submissions", async (HttpContext ctx) =>
        {
            using var doc = await ReadStrictJsonAsync(ctx.Request);
            RejectForbiddenKeys(doc.RootElement);
            var root = doc.RootElement;
            var actorClaim = ActorClaim(ctx.Request, root);
            OnlyFields(root,"body","snippets","humanConfirmed","isPublicMention","actorKind");
            var member = store.Authenticate(ExtractBearer(ctx.Request), TeamHostOp.SubmitMessage, actorClaim);
            var body = ReadOptionalString(root, "body") ?? "";
            var humanConfirmed = ReadOptionalBool(root, "humanConfirmed");
            var isPublicMention = ReadOptionalBool(root, "isPublicMention");
            var rawSnippets = ReadRawArray(root, "snippets");
            var slot = store.Submit(member, body, rawSnippets, humanConfirmed, isPublicMention, uriScanner);
            return Reply(slot, statusCode: StatusCodes.Status201Created);
        });

        // R-11. Optimistic-concurrency revision requiring exact expectedSlotVersion.
        app.MapPost("/team/api/submissions/{slotId}/revise", async (string slotId, HttpContext ctx) =>
        {
            using var doc = await ReadStrictJsonAsync(ctx.Request);
            RejectForbiddenKeys(doc.RootElement);
            var root = doc.RootElement;
            var actorClaim = ActorClaim(ctx.Request, root);
            OnlyFields(root,"body","snippets","humanConfirmed","expectedSlotVersion","actorKind");
            var member = store.Authenticate(ExtractBearer(ctx.Request), TeamHostOp.ReviseSlot, actorClaim);
            if (!root.TryGetProperty("expectedSlotVersion", out var verEl) || verEl.ValueKind != JsonValueKind.Number ||
                !verEl.TryGetInt64(out var expectedVersion) || expectedVersion < 1)
                throw new TeamProtocolException("BAD_INPUT", 400, "修订请求必须携带 expectedSlotVersion。");
            var body = ReadOptionalString(root, "body") ?? "";
            var humanConfirmed = ReadOptionalBool(root, "humanConfirmed");
            var rawSnippets = ReadRawArray(root, "snippets");
            var slot = store.ReviseSlot(member, slotId, expectedVersion, body, rawSnippets, humanConfirmed, uriScanner);
            return Reply(slot);
        });

        app.MapGet("/team/api/policy", (HttpRequest req) =>
        {
            var reader=store.Authenticate(ExtractBearer(req), TeamHostOp.ReadFeed, req.Headers["X-Longe-Actor"]);
            return Reply(store.GetPolicy(reader));
        });

        // R-12. Organizer-only participation policy update.
        app.MapPost("/team/api/policy", async (HttpContext ctx) =>
        {
            using var doc = await ReadStrictJsonAsync(ctx.Request);
            RejectForbiddenKeys(doc.RootElement);
            var root = doc.RootElement;
            var actorClaim = ActorClaim(ctx.Request, root);
            var member = store.Authenticate(ExtractBearer(ctx.Request), TeamHostOp.ManagePolicy, actorClaim);
            var req = root.Deserialize(TeamJsonContext.Wire.TeamPolicyUpdateRequest)
                ?? throw new TeamProtocolException("BAD_INPUT", 400, "缺少策略请求体。");
            return Reply(store.UpdatePolicy(member, req));
        });

        app.MapGet("/team/api/members", (HttpRequest req) =>
        {
            var reader=store.Authenticate(ExtractBearer(req), TeamHostOp.ReadFeed, req.Headers["X-Longe-Actor"]);
            return Reply(store.ListMembers(reader));
        });

        app.MapPost("/team/api/members/invites", async (HttpContext ctx) =>
        {
            var member = store.Authenticate(ExtractBearer(ctx.Request), TeamHostOp.IssueInvite, ctx.Request.Headers["X-Longe-Actor"]);
            using var doc = await ReadStrictJsonAsync(ctx.Request);
            RejectForbiddenKeys(doc.RootElement);
            var req = doc.RootElement.Deserialize(TeamJsonContext.Wire.TeamInviteIssueRequest)
                ?? new TeamInviteIssueRequest();
            return Reply(store.IssueInvite(member, req), statusCode: StatusCodes.Status201Created);
        });

        app.MapPost("/team/api/members/{memberId}/revoke", (string memberId, HttpRequest req) =>
        {
            var member = store.Authenticate(ExtractBearer(req), TeamHostOp.RevokeMember, req.Headers["X-Longe-Actor"]);
            return Reply(store.RevokeMember(member, memberId));
        });

        app.MapGet("/team/api/capabilities", (HttpRequest req) =>
        {
            var member = store.Authenticate(ExtractBearer(req), TeamHostOp.ReadFeed, req.Headers["X-Longe-Actor"]);
            return Reply(store.GetCapabilities(member));
        });

        app.MapGet("/team/api/agent-prompt-preview", (HttpRequest req) =>
        {
            var reader=store.Authenticate(ExtractBearer(req), TeamHostOp.ReadFeed, req.Headers["X-Longe-Actor"]);
            return Reply(store.GetAgentPromptPreview(reader));
        });
    }

    internal async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        var addr = addresses?.FirstOrDefault() ?? throw new InvalidOperationException("Team host failed to bind loopback port.");
        BaseUri = new Uri(addr);
    }

    private static bool IsReverseProbePath(string path) =>
        path.StartsWith("/team/api/reverse", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/team/api/callback", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/team/api/member-threads", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/team/api/drafts", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractBearer(HttpRequest request)
    {
        var auth = request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return auth["Bearer ".Length..].Trim();
        return null;
    }

    private static async Task<JsonDocument> ReadStrictJsonAsync(HttpRequest request)
    {
        if (!request.HasJsonContentType())
            throw new TeamProtocolException("BAD_INPUT", 400, "请求 Content-Type 必须为 application/json。");
        var doc = await JsonDocument.ParseAsync(request.Body, new JsonDocumentOptions { AllowTrailingCommas = false, AllowDuplicateProperties = false, MaxDepth = 12 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            throw new TeamProtocolException("BAD_INPUT", 400, "请求体必须是 JSON 对象。");
        }
        return doc;
    }

    private static void OnlyFields(JsonElement root,params string[] fields)
    {
        foreach (var field in root.EnumerateObject())
            if (!fields.Contains(field.Name,StringComparer.Ordinal))
                throw new TeamProtocolException("FORBIDDEN_FIELD",400,"团队主机拒收未声明的字段。");
    }

    private static void RejectForbiddenKeys(JsonElement root)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (ForbiddenBodyFields.Contains(prop.Name))
                throw new TeamProtocolException("FORBIDDEN_FIELD", 400, "团队主机拒收禁止字段。");
        }
    }

    private static string? ActorClaim(HttpRequest request, JsonElement root)
    {
        var claim = ReadOptionalString(root, "actorKind");
        var header = request.Headers["X-Longe-Actor"].ToString();
        if (TeamPromptBuilder.ParseActorKind(header, TeamActorKind.Member) == TeamActorKind.TeamAgent)
            return "team_agent";
        return claim ?? header;
    }

    private static string? ReadOptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.String)
            throw new TeamProtocolException("BAD_INPUT", 400, $"{name} 必须是字符串。");
        return el.GetString();
    }

    private static bool ReadOptionalBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el)) return false;
        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new TeamProtocolException("BAD_INPUT", 400, $"{name} 必须是布尔值。");
        return el.GetBoolean();
    }

    private static IReadOnlyList<JsonElement>? ReadRawArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return null;
        if (el.ValueKind != JsonValueKind.Array)
            throw new TeamProtocolException("BAD_INPUT", 400, $"{name} 必须是 JSON 数组。");
        var list = new List<JsonElement>();
        foreach (var item in el.EnumerateArray())
            list.Add(item.Clone());
        return list;
    }

    private static Task WriteError(HttpContext context, TeamProtocolException ex)
    {
        var body = new TeamErrorBody(ex.Code, ex.Message, ex.CurrentSlot);
        return Reply(body, statusCode: ex.StatusCode).ExecuteAsync(context);
    }

    public async ValueTask DisposeAsync() => await app.DisposeAsync().ConfigureAwait(false);
}
