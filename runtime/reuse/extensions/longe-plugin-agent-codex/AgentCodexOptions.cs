namespace LongePlugins.AgentCodex;

/// <summary>agent-codex 插件配置。</summary>
public sealed class AgentCodexOptions
{
    /// <summary>codex app-server argv（默认 <c>codex app-server</c>）。</summary>
    public List<string> AppServerArgv { get; set; } = ["codex", "app-server"];

    /// <summary>codex exec argv（一次性兜底；<c>{prompt}</c> 为占位）。</summary>
    public List<string> ExecArgv { get; set; } = ["codex", "exec", "{prompt}"];

    /// <summary>版本探测超时。</summary>
    public TimeSpan DetectTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>显式环境覆盖（凭据形态名仍被剥除）。</summary>
    public Dictionary<string, string?>? ExtraEnvironment { get; set; }

    /// <summary>追加放行环境变量名。</summary>
    public List<string>? ExtraEnvironmentAllowlist { get; set; }
}
