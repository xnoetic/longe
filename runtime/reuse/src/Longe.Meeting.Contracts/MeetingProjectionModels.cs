using System.Text.Json.Serialization;

namespace Longe.Meeting;

/// <summary><c>meeting</c> 投影视图（key <c>meeting</c>，版本 1，前端可见）；JSON 形状与前端契约一致。</summary>
/// <param name="Title">会议标题。</param>
/// <param name="StartedAt">首条 <c>meeting/agenda</c> 的事件时间（ISO-8601）；尚无议程为 null。</param>
/// <param name="OutputDir">已登记的产出目录（工作区相对）；尚未登记为 null。</param>
/// <param name="Phase">studying、agenda、deliberating、minutes 或 outputs。</param>
/// <param name="Materials">会议材料。</param>
/// <param name="Agenda">当前议程修订号与是否已通过。</param>
/// <param name="Items">议题。</param>
/// <param name="Outputs">已写出的产出文件。</param>
public sealed record MeetingProjectionView(
    string Title,
    string? StartedAt,
    string? OutputDir,
    string Phase,
    IReadOnlyList<MeetingMaterialData> Materials,
    MeetingAgendaView Agenda,
    IReadOnlyList<MeetingItemView> Items,
    IReadOnlyList<MeetingOutputView> Outputs)
{
    /// <summary>尚无会议事件时的视图。</summary>
    public static MeetingProjectionView Empty { get; } =
        new("", null, null, "studying", [], new MeetingAgendaView(0, false), [], []);
}

/// <summary>议程状态。</summary>
/// <param name="Revision">当前修订号；0 表示尚无议程。</param>
/// <param name="Approved">当前修订的最后一轮议程投票是否为 agree。</param>
public sealed record MeetingAgendaView(int Revision, bool Approved);

/// <summary>议题视图。</summary>
/// <param name="Id">议题 id。</param>
/// <param name="Title">议题标题。</param>
/// <param name="Source">出处（文档 § 章节）。</param>
/// <param name="Status">pending、deliberating、passed、rejected 或 deferred，由折叠纯函数推导。</param>
/// <param name="Rounds">历次投票，按时间顺序。</param>
/// <param name="Resolution">当前决议；没有时为 null，JSON 中省略。</param>
public sealed record MeetingItemView(
    string Id,
    string Title,
    string Source,
    string Status,
    IReadOnlyList<MeetingRoundView> Rounds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MeetingResolutionView? Resolution = null);

/// <summary>一轮投票。</summary>
/// <param name="Motion">当轮提议原文。</param>
/// <param name="Stance">agree、disagree 或 comment。</param>
/// <param name="Text">用户原话（附言、理由或看法）；没有为 null。</param>
public sealed record MeetingRoundView(string Motion, string Stance, string? Text);

/// <summary>当前决议。</summary>
/// <param name="Outcome">passed、rejected 或 deferred。</param>
/// <param name="Note">决议说明；没有为 null。</param>
public sealed record MeetingResolutionView(string Outcome, string? Note);

/// <summary>一条产出。</summary>
/// <param name="Kind">minutes、revised 或 handoff。</param>
/// <param name="Path">工作区相对路径（<c>/</c> 分隔）。</param>
/// <param name="DocRef">续改提示词对应的材料 ref；其余为 null。</param>
/// <param name="Text">续改提示词正文，与写入的文件逐字相同；其余为 null。</param>
public sealed record MeetingOutputView(string Kind, string Path, string? DocRef, string? Text);

/// <summary><c>meeting</c> 投影的宿主内部折叠状态：视图之外只多当前议程修订内的议程票轮数与审议在飞位，供 <c>meeting_vote</c> 编号与产出驱动的 phase 推导。</summary>
/// <param name="View">已推导好 phase 与 status 的视图。</param>
/// <param name="AgendaRounds">当前议程修订内已记的议程票轮数；新修订归零。</param>
/// <param name="InDeliberation">议程批准后是否已有新一轮议程重审或议题审议：agenda 新修订、议程 disagree、议题票（含 reopen）置位；产出落地清位。它让产出驱动 phase 下「再次 agenda/vote 重开」能真正读回审议中。</param>
public sealed record MeetingProjectionState(MeetingProjectionView View, int AgendaRounds, bool InDeliberation = false)
{
    /// <summary>初始状态。</summary>
    public static MeetingProjectionState Empty { get; } = new(MeetingProjectionView.Empty, 0);
}

/// <summary><c>meeting_vote</c> 的返回值。</summary>
/// <param name="Stance">agree、disagree 或 comment。</param>
/// <param name="Text">用户原话；没有为 null。</param>
/// <param name="Round">本轮轮次，从 1 起。</param>
public sealed record MeetingVoteResult(string Stance, string? Text, int Round);

/// <summary><c>meeting_minutes</c> 的议题讲解摘要参数。</summary>
/// <param name="ItemId">议题 id。</param>
/// <param name="Summary">讲解摘要。</param>
public sealed record MeetingItemSummaryData(string ItemId, string Summary);

/// <summary><c>meeting_handoff</c> 的逐议题改动参数。</summary>
/// <param name="ItemId">议题 id。</param>
/// <param name="Change">要改什么。</param>
public sealed record MeetingItemChangeData(string ItemId, string Change);
