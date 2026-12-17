namespace LongePlugins.AgentAcp;

/// <summary>agent-acp 插件配置：内置配方 + 用户自定义命令。</summary>
public sealed class AgentAcpOptions
{
    /// <summary>
    /// 启动配方表：key 为 provider id，value 为 argv。
    /// 缺省时启用内置配方（gemini --acp、longe acp 经 AcpHost）。
    /// </summary>
    public Dictionary<string, List<string>>? Recipes { get; set; }

    /// <summary>版本探测超时（默认 3 秒）。</summary>
    public TimeSpan DetectTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>显式环境覆盖（凭据形态名仍被剥除）。</summary>
    public Dictionary<string, string?>? ExtraEnvironment { get; set; }

    /// <summary>追加放行环境变量名。</summary>
    public List<string>? ExtraEnvironmentAllowlist { get; set; }
}
