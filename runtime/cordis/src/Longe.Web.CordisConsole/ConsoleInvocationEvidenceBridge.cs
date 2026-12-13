using System.Text.Json;
using Cordis;
using Cordis.Console;
using Cordis.Supervision;
using Longe.Core;
using Longe.Session.Persistence;
using Longe.Session.Query;

namespace Longe.Web.CordisConsole;

/// <summary>
/// Console 调用证据薄桥（#1030）：只投影<b>当前宿主已注册 live 会话的持久尾窗</b>——
/// 不扫 corpus、不枚举越权会话。事实来自既有 session authority 的
/// <c>tool/result</c> 事件里 <c>ToolFailureInfo.Invocation</c>（#1029），不另建调用
/// 证据账本；窗口有界，因此不宣称完整历史。读取先经 <see cref="ISessionQuery.ObserveAsync"/>
/// 租约钉住 exact session，再做有界页读，避免跨读落到不同 exact session/cursor。
/// </summary>
public sealed class ConsoleInvocationEvidenceBridge(Context context) : IConsoleInvocationEvidenceSource
{
    /// <summary>权威描述：有界尾窗，不是完整历史。</summary>
    public const string AuthorityDescription = "session-event-store: 当前宿主 live 会话的持久尾窗（有界，不宣称全部历史）";

    /// <summary>单次按 registry 注册顺序读取的 live 会话数上限，不保证覆盖最近活跃会话。</summary>
    internal const int MaxSessions = 16;

    /// <summary>每个会话读取的尾部事件窗口。</summary>
    internal const int TailWindow = 128;

    /// <summary>投影到 Console 的证据条目上限。</summary>
    internal const int MaxEntries = 64;

    /// <inheritdoc />
    public int ProjectionVersion => ConsoleBoundaryProjection.Version;

    /// <inheritdoc />
    public async ValueTask<ConsoleInvocationEvidenceSnapshot> SnapshotAsync(CancellationToken cancellation = default)
    {
        var query = context.Get<ISessionQuery>();
        if (query is null) return Unavailable("session-query-absent");
        var agents = context.Get<IAgentRegistry>();
        if (agents is null) return Unavailable("agent-registry-absent");

        var collected = new List<ConsoleInvocationEvidenceEntryProjection>();
        foreach (var agent in agents.List().Take(MaxSessions))
        {
            cancellation.ThrowIfCancellationRequested();
            var session = agent.Session;
            SessionObservationLease lease;
            try
            {
                lease = await query.ObserveAsync(session.Id.ToString(), cancellation: cancellation).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // 租约不可得不是「没有调用」：显式不可用，不给空集成功。
                return Unavailable("session-observation-unavailable", error.GetType().Name);
            }

            using (lease)
            {
                try
                {
                    var count = lease.Events.Count;
                    var from = Math.Max(0, count - TailWindow);
                    var page = await lease.ReadEventsAsync(
                        new SessionLogOffset(from),
                        count - from,
                        cancellation: cancellation).ConfigureAwait(false);
                    foreach (var item in page.Events)
                    {
                        var projected = Project(session.Id.ToString(), item);
                        // 有证据但版本/形状不可信：整个来源显式不可用，不静默变空集成功。
                        if (projected.UnsupportedReason is { } unsupported) return Unavailable(unsupported);
                        if (projected.Entry is { } entry) collected.Add(entry);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // 分页失败同样不转空成功。
                    return Unavailable("session-read-failed", error.GetType().Name);
                }
            }
        }

        // 不做跨会话去重：callId 只保证在调用上下文内唯一，两个会话出现同一 callId
        // 是两条独立证据；按观察时间升序取最近 MaxEntries 条。每条事件只读一次。
        var entries = collected
            .OrderBy(entry => entry.ObservedAt)
            .TakeLast(MaxEntries)
            .ToArray();
        return new ConsoleInvocationEvidenceSnapshot(
            Available: true,
            UnavailableReason: null,
            Authority: AuthorityDescription,
            HistoryRetained: true,
            Entries: entries);
    }

    private static ConsoleInvocationEvidenceSnapshot Unavailable(string reason, string? detail = null)
        => new(
            Available: false,
            UnavailableReason: detail is null ? reason : $"{reason}:{detail}",
            Authority: AuthorityDescription,
            HistoryRetained: false,
            Entries: []);

    /// <summary>单条事件的投影结果：跳过（旧事件无证据）/ 解析成功 / 不可信拒绝。</summary>
    private readonly record struct ProjectionResult(ConsoleInvocationEvidenceEntryProjection? Entry, string? UnsupportedReason)
    {
        public static ProjectionResult Skip { get; } = new(null, null);
        public static ProjectionResult Parsed(ConsoleInvocationEvidenceEntryProjection entry) => new(entry, null);
        public static ProjectionResult Unsupported(string reason) => new(null, reason);
    }

    /// <summary>
    /// 从一条 <c>tool/result</c> 事件提取持久调用证据。只有完全没有 <c>error</c> 或
    /// 没有 <c>invocation</c> 的旧事件才静默跳过；带 <c>invocation</c> 但版本未知或形状
    /// 不可解析时返回 Unsupported（自我保护，不猜字段）。
    /// </summary>
    private static ProjectionResult Project(string sessionId, SessionEvent sessionEvent)
    {
        if (!string.Equals(sessionEvent.Type, SessionEventTypes.ToolResult.Name, StringComparison.Ordinal)
            || sessionEvent.Data.ValueKind != JsonValueKind.Object)
        {
            return ProjectionResult.Skip;
        }

        if (!sessionEvent.Data.TryGetProperty(SessionEventTypes.ToolResultErrorProperty, out var error)
            || error.ValueKind != JsonValueKind.Object)
        {
            return ProjectionResult.Skip;
        }

        // 旧数据可能只有 name/code（无 invocation）——那是「未提供证据」，合法跳过。
        if (!error.TryGetProperty("invocation", out var invocation)) return ProjectionResult.Skip;
        if (invocation.ValueKind != JsonValueKind.Object) return ProjectionResult.Unsupported("invocation-unparsable");

        // Version 是只读常量属性，反序列化不会带着未知版本失败；必须先显式校验。
        if (!invocation.TryGetProperty("version", out var versionNode)
            || versionNode.ValueKind != JsonValueKind.Number
            || !versionNode.TryGetInt32(out var version))
        {
            return ProjectionResult.Unsupported("invocation-version-missing");
        }

        if (version != ToolInvocationEvidence.CurrentVersion)
        {
            return ProjectionResult.Unsupported($"invocation-version-unsupported:{version}");
        }

        // 反序列化不会在缺字段时失败：缺 execution 会落回 enum 0
        // （DefinitelyNotDispatched），JsonStringEnumConverter 默认也接受整数。
        // 因此先手动校验全部必需字段的形状与严格枚举名，再自行构造证据。
        if (!TryReadString(invocation, "operationId", out var operationId)
            || !TryReadInt(invocation, "attempt", out var attempt)
            || attempt < 1)
        {
            return ProjectionResult.Unsupported("invocation-unparsable");
        }

        var stageProblem = ReadEnum(invocation, "stage", out InvocationDispatchStage stage);
        if (stageProblem is not null) return ProjectionResult.Unsupported(stageProblem);
        var sourceProblem = ReadEnum(invocation, "source", out InvocationEvidenceSource observationSource);
        if (sourceProblem is not null) return ProjectionResult.Unsupported(sourceProblem);
        var executionProblem = ReadEnum(invocation, "execution", out InvocationExecutionCertainty execution);
        if (executionProblem is not null) return ProjectionResult.Unsupported(executionProblem);
        var deliveryProblem = ReadEnum(invocation, "delivery", out InvocationDeliveryStatus delivery);
        if (deliveryProblem is not null) return ProjectionResult.Unsupported(deliveryProblem);
        var businessProblem = ReadEnum(invocation, "business", out InvocationBusinessOutcome business);
        if (businessProblem is not null) return ProjectionResult.Unsupported(businessProblem);
        var retryProblem = ReadEnum(invocation, "retry", out InvocationRetryDisposition retry);
        if (retryProblem is not null) return ProjectionResult.Unsupported(retryProblem);

        InvocationBoundaryIdentity? persistedBoundary = null;
        if (invocation.TryGetProperty("boundary", out var boundaryNode) && boundaryNode.ValueKind != JsonValueKind.Null)
        {
            if (boundaryNode.ValueKind != JsonValueKind.Object) return ProjectionResult.Unsupported("invocation-unparsable");
            if (!TryReadString(boundaryNode, "adapterKind", out var adapterKind)
                || !TryReadString(boundaryNode, "instanceId", out var instanceId))
            {
                return ProjectionResult.Unsupported("invocation-unparsable");
            }

            // 白名单字段手工读取，不依赖源生成上下文可见性；非法形状显式拒绝。
            var mountId = ReadOptionalString(boundaryNode, "mountId", out var mountOk);
            var connectionEpoch = ReadOptionalString(boundaryNode, "connectionEpoch", out var epochOk);
            var contractVersion = ReadOptionalString(boundaryNode, "contractVersion", out var contractOk);
            if (!mountOk || !epochOk || !contractOk) return ProjectionResult.Unsupported("invocation-unparsable");
            long? activationGeneration = null;
            if (boundaryNode.TryGetProperty("activationGeneration", out var activationNode)
                && activationNode.ValueKind != JsonValueKind.Null)
            {
                if (activationNode.ValueKind != JsonValueKind.Number
                    || !activationNode.TryGetInt64(out var parsedActivation))
                {
                    return ProjectionResult.Unsupported("invocation-unparsable");
                }

                activationGeneration = parsedActivation;
            }

            persistedBoundary = new InvocationBoundaryIdentity(
                adapterKind,
                instanceId,
                mountId,
                activationGeneration,
                connectionEpoch,
                contractVersion);
        }

        string? cause = null;
        if (invocation.TryGetProperty("sanitizedCause", out var causeNode) && causeNode.ValueKind != JsonValueKind.Null)
        {
            if (causeNode.ValueKind != JsonValueKind.String) return ProjectionResult.Unsupported("invocation-unparsable");
            cause = causeNode.GetString();
        }

        var observedAt = sessionEvent.Time > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(sessionEvent.Time)
            : DateTimeOffset.UtcNow;
        var boundary = persistedBoundary is null
            ? null
            : new BoundaryIdentityView(
                persistedBoundary.AdapterKind,
                persistedBoundary.InstanceId,
                persistedBoundary.MountId,
                persistedBoundary.ActivationGeneration,
                persistedBoundary.ConnectionEpoch,
                persistedBoundary.ContractVersion);
        return ProjectionResult.Parsed(new ConsoleInvocationEvidenceEntryProjection(
            OperationId: operationId,
            Attempt: attempt,
            RowKey: $"{sessionId}:{sessionEvent.Seq.Value}",
            Boundary: boundary,
            DispatchStage: Kebab(stage.ToString()),
            ObservationSource: Kebab(observationSource.ToString()),
            ExecutionCertainty: Kebab(execution.ToString()),
            DeliveryStatus: Kebab(delivery.ToString()),
            BusinessOutcome: business == InvocationBusinessOutcome.Unknown
                ? null
                : Kebab(business.ToString()),
            RetryDisposition: Kebab(retry.ToString()),
            // R03 合同没有 provider 业务查询入口时保持 null：控制台不得伪造查询入口。
            QueryEntry: null,
            Cause: cause,
            ObservedAt: observedAt));
    }

    private static bool TryReadString(JsonElement obj, string property, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(property, out var node) || node.ValueKind != JsonValueKind.String) return false;
        value = node.GetString() ?? string.Empty;
        return value.Length > 0;
    }

    private static bool TryReadInt(JsonElement obj, string property, out int value)
    {
        value = 0;
        return obj.TryGetProperty(property, out var node)
            && node.ValueKind == JsonValueKind.Number
            && node.TryGetInt32(out value);
    }

    /// <summary>读取可缺省字符串：缺席/null 合法为 null；其它 JSON 类型置 <paramref name="ok"/> 为 false。</summary>
    private static string? ReadOptionalString(JsonElement obj, string property, out bool ok)
    {
        ok = true;
        if (!obj.TryGetProperty(property, out var node) || node.ValueKind == JsonValueKind.Null) return null;
        if (node.ValueKind != JsonValueKind.String)
        {
            ok = false;
            return null;
        }

        return node.GetString();
    }

    /// <summary>
    /// 严格读取持久枚举名：必须是 JSON 字符串且是本版本已定义的成员名（接受原样与
    /// 首字母小写的 camelCase 形式）；拒绝 number、数字字符串、组合名与未知名称，
    /// 不让缺省 enum 0 伪装成 DefinitelyNotDispatched。
    /// </summary>
    private static string? ReadEnum<TEnum>(JsonElement obj, string property, out TEnum value) where TEnum : struct, Enum
    {
        value = default;
        if (!obj.TryGetProperty(property, out var node) || node.ValueKind != JsonValueKind.String)
        {
            return $"invocation-{property}-invalid";
        }

        var raw = node.GetString();
        if (string.IsNullOrEmpty(raw)) return $"invocation-{property}-invalid";
        foreach (var name in Enum.GetNames<TEnum>())
        {
            if (raw == name || raw == char.ToLowerInvariant(name[0]) + name[1..])
            {
                value = Enum.Parse<TEnum>(name);
                return null;
            }
        }

        return $"invocation-{property}-invalid";
    }

    private static string Kebab(string name) => JsonNamingPolicy.KebabCaseLower.ConvertName(name);
}
