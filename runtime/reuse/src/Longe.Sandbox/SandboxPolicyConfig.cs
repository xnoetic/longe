using System.ComponentModel.DataAnnotations;

namespace Longe.Sandbox;

/// <summary>组合中的 per-session sandbox policy 默认模式配置。</summary>
public sealed class SandboxPolicyConfig : IValidatableObject
{
    /// <summary><c>read-only</c>、<c>workspace-write</c> 或 <c>danger-full-access</c>。</summary>
    [Required] public string Mode { get; set; } = "read-only";

    /// <summary>
    /// 是否允许选择或升级到 <c>danger-full-access</c>（默认 <see langword="true"/> 以保持桌面与本地开发兼容；
    /// 受控部署设为 <see langword="false"/> 时，启动配置与运行期请求 <c>danger-full-access</c> 一律失败关闭）。
    /// </summary>
    public bool AllowDangerFullAccess { get; set; } = true;

    /// <summary>
    /// <c>workspace-write</c> 还可以写入的显式额外物理绝对目录（缺省为空；dsh
    /// <c>additionalWritableRoots</c>）。由监督方逐项点名，没有自动的仓库或 gitfile 发现；
    /// 条目是执行世界路径——这里只校验绝对与无 NUL，缺席、非目录与符号链接由 enforcing provider
    /// 在每次调用时拒绝。<c>read-only</c> 下不授予任何东西；会话切换工作目录不影响这份授予。
    /// </summary>
    public List<string> AdditionalWritableRoots { get; set; } = [];

    /// <inheritdoc />
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!AllowDangerFullAccess
            && string.Equals(Mode, "danger-full-access", StringComparison.Ordinal))
        {
            yield return new ValidationResult(
                "sandbox-policy: mode \"danger-full-access\" is forbidden when allowDangerFullAccess is false.",
                [nameof(Mode), nameof(AllowDangerFullAccess)]);
        }
    }
}
