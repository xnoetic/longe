using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.DurableTasks;

namespace LongePlugins.DurableTasks;

/// <summary>
/// requestId tombstone（#652）：终态记录在幂等窗口内被压缩后保留的轻量幂等体——
/// ID、Kind、RequestId、InputHash 与终态，供 create-only CAS 的去重比较与清理裁决。
/// </summary>
public sealed record DurableTaskTombstone
{
    /// <summary>原任务 ID。</summary>
    public required string Id { get; init; }

    /// <summary>任务类别。</summary>
    public required string Kind { get; init; }

    /// <summary>requestId 幂等键。</summary>
    public required string RequestId { get; init; }

    /// <summary>创建时规范化输入的哈希（与 <see cref="DurableTaskRecord.Input"/> 同口径）。</summary>
    public required string InputHash { get; init; }

    /// <summary>任务属主（root 为 null），参与幂等比较。</summary>
    public required string? Owner { get; init; }

    /// <summary>终态结果。</summary>
    public required DurableTaskOutcome Outcome { get; init; }

    /// <summary>结算时刻（UTC）。</summary>
    public required DateTimeOffset CompletedAt { get; init; }

    /// <summary>tombstone 留存截止时刻（UTC）；逾期即可彻底删除。</summary>
    public required DateTimeOffset RetainedUntil { get; init; }
}

/// <summary>durable-task 域记录的源生序列化装配。</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DurableTaskRecord))]
[JsonSerializable(typeof(DurableTaskTombstone))]
[JsonSerializable(typeof(DurableTaskAuthority))]
[JsonSerializable(typeof(DurableTaskCheckpoint))]
[JsonSerializable(typeof(DurableTaskClaim))]
[JsonSerializable(typeof(DurableTaskWait))]
internal sealed partial class DurableTasksJsonContext : JsonSerializerContext;
