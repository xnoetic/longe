using System.ComponentModel.DataAnnotations;

namespace Longe.Sandbox.Local;

/// <summary>Sandbox state provider 的 profile 配置。</summary>
public sealed class SandboxStateConfig : IValidatableObject
{
    /// <summary><c>read-only</c>、<c>workspace-write</c> 或 <c>danger-full-access</c>。</summary>
    [Required] public string Policy { get; set; } = "workspace-write";

    /// <summary>规范化工作区根目录。</summary>
    [Required] public string WorkspaceRoot { get; set; } = "";

    /// <summary>
    /// 是否允许使用 <c>danger-full-access</c>（默认 <see langword="true"/> 以保持桌面与本地开发兼容；
    /// 设为 <see langword="false"/> 时禁止声明或升级至 <c>danger-full-access</c>，失败关闭）。
    /// </summary>
    public bool AllowDangerFullAccess { get; set; } = true;

    /// <inheritdoc />
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!AllowDangerFullAccess
            && string.Equals(Policy, "danger-full-access", StringComparison.Ordinal))
        {
            yield return new ValidationResult(
                "sandbox-state: policy \"danger-full-access\" is forbidden when allowDangerFullAccess is false.",
                [nameof(Policy), nameof(AllowDangerFullAccess)]);
        }
    }
}
