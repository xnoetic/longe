using System.Text.Json.Serialization;

namespace Longe.Meeting;

/// <summary>
/// 会议事件载荷与投影视图的 camelCase JSON 上下文；照 session 事件先例不拒绝未知字段，
/// 便于 same-version 新增可选字段。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(MeetingAgendaEventData))]
[JsonSerializable(typeof(MeetingVoteEventData))]
[JsonSerializable(typeof(MeetingResolutionEventData))]
[JsonSerializable(typeof(MeetingOutputEventData))]
[JsonSerializable(typeof(MeetingProjectionView))]
[JsonSerializable(typeof(MeetingProjectionState))]
[JsonSerializable(typeof(MeetingVoteResult))]
[JsonSerializable(typeof(MeetingMaterialData))]
[JsonSerializable(typeof(MeetingMaterialData[]))]
[JsonSerializable(typeof(MeetingAgendaItemData))]
[JsonSerializable(typeof(MeetingItemSummaryData[]))]
[JsonSerializable(typeof(MeetingItemChangeData[]))]
[JsonSerializable(typeof(List<MeetingMaterialData>))]
[JsonSerializable(typeof(List<MeetingAgendaItemData>))]
public partial class MeetingJsonContext : JsonSerializerContext;
