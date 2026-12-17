using System.Text.Json.Serialization;

namespace Longe.Core;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(EndSeedEventData))]
[JsonSerializable(typeof(SystemMessageEventData))]
[JsonSerializable(typeof(UserMessageEventData))]
[JsonSerializable(typeof(AssistantMessageEventData))]
[JsonSerializable(typeof(RequestHeaderEventData))]
[JsonSerializable(typeof(RequestStartEventData))]
[JsonSerializable(typeof(InboxSplicedEventData))]
[JsonSerializable(typeof(InboxMovedEventData))]
[JsonSerializable(typeof(TurnStartEventData))]
[JsonSerializable(typeof(TurnEndEventData))]
[JsonSerializable(typeof(StepBoundaryEventData))]
[JsonSerializable(typeof(ToolCallEventData))]
[JsonSerializable(typeof(AssistantChunkEventData))]
[JsonSerializable(typeof(RequestFailedEventData))]
[JsonSerializable(typeof(ModelSelectionEventData))]
[JsonSerializable(typeof(RequestContextEventData))]
[JsonSerializable(typeof(ImageOffloadData))]
[JsonSerializable(typeof(ImageOffloadTarget))]
[JsonSerializable(typeof(MessageAttachment))]
[JsonSerializable(typeof(MessageFileAttachment))]
[JsonSerializable(typeof(ToolContentResult))]
[JsonSerializable(typeof(InboxMessageProvenance))]
[JsonSerializable(typeof(InboxAdmission))]
[JsonSerializable(typeof(ToolImplementationIdentity))]
[JsonSerializable(typeof(ToolReplayIdentity))]
[JsonSerializable(typeof(ToolPresentationMetadata))]
[JsonSerializable(typeof(ToolPresentationCard))]
[JsonSerializable(typeof(ToolImagePresentation))]
[JsonSerializable(typeof(ToolFailureInfo))]
[JsonSerializable(typeof(ToolInvocationEvidence))]
[JsonSerializable(typeof(InvocationBoundaryIdentity))]
[JsonSerializable(typeof(DeveloperMessageEventData))]
[JsonSerializable(typeof(ToolSchemaSnapshot))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;
