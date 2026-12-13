namespace Longe.TestSupport;

/// <summary>
/// 测试程序集自身的构建配置（Debug / Release …），由 <see cref="AppContext.BaseDirectory"/>
/// 的输出目录名推导（<c>bin/&lt;Configuration&gt;/net10.0/</c>）。测试需要以同一配置
/// 定位兄弟 fixture 项目的产物（如 <c>Longe.ExternalAgentProviders.Fakes</c>、
/// <c>Longe.Rooms.ProcessFixture</c>）时使用，禁止再硬编码 <c>Debug</c>。
/// </summary>
internal static class TestBuildConfiguration
{
    /// <summary>当前测试程序集的构建配置名。</summary>
    internal static string Name
        => new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent?.Name
            ?? throw new InvalidOperationException("cannot determine test build configuration");
}
