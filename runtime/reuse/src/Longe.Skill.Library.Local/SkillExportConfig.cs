using System.ComponentModel.DataAnnotations;

namespace Longe.Skill.Library.Local;

/// <summary>本地 Skill 导出记录 provider 的 profile 配置。</summary>
public sealed class SkillExportConfig
{
    /// <summary>导出管理与恢复意图的唯一记录目录。</summary>
    [Required] public string Root { get; set; } = "";
}
