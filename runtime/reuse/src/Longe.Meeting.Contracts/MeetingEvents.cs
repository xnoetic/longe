using System.Text.Json.Serialization;
using Longe.Core;

namespace Longe.Meeting;

/// <summary>会议模式会话事件词汇（4 种，均 optional、不进 surface）。</summary>
public static class MeetingEvents
{
    /// <summary>议程登记/修订：revision、title、outputDir、materials、items。</summary>
    public static SessionEventType<MeetingAgendaEventData> Agenda { get; } = new(
        "meeting/agenda", MeetingJsonContext.Default.MeetingAgendaEventData, requiredOnRead: false);

    /// <summary>一轮投票结果：target（agenda 或议题 id）、round、motion、stance、text、callId。</summary>
    public static SessionEventType<MeetingVoteEventData> Vote { get; } = new(
        "meeting/vote", MeetingJsonContext.Default.MeetingVoteEventData, requiredOnRead: false);

    /// <summary>议题决议：itemId、outcome（passed/rejected/deferred）、note。</summary>
    public static SessionEventType<MeetingResolutionEventData> Resolution { get; } = new(
        "meeting/resolution", MeetingJsonContext.Default.MeetingResolutionEventData, requiredOnRead: false);

    /// <summary>产出文件：kind（minutes/revised/handoff）、path、docRef?、text?。</summary>
    public static SessionEventType<MeetingOutputEventData> Output { get; } = new(
        "meeting/output", MeetingJsonContext.Default.MeetingOutputEventData, requiredOnRead: false);

    /// <summary>全部事件描述符。</summary>
    public static readonly IReadOnlyList<SessionEventType> All = [Agenda, Vote, Resolution, Output];
}

/// <summary>会议材料。</summary>
/// <param name="Ref">材料路径（工作区相对）。</param>
/// <param name="Title">材料显示名。</param>
/// <param name="SessionId">可选来源会话 id：写过该材料的 Longe 会话；无关联时省略。</param>
public sealed record MeetingMaterialData(
    string Ref,
    string Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null);

/// <summary>议程议题条目（无 motion——motion 只在投票轮次里）。</summary>
/// <param name="Id">议题 id。</param>
/// <param name="Title">议题标题。</param>
/// <param name="Source">出处（文档 § 章节）。</param>
public sealed record MeetingAgendaItemData(string Id, string Title, string Source);

/// <summary><c>meeting/agenda</c> 载荷。</summary>
/// <param name="Revision">议程修订号，从 1 起。</param>
/// <param name="Title">会议标题。</param>
/// <param name="OutputDir">产出目录（工作区相对，规范化后）。</param>
/// <param name="Materials">会议材料。</param>
/// <param name="Items">全量议题列表。</param>
public sealed record MeetingAgendaEventData(
    int Revision,
    string Title,
    string OutputDir,
    IReadOnlyList<MeetingMaterialData> Materials,
    IReadOnlyList<MeetingAgendaItemData> Items);

/// <summary><c>meeting/vote</c> 载荷。</summary>
/// <param name="Target"><c>agenda</c> 或议题 id。</param>
/// <param name="Round">本轮轮次（target 内部从 1 起）。</param>
/// <param name="Motion">当轮提议原文。</param>
/// <param name="Stance">agree、disagree 或 comment。</param>
/// <param name="Text">用户原话；没有为 null。</param>
/// <param name="CallId">发起投票的工具调用 id。</param>
public sealed record MeetingVoteEventData(
    string Target,
    int Round,
    string Motion,
    string Stance,
    string? Text,
    string CallId);

/// <summary><c>meeting/resolution</c> 载荷。</summary>
/// <param name="ItemId">议题 id。</param>
/// <param name="Outcome">passed、rejected 或 deferred。</param>
/// <param name="Note">决议说明；没有为 null。</param>
public sealed record MeetingResolutionEventData(string ItemId, string Outcome, string? Note);

/// <summary><c>meeting/output</c> 载荷。</summary>
/// <param name="Kind">minutes、revised 或 handoff。</param>
/// <param name="Path">工作区相对路径（<c>/</c> 分隔）。</param>
/// <param name="DocRef">续改提示词对应的材料 ref；其余为 null。</param>
/// <param name="Text">续改提示词正文，与写入的文件逐字相同；其余为 null。</param>
public sealed record MeetingOutputEventData(string Kind, string Path, string? DocRef, string? Text);
