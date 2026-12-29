using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Team;

namespace Longe.Agent.Team;

// M13 Team R-1, R-3, R-5, R-8, R-9, R-11, R-12.
// Strictly outbound-only member client: member initiates HTTP calls to the team host,
// opens ZERO listening ports, registers ZERO callbacks, and stores member tokens exclusively
// in IDeviceSecret via TeamMemberCredentialStore.

public sealed record TeamConnectionMetadata(
    string TeamHostUrl,
    string TeamHostId,
    string TeamName,
    string MemberId,
    string DisplayName,
    string Role,
    long AuthGen);

public sealed class TeamMemberClient : IDisposable
{
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly TeamMemberCredentialStore credentials;
    private readonly Uri baseUri;
    private readonly Func<bool> canDraft;
    private string Origin=>baseUri.GetLeftPart(UriPartial.Authority);

    public TeamMemberClient(string origin, Func<bool> canDraft) :
        this(origin, new TeamMemberCredentialStore(), canDraft: canDraft) { }

    internal TeamMemberClient(
        string teamHostUrl,
        TeamMemberCredentialStore credentials,
        HttpClient? httpClient = null, Func<bool>? canDraft = null)
    {
        if (!Uri.TryCreate(teamHostUrl?.TrimEnd('/'), UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath!="/" || uri.Query!="" || uri.Fragment!="" ||
            (uri.Scheme != Uri.UriSchemeHttps && (uri.Scheme!=Uri.UriSchemeHttp ||
                !IPAddress.TryParse(uri.IdnHost,out var loopback) || !IPAddress.IsLoopback(loopback))))
        {
            throw new ArgumentException("Team host requires an HTTPS origin or an explicit loopback HTTP endpoint.", nameof(teamHostUrl));
        }
        baseUri = uri;
        this.canDraft=canDraft ?? (()=>false);
        this.credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        if (httpClient is not null)
        {
            http = httpClient;
            ownsHttp = false;
        }
        else
        {
            http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect=false, UseCookies=false, UseProxy=false })
            {
                Timeout = TimeSpan.FromSeconds(30),
                MaxResponseContentBufferSize=16*1024*1024
            };
            ownsHttp = true;
        }
    }

    public Uri BaseUri => baseUri;

    // R-8. Bootstrap is called only by the local listener owner. No token is returned to its page.
    public TeamConnectionMetadata RegisterOwner(string hostId, string teamName, TeamMemberView owner, string token)
    {
        if (!baseUri.IsLoopback || owner.Role != "organizer" || owner.Status != "active")
            throw new TeamProtocolException("FORBIDDEN", 403, "无权初始化团队主机。");
        credentials.SaveToken(Origin, hostId, owner.MemberId, token);
        return new(Origin, hostId, teamName, owner.MemberId, owner.DisplayName, owner.Role, owner.AuthGen);
    }

    public void Forget(TeamConnectionMetadata meta)
    {
        if (meta.TeamHostUrl != Origin) throw new TeamProtocolException("TEAM_CHANGED", 403, "团队连接已更换。");
        credentials.ClearToken(Origin, meta.TeamHostId, meta.MemberId);
    }

    /// <summary>R-7, R-8. Redeems a one-time invite code and persists the 32-byte member token
    /// strictly inside IDeviceSecret; the returned metadata NEVER exposes the raw token.</summary>
    public async Task<TeamConnectionMetadata> RedeemInviteAsync(
        string inviteCode,
        string displayName,
        CancellationToken cancellationToken = default)
    {
        CheckName(displayName);
        if (!credentials.Available(Origin, "availability", "probe"))
            throw new TeamProtocolException("SECRET_UNAVAILABLE", 503, "设备安全存储不可用。");
        if (inviteCode is not { Length: 35 } || !inviteCode.StartsWith("li_", StringComparison.Ordinal) || inviteCode.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new TeamProtocolException("BAD_INVITE", 400, "请输入完整的一次性邀请。");
        var req = new TeamInviteRedeemRequest(inviteCode, displayName);
        var resp = await SendAsync<TeamInviteRedeemResponse>(
            HttpMethod.Post, "/team/api/invites/redeem", body: req, token: null, cancellationToken);
        if (!ValidId(resp.TeamHostId) || !ValidId(resp.MemberId) || resp.AuthGen < 1 ||
            resp.Role is not ("organizer" or "member") || string.IsNullOrWhiteSpace(resp.TeamName) ||
            resp.TeamName.Length > 128 || resp.DisplayName != displayName.Trim())
            throw new TeamProtocolException("BAD_RESPONSE", 502, "团队身份无效。");
        credentials.SaveToken(Origin,resp.TeamHostId, resp.MemberId, resp.MemberToken);
        return new TeamConnectionMetadata(
            Origin,
            resp.TeamHostId,
            resp.TeamName,
            resp.MemberId,
            resp.DisplayName,
            resp.Role,
            resp.AuthGen);
    }

    public Task<TeamFeedResponse> GetFeedAsync(TeamConnectionMetadata meta, CancellationToken cancellationToken = default) =>
        SendAuthedAsync<TeamFeedResponse>(HttpMethod.Get, "/team/api/feed", meta, body: null, cancellationToken);

    public Task<TeamSharedObjectView> GetObjectAsync(
        TeamConnectionMetadata meta,
        string kind,
        string id,
        CancellationToken cancellationToken = default) =>
        SendAuthedAsync<TeamSharedObjectView>(
            HttpMethod.Get,
            TeamSnippetMaterializer.HostObjectKinds.Contains(kind) && ValidId(id) ? $"/team/api/objects/{kind}/{id}" :
                throw new TeamProtocolException("BAD_INPUT", 400, "对象编号无效。"),
            meta,
            body: null,
            cancellationToken);

    /// <summary>R-1, R-3. Materializes local snippets through the privacy allowlist and sends ONLY
    /// human-confirmed explicit submissions to the team host.</summary>
    public Task<TeamSlotView> SubmitAsync(
        TeamConnectionMetadata meta,
        string bodyText,
        IReadOnlyList<LocalSnippetSource>? localSnippets,
        bool humanConfirmed,
        bool isPublicMention = false,
        bool hasLocalModel = true,
        CancellationToken cancellationToken = default)
    {
        // The optional flag can narrow the trusted decision, never assert a model exists.
        hasLocalModel=hasLocalModel && canDraft();
        if (!hasLocalModel && (!isPublicMention || localSnippets is {Count:>0}) ||
            isPublicMention && !TeamHostPolicy.IsPublicQuestion(bodyText))
            throw new TeamProtocolException("PUBLIC_MENTION_REQUIRED",403,TeamHostPolicy.PrivateDisabledNotice);
        var action = isPublicMention ? TeamLocalAction.PublicMentionSubmit : TeamLocalAction.ExplicitSubmit;
        var decision = TeamHostPolicy.CheckAction(action, ParseRole(meta.Role), hasLocalModel, humanConfirmed);
        if (!TeamHostPolicy.WritesToHost(decision))
            throw new TeamProtocolException("CONFIRMATION_REQUIRED", 400, "未经人工确认的草稿不得提交至团队主机。");

        var materialized = localSnippets is { Count: > 0 }
            ? localSnippets.Select(s => TeamSnippetMaterializer.Materialize(s, meta.DisplayName).Snippet).ToArray()
            : [];

        ValidatePublic(bodyText,materialized);
        // R-9 & R-12 client-side defense-in-depth: block secret shapes or local memory blocks BEFORE any byte leaves.
        TeamOutboundGuard.EnsureSafeForTeam(bodyText, materialized);

        var req = new TeamSubmitRequest(
            bodyText,
            materialized,
            HumanConfirmed: true,
            IsPublicMention: isPublicMention);
        return SendAuthedAsync<TeamSlotView>(HttpMethod.Post, "/team/api/submissions", meta, req, cancellationToken);
    }

    /// <summary>R-11. Optimistic-concurrency revision carrying expectedSlotVersion.</summary>
    public Task<TeamSlotView> ReviseSlotAsync(
        TeamConnectionMetadata meta,
        string slotId,
        long expectedSlotVersion,
        string bodyText,
        IReadOnlyList<LocalSnippetSource>? localSnippets,
        bool humanConfirmed,
        CancellationToken cancellationToken = default)
    {
        if (!ValidId(slotId) || expectedSlotVersion < 1)
            throw new TeamProtocolException("BAD_INPUT", 400, "修订目标无效。");
        if (!humanConfirmed)
            throw new TeamProtocolException("CONFIRMATION_REQUIRED", 400, "未经人工确认的修订不得发送至团队主机。");
        if (!canDraft()) throw new TeamProtocolException("PUBLIC_MENTION_REQUIRED",403,TeamHostPolicy.PrivateDisabledNotice);

        var materialized = localSnippets is { Count: > 0 }
            ? localSnippets.Select(s => TeamSnippetMaterializer.Materialize(s, meta.DisplayName).Snippet).ToArray()
            : [];

        ValidatePublic(bodyText,materialized);
        // R-9 & R-12 client-side defense-in-depth: block secret shapes or local memory blocks BEFORE any byte leaves.
        TeamOutboundGuard.EnsureSafeForTeam(bodyText, materialized);

        var req = new TeamReviseRequest(expectedSlotVersion, bodyText,
            localSnippets is null ? null : materialized, HumanConfirmed: true);
        return SendAuthedAsync<TeamSlotView>(
            HttpMethod.Post,
            $"/team/api/submissions/{Uri.EscapeDataString(slotId)}/revise",
            meta,
            req,
            cancellationToken);
    }

    public Task<TeamParticipationPolicyDto> GetPolicyAsync(TeamConnectionMetadata meta, CancellationToken cancellationToken = default) =>
        SendAuthedAsync<TeamParticipationPolicyDto>(HttpMethod.Get, "/team/api/policy", meta, body: null, cancellationToken);

    public Task<TeamParticipationPolicyDto> UpdatePolicyAsync(
        TeamConnectionMetadata meta,
        TeamPolicyUpdateRequest patch,
        CancellationToken cancellationToken = default) =>
        SendAuthedAsync<TeamParticipationPolicyDto>(HttpMethod.Post, "/team/api/policy", meta, patch, cancellationToken);

    public Task<TeamMemberView[]> ListMembersAsync(TeamConnectionMetadata meta, CancellationToken cancellationToken = default) =>
        SendAuthedAsync<TeamMemberView[]>(HttpMethod.Get, "/team/api/members", meta, body: null, cancellationToken);

    public Task<TeamInviteIssueResponse> IssueInviteAsync(
        TeamConnectionMetadata meta,
        TeamInviteIssueRequest request,
        CancellationToken cancellationToken = default) =>
        SendAuthedAsync<TeamInviteIssueResponse>(HttpMethod.Post, "/team/api/members/invites", meta, request, cancellationToken);

    public Task<TeamMemberView> RevokeMemberAsync(
        TeamConnectionMetadata meta,
        string targetMemberId,
        CancellationToken cancellationToken = default) =>
        SendAuthedAsync<TeamMemberView>(
            HttpMethod.Post,
            ValidId(targetMemberId) ? $"/team/api/members/{targetMemberId}/revoke" :
                throw new TeamProtocolException("BAD_INPUT", 400, "成员编号无效。"),
            meta,
            body: new TeamRevokeBody(),
            cancellationToken);

    public Task<TeamCapabilitiesResponse> GetCapabilitiesAsync(TeamConnectionMetadata meta, CancellationToken cancellationToken = default) =>
        SendAuthedAsync<TeamCapabilitiesResponse>(HttpMethod.Get, "/team/api/capabilities", meta, body: null, cancellationToken);

    public Task<TeamAgentPromptContext> GetAgentPromptPreviewAsync(TeamConnectionMetadata meta, CancellationToken cancellationToken = default) =>
        SendAuthedAsync<TeamAgentPromptContext>(HttpMethod.Get, "/team/api/agent-prompt-preview", meta, body: null, cancellationToken);

    public static bool ValidId(string? id) => id is { Length: > 0 and <= 128 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static void CheckName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 48 ||
            name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ||
                c is '<' or '>' or '[' or ']' or '|') || TeamSnippetMaterializer.ContainsAbsoluteLocalPath(name) ||
            name.Contains("longe://", StringComparison.OrdinalIgnoreCase))
            throw new TeamProtocolException("BAD_INPUT", 400, "请使用单行名称，不要包含路径或引用。");
        TeamOutboundGuard.EnsureSafeForTeam(name, null);
    }

    private static void ValidatePublic(string text,IReadOnlyList<MaterializedSnippet> snippets)
    {
        var accepted=TeamSnippetMaterializer.ValidateSubmission(text,
            snippets.Select(s=>JsonSerializer.SerializeToElement(s,TeamJsonContext.Wire.MaterializedSnippet)).ToArray(),"");
        if (!accepted.Ok)
            throw new TeamProtocolException(accepted.ErrorCode ?? "INVALID_REFERENCE",400,"请先移除本机路径或改为摘录。");
    }

    private Task<T> SendAuthedAsync<T>(
        HttpMethod method,
        string path,
        TeamConnectionMetadata meta,
        object? body,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(Origin,meta.TeamHostUrl,StringComparison.Ordinal))
            throw new TeamProtocolException("TEAM_CHANGED",403,"团队连接已更换，请重新加入。");
        var token = credentials.ResolveToken(Origin,meta.TeamHostId, meta.MemberId);
        return SendAsync<T>(method, path, body, token, cancellationToken);
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        string? token,
        CancellationToken cancellationToken)
    {
        var uri = new Uri(baseUri, path);
        if (uri.GetLeftPart(UriPartial.Authority)!=Origin || !uri.AbsolutePath.StartsWith("/team/api/",StringComparison.Ordinal))
            throw new TeamProtocolException("BAD_INPUT",400,"团队请求地址无效。");
        using var request = new HttpRequestMessage(method, uri);
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, TeamJsonContext.Wire.GetTypeInfo(body.GetType())
                ?? throw new NotSupportedException("Unknown team request"));
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            TeamErrorBody? err = null;
            try
            {
                err = JsonSerializer.Deserialize(payload, TeamJsonContext.Wire.TeamErrorBody);
            }
            catch (JsonException)
            {
                // Ignore malformed error body and fall back to status code.
            }
            throw new TeamProtocolException(
                err?.Code ?? ((int)response.StatusCode).ToString(),
                (int)response.StatusCode,
                err?.Message ?? $"团队主机返回 {(int)response.StatusCode}",
                err?.CurrentSlot);
        }

        if (response.StatusCode == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(payload))
            throw new TeamProtocolException("EMPTY_RESPONSE", 502, "团队主机返回空响应。");

        return JsonSerializer.Deserialize(payload, TeamJsonContext.Contract<T>())
            ?? throw new TeamProtocolException("BAD_RESPONSE", 502, "团队主机响应解析失败。");
    }

    private static TeamActorKind ParseRole(string role) =>
        string.Equals(role, "organizer", StringComparison.OrdinalIgnoreCase)
            ? TeamActorKind.Organizer
            : TeamActorKind.Member;

    public void Dispose()
    {
        if (ownsHttp) http.Dispose();
    }
}
