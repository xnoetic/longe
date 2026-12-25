using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core.Team;

namespace Longe.Host.Team;

// M13 Team R-1, R-3, R-5, R-7, R-8, R-11, R-12.
// Persistent atomic JSON store for the team host.
// Persists ONLY SHA-256 hashes of invite codes and member tokens — ZERO plaintext secrets,
// ZERO member private drafts, ZERO member private chats.

internal sealed record TeamMemberRecord(
    string MemberId,
    string DisplayName,
    string Role,
    string Status,
    long AuthGen,
    string TokenSha256Hex,
    DateTimeOffset JoinedAtUtc,
    DateTimeOffset? RevokedAtUtc = null);

internal sealed record TeamInviteRecord(
    string InviteId,
    string CodeSha256Hex,
    string Role,
    string DisplayNameHint,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    bool Redeemed,
    string? RedeemedByMemberId = null);

internal sealed record TeamSlotRecord(
    string SlotId,
    string AuthorMemberId,
    string AuthorDisplayName,
    string LastEditorMemberId,
    string LastEditorDisplayName,
    long CurrentVersion,
    bool IsPublicMention,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    List<TeamSlotVersionView> Versions);

internal sealed record TeamSharedObjectRecord(
    string Kind,
    string Id,
    string Title,
    string Body,
    string AuthorMemberId,
    string AuthorDisplayName,
    DateTimeOffset CreatedAtUtc);

internal sealed record TeamStoredPolicy(
    string Mode,
    bool AllowOtherMemberRevision,
    int TopicRateLimitPerHour,
    List<string> DesignatedMemberIds,
    List<string> TeamCapabilityWhitelist);

internal sealed class TeamHostStateFile
{
    public string TeamHostId { get; set; } = "";
    public string TeamName { get; set; } = "Longe 团队空间";
    public DateTimeOffset CreatedAtUtc { get; set; }
    public TeamStoredPolicy Policy { get; set; } = new(
        "mention",
        AllowOtherMemberRevision: false,
        TopicRateLimitPerHour: 12,
        DesignatedMemberIds: [],
        TeamCapabilityWhitelist: ["team-feed:read", "team-feed:submit", "team-object:read", "team-slot:revise"]);
    public List<TeamMemberRecord> Members { get; set; } = [];
    public List<TeamInviteRecord> Invites { get; set; } = [];
    public List<TeamSlotRecord> Slots { get; set; } = [];
    public List<TeamSharedObjectRecord> Objects { get; set; } = [];
}

internal sealed record TeamAuthenticatedMember(
    string MemberId,
    string DisplayName,
    TeamActorKind Role,
    long AuthGen);

internal sealed class TeamHostStore
{
    internal const int DefaultInviteTtlSeconds = 300;
    internal const int MaxInviteTtlSeconds = 900;
    internal const int MinInviteEntropyBytes = 24; // 192 bits >= 128 bits
    internal const int MemberTokenBytes = 32;      // 256 bits
    internal const int RateLimitMaxAttempts = 10;
    internal static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);
    internal const int LockoutFailureThreshold = 5;
    internal static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions StoreJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static readonly string[] MemberRoleAllowedCapabilities =
        ["team-feed:read", "team-feed:submit", "team-object:read", "team-slot:revise"];

    private static readonly string[] OrganizerRoleAllowedCapabilities =
        ["team-feed:read", "team-feed:submit", "team-object:read", "team-slot:revise", "team-policy:manage", "team-members:manage"];

    private readonly object gate = new();
    private readonly string stateFilePath;
    private readonly TimeProvider clock;
    private readonly Dictionary<string, Queue<DateTimeOffset>> attemptHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Failures, DateTimeOffset? LockedUntilUtc)> failureState = new(StringComparer.Ordinal);
    private TeamHostStateFile state;

    internal TeamHostStore(string directory, string teamName = "Longe 团队空间", TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Team host storage directory is required.", nameof(directory));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch (IOException) { }
        }
        stateFilePath = Path.Combine(directory, "team-host-state.json");
        this.clock = clock ?? TimeProvider.System;
        state = LoadOrCreate(teamName);
    }

    internal string StateFilePath => stateFilePath;
    internal string TeamHostId { get { lock (gate) return state.TeamHostId; } }
    internal string TeamName { get { lock (gate) return state.TeamName; } }

    private TeamHostStateFile LoadOrCreate(string teamName)
    {
        if (File.Exists(stateFilePath))
        {
            var raw = File.ReadAllText(stateFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<TeamHostStateFile>(raw, StoreJsonOptions)
                ?? throw new InvalidOperationException("Corrupted team host state file.");
        }

        var fresh = new TeamHostStateFile
        {
            TeamHostId = "team-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
            TeamName = string.IsNullOrWhiteSpace(teamName) ? "Longe 团队空间" : teamName.Trim(),
            CreatedAtUtc = clock.GetUtcNow()
        };
        SaveLocked(fresh);
        return fresh;
    }

    private void SaveLocked(TeamHostStateFile target)
    {
        var tmp = stateFilePath + ".tmp." + Guid.NewGuid().ToString("N");
        var json = JsonSerializer.Serialize(target, StoreJsonOptions);
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (IOException) { }
        }
        File.Move(tmp, stateFilePath, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(stateFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (IOException) { }
        }
    }

    internal static string Sha256Hex(string raw) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    internal static bool ConstantTimeEqualsHex(string a, string b)
    {
        var ab = Encoding.ASCII.GetBytes(a);
        var bb = Encoding.ASCII.GetBytes(b);
        return ab.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ab, bb);
    }

    internal static string EncodeBase64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string MintMemberToken(out string sha256Hex)
    {
        var bytes = RandomNumberGenerator.GetBytes(MemberTokenBytes);
        try
        {
            var token = EncodeBase64Url(bytes);
            sha256Hex = Sha256Hex(token);
            return token;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Bootstraps the initial organizer member and returns the one-time token strictly to the host creator.</summary>
    internal (TeamMemberView Member, string Token) EnsureBootstrapOrganizer(string displayName)
    {
        lock (gate)
        {
            var existing = state.Members.FirstOrDefault(m => m.Role == "organizer" && m.Status == "active");
            if (existing is not null)
                throw new TeamProtocolException("ALREADY_INITIALIZED", 409, "团队主机已存在活跃组织者。");

            var now = clock.GetUtcNow();
            var token = MintMemberToken(out var hash);
            var member = new TeamMemberRecord(
                MemberId: "mem-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)),
                DisplayName: NormalizeName(displayName, "组织者"),
                Role: "organizer",
                Status: "active",
                AuthGen: 1,
                TokenSha256Hex: hash,
                JoinedAtUtc: now);
            state.Members.Add(member);
            SaveLocked(state);
            return (ToMemberView(member), token);
        }
    }

    /// <summary>R-7. Issues a high-entropy (&gt;= 192 bit), short-TTL one-time invite code; stores ONLY its SHA-256 hash.</summary>
    internal TeamInviteIssueResponse IssueInvite(TeamAuthenticatedMember actor, TeamInviteIssueRequest request)
    {
        EnsureAuthorized(actor, TeamHostOp.IssueInvite);
        var role = string.Equals(request.Role, "organizer", StringComparison.OrdinalIgnoreCase) ? "organizer" : "member";
        var ttlSeconds = request.TtlSeconds ?? DefaultInviteTtlSeconds;
        if (ttlSeconds < 30 || ttlSeconds > MaxInviteTtlSeconds)
            throw new TeamProtocolException("BAD_INPUT", 400, $"邀请码有效期须在 30 至 {MaxInviteTtlSeconds} 秒之间。");

        var rawBytes = RandomNumberGenerator.GetBytes(MinInviteEntropyBytes);
        string inviteCode;
        string codeHash;
        try
        {
            inviteCode = "li_" + EncodeBase64Url(rawBytes);
            codeHash = Sha256Hex(inviteCode);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawBytes);
        }

        lock (gate)
        {
            var now = clock.GetUtcNow();
            var expires = now.AddSeconds(ttlSeconds);
            var record = new TeamInviteRecord(
                InviteId: "inv-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)),
                CodeSha256Hex: codeHash,
                Role: role,
                DisplayNameHint: NormalizeName(request.DisplayNameHint, "成员"),
                CreatedAtUtc: now,
                ExpiresAtUtc: expires,
                Redeemed: false);
            state.Invites.Add(record);
            SaveLocked(state);
            return new TeamInviteIssueResponse(record.InviteId, inviteCode, record.Role, expires, state.TeamHostId, state.TeamName);
        }
    }

    /// <summary>R-7, R-8. Atomic single-use invite redemption with sliding-window rate limit and failure lockout.</summary>
    internal TeamInviteRedeemResponse RedeemInvite(string clientKey, TeamInviteRedeemRequest request)
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            var lockedOut = IsLockedOutLocked(clientKey, now);
            var rateLimited = !lockedOut && IsRateLimitedLocked(clientKey, now);
            RecordAttemptLocked(clientKey, now);

            if (lockedOut || rateLimited)
            {
                var (throttleDec, _) = TeamHostPolicy.CheckInviteRedeem(TeamInviteState.Unknown, rateLimited, lockedOut);
                throw throttleDec == TeamInviteDecision.RejectLockedOut
                    ? new TeamProtocolException("LOCKED_OUT", 429, "连续兑换失败次数过多，请稍后再试。")
                    : new TeamProtocolException("RATE_LIMITED", 429, "兑换请求过于频繁，请稍后再试。");
            }

            var code = request.InviteCode?.Trim() ?? "";
            TeamInviteRecord? match = null;
            var matchIndex = -1;
            if (code.Length > 0)
            {
                var candidateHash = Sha256Hex(code);
                for (var i = 0; i < state.Invites.Count; i++)
                {
                    if (ConstantTimeEqualsHex(state.Invites[i].CodeSha256Hex, candidateHash))
                    {
                        match = state.Invites[i];
                        matchIndex = i;
                        break;
                    }
                }
            }

            var invState = match is null
                ? TeamInviteState.Unknown
                : match.Redeemed
                    ? TeamInviteState.Redeemed
                    : now > match.ExpiresAtUtc
                        ? TeamInviteState.Expired
                        : TeamInviteState.Unused;

            var (decision, _) = TeamHostPolicy.CheckInviteRedeem(invState, rateLimited: false, lockedOut: false);
            if (decision != TeamInviteDecision.IssuedToken || match is null)
            {
                RecordFailureLocked(clientKey, now);
                throw decision switch
                {
                    TeamInviteDecision.RejectExpired => new TeamProtocolException("INVITE_EXPIRED", 400, "邀请码已过期。"),
                    TeamInviteDecision.RejectReused => new TeamProtocolException("INVITE_REUSED", 409, "邀请码已被兑换作废。"),
                    _ => new TeamProtocolException("INVITE_INVALID", 401, "邀请码无效。")
                };
            }

            // Reset failures on success and atomically mark invite redeemed before releasing lock.
            failureState.Remove(clientKey);
            var memberId = "mem-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
            var displayName = NormalizeName(request.DisplayName, match.DisplayNameHint);
            var token = MintMemberToken(out var tokenHash);
            var member = new TeamMemberRecord(
                MemberId: memberId,
                DisplayName: displayName,
                Role: match.Role,
                Status: "active",
                AuthGen: 1,
                TokenSha256Hex: tokenHash,
                JoinedAtUtc: now);

            state.Invites[matchIndex] = match with { Redeemed = true, RedeemedByMemberId = memberId };
            state.Members.Add(member);
            SaveLocked(state);

            return new TeamInviteRedeemResponse(
                state.TeamHostId,
                state.TeamName,
                member.MemberId,
                member.DisplayName,
                member.Role,
                member.AuthGen,
                token,
                TeamHostPolicy.CapabilityBoundaryNotice);
        }
    }

    /// <summary>R-8. Authenticates a Bearer token strictly via constant-time SHA-256 comparison.</summary>
    internal TeamAuthenticatedMember Authenticate(string? rawToken, TeamHostOp op, string? claimedActorKind = null)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            throw new TeamProtocolException("UNAUTHORIZED", 401, "缺少成员令牌。");

        var candidateHash = Sha256Hex(rawToken.Trim());
        lock (gate)
        {
            TeamMemberRecord? matched = null;
            foreach (var m in state.Members)
            {
                if (ConstantTimeEqualsHex(m.TokenSha256Hex, candidateHash))
                {
                    matched = m;
                    break;
                }
            }

            var status = matched is null
                ? TeamMemberStatus.Unknown
                : string.Equals(matched.Status, "active", StringComparison.Ordinal)
                    ? TeamMemberStatus.Active
                    : TeamMemberStatus.Revoked;

            var role = matched is not null && string.Equals(matched.Role, "organizer", StringComparison.Ordinal)
                ? TeamActorKind.Organizer
                : TeamActorKind.Member;
            var effectiveActor = TeamPromptBuilder.ParseActorKind(claimedActorKind, role);

            var auth = TeamHostPolicy.CheckMemberAccess(
                status,
                tokenHashMatches: matched is not null,
                tokenGen: matched?.AuthGen ?? 0,
                currentGen: matched?.AuthGen ?? 0,
                effectiveActor,
                op);

            if (auth == TeamAuthDecision.DenyUnauthorized || matched is null)
                throw new TeamProtocolException("UNAUTHORIZED", 401, "成员令牌无效或已撤销。");
            if (auth == TeamAuthDecision.DenyForbidden)
                throw new TeamProtocolException("FORBIDDEN", 403, "当前角色无权执行该操作。");

            return new TeamAuthenticatedMember(matched.MemberId, matched.DisplayName, effectiveActor, matched.AuthGen);
        }
    }

    private static void EnsureAuthorized(TeamAuthenticatedMember actor, TeamHostOp op)
    {
        var auth = TeamHostPolicy.CheckMemberAccess(
            TeamMemberStatus.Active, tokenHashMatches: true, actor.AuthGen, actor.AuthGen, actor.Role, op);
        if (auth != TeamAuthDecision.Allow)
            throw new TeamProtocolException("FORBIDDEN", 403, "当前角色无权执行该操作。");
    }

    /// <summary>R-8. Revokes a member immediately (zero future reads/writes) while preserving historical attribution.</summary>
    internal TeamMemberView RevokeMember(TeamAuthenticatedMember actor, string targetMemberId)
    {
        EnsureAuthorized(actor, TeamHostOp.RevokeMember);
        lock (gate)
        {
            var idx = state.Members.FindIndex(m => string.Equals(m.MemberId, targetMemberId, StringComparison.Ordinal));
            if (idx < 0)
                throw new TeamProtocolException("NOT_FOUND", 404, "未找到指定成员。");
            var existing = state.Members[idx];
            if (existing.Status == "revoked")
                return ToMemberView(existing);

            var updated = existing with
            {
                Status = "revoked",
                AuthGen = existing.AuthGen + 1,
                RevokedAtUtc = clock.GetUtcNow()
            };
            state.Members[idx] = updated;
            SaveLocked(state);
            return ToMemberView(updated);
        }
    }

    internal TeamMemberView[] ListMembers()
    {
        lock (gate)
            return state.Members.Select(ToMemberView).ToArray();
    }

    /// <summary>R-1, R-3, R-4, R-8. Explicit human-confirmed submission; ignores client-claimed authorId or clock.</summary>
    internal TeamSlotView Submit(
        TeamAuthenticatedMember actor,
        string bodyText,
        IReadOnlyList<JsonElement>? rawSnippets,
        bool humanConfirmed,
        bool isPublicMention,
        ITeamUriScanner? scanner = null)
    {
        var action = isPublicMention ? TeamLocalAction.PublicMentionSubmit : TeamLocalAction.ExplicitSubmit;
        var draftDec = TeamHostPolicy.CheckAction(action, actor.Role, hasLocalModel: true, humanConfirmed);
        if (draftDec == TeamDraftDecision.DenyAgentSubmit)
            throw new TeamProtocolException("FORBIDDEN", 403, "团队 Agent 不能代成员提交发言。");
        if (!TeamHostPolicy.WritesToHost(draftDec))
            throw new TeamProtocolException("CONFIRMATION_REQUIRED", 400, "团队主机唯一写入口是经人显式确认的提交。");

        var text = (bodyText ?? "").Trim();
        if (text.Length == 0 && (rawSnippets is null || rawSnippets.Count == 0))
            throw new TeamProtocolException("EMPTY_SUBMISSION", 400, "提交内容与摘录不能同时为空。");

        var validation = TeamSnippetMaterializer.ValidateSubmission(text, rawSnippets, actor.DisplayName, scanner);
        if (!validation.Ok)
            throw new TeamProtocolException(validation.ErrorCode ?? "INVALID_REFERENCE", 400, validation.Detail ?? "引用校验未通过。");

        // R-9 (M11 zero local memory leak) & R-12 (#237 outbound secret-shape screening).
        TeamOutboundGuard.EnsureSafeForTeam(text, validation.AcceptedSnippets);

        lock (gate)
        {
            var now = clock.GetUtcNow();
            var slotId = "slot-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            var version = new TeamSlotVersionView(
                Version: 1,
                Body: text,
                Snippets: validation.AcceptedSnippets,
                EditorMemberId: actor.MemberId,
                EditorDisplayName: actor.DisplayName,
                RecordedAtUtc: now,
                IsPublicMention: isPublicMention);
            var slot = new TeamSlotRecord(
                SlotId: slotId,
                AuthorMemberId: actor.MemberId,
                AuthorDisplayName: actor.DisplayName,
                LastEditorMemberId: actor.MemberId,
                LastEditorDisplayName: actor.DisplayName,
                CurrentVersion: 1,
                IsPublicMention: isPublicMention,
                CreatedAtUtc: now,
                UpdatedAtUtc: now,
                Versions: [version]);
            state.Slots.Add(slot);
            SaveLocked(state);
            return ToSlotView(slot);
        }
    }

    /// <summary>R-11. Optimistic-concurrency revision requiring exact expectedSlotVersion.</summary>
    internal TeamSlotView ReviseSlot(
        TeamAuthenticatedMember actor,
        string slotId,
        long expectedSlotVersion,
        string bodyText,
        IReadOnlyList<JsonElement>? rawSnippets,
        bool humanConfirmed,
        ITeamUriScanner? scanner = null)
    {
        if (actor.Role == TeamActorKind.TeamAgent)
            throw new TeamProtocolException("FORBIDDEN", 403, "团队 Agent 不能改写成员提交。");
        if (!humanConfirmed)
            throw new TeamProtocolException("CONFIRMATION_REQUIRED", 400, "未经人工确认的修订不得写入。");

        var text = (bodyText ?? "").Trim();
        if (text.Length == 0 && (rawSnippets is null || rawSnippets.Count == 0))
            throw new TeamProtocolException("EMPTY_SUBMISSION", 400, "修订内容与摘录不能同时为空。");

        var validation = TeamSnippetMaterializer.ValidateSubmission(text, rawSnippets, actor.DisplayName, scanner);
        if (!validation.Ok)
            throw new TeamProtocolException(validation.ErrorCode ?? "INVALID_REFERENCE", 400, validation.Detail ?? "引用校验未通过。");

        // R-9 (M11 zero local memory leak) & R-12 (#237 outbound secret-shape screening).
        TeamOutboundGuard.EnsureSafeForTeam(text, validation.AcceptedSnippets);

        lock (gate)
        {
            var idx = state.Slots.FindIndex(s => string.Equals(s.SlotId, slotId, StringComparison.Ordinal));
            if (idx < 0)
                throw new TeamProtocolException("NOT_FOUND", 404, "未找到指定槽位。");

            var slot = state.Slots[idx];
            var sameAuthor = string.Equals(slot.AuthorMemberId, actor.MemberId, StringComparison.Ordinal);
            var (casDec, nextVersion) = TeamHostPolicy.CheckSlotRevision(
                expectedSlotVersion,
                slot.CurrentVersion,
                sameAuthor,
                state.Policy.AllowOtherMemberRevision);

            if (casDec == TeamCasDecision.ForbiddenOtherAuthor)
                throw new TeamProtocolException("FORBIDDEN", 403, "当前团队策略不允许修订他人提交。");
            if (casDec == TeamCasDecision.Conflict)
                throw new TeamProtocolException("SLOT_VERSION_CONFLICT", 409,
                    $"版本冲突：当前槽位已更新至 v{slot.CurrentVersion}，请比对合并后再提交。",
                    currentSlot: ToSlotView(slot));

            var now = clock.GetUtcNow();
            var nextEntry = new TeamSlotVersionView(
                Version: nextVersion,
                Body: text,
                Snippets: validation.AcceptedSnippets,
                EditorMemberId: actor.MemberId,
                EditorDisplayName: actor.DisplayName,
                RecordedAtUtc: now,
                IsPublicMention: slot.IsPublicMention);
            var versions = new List<TeamSlotVersionView>(slot.Versions) { nextEntry };
            var updated = slot with
            {
                LastEditorMemberId = actor.MemberId,
                LastEditorDisplayName = actor.DisplayName,
                CurrentVersion = nextVersion,
                UpdatedAtUtc = now,
                Versions = versions
            };
            state.Slots[idx] = updated;
            SaveLocked(state);
            return ToSlotView(updated);
        }
    }

    internal TeamFeedResponse GetFeed()
    {
        lock (gate)
        {
            return new TeamFeedResponse(
                state.TeamHostId,
                state.TeamName,
                BaseScope: "team",
                DomainLabel: "团队公域（已提交）",
                ProtocolDirection: "member_to_host_only",
                ReverseRpcSupported: false,
                CapabilityBoundaryNotice: TeamHostPolicy.CapabilityBoundaryNotice,
                Slots: state.Slots.Select(ToSlotView).ToArray());
        }
    }

    internal TeamSharedObjectView PutHostObject(TeamAuthenticatedMember actor, string kind, string id, string title, string body)
    {
        EnsureAuthorized(actor, TeamHostOp.SubmitMessage);
        if (!TeamSnippetMaterializer.HostObjectKinds.Contains(kind))
            throw new TeamProtocolException("BAD_INPUT", 400, "只能创建主机共享对象类型。");
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var record = new TeamSharedObjectRecord(kind, id, title, body, actor.MemberId, actor.DisplayName, now);
            state.Objects.RemoveAll(o => o.Kind == kind && o.Id == id);
            state.Objects.Add(record);
            SaveLocked(state);
            return ToObjectView(record);
        }
    }

    internal TeamSharedObjectView GetHostObject(string kind, string id)
    {
        lock (gate)
        {
            var obj = state.Objects.FirstOrDefault(o =>
                string.Equals(o.Kind, kind, StringComparison.Ordinal) &&
                string.Equals(o.Id, id, StringComparison.Ordinal));
            if (obj is null)
                throw new TeamProtocolException("NOT_FOUND", 404, "未找到指定团队对象。");
            return ToObjectView(obj);
        }
    }

    internal TeamParticipationPolicyDto GetPolicy()
    {
        lock (gate)
            return ToPolicyDto(state.Policy);
    }

    /// <summary>R-12. Organizer-only participation policy update; members and teamAgent deterministically receive 403.</summary>
    internal TeamParticipationPolicyDto UpdatePolicy(TeamAuthenticatedMember actor, TeamPolicyUpdateRequest patch)
    {
        EnsureAuthorized(actor, TeamHostOp.ManagePolicy);
        lock (gate)
        {
            var current = state.Policy;
            var modeStr = current.Mode;
            if (patch.Mode is not null)
            {
                if (!TeamPromptBuilder.TryParseParticipationMode(patch.Mode, out var parsedMode))
                    throw new TeamProtocolException("BAD_INPUT", 400, "不支持的参与模式。");
                modeStr = TeamPromptBuilder.SerializeParticipationMode(parsedMode);
            }

            var rate = patch.TopicRateLimitPerHour ?? current.TopicRateLimitPerHour;
            if (rate < 1 || rate > 120)
                throw new TeamProtocolException("BAD_INPUT", 400, "话题限频须在 1 至 120 次/小时之间。");

            var updated = new TeamStoredPolicy(
                Mode: modeStr,
                AllowOtherMemberRevision: patch.AllowOtherMemberRevision ?? current.AllowOtherMemberRevision,
                TopicRateLimitPerHour: rate,
                DesignatedMemberIds: patch.DesignatedMemberIds?.Distinct(StringComparer.Ordinal).ToList() ?? current.DesignatedMemberIds,
                TeamCapabilityWhitelist: patch.TeamCapabilityWhitelist?.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList() ?? current.TeamCapabilityWhitelist);
            state.Policy = updated;
            SaveLocked(state);
            return ToPolicyDto(updated);
        }
    }

    internal TeamCapabilitiesResponse GetCapabilities(TeamAuthenticatedMember actor)
    {
        lock (gate)
        {
            var roleAllowed = actor.Role == TeamActorKind.Organizer
                ? OrganizerRoleAllowedCapabilities
                : MemberRoleAllowedCapabilities;
            var effective = TeamHostPolicy.EffectiveCapabilities(state.Policy.TeamCapabilityWhitelist, roleAllowed);
            return new TeamCapabilitiesResponse(
                actor.MemberId,
                actor.Role == TeamActorKind.Organizer ? "organizer" : "member",
                state.Policy.TeamCapabilityWhitelist.ToArray(),
                effective,
                IsOsSandbox: false,
                TeamHostPolicy.CapabilityBoundaryNotice);
        }
    }

    internal TeamAgentPromptContext GetAgentPromptPreview() =>
        TeamPromptBuilder.BuildContext(GetFeed().Slots);

    private bool IsLockedOutLocked(string key, DateTimeOffset now)
    {
        if (!failureState.TryGetValue(key, out var rec) || rec.LockedUntilUtc is null)
            return false;
        if (now >= rec.LockedUntilUtc.Value)
        {
            failureState.Remove(key);
            return false;
        }
        return true;
    }

    private bool IsRateLimitedLocked(string key, DateTimeOffset now)
    {
        if (!attemptHistory.TryGetValue(key, out var q)) return false;
        while (q.Count > 0 && now - q.Peek() > RateLimitWindow)
            q.Dequeue();
        return q.Count >= RateLimitMaxAttempts;
    }

    private void RecordAttemptLocked(string key, DateTimeOffset now)
    {
        if (!attemptHistory.TryGetValue(key, out var q))
        {
            q = new Queue<DateTimeOffset>();
            attemptHistory[key] = q;
        }
        while (q.Count > 0 && now - q.Peek() > RateLimitWindow)
            q.Dequeue();
        q.Enqueue(now);
    }

    private void RecordFailureLocked(string key, DateTimeOffset now)
    {
        var count = failureState.TryGetValue(key, out var prev) ? prev.Failures + 1 : 1;
        failureState[key] = count >= LockoutFailureThreshold
            ? (count, now.Add(LockoutDuration))
            : (count, null);
    }

    private static string NormalizeName(string? raw, string fallback)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value)) return fallback;
        return value.Length > 48 ? value[..48] : value;
    }

    private static TeamMemberView ToMemberView(TeamMemberRecord m) =>
        new(m.MemberId, m.DisplayName, m.Role, m.Status, m.AuthGen, m.JoinedAtUtc, m.RevokedAtUtc);

    private static TeamSlotView ToSlotView(TeamSlotRecord s)
    {
        var latest = s.Versions[^1];
        return new TeamSlotView(
            s.SlotId,
            s.AuthorMemberId,
            s.AuthorDisplayName,
            s.LastEditorMemberId,
            s.LastEditorDisplayName,
            s.CurrentVersion,
            TeamHostPolicy.FormatDualAttribution(s.AuthorDisplayName, s.LastEditorDisplayName, s.CurrentVersion),
            s.IsPublicMention,
            s.IsPublicMention ? TeamHostPolicy.PublicMentionDisclosure : "",
            s.CreatedAtUtc,
            s.UpdatedAtUtc,
            latest.Snippets,
            latest.Body,
            s.Versions.ToArray());
    }

    private static TeamSharedObjectView ToObjectView(TeamSharedObjectRecord o) =>
        new(o.Kind, o.Id, $"longe://{o.Kind}/{o.Id}", o.Title, o.Body, o.AuthorMemberId, o.AuthorDisplayName, o.CreatedAtUtc);

    private static TeamParticipationPolicyDto ToPolicyDto(TeamStoredPolicy p) =>
        new(
            p.Mode,
            p.AllowOtherMemberRevision,
            p.TopicRateLimitPerHour,
            p.DesignatedMemberIds.ToArray(),
            p.TeamCapabilityWhitelist.ToArray(),
            TeamHostPolicy.CapabilityBoundaryNotice,
            IsOsSandbox: false);
}
