using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>
/// 上游 <c>ContextForm</c>：producer-owned message source 的可选内容形态
/// （dsh <c>packages/llm/llm/src/message.ts</c> 的六值 union）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ContextForm>))]
public enum ContextForm
{
    /// <summary>直接进模型可见上下文的可执行指令。</summary>
    [JsonStringEnumMemberName("instructions")]
    Instructions,

    /// <summary>一组完整或增量枚举条目。</summary>
    [JsonStringEnumMemberName("catalog")]
    Catalog,

    /// <summary>带命名 section 的瞬时状态快照。</summary>
    [JsonStringEnumMemberName("snapshot")]
    Snapshot,

    /// <summary>一句有界的可读提示。</summary>
    [JsonStringEnumMemberName("notice")]
    Notice,

    /// <summary>原样搬运的另一来源消息。</summary>
    [JsonStringEnumMemberName("relay")]
    Relay,

    /// <summary>召回的既有内容。</summary>
    [JsonStringEnumMemberName("recall")]
    Recall,
}

/// <summary>上游 <c>ContextSnapshotSection</c>：snapshot source 的一个命名小节。</summary>
public sealed record ContextSnapshotSection
{
    /// <summary>创建一个小节。</summary>
    /// <param name="name">贡献者 subsystem 名。</param>
    /// <param name="text">小节文本。</param>
    public ContextSnapshotSection(string name, string text)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(text);
        Name = name;
        Text = text;
    }

    /// <summary>贡献者 subsystem 名。</summary>
    public string Name { get; }

    /// <summary>小节文本。</summary>
    public string Text { get; }
}

/// <summary>
/// durable <c>user/message</c> 与 <c>agent/inbox/spliced.inserted[]</c> 的 producer
/// attribution（上游 V4 <c>MessageSource</c>）。source 是一个以 <c>kind</c> 为
/// discriminator 的 JSON 对象：已注册 producer 使用其声明 kind，未注册 kind
/// 及其余字段逐 code-unit 原样保留并回放；retired 的 <c>plugin</c> 值在读写两侧
/// 一律拒绝。
/// </summary>
[JsonConverter(typeof(InboxMessageSourceJsonConverter))]
public sealed class InboxMessageSource : IEquatable<InboxMessageSource>
{
    /// <summary>真实用户提交的消息。</summary>
    public const string User = "user";

    /// <summary>宿主编排器注入的 prompt。</summary>
    public const string Host = "host";

    /// <summary>goal round 驱动提交的消息。</summary>
    public const string Goal = "goal";

    /// <summary>webhook 投递产生的消息。</summary>
    public const string Webhook = "webhook";

    /// <summary>agent-teams 同伴消息。</summary>
    public const string TeamMessage = "team-message";

    /// <summary>结算 child 回报。</summary>
    public const string SubagentSettled = "subagent-settled";

    /// <summary>直接的 agent→agent 消息。</summary>
    public const string AgentMessage = "agent-message";

    /// <summary>对 continued 提问的迟到答复（userQuestions.answer 唯一 producer；{kind,callId,outcome:'answered'}）。</summary>
    public const string UserQuestionReply = "user-question-reply";

    /// <summary><c>system/message</c> wire 节点的固定来源。</summary>
    public const string SystemPrompt = "system-prompt";

    /// <summary>会话工作目录变更通知。</summary>
    public const string WorkingDirectory = "working-directory";

    /// <summary>
    /// 请求准入时追加的动态运行时上下文快照（上游 <c>runtime-context</c>，无 inbox occurrence）。
    /// 与 <c>time-context</c> 一样只是宿主上下文，不是任何投递者的消息，消费方不得把它当成来源授权。
    /// </summary>
    public const string RuntimeContext = "runtime-context";

    /// <summary>上游 <c>CONTEXT_SUMMARY_MAX_CHARS</c>：notice summary 的 code-point 上限。</summary>
    public const int ContextSummaryMaxChars = 120;

    private const string Plugin = "plugin";

    private InboxMessageSource(
        JsonElement json,
        string kind,
        ContextForm? form,
        IReadOnlyList<ContextSnapshotSection>? sections,
        string? summary,
        JsonElement? changes)
    {
        Json = json;
        Kind = kind;
        Form = form;
        Sections = sections;
        Summary = summary;
        Changes = changes;
    }

    /// <summary>Gets the producer-declared discriminator.</summary>
    public string Kind { get; }

    /// <summary>Gets the declared content form, when present.</summary>
    public ContextForm? Form { get; }

    /// <summary>Gets the verbatim durable source object.</summary>
    public JsonElement Json { get; }

    /// <summary>Gets the parsed <c>sections[{name,text}]</c> for <c>snapshot</c> sources.</summary>
    public IReadOnlyList<ContextSnapshotSection>? Sections { get; }

    /// <summary>Gets the <c>summary</c> text for <c>notice</c> sources.</summary>
    public string? Summary { get; }

    /// <summary>Gets the verbatim <c>changes</c> array for <c>instructions</c> sources.</summary>
    public JsonElement? Changes { get; }

    /// <summary>Whether this kind carries structured non-human provenance.</summary>
    public bool RequiresProvenance =>
        Kind is AgentMessage or SubagentSettled or TeamMessage or Host or Webhook or Goal
            or UserQuestionReply;

    /// <summary>Whether this source is producer-owned context attribution（非 user、非结构化中继）。</summary>
    public bool IsProducerContext => Kind != User && !RequiresProvenance;

    /// <summary>
    /// Whether this source is runtime-generated context（form 为
    /// <c>instructions</c>/<c>catalog</c>/<c>snapshot</c>/<c>notice</c> 的 producer-context
    /// 消息）：宿主或插件在 turn 内生成的指令、目录、快照或提示，不代表任何
    /// principal 的请求，因此消费方既不授予也不撤销交付/发布授权——它只是上下文。
    /// <c>relay</c>/<c>recall</c> 搬运其他来源的内容、无 form 的 producer
    /// （<c>routine</c>、<c>schedule</c>、<c>file-trigger</c> 等）可能携带 principal 指令，
    /// 都不属于此类，混入时必须按未知来源对待。
    /// </summary>
    public bool IsRuntimeContext => IsProducerContext
        && Form is ContextForm.Instructions or ContextForm.Catalog
            or ContextForm.Snapshot or ContextForm.Notice;

    /// <summary>创建无 surface 标注的 <c>{kind:'user'}</c> source。</summary>
    /// <returns>等价于裸 <c>{kind:'user'}</c> 的 source。</returns>
    public static InboxMessageSource UserSource() => OfKind(User);

    /// <summary>
    /// 创建带来源端标注的 <c>{kind:'user', surface}</c> source（#579）。
    /// 渠道输入另可携带 <c>binding</c>、<c>chat</c>、<c>messageId</c>、<c>topic</c> 绑定信息。
    /// surface 取值约定：<c>web</c>/<c>desktop</c>/<c>cli</c>/<c>sdk</c>/<c>acp</c>/渠道名；
    /// 本方法只校验非空白，取值集由调用方约定。surface 只是来源 metadata，
    /// 不构成授权或可信身份判据。
    /// </summary>
    /// <param name="surface">来源端标识。</param>
    /// <param name="binding">渠道绑定 id（仅渠道来源）。</param>
    /// <param name="chat">渠道聊天 id（仅渠道来源）。</param>
    /// <param name="messageId">平台消息 id（仅渠道来源）。</param>
    /// <param name="topic">渠道话题 id（仅渠道话题来源）。</param>
    /// <returns>带 <c>surface</c> 扩展字段的 user source。</returns>
    public static InboxMessageSource ForSurface(
        string surface,
        string? binding = null,
        string? chat = null,
        string? messageId = null,
        string? topic = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(surface);
        var node = new JsonObject { ["kind"] = User, ["surface"] = surface };
        if (binding is not null) node["binding"] = binding;
        if (chat is not null) node["chat"] = chat;
        if (messageId is not null) node["messageId"] = messageId;
        if (topic is not null) node["topic"] = topic;
        return Create(node);
    }

    /// <summary>创建 <c>{kind:'user-question-reply',callId,outcome:'answered'}</c> source。</summary>
    /// <param name="callId">所答 timed 调用的 callId。</param>
    public static InboxMessageSource ForUserQuestionReply(string callId)
    {
        ArgumentException.ThrowIfNullOrEmpty(callId);
        return Create(new JsonObject
        { ["kind"] = UserQuestionReply, ["callId"] = callId, ["outcome"] = "answered" });
    }

    /// <summary>
    /// 创建子代理结算通知的 <c>{kind:'subagent-settled', stopReason}</c> source
    /// （上游 <c>SubagentSettledMessageSource.stopReason</c>，persistence change
    /// <c>2026-10-27-subagent-settlement-attribution</c>）：写侧总是记录捕获到的确切执行终态。
    /// </summary>
    /// <param name="stopReason">五种终态之一，见 <see cref="SubagentSettlementStopReasons"/>。</param>
    /// <returns>带 stopReason 归因的结算 source。</returns>
    /// <exception cref="ArgumentException"><paramref name="stopReason"/> 不是已知终态。</exception>
    public static InboxMessageSource ForSubagentSettlement(string stopReason)
    {
        if (!SubagentSettlementStopReasons.IsKnown(stopReason))
        {
            throw new ArgumentException(
                $"Unknown subagent settlement stop reason '{stopReason}'.", nameof(stopReason));
        }

        return Create(new JsonObject { ["kind"] = SubagentSettled, ["stopReason"] = stopReason });
    }

    /// <summary>
    /// 结算通知记录的确切执行终态；非 <c>subagent-settled</c> source、历史通知（无该字段）
    /// 或字段非字符串时为 <see langword="null"/>。读者不得从通知摘要文本推断终态。
    /// </summary>
    public string? SubagentStopReason =>
        Kind == SubagentSettled
        && Json.TryGetProperty("stopReason", out var element)
        && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    /// <summary>读取 source 上的 <c>surface</c> 扩展字段（缺席或非字符串为 <see langword="false"/>）。</summary>
    /// <param name="surface">读到的来源端标识。</param>
    /// <returns>是否携带 surface 标注。</returns>
    public bool TryGetSurface(out string? surface)
    {
        if (Json.ValueKind == JsonValueKind.Object
            && Json.TryGetProperty("surface", out var element)
            && element.ValueKind == JsonValueKind.String)
        {
            surface = element.GetString();
            return true;
        }
        surface = null;
        return false;
    }

    /// <summary>上游 <c>boundContextSummary</c>：把 notice summary 截断到上限。</summary>
    /// <param name="summary">完整 summary 文本。</param>
    /// <returns>不超 <see cref="ContextSummaryMaxChars"/> 的 summary。</returns>
    public static string BoundContextSummary(string summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return summary.Length <= ContextSummaryMaxChars
            ? summary
            : summary[..(ContextSummaryMaxChars - 1)] + '…';
    }

    /// <summary>创建一个只有 kind 的裸 source。</summary>
    /// <param name="kind">producer 声明名；<c>plugin</c> 与空串被拒绝。</param>
    /// <returns>对应 source。</returns>
    public static InboxMessageSource OfKind(string kind)
        => Create(new JsonObject { ["kind"] = kind });

    /// <summary>kind 字符串即 bare source（对应上游 <c>createMessageSource(kind)</c> 的调用体验）。</summary>
    public static implicit operator InboxMessageSource(string kind) => OfKind(kind);

    /// <summary>创建并校验一个任意形状的 source（extra 字段原样保留）。</summary>
    /// <param name="source">至少含非空字符串 <c>kind</c> 的对象。</param>
    /// <returns>校验后的 source。</returns>
    public static InboxMessageSource Create(JsonObject source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var document = JsonDocument.Parse(source.ToJsonString());
        return FromJson(document.RootElement);
    }

    /// <summary>创建 <c>{kind, form:'snapshot', sections}</c> source。</summary>
    public static InboxMessageSource Snapshot(
        string kind,
        IReadOnlyList<ContextSnapshotSection> sections)
    {
        ArgumentNullException.ThrowIfNull(sections);
        var node = new JsonObject
        {
            ["kind"] = kind,
            ["form"] = "snapshot",
            ["sections"] = new JsonArray(sections.Select(section =>
            {
                ArgumentNullException.ThrowIfNull(section);
                return (JsonNode)new JsonObject
                {
                    ["name"] = section.Name,
                    ["text"] = section.Text,
                };
            }).ToArray()),
        };
        return Create(node);
    }

    /// <summary>创建 <c>{kind, form:'notice', summary}</c> source。</summary>
    public static InboxMessageSource Notice(string kind, string summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return Create(new JsonObject
        {
            ["kind"] = kind,
            ["form"] = "notice",
            ["summary"] = summary,
        });
    }

    /// <summary>创建 <c>{kind, form:'instructions', changes}</c> source。</summary>
    /// <param name="kind">producer 声明名。</param>
    /// <param name="changes">任意 JSON 数组（上游指令变更表）。</param>
    public static InboxMessageSource Instructions(string kind, JsonElement changes)
        => Create(new JsonObject
        {
            ["kind"] = kind,
            ["form"] = "instructions",
            ["changes"] = JsonNode.Parse(changes.GetRawText()),
        });

    /// <summary>两个 source 相等当且仅当其 durable JSON 逐 code-unit 相同。</summary>
    public bool Equals(InboxMessageSource? other)
        => other is not null && Json.GetRawText() == other.Json.GetRawText();

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as InboxMessageSource);

    /// <inheritdoc />
    public override int GetHashCode() => Json.GetRawText().GetHashCode();

    /// <summary>两个 source 相等当且仅当其 durable JSON 逐 code-unit 相同。</summary>
    public static bool operator ==(InboxMessageSource? left, InboxMessageSource? right)
        => left is null ? right is null : left.Equals(right);

    /// <summary><see cref="op_Equality"/> 的否定。</summary>
    public static bool operator !=(InboxMessageSource? left, InboxMessageSource? right) => !(left == right);

    /// <summary>校验并逐 code-unit 保留一个 durable source 对象。</summary>
    /// <param name="value">候选 JSON。</param>
    /// <returns>校验后的 source。</returns>
    /// <exception cref="ArgumentException">
    /// source 不是对象、<c>kind</c> 缺席/非字符串/为空/为 retired 的 <c>plugin</c>，
    /// 或 <c>form</c> 非法/其必填字段缺席。
    /// </exception>
    public static InboxMessageSource FromJson(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("A message source must be a JSON object.", nameof(value));
        }
        if (!value.TryGetProperty("kind", out var kindElement)
            || kindElement.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("A message source requires a string 'kind'.", nameof(value));
        }

        var kind = kindElement.GetString()!;
        if (kind.Length == 0)
        {
            throw new ArgumentException("A message source 'kind' must be non-empty.", nameof(value));
        }
        if (kind == Plugin)
        {
            throw new ArgumentException(
                "The retired 'plugin' message source kind is not admitted.", nameof(value));
        }

        ContextForm? form = null;
        if (value.TryGetProperty("form", out var formElement))
        {
            if (formElement.ValueKind != JsonValueKind.String
                || !TryParseForm(formElement.GetString()!, out var parsed))
            {
                throw new ArgumentException(
                    "A message source 'form' must be one of instructions|catalog|snapshot|notice|relay|recall.",
                    nameof(value));
            }
            form = parsed;
        }

        IReadOnlyList<ContextSnapshotSection>? sections = null;
        string? summary = null;
        JsonElement? changes = null;
        switch (form)
        {
            case ContextForm.Snapshot:
                sections = ParseSections(value);
                break;
            case ContextForm.Notice:
                if (!value.TryGetProperty("summary", out var summaryElement)
                    || summaryElement.ValueKind != JsonValueKind.String)
                {
                    throw new ArgumentException(
                        "A 'notice' message source requires a string 'summary'.", nameof(value));
                }
                summary = summaryElement.GetString()!;
                break;
            case ContextForm.Instructions:
                if (!value.TryGetProperty("changes", out var changesElement)
                    || changesElement.ValueKind != JsonValueKind.Array)
                {
                    throw new ArgumentException(
                        "An 'instructions' message source requires a 'changes' array.", nameof(value));
                }
                changes = changesElement.Clone();
                break;
        }

        return new InboxMessageSource(value.Clone(), kind, form, sections, summary, changes);
    }

    private static IReadOnlyList<ContextSnapshotSection> ParseSections(JsonElement source)
    {
        if (!source.TryGetProperty("sections", out var sectionsElement)
            || sectionsElement.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException(
                "A 'snapshot' message source requires a 'sections' array.", nameof(source));
        }

        var sections = new List<ContextSnapshotSection>();
        foreach (var section in sectionsElement.EnumerateArray())
        {
            if (section.ValueKind != JsonValueKind.Object
                || !section.TryGetProperty("name", out var name)
                || name.ValueKind != JsonValueKind.String
                || !section.TryGetProperty("text", out var text)
                || text.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException(
                    "Every 'snapshot' message source section requires string 'name' and 'text'.",
                    nameof(source));
            }
            sections.Add(new ContextSnapshotSection(name.GetString()!, text.GetString()!));
        }

        return new ReadOnlyCollection<ContextSnapshotSection>(sections);
    }

    private static bool TryParseForm(string value, out ContextForm form)
    {
        switch (value)
        {
            case "instructions": form = ContextForm.Instructions; return true;
            case "catalog": form = ContextForm.Catalog; return true;
            case "snapshot": form = ContextForm.Snapshot; return true;
            case "notice": form = ContextForm.Notice; return true;
            case "relay": form = ContextForm.Relay; return true;
            case "recall": form = ContextForm.Recall; return true;
            default: form = default; return false;
        }
    }
}

/// <summary>
/// 子代理结算通知 source 的 <c>stopReason</c> 取值（上游 <c>SubagentStopReasonMap</c> 的已知五值）。
/// 上游词汇可合并扩展：读者遇到未知值时按未完成对待，不得视为成功。
/// </summary>
public static class SubagentSettlementStopReasons
{
    /// <summary>child 正常完成本轮工作。</summary>
    public const string Completed = "completed";

    /// <summary>经取消或回收在完成前停止。</summary>
    public const string Aborted = "aborted";

    /// <summary>模型或传输失败。</summary>
    public const string Error = "error";

    /// <summary>child 在完成前触及 token 上限。</summary>
    public const string MaxTokens = "max-tokens";

    /// <summary>child 拒绝了任务（pre-step 拒绝丢弃了已领取的输入）。</summary>
    public const string Refusal = "refusal";

    /// <summary>判断一个值是否为已知五种终态之一。</summary>
    /// <param name="value">候选值。</param>
    /// <returns>已知终态时为 <see langword="true"/>。</returns>
    public static bool IsKnown(string? value)
        => value is Completed or Aborted or Error or MaxTokens or Refusal;
}

/// <summary>
/// <see cref="InboxMessageSource"/> 的逐字节 codec：读侧校验并克隆原文，写侧
/// 原样回放保存的 UTF-8（含未知字段），受宿主编解码的 MaxDepth 约束。
/// </summary>
public sealed class InboxMessageSourceJsonConverter : JsonConverter<InboxMessageSource>
{
    /// <inheritdoc />
    public override InboxMessageSource Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("A message source must be a JSON object.");
        }

        using var document = JsonDocument.ParseValue(ref reader);
        try
        {
            return InboxMessageSource.FromJson(document.RootElement);
        }
        catch (ArgumentException exception)
        {
            throw new JsonException(exception.Message, exception);
        }
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer,
        InboxMessageSource value,
        JsonSerializerOptions options)
    {
        Utf16Json.ValidateDepth(
            value.Json,
            (options.MaxDepth == 0 ? 64 : options.MaxDepth) - writer.CurrentDepth);
        writer.WriteRawValue(value.Json.GetRawText(), skipInputValidation: true);
    }
}
