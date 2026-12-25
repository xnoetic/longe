using System.Text.Json;
using Longe.Agent.Core.Team;
using Microsoft.AspNetCore.Http;

namespace Longe.Host.Team;

// M13 Team #243, R-9..R-12.
// Local UI bridge routes (/api/team/*) hosted behind LocalServer's existing loopback/Origin/UI-client guard.
// Keeps team and local state strictly separated and runs outbound screening before forwarding.
internal static class TeamRoutes
{
    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false
    };

    internal sealed record ScreenRequest(string? Body, IReadOnlyList<MaterializedSnippet>? Snippets = null);
    internal sealed record WrapExcerptRequest(string? SlotId, string? AuthorDisplayName, string? Content);
    internal sealed record MaterializePreviewRequest(string? DisplayTitle, string? ExcerptText, string? RawUri = null, string? AbsolutePath = null, string? SessionId = null, string? MemoryId = null, string? SensitivityTag = null, IReadOnlyList<string>? LocalTags = null, string? MemberDisplayName = null);
    internal sealed record MemoryIngestCheckRequest(string? SourceBaseScope, string? Content);

    internal static void Map(WebApplication app)
    {
        app.MapPost("/api/team/screen-outbound", (ScreenRequest req, HttpRequest http) =>
        {
            if (http.Headers["X-Longe-Client"] != "ui")
                return LocalServer.Error("DENIED", 403);
            var mem = TeamMemoryIsolationGuard.ValidateNoLocalMemoryForTeam(req.Body, req.Snippets);
            if (!mem.Allowed)
            {
                return Results.Json(new
                {
                    blocked = true,
                    code = mem.ErrorCode,
                    summary = mem.Message,
                    ruleIds = new[] { "memory.local_fence_blocked" }
                }, StrictJson);
            }
            var result = TeamOutboundGuard.ScreenSubmission(req.Body, req.Snippets);
            return Results.Json(new
            {
                blocked = result.IsBlocked,
                code = result.IsBlocked ? TeamOutboundGuard.SecretBlockedCode : null,
                summary = result.IsBlocked ? string.Join("；", result.Matches.Select(m => m.Summary)) : null,
                ruleIds = result.RuleIds
            }, StrictJson);
        });

        app.MapPost("/api/team/materialize-preview", (MaterializePreviewRequest req, HttpRequest http) =>
        {
            if (http.Headers["X-Longe-Client"] != "ui")
                return LocalServer.Error("DENIED", 403);
            var source = new LocalSnippetSource(
                req.DisplayTitle, req.ExcerptText, req.RawUri, req.AbsolutePath,
                req.SessionId, req.MemoryId, req.SensitivityTag, req.LocalTags);
            var materialized = TeamSnippetMaterializer.Materialize(source, req.MemberDisplayName ?? "当前成员");
            return Results.Json(new
            {
                snippet = materialized.Snippet,
                strippedFields = materialized.StrippedFields
            }, StrictJson);
        });

        app.MapPost("/api/team/wrap-untrusted", (WrapExcerptRequest req, HttpRequest http) =>
        {
            if (http.Headers["X-Longe-Client"] != "ui")
                return LocalServer.Error("DENIED", 403);
            return Results.Json(new
            {
                wrapped = TeamHostPolicy.WrapUntrustedTeamExcerpt(req.SlotId ?? "", req.AuthorDisplayName ?? "", req.Content ?? ""),
                notice = TeamHostPolicy.UntrustedExcerptFenceNotice,
                triggersLocalTurn = false
            }, StrictJson);
        });

        app.MapPost("/api/team/memory-ingest-check", (MemoryIngestCheckRequest req, HttpRequest http) =>
        {
            if (http.Headers["X-Longe-Client"] != "ui")
                return LocalServer.Error("DENIED", 403);
            var allowed = TeamMemoryIsolationGuard.CanWriteToLocalMemory(req.SourceBaseScope);
            return Results.Json(new
            {
                allowed,
                reason = allowed ? "local_scope_ok" : "TEAM_SCOPE_BLOCKED_FROM_LOCAL_MEMORY"
            }, StrictJson);
        });

        app.MapGet("/api/team/meta", (HttpRequest http) =>
        {
            if (http.Headers["X-Longe-Client"] != "ui")
                return LocalServer.Error("DENIED", 403);
            return Results.Json(new
            {
                publicMentionDisclosure = TeamHostPolicy.PublicMentionDisclosure,
                privateDisabledNotice = TeamHostPolicy.PrivateDisabledNotice,
                capabilityBoundaryNotice = TeamHostPolicy.CapabilityBoundaryNotice,
                untrustedExcerptFenceNotice = TeamHostPolicy.UntrustedExcerptFenceNotice,
                isOsSandbox = false,
                teamHostExtensions = TeamReferenceAdapter.TeamHostExtensions
            }, StrictJson);
        });
    }
}
