using System.Collections.Frozen;
using System.Text.Json;

namespace Longe.Agent.Core.AgUi;

// M17 (#405) — Worker R-18, Workbench R-70, S-104, T-129, A-26 (aligned with PR #394).
// Written contract for delivering complete, validated Baici (Longe UI) cards over AG-UI 1.0 `ACTIVITY_SNAPSHOT`
// (`activityType = "longe.baici.v1"`) ONLY from trusted Longe sources on completed answers.
// Never replaces desktop built-in `draw_ui`; never renders partial/untrusted/unknown-component cards;
// never syncs local form fields into shared AG-UI `state` or `context`.

public sealed record AgUiBaiciValidationResult(
    bool Valid,
    string? RejectionCode,
    string? RejectionReason,
    string? SurfaceId = null,
    string? CatalogId = null,
    int ComponentCount = 0);

public sealed record AgUiBaiciDraftProposalResult(
    bool Accepted,
    string? DraftText,
    string? StatusMessage,
    string? RejectionCode = null);

public static class AgUiBaiciContract
{
    public const string ActivityType = AgUiProtocolConstants.BaiciCardActivityType; // "longe.baici.v1"
    public const string ContractVersion = "1.0";
    public const string PinnedCatalogCommit = "992aaaf6b4542a2bcf3d6b24891e268548a151b3";
    public const string CanonicalCatalogId = "https://longe.io/ui/baici/1.0";
    public const string UpstreamCatalogId = "https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json";
    public const int MaxPayloadBytes = 32 * 1024;

    /// <summary>Exact 27-component allowlist from xnoetic/longe-ui@992aaaf (aligned with PR #394).</summary>
    public static readonly IReadOnlySet<string> AllowedComponents = new[]
    {
        "Column", "Row", "Grid", "Card", "Tabs", "Divider",
        "Text", "Tag", "Notice", "Fields", "Stat", "Progress", "Share",
        "Table", "BarChart", "LineChart", "Steps", "Timeline",
        "TextField", "NumberField", "DateField", "Select", "Choice", "Switch", "Slider", "Checklist",
        "Button"
    }.ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> AllowedCatalogIds = new[]
    {
        CanonicalCatalogId,
        UpstreamCatalogId
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> ForbiddenActionKeys = new[]
    {
        "url", "href", "fetch", "api", "endpoint", "tool", "toolCall", "command", "approval", "decisionId", "script", "onClick"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Validates the `content` object of an AG-UI `ACTIVITY_SNAPSHOT` (`activityType = "longe.baici.v1"`).
    /// Supports both the canonical Longe Worker envelope (`{ catalogId, catalogCommit, surface, fallbackText }`)
    /// and a bare A2UI 1.0 surface payload (`{ version, createSurface }`) from a trusted Longe source.
    /// </summary>
    public static AgUiBaiciValidationResult ValidateActivityContent(
        bool sourceTrusted,
        bool isCompletedTurn,
        string? contentJson,
        bool isDelta = false)
    {
        if (!sourceTrusted)
            return new(false, "BAICI_UNTRUSTED_SOURCE", "非受信来源自称白瓷卡片，已退回纯文字显示（R-18、R-70）。");

        if (!isCompletedTurn)
            return new(false, "BAICI_INCOMPLETE_TURN", "仅在回答完成时才渲染白瓷完整卡片，半成品消息不挂载（R-18、R-70）。");

        if (isDelta)
            return new(false, "BAICI_DELTA_FORBIDDEN", "白瓷卡片仅允许随 ACTIVITY_SNAPSHOT 整张交付，不接受局部补丁（R-18）。");

        if (string.IsNullOrWhiteSpace(contentJson))
            return new(false, "BAICI_EMPTY_PAYLOAD", "白瓷卡片载荷为空。");

        if (System.Text.Encoding.UTF8.GetByteCount(contentJson) > MaxPayloadBytes * 2)
            return new(false, "BAICI_PAYLOAD_TOO_LARGE", "白瓷活动载荷超过大小上限。");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(contentJson);
        }
        catch (JsonException)
        {
            return new(false, "BAICI_INVALID_JSON", "白瓷卡片 JSON 格式非法。");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(false, "BAICI_NOT_OBJECT", "白瓷卡片根元素必须为对象。");

            if (!root.TryGetProperty("surface", out var surfaceEl))
                return ValidateCard(sourceTrusted, isCompletedTurn, contentJson, isDelta);

            if (!root.TryGetProperty("catalogCommit", out var commitEl) || commitEl.ValueKind != JsonValueKind.String ||
                !string.Equals(commitEl.GetString(), PinnedCatalogCommit, StringComparison.Ordinal))
            {
                return new(false, "BAICI_UNPINNED_COMMIT", "白瓷活动包声明的 catalogCommit 与锁定基线不一致。");
            }

            if (!root.TryGetProperty("catalogId", out var catEl) || catEl.ValueKind != JsonValueKind.String ||
                !AllowedCatalogIds.Contains(catEl.GetString()!))
            {
                return new(false, "BAICI_WRONG_CATALOG", "白瓷活动包声明的目录标识不在锁定白名单内。");
            }

            if (!root.TryGetProperty("fallbackText", out var fbEl) || fbEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(fbEl.GetString()))
            {
                return new(false, "BAICI_MISSING_FALLBACK_TEXT", "白瓷活动包必须附带独立可读的纯文字回退（R-18、R-70）。");
            }

            if (surfaceEl.ValueKind != JsonValueKind.Object)
                return new(false, "BAICI_MISSING_SURFACE", "白瓷活动包缺少完整的 surface 对象。");

            var inner = ValidateCard(sourceTrusted, isCompletedTurn, surfaceEl.GetRawText(), isDelta, declaredCommit: commitEl.GetString());
            if (!inner.Valid)
                return inner;

            if (!string.Equals(inner.CatalogId, catEl.GetString(), StringComparison.Ordinal))
                return new(false, "BAICI_CATALOG_MISMATCH", "白瓷活动包外层与内层目录标识不一致。");

            return inner;
        }
    }

    /// <summary>
    /// Validates a complete Baici card snapshot for AG-UI 1.0 delivery or Workbench rendering (R-18, R-70).
    /// Fails closed on untrusted sources, incomplete turns, partial patches, wrong catalog/commit,
    /// oversize payloads, missing/unknown components, or unsafe button actions.
    /// </summary>
    public static AgUiBaiciValidationResult ValidateCard(
        bool sourceTrusted,
        bool isCompletedTurn,
        string? cardJson,
        bool isDelta = false,
        string? declaredCommit = null)
    {
        if (!sourceTrusted)
            return new(false, "BAICI_UNTRUSTED_SOURCE", "非受信来源自称白瓷卡片，已退回纯文字显示（R-18、R-70）。");

        if (!isCompletedTurn)
            return new(false, "BAICI_INCOMPLETE_TURN", "仅在回答完成时才渲染白瓷完整卡片，半成品消息不挂载（R-18、R-70）。");

        if (isDelta)
            return new(false, "BAICI_DELTA_FORBIDDEN", "白瓷卡片仅允许随 ACTIVITY_SNAPSHOT 整张交付，不接受局部补丁（R-18）。");

        if (string.IsNullOrWhiteSpace(cardJson))
            return new(false, "BAICI_EMPTY_PAYLOAD", "白瓷卡片载荷为空。");

        if (System.Text.Encoding.UTF8.GetByteCount(cardJson) > MaxPayloadBytes)
            return new(false, "BAICI_PAYLOAD_TOO_LARGE", $"白瓷卡片超过 {MaxPayloadBytes} 字节上限。");

        if (!string.IsNullOrWhiteSpace(declaredCommit) &&
            !string.Equals(declaredCommit.Trim(), PinnedCatalogCommit, StringComparison.Ordinal))
        {
            return new(false, "BAICI_UNPINNED_COMMIT", $"白瓷目录提交号 `{declaredCommit}` 与锁定基线不一致。");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(cardJson);
        }
        catch (JsonException)
        {
            return new(false, "BAICI_INVALID_JSON", "白瓷卡片 JSON 格式非法。");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(false, "BAICI_NOT_OBJECT", "白瓷卡片根元素必须为对象。");

            if (!root.TryGetProperty("version", out var verEl) || verEl.ValueKind != JsonValueKind.String ||
                !string.Equals(verEl.GetString(), ContractVersion, StringComparison.Ordinal))
            {
                return new(false, "BAICI_UNSUPPORTED_VERSION", "白瓷卡片版本必须为 1.0。");
            }

            if (root.TryGetProperty("catalogCommit", out var commitEl) &&
                (commitEl.ValueKind != JsonValueKind.String || commitEl.GetString() != PinnedCatalogCommit))
            {
                return new(false, "BAICI_UNPINNED_COMMIT", "白瓷卡片声明的 catalogCommit 与锁定基线不一致。");
            }

            if (!root.TryGetProperty("createSurface", out var surface) || surface.ValueKind != JsonValueKind.Object)
                return new(false, "BAICI_MISSING_SURFACE", "白瓷卡片缺少完整 createSurface 定义。");

            if (!surface.TryGetProperty("catalogId", out var catEl) || catEl.ValueKind != JsonValueKind.String ||
                !AllowedCatalogIds.Contains(catEl.GetString()!))
            {
                return new(false, "BAICI_WRONG_CATALOG", "白瓷卡片目录标识不在锁定白名单内。");
            }

            var catalogId = catEl.GetString()!;
            var surfaceId = surface.TryGetProperty("surfaceId", out var sidEl) && sidEl.ValueKind == JsonValueKind.String
                ? sidEl.GetString()
                : null;

            if (!surface.TryGetProperty("components", out var comps) || comps.ValueKind != JsonValueKind.Array || comps.GetArrayLength() == 0)
                return new(false, "BAICI_EMPTY_COMPONENTS", "白瓷卡片缺少组件列表。");

            var count = 0;
            foreach (var comp in comps.EnumerateArray())
            {
                count++;
                if (comp.ValueKind != JsonValueKind.Object)
                    return new(false, "BAICI_INVALID_COMPONENT", "组件项必须为对象。");
                if (!comp.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idEl.GetString()))
                    return new(false, "BAICI_MISSING_COMPONENT_ID", "组件缺少 id。");
                if (!comp.TryGetProperty("component", out var typeEl) || typeEl.ValueKind != JsonValueKind.String ||
                    !AllowedComponents.Contains(typeEl.GetString()!))
                {
                    return new(false, "BAICI_UNKNOWN_COMPONENT", $"未知或未获准的白瓷组件：`{(typeEl.ValueKind == JsonValueKind.String ? typeEl.GetString() : "<non-string>")}`。");
                }

                // Button actions may ONLY produce a visible `event.userMessage` draft — never URLs, APIs, tools, or approvals!
                if (string.Equals(typeEl.GetString(), "Button", StringComparison.Ordinal) &&
                    comp.TryGetProperty("action", out var actionEl))
                {
                    if (!ValidateSafeButtonAction(actionEl))
                        return new(false, "BAICI_UNSAFE_BUTTON_ACTION", "按钮动作仅允许生成可见草稿 userMessage，不得携带外链、工具或批准（R-70）。");
                }
            }

            // R-18: use the same complete shape, reference, binding and expression checks
            // as the desktop renderer. The catalog is embedded and never resolved via HTTP.
            if (!GeneratedUiValidator.TryValidate(root, out _, out var issue))
                return new(false, "BAICI_INVALID_SURFACE", issue);
            return new(true, null, null, surfaceId, catalogId, count);
        }
    }

    /// <summary>
    /// R-70 / A-26: Local draft-only proposal gate matching PR #394 (`generated-ui.js`).
    /// Clicking a Baici button ONLY puts visible editable text into an empty (or previously Baici-proposed)
    /// composer; NEVER overwrites user-typed draft, NEVER auto-sends, NEVER executes tools or approvals.
    /// </summary>
    public static AgUiBaiciDraftProposalResult TryProposeLocalDraft(
        string? proposedUserMessage,
        string? currentComposerText,
        bool currentDraftOwnedByBaiciCard,
        int pendingAttachmentCount,
        bool isLiveMatchingSession,
        bool sessionBusyOrReadOnly,
        bool isReplayOrCancelled)
    {
        if (!isLiveMatchingSession || isReplayOrCancelled)
            return new(false, null, "会话已切换、已取消或处于回放态，未改动草稿。", "BAICI_INACTIVE_SESSION");

        if (sessionBusyOrReadOnly)
            return new(false, null, "现在无法填写草稿，请稍后再试。", "BAICI_SESSION_BUSY");

        if (string.IsNullOrWhiteSpace(proposedUserMessage) ||
            proposedUserMessage.Length > 4096 ||
            proposedUserMessage.Contains('\0'))
        {
            return new(false, null, "这段话无法放入输入框。", "BAICI_INVALID_DRAFT_TEXT");
        }

        if (pendingAttachmentCount > 0)
            return new(false, null, "请先处理输入框里的草稿与附件。", "BAICI_DRAFT_HAS_ATTACHMENTS");

        if (!string.IsNullOrEmpty(currentComposerText) && !currentDraftOwnedByBaiciCard)
            return new(false, null, "请先处理输入框里的草稿。", "BAICI_EXISTING_USER_DRAFT");

        return new(true, proposedUserMessage, "已放入输入框，尚未发送。");
    }

    /// <summary>
    /// R-18 / A-26: Checks whether any local unsent form field value leaked into an outbound payload, log, or DB row.
    /// </summary>
    public static IReadOnlyList<string> FindLeakedFormFields(
        string serializedPayload,
        IReadOnlyDictionary<string, string> unsentLocalFormFields)
    {
        if (string.IsNullOrEmpty(serializedPayload) || unsentLocalFormFields.Count == 0)
            return [];

        var leaked = new List<string>();
        foreach (var (field, value) in unsentLocalFormFields)
        {
            if (!string.IsNullOrEmpty(value) && serializedPayload.Contains(value, StringComparison.Ordinal))
                leaked.Add(field);
        }
        return leaked;
    }

    private static bool ValidateSafeButtonAction(JsonElement actionEl)
    {
        if (actionEl.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var prop in actionEl.EnumerateObject())
        {
            if (ForbiddenActionKeys.Contains(prop.Name))
                return false;
        }

        if (!actionEl.TryGetProperty("event", out var evEl) || evEl.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var prop in evEl.EnumerateObject())
        {
            if (ForbiddenActionKeys.Contains(prop.Name))
                return false;
        }

        if (!evEl.TryGetProperty("userMessage", out var msgEl))
            return false;

        return msgEl.ValueKind is JsonValueKind.String or JsonValueKind.Object;
    }
}
