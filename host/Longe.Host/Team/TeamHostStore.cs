using Longe.Agent.Team;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core.Team;
using Longe.LocalStorage;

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

internal sealed record TeamHostStateFile
{
    public string TeamHostId { get; set; } = "";
    public string? LocalOwner { get; set; }
    public int LocalPort { get; set; }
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

internal sealed class TeamHostStore : IDisposable
{
    internal const int DefaultInviteTtlSeconds = 300;
    internal const int MaxInviteTtlSeconds = 900;
    internal const int MinInviteEntropyBytes = 24; // 192 bits >= 128 bits
    internal const int MemberTokenBytes = 32;      // 256 bits
    internal const int RateLimitMaxAttempts = 10;
    internal static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);
    internal const int LockoutFailureThreshold = 5;
    internal static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);

    private static readonly TeamFilesJson StoreJson = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    });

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
    private readonly LocalPathIdentity rootIdentity;
    private LocalPathIdentity? lastFile;
    private readonly FileStream writer;
    private readonly string root;
    private bool disposed;
    private bool uncertain;
    internal Action? BeforePublish { get; init; }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed=true;
            writer.Dispose();
        }
    }

    private void RequireStore()
    {
        if (disposed || uncertain) throw new TeamProtocolException("STORAGE",503,"团队档案不可用，请重新打开。");
        OwnerOnlyPath.ValidateDirectory(root,rootIdentity,false);
        OwnerOnlyPath.ValidateFile(writer,OwnerOnlyPath.CaptureFile(Path.Combine(root,"team-writer.lock"),false));
        if (lastFile!=null) OwnerOnlyPath.ValidateFile(stateFilePath,lastFile,false);
    }

    internal TeamHostStore(string directory, string teamName = "Longe 团队空间", TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Team host storage directory is required.", nameof(directory));
        root=Path.GetFullPath(directory);
        OwnerOnlyPath.EnsureDirectory(root);
        rootIdentity=OwnerOnlyPath.CaptureDirectory(root,false);
        stateFilePath = Path.Combine(root, "team-host-state.json");
        this.clock = clock ?? TimeProvider.System;
        writer=OwnerOnlyPath.OpenExclusiveLease(Path.Combine(root,"team-writer.lock"));
        try { state = LoadOrCreate(teamName); }
        catch { writer.Dispose(); throw; }
    }

    internal string StateFilePath => stateFilePath;
    internal string TeamHostId { get { lock (gate) return state.TeamHostId; } }
    internal string TeamName { get { lock (gate) return state.TeamName; } }

    // A vault error can leave an empty directory or an old, ownerless ledger. Reading status
    // does not bind a port, create a lock, or prompt for a device credential.
    internal static bool HasOwner(string directory)
    {
        var file = Path.Combine(directory, "team-host-state.json");
        if (!File.Exists(file)) return false;
        var expected = OwnerOnlyPath.CaptureFile(file, false);
        using var input = OwnerOnlyPath.OpenFile(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        OwnerOnlyPath.ValidateFile(input, expected);
        var saved = JsonSerializer.Deserialize(input, StoreJson.TeamHostStateFile)
            ?? throw new TeamProtocolException("STORAGE", 503, "团队档案不可用。");
        return saved.LocalOwner != null && saved.LocalPort is > 0 and <= 65535 &&
            saved.Members.Any(m => m.MemberId == saved.LocalOwner && m.Role == "organizer" && m.Status == "active");
    }

    private TeamHostStateFile LoadOrCreate(string teamName)
    {
        if (OwnerOnlyPath.ValidateFileIfExists(stateFilePath,false))
        {
            lastFile=OwnerOnlyPath.CaptureFile(stateFilePath,false);
            using var input=OwnerOnlyPath.OpenFile(stateFilePath,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
            OwnerOnlyPath.ValidateFile(input,lastFile);
            return JsonSerializer.Deserialize(input, StoreJson.TeamHostStateFile)
                ?? throw new InvalidOperationException("Corrupted team host state file.");
        }

        var fresh = new TeamHostStateFile
        {
            TeamHostId = "team-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
            TeamName = string.IsNullOrWhiteSpace(teamName) ? "Longe 团队空间" : teamName.Trim(),
            CreatedAtUtc = clock.GetUtcNow()
        };
        // The first durable record must contain the organizer. A rejected vault operation
        // must not pin an empty team name, inaccessible listener or stale invitation.
        return fresh;
    }

    private void SaveLocked(TeamHostStateFile target)
    {
        RequireStore();
        var expected=lastFile==null ? AtomicFileTargetExpectation.Missing : AtomicFileTargetExpectation.Existing(lastFile);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(target, StoreJson.TeamHostStateFile);
        BeforePublish?.Invoke();
        // Publish a new value before exposing it to observers. On an ambiguous disk fault the
        // writer is quarantined until reopen. It must not continue from a possibly stale snapshot.
        try
        {
            AtomicFile.WriteAsync(stateFilePath,(stream,ct)=>stream.WriteAsync(bytes,ct),
                AtomicFilePermissions.OwnerOnly,expected,CancellationToken.None).AsTask().GetAwaiter().GetResult();
            OwnerOnlyPath.SyncDirectory(root);
            lastFile=OwnerOnlyPath.CaptureFile(stateFilePath,false);
            state=target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            uncertain=true;
            throw new TeamProtocolException("STORAGE",503,"团队档案写入未确认，请重新打开后核对。");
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
    internal (TeamMemberView Member, string Token) EnsureBootstrapOrganizer(string displayName,
        Action<TeamMemberView, string>? register = null, int localPort = 0)
    {
        lock (gate)
        {
            RequireStore();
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
            // R-8. Never publish an owner whose token could not be put in the OS vault.
            register?.Invoke(ToMemberView(member), token);
            SaveLocked(state with { Members = [..state.Members, member],
                LocalOwner = register == null ? null : member.MemberId, LocalPort = localPort });
            return (ToMemberView(member), token);
        }
    }

    /// <summary>R-7. Issues a high-entropy (&gt;= 192 bit), short-TTL one-time invite code; stores ONLY its SHA-256 hash.</summary>
    internal TeamConnectionMetadata? LocalOwner()
    {
        lock (gate)
        {
            RequireStore();
            if (state.LocalOwner == null) return null;
            var owner = state.Members.SingleOrDefault(m => m.MemberId == state.LocalOwner);
            if (owner is not { Status: "active", Role: "organizer" } || state.LocalPort is < 1 or > 65535)
                throw new TeamProtocolException("REVOKED", 403, "本机组织者身份已失效。");
            return new($"http://127.0.0.1:{state.LocalPort}", state.TeamHostId, state.TeamName, owner.MemberId,
                owner.DisplayName, owner.Role, owner.AuthGen);
        }
    }

    internal TeamInviteIssueResponse IssueInvite(TeamAuthenticatedMember actor, TeamInviteIssueRequest request)
    {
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
            EnsureAuthorized(actor, TeamHostOp.IssueInvite);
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
            SaveLocked(state with { Invites=[..state.Invites,record] });
            return new TeamInviteIssueResponse(record.InviteId, inviteCode, record.Role, expires, state.TeamHostId, state.TeamName);
        }
    }

    /// <summary>R-7, R-8. Atomic single-use invite redemption with sliding-window rate limit and failure lockout.</summary>
    internal TeamInviteRedeemResponse RedeemInvite(string clientKey, TeamInviteRedeemRequest request)
    {
        lock (gate)
        {
            RequireStore();
            var now = clock.GetUtcNow();
            var lockedOut = IsLockedOutLocked(clientKey, now);
            var rateLimited = !lockedOut && IsRateLimitedLocked(clientKey, now);
            if (!lockedOut && !rateLimited) RecordAttemptLocked(clientKey, now);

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
                    : now >= match.ExpiresAtUtc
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

            // Publish the member and redeemed invite in the same durable state transition.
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

            var invites=new List<TeamInviteRecord>(state.Invites);
            invites[matchIndex]=match with { Redeemed = true, RedeemedByMemberId = memberId };
            SaveLocked(state with { Invites=invites, Members=[..state.Members,member] });
            failureState.Remove(clientKey);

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
            RequireStore();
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

    private void EnsureAuthorized(TeamAuthenticatedMember actor, TeamHostOp op)
    {
        // The HTTP handler may have awaited input, validation or storage since authentication.
        // This check and the read/publication share the revoke and version-CAS critical section.
        RequireStore();
        var saved=state.Members.SingleOrDefault(m=>m.MemberId==actor.MemberId);
        if (saved==null || saved.Status!="active" || saved.AuthGen!=actor.AuthGen ||
            saved.DisplayName!=actor.DisplayName || actor.Role==TeamActorKind.Organizer && saved.Role!="organizer")
            throw new TeamProtocolException("UNAUTHORIZED",401,"成员令牌无效或已撤销。");
        var auth = TeamHostPolicy.CheckMemberAccess(
            TeamMemberStatus.Active, tokenHashMatches: true, actor.AuthGen, saved.AuthGen, actor.Role, op);
        if (auth != TeamAuthDecision.Allow)
            throw new TeamProtocolException("FORBIDDEN", 403, "当前角色无权执行该操作。");
    }

    /// <summary>R-8. Revokes a member immediately (zero future reads/writes) while preserving historical attribution.</summary>
    internal TeamMemberView RevokeMember(TeamAuthenticatedMember actor, string targetMemberId)
    {
        lock (gate)
        {
            EnsureAuthorized(actor, TeamHostOp.RevokeMember);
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
            var changed=new List<TeamMemberRecord>(state.Members);
            changed[idx]=updated;
            SaveLocked(state with { Members=changed });
            return ToMemberView(updated);
        }
    }

    internal TeamMemberView[] ListMembers(TeamAuthenticatedMember actor)
    {
        lock (gate)
        {
            EnsureAuthorized(actor, TeamHostOp.ReadFeed);
            return state.Members.Select(ToMemberView).ToArray();
        }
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
        if (isPublicMention && !TeamHostPolicy.IsPublicQuestion(bodyText))
            throw new TeamProtocolException("PUBLIC_MENTION_REQUIRED",400,"请公开 @team-agent 并写下问题。");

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
            EnsureAuthorized(actor, TeamHostOp.SubmitMessage);
            var now = clock.GetUtcNow();
            VerifyHostReferences(validation);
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
            SaveLocked(state with { Slots=[..state.Slots,slot] });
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
            EnsureAuthorized(actor, TeamHostOp.ReviseSlot);
            VerifyHostReferences(validation);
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

            // Body-only edits preserve the exact excerpts from the CAS-checked version.
            // An explicit array replaces them, including [] to remove all excerpts.
            var retained = rawSnippets is null ? slot.Versions[^1].Snippets : validation.AcceptedSnippets;
            if (rawSnippets is null && retained.Count != 0)
            {
                TeamOutboundGuard.EnsureSafeForTeam(text, retained);
                var combined = TeamSnippetMaterializer.ValidateSubmission(text,
                    retained.Select(x => JsonSerializer.SerializeToElement(x, TeamJsonContext.Wire.MaterializedSnippet)).ToArray(),
                    actor.DisplayName, scanner);
                if (!combined.Ok)
                    throw new TeamProtocolException(combined.ErrorCode ?? "INVALID_REFERENCE", 400, "原摘录已无法通过校验。");
                VerifyHostReferences(combined);
            }
            var now = clock.GetUtcNow();
            var nextEntry = new TeamSlotVersionView(
                Version: nextVersion,
                Body: text,
                Snippets: retained,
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
            var changed=new List<TeamSlotRecord>(state.Slots);
            changed[idx]=updated;
            SaveLocked(state with { Slots=changed });
            return ToSlotView(updated);
        }
    }

    internal TeamFeedResponse GetFeed(TeamAuthenticatedMember actor)
    {
        lock (gate)
        {
            EnsureAuthorized(actor, TeamHostOp.ReadFeed);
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
        if (kind == "team-message" ||
            TeamSnippetMaterializer.ParseHostReference($"longe://{kind}/{id}") is not { } item ||
            item.Kind != kind || item.Id != id)
            throw new TeamProtocolException("BAD_INPUT", 400, "只能创建主机共享对象类型。");
        lock (gate)
        {
            EnsureAuthorized(actor, TeamHostOp.SubmitMessage);
            var now = clock.GetUtcNow();
            var validation = TeamSnippetMaterializer.ValidateSubmission(title + "\n" + body, null, actor.DisplayName);
            if (!validation.Ok)
                throw new TeamProtocolException(validation.ErrorCode!, 400, "共享对象内容未经物化。");
            VerifyHostReferences(validation);
            if (state.Objects.Any(o => o.Kind == kind && o.Id == id))
                throw new TeamProtocolException("OBJECT_EXISTS", 409, "共享对象已存在。");
            var record = new TeamSharedObjectRecord(kind, id, title, body, actor.MemberId, actor.DisplayName, now);
            var objects = state.Objects.ToList();
            objects.Add(record);
            SaveLocked(state with { Objects=objects });
            return ToObjectView(record);
        }
    }

    internal TeamSharedObjectView GetHostObject(TeamAuthenticatedMember actor, string kind, string id)
    {
        lock (gate)
        {
            EnsureAuthorized(actor, TeamHostOp.ReadObject);
            return FindHostObject(kind, id) ??
                throw new TeamProtocolException("NOT_FOUND", 404, "未找到指定团队对象。");
        }
    }

    private TeamSharedObjectView? FindHostObject(string kind, string id)
    {
        if (kind == "team-message")
        {
            var slot = state.Slots.FirstOrDefault(s => s.SlotId == id);
            return slot == null ? null : new(kind, id, $"longe://team-message/{id}",
                Attribution(slot),
                slot.Versions[^1].Body, slot.AuthorMemberId, slot.AuthorDisplayName, slot.CreatedAtUtc);
        }
        var obj = state.Objects.FirstOrDefault(o => o.Kind == kind && o.Id == id);
        return obj == null ? null : ToObjectView(obj);
    }

    private void VerifyHostReferences(TeamRefValidationResult validation)
    {
        foreach (var item in validation.HostReferences)
            if (FindHostObject(item.Kind, item.Id) == null)
                throw new TeamProtocolException("UNKNOWN_HOST_REFERENCE", 400, "该团队引用不存在或已不可用。");
    }

    internal TeamParticipationPolicyDto GetPolicy(TeamAuthenticatedMember actor)
    {
        lock (gate)
        {
            EnsureAuthorized(actor, TeamHostOp.ReadFeed);
            return ToPolicyDto(state.Policy);
        }
    }

    /// <summary>R-12. Organizer-only participation policy update; members and teamAgent deterministically receive 403.</summary>
    internal TeamParticipationPolicyDto UpdatePolicy(TeamAuthenticatedMember actor, TeamPolicyUpdateRequest patch)
    {
        lock (gate)
        {
            EnsureAuthorized(actor, TeamHostOp.ManagePolicy);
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
            SaveLocked(state with { Policy=updated });
            return ToPolicyDto(updated);
        }
    }

    internal TeamCapabilitiesResponse GetCapabilities(TeamAuthenticatedMember actor)
    {
        lock (gate)
        {
            EnsureAuthorized(actor, TeamHostOp.ReadFeed);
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

    internal TeamAgentPromptContext GetAgentPromptPreview(TeamAuthenticatedMember actor) =>
        TeamPromptBuilder.BuildContext(GetFeed(actor).Slots);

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
        while (q.Count > 0 && now - q.Peek() >= RateLimitWindow)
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
        while (q.Count > 0 && now - q.Peek() >= RateLimitWindow)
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
        if (value.Length > 48 || value.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ||
            c is '<' or '>' or '[' or ']' or '|') ||
            TeamSnippetMaterializer.ContainsAbsoluteLocalPath(value) ||
            value.Contains("longe://", StringComparison.OrdinalIgnoreCase))
            throw new TeamProtocolException("BAD_INPUT", 400, "成员名称需为 1 至 48 字的单行文字，不能包含路径或引用。");
        return value;
    }

    private static TeamMemberView ToMemberView(TeamMemberRecord m) =>
        new(m.MemberId, m.DisplayName, m.Role, m.Status, m.AuthGen, m.JoinedAtUtc, m.RevokedAtUtc);

    private static string Attribution(TeamSlotRecord slot)
    {
        // The signed-in member id determines whether the editor differs. A display name is not unique.
        if (slot.AuthorMemberId != slot.LastEditorMemberId && slot.AuthorDisplayName == slot.LastEditorDisplayName)
            return $"{slot.AuthorDisplayName}（{slot.AuthorMemberId}）提交 · " +
                $"{slot.LastEditorDisplayName}（{slot.LastEditorMemberId}）修订 (v{slot.CurrentVersion})";
        return TeamHostPolicy.FormatDualAttribution(slot.AuthorDisplayName, slot.LastEditorDisplayName, slot.CurrentVersion);
    }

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
            Attribution(s),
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

// The store writes camelCase and rejects unmapped or duplicate fields. Member
// metadata keeps its original PascalCase spelling and its own default options.
[JsonSerializable(typeof(TeamHostStateFile))]
[JsonSerializable(typeof(Longe.Agent.Team.TeamConnectionMetadata))]
internal sealed partial class TeamFilesJson : JsonSerializerContext;
