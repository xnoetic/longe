using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.Memory;

namespace Longe.Agent.Core;

internal sealed record CandidateSourceRefs(string SessionId, IReadOnlyList<long> SourceSeqs,
    string SourceOriginKind, string? ExternalOriginWarning);
internal sealed record TurnAcceptedPayload(string UserText, string ModelAlias, int SkippedHighSensitivityMemories);
internal sealed record CardRejectedPayload(string CardId, string? Reason);
internal sealed record CardApprovedPayload(string CardId, string ToolName, string TargetRef, string? ExpectedVersion, string IdempotencyKey);
internal sealed record CardReissuedPayload(string OldCardId, string NewCardId, string? LatestVersion);
internal sealed record InterviewAnswerPayload(string InterviewId, string AnswerText);
internal sealed record ColdReviewPayload(string ReviewerModelAlias, string? Watermark, string ReviewText);
internal sealed record CodeOnlyPayload(string Code);
internal sealed record TextOnlyPayload(string Text);
internal sealed record UsagePayload(int InputTokens, int OutputTokens);
internal sealed record InterviewRequestedPayload(string InterviewId, int QuestionCount);
internal sealed record CardRequestedPayload(string CardId, string ToolName, string TargetRef, string? ExpectedVersion, string PayloadSha256);
internal sealed record ToolSelfHealPayload(string CallId, string ToolName, string ErrorCode, string EffectiveSensitivity);
internal sealed record ToolResultPayload(string CallId, string ToolName, bool Succeeded, string? ErrorCode, string EffectiveSensitivity);
internal sealed record ReasonPayload(string Reason);
internal sealed record ErrorPayload(string ErrorCode, string ErrorMessage);
internal sealed record WriteOutcomePayload(
    string CardId, string ToolName, string TargetRef, string IdempotencyKey,
    string Outcome, string? ErrorCode, string? EffectiveSensitivity);
internal sealed record TaskIdPayload(AgentPartitionKey Partition, string SessionId, string RequestId, long At);
internal sealed record ReviewTaskIdPayload(AgentPartitionKey Partition, string SessionId, string ReviewerModelAlias, long At);
internal sealed record InterviewIdPayload(string SessionId, string TaskId, string CallId, IReadOnlyList<CoreInterviewQuestion> Questions);
internal sealed record RequestFingerprintPayload(
    AgentPartitionKey Partition, string SessionId, string RequestId, string UserText, string ModelAlias,
    long? SubmittedSkillCatalogRevision, string? SubmittedSkillCatalogDigest, IReadOnlyList<string> SelectedSkills);
internal sealed record SessionHashPayload(
    int V, string SessionId, long Seq, string PrevHash, string Kind, string PayloadJson, string? RequestId, string? TaskId);
internal sealed record SkillDigestItem(string Id, string Version, SkillTriggerMode TriggerMode, string ContentSha256);
internal sealed record SkillCatalogDigestPayload(long Revision, SkillDigestItem[] Skills);
internal sealed record ToolIdempotencyPayload(string SessionId, string TaskId, string ToolCallId, string ToolName, string PayloadSha256);
internal sealed record ToolRetryIdempotencyPayload(string SessionId, string TaskId, string ToolCallId, string ToolName, string PayloadSha256, string Version);
internal sealed record CardIdPayload(string SessionId, string TaskId, string ToolCallId, string ToolName, string TargetRef, string? ExpectedVersion, string PayloadSha256, string IdempotencyKey);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    NumberHandling = JsonNumberHandling.Strict,
    RespectRequiredConstructorParameters = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OriginAnchorMetadata))]
[JsonSerializable(typeof(CandidateSourceRefs))]
[JsonSerializable(typeof(IReadOnlyList<MemorySnapshotRef>), TypeInfoPropertyName = "SnapshotRefs")]
[JsonSerializable(typeof(List<MemorySnapshotRef>), TypeInfoPropertyName = "MutableSnapshotRefs")]
[JsonSerializable(typeof(CoreTurnResult))]
[JsonSerializable(typeof(List<CoreInterviewQuestion>))]
[JsonSerializable(typeof(TurnAcceptedPayload))]
[JsonSerializable(typeof(CardRejectedPayload))]
[JsonSerializable(typeof(CardApprovedPayload))]
[JsonSerializable(typeof(CardReissuedPayload))]
[JsonSerializable(typeof(InterviewAnswerPayload))]
[JsonSerializable(typeof(ColdReviewPayload))]
[JsonSerializable(typeof(CodeOnlyPayload))]
[JsonSerializable(typeof(TextOnlyPayload))]
[JsonSerializable(typeof(UsagePayload))]
[JsonSerializable(typeof(InterviewRequestedPayload))]
[JsonSerializable(typeof(CardRequestedPayload))]
[JsonSerializable(typeof(ToolSelfHealPayload))]
[JsonSerializable(typeof(ToolResultPayload))]
[JsonSerializable(typeof(ReasonPayload))]
[JsonSerializable(typeof(ErrorPayload))]
[JsonSerializable(typeof(WriteOutcomePayload))]
[JsonSerializable(typeof(TaskIdPayload))]
[JsonSerializable(typeof(ReviewTaskIdPayload))]
[JsonSerializable(typeof(InterviewIdPayload))]
[JsonSerializable(typeof(RequestFingerprintPayload))]
[JsonSerializable(typeof(SessionHashPayload))]
[JsonSerializable(typeof(SkillCatalogDigestPayload))]
[JsonSerializable(typeof(ToolIdempotencyPayload))]
[JsonSerializable(typeof(ToolRetryIdempotencyPayload))]
[JsonSerializable(typeof(CardIdPayload))]
[JsonSerializable(typeof(Longe.Agent.DependencyTable))]
[JsonSerializable(typeof(Longe.Agent.HarnessTable))]
internal sealed partial class AgentCoreJsonContext : JsonSerializerContext
{
    // Persisted M11 data can contain extra fields from compatible producers. Keep the
    // data reader separate from the strict RPC decoder, including the camel-case enum contract.
    internal static readonly AgentCoreJsonContext Stored = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        MaxDepth = 24,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    private static AgentCoreJsonContext? strictInstance;

    internal static AgentCoreJsonContext Strict => strictInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        MaxDepth = 24,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
