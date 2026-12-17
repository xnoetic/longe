using System.Reflection;
using System.Runtime.CompilerServices;

namespace Longe.Core;

/// <summary>
/// 调用证据的跨 ALC 判别与桥接（#1029）。与 <see cref="RemoteFailures"/> 同一规则：
/// 先测同 ALC 的 <see cref="IToolInvocationEvidenceException"/> 标记，再做**结构化形状 +
/// 版本**回退——可回收 ALC 里的契约副本抛出的失败仍然可识别，且不把任何程序集
/// 钉在进程里（<see cref="ConditionalWeakTable{TKey,TValue}"/> 按 Type 弱键缓存）。
/// 不变量：只有同时满足「证据对象带 <see cref="ToolInvocationEvidence.CurrentVersion"/>
/// 版本号」与「必需基础字段形状正确」的证据才被接受；任何读取异常一律按无证据处理，
/// 调用方随即退回保守缺省（OutcomeUnknown），绝不因为判别失败而放大确定性。
/// </summary>
public static class ToolInvocationEvidences
{
    private static readonly ConditionalWeakTable<Type, EvidenceProbe> Probes = new();

    /// <summary>
    /// 从异常链上挑选与本次调用关联的权威证据（#1029）。最小锚定算法：
    /// <list type="number">
    /// <item><paramref name="attempt"/> 显式给出时即为本次 attempt；否则沿
    /// outer→inner 取<b>第一个</b> operation 匹配的证据锚定本次 attempt（外层是
    /// 最晚铸出的观察层，最可能代表本次调用）。</item>
    /// <item>后续 attempt 与锚不一致、或已知 boundary 字段
    /// （AdapterKind/InstanceId/MountId/ActivationGeneration/ConnectionEpoch）
    /// 冲突的候选一律<b>忽略</b>（外来证据，不参与 Rank、不整链拒绝——已知终态
    /// 不因链上存在外来 Unknown 而丢失）。缺省字段不构成冲突：外层缺 boundary
    /// 时可由一致 attempt 的内层补知（null 不是冲突值）。</item>
    /// <item>一致候选内单调合并：确定性高者优先（Completed &gt; OutcomeUnknown &gt;
    /// DefinitelyNotDispatched）；同确定性业务终态已知者优先；同秩保留更外层
    /// （更晚的观察层）。</item>
    /// </list>
    /// 链条按 outer→inner 遍历（<paramref name="error"/> 起沿 InnerException）。
    /// </summary>
    /// <param name="error">失败异常；可为 null。</param>
    /// <param name="operationId">本次调用的 operation id；null 表示不过滤（诊断用途）。</param>
    /// <param name="attempt">本次调用的 attempt 序号；null 表示由链上首个匹配证据锚定。</param>
    /// <param name="evidence">取到的本地契约证据。</param>
    /// <returns>找到关联且身份一致的证据时返回 true。</returns>
    public static bool TryGetEvidence(
        Exception? error,
        string? operationId,
        int? attempt,
        out ToolInvocationEvidence evidence)
    {
        evidence = null!;
        var anchorAttempt = attempt;
        string? adapterKind = null;
        string? instanceId = null;
        string? mountId = null;
        long? activationGeneration = null;
        string? connectionEpoch = null;
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (!TryRead(current, out var found)
                || (operationId is not null && !string.Equals(found.OperationId, operationId, StringComparison.Ordinal)))
            {
                continue;
            }

            // attempt 锚定：显式给出则固定；否则第一个匹配证据锚定，后续不同
            // attempt 的候选是外来证据（如适配器内部重试遗留），忽略。
            if (anchorAttempt is null)
            {
                anchorAttempt = found.Attempt;
            }
            else if (found.Attempt != anchorAttempt)
            {
                continue;
            }

            // boundary 一致性：只比较两侧都已知（非 null）的字段——任一已知字段
            // 冲突即外来证据，忽略；缺省字段由对侧补知（null 不是冲突值）。
            if (Conflicts(adapterKind, found.Boundary?.AdapterKind)
                || Conflicts(instanceId, found.Boundary?.InstanceId)
                || Conflicts(mountId, found.Boundary?.MountId)
                || Conflicts(activationGeneration, found.Boundary?.ActivationGeneration)
                || Conflicts(connectionEpoch, found.Boundary?.ConnectionEpoch))
            {
                continue;
            }

            adapterKind ??= found.Boundary?.AdapterKind;
            instanceId ??= found.Boundary?.InstanceId;
            mountId ??= found.Boundary?.MountId;
            activationGeneration ??= found.Boundary?.ActivationGeneration;
            connectionEpoch ??= found.Boundary?.ConnectionEpoch;

            // 同秩保留更外层（更晚的观察层）；确定性单调时高者胜。
            if (evidence is null || Rank(found) > Rank(evidence))
            {
                evidence = found;
            }
        }

        return evidence is not null;
    }

    // 已知值冲突判定：两侧都非 null 且不等才是冲突；缺省（null）不冲突。
    private static bool Conflicts(string? known, string? observed)
        => known is not null && observed is not null
            && !string.Equals(known, observed, StringComparison.Ordinal);

    private static bool Conflicts(long? known, long? observed)
        => known is not null && observed is not null && known != observed;

    /// <summary>按 operation 过滤的关联证据挑选（不按 attempt；诊断用途）。</summary>
    public static bool TryGetEvidence(Exception? error, string? operationId, out ToolInvocationEvidence evidence)
        => TryGetEvidence(error, operationId, attempt: null, out evidence);

    /// <summary>不过滤的权威证据挑选（诊断用途）。</summary>
    public static bool TryGetEvidence(Exception? error, out ToolInvocationEvidence evidence)
        => TryGetEvidence(error, operationId: null, attempt: null, out evidence);

    private static int Rank(ToolInvocationEvidence evidence)
        => (evidence.Execution switch
        {
            InvocationExecutionCertainty.Completed => 3,
            InvocationExecutionCertainty.OutcomeUnknown => 2,
            _ => 1,
        } * 2)
            + (evidence.Business == InvocationBusinessOutcome.Unknown ? 0 : 1);

    /// <summary>尝试读取单个异常对象上的证据（同 ALC 标记优先，随后结构化回退）。</summary>
    /// <param name="error">失败异常。</param>
    /// <param name="evidence">取到的本地契约证据。</param>
    /// <returns>该异常携带证据时返回 true。</returns>
    public static bool TryRead(Exception? error, out ToolInvocationEvidence evidence)
    {
        evidence = null!;
        try
        {
            if (error is IToolInvocationEvidenceException { InvocationEvidence: { } marked })
            {
                evidence = marked;
                return true;
            }

            if (error is null)
            {
                return false;
            }

            var probe = Probes.GetValue(error.GetType(), static type => new EvidenceProbe(type));
            return probe.TryRead(error, out evidence);
        }
        catch
        {
            // 判别自身永不抛出：getter 异常/形状不符一律视作未携带证据。
            return false;
        }
    }

    /// <summary>
    /// 结构化形状探针：读取 <c>InvocationEvidence</c> 属性并**逐字段**桥接成本地契约。
    /// 同名类型在另一个 ALC 里是另一个 <see cref="Type"/>，因此不能直接赋值；枚举按
    /// 名称映射，缺失或未知名称一律拒绝（保守）。
    /// </summary>
    private sealed class EvidenceProbe
    {
        private readonly PropertyInfo? _evidence;

        public EvidenceProbe(Type type)
            => _evidence = FindProperty(type, "InvocationEvidence");

        public bool TryRead(Exception failure, out ToolInvocationEvidence evidence)
        {
            evidence = null!;
            if (_evidence?.GetValue(failure) is not { } alien)
            {
                return false;
            }

            if (alien is ToolInvocationEvidence local)
            {
                evidence = local;
                return true;
            }

            if (ReadInt(alien, "Version") != ToolInvocationEvidence.CurrentVersion)
            {
                return false;
            }

            if (ReadString(alien, "OperationId") is not { Length: > 0 } operationId
                || ReadInt(alien, "Attempt") is not { } attempt
                || MapEnum<InvocationDispatchStage>(alien, "Stage") is not { } stage
                || MapEnum<InvocationEvidenceSource>(alien, "Source") is not { } source
                || MapEnum<InvocationExecutionCertainty>(alien, "Execution") is not { } execution
                || MapEnum<InvocationDeliveryStatus>(alien, "Delivery") is not { } delivery
                || MapEnum<InvocationBusinessOutcome>(alien, "Business") is not { } business
                || MapEnum<InvocationRetryDisposition>(alien, "Retry") is not { } retry)
            {
                return false;
            }

            evidence = new ToolInvocationEvidence(
                operationId,
                attempt,
                stage,
                source,
                execution,
                delivery,
                business,
                retry,
                ReadBoundary(alien),
                ReadString(alien, "SanitizedCause"));
            return true;
        }

        private static InvocationBoundaryIdentity? ReadBoundary(object alien)
        {
            if (FindProperty(alien.GetType(), "Boundary")?.GetValue(alien) is not { } boundary)
            {
                return null;
            }

            if (boundary is InvocationBoundaryIdentity local)
            {
                return local;
            }

            if (ReadString(boundary, "AdapterKind") is not { Length: > 0 } adapterKind
                || ReadString(boundary, "InstanceId") is not { Length: > 0 } instanceId)
            {
                return null;
            }

            return new InvocationBoundaryIdentity(
                adapterKind,
                instanceId,
                ReadString(boundary, "MountId"),
                ReadLong(boundary, "ActivationGeneration"),
                ReadString(boundary, "ConnectionEpoch"),
                ReadString(boundary, "ContractVersion"));
        }

        private static TEnum? MapEnum<TEnum>(object alien, string name)
            where TEnum : struct, Enum
        {
            var raw = FindProperty(alien.GetType(), name)?.GetValue(alien);
            var text = raw switch
            {
                null => null,
                string value => value,
                _ when raw.GetType().IsEnum => Enum.GetName(raw.GetType(), raw),
                _ => null,
            };
            // 只接受本地已定义的**精确名称**：拒绝 "0"/"999"（Enum.TryParse 会把数字
            // 当合法值）与 "A,B" 之类的组合——坏形状不得伪造 DefinitelyNotDispatched。
            return text is not null && Names<TEnum>.Values.Contains(text)
                ? Enum.Parse<TEnum>(text, ignoreCase: false)
                : null;
        }

        // 按类型缓存的合法名称集合（泛型静态字段只含 BCL 字符串，不钉住 ALC）。
        private static class Names<TEnum>
            where TEnum : struct, Enum
        {
            internal static readonly HashSet<string> Values =
                new(Enum.GetNames<TEnum>(), StringComparer.Ordinal);
        }

        private static string? ReadString(object alien, string name)
            => FindProperty(alien.GetType(), name)?.GetValue(alien) as string;

        private static int? ReadInt(object alien, string name)
            => FindProperty(alien.GetType(), name)?.GetValue(alien) switch
            {
                int value => value,
                long value when value is >= int.MinValue and <= int.MaxValue => (int)value,
                _ => null,
            };

        private static long? ReadLong(object alien, string name)
            => FindProperty(alien.GetType(), name)?.GetValue(alien) switch
            {
                long value => value,
                int value => value,
                _ => null,
            };

        // GetProperty 看不到显式接口实现；跨 ALC 副本常以显式实现落地，故并入接口属性。
        private static PropertyInfo? FindProperty(Type type, string name)
            => type.GetProperty(name)
                ?? type.GetInterfaces()
                    .Select(@interface => @interface.GetProperty(name))
                    .FirstOrDefault(property => property is not null);
    }
}
