using System.Text.Json.Serialization;

namespace Longe.Metaphysics.Contracts;

/// <summary>首版严格 camelCase JSON 形状；未知字段拒绝，既有字段语义改变需要新的契约版本。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(BirthProfile))]
[JsonSerializable(typeof(CalendarFacts))]
[JsonSerializable(typeof(BaziChart))]
[JsonSerializable(typeof(BaziAnalysis))]
[JsonSerializable(typeof(ZiweiChart))]
[JsonSerializable(typeof(ZiweiCalculation))]
[JsonSerializable(typeof(ExplanationRequest))]
[JsonSerializable(typeof(ModelExplanation))]
[JsonSerializable(typeof(MetaphysicsToolError))]
public partial class MetaphysicsJsonContext : JsonSerializerContext;
