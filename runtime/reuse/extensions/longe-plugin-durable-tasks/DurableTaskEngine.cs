using System.Text.Json;
using Longe.DurableTasks;
using Longe.LocalStorage;
using Longe.Storage;

namespace LongePlugins.DurableTasks;

/// <summary>
/// 状态机裁决（#652 规范页矩阵的机械实现）。
/// 每条转移产出继任 record；写侧一律经存储 CAS（etag 期望）落盘。
/// </summary>
internal static class DurableTaskTransitions
{
    /// <summary>abort-join 的 memo 标记键（运行时保留命名空间）。</summary>
    internal const string AbortJoinMemoKey = "$durable.abortJoin";

    /// <summary>语义进展判定：Phase 或 canonical Body 任一变化即算。</summary>
    internal static bool CheckpointEquals(DurableTaskCheckpoint left, DurableTaskCheckpoint right)
    {
        if (left.Phase != right.Phase)
        {
            return false;
        }

        return DurableTaskJson.ElementEquals(left.Body, right.Body);
    }

    internal static DurableTaskRecord Claim(
        DurableTaskRecord record,
        long generation,
        string claimant,
        DateTimeOffset now)
        => record with
        {
            State = DurableTaskStateKind.Running,
            Claim = new DurableTaskClaim(generation, claimant),
            HoldReason = null,
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };

    internal static DurableTaskRecord ReleaseToPending(
        DurableTaskRecord record,
        DateTimeOffset now,
        string? holdReason = null)
        => record with
        {
            State = DurableTaskStateKind.Pending,
            Claim = null,
            Wait = null,
            HoldReason = holdReason,
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };

    internal static DurableTaskRecord EnterWaiting(
        DurableTaskRecord record,
        DurableTaskCheckpoint checkpoint,
        DurableTaskWait wait,
        DateTimeOffset now)
        => record with
        {
            State = DurableTaskStateKind.Waiting,
            Wait = wait,
            Checkpoint = checkpoint,
            Claim = null,
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };

    internal static DurableTaskRecord WakeToPending(DurableTaskRecord record, DateTimeOffset now)
        => record with
        {
            State = DurableTaskStateKind.Pending,
            Wait = null,
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };

    internal static DurableTaskRecord Advance(
        DurableTaskRecord record,
        DurableTaskCheckpoint checkpoint,
        DateTimeOffset now)
        => record with
        {
            Checkpoint = checkpoint,
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };

    internal static DurableTaskRecord EnterCompleting(
        DurableTaskRecord record,
        DurableTaskOutcome outcome,
        JsonElement? output,
        DateTimeOffset now,
        int tombstoneDays)
        => record with
        {
            State = DurableTaskStateKind.Completing,
            Outcome = outcome,
            Output = output,
            Claim = null,
            Wait = null,
            RetainedUntil = now.AddDays(tombstoneDays),
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };

    internal static DurableTaskRecord Settle(
        DurableTaskRecord record,
        DurableTaskOutcome outcome,
        JsonElement? output,
        DateTimeOffset now,
        int outcomeRetentionDays)
        => record with
        {
            State = DurableTaskStateKind.Terminal,
            Outcome = outcome,
            Output = output,
            Wait = null,
            Claim = null,
            RetainedUntil = now.AddDays(outcomeRetentionDays),
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };

    /// <summary>非终态任务进入 abort-join：等全部非 Background 活跃子任务终态后按 memo 结算。</summary>
    internal static DurableTaskRecord EnterAbortJoin(
        DurableTaskRecord record,
        DurableTaskOutcome outcome,
        DateTimeOffset now)
    {
        var memos = record.Memos is null
            ? new Dictionary<string, JsonElement>()
            : new Dictionary<string, JsonElement>(record.Memos);
        memos[AbortJoinMemoKey] = JsonSerializer.SerializeToElement(
            new { outcome = outcome.ToString() });
        return record with
        {
            State = DurableTaskStateKind.Waiting,
            Wait = new DurableTaskWait(DurableTaskWaitOn.Children, DurableTaskWaitPolicy.FailFast),
            Claim = null,
            Memos = memos,
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };
    }

    internal static DurableTaskOutcome? ReadAbortJoinOutcome(DurableTaskRecord record)
    {
        if (record.Memos is null
            || !record.Memos.TryGetValue(AbortJoinMemoKey, out var memo)
            || memo.ValueKind != JsonValueKind.Object
            || !memo.TryGetProperty("outcome", out var raw)
            || raw.ValueKind != JsonValueKind.String
            || !Enum.TryParse<DurableTaskOutcome>(raw.GetString(), out var outcome))
        {
            return null;
        }

        return outcome;
    }

    /// <summary>
    /// 把撤销中的记录停在可观察等待态（#1210）：保留 <see cref="DurableTaskRecord.AbortRequested"/>
    /// 与检查点，等待每轮扫描重新裁决取消收尾——外部对端未确认停止期间不得结算终态。
    /// <paramref name="checkpoint"/> 非空时换成定义侧新给的检查点（记录已完成的
    /// 决定性副作用，如「决定审计已写」），避免重试重复副作用。
    /// </summary>
    internal static DurableTaskRecord ParkAbortRetry(
        DurableTaskRecord record, DateTimeOffset now, DurableTaskCheckpoint? checkpoint = null)
        => record with
        {
            State = DurableTaskStateKind.Waiting,
            Wait = new DurableTaskWait(DurableTaskWaitOn.Signal),
            Checkpoint = checkpoint ?? record.Checkpoint,
            Claim = null,
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };

    internal static DurableTaskRecord SetAbort(
        DurableTaskRecord record,
        string? reason,
        DateTimeOffset now)
        => record with
        {
            AbortRequested = true,
            AbortReason = reason,
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };

    internal static DurableTaskRecord WithMemos(
        DurableTaskRecord record,
        IReadOnlyDictionary<string, JsonElement> memos,
        DateTimeOffset now)
        => record with { Memos = memos, Revision = record.Revision + 1, UpdatedAt = now };

    internal static DurableTaskRecord Migrate(
        DurableTaskRecord record,
        DurableTaskCheckpoint checkpoint,
        int definitionVersion,
        DateTimeOffset now)
        => record with
        {
            Checkpoint = checkpoint,
            DefinitionVersion = definitionVersion,
            HoldReason = null,
            Revision = record.Revision + 1,
            UpdatedAt = now,
        };

    internal static DurableTaskRecord SetHold(
        DurableTaskRecord record,
        string reason,
        DateTimeOffset now)
        => record with { HoldReason = reason, Revision = record.Revision + 1, UpdatedAt = now };

    /// <summary>waiting{on:children} 声明式等待清单的读取；畸形返回 null（判异常路径）。</summary>
    internal static IReadOnlyList<string>? DeclaredChildren(DurableTaskRecord record)
    {
        if (record.Checkpoint.Body is not { } body || body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!body.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>(children.GetArrayLength());
        foreach (var child in children.EnumerateArray())
        {
            if (child.ValueKind != JsonValueKind.String || child.GetString() is not { Length: > 0 } id)
            {
                return null;
            }

            list.Add(id);
        }

        return list;
    }

    /// <summary>waiting{on:time} 的 UTC 唤醒时刻；缺席/畸形返回 null。</summary>
    internal static DateTimeOffset? DeclaredWakeAt(DurableTaskRecord record)
    {
        if (record.Checkpoint.Body is not { } body || body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return body.TryGetProperty("wakeAt", out var wakeAt)
            && wakeAt.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(wakeAt.GetString(), out var utc)
                ? utc
                : null;
    }
}
