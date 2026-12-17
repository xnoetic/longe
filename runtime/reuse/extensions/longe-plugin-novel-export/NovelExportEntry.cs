using Longe.Novel.Export.Local;

namespace LongePlugins.NovelExport;

/// <summary>
/// novel-export 包入口：直接继承 provider 装配（<see cref="NovelExportPlugin"/>），
/// 因此 Inject 契约、配置类型与 apply/回收顺序都与 src 侧完全一致，只有包身份是新的。
/// </summary>
public sealed class NovelExportEntry : NovelExportPlugin;
