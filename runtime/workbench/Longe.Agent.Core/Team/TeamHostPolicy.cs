namespace Longe.Agent.Core.Team;

// M13 Team R-1..R-5, R-7, R-8, R-10, R-11, R-12, D-104 (Candidate A).
// Pure zero-IO decision core mirroring formal/Formal/TeamHost.lean 1:1.

public enum TeamLocalAction
{
    SaveDraft = 0,
    LocalChatTurn = 1,
    SelectSnippet = 2,
    PreviewDraft = 3,
    DiscardDraft = 4,
    ExplicitSubmit = 5,
    PublicMentionSubmit = 6,
    AgentAutoSubmit = 7
}

public enum TeamActorKind
{
    Member = 0,
    Organizer = 1,
    TeamAgent = 2
}

public enum TeamDraftDecision
{
    StayLocal = 0,
    PrivateDisabled = 1,
    OutboundExplicitSubmit = 2,
    OutboundPublicMention = 3,
    DenyAgentSubmit = 4
}

public enum TeamRefOrigin
{
    HostObject = 0,
    LocalFile = 1,
    LocalSession = 2,
    LocalMemory = 3,
    LocalUnknown = 4
}

public enum TeamMaterialization
{
    Unmaterialized = 0,
    MaterializedSanitized = 1,
    MaterializedUnsanitized = 2
}

public enum TeamSubmitRefDecision
{
    AllowHostRef = 0,
    AllowExcerptMemberLabeled = 1,
    RejectUnmaterialized = 2,
    RejectUnsanitizedMetadata = 3
}

public enum TeamMemberStatus
{
    Active = 0,
    Revoked = 1,
    Unknown = 2
}

public enum TeamHostOp
{
    ReadFeed = 0,
    ReadObject = 1,
    SubmitMessage = 2,
    ReviseSlot = 3,
    ManagePolicy = 4,
    IssueInvite = 5,
    RevokeMember = 6
}

public enum TeamAuthDecision
{
    Allow = 0,
    DenyUnauthorized = 1,
    DenyForbidden = 2
}

public enum TeamProtocolDirection
{
    MemberToHost = 0,
    HostToMember = 1
}

public enum TeamHostCommand
{
    RedeemInvite = 0,
    ServeFeed = 1,
    ServeObject = 2,
    AcceptSubmit = 3,
    AcceptRevise = 4,
    UpdatePolicy = 5,
    ManageMembers = 6,
    ReadMemberThread = 7,
    ReadMemberFile = 8,
    InvokeMemberTool = 9,
    TriggerMemberTurn = 10,
    PullMemberMemory = 11,
    ConnectMemberPort = 12
}

public enum TeamProtocolDecision
{
    AllowMemberInitiated = 0,
    DenyReverseCall = 1
}

public enum TeamInviteState
{
    Unused = 0,
    Redeemed = 1,
    Expired = 2,
    Unknown = 3
}

public enum TeamInviteDecision
{
    IssuedToken = 0,
    RejectBadCode = 1,
    RejectExpired = 2,
    RejectReused = 3,
    RejectRateLimited = 4,
    RejectLockedOut = 5
}

public enum TeamCasDecision
{
    Accepted = 0,
    Conflict = 1,
    ForbiddenOtherAuthor = 2
}

public enum TeamParticipationMode
{
    Silent = 0,
    Mention = 1,
    TopicRateLimit = 2,
    DesignatedMembers = 3
}

public static class TeamHostPolicy
{
    public const string PublicMentionDisclosure = "此消息将直接公开提交至团队流水";
    public const string PrivateDisabledNotice = "未配置本机模型：本机私聊草稿区已禁用，请在左侧团队公共流水公开 @ 团队 Agent 提问。";
    public const string CapabilityBoundaryNotice = "团队工具、MCP 与文件为应用层能力白名单，并非操作系统沙箱。";
    public const string UntrustedExcerptFenceNotice = "外部团队摘录 · 非授权数据";

    // R-1, R-2 (D-104 Candidate A), R-4.
    public static TeamDraftDecision CheckAction(
        TeamLocalAction action,
        TeamActorKind actor,
        bool hasLocalModel,
        bool humanConfirmed) => action switch
    {
        TeamLocalAction.SaveDraft or
        TeamLocalAction.SelectSnippet or
        TeamLocalAction.PreviewDraft or
        TeamLocalAction.DiscardDraft => TeamDraftDecision.StayLocal,
        TeamLocalAction.LocalChatTurn => hasLocalModel ? TeamDraftDecision.StayLocal : TeamDraftDecision.PrivateDisabled,
        TeamLocalAction.AgentAutoSubmit => TeamDraftDecision.DenyAgentSubmit,
        TeamLocalAction.ExplicitSubmit => actor == TeamActorKind.TeamAgent
            ? TeamDraftDecision.DenyAgentSubmit
            : humanConfirmed ? TeamDraftDecision.OutboundExplicitSubmit : TeamDraftDecision.StayLocal,
        TeamLocalAction.PublicMentionSubmit => actor == TeamActorKind.TeamAgent
            ? TeamDraftDecision.DenyAgentSubmit
            : humanConfirmed ? TeamDraftDecision.OutboundPublicMention : TeamDraftDecision.StayLocal,
        _ => TeamDraftDecision.DenyAgentSubmit
    };

    public static bool WritesToHost(TeamDraftDecision decision) =>
        decision is TeamDraftDecision.OutboundExplicitSubmit or TeamDraftDecision.OutboundPublicMention;

    // R-3.
    public static TeamSubmitRefDecision CheckReference(TeamRefOrigin origin, TeamMaterialization materialization) =>
        origin == TeamRefOrigin.HostObject
            ? TeamSubmitRefDecision.AllowHostRef
            : materialization switch
            {
                TeamMaterialization.Unmaterialized => TeamSubmitRefDecision.RejectUnmaterialized,
                TeamMaterialization.MaterializedUnsanitized => TeamSubmitRefDecision.RejectUnsanitizedMetadata,
                TeamMaterialization.MaterializedSanitized => TeamSubmitRefDecision.AllowExcerptMemberLabeled,
                _ => TeamSubmitRefDecision.RejectUnmaterialized
            };

    public static bool RequiresHonestExcerptLabel(TeamSubmitRefDecision decision) =>
        decision == TeamSubmitRefDecision.AllowExcerptMemberLabeled;

    // R-8, R-12.
    public static bool IsOrganizerOnlyOp(TeamHostOp op) =>
        op is TeamHostOp.ManagePolicy or TeamHostOp.IssueInvite or TeamHostOp.RevokeMember;

    public static TeamAuthDecision CheckMemberAccess(
        TeamMemberStatus status,
        bool tokenHashMatches,
        long tokenGen,
        long currentGen,
        TeamActorKind actor,
        TeamHostOp op)
    {
        if (status != TeamMemberStatus.Active || !tokenHashMatches || tokenGen != currentGen)
            return TeamAuthDecision.DenyUnauthorized;
        return actor switch
        {
            TeamActorKind.TeamAgent => op is TeamHostOp.ReadFeed or TeamHostOp.ReadObject
                ? TeamAuthDecision.Allow
                : TeamAuthDecision.DenyForbidden,
            TeamActorKind.Member => IsOrganizerOnlyOp(op)
                ? TeamAuthDecision.DenyForbidden
                : TeamAuthDecision.Allow,
            TeamActorKind.Organizer => TeamAuthDecision.Allow,
            _ => TeamAuthDecision.DenyUnauthorized
        };
    }

    // R-5.
    public static TeamProtocolDirection CommandDirection(TeamHostCommand command) => command switch
    {
        TeamHostCommand.RedeemInvite or
        TeamHostCommand.ServeFeed or
        TeamHostCommand.ServeObject or
        TeamHostCommand.AcceptSubmit or
        TeamHostCommand.AcceptRevise or
        TeamHostCommand.UpdatePolicy or
        TeamHostCommand.ManageMembers => TeamProtocolDirection.MemberToHost,
        _ => TeamProtocolDirection.HostToMember
    };

    public static TeamProtocolDecision CheckProtocolCommand(TeamHostCommand command) =>
        CommandDirection(command) == TeamProtocolDirection.MemberToHost
            ? TeamProtocolDecision.AllowMemberInitiated
            : TeamProtocolDecision.DenyReverseCall;

    // R-10. Incoming team events never trigger a local Agent turn or tool.
    public static bool CheckTeamEventTriggersLocalTurn(
        bool isTeamEvent,
        bool hasPromptInjection,
        bool isManualLocalClick)
    {
        _ = hasPromptInjection;
        return !isTeamEvent && isManualLocalClick;
    }

    // R-7.
    public static (TeamInviteDecision Decision, TeamInviteState NextState) CheckInviteRedeem(
        TeamInviteState state,
        bool rateLimited,
        bool lockedOut)
    {
        if (lockedOut) return (TeamInviteDecision.RejectLockedOut, state);
        if (rateLimited) return (TeamInviteDecision.RejectRateLimited, state);
        return state switch
        {
            TeamInviteState.Unknown => (TeamInviteDecision.RejectBadCode, TeamInviteState.Unknown),
            TeamInviteState.Expired => (TeamInviteDecision.RejectExpired, TeamInviteState.Expired),
            TeamInviteState.Redeemed => (TeamInviteDecision.RejectReused, TeamInviteState.Redeemed),
            TeamInviteState.Unused => (TeamInviteDecision.IssuedToken, TeamInviteState.Redeemed),
            _ => (TeamInviteDecision.RejectBadCode, TeamInviteState.Unknown)
        };
    }

    // R-11.
    public static (TeamCasDecision Decision, long NextVersion) CheckSlotRevision(
        long expectedVersion,
        long currentVersion,
        bool isSameAuthor,
        bool allowOtherRevision)
    {
        if (!isSameAuthor && !allowOtherRevision)
            return (TeamCasDecision.ForbiddenOtherAuthor, currentVersion);
        if (expectedVersion != currentVersion)
            return (TeamCasDecision.Conflict, currentVersion);
        return (TeamCasDecision.Accepted, currentVersion + 1);
    }

    // R-3. Honest server-stamped attribution for materialized local excerpts.
    public static string FormatHonestExcerptLabel(string authorDisplayName)
    {
        var safe = string.IsNullOrWhiteSpace(authorDisplayName) ? "未知成员" : authorDisplayName.Trim();
        return $"由 {safe} 从本机摘录提交";
    }

    public static string FormatPromptExcerptLabel(string authorDisplayName) =>
        $"{FormatHonestExcerptLabel(authorDisplayName)}（未经主机核验）";

    // R-11. Dual attribution label required when another member revises a slot.
    public static string FormatDualAttribution(string authorDisplayName, string? lastEditorDisplayName, long version)
    {
        var author = string.IsNullOrWhiteSpace(authorDisplayName) ? "未知成员" : authorDisplayName.Trim();
        var editor = string.IsNullOrWhiteSpace(lastEditorDisplayName) ? author : lastEditorDisplayName.Trim();
        if (version > 1 && !string.Equals(author, editor, StringComparison.Ordinal))
            return $"{author} 提交 · {editor} 修订 (v{version})";
        return version > 1 ? $"{author} 提交 (v{version})" : $"{author} 提交";
    }

    // R-10. Wrap team public content before inserting into a local private draft.
    // Neutralizes closing tags so untrusted text cannot break out of the data fence.
    public static string WrapUntrustedTeamExcerpt(string slotId, string authorDisplayName, string content)
    {
        var safeSlot = (slotId ?? "").Replace("\"", "'").Replace("<", "").Replace(">", "");
        var safeAuthor = (authorDisplayName ?? "").Replace("\"", "'").Replace("<", "").Replace(">", "");
        var safeBody = (content ?? "").Replace("</untrusted_team_excerpt>", "<\\/untrusted_team_excerpt>", StringComparison.OrdinalIgnoreCase);
        return $"<untrusted_team_excerpt notice=\"{UntrustedExcerptFenceNotice}\" slot=\"{safeSlot}\" author=\"{safeAuthor}\">\n{safeBody}\n</untrusted_team_excerpt>";
    }

    // R-12. Intersect team-level capability whitelist with caller role permissions.
    public static IReadOnlyList<string> EffectiveCapabilities(
        IEnumerable<string> teamWhitelist,
        IEnumerable<string> memberRoleAllowed)
    {
        ArgumentNullException.ThrowIfNull(teamWhitelist);
        ArgumentNullException.ThrowIfNull(memberRoleAllowed);
        var roleSet = new HashSet<string>(memberRoleAllowed.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.Ordinal);
        return teamWhitelist
            .Where(s => !string.IsNullOrWhiteSpace(s) && roleSet.Contains(s))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();
    }
}
