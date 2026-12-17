using Cordis;
using Longe.ExternalAgents;
using Longe.Subprocess;

namespace LongePlugins.AgentClaude;

/// <summary>
/// agent-claude 插件（#586 后半）：注册 claude stream-json provider 到
/// <see cref="IExternalAgents"/>。
/// </summary>
public sealed class AgentClaudePlugin : Plugin
{
    private readonly AgentClaudeOptions _options;

    /// <summary>以配置构造。</summary>
    public AgentClaudePlugin(AgentClaudeOptions? options = null)
    {
        _options = options ?? new AgentClaudeOptions();
    }

    /// <inheritdoc />
    public override IReadOnlyList<Type> Inject { get; } =
        [typeof(IExternalAgents), typeof(IExternalAgentApprovalBridge), typeof(ISubprocessRuntime)];

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var agents = context.Require<IExternalAgents>();
        var approvals = context.Require<IExternalAgentApprovalBridge>();
        var subprocess = context.Require<ISubprocessRuntime>();
        var environment = ExternalAgentEnvironment.Build(
            _options.ExtraEnvironment, _options.ExtraEnvironmentAllowlist);

        var runtime = new ClaudeRuntime(
            "claude", subprocess, approvals, _options, environment);
        var registration = agents.Register(runtime);
        context.Effect(registration.Dispose);
    }
}
