using System.Text;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.References;

// #228, Host R-52, R-53, R-54. Real-time authorization, EffectiveMaxSensitivity watermark gate,
// PROVIDER_STOPPED vs (MISSING) indistinguishability, rearview public-four-column redaction,
// compact <referenced_objects> block builder, and URI-only Journal replay.
// Direct 1-to-1 mirror of formal/Formal/References.lean.

public enum WiringAuthState
{
    Active = 0,
    Revoked = 1,
    StaleGen = 2,
    Unconfirmed = 3
}

public enum ProviderRunState
{
    Running = 0,
    PageClosed = 1,
    WorkerDown = 2
}

public enum ReferenceOutcomeStatus
{
    Missing = 0,
    ProviderStopped = 1,
    Card = 2
}

public sealed record ReferenceAccessContext(
    string CallerProject,
    string CallerSession,
    bool CallerIncognito,
    SensitivityLevel ModelMaxSensitivity,
    SensitivityLevel SessionWatermark,
    bool HasResourceGrant,
    WiringAuthState Wiring,
    ProviderRunState ProviderRun,
    bool IsPageOnlyProvider);

public sealed record ReferenceTargetObject(
    bool Exists,
    string Kind,
    string TargetProject,
    string TargetSession,
    bool TargetIncognito,
    SensitivityLevel Sensitivity,
    string Title = "",
    string Summary = "",
    string NextStepHint = "需要完整正文时请通过 Host 结构化只读 resolve 通道按需获取。",
    IReadOnlyDictionary<string, string>? Fields = null,
    bool HasLocalCorrelation = false);

public sealed record ReferenceResolveOutcome(
    ReferenceOutcomeStatus Status,
    string Code,
    SensitivityLevel? EffectiveSensitivity = null,
    bool PublicOnly = false)
{
    public static readonly ReferenceResolveOutcome Missing =
        new(ReferenceOutcomeStatus.Missing, ReferencePolicy.MissingPlaceholder);

    public static readonly ReferenceResolveOutcome ProviderStopped =
        new(ReferenceOutcomeStatus.ProviderStopped, ReferencePolicy.ProviderStoppedCode);
}

public sealed record ReferenceReplayResult(
    IReadOnlyList<ReferenceResolveOutcome> Outcomes,
    SensitivityLevel Watermark);

public sealed record ReferenceCardEntry(
    string Uri,
    string Kind,
    ReferenceOutcomeStatus Status,
    string RenderedLine,
    bool PublicOnly,
    SensitivityLevel? Sensitivity = null);

public sealed record RenderedReferencesBlock(
    string BlockText,
    SensitivityLevel UpdatedWatermark,
    int CurrentCardCount,
    int PriorCardCount,
    IReadOnlyList<ReferenceCardEntry> Entries);

public sealed record ReferenceResolveRequest(
    string Uri,
    bool Full = false);

public sealed record ReferenceResolveResponse(
    string Status,
    string Code,
    string? Kind = null,
    string? Title = null,
    string? Content = null,
    IReadOnlyDictionary<string, string>? PublicFields = null,
    string? Action = null,
    string? Hint = null,
    bool PublicOnly = false);

public static class ReferencePolicy
{
    public const int MaxCardChars = 600;
    public const int MaxCurrentTurnCards = 24;
    public const int MaxPriorTurnCards = 16;
    public const string MissingPlaceholder = "(MISSING)";
    public const string ProviderStoppedCode = "PROVIDER_STOPPED";
    public const string BlockOpenTag = "<referenced_objects>";
    public const string BlockCloseTag = "</referenced_objects>";
    public const string ProviderStoppedModelNotice =
        "[暂不可用: PROVIDER_STOPPED] 提供方页面未打开，请提示用户打开；严禁猜测或脑补内容。";

    /// <summary>R-53 / R-54. Mirror of <c>Formal.References.scopeAllowed</c>.</summary>
    public static bool ScopeAllowed(ReferenceAccessContext ctx, ReferenceTargetObject obj)
    {
        var sameSession = string.Equals(ctx.CallerSession, obj.TargetSession, StringComparison.Ordinal);
        var sameProject = string.Equals(ctx.CallerProject, obj.TargetProject, StringComparison.Ordinal);
        if (obj.TargetIncognito && !sameSession) return false;
        return obj.Kind switch
        {
            "session" or "message" => ctx.CallerIncognito ? sameSession : sameProject,
            "note" => sameSession,
            "memory" or "file" or "project" => !ctx.CallerIncognito && sameProject,
            "rearview" => true,
            _ => sameProject
        };
    }

    /// <summary>R-52 / R-54. Mirror of <c>Formal.References.isAuthorized</c>.</summary>
    public static bool IsAuthorized(ReferenceAccessContext ctx, ReferenceTargetObject obj) =>
        ctx.Wiring == WiringAuthState.Active && ctx.HasResourceGrant && ScopeAllowed(ctx, obj);

    /// <summary>R-52 / R-53 / R-54. Mirror of <c>Formal.References.resolveRef</c>.
    /// Strictly checks authorization FIRST so unauthorized callers cannot distinguish
    /// nonexistent objects from closed pages or high-sensitivity targets.</summary>
    public static ReferenceResolveOutcome Resolve(ReferenceAccessContext ctx, ReferenceTargetObject obj)
    {
        if (!IsAuthorized(ctx, obj)) return ReferenceResolveOutcome.Missing;
        if (ctx.IsPageOnlyProvider && ctx.ProviderRun == ProviderRunState.PageClosed)
            return ReferenceResolveOutcome.ProviderStopped;
        if (!ctx.IsPageOnlyProvider && ctx.ProviderRun == ProviderRunState.WorkerDown)
            return ReferenceResolveOutcome.ProviderStopped;
        if (!obj.Exists) return ReferenceResolveOutcome.Missing;
        if (!SensitivityPolicy.AllowsEgress(obj.Sensitivity, ctx.ModelMaxSensitivity))
            return ReferenceResolveOutcome.Missing;
        return new ReferenceResolveOutcome(
            ReferenceOutcomeStatus.Card,
            "OK",
            obj.Sensitivity,
            PublicOnly: string.Equals(obj.Kind, "rearview", StringComparison.Ordinal));
    }

    /// <summary>R-53. Mirror of <c>Formal.References.renderCard</c>.</summary>
    public static ReferenceResolveOutcome RenderCardOutcome(ReferenceAccessContext ctx, ReferenceTargetObject obj) =>
        Resolve(ctx, obj);

    /// <summary>R-53. Mirror of <c>Formal.References.nextWatermark</c>.</summary>
    public static SensitivityLevel NextWatermark(SensitivityLevel current, ReferenceResolveOutcome outcome) =>
        outcome.Status == ReferenceOutcomeStatus.Card && outcome.EffectiveSensitivity is { } lvl
            ? SensitivityPolicy.Raise(current, lvl)
            : current;

    /// <summary>R-53. Mirror of <c>Formal.References.replayRefs</c>.
    /// Journal stores URI references only; every subsequent turn re-evaluates live.</summary>
    public static ReferenceReplayResult Replay(
        ReferenceAccessContext ctx,
        IReadOnlyList<ReferenceTargetObject> refs)
    {
        var outcomes = new List<ReferenceResolveOutcome>(refs.Count);
        var watermark = ctx.SessionWatermark;
        foreach (var target in refs)
        {
            var cur = ctx with { SessionWatermark = watermark };
            var outcome = RenderCardOutcome(cur, target);
            outcomes.Add(outcome);
            watermark = NextWatermark(watermark, outcome);
        }
        return new ReferenceReplayResult(outcomes, watermark);
    }

    /// <summary>R-51 / #225. Strip every field outside the four public rearview columns.</summary>
    public static IReadOnlyDictionary<string, string> FilterRearviewPublicFields(
        IReadOnlyDictionary<string, string>? fields)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (fields is null) return result;
        foreach (var key in ReferenceRegistry.RearviewPublicFields)
        {
            if (fields.TryGetValue(key, out var val) && val is not null)
                result[key] = val;
        }
        return result;
    }

    /// <summary>Surrogate-safe clipping measured in Unicode scalar values (runes).</summary>
    public static string ClipRunes(string? text, int maxRunes)
    {
        if (string.IsNullOrEmpty(text) || maxRunes <= 0) return "";
        var sb = new StringBuilder();
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (count >= maxRunes) break;
            sb.Append(rune.ToString());
            count++;
        }
        return sb.ToString();
    }

    /// <summary>R-51 / R-53 / R-54. Build the non-authoritative <c>&lt;referenced_objects&gt;</c>
    /// block placed before the current user message (never mutating System Prompt).</summary>
    public static RenderedReferencesBlock BuildReferencedObjectsBlock(
        ReferenceAccessContext ctx,
        IReadOnlyList<string> currentTurnUris,
        IReadOnlyList<string> priorTurnUris,
        Func<ParsedReference, (ReferenceAccessContext Context, ReferenceTargetObject Target)?> resolver,
        ReferenceRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(currentTurnUris);
        ArgumentNullException.ThrowIfNull(priorTurnUris);
        ArgumentNullException.ThrowIfNull(resolver);

        var reg = registry ?? ReferenceRegistry.Default;
        var watermark = ctx.SessionWatermark;
        var entries = new List<ReferenceCardEntry>();
        var currentSeen = new HashSet<string>(StringComparer.Ordinal);
        var currentSelected = new List<string>();
        foreach (var uri in currentTurnUris)
        {
            if (currentSelected.Count >= MaxCurrentTurnCards) break;
            if (currentSeen.Add(uri)) currentSelected.Add(uri);
        }

        var priorSeen = new HashSet<string>(currentSeen, StringComparer.Ordinal);
        var priorSelected = new List<string>();
        foreach (var uri in priorTurnUris)
        {
            if (priorSelected.Count >= MaxPriorTurnCards) break;
            if (priorSeen.Add(uri)) priorSelected.Add(uri);
        }

        void AppendCard(string uri, bool compactPrior)
        {
            var parsed = ReferenceParser.ParseUri(uri, reg);
            if (!parsed.Ok || parsed.Reference is null)
            {
                entries.Add(new(uri, "unknown", ReferenceOutcomeStatus.Missing, $"- {MissingPlaceholder}", false));
                return;
            }
            var resolved = resolver(parsed.Reference);
            if (resolved is null)
            {
                entries.Add(new(uri, parsed.Reference.Kind, ReferenceOutcomeStatus.Missing, $"- {MissingPlaceholder}", false));
                return;
            }
            var effectiveCtx = resolved.Value.Context with { SessionWatermark = watermark };
            var target = resolved.Value.Target;
            var outcome = RenderCardOutcome(effectiveCtx, target);

            if (outcome.Status == ReferenceOutcomeStatus.Missing)
            {
                entries.Add(new(uri, parsed.Reference.Kind, ReferenceOutcomeStatus.Missing, $"- {MissingPlaceholder}", false));
                return;
            }

            if (outcome.Status == ReferenceOutcomeStatus.ProviderStopped)
            {
                entries.Add(new(uri, parsed.Reference.Kind, ReferenceOutcomeStatus.ProviderStopped,
                    $"- {ProviderStoppedModelNotice}", false));
                return;
            }

            watermark = NextWatermark(watermark, outcome);
            var isPublicOnly = outcome.PublicOnly;
            string line;
            if (isPublicOnly)
            {
                var publicFields = FilterRearviewPublicFields(target.Fields);
                var pairs = ReferenceRegistry.RearviewPublicFields
                    .Where(publicFields.ContainsKey)
                    .Select(k => $"{k}={publicFields[k]}");
                var body = string.Join(" ", pairs);
                line = FormatBoundedCard(parsed.Reference.Kind, uri, "足迹", body, "仅含公开四列（不含本地关联列）", compactPrior);
            }
            else
            {
                line = FormatBoundedCard(parsed.Reference.Kind, uri, target.Title, target.Summary, target.NextStepHint, compactPrior);
            }

            entries.Add(new(uri, parsed.Reference.Kind, ReferenceOutcomeStatus.Card, line, isPublicOnly, outcome.EffectiveSensitivity));
        }

        foreach (var uri in currentSelected) AppendCard(uri, compactPrior: false);
        foreach (var uri in priorSelected) AppendCard(uri, compactPrior: true);

        if (entries.Count == 0)
            return new("", watermark, 0, 0, entries);

        var sb = new StringBuilder();
        sb.AppendLine(BlockOpenTag);
        sb.AppendLine("以下仅为只读指针卡片（不授予任何权限，如需完整正文请经 Host 结构化 resolve 通道读取）：");
        foreach (var entry in entries)
            sb.AppendLine(entry.RenderedLine);
        sb.Append(BlockCloseTag);
        return new(sb.ToString(), watermark, currentSelected.Count, priorSelected.Count, entries);
    }

    private static string FormatBoundedCard(
        string kind,
        string uri,
        string title,
        string summary,
        string hint,
        bool compactPrior)
    {
        var cleanTitle = SanitizeInline(title, 64);
        var cleanSummary = SanitizeInline(summary, compactPrior ? 160 : 420);
        var cleanHint = compactPrior ? "" : SanitizeInline(hint, 96);
        var prefix = $"- [{kind}] {uri} {cleanTitle}";
        var raw = compactPrior
            ? (cleanSummary.Length == 0 ? prefix : $"{prefix} | {cleanSummary}")
            : (cleanSummary.Length == 0 ? $"{prefix} | {cleanHint}" : $"{prefix} | {cleanSummary} | 下一步: {cleanHint}");
        return ClipRunes(raw, MaxCardChars);
    }

    private static string SanitizeInline(string? value, int maxRunes)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var normalized = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Trim();
        return ClipRunes(normalized, maxRunes);
    }

    /// <summary>R-52 / R-54. Build structured read-only resolve response with zero existence leakage.</summary>
    public static ReferenceResolveResponse ToResponse(
        ParsedReference reference,
        ReferenceAccessContext ctx,
        ReferenceTargetObject target,
        bool full = false)
    {
        var outcome = Resolve(ctx, target);
        return outcome.Status switch
        {
            ReferenceOutcomeStatus.Missing => new("missing", MissingPlaceholder),
            ReferenceOutcomeStatus.ProviderStopped => new(
                "providerStopped",
                ProviderStoppedCode,
                Action: "open",
                Hint: "提供方页面未打开，请打开后重试；严禁脑补内容。"),
            _ when outcome.PublicOnly => new(
                "card",
                "OK",
                Kind: reference.Kind,
                Title: "足迹",
                PublicFields: FilterRearviewPublicFields(target.Fields),
                PublicOnly: true),
            _ => new(
                "card",
                "OK",
                Kind: reference.Kind,
                Title: ClipRunes(target.Title, 128),
                Content: full ? target.Summary : ClipRunes(target.Summary, MaxCardChars),
                PublicOnly: false)
        };
    }
}
