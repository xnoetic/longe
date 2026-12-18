using System.ComponentModel.DataAnnotations;

namespace Longe.Skill.Library.Local;

/// <summary>可选中央 Skill 库 provider 的 profile 配置；Git 使用宿主的 subprocess runtime。</summary>
public sealed class SkillLibraryConfig
{
    /// <summary>唯一管理 authority 所在目录。</summary>
    [Required] public string Root { get; set; } = "";

    /// <summary>支持配置隔离的 Git 2.32+ 路径或命令名。</summary>
    [Required] public string GitExecutable { get; set; } = "git";
}
