using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Expedition.Definitions;

namespace Longe.Expedition.Logbook;

/// <summary>
/// 远征日志账本与营地 7 个持久化域共用的 <see cref="System.Text.Json"/> 源生成上下文。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ExpeditionLogbookRecord))]
[JsonSerializable(typeof(ExpeditionSessionLedgerRecord))]
[JsonSerializable(typeof(ExpeditionMedalsLedgerRecord))]
[JsonSerializable(typeof(ExpeditionMonthlyBucketContribution))]
[JsonSerializable(typeof(ExpeditionRunSummary))]
[JsonSerializable(typeof(ExpeditionOilBuckets))]
[JsonSerializable(typeof(ExpeditionStrikeCounts))]
[JsonSerializable(typeof(ExpeditionVerdictRecord))]
[JsonSerializable(typeof(ExpeditionAwayAckRecord))]
[JsonSerializable(typeof(ExpeditionLayoutRecord))]
[JsonSerializable(typeof(ExpeditionLayoutRevisionSummary))]
[JsonSerializable(typeof(ExpeditionPlayerRecord))]
[JsonSerializable(typeof(ExpeditionShowPreferences))]
[JsonSerializable(typeof(ExpeditionBlueprintRecord))]
[JsonSerializable(typeof(ExpeditionStoredBlueprintRecord))]
[JsonSerializable(typeof(ExpeditionBlueprintDocument))]
[JsonSerializable(typeof(ExpeditionBlueprintRevisionSnapshot))]
[JsonSerializable(typeof(ExpeditionConstructionProposal))]
[JsonSerializable(typeof(ExpeditionBlueprintSubmitResult))]
[JsonSerializable(typeof(ExpeditionBlueprintValidationResult))]
[JsonSerializable(typeof(ExpeditionBlueprintValidationError))]
[JsonSerializable(typeof(ExpeditionBlueprintTemplateEntry))]
[JsonSerializable(typeof(BuiltinTemplateIndexManifest))]
[JsonSerializable(typeof(BuiltinTemplateIndexItem))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class ExpeditionJsonContext : JsonSerializerContext;
