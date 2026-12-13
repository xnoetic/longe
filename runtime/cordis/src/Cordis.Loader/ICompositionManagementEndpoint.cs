namespace Cordis.Loader;

/// <summary>
/// 声明当前插件承载 composition 管理入口。管理事务不得通过移除、禁用、替换或配置变更重建该行，
/// 以及 <see cref="ManagementServices"/> 指定的当前服务提供行；可信宿主替换不受此限制。
/// </summary>
public interface ICompositionManagementEndpoint : IPlugin
{
    /// <summary>维持管理传输所必需的服务键；按当前 exact provider 解析，不依赖 YAML 行名。</summary>
    IReadOnlyList<Type> ManagementServices => [];
}
