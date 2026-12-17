namespace LongePlugins.AgentClaude;

/// <summary>agent-claude 插件配置。</summary>
public sealed class AgentClaudeOptions
{
    /// <summary>
    /// claude argv（默认 <c>claude --output-format stream-json --verbose
    /// --input-format stream-json --permission-prompt-tool stdio</c>）。可在尾部追加额外 flag。
    /// <c>--permission-prompt-tool stdio</c> 让 CLI 把需要授权的工具调用以
    /// <c>control_request</c>/<c>can_use_tool</c> 经 stdio 交给 Longe 审批桥；
    /// 缺少它时 CLI 按自身权限模式处理，审批请求到不了 Longe。自定义 argv 须保留这对参数。
    /// </summary>
    public List<string> Argv { get; set; } =
        ["claude", "--output-format", "stream-json", "--verbose", "--input-format", "stream-json",
            "--permission-prompt-tool", "stdio"];

    /// <summary>版本探测超时。</summary>
    public TimeSpan DetectTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>显式环境覆盖（凭据形态名仍被剥除）。</summary>
    public Dictionary<string, string?>? ExtraEnvironment { get; set; }

    /// <summary>追加放行环境变量名。</summary>
    public List<string>? ExtraEnvironmentAllowlist { get; set; }
}
