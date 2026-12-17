namespace Longe.Expedition.Definitions;

/// <summary>
/// 宿主侧只读哨兵配方管理与读数查询接口（Service Definition）。
/// 全路径经 <c>IDurableTasks</c> 定时执行且绝不创建模型推理回合。
/// </summary>
public interface IExpeditionSensors
{
    /// <summary>列出全部已配置的哨兵配方。</summary>
    ValueTask<IReadOnlyList<SensorRecipeRecord>> ListRecipesAsync(CancellationToken cancellation = default);

    /// <summary>读取指定哨兵配方。</summary>
    ValueTask<SensorRecipeRecord?> GetRecipeAsync(string recipeId, CancellationToken cancellation = default);

    /// <summary>新增或以 CAS 更新一条哨兵配方（必须在经典配置流程中调用，且拒绝明文凭据）。</summary>
    ValueTask<SensorRecipeRecord> PutRecipeAsync(
        SensorRecipeRecord recipe,
        long? expectedRevision,
        CancellationToken cancellation = default);

    /// <summary>删除指定哨兵配方并中止其调度任务。</summary>
    ValueTask<bool> DeleteRecipeAsync(string recipeId, CancellationToken cancellation = default);

    /// <summary>读取全部哨兵当前的三态快照（含最近成功读数与最近尝试）。</summary>
    ValueTask<IReadOnlyList<SensorSnapshot>> ListSnapshotsAsync(CancellationToken cancellation = default);

    /// <summary>列出所有已通过 digest 核验的外部扩展预设配方。</summary>
    ValueTask<IReadOnlyList<ExpeditionSensorPresetEntry>> ListPresetsAsync(CancellationToken cancellation = default);

    /// <summary>分页读取指定配方的历史读数轨迹（每配方最多保留最近 N 条）。</summary>
    ValueTask<IReadOnlyList<SensorReadingRecord>> ListReadingsAsync(
        string recipeId,
        int limit = 50,
        CancellationToken cancellation = default);

    /// <summary>按每配方 10 秒节流规则立即触发一次只读采样并返回本次读数。</summary>
    ValueTask<SensorReadingRecord> RunNowAsync(string recipeId, CancellationToken cancellation = default);
}
