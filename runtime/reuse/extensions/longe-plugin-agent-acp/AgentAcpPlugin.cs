using Cordis;
using Longe.ExternalAgents;
using Longe.Subprocess;

namespace LongePlugins.AgentAcp;

/// <summary>
/// agent-acp 插件（#585）：把 ACP client runtime 注册进
/// <see cref="IExternalAgents"/>。内置配方覆盖 Gemini CLI 与 longe 自身
/// （<c>longe acp</c>，即 apps/Longe.AcpHost）；用户可经
/// <see cref="AgentAcpOptions.Recipes"/> 加自定义命令。
/// </summary>
public sealed class AgentAcpPlugin : Plugin
{
    private readonly AgentAcpOptions _options;

    /// <summary>以配置构造。</summary>
    public AgentAcpPlugin(AgentAcpOptions? options = null)
    {
        _options = options ?? new AgentAcpOptions();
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

        foreach (var (id, argv) in ResolvedRecipes())
        {
            var runtime = new AcpClientRuntime(
                id, displayName: id, argv, subprocess, approvals, _options, environment, context);
            var registration = agents.Register(runtime);
            context.Effect(registration.Dispose);
        }
    }

    private IEnumerable<(string Id, IReadOnlyList<string> Argv)> ResolvedRecipes()
    {
        if (_options.Recipes is { Count: > 0 } custom)
        {
            foreach (var (id, argv) in custom)
            {
                if (argv.Count > 0)
                {
                    yield return (id, argv.ToArray());
                }
            }

            yield break;
        }

        yield return ("gemini-cli", ["gemini", "--acp"]);
        yield return ("longe-acp", ["longe", "acp"]);
    }
}
