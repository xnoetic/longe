namespace Longe.Expedition.Definitions;

/// <summary>
/// 第三方插件扩展只读蓝图模板的供应缝（Service Definition）。
/// 无论通过清单静态声明抑或程序集实现，返回物都只能是纯数据并统一经过蓝图 schema 校验器。
/// </summary>
public interface IExpeditionTemplateSource
{
    /// <summary>返回当前作用域贡献的蓝图模板候选清单。</summary>
    ValueTask<IReadOnlyList<ExpeditionBlueprintTemplateEntry>> GetTemplatesAsync(
        CancellationToken cancellation = default);
}

/// <summary>第三方插件贡献的只读数据源预设数据条目（不含任何凭据）。</summary>
/// <param name="PresetId">反向域名预设 ID，带包 ID 前缀。</param>
/// <param name="PackageId">来源包 ID。</param>
/// <param name="Title">预设展示名称。</param>
/// <param name="Sha256">已核验通过的声明内容摘要。</param>
/// <param name="Recipe">三选一只读配方模板。</param>
/// <param name="Fields">推荐字段映射列表。</param>
/// <param name="StaleAfterMinutes">建议过期阈值（分钟）。</param>
/// <param name="IntervalMinutes">建议轮询间隔（分钟，至少 1 分钟）。</param>
public sealed record ExpeditionSensorPresetEntry(
    string PresetId,
    string PackageId,
    string Title,
    string Sha256,
    SensorRecipe Recipe,
    IReadOnlyList<SensorFieldMapping> Fields,
    int StaleAfterMinutes = 60,
    int IntervalMinutes = 15);

/// <summary>第三方插件扩展只读数据源预设库的服务缝（Service Definition）。</summary>
public interface IExpeditionSensorPresetSource
{
    /// <summary>返回当前作用域贡献的无凭据数据源预设。</summary>
    ValueTask<IReadOnlyList<ExpeditionSensorPresetEntry>> GetPresetsAsync(
        CancellationToken cancellation = default);
}
