namespace Longe.Core;

/// <summary>
/// 宿主暴露给树外插件包的 ABI 契约版本。plugin-package-v1 准入用它比对清单声明的 <c>abi</c> 范围：
/// 清单 <c>abi.cordis</c> 必须包含 <see cref="Cordis"/>，<c>abi.longe</c> 必须包含 <see cref="Longe"/>。
/// </summary>
/// <remarks>
/// pre-release 阶段不承诺向后兼容，契约版本单调递增即可。
/// 清单字段的可选扩展（#579 的 <c>requires</c>/<c>enhances</c>、#685 的 <c>themes</c>）是 plugin-package-v1
/// 清单格式的向后兼容增量，不改变宿主暴露给插件的类型契约，因此不递增本版本；宿主 ABI 的不兼容变化递增 minor。
/// 宿主共享程序集（如 <c>Longe.LocalStorage</c>）新增的 API 若被某个插件依赖，递增 patch，并只把该插件的
/// <c>abi.longe</c> 下限提到新 patch（例如 <c>^0.1.1</c>）：旧宿主在准入/加载时以 <c>ABI_OUT_OF_RANGE</c>
/// 拒绝，而不是在调用时才抛 <see cref="MissingMethodException"/>；caret 在 0.x 锁 minor，其余声明
/// <c>^0.1.0</c> 的插件仍包含新 patch，无需跟升。
/// </remarks>
public static class HostContractVersions
{
    /// <summary>Cordis 插件框架契约版本。</summary>
    public const string Cordis = "0.1.0";

    /// <summary>Longe 产品层契约版本（0.1.1：私有目录租约、存储记录解码复用及成圣八字查询）。</summary>
    public const string Longe = "0.1.1";
}
