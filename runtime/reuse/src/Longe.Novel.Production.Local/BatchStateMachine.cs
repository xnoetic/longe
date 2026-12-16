using System.Text.Json;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Production;

namespace Longe.Novel.Production.Local;

/// <summary>
/// 批次状态迁移的纯规则（供服务与引擎共享；Lean 模型 ProductionBasic.lean 的 C# 锚点）。
/// 预算只缩不扩：恢复时 Spend 取历史最大，不因重启归零。
/// </summary>
public static class BatchStateMachine
{
    /// <summary>是否允许从当前状态发起该动作。</summary>
    public static bool CanAct(ProductionBatchState state, BatchAction action) => (state, action) switch
    {
        (ProductionBatchState.Proposed, BatchAction.Approve) => true,
        (ProductionBatchState.Proposed, BatchAction.Cancel) => true,
        (ProductionBatchState.Approved, BatchAction.Start) => true,
        (ProductionBatchState.Approved, BatchAction.Cancel) => true,
        (ProductionBatchState.Running, BatchAction.Pause) => true,
        (ProductionBatchState.Running, BatchAction.Cancel) => true,
        (ProductionBatchState.Paused, BatchAction.Resume) => true,
        (ProductionBatchState.Paused, BatchAction.Cancel) => true,
        (ProductionBatchState.Blocked, BatchAction.Resolve) => true,
        (ProductionBatchState.Blocked, BatchAction.Cancel) => true,
        _ => false,
    };

    /// <summary>终态。</summary>
    public static bool IsTerminal(ProductionBatchState state)
        => state is ProductionBatchState.Completed or ProductionBatchState.Cancelled;

    /// <summary>状态迁移是否被允许（终态不可逆；写稿只有 Running 可继续）。</summary>
    public static bool CanTransition(ProductionBatchState from, ProductionBatchState to)
    {
        if (IsTerminal(from))
        {
            return false;
        }

        if (from == to)
        {
            return false;
        }

        return to != ProductionBatchState.Running || from is ProductionBatchState.Approved
            or ProductionBatchState.Paused or ProductionBatchState.Running;
    }
}

/// <summary>批次动作。</summary>
public enum BatchAction
{
    /// <summary>批准。</summary>
    Approve,

    /// <summary>启动。</summary>
    Start,

    /// <summary>暂停。</summary>
    Pause,

    /// <summary>恢复。</summary>
    Resume,

    /// <summary>取消。</summary>
    Cancel,

    /// <summary>处置 outcome-unknown。</summary>
    Resolve,
}

/// <summary>durable task 输入/检查点载荷的 JSON 形状（camelCase）。</summary>
internal static class BatchJson
{
    /// <summary>批次任务输入：固定已验证调用域与来源 actor。</summary>
    internal sealed record BatchInput(
        string BatchId,
        string BookId,
        string BranchId,
        string OwnerId,
        string AuthorityRef,
        string? TenantId,
        string? WorkspaceId,
        string CallerActorKind,
        string CallerActorId);

    /// <summary>in-flight 步骤的意图载荷（持久化后才发起外部调用）。</summary>
    internal sealed record InFlightIntent(
        string MemoKey,
        string Step,
        int Chapter,
        string SystemPrompt,
        string UserPrompt,
        int? MaxOutputTokens,
        int SpendBeforeCall);

    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    internal static JsonElement ToElement<T>(T value)
        => JsonSerializer.SerializeToElement(value, Options);

    internal static T? FromElement<T>(JsonElement? element)
        where T : class
        => element is null ? null : element.Value.Deserialize<T>(Options);

    internal static string ToJson<T>(T value)
        => JsonSerializer.Serialize(value, Options);

    internal static T? FromJson<T>(string json)
        where T : class
        => JsonSerializer.Deserialize<T>(json, Options);

    /// <summary>把输入还原成调用方。</summary>
    internal static NovelCaller ToCaller(BatchInput input)
        => new(
            new NovelScope(input.OwnerId, input.AuthorityRef, input.TenantId, input.WorkspaceId),
            new NovelActor(
                Enum.TryParse<NovelActorKind>(input.CallerActorKind, out var kind) ? kind : NovelActorKind.Agent,
                input.CallerActorId));
}

/// <summary>
/// 批次引擎检查点阶段命名与解析（durable program counter）。
/// </summary>
public static class BatchPhases
{
    /// <summary>init 阶段。</summary>
    public const string Init = "init";

    /// <summary>done 阶段。</summary>
    public const string Done = "done";

    /// <summary>章节上下文阶段。</summary>
    public static string ChapterContext(int chapter) => $"ch{chapter}.ctx";

    /// <summary>章节步骤阶段。</summary>
    public static string ChapterStep(int chapter, string stepKey) => $"ch{chapter}.step:{stepKey}";

    /// <summary>in-flight 阶段。</summary>
    public static string InFlight(string stepKey) => $"inflight:{stepKey}";

    /// <summary>应用阶段。</summary>
    public static string Apply(string stepKey) => $"apply:{stepKey}";

    /// <summary>解析 in-flight 阶段的 stepKey；非该阶段返回 null。</summary>
    public static string? ParseInFlight(string phase)
        => phase.StartsWith("inflight:", StringComparison.Ordinal)
            ? phase["inflight:".Length..]
            : null;

    /// <summary>解析应用阶段的 stepKey。</summary>
    public static string? ParseApply(string phase)
        => phase.StartsWith("apply:", StringComparison.Ordinal)
            ? phase["apply:".Length..]
            : null;

    /// <summary>解析章节号（ch{N}.* 阶段）；失败返回 null。</summary>
    public static int? ParseChapter(string phase)
    {
        var dot = phase.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 2 || !phase.StartsWith("ch", StringComparison.Ordinal))
        {
            return null;
        }

        return int.TryParse(phase[2..dot], out var chapter) ? chapter : null;
    }
}

/// <summary>durable 任务种类（novel 域前缀）。</summary>
public static class NovelTaskKinds
{
    /// <summary>章节批次编排任务。</summary>
    public const string Batch = "novel.production.batch";
}
