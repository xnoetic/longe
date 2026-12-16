using Longe.Expedition.Definitions;

namespace Longe.Expedition.Logbook;

/// <summary>
/// 白名单见闻奖章静态目录：把 17 个受限事实源映射为稳定奖章 ID 与所属册别。
/// </summary>
public static class ExpeditionMedalCatalog
{
    /// <summary>奖章目录条目定义。</summary>
    /// <param name="Source">受白名单约束的事实源。</param>
    /// <param name="Id">稳定奖章 ID。</param>
    /// <param name="Volume">所属册别（接线员奖章为 <c>standalone</c>）。</param>
    public sealed record MedalDescriptor(
        ExpeditionMedalSource Source,
        string Id,
        string Volume);

    private static readonly IReadOnlyDictionary<ExpeditionMedalSource, MedalDescriptor> Descriptors =
        new Dictionary<ExpeditionMedalSource, MedalDescriptor>
        {
            [ExpeditionMedalSource.Embark] = new(ExpeditionMedalSource.Embark, "medal.embark", "runs"),
            [ExpeditionMedalSource.VerdictPut] = new(ExpeditionMedalSource.VerdictPut, "medal.verdict-put", "runs"),
            [ExpeditionMedalSource.CompactionEnd] = new(ExpeditionMedalSource.CompactionEnd, "medal.compaction-end", "runs"),
            [ExpeditionMedalSource.SubagentStarted] = new(ExpeditionMedalSource.SubagentStarted, "medal.subagent-started", "runs"),

            [ExpeditionMedalSource.MarketPluginEnabled] = new(ExpeditionMedalSource.MarketPluginEnabled, "medal.market-plugin", "guild"),
            [ExpeditionMedalSource.McpAttached] = new(ExpeditionMedalSource.McpAttached, "medal.mcp-attached", "guild"),
            [ExpeditionMedalSource.UserSkillAdded] = new(ExpeditionMedalSource.UserSkillAdded, "medal.user-skill", "guild"),
            [ExpeditionMedalSource.CustomPresetUsed] = new(ExpeditionMedalSource.CustomPresetUsed, "medal.custom-preset", "guild"),

            [ExpeditionMedalSource.WorkspaceCreated] = new(ExpeditionMedalSource.WorkspaceCreated, "medal.workspace-created", "camp"),
            [ExpeditionMedalSource.WorkspaceInstructionDetected] = new(ExpeditionMedalSource.WorkspaceInstructionDetected, "medal.workspace-agents-md", "camp"),
            [ExpeditionMedalSource.NonBuiltinScheduleCreated] = new(ExpeditionMedalSource.NonBuiltinScheduleCreated, "medal.non-builtin-schedule", "camp"),
            [ExpeditionMedalSource.GoalSet] = new(ExpeditionMedalSource.GoalSet, "medal.goal-set", "camp"),

            [ExpeditionMedalSource.MeetingSessionCreated] = new(ExpeditionMedalSource.MeetingSessionCreated, "medal.meeting-session", "chronicle"),
            [ExpeditionMedalSource.MediaGenerated] = new(ExpeditionMedalSource.MediaGenerated, "medal.media-generated", "chronicle"),
            [ExpeditionMedalSource.EncampmentWatched] = new(ExpeditionMedalSource.EncampmentWatched, "medal.encampment-watched", "chronicle"),
            [ExpeditionMedalSource.TeamVerificationPassed] = new(ExpeditionMedalSource.TeamVerificationPassed, "medal.team-verification", "chronicle"),

            [ExpeditionMedalSource.SensorAttached] = new(ExpeditionMedalSource.SensorAttached, "medal.sensor-attached", "standalone"),
        };

    /// <summary>按事实源查找静态奖章描述。</summary>
    public static bool TryGet(ExpeditionMedalSource source, out MedalDescriptor descriptor)
        => Descriptors.TryGetValue(source, out descriptor!);

    /// <summary>返回所有已登记白名单奖章的只读集合。</summary>
    public static IReadOnlyCollection<MedalDescriptor> All => Descriptors.Values.ToArray();
}
