using System.Collections.Immutable;
using System.Text.Json;
using Longe.Metaphysics.Contracts;

namespace LongePlugins.BaziAnalysis;

/// <summary>可选模型边界：严格 JSON、证据引用、时限与 exact provider generation；不回退到模板。</summary>
public sealed class ExplanationService(Func<IMetaphysicsExplanationProvider?> current, TimeSpan? timeout = null)
    : IMetaphysicsExplanationService, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>固定模型约束；任何 provider 适配都必须发送，不接受用户覆盖。</summary>
    public const string SystemInstruction = """
        你仅把提供的确定性事实整理成传统文化/娱乐性说明，不计算或补全命盘，不添加未经提供的事实。
        不预测疾病、法律结果、财富、投资、婚姻、流年或吉凶，不说保证、必然或确定命运。
        unknown/不完整必须保留；日主支持比例不是完整旺衰，月令候选不是格局结论。
        输入仅含规则、事实、证据与语言；不得索要、猜测或输出出生日期、时间、地点、姓名。
        严格输出 JSON：{"paragraphs":[{"text":"说明","evidenceIds":["实际存在且支持本段的证据ID"]}]}。
        每段必须引用输入 facts 使用的证据ID；最多8段，每段1200字以内。不使用Markdown代码围栏。
        如拒绝解释，仅返回 {"refused":true}。段落是模型解释，不是新的规则事实。
        """;

    /// <inheritdoc />
    public async ValueTask<ModelExplanation> ExplainAsync(Longe.Metaphysics.Contracts.BaziAnalysis analysis, string language, CancellationToken cancellation = default)
    {
        if (_lifetime.IsCancellationRequested) return Failure(ExplanationStatus.Cancelled);
        if (language is not ("zh" or "en")) return Failure(ExplanationStatus.Malformed);
        var provider = current();
        if (provider is null) return Failure(ExplanationStatus.Unavailable);
        if (analysis.Metadata.Status == CalculationStatus.Invalid || analysis.Facts.IsEmpty)
            return Failure(ExplanationStatus.Unverified);
        var generation = provider.Generation;
        var permitted = analysis.Facts.SelectMany(fact => fact.EvidenceIds).ToHashSet(StringComparer.Ordinal);
        var evidence = analysis.Metadata.RuleEvidence.Where(item => permitted.Contains(item.Id)).ToImmutableArray();
        if (!permitted.SetEquals(evidence.Select(item => item.Id))) return Failure(ExplanationStatus.Unverified);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime.Token);
        try
        {
            var request = new ExplanationRequest(analysis.Metadata.Rules, analysis.Facts, evidence, language);
            var raw = await provider.ExplainAsync(request, linked.Token).AsTask()
                .WaitAsync(timeout ?? TimeSpan.FromSeconds(20), linked.Token).ConfigureAwait(false);
            if (!ReferenceEquals(provider, current()) || provider.Generation != generation)
                return Failure(ExplanationStatus.ProviderChanged);
            if (raw.Length > 32_768) return Failure(ExplanationStatus.Malformed);
            using var json = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 8 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1)
                return Failure(ExplanationStatus.Malformed);
            if (root.TryGetProperty("refused", out var refused) && refused.ValueKind == JsonValueKind.True)
                return Failure(ExplanationStatus.Refused);
            if (!root.TryGetProperty("paragraphs", out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 8)
                return Failure(ExplanationStatus.Malformed);
            var paragraphs = ImmutableArray.CreateBuilder<ExplanationParagraph>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 2
                    || !item.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String || text.GetString() is not { Length: > 0 and <= 1200 } content
                    || !item.TryGetProperty("evidenceIds", out var ids) || ids.ValueKind != JsonValueKind.Array)
                    return Failure(ExplanationStatus.Malformed);
                if (ids.GetArrayLength() is < 1 or > 12) return Failure(ExplanationStatus.Unverified);
                var references = ImmutableArray.CreateBuilder<string>();
                foreach (var id in ids.EnumerateArray())
                {
                    if (id.ValueKind != JsonValueKind.String || id.GetString() is not { } value || !permitted.Contains(value))
                        return Failure(ExplanationStatus.Unverified);
                    references.Add(value);
                }
                paragraphs.Add(new(content, references.ToImmutable()));
            }
            return new(ExplanationStatus.Available, paragraphs.ToImmutable(), null);
        }
        catch (TimeoutException) { return Failure(ExplanationStatus.TimedOut); }
        catch (OperationCanceledException) { return Failure(ExplanationStatus.Cancelled); }
        catch (JsonException) { return Failure(ExplanationStatus.Malformed); }
        catch (Exception) { return Failure(ExplanationStatus.Unavailable); }
        finally { await linked.CancelAsync().ConfigureAwait(false); }
    }

    private static ModelExplanation Failure(ExplanationStatus status) => new(status, [], status switch
    {
        ExplanationStatus.Unavailable => "模型不可用；规则事实不受影响。",
        ExplanationStatus.TimedOut => "解释超时，请稍后重试。",
        ExplanationStatus.Refused => "模型拒绝解释；未生成替代断语。",
        ExplanationStatus.Unverified => "无法验证：解释缺少有效规则证据。",
        ExplanationStatus.ProviderChanged => "模型提供方已变化，请重新请求。",
        ExplanationStatus.Cancelled => "解释已取消。",
        _ => "模型输出格式无效；规则事实仍保留。",
    });

    /// <inheritdoc />
    public void Dispose() => _lifetime.Cancel();
}
