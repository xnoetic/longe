namespace Cordis.PluginLoading;

/// <summary>
/// 加载前诊断：树外插件包私有依赖清单（.deps.json）声明了一个与宿主 Default 上下文
/// 已加载程序集同名的程序集。契约类型标识必须唯一，因此宿主实例优先，包内同名程序集
/// 不会被二次加载（不静默降级、不双份加载）。本记录经 conflictSink 上报，指名两侧版本。
/// </summary>
/// <param name="PackageId">发生冲突的插件包 stable id。</param>
/// <param name="AssemblyName">同名程序集的 simple name。</param>
/// <param name="HostVersion">宿主 Default 上下文已加载的版本；无法读出时为 <see langword="null"/>。</param>
/// <param name="PackageVersion">包 .deps.json 声明的版本；无法读出时为 <see langword="null"/>。</param>
public sealed record PluginDependencyConflict(
    string PackageId,
    string AssemblyName,
    string? HostVersion,
    string? PackageVersion);
