namespace Longe.Meeting;

/// <summary>会议模式主持人工具名常量（JSON 工具名，跨契约、插件与前端共享）。</summary>
public static class MeetingToolNames
{
    /// <summary>读当前 meeting 投影视图。</summary>
    public const string MeetingState = "meeting_state";
    /// <summary>登记/修建议程。</summary>
    public const string MeetingAgenda = "meeting_agenda";
    /// <summary>发起投票（投议程或议题）。</summary>
    public const string MeetingVote = "meeting_vote";
    /// <summary>记议题决议。</summary>
    public const string MeetingResolve = "meeting_resolve";
    /// <summary>生成纪要。</summary>
    public const string MeetingMinutes = "meeting_minutes";
    /// <summary>重出新方案。</summary>
    public const string MeetingRevise = "meeting_revise";
    /// <summary>出续改提示词。</summary>
    public const string MeetingHandoff = "meeting_handoff";
}
