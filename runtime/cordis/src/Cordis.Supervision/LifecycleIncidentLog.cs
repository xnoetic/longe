using Microsoft.Extensions.Logging;

namespace Cordis.Supervision;

/// <summary>将监督器 lifecycle incident 转成结构化日志字段。</summary>
public static class LifecycleIncidentLog
{
    /// <summary>共享 lifecycle incident 事件标识。</summary>
    public static readonly EventId EventId = new(169, "CordisLifecycleIncident");

    /// <summary>按 incident severity 选择日志等级。</summary>
    public static LogLevel Level(LifecycleSeverity severity)
        => severity switch
        {
            LifecycleSeverity.Recoverable => LogLevel.Information,
            LifecycleSeverity.Degraded => LogLevel.Warning,
            _ => LogLevel.Critical,
        };

    /// <summary>创建包含稳定属性与 correlation metadata 的日志状态。</summary>
    public static State CreateState(LifecycleIncident incident) => new(incident);

    /// <summary>供日志 provider 枚举的结构化 incident 状态。</summary>
    public sealed class State(LifecycleIncident incident) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _fields = CreateFields(incident);

        /// <summary>人类可读的 incident 摘要。</summary>
        public string Message { get; } = $"Cordis lifecycle incident: {incident.Summary}";

        /// <inheritdoc />
        public int Count => _fields.Length;

        /// <inheritdoc />
        public KeyValuePair<string, object?> this[int index] => _fields[index];

        /// <inheritdoc />
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
            => ((IEnumerable<KeyValuePair<string, object?>>)_fields).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _fields.GetEnumerator();

        private static KeyValuePair<string, object?>[] CreateFields(LifecycleIncident incident)
        {
            var fields = new List<KeyValuePair<string, object?>>
            {
                new("Severity", incident.Severity),
                new("Sequence", incident.Seq),
                new("Timestamp", incident.Timestamp),
                new("Source", incident.Source),
                new("Summary", incident.Summary),
                new("Recoverability", incident.Recoverability),
                new("RequiredAction", incident.RequiredAction),
            };
            LifecycleIncidentFields.AddOptional(fields, incident);
            fields.Add(new("{OriginalFormat}",
                "Cordis lifecycle incident {Severity} #{Sequence} from {Source}: {Summary}; " +
                "recoverability={Recoverability}; requiredAction={RequiredAction}"));
            return [.. fields];
        }
    }
}

/// <summary>派生 lifecycle incident 的可选稳定结构化字段。</summary>
public static class LifecycleIncidentFields
{
    /// <summary>追加非空 identity、fiber、service 与 correlation 属性。</summary>
    public static void AddOptional(ICollection<KeyValuePair<string, object?>> fields, LifecycleIncident incident)
    {
        var metadata = Metadata(incident);
        if (metadata.Identity is not null) fields.Add(new("Identity", metadata.Identity));
        if (metadata.Fiber is not null) fields.Add(new("Fiber", metadata.Fiber));
        if (metadata.Service is not null) fields.Add(new("Service", metadata.Service));
        if (metadata.Generation is not null) fields.Add(new("Generation", metadata.Generation));
        if (metadata.UpdateId is not null) fields.Add(new("UpdateId", metadata.UpdateId));
        if (incident.CorrelationId is not null) fields.Add(new("CorrelationId", incident.CorrelationId));
    }

    /// <summary>从 incident 提取可跨宿主共享的生命周期 metadata。</summary>
    public static MetadataValues Metadata(LifecycleIncident incident)
        => new(
            incident.FiberId ?? incident.ServiceId,
            incident.FiberId,
            incident.ServiceId,
            incident.FiberGeneration ?? incident.ServiceGeneration,
            incident.UpdateId?.ToString("N"));

    /// <summary>共享日志的派生 metadata 值。</summary>
    public sealed record MetadataValues(
        string? Identity,
        string? Fiber,
        string? Service,
        long? Generation,
        string? UpdateId);
}
