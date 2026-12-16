using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>
/// Structured durable attribution for non-human model-facing messages. The producer that owns an
/// attribution kind also owns construction of the record; model-authored tool input never supplies it.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class InboxMessageProvenance : IEquatable<InboxMessageProvenance>
{
    /// <summary>Creates validated structured provenance.</summary>
    /// <param name="form">Stable delivery form, such as <c>relay</c> or <c>notice</c>.</param>
    /// <param name="senderSessionId">Exact sender Session id.</param>
    /// <param name="correlationId">Optional host-owned or mailbox occurrence identity.</param>
    /// <param name="teamId">Optional durable Team identity.</param>
    /// <param name="senderName">Optional model-facing Team sender name.</param>
    /// <param name="revision">Exact Goal revision; zero for non-Goal forms.</param>
    /// <param name="sequence">Exact Goal round; zero for non-Goal forms.</param>
    [JsonConstructor]
    public InboxMessageProvenance(
        string form,
        string senderSessionId,
        string? correlationId = null,
        string? teamId = null,
        string? senderName = null,
        long revision = 0,
        long sequence = 0,
        string? provider = null,
        string? source = null,
        string? deliveryId = null,
        string? ruleId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(form);
        ArgumentException.ThrowIfNullOrWhiteSpace(senderSessionId);
        if (correlationId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        }

        if (teamId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        }

        if (senderName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(senderName);
        }

        if (string.Equals(form, "team-message", StringComparison.Ordinal)
            && (correlationId is null || teamId is null || senderName is null))
        {
            throw new ArgumentException(
                "Team message provenance requires message, Team, and sender-name identities.",
                nameof(form));
        }

        if (string.Equals(form, "goal", StringComparison.Ordinal))
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sequence);
            if (correlationId is not null || teamId is not null || senderName is not null)
            {
                throw new ArgumentException("Goal provenance cannot carry sender or Team fields.", nameof(form));
            }
        }
        else if (string.Equals(form, "webhook", StringComparison.Ordinal))
        {
            if (provider is null || source is null || deliveryId is null || ruleId is null)
            {
                throw new ArgumentException(
                    "Webhook provenance requires provider, source, delivery, and rule identities.",
                    nameof(form));
            }

            if (correlationId is not null || teamId is not null || senderName is not null)
            {
                throw new ArgumentException("Webhook provenance cannot carry sender or Team fields.", nameof(form));
            }

            if (revision != 0 || sequence != 0)
            {
                throw new ArgumentException("Webhook provenance cannot carry revision and sequence.", nameof(form));
            }
        }
        else if (revision != 0 || sequence != 0)
        {
            throw new ArgumentException("Only Goal provenance can carry revision and sequence.", nameof(form));
        }

        // provider/source/deliveryId/ruleId 是 webhook form 专属四元组：非 webhook
        // form 携带其一即非法，否则半条 webhook 标识会挂在 goal/relay 等来源上。
        if (!string.Equals(form, "webhook", StringComparison.Ordinal)
            && (provider is not null || source is not null || deliveryId is not null || ruleId is not null))
        {
            throw new ArgumentException(
                "Only Webhook provenance can carry provider, source, delivery, and rule identities.",
                nameof(form));
        }

        if (provider is not null) ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        if (source is not null) ArgumentException.ThrowIfNullOrWhiteSpace(source);
        if (deliveryId is not null) ArgumentException.ThrowIfNullOrWhiteSpace(deliveryId);
        if (ruleId is not null) ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);

        Form = form;
        SenderSessionId = senderSessionId;
        CorrelationId = correlationId;
        TeamId = teamId;
        SenderName = senderName;
        Revision = revision;
        Sequence = sequence;
        Provider = provider;
        Source = source;
        DeliveryId = deliveryId;
        RuleId = ruleId;
    }

    /// <summary>Gets the stable provenance form.</summary>
    public string Form { get; }

    /// <summary>Gets the exact source Session id.</summary>
    public string SenderSessionId { get; }

    /// <summary>Gets the optional host correlation or mailbox occurrence identity.</summary>
    public string? CorrelationId { get; }

    /// <summary>Gets the optional durable Team identity.</summary>
    public string? TeamId { get; }

    /// <summary>Gets the optional model-facing Team sender name.</summary>
    public string? SenderName { get; }

    /// <summary>Gets the exact Goal revision, or zero for non-Goal forms.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long Revision { get; }

    /// <summary>Gets the exact Goal round, or zero for non-Goal forms.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long Sequence { get; }

    /// <summary>Gets the webhook provider id (webhook form only).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; }

    /// <summary>Gets the webhook source id (webhook form only).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; }

    /// <summary>Gets the webhook delivery id (webhook form only).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeliveryId { get; }

    /// <summary>Gets the webhook rule id that admitted this message (webhook form only).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RuleId { get; }

    /// <summary>Gets the stable producer kind used by Goal consumers.</summary>
    [JsonIgnore]
    public string Kind => Form;

    /// <summary>Gets the producer-owned stable reference identity.</summary>
    [JsonIgnore]
    public string ReferenceId => SenderSessionId;

    /// <summary>Creates verified webhook provenance ({kind:webhook,provider,source,deliveryId,ruleId}).</summary>
    /// <param name="provider">Delivery provider (e.g. <c>github</c>).</param>
    /// <param name="source">Webhook source id.</param>
    /// <param name="deliveryId">Provider delivery id.</param>
    /// <param name="ruleId">Admitting rule id.</param>
    public static InboxMessageProvenance Webhook(
        string provider, string source, string deliveryId, string ruleId)
        => new("webhook", "webhook", provider: provider, source: source,
            deliveryId: deliveryId, ruleId: ruleId);

    /// <summary>Creates exact automatic Goal provenance.</summary>
    /// <param name="goalId">Stable Goal identity.</param>
    /// <param name="revision">Exact Goal revision.</param>
    /// <param name="round">Exact automatic round number.</param>
    /// <returns>Validated Goal provenance.</returns>
    public static InboxMessageProvenance Goal(string goalId, long revision, long round)
        => new("goal", goalId, revision: revision, sequence: round);

    /// <summary>判断两个来源归属记录是否具有完全一致的结构字段。</summary>
    /// <param name="other">待比较的来源归属记录。</param>
    /// <returns>全部字段按精确序相等时返回 <see langword="true"/>。</returns>
    public bool Equals(InboxMessageProvenance? other)
        => other is not null
            && (ReferenceEquals(this, other)
                || (string.Equals(Form, other.Form, StringComparison.Ordinal)
                    && string.Equals(SenderSessionId, other.SenderSessionId, StringComparison.Ordinal)
                    && string.Equals(CorrelationId, other.CorrelationId, StringComparison.Ordinal)
                    && string.Equals(TeamId, other.TeamId, StringComparison.Ordinal)
                    && string.Equals(SenderName, other.SenderName, StringComparison.Ordinal)
                    && Revision == other.Revision
                    && Sequence == other.Sequence
                    && string.Equals(Provider, other.Provider, StringComparison.Ordinal)
                    && string.Equals(Source, other.Source, StringComparison.Ordinal)
                    && string.Equals(DeliveryId, other.DeliveryId, StringComparison.Ordinal)
                    && string.Equals(RuleId, other.RuleId, StringComparison.Ordinal)));

    /// <inheritdoc />
    public override bool Equals(object? obj)
        => obj is InboxMessageProvenance other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Form, StringComparer.Ordinal);
        hash.Add(SenderSessionId, StringComparer.Ordinal);
        hash.Add(CorrelationId, StringComparer.Ordinal);
        hash.Add(TeamId, StringComparer.Ordinal);
        hash.Add(SenderName, StringComparer.Ordinal);
        hash.Add(Revision);
        hash.Add(Sequence);
        hash.Add(Provider, StringComparer.Ordinal);
        hash.Add(Source, StringComparer.Ordinal);
        hash.Add(DeliveryId, StringComparer.Ordinal);
        hash.Add(RuleId, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    /// <summary>按结构字段相等比较两条来源归属记录。</summary>
    public static bool operator ==(InboxMessageProvenance? left, InboxMessageProvenance? right)
        => Equals(left, right);

    /// <summary>按结构字段不等比较两条来源归属记录。</summary>
    public static bool operator !=(InboxMessageProvenance? left, InboxMessageProvenance? right)
        => !Equals(left, right);
}
