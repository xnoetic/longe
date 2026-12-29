using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.Team;
using Longe.Agent.Team;

namespace Longe.Host.Team;

// R-1, R-8..12. These are local, UI-authenticated operations. There is no generic proxy,
// arbitrary URL after joining, token endpoint, provider selection by a team or event handler.
internal static class TeamRoutes
{
    internal sealed record Decision(string Id, bool Confirm);
    internal sealed record Target(string MemberId);
    internal sealed record Quote(string SlotId, long Version);
    internal sealed record ObjectKey(string Kind, string Id);
    internal sealed record Policy(string Mode, bool AllowOtherMemberRevision,
        int TopicRateLimitPerHour, string[] DesignatedMemberIds);
    internal sealed record Empty;

    private static string Context(HttpRequest request) => request.Headers["X-Longe-Team"].ToString();

    internal static void Map(WebApplication app, TeamWorkspace workspace)
    {
        var group = app.MapGroup("/api/team");
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var request = invocation.HttpContext.Request;
            if (request.Headers["X-Longe-Client"] != "ui") return LocalServer.Error("DENIED", 403);
            try { return await next(invocation); }
            catch (TeamProtocolException e)
            {
                // Never return a remote diagnostic, arbitrary status, header or server-provided HTML.
                var status = e.StatusCode is 400 or 401 or 403 or 404 or 409 or 429 or 503 ? e.StatusCode : 502;
                var code = e.Code is { Length: > 0 and < 64 } && e.Code.All(c => char.IsAsciiLetterUpper(c) || c == '_')
                    ? e.Code : "TEAM_UNAVAILABLE";
                return Results.Json(new TeamFailure(code, status == 409 && code == "SLOT_VERSION_CONFLICT"
                    ? e.CurrentSlot : null), HostJsonContext.Strict.TeamFailure, statusCode: status);
            }
            catch (DeskError) { return LocalServer.Error("SECRET_UNAVAILABLE", 503); }
            catch (ArgumentException) { return LocalServer.Error("BAD_INPUT", 400); }
            catch (Exception e) when (e is HttpRequestException or JsonException or OperationCanceledException)
            {
                return LocalServer.Error("TEAM_UNAVAILABLE", 502);
            }
        });

        Task<IResult> Do<T>(HttpRequest r, Func<Task<T>> op) =>
            workspace.Locked<IResult>(async () => LocalServer.JsonValue(await op()), r.HttpContext.RequestAborted);
        Task<IResult> WithTeam<T>(HttpRequest r,
            Func<TeamMemberClient, TeamConnectionMetadata, CancellationToken, Task<T>> perform) =>
            Do(r, () =>
            {
                var (link, member) = workspace.Bound(Context(r));
                return perform(link, member, r.HttpContext.RequestAborted);
            });

        group.MapGet("/status", (HttpRequest r) => Do(r, () => Task.FromResult(workspace.Status())));
        group.MapPost("/connect", (TeamConnect input, HttpRequest r, CancellationToken ct) =>
            Do(r, () => workspace.OpenAsync(Context(r), input, ct)));
        group.MapPost("/disconnect", (Empty _, HttpRequest r) =>
            Do(r, () => workspace.DisconnectAsync(Context(r))));
        group.MapPost("/forget", (Empty _, HttpRequest r) =>
            Do(r, () => Task.FromResult(workspace.ForgetMember(Context(r)))));
        group.MapGet("/snapshot", (HttpRequest r, CancellationToken ct) =>
            Do(r, () => workspace.SnapshotAsync(Context(r), ct)));
        group.MapPost("/object", (ObjectKey input, HttpRequest r) =>
            WithTeam(r, (c, m, ct) => c.GetObjectAsync(m, input.Kind, input.Id, ct)));
        group.MapPost("/preview", (TeamPreview input, HttpRequest r) =>
            Do(r, () => Task.FromResult(workspace.Prepare(Context(r), TeamWorkspace.Page(r), input))));
        group.MapPost("/decision", (Decision input, HttpRequest r, CancellationToken ct) =>
            Do(r, () => workspace.DecideAsync(Context(r), TeamWorkspace.Page(r), input.Id, input.Confirm, ct)));
        group.MapPost("/quote", (Quote input, HttpRequest r) =>
            Do(r, () => Task.FromResult(new TeamLocalText(workspace.Wrap(Context(r), input.SlotId, input.Version)))));
        group.MapPost("/private", async (TeamPrivateTurn input, HttpRequest r, CancellationToken ct) =>
            LocalServer.JsonValue(await workspace.RunAsync(Context(r), input, ct)));
        group.MapPost("/invite", (Empty _, HttpRequest r) =>
            WithTeam(r, (c, m, ct) => c.IssueInviteAsync(m, new TeamInviteIssueRequest(), ct)));
        group.MapPost("/revoke", (Target input, HttpRequest r) =>
            WithTeam(r, (c, m, ct) => c.RevokeMemberAsync(m, input.MemberId, ct)));
        group.MapPost("/policy", (Policy input, HttpRequest r) =>
            WithTeam(r, (c, m, ct) =>
            {
                if (!TeamPromptBuilder.TryParseParticipationMode(input.Mode, out _) ||
                    input.DesignatedMemberIds is not { Length: <= 512 } ||
                    !input.DesignatedMemberIds.All(TeamMemberClient.ValidId))
                    throw new TeamProtocolException("BAD_INPUT", 400, "参与策略无效。");
                return c.UpdatePolicyAsync(m, new(input.Mode, input.AllowOtherMemberRevision,
                    input.TopicRateLimitPerHour, input.DesignatedMemberIds), ct);
            }));
    }
}
